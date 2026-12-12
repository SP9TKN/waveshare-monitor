using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace CydMonitor;

/// <summary>
/// The real-socket half of the protocol-v5 data plane: one UDP socket towards the panel, a
/// thread that hands its acknowledgements to <see cref="UdpEngine"/>, and a thread that lets the
/// engine release paced datagrams. All the protocol logic lives in the engine; this class only
/// owns the socket, the clock and the two threads.
/// </summary>
internal sealed class UdpLink : IDatagramSink, IDisposable
{
    // Winsock reports an ICMP "port unreachable" (the panel not listening yet, or gone) as an
    // error on the *next receive* of the same socket, which would kill the receive loop for a
    // condition that means nothing here. This ioctl turns that behaviour off.
    private const int SioUdpConnReset = unchecked((int)0x9800000C);

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
    // Since Windows 10 2004 the timer resolution is per process: what this process asks for, its timers get.
    [DllImport("ntdll.dll")] private static extern int NtSetTimerResolution(uint desired100ns, bool set, out uint current100ns);

    private readonly Socket _sock;
    private readonly IPEndPoint _panel;
    private readonly CancellationTokenSource _cts = new();
    private Thread? _rx, _pump;
    private bool _timerRaised;
    private const int IdlePumpMs = 20;

    /// <summary>The stream is held: only an occasional keepalive is due, so the pump need not wake a thousand times a second.</summary>
    public volatile bool Idle;

    public UdpEngine Engine { get; }
    public IPEndPoint PanelEndPoint => _panel;
    public ushort Session { get; }
    public int LocalPort { get; }
    public long SendErrors;

    /// <summary>Microseconds on a monotonic clock; the only clock <see cref="UdpEngine"/> ever sees.</summary>
    public static long NowUs() => (long)(Stopwatch.GetTimestamp() * (1_000_000.0 / Stopwatch.Frequency));

    public UdpLink(IPAddress panelIp, int panelPort, int localPort, ushort session)
    {
        _panel = new IPEndPoint(panelIp, panelPort);
        Session = session;

        _sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            _sock.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
            _sock.Bind(new IPEndPoint(IPAddress.Any, localPort));
            // The default send buffer is plenty for a few kB/s of pacing, but say so: a burst
            // of a whole frame must never be dropped by the local stack.
            _sock.SendBufferSize = 64 * 1024;
            _sock.ReceiveBufferSize = 16 * 1024;
            LocalPort = ((IPEndPoint)_sock.LocalEndPoint!).Port;
        }
        catch
        {
            _sock.Dispose();
            throw;
        }

        Engine = new UdpEngine(this, session, NowUs());
        Engine.Kick = () => _work.Set();
    }

    public void Start()
    {
        // Windows' timer tick is ~15.6 ms unless a process asks for finer; pacing datagrams 0.7 ms
        // apart and running a loss timer measured in tens of ms needs 1 ms.
        try { timeBeginPeriod(1); _timerRaised = true; } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        // Half a millisecond where the machine can: the high-resolution timer then wakes closer to its time,
        // so less of each gap between datagrams has to be spun (see SpinTailUs).
        _halfMs = true;
        _spinTailUs = AcquireHalfMs() ? SpinTailHalfMsUs : SpinTailUs;

        _rx = new Thread(ReceiveLoop) { IsBackground = true, Name = "udp-rx", Priority = ThreadPriority.AboveNormal };
        _pump = new Thread(PumpLoop) { IsBackground = true, Name = "udp-pump", Priority = ThreadPriority.AboveNormal };
        _rx.Start();
        _pump.Start();
    }

    public void Send(ReadOnlySpan<byte> datagram)
    {
        try { _sock.SendTo(datagram, SocketFlags.None, _panel); }
        catch (SocketException) { Interlocked.Increment(ref SendErrors); }   // e.g. no route for a moment; the engine sees it as a loss
        catch (ObjectDisposedException) { }
    }

    private void ReceiveLoop()
    {
        var buf = new byte[512];
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                int n = _sock.ReceiveFrom(buf, ref from);
                // Only the panel this session is talking to; anything else on the port is noise.
                if (((IPEndPoint)from).Address.Equals(_panel.Address))
                {
                    Engine.OnAck(buf.AsSpan(0, n), NowUs());
                    _acked.Set();   // a pump waiting on the window goes on at once
                }
            }
            catch (SocketException) when (!_cts.IsCancellationRequested) { Thread.Sleep(1); }
            catch (SocketException) { break; }
            catch (ObjectDisposedException) { break; }
        }
    }

    // How much of a wait for the next datagram is spun instead of slept. The timer wakes late: asked
    // for 700 us it slept 1130 on average on the 710q (6.12). Measured there at 0.8 ms spacing: all
    // spun, 821 us a datagram for 94% of a core; 500 us spun, 962 us for 2%; 700 us spun, 850-890 us
    // for 7-11%. Never earlier than the spacing - only the spin decides the last stretch.
    private const long SpinTailUs = 700;
    // With the process at 0.5 ms timer resolution (7.12, same machine): 500 us spun, 838-881 us a
    // datagram for 0-3% of a core - the spacing of the 700 us tail at 1 ms for a third of its spin.
    private const long SpinTailHalfMsUs = 500;
    private bool _halfMs;   // this link holds one use of the 0.5 ms resolution
    private long _spinTailUs = SpinTailUs;

    // The resolution is one setting per process and a new link may start before the old one is
    // disposed (reconnect), so the request is counted: held while any link runs.
    private static readonly object HalfMsLock = new();
    private static int _halfMsUsers;
    private static bool _halfMsAsked, _halfMsGot;

    private static bool AcquireHalfMs()
    {
        lock (HalfMsLock)
        {
            if (_halfMsUsers++ == 0)
            {
                try
                {
                    _halfMsAsked = NtSetTimerResolution(5000, true, out uint got) == 0;
                    _halfMsGot = _halfMsAsked && got <= 5100;
                }
                catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { _halfMsAsked = _halfMsGot = false; }
            }
            return _halfMsGot;
        }
    }

    private static void ReleaseHalfMs()
    {
        lock (HalfMsLock)
        {
            if (--_halfMsUsers > 0 || !_halfMsAsked) return;
            try { NtSetTimerResolution(5000, false, out _); } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
            _halfMsAsked = _halfMsGot = false;
        }
    }

    // Set by the receive loop on every acknowledgement: what frees a full window.
    private readonly AutoResetEvent _acked = new(false);
    // Set by the engine when a datagram is queued: wakes the pump sleeping on an empty queue.
    private readonly AutoResetEvent _work = new(false);

    private void PumpLoop()
    {
        using var hiRes = new HiResTimer();
        long lastSend = 0;
        while (!_cts.IsCancellationRequested)
        {
            long before = Engine.SentDatagrams;
            long now = NowUs();
            bool more = Engine.Pump(now);
            if (Engine.SentDatagrams != before) lastSend = now;

            long due = Engine.DueUs;
            // Nothing queued: woken by the next datagram queued (Kick), otherwise only for the timers -
            // the loss timers of datagrams in flight every 2 ms, the keepalive (0.5 s) every 20 ms. It
            // woke every millisecond, a thousand times a second on a still screen (6.12).
            if (!more) _work.WaitOne(Idle ? IdlePumpMs : Engine.InFlight > 0 ? 2 : 20);
            // Waiting on the window (or the ring): only an acknowledgement or a timeout frees it.
            // Woken by the acknowledgement itself, and at least every 2 ms for the loss timers -
            // it used to spin for 2 ms after each send, and spinning through an outage would burn
            // a core for nothing.
            else if (due == long.MaxValue) _acked.WaitOne(now - lastSend < 2_000 ? 2 : 1);
            // Datagrams are waiting on the 0.8 ms spacing or the token bucket: the next one is due
            // within a millisecond. Slept on the high-resolution timer to just short of its time, the
            // rest spun (6.12: spinning through all of every gap was a third of a core while streaming).
            else
            {
                long wait = due - NowUs() - _spinTailUs;
                if (wait <= 0 || !hiRes.Sleep(Math.Min(wait, 1000))) Thread.SpinWait(40);
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _sock.Dispose();   // unblocks ReceiveFrom
        bool rxDone = _rx?.Join(500) ?? true;
        bool pumpDone = _pump?.Join(500) ?? true;
        if (_timerRaised) { try { timeEndPeriod(1); } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { } }
        if (_halfMs) { _halfMs = false; ReleaseHalfMs(); }
        _cts.Dispose();
        if (rxDone && pumpDone) { _acked.Dispose(); _work.Dispose(); }   // a thread still in them would throw; then the finalizer does it
    }
}
