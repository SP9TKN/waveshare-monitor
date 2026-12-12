using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace CydMonitor;

/// <summary>
/// The mini Wi-Fi camera (7.12.2026): an "A9"-style battery camera set up with the Linklemo app
/// (XC Things platform; model HA10, Beken BK7252; 640 x 480 MJPEG, ~8 a second). Its picture is
/// taken straight from it on the home network - no app, no account, no cloud (the router keeps it
/// off the Internet: firewall rule "Mini kamera bez internetu").
///
/// Protocol: XC Things PPRPC on port 20190, as worked out by DevLn/aiopprpc (Apache-2.0) and
/// IvanFogel/ino-a9-local-bridge (0BSD); checked on this camera 7.12 (83 frames in 10 s, 0 lost):
///  1. UDP discovery (cmd 2600) sent to the camera, its subnet and 255.255.255.255 -> device id and
///     a one-shot "lsign" (new in every reply, so discovery runs before every connection). The
///     camera often answers only after a few tries.
///  2. TCP connect and at once LanAuth (2650) {1:0, 2:did, 3:lsign} -> {1: session key}; a
///     connection that stays quiet for ~3 s is dropped by the camera.
///  3. SyncConn (106) {1:1}; every ConnHB (107) the camera sends is answered; our own ConnHB goes out
///     every 0.5 s with the last A/V sequence received (field 4) - without that ack the camera stops
///     sending after ~150 packets.
///  4. LiveViewStart (2645), VideoPlay (2610) -> A/V packets (type 6, format 4 = MJPEG).
/// Control payloads: AES-256-CBC, key = lowercase hex MD5(prefix + ",ID:cmd-SEQ:seq-RPC:type"),
/// IV = key[0..16], PKCS#7. A/V: key = hex MD5(session key + ",AVSeq:s-TT:t-AVChannel:c"),
/// IV = key[16..32], only the first enc_length bytes encrypted, no padding.
/// THIS camera splits every frame into ~7 packets ("01 n 00", the last "01 ff 00", one A/V sequence
/// per frame, enc_length only in the first) - aiopprpc (made for the FT04, one frame per packet)
/// shows nothing without the reassembly; ino-a9-local-bridge reassembles the same way.
/// The camera serves one viewer at a time, so it is held only while somebody looks.
/// </summary>
internal sealed class MiniCam : IDisposable
{
    public const int Port = 20190;
    /// <summary>The control-key prefix of this firmware family (public: aiopprpc, const.py).</summary>
    public const string DefaultPrefix = "A2r0i1m1a2M0a1x6toriQue";

    private const int CmdNotify = 13, CmdSync = 106, CmdHeartbeat = 107, CmdDiscovery = 2600,
                      CmdVideoPlay = 2610, CmdVideoStop = 2611, CmdLiveStop = 2638, CmdLiveStart = 2645,
                      CmdLanAuth = 2650;
    private const int TypeRpc = 4, TypeJsonRpc = 5, TypeAv = 6, FlagNormal = 8;
    private const int EncAes = 3, RpcReq = 0, RpcResp = 1, FormatMjpeg = 4;

    private sealed record Rpc(int Seq, int Cmd, int Enc, int Type, int Code, byte[] Payload);

    private sealed class Assembly
    {
        public int Next = 1;
        public readonly MemoryStream Data = new();
        public (ulong Seq, ulong Ts, ulong Ch, ulong EncLen)? Meta;
    }

    private readonly IPAddress _ip;
    private readonly string _prefix;
    private readonly Action<byte[]> _onFrame;
    private readonly object _sendLock = new();
    private readonly Dictionary<int, TaskCompletionSource<(int Code, byte[] Body)>> _waiters = new();
    private readonly Dictionary<ulong, Assembly> _parts = new();
    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private Thread? _reader, _acker;
    private int _seq;
    private string? _sessionKey;
    private long _lastAvSeq = -1;
    private volatile bool _closed;
    private bool _video = true;

    public long StartedTick { get; } = Environment.TickCount64;
    public long LastRecvTick { get; private set; } = Environment.TickCount64;
    public long LastFrameTick { get; private set; }
    /// <summary>The last picture's own time (Unix ms, the camera's clock): during playback, where in the recordings it is.</summary>
    public long LastFrameTs { get; private set; }
    /// <summary>The last picture came from the card (playback), not live.</summary>
    public bool LastFrameFromCard { get; private set; }
    private bool _avFromCard;
    /// <summary>The camera's own clock zone (its days, in the recordings list): UTC+8 on 7.12.</summary>
    public static readonly TimeSpan CameraZone = TimeSpan.FromHours(8);
    public int Frames { get; private set; }
    public int BadFrames { get; private set; }
    public string? Error { get; private set; }
    public bool Alive => !_closed;

    public MiniCam(IPAddress ip, string prefix, Action<byte[]> onFrame)
    {
        _ip = ip;
        _prefix = prefix;
        _onFrame = onFrame;
    }

    // ------------------------------------------------------------------ discovery

    /// <summary>Asks the camera for a fresh lsign: up to <paramref name="tries"/> rounds of 1 s.</summary>
    public static (string Did, string Lsign, string Sdk, int Port)? Discover(IPAddress ip, string prefix, int tries,
                                                                           Func<bool> keepGoing, IPAddress? local = null)
    {
        using var u = new UdpClient(new IPEndPoint(local ?? IPAddress.Any, 0));
        u.EnableBroadcast = true;
        u.Client.ReceiveTimeout = 200;
        byte[] b = ip.GetAddressBytes();
        b[3] = 255;
        var targets = new[] { ip, new IPAddress(b), IPAddress.Broadcast };
        for (int t = 0; t < tries && keepGoing(); t++)
        {
            // Byte for byte what the app broadcasts: "Qp", RPC/flag 8, length 4, seq, 2600, enc 3 REQ.
            byte[] pkt = { 0x51, 0x70, 0x48, 0x04, (byte)(t % 127 + 1), 0xA8, 0x14, 0x0C };
            foreach (var a in targets)
                try { u.Send(pkt, pkt.Length, new IPEndPoint(a, Port)); } catch (SocketException) { }
            long end = Environment.TickCount64 + 1000;
            while (Environment.TickCount64 < end)
            {
                IPEndPoint? from = null;
                byte[] data;
                try { data = u.Receive(ref from); }
                catch (SocketException) { continue; }   // the timeout, or a stray ICMP "port unreachable"
                if (from is null || !from.Address.Equals(ip)) continue;
                var r = ParseDiscovery(data, prefix);
                if (r is not null) return r;
            }
        }
        return null;
    }

    private static (string, string, string, int)? ParseDiscovery(byte[] d, string prefix)
    {
        if (d.Length < 5 || d[0] != 0x51 || d[1] != 0x70) return null;
        int o = 3;
        if (!TryVarint(d, ref o, d.Length, out ulong len, 4) || o + (int)len > d.Length) return null;
        var r = ParseRpc(d, o, (int)len);
        if (r is null || r.Cmd != CmdDiscovery) return null;
        byte[]? plain = r.Enc == EncAes ? DecryptRpc(r.Seq, r.Cmd, r.Type, r.Payload, prefix) : r.Payload;
        if (plain is null) return null;
        var f = Fields(plain);
        string did = Str(f, 1);
        if (did.Length == 0) return null;
        int port = f.TryGetValue(4, out var p) && p is ulong pv && pv > 0 && pv < 65536 ? (int)pv : Port;
        return (did, Str(f, 8), Str(f, 5), port);
    }

    // ------------------------------------------------------------------ the session

    /// <summary>Connects, logs in with the lsign and starts the picture. Throws when the camera says no.</summary>
    /// <param name="video">false: control only (7.12: a short side connection just for the power report,
    /// the camera sends it right after the login; the main view goes on).</param>
    public void Connect(string did, string lsign, int port, int timeoutMs = 5000, bool video = true)
    {
        _video = video;
        _tcp = new TcpClient { NoDelay = true };
        var task = _tcp.ConnectAsync(_ip, port);
        if (!task.Wait(timeoutMs)) throw new TimeoutException("kamera nie przyjmuje połączenia");
        _stream = _tcp.GetStream();
        LastRecvTick = Environment.TickCount64;
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "minicam-read" };
        _reader.Start();

        var body = new List<byte>();
        PbVarint(body, 1, 0);
        PbString(body, 2, did);
        PbString(body, 3, lsign);
        var auth = Call(CmdLanAuth, body.ToArray(), 5000) ?? throw new TimeoutException("kamera nie odpowiada na logowanie");
        if (auth.Code != 0) throw new IOException($"kamera odrzuciła logowanie (kod {auth.Code})");
        _sessionKey = Str(Fields(auth.Body), 1);
        if (_sessionKey.Length == 0) throw new IOException("kamera nie podała klucza sesji");

        body.Clear();
        PbVarint(body, 1, 1);
        var sync = Call(CmdSync, body.ToArray(), 3000) ?? throw new TimeoutException("kamera nie odpowiada (SyncConn)");
        if (sync.Code != 0) throw new IOException($"kamera odrzuciła SyncConn (kod {sync.Code})");

        _acker = new Thread(AckLoop) { IsBackground = true, Name = "minicam-ack" };
        _acker.Start();
        if (!video) return;
        Call(CmdLiveStart, Array.Empty<byte>(), 2000);   // the app sends it with every live view; not required
        RequestVideo();
    }

    private const int CmdFlipSet = 2613, CmdFlipGet = 2649;
    private const int CmdIotCmd = 2780, IotCidPower = 70;
    // The SD card (7.12, ids from the Linklemo app's Go SDK, fields from its protos: see
    // Documents\mini-kamera-wdrozenie\KARTA-SD-PROTOKOL.md). Channel 0 is left out: sent as an explicit 0,
    // StorageInfo did not answer.
    private const int CmdStorageInfo = 2653, CmdHistoryDayList = 2624;

    /// <summary>The card: status, total and used MB; null when the camera does not answer.</summary>
    public (int Status, int TotalMb, int UsedMb)? StorageInfo()
    {
        var r = Call(CmdStorageInfo, Array.Empty<byte>(), 3000);
        if (r is not { } x || x.Code != 0) return null;
        var f = Fields(x.Body);
        int G(int k) => f.TryGetValue(k, out var v) && v is ulong u ? (int)u : 0;
        return (G(1), G(2), G(3));
    }

    /// <summary>The newest recording on the card: start (Unix ms), length (ms), type (255 continuous,
    /// 12 motion). The camera's day is its own clock's (UTC+8 on 7.12).</summary>
    public (long StartMs, long LengthMs, int Type)? NewestRecording()
    {
        var day = DateTimeOffset.UtcNow.ToOffset(CameraZone);
        var b = new List<byte>();
        PbVarint(b, 2, (ulong)(day.Year * 10000 + day.Month * 100 + day.Day));
        PbVarint(b, 5, 1); PbVarint(b, 6, 1); PbVarint(b, 7, 1);
        PbBytes(b, 9, new byte[] { 0 });
        PbVarint(b, 10, 1);
        var r = Call(CmdHistoryDayList, b.ToArray(), 4000);
        if (r is not { } x || x.Code != 0) return null;
        if (!Fields(x.Body).TryGetValue(2, out var h) || h is not byte[] hb) return null;   // the first = the newest (order 1)
        var f = Fields(hb);
        long G(int k) => f.TryGetValue(k, out var v) && v is ulong u ? (long)u : 0;
        return (G(1), G(3), (int)G(6));
    }
    private const int CmdHistoryDays = 2623, CmdHistoryPlay = 2625, CmdHistoryPause = 2626,
                      CmdStorageFormat = 2654, CmdStorageFormatRate = 2655;

    /// <summary>All recordings of one camera day (its own clock, UTC+8 on 7.12), newest first: start
    /// (Unix ms), length (ms), type (255 continuous, 12 motion). Null when the camera does not answer;
    /// empty for a day it has nothing for (it stays silent then, so the day list is asked first).</summary>
    public List<(long StartMs, long LengthMs, int Type)>? Recordings(DateTime cameraDay)
    {
        var days = new List<byte>();
        PbVarint(days, 2, (ulong)cameraDay.Year);
        PbVarint(days, 3, (ulong)cameraDay.Month);
        var d = Call(CmdHistoryDays, days.ToArray(), 4000) ?? Call(CmdHistoryDays, days.ToArray(), 4000);
        if (d is not { } dr || dr.Code != 0) return null;
        bool has = false;
        if (Fields(dr.Body).TryGetValue(5, out var packed))
        {
            if (packed is byte[] pb) has = pb.Contains((byte)cameraDay.Day);
            else if (packed is ulong one) has = one == (ulong)cameraDay.Day;
        }
        var all = new List<(long, long, int)>();
        if (!has) return all;
        // The camera ignores the page number: it sends the 20 newest recordings older than start_time
        // (Unix ms; none = the newest of the day). So start_time walks back, from the oldest one sent (7.12).
        long cursor = 0;
        for (int batch = 0; batch < 100; batch++)
        {
            var b = new List<byte>();
            PbVarint(b, 2, (ulong)(cameraDay.Year * 10000 + cameraDay.Month * 100 + cameraDay.Day));
            PbVarint(b, 5, 1); PbVarint(b, 6, 20); PbVarint(b, 7, 1);
            if (cursor > 0) PbVarint(b, 8, (ulong)cursor);
            PbBytes(b, 9, new byte[] { 0 });
            PbVarint(b, 10, 1);
            var r = Call(CmdHistoryDayList, b.ToArray(), 5000) ?? Call(CmdHistoryDayList, b.ToArray(), 5000);
            if (r is not { } x || x.Code != 0) return batch == 0 ? null : all;
            int n = 0;
            long oldest = long.MaxValue;
            foreach (var (k, v) in RepeatedFields(x.Body))
            {
                if (k != 2 || v is not byte[] h) continue;
                var f = Fields(h);
                long G(int key) => f.TryGetValue(key, out var val) && val is ulong u ? (long)u : 0;
                long start = G(1);
                if (cursor > 0 && start >= cursor) continue;   // never the same one twice
                all.Add((start, G(3), (int)G(6)));
                oldest = Math.Min(oldest, start);
                n++;
            }
            if (n == 0 || oldest == long.MaxValue) break;
            cursor = oldest;
            if (n < 20) break;   // the day's first recording reached
        }
        return all;
    }

    /// <summary>Plays the card from <paramref name="startMs"/> (Unix ms): the pictures and the sound then come
    /// instead of the live ones (the camera has one stream), at the speed they were recorded.</summary>
    public bool HistoryPlay(long startMs)
    {
        var b = new List<byte>();
        PbVarint(b, 4, (ulong)startMs);
        var r = Call(CmdHistoryPlay, b.ToArray(), 5000) ?? Call(CmdHistoryPlay, b.ToArray(), 5000);
        return r is { } x && x.Code == 0;
    }

    public void HistoryPause() => Call(CmdHistoryPause, Array.Empty<byte>(), 3000);

    /// <summary>Formats the card: EVERY recording is gone (user 7.12: "Skasuj wszystko", a second tap to confirm).</summary>
    public bool StorageFormat() => Call(CmdStorageFormat, Array.Empty<byte>(), 10000) is { } r && r.Code == 0;

    /// <summary>The format's progress in % (null: no answer).</summary>
    public int? StorageFormatRate()
    {
        var r = Call(CmdStorageFormatRate, Array.Empty<byte>(), 3000);
        if (r is not { } x || x.Code != 0) return null;
        return Fields(x.Body).TryGetValue(1, out var v) && v is ulong u ? (int)u : 0;
    }

    /// <summary>The fields of a message in order, repeated ones included (<see cref="Fields"/> keeps one of each).</summary>
    private static List<(int Key, object Value)> RepeatedFields(byte[] b)
    {
        var o = new List<(int, object)>();
        int i = 0;
        while (i < b.Length)
        {
            if (!TryVarint(b, ref i, b.Length, out ulong tag, 10)) break;
            int k = (int)(tag >> 3), w = (int)(tag & 7);
            if (w == 0) { if (!TryVarint(b, ref i, b.Length, out ulong v, 10)) break; o.Add((k, v)); }
            else if (w == 2)
            {
                if (!TryVarint(b, ref i, b.Length, out ulong n, 5) || i + (int)n > b.Length) break;
                o.Add((k, b[i..(i + (int)n)]));
                i += (int)n;
            }
            else if (w == 5) i += 4;
            else if (w == 1) i += 8;
            else break;
        }
        return o;
    }

    private const int CmdAudioPlay = 2614, CmdAudioStop = 2615, FormatAlaw = 21, FormatPcmCard = 121;

    /// <summary>The microphone (7.12), as 16-bit PCM, 8000 Hz, mono. The camera sends G.711 A-law (format 21),
    /// 800 bytes = 100 ms a packet ("01 00" + samples, not encrypted), after <see cref="AudioStart"/>.</summary>
    public Action<byte[]>? OnAudio { get; set; }

    public bool AudioStart() => Call(CmdAudioPlay, Array.Empty<byte>(), 3000) is { } r && r.Code == 0;
    public void AudioStop() => Call(CmdAudioStop, Array.Empty<byte>(), 2000);

    /// <summary>G.711 A-law to 16-bit little-endian PCM.</summary>
    private static byte[] Alaw(ReadOnlySpan<byte> a)
    {
        var pcm = new byte[a.Length * 2];
        for (int i = 0; i < a.Length; i++)
        {
            int v = a[i] ^ 0x55;
            int t = (v & 0x0F) << 4;
            int seg = (v & 0x70) >> 4;
            if (seg == 0) t += 8;
            else { t += 0x108; if (seg > 1) t <<= seg - 1; }
            short x = (short)((v & 0x80) != 0 ? t : -t);
            pcm[2 * i] = (byte)x;
            pcm[2 * i + 1] = (byte)(x >> 8);
        }
        return pcm;
    }

    /// <summary>The camera's power report (found from the LOQ 7.12). The camera sends it by itself as an
    /// EXEC_IOT_CMD 2780 request, cid 70, right after the connection and again on every power change. The
    /// packed varints are explained below. Null until the first report.</summary>
    // The meaning, from the Linklemo app (cid 70 = its "Config" report, IPCViewModel): [0] the Wi-Fi signal
    // (0 none ... 6, the app's signal icons), [1] battery %, [2] charging (1 or 139 = charging, 0 = on the
    // battery; NOT mA as first thought), then 60 and 0.
    public (int Wifi, int Percent, int Charge)? Power { get; private set; }

    private void ReadPower(byte[] plain)
    {
        if (!Fields(plain).TryGetValue(1, out var a) || a is not byte[] outer) return;
        if (!Fields(outer).TryGetValue(4, out var b) || b is not byte[] inner) return;
        var f = Fields(inner);
        if (!f.TryGetValue(1, out var c) || c is not ulong cid || cid != IotCidPower) return;
        if (!f.TryGetValue(2, out var d) || d is not byte[] packed) return;
        var v = new List<ulong>();
        int p = 0;
        try { while (p < packed.Length && TryVarint(packed, ref p, packed.Length, out ulong x)) v.Add(x); }
        catch (InvalidDataException) { return; }
        if (v.Count < 3 || v[1] > 100 || v[2] > 5000) return;
        Power = ((int)v[0], (int)v[1], (int)v[2]);
    }

    /// <summary>The picture's orientation, kept by the camera itself (the phone app sees it too):
    /// 1 upright, 2 mirrored, 3 flipped, 4 rotated 180°; null when the camera does not say.</summary>
    public int? GetFlip()
    {
        var r = Call(CmdFlipGet, Array.Empty<byte>(), 3000);
        if (r is not { } x || x.Code != 0) return null;
        return Fields(x.Body).TryGetValue(1, out var v) && v is ulong u ? (int)u : null;
    }

    /// <summary>Sets the orientation (see <see cref="GetFlip"/>); true when the camera took it.</summary>
    public bool SetFlip(int mode)
    {
        var body = new List<byte>();
        PbVarint(body, 2, (ulong)mode);
        return Call(CmdFlipSet, body.ToArray(), 3000) is { } r && r.Code == 0;
    }

    private const int CmdIrCutSet = 2635, CmdIrCutGet = 2636;

    /// <summary>Night vision (infrared, the picture goes black and white), as the Linklemo app names it:
    /// 1 always on, 2 off, 3 automatic; null when the camera does not say.</summary>
    public int? GetIrCut()
    {
        var r = Call(CmdIrCutGet, Array.Empty<byte>(), 3000) ?? Call(CmdIrCutGet, Array.Empty<byte>(), 3000);
        if (r is not { } x || x.Code != 0) return null;
        return Fields(x.Body).TryGetValue(1, out var v) && v is ulong u ? (int)u : null;
    }

    /// <summary>Sets night vision (see <see cref="GetIrCut"/>); true when the camera took it.</summary>
    public bool SetIrCut(int mode)
    {
        var body = new List<byte>();
        PbVarint(body, 2, (ulong)mode);
        return Call(CmdIrCutSet, body.ToArray(), 3000) is { } r && r.Code == 0;
    }

    /// <summary>LiveViewStart (2645) again on a running connection: an attempt to keep the live view
    /// going (7.12: the camera reset the connection after 300-320 s every time). The camera's answer code, or null.</summary>
    public int? RenewLive() => Call(CmdLiveStart, Array.Empty<byte>(), 2000) is { } r ? r.Code : null;

    /// <summary>VideoPlay (2610), also used to revive a stalled picture.</summary>
    public void RequestVideo()
    {
        var vp = Call(CmdVideoPlay, Array.Empty<byte>(), 3000) ?? throw new TimeoutException("kamera nie odpowiada na start obrazu");
        if (vp.Code != 0) throw new IOException($"kamera odrzuciła start obrazu (kod {vp.Code})");
    }

    private (int Code, byte[] Body)? Call(int cmd, byte[] body, int timeoutMs)
    {
        int seq = NextSeq();
        var tcs = new TaskCompletionSource<(int, byte[])>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_waiters) _waiters[seq] = tcs;
        try
        {
            Send(BuildRpc(seq, cmd, body, RpcReq, 0));
            return tcs.Task.Wait(timeoutMs) ? tcs.Task.Result : null;
        }
        catch (AggregateException) { return null; }   // the session ended while waiting
        finally { lock (_waiters) _waiters.Remove(seq); }
    }

    private int NextSeq() => Interlocked.Increment(ref _seq) & 0xFFFFFF;

    private void Send(byte[] pkt)
    {
        var s = _stream ?? throw new IOException("brak połączenia");
        lock (_sendLock) s.Write(pkt, 0, pkt.Length);
    }

    private void AckLoop()
    {
        while (!_closed)
        {
            Thread.Sleep(500);
            if (_closed) break;
            var body = new List<byte>();
            PbVarint(body, 1, NowMs());
            PbVarint(body, 2, 5);
            long last = Interlocked.Read(ref _lastAvSeq);
            if (last >= 0) PbVarint(body, 4, (ulong)last);
            try { Send(BuildRpc(NextSeq(), CmdHeartbeat, body.ToArray(), RpcReq, 0)); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { break; }
        }
    }

    private void ReadLoop()
    {
        var buf = new byte[512 * 1024];
        int have = 0;
        try
        {
            while (!_closed)
            {
                int n = _stream!.Read(buf, have, buf.Length - have);
                if (n <= 0) { Error = "kamera zamknęła połączenie"; break; }
                have += n;
                LastRecvTick = Environment.TickCount64;
                int off = 0;
                while (have - off >= 2)
                {
                    int type = buf[off] >> 4;
                    if (type < 3 || type > 8) throw new InvalidDataException($"zły nagłówek pakietu {buf[off]:x2}");
                    int o = off + 1;
                    if (!TryVarint(buf, ref o, have, out ulong len, 4)) break;   // the rest has not come yet
                    if (len > (ulong)(buf.Length - 16)) throw new InvalidDataException($"pakiet {len} B za duży");
                    if (o + (int)len > have) break;
                    Handle(type, buf, o, (int)len);
                    off = o + (int)len;
                }
                if (off > 0)
                {
                    Buffer.BlockCopy(buf, off, buf, 0, have - off);
                    have -= off;
                }
                if (have == buf.Length) throw new InvalidDataException("bufor odbioru pełny");
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidDataException or SocketException or InvalidOperationException)
        {
            if (!_closed) Error = e.Message;
        }
        _closed = true;
        lock (_waiters)
            foreach (var w in _waiters.Values) w.TrySetCanceled();
    }

    private void Handle(int type, byte[] b, int o, int len)
    {
        if (type == TypeAv) { HandleAv(b, o, len); return; }
        if (type != TypeRpc && type != TypeJsonRpc) return;   // 3 = the camera's own heartbeat frame
        var r = ParseRpc(b, o, len);
        if (r is null) return;
        byte[] plain = r.Enc == EncAes ? DecryptRpc(r.Seq, r.Cmd, r.Type, r.Payload, _prefix) ?? Array.Empty<byte>() : r.Payload;
        if (r.Type == RpcResp)
        {
            TaskCompletionSource<(int, byte[])>? w;
            lock (_waiters) _waiters.TryGetValue(r.Seq, out w);
            w?.TrySetResult((r.Code, plain));
            return;
        }
        var body = new List<byte>();
        if (r.Cmd == CmdHeartbeat)
        {
            // Answered at once: a slow answer is how the link dies.
            ulong now = NowMs();
            PbVarint(body, 1, now);
            PbVarint(body, 2, unchecked((ulong)-30L));
            PbVarint(body, 3, now);
            Send(BuildRpc(r.Seq, CmdHeartbeat, body.ToArray(), RpcResp, 0));
        }
        else if (r.Cmd == CmdNotify)
        {
            // A pushed event: the app answers with just the message id it carried.
            if (Fields(plain).TryGetValue(1, out var id))
            {
                if (id is ulong v) PbVarint(body, 2, v);
                else if (id is byte[] bytes) PbBytes(body, 2, bytes);
                Send(BuildRpc(r.Seq, CmdNotify, body.ToArray(), RpcResp, 0));
            }
        }
        else if (r.Cmd == CmdIotCmd) ReadPower(plain);   // only read: the LOQ probe did not answer it either, and the camera went on
    }

    private void HandleAv(byte[] b, int o, int len)
    {
        int end = o + len;
        if (len < 2) return;
        int format = b[o] & 0x7F;
        int p = o + 2;
        if (!TryVarint(b, ref p, end, out ulong ch, 4) || !TryVarint(b, ref p, end, out ulong seq, 4)
            || !TryVarint(b, ref p, end, out ulong ts, 9) || !TryVarint(b, ref p, end, out ulong encLen, 4)) return;
        Interlocked.Exchange(ref _lastAvSeq, (long)seq);   // audio and video share the one counter we acknowledge
        if (format == FormatAlaw)
        {
            int alen = end - p;
            if (OnAudio is { } onAudio && encLen == 0 && alen > 2 && b[p] == 0x01 && b[p + 1] == 0x00) onAudio(Alaw(b.AsSpan(p + 2, alen - 2)));
            return;
        }
        // A recording from the card (HistoryPlay, 7.12): the payload starts 0x02 and a reference time
        // (a varint) follows; the rest is as live. Its sound is 16-bit PCM, 8000 Hz (format 121), 100 ms a
        // packet, the first encLen bytes encrypted as the pictures are.
        bool fromCard = end - p >= 3 && b[p] == 0x02;
        _avFromCard = fromCard;
        if (fromCard)
        {
            int q = p + 1;
            if (!TryVarint(b, ref q, end, out _, 9) || q >= end) return;
            p = q - 1;   // the varint's last byte stands in for the live 0x01
        }
        if (format == FormatPcmCard)
        {
            if (!fromCard || OnAudio is not { } onPcm || b[p + 1] != 0x00) return;
            var pcm = b.AsSpan(p + 2, end - p - 2).ToArray();
            if (encLen > 0)
            {
                if (_sessionKey is null || encLen % 16 != 0 || encLen > (ulong)pcm.Length) return;
                byte[] key = HexMd5($"{_sessionKey},AVSeq:{seq}-TT:{ts}-AVChannel:{ch}");
                using var aes = Aes.Create();
                aes.Key = key;
                byte[] head = aes.DecryptCbc(pcm[..(int)encLen], key[16..], PaddingMode.None);
                Buffer.BlockCopy(head, 0, pcm, 0, head.Length);
            }
            onPcm(pcm);
            return;
        }
        if (format != FormatMjpeg) return;
        int plen = end - p;
        if (plen < 3 || (b[p] != 0x01 && !fromCard)) return;
        int idx = b[p + 1];
        if (idx == 0)
        {
            // A whole frame in one packet ("01 00", as the FT04 sends).
            Finish(b.AsSpan(p + 2, plen - 2).ToArray(), seq, ts, ch, encLen);
            return;
        }
        if (b[p + 2] != 0) { _parts.Remove(seq); return; }
        if (idx == 1)
        {
            if (_parts.Count > 4) _parts.Clear();   // leftovers of frames that never finished
            _parts[seq] = new Assembly();
        }
        if (!_parts.TryGetValue(seq, out var a)) return;
        if (idx != 0xFF && idx != a.Next) { _parts.Remove(seq); return; }
        a.Data.Write(b, p + 3, plen - 3);
        if (encLen > 0 && a.Meta is null) a.Meta = (seq, ts, ch, encLen);
        if (a.Data.Length > 2_000_000) { _parts.Remove(seq); return; }
        if (idx != 0xFF) { a.Next++; return; }
        _parts.Remove(seq);
        if (a.Meta is { } m) Finish(a.Data.ToArray(), m.Seq, m.Ts, m.Ch, m.EncLen);
    }

    private void Finish(byte[] frame, ulong seq, ulong ts, ulong ch, ulong encLen)
    {
        if (_sessionKey is null || encLen == 0 || encLen % 16 != 0 || encLen > (ulong)frame.Length) { BadFrames++; return; }
        byte[] key = HexMd5($"{_sessionKey},AVSeq:{seq}-TT:{ts}-AVChannel:{ch}");
        using (var aes = Aes.Create())
        {
            aes.Key = key;
            byte[] head = aes.DecryptCbc(frame[..(int)encLen], key[16..], PaddingMode.None);
            Buffer.BlockCopy(head, 0, frame, 0, head.Length);
        }
        if (frame.Length < 4 || frame[0] != 0xFF || frame[1] != 0xD8) { BadFrames++; return; }
        int eoi = -1;
        for (int i = 2; i + 1 < frame.Length; i++)
            if (frame[i] == 0xFF && frame[i + 1] == 0xD9) { eoi = i; break; }
        if (eoi < 0) { BadFrames++; return; }
        Frames++;
        LastFrameTick = Environment.TickCount64;
        LastFrameTs = (long)ts;
        LastFrameFromCard = _avFromCard;
        _onFrame(frame[..(eoi + 2)]);   // a few non-image bytes follow the JPEG end
    }

    public void Dispose()
    {
        if (_video && !_closed && _stream is not null)
        {
            // Polite: the camera frees itself for the phone app at once instead of after a timeout.
            try
            {
                Send(BuildRpc(NextSeq(), CmdVideoStop, Array.Empty<byte>(), RpcReq, 0));
                Send(BuildRpc(NextSeq(), CmdLiveStop, Array.Empty<byte>(), RpcReq, 0));
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        }
        _closed = true;
        try { _stream?.Dispose(); } catch (IOException) { }
        _tcp?.Dispose();
    }

    // ------------------------------------------------------------------ wire format helpers

    private byte[] BuildRpc(int seq, int cmd, byte[] body, int rpcType, int code)
    {
        byte[] payload = EncryptRpc(seq, cmd, rpcType, body, _prefix);
        var f = new List<byte>(payload.Length + 12);
        Varint(f, (ulong)seq);
        Varint(f, (ulong)cmd);
        f.Add((byte)(EncAes << 2 | rpcType));
        if (rpcType == RpcResp) Varint(f, (ulong)code);
        f.AddRange(payload);
        var pkt = new List<byte>(f.Count + 6) { (byte)(TypeRpc << 4 | FlagNormal) };
        Varint(pkt, (ulong)f.Count);
        pkt.AddRange(f);
        return pkt.ToArray();
    }

    private static Rpc? ParseRpc(byte[] b, int o, int len)
    {
        int end = o + len, p = o;
        if (!TryVarint(b, ref p, end, out ulong seq, 4) || !TryVarint(b, ref p, end, out ulong cmd, 4) || p >= end) return null;
        int flags = b[p++];
        int rpcType = flags & 3;
        ulong code = 0;
        if (rpcType == RpcResp && !TryVarint(b, ref p, end, out code, 4)) return null;
        if (rpcType != RpcReq && rpcType != RpcResp) return null;
        return new Rpc((int)seq, (int)cmd, flags >> 2, rpcType, (int)code, b[p..end]);
    }

    private static byte[] HexMd5(string s) =>
        Encoding.ASCII.GetBytes(Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant());

    private static byte[] EncryptRpc(int seq, int cmd, int rpcType, byte[] plain, string prefix)
    {
        if (plain.Length == 0) return plain;   // an empty body stays empty (no padding block), as the app sends it
        byte[] key = HexMd5($"{prefix},ID:{cmd}-SEQ:{seq}-RPC:{rpcType}");
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.EncryptCbc(plain, key[..16], PaddingMode.PKCS7);
    }

    private static byte[]? DecryptRpc(int seq, int cmd, int rpcType, byte[] blob, string prefix)
    {
        if (blob.Length == 0) return blob;
        if (blob.Length % 16 != 0) return null;
        byte[] key = HexMd5($"{prefix},ID:{cmd}-SEQ:{seq}-RPC:{rpcType}");
        using var aes = Aes.Create();
        aes.Key = key;
        byte[] plain = aes.DecryptCbc(blob, key[..16], PaddingMode.None);
        int pad = plain[^1];
        if (pad < 1 || pad > 16) return null;   // the wrong prefix for this firmware
        for (int i = plain.Length - pad; i < plain.Length; i++)
            if (plain[i] != pad) return null;
        return plain[..^pad];
    }

    private static ulong NowMs() => (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static void Varint(List<byte> b, ulong v)
    {
        while (v >= 0x80) { b.Add((byte)(v | 0x80)); v >>= 7; }
        b.Add((byte)v);
    }

    private static bool TryVarint(byte[] b, ref int p, int end, out ulong v, int max = 10)
    {
        v = 0;
        for (int i = 0; i < max; i++)
        {
            if (p >= end) return false;
            byte x = b[p++];
            v |= (ulong)(x & 0x7F) << (7 * i);
            if (x < 0x80) return true;
        }
        throw new InvalidDataException("zbyt długa liczba w pakiecie");
    }

    private static void PbVarint(List<byte> b, int field, ulong v) { Varint(b, (ulong)(field << 3)); Varint(b, v); }
    private static void PbBytes(List<byte> b, int field, byte[] d) { Varint(b, (ulong)(field << 3 | 2)); Varint(b, (ulong)d.Length); b.AddRange(d); }
    private static void PbString(List<byte> b, int field, string s) => PbBytes(b, field, Encoding.UTF8.GetBytes(s));

    /// <summary>A shallow protobuf read: field -> ulong or byte[], first value wins.</summary>
    private static Dictionary<int, object> Fields(byte[] d)
    {
        var f = new Dictionary<int, object>();
        int p = 0;
        try
        {
            while (p < d.Length)
            {
                if (!TryVarint(d, ref p, d.Length, out ulong tag)) break;
                int field = (int)(tag >> 3), wire = (int)(tag & 7);
                if (field == 0) break;
                object v;
                if (wire == 0) { if (!TryVarint(d, ref p, d.Length, out ulong x)) break; v = x; }
                else if (wire == 2)
                {
                    if (!TryVarint(d, ref p, d.Length, out ulong l) || p + (int)l > d.Length) break;
                    v = d[p..(p + (int)l)];
                    p += (int)l;
                }
                else if (wire == 5) { if (p + 4 > d.Length) break; v = d[p..(p + 4)]; p += 4; }
                else if (wire == 1) { if (p + 8 > d.Length) break; v = d[p..(p + 8)]; p += 8; }
                else break;
                f.TryAdd(field, v);
            }
        }
        catch (InvalidDataException) { }
        return f;
    }

    private static string Str(Dictionary<int, object> f, int field) =>
        f.TryGetValue(field, out var v) && v is byte[] b ? Encoding.UTF8.GetString(b) : "";
}
