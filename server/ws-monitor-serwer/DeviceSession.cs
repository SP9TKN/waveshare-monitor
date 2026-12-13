using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CydMonitor;

/// <summary>
/// One connected panel: captures, encodes and sends frames, and applies what
/// comes back.
/// </summary>
internal sealed class DeviceSession : IDisposable
{
    private readonly TcpClient     _client;
    private readonly NetworkStream _stream;
    private readonly Options       _opt;
    private readonly IFrameSource  _source;
    private readonly FrameProcessor _proc  = new();
    private readonly TileEncoder   _enc    = new();
    private readonly FilmCoder?    _film;   // FILM datagrams; null with --no-film or JPEG off
    // The panel said it keeps the film's own JPEG tables (OPT_FILM) and they have been sent:
    // until then no FILM datagram goes out (a panel decoding them with the tiles' tables showed
    // the film at half its contrast, 27.11).
    private volatile bool _panelFilm;
    // The screen the panel shows (OPT_SCREEN) and the ones drawn here (PanelScreens).
    private volatile int _screen;
    private int _lastScreen;   // frame loop
    private int _screenReq;     // OptScreen requests come (the receive thread)
    private int _screenReqSeen; // ... and taken by the frame loop (MarkScreen)
    // A switch timed (13.12, user: "z ekranu aprs na inne ekrany coś trochę zacina"): from the panel's request to the new
    // screen's whole picture queued, one console line ([ekran] a->b). Frame loop only, but _screenAskedTs (receive thread).
    private long _screenAskedTs;
    private long _swT0;
    private int _swFrom = -1, _swBytes, _swFrames;
    private double _swMarkMs, _swRenderMs = -1, _swFirstMs = -1, _swSkipMs, _skipWasteMs;
    private static double MsSince(long ts) => (Stopwatch.GetTimestamp() - ts) * 1000.0 / Stopwatch.Frequency;
    private readonly PanelScreens _screens;
    private bool _stDown;
    private int _stX0, _stY0, _stX, _stY;
    private long _stT0;
    private double _lastTileMs = double.MinValue;   // frame loop: when tiles last went out

    private readonly ushort[] _cur  = new ushort[Proto.W * Proto.H];
    private readonly ushort[] _prev = new ushort[Proto.W * Proto.H];
    private readonly byte[]   _tx   = new byte[11 + 256 * 1024];

    // Touch on this panel is touch in Windows (MSG_TOUCHES, see TouchInjector). Two fingers zoom
    // and pan the mirrored view instead (MSG_VIEW): the view is the whole monitor at zoom 1, or
    // a piece of it, and it is applied by the capture itself (IFrameSource.Capture's view) - so,
    // unlike the CYD's pan/zoom, which enlarged the already shrunk 320x240 picture, a zoomed
    // view is sampled from the full-resolution desktop and text gets sharper, not blurrier.
    private readonly object _viewLock = new();
    private double _zoom = 1.0;
    private double _viewCx = double.NaN, _viewCy = double.NaN;   // view centre, desktop pixels; NaN = the monitor's
    // The gesture in progress (reader thread): the zoom it began at, the finger distance then,
    // and the desktop point that was under the fingers' midpoint, which stays under them.
    private bool _gesture;
    private double _gZoom0, _gDist0, _gAnchorX, _gAnchorY;
    // For the touchpad's right click (a two-finger tap): when the gesture began, where, how far its
    // fingers have strayed since, and the view to go back to if it was only a tap.
    private long _gTick;
    private int _gCx0, _gCy0, _gD0, _gStray;
    private (double Zoom, double Cx, double Cy) _gView0;
    private short _zoomSent = 100;
    /// <summary>A two-finger gesture this short (ms), its fingers within <see cref="TwoTapStrayPx"/>, is a touchpad right click.</summary>
    private const long TwoTapMs = 400;
    private const int TwoTapStrayPx = 14;
    /// <summary>The closest a zoom goes: two panel pixels per desktop pixel.</summary>
    private const double MaxMagnify = 2.0;

    // The scanner page's data, and what opens that page over the picture.
    private ScannerBridge? _scanner;
    private volatile bool _scannerOpen;

    private MonitorTarget _monitor;
    private int _resIdx;

    // Written by the inbound reader, read every iteration of the frame loop.
    // Without volatile the JIT is free to hoist these reads out of that loop,
    // at which point a setting changed from the panel menu would never take
    // effect -- and a skipped frame would never be retried.
    private volatile ScaleMode _scale;
    private volatile bool _paused;
    private volatile bool _holdPause;   // OPT_PAUSE: a firmware upload, or the panel's screen out
    private volatile bool _forceFull = true;
    private bool _wasBlack;   // frame loop only; edge-detects the probe above
    private int _refreshRequests;   // OPT_REFRESH received since the last stats line
    private volatile uint _ackedSeq;
    private volatile uint _deviceFps10;
    private uint _sentSeq;   // frame loop only
    // Set by the inbound reader when the OSD releases the stream, consumed by
    // the frame loop on its own thread — see the note where it's read.
    // Opening the OSD discards whatever strips were already queued on the
    // device (osdPauseStream(true) in the firmware), including their
    // JOB_FRAME_END markers, so those frames' acks never arrive. If two or
    // more were in flight when that happened, _sentSeq - _ackedSeq is left
    // permanently >= 2 and the flow-control check below would block every
    // future frame for the rest of the connection.
    private volatile bool _resumeAckReset;

    // LastSrc/LastDst are written by the frame loop and read by the inbound
    // reader when mapping a touch. A RECT is bigger than a word, so an
    // unsynchronised read can tear and land a tap in the wrong place; both
    // sides go through this lock instead.
    private readonly object _geomLock = new();
    private Native.RECT _geomSrc, _geomDst;

    private readonly CancellationTokenSource _cts = new();

    // Protocol v5 data plane (docs/PROTOKOL-V5-UDP.md). The reader thread builds the link when the
    // panel offers UDP (UDPHELLO) and parks it in _udpOffer; the frame loop takes it up between two
    // frames, so that every TCP frame sent before the switch precedes the TRANSPORT message, and
    // the encoder's settings are only ever changed by the thread that runs it.
    private volatile UdpLink? _udpOffer;
    private UdpLink? _udp;                     // set by the frame loop when it takes the offer up, then read by the probe loop
    private volatile bool _udpActive;          // pixels go over UDP while true
    // After a fall-back to TCP: the panel's UDP port, and when UDP is offered again (27.11 - one
    // 3 s stall under a full-screen film left the whole connection on TCP at ~12 frames/s).
    private int _udpPanelPort;
    private long _udpRetryAt;
    private int _udpRetries;
    private long _udpSinceMs;
    // The loudspeaker icon as last confirmed to the panel; the scanner page's switch between its
    // radios and the buffer, as last handled (a full repaint 3.3 s on: see the frame loop).
    private volatile bool _muteShown;
    private long _modeSeen;
    private readonly List<StripRef> _strips = new();
    private static readonly string GaugePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Options.DataFolder, "gauge.txt");
    private const int UdpFrameBytes = 96 * 1024;   // the largest frame on the UDP path (800x448 film frame in JPEG: ~40-60 KB); the rate control paces the rest

    // Session-health diagnostics (see ProbeLoopAsync): when the panel last said anything, when
    // the server last got bytes onto the wire, and when the frame loop last went round. All
    // Environment.TickCount64, written by the thread that owns the event and only ever read
    // for the log, so plain volatile writes are enough.
    private long _lastRxTick, _lastTxTick, _loopTick;
    // Touch from the panel forces a full repaint on every move (see HandleTouch), which is by far
    // the biggest thing a user can do to the link - so the log says when the last one was.
    private long _lastTouchTick, _touchTotal;
    private readonly long _sessionStartTick = Environment.TickCount64;
    // The last few TCP readings (one per 0.5 s), dumped when the session ends.
    private readonly (long At, string Text)[] _tcpRing = new (long, string)[10];
    private int _tcpRingPos;
    private const long StallLogMs = 2500;   // silence from the panel worth a line of its own
    // When each of the last 64 frames was written, by sequence number: the age of the oldest
    // frame the panel has not acknowledged is what a stutter looks like from the server.
    private readonly long[] _sendTick = new long[64];
    private const long DipMs = 250;   // an unacknowledged frame this old is a visible stutter

    public DeviceSession(TcpClient client, MonitorTarget monitor, Options opt)
    {
        _client = client;
        _client.NoDelay = true;
        // A write that cannot finish in 10 s is a dead link, not a slow one (3.12, logs: writes of 10-46 KB hung 12-15 s).
        _client.SendTimeout = 10_000;
        _stream = client.GetStream();
        _monitor = monitor;
        _source = opt.Synthetic ? new SyntheticSource() : FrameSourceFactory.Create(monitor.Device, opt.ForceGdi);
        _screens = new PanelScreens(opt);
        _screens.SettingValue = SettingValue;
        _screens.SettingInfo = () =>
            $"Panel {(_client.Client.RemoteEndPoint as IPEndPoint)?.Address}  ·  ekran {_monitor.Bounds.Width}x{_monitor.Bounds.Height} -> {Proto.W}x{Proto.H}  ·  {_opt.TargetFps} kl./s  ·  film q{_film?.Quality ?? 0}";
        _opt = opt;

        _scale = opt.Scale;
        _proc.Contrast = opt.Contrast;
        _proc.Gamma = opt.Gamma;
        _proc.Brightness = opt.BrightPct;
        _proc.Sharpen = opt.Sharpen;
        _proc.Dither = opt.Dither;
        _source.CursorSize = opt.CursorSize;
        // Let the capture wait for the compositor's next present for most of
        // a send interval, instead of looking for 10 ms on a fixed grid. A
        // video's frames don't arrive exactly on that grid: measured with a
        // film playing, the desktop presented 22-26 times a second while the
        // loop sent 19-22 — two presents landing in one interval lost one,
        // an interval with none cost a "nothing new". Waiting instead catches
        // each present as it happens, so the send rate follows the source up
        // to the configured cap. Still returns within an interval on a static
        // desktop, so the keepalive and pause checks stay prompt.
        _source.AcquireTimeoutMs = Math.Max(10, (int)(1000.0 / _opt.TargetFps) - 3);
        _enc.MaxFrameBytes = _opt.FrameKb * 1024;
        if (_opt.JpegQuality > 0) _enc.Jpeg = new JpegEncoder(_opt.JpegQuality);
        if (_opt.JpegQuality > 0 && !_opt.NoFilm)
            _film = new FilmCoder(_opt.FilmQuality > 0 ? _opt.FilmQuality : _opt.JpegQuality)
            {
                BudgetUsPerSecond = _opt.FilmBudgetMs * 1000.0,
            };
        _resIdx = NearestResIndex(Monitors.CurrentResolution(_monitor.Device));
    }

    public async Task RunAsync()
    {
        if (!await HandshakeAsync()) return;

        SendText($"{_monitor.Device} {_monitor.Bounds.Width}x{_monitor.Bounds.Height} -> {Proto.W}x{Proto.H}");
        Confirm(Proto.OptZoom, 100);
        Confirm(Proto.OptDark, (short)(_opt.DarkTheme ? 1 : 0));   // the moon: the whole panel's light / dark
        Confirm(Proto.OptAutoOff, (short)_opt.AutoOffMin);
        Confirm(Proto.OptBrightness, (short)_proc.Brightness);   // the panel's bar dims with the picture
        Confirm(Proto.OptContrast, (short)_proc.Contrast);
        Confirm(Proto.OptGamma, (short)_proc.Gamma);
        Confirm(Proto.OptSharpen, (short)_proc.Sharpen);
        Confirm(Proto.OptRotate, (short)RotationCode);
        PowerScreen.Price = _opt.PricePln;
        PowerScreen.Hidden = new HashSet<string>(_opt.HiddenPlugs);
        PowerScreen.Order = new List<string>(_opt.PlugOrder);
        PowerScreen.PriceChanged = price =>
        {
            _opt.PricePln = price;
            _opt.Save();
            Console.WriteLine($"\n  [prad] cena pradu: {price:0.00} zl/kWh");
        };
        // The scanner waterfalls' own floor and contrast (the lupa's sliders), kept in the settings.
        OxideLook.SetLevels(_opt.WaterFloorDb, _opt.WaterRangeDb);
        OxideLook.LevelsChanged = (floor, range) =>
        {
            _opt.WaterFloorDb = floor;
            _opt.WaterRangeDb = range;
            _opt.Save();
        };
        OxideLook.PanelPalette = _opt.WaterPalette;
        OxideLook.PaletteChanged = palette =>
        {
            _opt.WaterPalette = palette;
            _opt.Save();
        };
        ScannerScreen.View = _opt.ScanZoomView;
        ScannerScreen.ViewChanged = view =>
        {
            _opt.ScanZoomView = view;
            _opt.Save();
        };
        // The loudspeaker on the bar: the scanner's state feed says whether the card is muted.
        ScannerScreen.WantState();
        _muteShown = ScannerScreen.CardMuted ?? false;
        Confirm(Proto.OptMuteAll, (short)(_muteShown ? 1 : 0));
        Confirm(Proto.OptViewMode, 0);   // the right button reads LUPA (CALY EKRAN while zoomed)
        Console.WriteLine($"  przechwytywanie: {_source.Kind}");
        // The film rectangle grows only within the window the film plays in.
        _enc.WindowAt = (tx, ty) =>
        {
            // A copy on the panel's own screen counts as the window it copies (they all sit in
            // one window there, which let a film grow over all of them, 27.11).
            // The picture turned by 180 degrees: tile (tx, ty) shows the other corner's.
            if (_opt.Rotate180) { tx = Proto.TilesX - 1 - tx; ty = Proto.TilesY - 1 - ty; }
            double cpx = tx * Proto.TileW + Proto.TileW / 2.0, cpy = ty * Proto.TileH + Proto.TileH / 2.0;
            if (_opt.Rotate90) { var (plx, ply) = FromPortrait((int)cpx, (int)cpy); cpx = plx; cpy = ply; }
            foreach (var (ch, _, cv) in CopyCanvas())
                if (cpx >= cv.Left && cpx < cv.Right && cpy >= cv.Top && cpy < cv.Bottom) return ch;
            var (x, y) = PanelToDesktop(cpx, cpy);
            return TopWindowAt((int)x, (int)y);
        };
        // SDR Oxide's windows stay lossless, never film (2.12, see TileEncoder.NoFilmWindow).
        _enc.NoFilmWindow = IsOxideWindow;
        // The touchpad keeps the pointer on what the panel shows, at the panel's own scale.
        TouchInjector.PadView = (x, y) =>
        {
            if (_windowMode && MosaicView(x, y) is { } v) return v;
            if (!_windowMode && CopyView(x, y) is { } cv) return cv;
            Native.RECT src, dst;
            lock (_geomLock) { src = _geomSrc; dst = _geomDst; }
            if (src.Width <= 0 || dst.Width <= 0) return (_monitor.Bounds, FitScale(_monitor.Bounds));
            // Zoomed in (the magnifier), the pointer may go anywhere on the monitor: the view
            // follows it (ViewRect). It moves at the zoomed scale, as fine as the picture.
            double zz;
            lock (_viewLock) zz = _zoom;
            if (zz > 1.0001) return (_monitor.Bounds, src.Width / (double)dst.Width);
            return (src, src.Width / (double)dst.Width);
        };

        long start = Environment.TickCount64;
        Volatile.Write(ref _lastRxTick, start);
        Volatile.Write(ref _lastTxTick, start);
        Volatile.Write(ref _loopTick, start);

        _scanner = new ScannerBridge(TrySend);
        ScannerScreen.ResetTouch();   // whatever a finger left behind in the last session (a lift lost with the link)
        ScannerWeb.PanelUp(this, ((IPEndPoint)_client.Client.RemoteEndPoint!).Address);
        SettingsWeb.PanelUp(this);
        var reader = Task.Run(() => ReadLoopAsync(_cts.Token));
        var frames = Task.Run(() => FrameLoop(_cts.Token));
        var probe  = Task.Run(() => ProbeLoopAsync(_cts.Token));
        var finished = await Task.WhenAny(reader, frames);
        // TODO(diagnostics): temporary, tracking down an unexplained reconnect
        // loop — remove once root-caused.
        Console.WriteLine($"\n  [diag] sesja konczy sie bo: {(finished == reader ? "ReadLoop" : "FrameLoop")}");
        if (finished.Exception?.GetBaseException() is { } crash)
            Console.WriteLine($"  [diag] wyjatek: {crash.GetType().Name}: {crash.Message}\n{crash.StackTrace}");
        DumpSessionEnd();
        _cts.Cancel();
        // The other loop stops now: a write blocked on a dead link (FrameLoop) does not wait out TCP's own patience
        // (3.12, logs: sessions took 17-19 s to end - no picture for over half a minute, then a burst of dead
        // connections the panel had queued meanwhile).
        try { _client.Client.Close(0); } catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        await Task.WhenAll(
            reader.ContinueWith(_ => { }, TaskScheduler.Default),
            frames.ContinueWith(_ => { }, TaskScheduler.Default),
            probe.ContinueWith(_ => { }, TaskScheduler.Default));
    }

    /// <summary>
    /// Watches for the panel going quiet. The panel acknowledges every frame, keepalives
    /// included, so it is heard from at least every ~1.5 s; silence past
    /// <see cref="StallLogMs"/> is a stall in one direction or the other. Each stall is logged
    /// as it happens - with what the server was doing and what TCP saw - instead of only
    /// after the fact, when the session is already gone. Also keeps the ring of TCP readings
    /// that <see cref="DumpSessionEnd"/> prints.
    /// </summary>
    private async Task ProbeLoopAsync(CancellationToken ct)
    {
        bool stalled = false;
        int tick = 0;
        // The stretch being tracked while the oldest unacknowledged frame is DipMs old or more.
        bool inDip = false;
        long dipStart = 0, maxLoopAge = 0;
        uint dipFrames = 0, minWnd = 0, maxFlight = 0, maxRtt = 0;
        TcpSnapshot s0 = default;
        // The same stretch when pixels go over UDP: counters at its start, to print what it cost.
        long u0Lost = 0, u0Sent = 0, u0Resent = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(100, ct);
                long now = Environment.TickCount64;
                bool haveTcp = TcpProbe.TryReadSnapshot(_client.Client, out var snap);
                string tcp = haveTcp ? snap.ToString() : "brak danych TCP";
                if (++tick % 5 == 0)   // the session-end ring keeps one reading per 0.5 s
                    lock (_tcpRing) _tcpRing[_tcpRingPos++ % _tcpRing.Length] = (now, tcp);

                // A stutter as the server sees it: the panel acknowledges each frame within a
                // few ms when all is well, so a frame that stays unacknowledged for DipMs is the
                // picture standing still. What TCP did meanwhile says where the time went - bytes
                // still in flight, retransmissions or timeouts point at the link; a window of
                // zero means the panel stopped reading; a healthy TCP with the acknowledgement
                // still missing means the panel's own code was slow to draw and answer.
                //
                // Over UDP there is no frame to wait for; the same picture-standing-still is the
                // panel staying silent while it owes an acknowledgement (UdpEngine.AckSilenceUs).
                UdpEngine? ue = _udpActive ? _udp?.Engine : null;
                uint outstanding = _sentSeq - _ackedSeq;
                long age = outstanding is > 0 and < 64
                    ? now - Volatile.Read(ref _sendTick[(_ackedSeq + 1) & 63])
                    : 0;
                if (ue is not null)
                {
                    outstanding = (uint)ue.InFlight;
                    age = ue.AckSilenceUs(UdpLink.NowUs()) / 1000;
                    if (tick % 300 == 0) Console.WriteLine($"\n  [udp] {UdpStatText(ue)}");
                }
                if (age >= DipMs)
                {
                    if (!inDip)
                    {
                        inDip = true;
                        dipStart = now - age;
                        s0 = snap;
                        minWnd = snap.SndWnd; maxFlight = snap.InFlight; maxRtt = snap.RttMs;
                        maxLoopAge = 0; dipFrames = outstanding;
                        if (ue is not null) { u0Lost = ue.LostDatagrams; u0Sent = ue.SentDatagrams; u0Resent = ue.ResentTiles; }
                    }
                    if (haveTcp)
                    {
                        minWnd = Math.Min(minWnd, snap.SndWnd);
                        maxFlight = Math.Max(maxFlight, snap.InFlight);
                        maxRtt = Math.Max(maxRtt, snap.RttMs);
                    }
                    maxLoopAge = Math.Max(maxLoopAge, now - Volatile.Read(ref _loopTick));
                    dipFrames = Math.Max(dipFrames, outstanding);
                }
                else if (inDip)
                {
                    inDip = false;
                    if (ue is not null)
                    {
                        Console.WriteLine($"\n  [stale] {now - dipStart} ms bez potwierdzenia panelu; datagramow w locie {dipFrames}; " +
                                          $"UDP: wyslano +{ue.SentDatagrams - u0Sent}, uznano za zgubione +{ue.LostDatagrams - u0Lost}, " +
                                          $"kafli do ponowienia +{ue.ResentTiles - u0Resent}, rtt {ue.SrttUs / 1000.0:F0} ms; " +
                                          $"petla klatek max {maxLoopAge} ms");
                    }
                    else
                    {
                        string delta = haveTcp
                            ? $"retrans +{snap.Retrans - s0.Retrans} B, timeouty +{snap.Timeouts - s0.Timeouts}, dup +{snap.DupAcks - s0.DupAcks}"
                            : "retrans ?";
                        Console.WriteLine($"\n  [dip] {now - dipStart} ms bez potwierdzenia panelu; w locie ramek {dipFrames}; " +
                                          $"TCP: okno panelu min {minWnd}, bajtow w locie max {maxFlight}, {delta}, rtt max {maxRtt} ms; " +
                                          $"petla klatek max {maxLoopAge} ms");
                    }
                }

                long quiet = now - Volatile.Read(ref _lastRxTick);
                if (!stalled && quiet >= StallLogMs)
                {
                    stalled = true;
                    Console.WriteLine($"\n  [diag] panel milczy od {quiet} ms; {StateText(now)}; TCP: {tcp}");
                }
                else if (stalled && quiet < StallLogMs)
                {
                    stalled = false;
                    Console.WriteLine("\n  [diag] panel znow odpowiada");
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is ObjectDisposedException or SocketException) { }
    }

    /// <summary>The data plane in one line, for the stats line and the periodic [udp] summary.</summary>
    private static string UdpStatText(UdpEngine e) =>
        $"udp: {e.SentBytes / 1024} kB, strat {e.LostDatagrams}/{e.SentDatagrams} ({100 * e.LossShare:F1}% teraz), " +
        $"ponowione kafle {e.ResentTiles}, rtt {e.SrttUs / 1000.0:F0} ms, tempo {e.RateBytesPerSec / 1024:F0} kB/s, okno {e.Cwnd:F0}, " +
        $"z kolejka {e.BusyKBs:F0} kB/s ({100 * e.BusyShare:F0}% czasu), pakiet sr. {e.AvgDgBytes:F0} B, " +
        $"panel: wolnych {e.PanelFree}, odrzucil {e.PanelDrops}, blit {e.PanelBlitMs} ms";

    private string StateText(long now) =>
        $"petla klatek {now - Volatile.Read(ref _loopTick)} ms temu, ostatni zapis {now - Volatile.Read(ref _lastTxTick)} ms temu, " +
        $"w locie {_sentSeq - _ackedSeq} (wyslano {_sentSeq}, potwierdzono {_ackedSeq}); " +
        $"dotyk: {(Volatile.Read(ref _touchTotal) == 0 ? "brak" : $"ostatni {now - Volatile.Read(ref _lastTouchTick)} ms temu, lacznie {Volatile.Read(ref _touchTotal)}")}";

    /// <summary>What the last seconds looked like, printed when the session ends.</summary>
    private void DumpSessionEnd()
    {
        long now = Environment.TickCount64;
        TcpProbe.TryRead(_client.Client, out string tcpNow);
        var sb = new StringBuilder();
        sb.Append($"\n  [diag] koniec sesji po {(now - _sessionStartTick) / 1000} s; cisza od panelu {now - Volatile.Read(ref _lastRxTick)} ms; ");
        sb.Append(StateText(now));
        sb.Append($"\n         TCP teraz: {tcpNow}");
        lock (_tcpRing)
        {
            for (int k = 0; k < _tcpRing.Length; k++)
            {
                var (at, text) = _tcpRing[(_tcpRingPos + k) % _tcpRing.Length];
                if (text is null) continue;
                sb.Append($"\n         {(at - now) / 1000.0,5:F1} s  {text}");
            }
        }
        Console.WriteLine(sb.ToString());
    }

    // ---------------------------------------------------------------- handshake

    private async Task<bool> HandshakeAsync()
    {
        var hdr = new byte[1];
        await _stream.ReadExactlyAsync(hdr, _cts.Token);
        if (hdr[0] != Proto.MsgHello)
        {
            Console.WriteLine("  odrzucone: pierwsza wiadomosc to nie HELLO");
            return false;
        }
        var body = new byte[10];
        await _stream.ReadExactlyAsync(body, _cts.Token);

        byte ver = body[0];
        int w = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(1, 2));
        int h = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(3, 2));
        uint heap = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(5, 4));
        byte resetReason = body[9];

        if (ver != Proto.Version)
        {
            // Refusing beats rendering: a device built against a different wire
            // format would misparse strip headers and paint noise, which looks
            // like a hardware fault rather than a version skew.
            Console.WriteLine($"  odrzucone: protokol urzadzenia v{ver}, serwer v{Proto.Version} — przeflashuj");
            return false;
        }
        if (w != Proto.W || h != Proto.H)
        {
            Console.WriteLine($"  odrzucone: panel {w}x{h}, oczekiwano {Proto.W}x{Proto.H}");
            return false;
        }

        Console.WriteLine($"  panel {w}x{h}, wolny RAM {heap / 1024} kB, protokol v{ver}, ostatnie uruchomienie panelu: {ResetReasonText(resetReason)}");

        var cfg = new byte[8];
        cfg[0] = Proto.MsgConfig;
        BinaryPrimitives.WriteUInt16LittleEndian(cfg.AsSpan(1, 2), (ushort)_monitor.Bounds.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(cfg.AsSpan(3, 2), (ushort)_monitor.Bounds.Height);
        cfg[5] = Proto.TileW;
        cfg[6] = Proto.TileH;
        // Offering UDP is what makes a v5 panel send UDPHELLO; touch is what lets it send
        // MSG_TOUCHES and MSG_VIEW at all.
        cfg[7] = (byte)((_opt.Udp ? Proto.ConfigFlagUdp : 0) | Proto.ConfigFlagTouch);
        lock (_tx) _stream.Write(cfg);

        // Before any frame, so the first ENC_JPEG strip never reaches a device
        // that has no tables to rebuild its header from.
        if (_enc.Jpeg is { } jpeg)
        {
            var t = new byte[3 + jpeg.Tables.Length];
            t[0] = Proto.MsgJpegTables;
            BinaryPrimitives.WriteUInt16LittleEndian(t.AsSpan(1, 2), (ushort)jpeg.Tables.Length);
            jpeg.Tables.CopyTo(t, 3);
            lock (_tx) _stream.Write(t);
            Console.WriteLine($"  JPEG dla filmu/zdjec: jakosc {jpeg.Quality}");
        }
        return true;
    }

    // ---------------------------------------------------------------- UDP data plane

    /// <summary>The panel asked for UDP (reader thread): open the socket and park the link for the frame loop.</summary>
    private void OfferUdp(int panelPort)
    {
        if (!_opt.Udp || _udpOffer is not null || _udpActive) return;
        _udpPanelPort = panelPort;
        int serverPort = _opt.Port + 1;
        try
        {
            var ip = ((IPEndPoint)_client.Client.RemoteEndPoint!).Address;
            _udpOffer = new UdpLink(ip, panelPort, serverPort, (ushort)Random.Shared.Next(1, 65536));
        }
        catch (SocketException e)
        {
            Console.WriteLine($"\n  [udp] nie moge otworzyc gniazda UDP {serverPort}: {e.Message} - dane zostaja na TCP");
            SendTransport(0, 0, 0);
        }
    }

    /// <summary>Frame loop: start sending pixels over the parked link. TCP frames already written come first on the wire, so the panel has them before it hears TRANSPORT.</summary>
    private void ActivateUdp()
    {
        var link = _udpOffer!;
        _udpOffer = null;
        _udp = link;
        _enc.SplitLimit = Proto.DgMaxBytes - Proto.DgHeaderBytes - Proto.DgRectHeaderBytes;
        _enc.MaxRunTiles = 10;
        _enc.MaxFrameBytes = UdpFrameBytes;   // --frame-kb is the TCP path's cap
        _forceFull = true;   // whatever TCP left on the panel, the UDP stream starts from a full picture
        SendTransport(1, link.Session, _opt.Port + 1);
        link.Start();
        _udpSinceMs = Environment.TickCount64;
        _udpActive = true;
        Console.WriteLine($"\n  [udp] piksele przez UDP: serwer :{link.LocalPort}, panel {link.PanelEndPoint}, sesja {link.Session}");
    }

    /// <summary>Frame loop: no acknowledgements for seconds, so pixels go back over TCP for the rest of this connection.</summary>
    private void FallBackToTcp(string why)
    {
        _udpActive = false;
        _enc.SplitLimit = 0;
        _enc.MaxRunTiles = Proto.TilesX;
        _enc.MaxFrameBytes = _opt.FrameKb * 1024;
        _forceFull = true;   // anything still in flight over UDP is written off
        SendTransport(0, 0, 0);
        var link = _udp;
        _udp = null;
        link?.Dispose();
        // UDP again in 5 s, then 10, 20, ... at most a minute apart: the panel keeps its socket
        // open and takes a new TRANSPORT session the way it takes the first one.
        int waitS = Math.Min(60, 5 << Math.Min(_udpRetries, 4));
        _udpRetries++;
        _udpRetryAt = Environment.TickCount64 + waitS * 1000L;
        Console.WriteLine($"\n  [udp] {why} - wracam na TCP, UDP ponownie za {waitS} s");
    }

    private void SendTransport(byte mode, ushort session, int serverPort)
    {
        var m = new byte[6];
        m[0] = Proto.MsgTransport;
        m[1] = mode;
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(2, 2), session);
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(4, 2), (ushort)serverPort);
        TrySend(m);
    }

    // ---------------------------------------------------------------- frame loop

    // unsafe only here: the capture surface is handed over as a raw pointer, and
    // `await` is not allowed in an unsafe context, so the class itself must not be.
    // Two minutes with no keyboard or mouse on the computer and no touch on the panel; looked up four
    // times a second, not every frame.
    private const long NobodyAfterMs = 120_000;
    private long _idleCheckAt;
    private bool _idleNow;

    private bool NobodyThere()
    {
        if (_opt.IdleFps <= 0 || _opt.IdleFps >= _opt.TargetFps) return _idleNow = false;
        long t = Environment.TickCount64;
        if (t - _idleCheckAt < 250) return _idleNow;
        _idleCheckAt = t;
        long touchAgo = t - Volatile.Read(ref _lastTouchTick);
        return _idleNow = touchAgo >= NobodyAfterMs && Native.InputIdleMs() >= NobodyAfterMs;
    }

    private unsafe void FrameLoop(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        double frameMs = 1000.0 / _opt.TargetFps;
        double next = 0;
        using var hiRes = new HiResTimer();

        // Going quiet for 4s trips the device's own inbound-read timeout (see
        // readExact in the firmware), which tears the TCP link down and
        // reconnects — forcing a full repaint that, if it lands mid-frame, is
        // the most likely source of the tearing/"lines" seen after a
        // reconnect. Both a static desktop and the OSD being held open to
        // browse the menu go quiet for far longer than that, so a periodic
        // zero-strip frame keeps the socket active without touching the
        // picture: the firmware's handleFrame() already handles strips=0 by
        // doing nothing but acking, since it was written to tolerate a frame
        // whose encode happened to find no dirty tiles.
        const double IdleKeepaliveMs = 1500;
        const int HeldPollMs = 20;
        double lastSentMs = sw.Elapsed.TotalMilliseconds;

        double lastSweepMs = 0;   // UDP only, see the sweep below
        int    sweepRow = 0;

        long statAt = 0;
        int  statFrames = 0;
        long statBytes = 0;
        long statStrips = 0;
        long statJpeg = 0;
        int  statFilm = 0;   // frames that carried the film rectangle
        // What the frame rate is actually waiting on, per stats window: time
        // spent held at the flow-control gate (the panel hasn't acked yet —
        // its buffers are full or it is still drawing), and captures that
        // found nothing new (the source itself presented no new image).
        double gateMs = 0, gateSince = -1;
        int statNoChange = 0;
        // How often the desktop itself was redrawn, from DXGI's own count —
        // the ceiling on distinct frames there is to send, whatever our rate.
        int presentsAt = 0;
        int PresentsDelta()
        {
            if (_source is not DuplicationSource d) return 0;
            int n = d.PresentsSeen - presentsAt;
            presentsAt = d.PresentsSeen;
            return n;
        }
        double worstMs = 0;

        bool Send(int stripCount, int len, double at)
        {
            _tx[0] = Proto.MsgFrame;
            uint seq = ++_sentSeq;
            Volatile.Write(ref _sendTick[seq & 63], Environment.TickCount64);
            BinaryPrimitives.WriteUInt32LittleEndian(_tx.AsSpan(1, 4), seq);
            BinaryPrimitives.WriteUInt16LittleEndian(_tx.AsSpan(5, 2), (ushort)stripCount);
            BinaryPrimitives.WriteUInt32LittleEndian(_tx.AsSpan(7, 4), (uint)len);
            if (len > 0) _enc.Payload.CopyTo(_tx.AsSpan(11));

            try
            {
                // One write per frame. Split writes would let Nagle interleave
                // a partial frame with the next one's header and stall for an
                // ACK in the middle of a picture.
                long w0 = Environment.TickCount64;
                lock (_tx) _stream.Write(_tx, 0, 11 + len);
                long w1 = Environment.TickCount64;
                Volatile.Write(ref _lastTxTick, w1);
                // A write that blocks means the kernel could not take the bytes: the send
                // buffer is full because the panel is not acknowledging (or not reading).
                if (w1 - w0 >= 1000)
                    Console.WriteLine($"\n  [diag] zapis {11 + len} B do panelu trwal {w1 - w0} ms; w locie {_sentSeq - _ackedSeq}");
                lastSentMs = at;
                return true;
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                // TODO(diagnostics): temporary, tracking down an unexplained
                // reconnect loop — remove once root-caused.
                Console.WriteLine($"\n  [diag] FrameLoop zapis nie powiodl sie: {e.GetType().Name}: {e.Message}");
                return false;
            }
        }

        while (!ct.IsCancellationRequested && _client.Connected)
        {
            Volatile.Write(ref _loopTick, Environment.TickCount64);

            // The transport only ever changes here, between two frames.
            if (_udpOffer is not null && !_udpActive) ActivateUdp();
            else if (_udpActive && _udp!.Engine.IsFailed(UdpLink.NowUs()))
                FallBackToTcp("brak potwierdzen panelu przez 3 s");
            else if (!_udpActive && _udpRetryAt != 0 && _udpPanelPort != 0 && Environment.TickCount64 >= _udpRetryAt)
            {
                _udpRetryAt = 0;
                OfferUdp(_udpPanelPort);   // taken up by ActivateUdp on the next pass
            }
            // A minute of UDP without a fall-back: the next one waits only 5 s again.
            if (_udpActive && _udpRetries > 0 && Environment.TickCount64 - _udpSinceMs > 60_000)
                _udpRetries = 0;
            bool udp = _udpActive;
            if (_udp is { } link) link.Idle = _paused;

            double now = sw.Elapsed.TotalMilliseconds;

            // With the stream held there is nothing to pace, so this comes ahead of the schedule.
            // A repaint left owing rows when the hold began stays owing, and the rule below would
            // keep the deadline at "now": a loop going flat out to send nothing, one whole core
            // for as long as the scanner page is open.
            if (_paused)
            {
                // The plugs' day and month are counted while the screen is out too (it can stay out all night).
                PowerScreen.KeepRunning();
                // Nothing is being captured, but the device's timeout doesn't
                // know that — it only sees a socket that stopped talking.
                if (now - lastSentMs >= IdleKeepaliveMs && !Send(0, 0, now)) break;
                Thread.Sleep(HeldPollMs);
                next = sw.Elapsed.TotalMilliseconds;
                continue;
            }

            if (now < next)
            {
                // Slept to the frame's time on the high-resolution timer (6.12: the spin below took a
                // third of this loop's processor time - every wait at the flow-control gate is one).
                // Without that timer, as before: sleep in whole milliseconds and spin the remainder,
                // since Thread.Sleep's resolution is a scheduler tick, and rounding a 33 ms period up
                // to the next tick is what turns a steady 30 fps into a visibly uneven 25.
                if (!hiRes.Sleep((long)((next - now) * 1000)))
                {
                    int ms = (int)(next - now) - 1;
                    if (ms > 0) Thread.Sleep(ms);
                    while (sw.Elapsed.TotalMilliseconds < next) Thread.SpinWait(60);
                }
                now = sw.Elapsed.TotalMilliseconds;
            }
            // A repaint still owing rows goes out as fast as the device will
            // ack it, rather than one 16 KB piece per send interval. Flow
            // control still applies (see the _sentSeq/_ackedSeq gate below),
            // so this can't outrun the panel — it only stops the server
            // idling between pieces of a picture the user is waiting to see.
            //
            // Otherwise the next deadline follows the schedule, not the moment
            // this iteration happened to wake. Counting from "now" added every
            // wake-up's lateness to the period that followed it, and with the
            // default ~15.6 ms scheduler tick a Sleep(24) can return at 31:
            // 25 fps asked for, ~21.7 measured, panel and link both idle. A
            // late frame is now made up on the next one; only when a whole
            // interval has been lost does the schedule restart from here, so
            // a stall can't turn into a burst of frames back to back.
            if (_enc.RepaintPending) next = now;
            else
            {
                // Nobody at the computer or the panel: the mirror at Options.IdleFps (7.12).
                double periodMs = _screen == PanelScreens.Monitor && NobodyThere() ? 1000.0 / _opt.IdleFps : frameMs;
                next = Math.Max(next, now - periodMs) + periodMs;
            }

            // The OSD closing (or any setting that invalidates the reference
            // frame) can leave frames that were already in flight when it
            // opened permanently un-acked — see the note next to
            // _resumeAckReset. Catching up here, on the thread that owns
            // _sentSeq, is what keeps flow control below from wedging shut
            // for the rest of the connection.
            if (_resumeAckReset)
            {
                _resumeAckReset = false;
                _ackedSeq = _sentSeq;
            }

            // Flow control: at most _opt.InFlight frames awaiting an ack. The
            // window bounds throughput at (frames in flight x bytes per frame)
            // per round trip, and that round trip is this link's real limit —
            // not a steady figure but one that swings from ~90 ms to 445+ ms
            // under load. A depth chosen on a calm measurement (2, then 3,
            // neither moving the needle at the time) later measured stuck
            // waiting on the panel's own ack 88-93% of the time, on a desktop
            // that was barely changing at all: the round trip had grown past
            // what that depth could ride out. 6 rides out the variance seen
            // since; it costs latency on a touchscreen if that round trip
            // stays long, but a slow, laggy picture beats one that mostly
            // isn't arriving. Skipping without encoding leaves _prev
            // untouched, so the next frame's diff simply covers both changes
            // — no resync needed.
            //
            // Over UDP the gate is the engine's: room in its window and no backlog of datagrams
            // still waiting for their turn on the wire. Tiles that do not fit simply stay dirty.
            // A full window holds back the tiles, not the film: busy content beside a film (a
            // window streaming text) used to stall the film with the tiles, at ~12 fps (27.11).
            bool filmOnly = udp && _enc.FilmActive && !_udp!.Engine.CanAccept() && _udp.Engine.FilmOnlyRoom();
            if (!filmOnly && (udp ? !_udp!.Engine.CanAccept() : _sentSeq - _ackedSeq >= (uint)_opt.InFlight))
            {
                if (gateSince < 0) gateSince = now;
                // Held shut this long, send a keepalive anyway. Every other
                // branch here has one — paused, no picture, nothing changed —
                // this one didn't, on the reasoning that an ack was always
                // close behind. It measured otherwise: touch and drag load
                // the device's own uplink (its acks share one small queue
                // with its touch reports — see upQ in the firmware), and a
                // round trip that spikes past a few hundred ms empties this
                // gate slower than assumed. Either holds it shut past 4 s,
                // and with no send of any kind in this branch, that silence
                // was indistinguishable from a dead link to the device's own
                // 4 s read timeout, which then closed the connection outright
                // — measured as sessions dying exactly there whenever the
                // user was actively touching the panel.
                if (now - lastSentMs >= IdleKeepaliveMs && !Send(0, 0, now)) break;
                // Re-check in a moment rather than after another full send
                // interval. The ack that clears this gate lands at some
                // arbitrary point inside that interval, and sleeping through
                // the remainder of it before even looking cost most of the
                // gap between the configured rate and the rate actually
                // achieved — 25 fps asked for, 18 delivered, with the panel
                // drawing every frame it was sent and idle most of the time.
                next = sw.Elapsed.TotalMilliseconds + 2;
                continue;
            }

            double t0 = sw.Elapsed.TotalMilliseconds;

            var monitorRect = _monitor.Bounds;
            // The request counted before the screen is read: OptScreen sets the screen first, so the count never runs ahead.
            int screenReq = Volatile.Read(ref _screenReq);
            int screen = _screen;
            if (screen != _lastScreen || screenReq != _screenReqSeen)
            {
                // Another screen (or the same one asked for again, the panel having been elsewhere meanwhile): nothing of the
                // old picture is left on the panel, and a film found in it ends (27.11: a corner of the weather screen stayed
                // on the mirror).
                _swFrom = _lastScreen;
                _lastScreen = screen;
                _screenReqSeen = screenReq;
                MarkScreen(screen);
                _swT0 = Volatile.Read(ref _screenAskedTs);
                _swMarkMs = _swT0 != 0 ? MsSince(_swT0) : 0;
                _swRenderMs = -1; _swFirstMs = -1; _swBytes = 0; _swFrames = 0;
                _swSkipMs = _skipWasteMs; _skipWasteMs = 0;
                _enc.ResetFilm();
                _forceFull = true;
                if (_screens.LupaOn)
                {
                    // The lupa of the panel's own screens stays with its screen (13.12): off, the icon as the new one has it.
                    _screens.LupaOff();
                    short z;
                    lock (_viewLock) z = (short)Math.Round(_zoom * 100);
                    Confirm(Proto.OptZoom, screen == PanelScreens.Monitor ? z : (short)100);
                }
                _ovSent = null;   // the panel dropped its bubble overlay with its waterfalls
            }
            // The plugs' readings are counted all the time (the day's and month's energy), shown on screen 3.
            PowerScreen.KeepRunning();
            if (screen is PanelScreens.Power or PanelScreens.Settings) PowerScreen.Load();
            // The scanner's state on every screen: the loudspeaker icon and the bubble need it.
            ScannerScreen.WantState();
            ScannerScreen.PanelWaterfall = !_opt.Rotate90;
            if (ScannerScreen.CardMuted is bool cardMuted && cardMuted != _muteShown)
            {
                _muteShown = cardMuted;
                Confirm(Proto.OptMuteAll, (short)(cardMuted ? 1 : 0));
            }
            // The scanner page went from its radios to the buffer or back: the panel keeps its
            // waterfalls from tiles for 3 s after their last row, so everything again after that.
            long modeAt = ScannerScreen.ModeChangedAt;
            if (!_panelWfView && modeAt != _modeSeen && Environment.TickCount64 - modeAt > 3300)
            {
                _modeSeen = modeAt;
                if (screen == PanelScreens.Scanner) _forceFull = true;
            }
            if (screen != PanelScreens.Aprs) LeaveAprsWaterfall();   // the panel forgot it with its screen
            if (screen >= PanelScreens.Scanner)
            {
                // One of the panel's own screens, drawn here instead of the monitor.
                if (screen == PanelScreens.Weather) WeatherPages.Want(_opt.WeatherIndex);
                if (screen == PanelScreens.Camera) CameraScreen.Want();
                if (screen == PanelScreens.Aprs)
                {
                    AprsScreen.Want();   // the APRS screen (13.12): its data and spectrum only while shown
                    SendAprsWaterfall();   // before the picture: it is black where the panel draws
                }
                if (screen == PanelScreens.Power) PowerScreen.Want();   // a finger held on the Prusa card's list (12.12)
                if (screen == PanelScreens.Scanner)
                {
                    ScannerScreen.Want();
                    CheckScannerLayout(now);   // before the waterfalls: the reset must go ahead of the new layout's picture
                    SendWaterfallRows();
                }
                else CheckScannerLayout(now);
                long renderTs = Stopwatch.GetTimestamp();
                _screens.Render(screen, out var screenPx);
                if (_swT0 != 0 && _swRenderMs < 0) _swRenderMs = MsSince(renderTs);
                // Right after the picture: the mark on the panel's spectrum in the column of the tick just drawn on the
                // scale, ahead of that picture's tiles by a few milliseconds instead of a frame (3.12).
                if (screen == PanelScreens.Scanner) SendSpecLines();
                ProcessScreen(screenPx);
                lock (_geomLock)
                {
                    _geomSrc = new Native.RECT { Right = Proto.W, Bottom = Proto.H };
                    _geomDst = _geomSrc;
                }
            }
            else if (!_source.Capture(monitorRect, ViewRect(monitorRect), _scale))
            {
                // No picture at all — duplication lost to a locked screen or a
                // mode switch, or none delivered yet this session. The device
                // still needs to hear from us: this path used to skip the
                // keepalive entirely, so a locked screen went silent and the
                // panel's 4 s read timeout closed the link, over and over —
                // measured as sessions ending exactly 4 s after they began.
                if (now - lastSentMs >= IdleKeepaliveMs && !Send(0, 0, now)) break;
                // Come back soon, not after a whole send interval — but not
                // instantly either: a lost duplication fails without waiting
                // on the acquire timeout, and retrying every millisecond
                // would just burn a core until the screen is unlocked.
                next = sw.Elapsed.TotalMilliseconds + 5;
                continue;
            }
            else
            {
                lock (_geomLock)
                {
                    _geomSrc = _source.LastSrc;
                    _geomDst = _source.LastDst;
                }
                _proc.Process(_source.Pixels, _cur);
                // The view stopped moving: its film ends, the picture goes sharp again (tiles).
                SettleView();
            }

            // The scanner's bubbles: a channel found, for a few seconds, on every screen but settings -
            // one per radio, one under the other; in the lupa (3.12, user: "na wszystkich planszach")
            // one line each inside its strip, side by side - the waterfall under it is the panel's own.
            // On the scanner's radios top right as on the mirror (4.12, user: "w panelu skanera daj dymki z prawej
            // jak na mirrorze"): the panel keeps them on top of its own spectrum and waterfall (its overlay, below);
            // a panel without that has them top left, where the picture is the server's.
            int bubbleMode = -1;
            // A message to the own station in APRSBox (13.12): a blue bubble for 30 s on every screen but settings and
            // APRS (that one has its own count), first - the scanner's after it.
            var pops = _opt.ScanPopS > 0 ? ScannerScreen.Pops(_opt.ScanPopS * 1000L) : new List<ScannerScreen.PopInfo>();
            if (screen != PanelScreens.Aprs && AprsData.MessagePops(30_000) is { Count: > 0 } msgPops) pops = msgPops.Concat(pops).ToList();
            if (screen != PanelScreens.Settings && pops.Count > 0)
            {
                bubbleMode = screen == PanelScreens.Scanner && ScannerScreen.WaterZoom ? ScanBubble.LupaStrip
                    : screen == PanelScreens.Scanner && ScannerScreen.BufferMode ? ScanBubble.CornerBelow
                    : screen == PanelScreens.Scanner ? (_panelOverlay || !ScannerScreen.PanelWaterfall ? ScanBubble.Corner : ScanBubble.ScannerRadios)
                    : screen == PanelScreens.Camera ? ScanBubble.TopLeft : ScanBubble.Corner;
                ScanBubble.Apply(pops, bubbleMode, _cur, _proc.SoftRgb, _proc.Lut);
                // Drawn over the processed picture: the next frame makes these places again from the source.
                for (int k = 0; k < ScanBubble.PlacedCount; k++) _proc.Redo(ScanBubble.Placed(k));
            }

            // The panel in a browser (12.12, PanelWeb): the picture as it goes to the panel, before it is turned; the
            // bubbles on it now (13.12: the page draws the APRS waterfall itself and leaves them uncovered).
            PanelWeb.Bubbles = bubbleMode >= 0 ? Enumerable.Range(0, ScanBubble.PlacedCount).Select(ScanBubble.Placed).ToArray()
                                               : Array.Empty<System.Drawing.Rectangle>();
            PanelWeb.Frame(_cur);

            // The panel upside down: the whole picture turned by 180 degrees (the panel turns its bar,
            // its touch and the waterfall rows itself). Standing upright: scaled and turned.
            if (_opt.Rotate90) Portrait(_cur, _proc.SoftRgb);
            else if (_opt.Rotate180) Turn180(_cur, _proc.SoftRgb);
            if (_opt.Rotate90 || _opt.Rotate180) _proc.Invalidate();   // turned in place, as above

            // The scanner cards' bubbles over the panel's own waterfall: taken from the finished picture.
            if (_panelOverlay)
                SendBubbleOverlay((screen == PanelScreens.Scanner && bubbleMode == ScanBubble.Corner && ScannerScreen.PanelWaterfall)
                                  || (screen == PanelScreens.Aprs && _aprsWf > 0 && bubbleMode == ScanBubble.Corner));   // over the APRS waterfall too (13.12)

            // A wholly black capture is indistinguishable from a real black
            // desktop in the stream, but it reaches the panel as a
            // full-screen change — and a full-screen change is delivered in
            // 16 KB pieces, top row band first, so it arrives looking like a
            // black bar wiping down the screen. Worth knowing whether that is
            // the desktop actually going black or the capture handing back an
            // empty frame, and the two are only separable here.
            bool allBlack = true;
            for (int i = 0; i < _cur.Length; i += 97)   // sparse probe; a real
            {                                           // frame fails it fast
                if (_cur[i] != 0) { allBlack = false; break; }
            }
            if (allBlack && !_wasBlack)
                Console.WriteLine($"\n  [diag] przechwycono calkowicie czarna klatke");
            _wasBlack = allBlack;

            if (gateSince >= 0) { gateMs += now - gateSince; gateSince = -1; }

            // The panel went to another screen while this picture was being drawn for the one before (13.12, user: "zawias to
            // połowa ekranu w skanerze a połowa w aprs. po przejściu z jednego ekranu na ekran aprs"): it is not sent. It used to
            // take the new screen's whole-picture flag (_forceFull, set by OptScreen meanwhile) and the panel, the APRS screen's
            // kept picture just put back, took it for the new screen's picture and painted the scanner over half of it. The next
            // pass draws the new screen at once. What still slips through (the switch landing during the encode) carries the
            // old screen's number and the panel drops it (ScreenMark).
            if (_screen != screen)
            {
                _skipWasteMs += sw.Elapsed.TotalMilliseconds - t0;   // drawn for nothing (the switch's timing line)
                next = sw.Elapsed.TotalMilliseconds;
                continue;
            }
            if (udp) _udp!.Engine.ScreenMark = screen;

            bool full = _forceFull;
            _forceFull = false;
            if (udp)
            {
                // Tiles whose datagram was lost are re-encoded from what is on screen now.
                _udp!.Engine.TakeForced(_enc);
                // And one row of tiles a second, whatever else is going on (a full cycle in 15 s):
                // the panel acknowledges a datagram once it holds it, not once it has drawn it, so
                // a rectangle it could not decode would otherwise stay wrong until the source
                // happens to change there. Cheap insurance against a divergence nothing else noticed.
                if (now - lastSweepMs >= 1000)
                {
                    lastSweepMs = now;
                    _enc.ForceRow(sweepRow);
                    sweepRow = (sweepRow + 1) % Proto.TilesY;
                }
            }
            // FILM datagrams only over UDP: on TCP (or with --no-film) a film goes the old way.
            // JPEG (film, video strips) only where something moves like video: the mirror and the camera. The panel's
            // own screens stay lossless (3.12: the lupa's moving gold tick and the strip's text came out smeared).
            bool lossyScreen = screen is PanelScreens.Monitor or PanelScreens.Camera;
            _enc.LossyAllowed = lossyScreen;
            // (13.12: film while the APRS map moved and the panel's off-screen composing were tried and taken back at the
            // user's word - "przywróć pierwotną metodę, nic lepiej nie jest".)
            // (13.12: a JPEG burst of the map coming on show was tried too - "nie widzę różnicy", taken back; the panel keeps
            // the APRS screen's last picture instead and puts it back at once - firmware screenSet.)
            _enc.FilmEnabled = udp && _film is not null && _panelFilm && lossyScreen;
            // Captured as often as the desktop changes (--fps 60), so a film frame goes out the
            // moment it shows; the tiles still go at most 30 times a second, changes adding up.
            bool tileDue = !udp || full || _enc.RepaintPending || now - _lastTileMs >= 1000.0 / 30 - 2;
            _enc.FramesPerSecond = _opt.TargetFps;
            _enc.Encode(_cur, _prev, full, _proc.SoftRgb, tiles: !filmOnly && tileDue);
            if (!filmOnly && tileDue) _lastTileMs = now;
            if (_enc.FilmEvent is { } filmEvent) Console.WriteLine($"\n  [film] {filmEvent}");

            // The film rectangle first, so the tiles' datagram can close the frame; without tiles
            // the film's last datagram closes it.
            int filmBytes = 0;
            if (udp && _enc.FilmActive && _enc.FilmMoved)
            {
                _film!.Fast = _enc.ForceFilm;   // the view moving: softer, smaller frames (see FilmCoder.Fast)
                filmBytes = _film.Submit(_proc.SoftRgb, _enc.FilmTx0, _enc.FilmTy0, _enc.FilmTw, _enc.FilmTh,
                                         _udp!.Engine, endsFrame: _enc.StripCount == 0,
                                         all: _enc.FilmFull, changed: _enc.FilmBandChanged);
                statFilm++;
                if (_enc.ForceFilm && filmBytes > 0) { _forcedFrames++; _forcedBytes += filmBytes; }
            }

            if (_enc.StripCount == 0 && filmBytes == 0)
            {
                statNoChange++;
                // Nothing changed. Still worth a zero-strip keepalive once
                // the idle interval above has passed.
                if (now - lastSentMs >= IdleKeepaliveMs && !Send(0, 0, now)) break;
                continue;
            }

            int len = _enc.PayloadLength;
            if (udp)
            {
                if (_enc.StripCount > 0)
                {
                    _enc.GetStrips(_strips);
                    // The repaint flag on a whole picture too (13.12): the panel, having put the APRS screen's kept picture
                    // back, drops what is still on the way from the screen before until the new screen's picture comes.
                    _udp!.Engine.Submit(_enc.Payload, _strips, _enc.RepaintPending || full);
                    if (_swT0 != 0)
                    {
                        _swBytes += len;
                        _swFrames++;
                        if (_swFirstMs < 0) _swFirstMs = MsSince(_swT0);
                        if (!_enc.RepaintPending)
                        {
                            Console.WriteLine($"\n  [ekran] {_swFrom}->{screen}: znacznik po {_swMarkMs:F0} ms" +
                                              (_swSkipMs > 0 ? $" (klatka starego ekranu wyrzucona, {_swSkipMs:F0} ms)" : "") +
                                              $", rysowanie {_swRenderMs:F0} ms, pierwsza klatka {_swFirstMs:F0} ms," +
                                              $" caly obraz {MsSince(_swT0):F0} ms ({_swFrames} klatek, {_swBytes / 1024} kB)");
                            _swT0 = 0;
                        }
                    }
                }
                // TCP carries only its own keepalive now (the panel's read timeout is still 4 s),
                // and the send time it resets is the one the keepalive check above looks at.
                if (now - lastSentMs >= IdleKeepaliveMs && !Send(0, 0, now)) break;
            }
            else if (!Send(_enc.StripCount, len, now)) break;

            double dt = sw.Elapsed.TotalMilliseconds - t0;
            if (dt > worstMs) worstMs = dt;
            statFrames++;
            statBytes += (udp ? 0 : 11) + len + filmBytes;
            statStrips += _enc.StripCount;
            statJpeg += _enc.JpegCount;

            long elapsed = (long)sw.Elapsed.TotalMilliseconds;
            if (elapsed - statAt >= 1000)
            {
                double secs = (elapsed - statAt) / 1000.0;
                string gauge = ($"{statFrames / secs,5:F1} fps wys.  " +
                              $"{_deviceFps10 / 10.0,5:F1} fps na panelu  " +
                              $"{statBytes / secs / 1024,6:F0} kB/s  " +
                              $"{statStrips / Math.Max(1, statFrames),4} paskow/klatke  " +
                              $"jpeg {100 * statJpeg / Math.Max(1, statStrips),3}%{(_enc.VideoMode ? " [film]" : "       ")}  " +
                              $"max {worstMs,4:F1} ms  " +
                              $"czeka na panel {100 * gateMs / (secs * 1000),3:F0}%  " +
                              $"bez zmian {statNoChange / secs,4:F1}/s  " +
                              $"Windows rysuje {PresentsDelta() / secs,4:F1}/s  " +
                              $"panel gubil {Interlocked.Exchange(ref _refreshRequests, 0)}" +
                              (_idleNow && _screen == PanelScreens.Monitor ? $"  nikogo nie ma: lustro {_opt.IdleFps} kl./s" : "") +
                              (_enc.FilmActive
                                  ? $"  FILM {statFilm / secs,4:F1}/s [{_enc.FilmTx0},{_enc.FilmTy0} {_enc.FilmTw}x{_enc.FilmTh}] q{_film!.Quality} kod {_film.LastEncodeMs,4:F1} ms (max {_film.MaxEncodeMs,4:F1})"
                                  : "") +
                              (udp ? $"  {UdpStatText(_udp!.Engine)}   " : "   "));
                Console.Write("\r  " + gauge);
                // The live gauge never reaches log.txt (see FileTeeWriter); the server runs hidden,
                // so its latest line is also kept in gauge.txt for whoever measures.
                try { File.WriteAllText(GaugePath, $"{DateTime.Now:HH:mm:ss} {gauge}\n"); } catch { }
                statAt = elapsed;
                statFrames = 0;
                statBytes = 0;
                statStrips = 0;
                statJpeg = 0;
                statFilm = 0;
                if (_film is not null) _film.MaxEncodeMs = 0;
                worstMs = 0;
                gateMs = 0;
                statNoChange = 0;
            }
        }
    }

    // ---------------------------------------------------------------- inbound

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var one = new byte[1];
        var buf = new byte[16];
        var touchBuf = new byte[255 * 5];
        var touchSet = new (int Id, int X, int Y)[Proto.TouchMax];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _stream.ReadExactlyAsync(one, ct);
                Volatile.Write(ref _lastRxTick, Environment.TickCount64);
                switch (one[0])
                {
                    case Proto.MsgAck:
                        await _stream.ReadExactlyAsync(buf.AsMemory(0, 8), ct);
                        uint acked = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(0, 4));
                        // An ack for a frame this session never sent is left
                        // over from the device's previous connection (it was
                        // still draining frames when the link dropped). Taken
                        // at face value it would put _ackedSeq ahead of
                        // _sentSeq, and the unsigned in-flight count in the
                        // frame loop would wrap to billions — flow control
                        // shut for good, the server silent, the panel's 4 s
                        // read timeout ending the session.
                        if (acked <= _sentSeq) _ackedSeq = acked;
                        _deviceFps10 = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(6, 2));
                        break;

                    case Proto.MsgTouch:
                        // The CYD's single resistive touch; this panel never sends it.
                        await _stream.ReadExactlyAsync(buf.AsMemory(0, 7), ct);
                        break;

                    case Proto.MsgTouches:
                    {
                        await _stream.ReadExactlyAsync(buf.AsMemory(0, 2), ct);
                        byte tflags = buf[0];
                        int tn = buf[1];
                        if (tn > 0) await _stream.ReadExactlyAsync(touchBuf.AsMemory(0, tn * 5), ct);
                        if (_opt.Rotate90)
                            for (int i = 0; i < tn; i++)
                            {
                                int o = i * 5;
                                var (lx, ly) = FromPortrait(BinaryPrimitives.ReadUInt16LittleEndian(touchBuf.AsSpan(o + 1, 2)),
                                                            BinaryPrimitives.ReadUInt16LittleEndian(touchBuf.AsSpan(o + 3, 2)));
                                BinaryPrimitives.WriteUInt16LittleEndian(touchBuf.AsSpan(o + 1, 2), (ushort)lx);
                                BinaryPrimitives.WriteUInt16LittleEndian(touchBuf.AsSpan(o + 3, 2), (ushort)ly);
                            }
                        if (WebGestureHolds)
                        {
                            // Two fingers in the browser: the page lifted the panel's finger when its second one came - not a
                            // tap, not a click; whatever that finger began is withdrawn, the rest dropped till the fingers part.
                            if (_webCancelDue)
                            {
                                _webCancelDue = false;
                                if (_screen != PanelScreens.Monitor) ScreenTouch(false, 0, 0, true);
                                else if (!_scannerOpen) TouchInjector.Apply(ReadOnlySpan<(int, int, int)>.Empty, true);
                            }
                            break;
                        }
                        int k = 0;
                        for (int i = 0; i < tn && k < touchSet.Length; i++)
                        {
                            int o = i * 5;
                            var (dx, dy) = PanelToDesktop(BinaryPrimitives.ReadUInt16LittleEndian(touchBuf.AsSpan(o + 1, 2)),
                                                          BinaryPrimitives.ReadUInt16LittleEndian(touchBuf.AsSpan(o + 3, 2)));
                            touchSet[k++] = (touchBuf[o], (int)Math.Floor(dx), (int)Math.Floor(dy));
                        }
                        Interlocked.Increment(ref _touchTotal);
                        Volatile.Write(ref _lastTouchTick, Environment.TickCount64);
                        if (_screen != PanelScreens.Monitor)
                        {
                            // One of the panel's own screens: a tap or a swipe works it.
                            ScreenTouch(tn > 0, tn > 0 ? BinaryPrimitives.ReadUInt16LittleEndian(touchBuf.AsSpan(1, 2)) : 0,
                                        tn > 0 ? BinaryPrimitives.ReadUInt16LittleEndian(touchBuf.AsSpan(3, 2)) : 0,
                                        (tflags & Proto.TouchesCancel) != 0);
                            break;
                        }
                        // Nothing reaches Windows while the scanner page covers the picture.
                        if (!_scannerOpen)
                            TouchInjector.Apply(touchSet.AsSpan(0, k), (tflags & Proto.TouchesCancel) != 0);
                        break;
                    }

                    case Proto.MsgView:
                        await _stream.ReadExactlyAsync(buf.AsMemory(0, 7), ct);
                    {
                        int vcx = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(1, 2));
                        int vcy = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(3, 2));
                        int vd = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(5, 2));
                        if (_opt.Rotate90)
                        {
                            (vcx, vcy) = FromPortrait(vcx, vcy);
                            vd = (int)Math.Round(vd / PortraitS);
                        }
                        HandleView(buf[0], vcx, vcy, vd);
                    }
                        break;

                    case Proto.MsgOpt:
                        await _stream.ReadExactlyAsync(buf.AsMemory(0, 3), ct);
                        HandleOption(buf[0], BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(1, 2)));
                        break;

                    case Proto.MsgPing:
                        break;

                    case Proto.MsgUdpHello:
                        await _stream.ReadExactlyAsync(buf.AsMemory(0, 2), ct);
                        OfferUdp(BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(0, 2)));
                        break;

                    case Proto.MsgScanCmd:
                        await _stream.ReadExactlyAsync(buf.AsMemory(0, 1), ct);
                        _scanner?.Command(buf[0]);
                        break;

                    case Proto.MsgDiag:
                        await _stream.ReadExactlyAsync(buf.AsMemory(0, 5), ct);
                        byte reason = buf[0];
                        uint diagValue = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(1, 4));
                        if (reason == LinkDropReason)
                        {
                            Console.WriteLine($"  panel: poprzednia sesja zakonczona, powod: {DropReasonText((byte)diagValue)}");
                        }
                        else if (reason == WifiRejoinReason)
                        {
                            Console.WriteLine($"  panel: nie widzial serwera {diagValue / 1000.0:0} s mimo WiFi 'connected', " +
                                               "polaczyl sie z WiFi od nowa i znalazl serwer");
                        }
                        else if (reason == SelfRestartReason)
                        {
                            Console.WriteLine($"  panel: zrestartowal sie sam po {diagValue / 1000.0:0} s bez serwera");
                        }
                        else if (reason == BrownoutsReason)
                        {
                            Console.WriteLine($"  panel: {diagValue & 0xFF} restart(y) przez spadek napiecia pod rzad, ostatni przerwal etap: " +
                                               $"{BootStageText((diagValue >> 8) & 0xFF)}; przed startem odczekal {diagValue >> 16} s (lagodny start)");
                        }
                        else if (reason == ShortSessionsReason)
                        {
                            Console.WriteLine($"  panel: {diagValue} sesji pod rzad umarlo w kilka sekund, mimo ze WiFi.status() caly czas " +
                                               "pokazywal 'connected'");
                        }
                        else
                        {
                            Console.WriteLine($"  panel: WiFi bylo offline {diagValue / 1000.0:0.0}s (powod: {WifiReasonText(reason)})");
                        }
                        break;

                    default:
                        Console.WriteLine($"\n  nieznana wiadomosc 0x{one[0]:X2} — zamykam sesje");
                        return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is EndOfStreamException or IOException or ObjectDisposedException)
        {
            // TODO(diagnostics): temporary, tracking down an unexplained
            // reconnect loop — remove once root-caused.
            Console.WriteLine($"\n  [diag] ReadLoop zakonczyl sie: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// A canvas point (what the panel showed there) as a desktop point, through the geometry of
    /// the last captured frame. Points in a letterbox bar land on the nearest edge of the picture.
    /// </summary>
    /// <summary>
    /// The scanner screen's waterfalls, over TCP: the panel scrolls and draws them. Rows and the lupa's
    /// picture come as codes (OxideLook); a panel that keeps coded waterfalls (OPT_WFCODES, 3.12) gets
    /// them as they are plus each waterfall's colour table (MSG_WFLUT) whenever it changes - a new floor
    /// or contrast is then 512 bytes and a redraw from the panel's memory -, an older one gets pixels.
    /// </summary>
    // ---- the waterfalls' own TCP writer (3.12, user: "artefakty przy wczytywaniu ekranów, teraz na suwakach"):
    // a whole lupa picture is 288 KB on the panel's slow TCP (~1.5 s) and the frame loop used to wait for
    // the write - no tiles meanwhile - and the reset of the old layout (MSG_WFRESET) went behind it, so the
    // levels bar's tiles, sent after 0.2 s over UDP, met a panel still keeping the cards' waterfalls (they
    // reach under the bar) and were dropped. Now waterfall messages queue for a thread of their own, in
    // order; the reset is queued before the new layout's picture, and the whole picture goes 150 ms after
    // the reset has actually been written. ----
    private readonly System.Collections.Concurrent.BlockingCollection<byte[]> _wfOut = new();
    private Thread? _wfWriter;
    private long _wfResetWrittenAt;      // TickCount64 when the writer wrote the last MSG_WFRESET
    private bool _resetRepaintDue;

    private void WfSend(byte[] m, bool row = false)
    {
        // A stalled link: rows can go (the next ones follow), tables, pictures and resets not.
        if (row && _wfOut.Count > 300) return;
        if (_wfWriter is null)
            lock (_wfOut)   // the APRS rows come from the capture thread too (13.12)
                if (_wfWriter is null)
                {
                    _wfWriter = new Thread(WfWriterLoop) { IsBackground = true, Name = "wf-tcp" };
                    _wfWriter.Start();
                }
        _wfOut.Add(m);
    }

    private void WfWriterLoop()
    {
        try
        {
            foreach (var m in _wfOut.GetConsumingEnumerable(_cts.Token))
            {
                lock (_tx) _stream.Write(m);
                if (m.Length == 1 && m[0] == Proto.MsgWfReset) Interlocked.Exchange(ref _wfResetWrittenAt, Environment.TickCount64);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    /// <summary>
    /// The scanner screen's layout changed (lupa on / off, its view, the buffer page): the panel keeps the
    /// old waterfall rectangles from the tiles 3 s longer - a panel that knows MSG_WFRESET is told to drop
    /// them (queued ahead of the new layout's waterfalls) and gets the whole picture 150 ms after the reset
    /// went out; an older one gets it now and 3.3 s later. Off the scanner screen nothing (the panel forgot
    /// them itself when its screen changed).
    /// </summary>
    private void CheckScannerLayout(double now)
    {
        int layout = ScannerScreen.LayoutVersion;
        long modeAt = ScannerScreen.ModeChangedAt;
        if (layout != _scanLayout || modeAt != _modeSeenReset)
        {
            bool first = _scanLayout == -1;
            _scanLayout = layout;
            _modeSeenReset = modeAt;
            if (!first && _screen == PanelScreens.Scanner)
            {
                if (_panelWfView) { _resetRepaintDue = true; WfSend(new[] { Proto.MsgWfReset }); _ovSent = null; }
                else { _forceFull = true; _layoutRepaintAt = now + 3300; }
            }
        }
        long written = Interlocked.Read(ref _wfResetWrittenAt);
        if (_resetRepaintDue && written != 0 && Environment.TickCount64 >= written + 150)
        {
            _resetRepaintDue = false;
            Interlocked.Exchange(ref _wfResetWrittenAt, 0);
            if (_screen is PanelScreens.Scanner or PanelScreens.Aprs) _forceFull = true;
        }
        if (_layoutRepaintAt > 0 && now >= _layoutRepaintAt)
        {
            _layoutRepaintAt = 0;
            if (_screen == PanelScreens.Scanner) _forceFull = true;
        }
    }

    private void SendWaterfallRows()
    {
        bool coded = _panelWfCodes;
        ScannerScreen.PanelCodes = coded;
        ScannerScreen.PanelView = _panelWfView;
        ScannerScreen.PanelStores = _panelWfStores;
        ScannerScreen.PanelSpec = _panelSpec;
        ScannerScreen.PanelDash = _panelDash;
        if (coded)
        {
            // The lupa opened from the panel's store: its table forced, the panel draws it from memory.
            bool showStore = ScannerScreen.TakeStoreShow();
            foreach (var (wr, radio, keepOnly) in ScannerScreen.ActiveWaterfalls())
                SendWfLut(wr, radio, force: showStore && !keepOnly && (wr.X & 0xF000) != 0, keepOnly);
        }
        // Two fingers zooming the lupa: the panel stretches what it keeps (a few bytes, many times a second).
        if (_panelWfView && ScannerScreen.TakeView(out var vr, out int va, out int vb))
        {
            var mv = new byte[13];
            mv[0] = Proto.MsgWfView;
            BinaryPrimitives.WriteUInt16LittleEndian(mv.AsSpan(1, 2), (ushort)vr.X);
            BinaryPrimitives.WriteUInt16LittleEndian(mv.AsSpan(3, 2), (ushort)vr.Y);
            BinaryPrimitives.WriteInt32LittleEndian(mv.AsSpan(5, 4), va);
            BinaryPrimitives.WriteInt32LittleEndian(mv.AsSpan(9, 4), vb);
            WfSend(mv);
        }
        // The lupa's whole waterfall first, when it is due.
        if (ScannerScreen.TakeImage(out var ir, out var img, out int imgRadio))
        {
            byte[] mi;
            if (coded)
            {
                SendWfLut(ir, imgRadio, force: true);
                mi = new byte[9 + img.Length];
                mi[0] = Proto.MsgWfImage8;
                img.CopyTo(mi, 9);
            }
            else
            {
                var lut = WfLut565(imgRadio);
                mi = new byte[9 + img.Length * 2];
                mi[0] = Proto.MsgWfImage;
                for (int i = 0; i < img.Length; i++) { mi[9 + 2 * i] = lut[2 * img[i]]; mi[10 + 2 * i] = lut[2 * img[i] + 1]; }
            }
            BinaryPrimitives.WriteUInt16LittleEndian(mi.AsSpan(1, 2), (ushort)ir.X);
            BinaryPrimitives.WriteUInt16LittleEndian(mi.AsSpan(3, 2), (ushort)ir.Y);
            BinaryPrimitives.WriteUInt16LittleEndian(mi.AsSpan(5, 2), (ushort)ir.Width);
            BinaryPrimitives.WriteUInt16LittleEndian(mi.AsSpan(7, 2), (ushort)ir.Height);
            WfSend(mi);
        }
        while (ScannerScreen.TakeRow(out var r, out var row, out bool clear, out int radio, out bool storeOnly))
        {
            byte[] m;
            if (coded)
            {
                SendWfLut(r, radio, force: false, keepOnly: storeOnly);
                m = new byte[9 + row.Length];
                m[0] = Proto.MsgWfLine8;
                row.CopyTo(m, 9);
            }
            else
            {
                var lut = WfLut565(radio);
                m = new byte[9 + row.Length * 2];
                m[0] = Proto.MsgWfLine;
                for (int i = 0; i < row.Length; i++) { m[9 + 2 * i] = lut[2 * row[i]]; m[10 + 2 * i] = lut[2 * row[i] + 1]; }
            }
            BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(1, 2), (ushort)r.X);
            BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(3, 2), (ushort)r.Y);
            BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(5, 2), (ushort)r.Width);
            // The height's top bit: clear the rectangle before this row (the lupa showing something
            // else, 2.12; the panel's firmware from 2.12 on reads it, an older one would reject the row).
            // Bit 14 (stores, 3.12): kept current on the panel, not drawn (not on show).
            BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(7, 2), (ushort)(r.Height | (clear ? 0x8000 : 0) | (storeOnly ? 0x4000 : 0)));
            WfSend(m, row: true);
        }
        // The spectrum lines go after the screen is drawn (SendSpecLines in the frame loop): the tuned frequency's mark
        // in them takes its column from the picture's tick.
    }

    /// <summary>The spectrum lines due, for the panel to draw (MSG_SPECLINE), in the panel's brightness.</summary>
    private void SendSpecLines()
    {
        if (!_panelSpec) return;
        double k = _proc.Brightness / 100.0;
        foreach (var m in ScannerScreen.TakeSpecLines())
        {
            var b = new List<byte>(40 + m.Rows.Length * 2) { Proto.MsgSpecLine };
            void U16(int v) { b.Add((byte)v); b.Add((byte)(v >> 8)); }
            void Rgb(System.Drawing.Color c) { b.Add((byte)Math.Round(c.R * k)); b.Add((byte)Math.Round(c.G * k)); b.Add((byte)Math.Round(c.B * k)); }
            U16(m.Rect.X); U16(m.Rect.Y); U16(m.Rect.Width); U16(m.Rect.Height);
            Rgb(m.Line); Rgb(m.Top); Rgb(m.Bottom); Rgb(m.Grid);
            b.Add((byte)m.GridRows.Length);
            foreach (var g in m.GridRows) U16(g);
            b.Add((byte)m.Marks.Length);
            foreach (var (x, col, w) in m.Marks) { U16(x); Rgb(col); b.Add(w); }
            foreach (var y in m.Rows) U16(y);
            WfSend(b.ToArray(), row: true);
        }
    }

    // ---- the scanner cards' bubbles on the panel's own waterfall (4.12, user: "w panelu skanera daj dymki z prawej jak
    // na mirrorze"): the panel draws its spectrum lines and waterfalls over the picture there and keeps the tiles out,
    // so the bubbles at the top right go to it as an overlay (MSG_OVERLAY) it keeps on top while the waterfall moves on
    // underneath. The picture is the finished frame's own pixels where the bubbles are (brightness, contrast, upside
    // down all done), queued with the waterfalls (after a reset of their layout). Sent when it changes, and again every
    // 5 s while shown in case the panel dropped it unseen (the same picture again changes nothing there). ----
    private volatile bool _panelOverlay;
    private byte[]? _ovSent;      // the overlay the panel holds (null: none)
    private long _ovSentAt;
    private bool _ovTurned;

    private void SendBubbleOverlay(bool want)
    {
        if (_ovTurned != _opt.Rotate180) { _ovTurned = _opt.Rotate180; _ovSent = null; }   // the panel forgot it when it turned
        byte[]? m = want ? BuildOverlay() : null;
        long now = Environment.TickCount64;
        if (m is null)
        {
            if (_ovSent is null) return;
            _ovSent = null;
            var none = new byte[13];   // w 0: none
            none[0] = Proto.MsgOverlay;
            WfSend(none);
            return;
        }
        if (_ovSent is not null && now - _ovSentAt < 5000 && m.AsSpan().SequenceEqual(_ovSent)) return;
        _ovSent = m;
        _ovSentAt = now;
        WfSend(m);
    }

    /// <summary>MSG_OVERLAY with the bubbles the last ScanBubble.Apply drew, from the finished picture, or null.</summary>
    private byte[]? BuildOverlay()
    {
        int n = ScanBubble.PlacedCount;
        if (n == 0) return null;
        var u = ScanBubble.Placed(0);
        for (int k = 1; k < n; k++) u = System.Drawing.Rectangle.Union(u, ScanBubble.Placed(k));
        u.Intersect(new System.Drawing.Rectangle(0, 0, Proto.W, Proto.H));
        if (u.IsEmpty) return null;
        bool turned = _opt.Rotate180;
        // Upside down the picture is turned already: the rectangle at the other corner, read from there.
        int x0 = turned ? Proto.W - u.Right : u.X, y0 = turned ? Proto.H - u.Bottom : u.Y;
        var b = new List<byte>(13 + u.Width * u.Height / 2) { Proto.MsgOverlay };
        void U16(int v) { b.Add((byte)v); b.Add((byte)(v >> 8)); }
        U16(x0); U16(y0); U16(u.Width); U16(u.Height);
        b.AddRange(new byte[4]);   // the runs' length, below
        int runStart = b.Count;
        int run = 0;
        int runColor = -1;   // -1: not the bubble
        void Flush()
        {
            if (run == 0) return;
            if (runColor < 0) U16(0x8000 | run);
            else { U16(run); U16(runColor); }
            run = 0;
        }
        for (int py = y0; py < y0 + u.Height; py++)
            for (int px = x0; px < x0 + u.Width; px++)
            {
                int lx = turned ? Proto.W - 1 - px : px, ly = turned ? Proto.H - 1 - py : py;
                bool solid = false;
                for (int k = 0; k < n && !solid; k++) solid = ScanBubble.Solid(k, lx, ly);
                int c = -1;
                if (solid)
                {
                    c = _cur[py * Proto.W + px];
                    if (c == Proto.OverlayKey) c ^= 0x0100;   // a hair off the colour the panel reads as "not the bubble"
                }
                if (c != runColor || run == 0x7FFF) { Flush(); runColor = c; }
                run++;
            }
        Flush();
        BinaryPrimitives.WriteUInt32LittleEndian(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(b).Slice(runStart - 4, 4), (uint)(b.Count - runStart));
        return b.ToArray();
    }

    // ---- the APRS screen's audio waterfalls drawn by the panel (13.12, user: "wodospad audio przycina, mógłby chodzić
    // płynnie"; OPT_WFCODES 7): as the scanner's coded waterfalls - a colour table (the raduga palette times the picture's
    // brightness), the whole waterfall when it comes on show, then one row of codes a line (16 a second, ~13 KB/s for the
    // big one instead of its whole picture 8 times a second). Off it (another tab, a station's card, no audio): MSG_WFRESET,
    // and the whole picture once that is written - the rectangle takes the tiles again at once. ----
    private volatile bool _panelWfAprs;
    private int _aprsWf = -1;      // the waterfall the panel draws there now (AprsScreen.PanelWf; 0 none, -1 not on that screen)
    private long _aprsWfRow;       // its last row sent (AprsAudio.RowCount)
    // The rows go from the capture thread the moment they are made (13.12, user: still not smooth - at the frame loop's
    // 30 a second a row waited 0-33 ms, so 16 rows a second came unevenly); the state above is shared, under this.
    private readonly object _aprsLock = new();
    private Action? _aprsHook;

    private void SendAprsWaterfall()
    {
        int want = _panelWfAprs && !_opt.Rotate90 && !_screens.LupaOn ? AprsScreen.WantPanelWf : 0;   // under the lupa: in the picture
        lock (_aprsLock)
        {
            if (want != _aprsWf)
            {
                if (_aprsWf > 0) { _resetRepaintDue = true; WfSend(new[] { Proto.MsgWfReset }); _ovSent = null; }
                _aprsWf = want;
                if (want > 0) SendAprsImage(want);
            }
            AprsScreen.PanelWf = want;
            if (want <= 0) return;
            SendAprsLut(AprsScreen.PanelWfRect(want), force: false);
            SendAprsRows();
        }
        _aprsHook ??= AprsLineCame;
        AprsAudio.LineHook = _aprsHook;
    }

    /// <summary>A row made (the capture thread): to the panel now.</summary>
    private void AprsLineCame()
    {
        if (_cts.IsCancellationRequested)
        {
            if (AprsAudio.LineHook == _aprsHook) AprsAudio.LineHook = null;
            return;
        }
        lock (_aprsLock) if (_aprsWf > 0) SendAprsRows();
    }

    /// <summary>The rows the panel has not had yet (all of it again when behind more than it shows). Under _aprsLock.</summary>
    private void SendAprsRows()
    {
        int want = _aprsWf;
        bool big = want == 2;
        var r = AprsScreen.PanelWfRect(want);
        long n = AprsAudio.RowCount;
        if (n - _aprsWfRow > r.Height) { SendAprsImage(want); return; }   // behind more than it shows: all of it again
        for (long i = _aprsWfRow + 1; i <= n; i++)
        {
            if (AprsAudio.Row(big, i) is not { } row) continue;
            var m = new byte[9 + row.Length];
            m[0] = Proto.MsgWfLine8;
            BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(1, 2), (ushort)r.X);
            BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(3, 2), (ushort)r.Y);
            BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(5, 2), (ushort)r.Width);
            BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(7, 2), (ushort)r.Height);
            row.CopyTo(m, 9);
            WfSend(m, row: true);
        }
        _aprsWfRow = n;
    }

    /// <summary>APRS waterfall k (1 small, 2 big) whole: its colours, then its codes, the newest row on top.</summary>
    private void SendAprsImage(int k)
    {
        var r = AprsScreen.PanelWfRect(k);
        SendAprsLut(r, force: true);
        var img = AprsAudio.Image(k == 2, out _aprsWfRow);
        var m = new byte[9 + img.Length];
        m[0] = Proto.MsgWfImage8;
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(1, 2), (ushort)r.X);
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(3, 2), (ushort)r.Y);
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(5, 2), (ushort)r.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(7, 2), (ushort)r.Height);
        img.CopyTo(m, 9);
        WfSend(m);
    }

    /// <summary>Not on the APRS screen: nothing to send (the panel forgot its waterfalls with the screen), drawn here next time.</summary>
    private void LeaveAprsWaterfall()
    {
        if (_aprsWf == -1) return;
        lock (_aprsLock) _aprsWf = -1;
        AprsScreen.PanelWf = 0;
        if (AprsAudio.LineHook == _aprsHook) AprsAudio.LineHook = null;
    }

    /// <summary>
    /// The panel changed screens (13.12, user: "zawias to połowa ekranu w skanerze a połowa w aprs. po przejściu z jednego
    /// ekranu na ekran aprs"). Measured: the scanner's waterfall rows still waiting in _wfOut (up to 300, seconds of them on a
    /// busy link) kept coming after the switch, the panel drew them on the APRS screen and kept its tiles out of there for
    /// 3 s after the last one. Now the APRS waterfall stops first (its rows come from the capture thread), what still waits
    /// is thrown away, and a mark (MSG_OPTACK OPT_SCREEN) goes ahead of everything for the new screen through the same queue:
    /// the panel draws no waterfall, spectrum line or bubble message between its switch and this mark. Frame loop only.
    /// </summary>
    private void MarkScreen(int screen)
    {
        LeaveAprsWaterfall();
        while (_wfOut.TryTake(out _)) { }
        // A reset thrown away with them: the new screen's whole picture (forced with the switch) covers its repaint.
        _resetRepaintDue = false;
        // So may a colour table have been: every waterfall's goes again (the capture thread no longer sends, see above).
        _wfLutSent.Clear();
        var m = new byte[4];
        m[0] = Proto.MsgOptAck;
        m[1] = Proto.OptScreen;
        BinaryPrimitives.WriteInt16LittleEndian(m.AsSpan(2, 2), (short)screen);
        WfSend(m);
    }

    /// <summary>The APRS waterfall's colours (as SendWfLut): when they change (the brightness), when forced, every 2 s anyway.</summary>
    private void SendAprsLut(System.Drawing.Rectangle rect, bool force)
    {
        double k = _proc.Brightness / 100.0;
        var lut = new byte[512];
        for (int c = 0; c < 256; c++)
        {
            int v = AprsAudio.Rgb(c);
            int r8 = (int)Math.Round(((v >> 16) & 0xFF) * k), g8 = (int)Math.Round(((v >> 8) & 0xFF) * k), b8 = (int)Math.Round((v & 0xFF) * k);
            int o = ((r8 >> 3) << 11) | ((g8 >> 2) << 5) | (b8 >> 3);
            lut[2 * c] = (byte)(o >> 8);
            lut[2 * c + 1] = (byte)o;
        }
        long now = Environment.TickCount64;
        var key = (rect.X, rect.Y);
        // Unchanged: again only every 30 s (the panel redraws the whole waterfall on every table).
        if (!force && _wfLutSent.TryGetValue(key, out var last) && now - last.At < 30_000 && last.Lut.AsSpan().SequenceEqual(lut)) return;
        _wfLutSent[key] = (lut, now);
        var m = new byte[5 + lut.Length];
        m[0] = Proto.MsgWfLut;
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(1, 2), (ushort)rect.X);
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(3, 2), (ushort)rect.Y);
        lut.CopyTo(m, 5);
        WfSend(m);
    }

    private volatile bool _panelWfCodes, _panelWfView, _panelWfStores, _panelSpec, _panelDash;
    // The colour table last sent for each coded waterfall (by its corner), and when.
    private readonly Dictionary<(int X, int Y), (byte[] Lut, long At)> _wfLutSent = new();

    /// <summary>Radio r's waterfall colours as RGB565 big-endian, 2 bytes per code, through the picture's curve.</summary>
    private byte[] WfLut565(int radio)
    {
        // The palette's own colours (3.12, user: "nie umiem ustawić takiego samego widoku jak w Oxide",
        // "bazowy widok niech będzie lepszy"): not through the panel picture's contrast / gamma, which bent
        // the waterfall away from Oxide's whatever the floor and contrast. Its brightness yes (then: "jest
        // jaśniejszy niż w Oxide") - the panel's backlight is only on or off, so that % is the one
        // brightness the whole glass has, the waterfall included.
        var argb = OxideLook.LutArgb(radio);
        double k = _proc.Brightness / 100.0;
        var b = new byte[512];
        for (int c = 0; c < 256; c++)
        {
            int v = argb[c];
            int r8 = (int)Math.Round(((v >> 16) & 0xFF) * k), g8 = (int)Math.Round(((v >> 8) & 0xFF) * k), b8 = (int)Math.Round((v & 0xFF) * k);
            int o = ((r8 >> 3) << 11) | ((g8 >> 2) << 5) | (b8 >> 3);
            b[2 * c] = (byte)(o >> 8);
            b[2 * c + 1] = (byte)o;
        }
        return b;
    }

    /// <summary>The colour table of the coded waterfall in rect, when it changed (a slider, the palette,
    /// the picture's curve), when forced, or every 2 s anyway (a panel that restarted has grey).</summary>
    private void SendWfLut(System.Drawing.Rectangle rect, int radio, bool force, bool keepOnly = false)
    {
        var lut = WfLut565(radio);
        long now = Environment.TickCount64;
        var key = (rect.X, rect.Y);
        if (!force && _wfLutSent.TryGetValue(key, out var last) && now - last.At < 2000 && last.Lut.AsSpan().SequenceEqual(lut)) return;
        _wfLutSent[key] = (lut, now);
        var m = new byte[5 + lut.Length];
        m[0] = Proto.MsgWfLut;
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(1, 2), (ushort)rect.X);
        // y's top bit (stores): a waterfall not on show - the panel keeps the table, draws nothing.
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(3, 2), (ushort)(rect.Y | (keepOnly ? 0x8000 : 0)));
        lut.CopyTo(m, 5);
        WfSend(m);
    }

    // ---------------------------------------------------------------- the settings screen
    // Values are sliders (27.11, user: "suwaki wszedzie, a nie procenty"), on / off rows buttons.
    private volatile bool _panelStats = true;
    private int _slideRow = -1, _slideShown = int.MinValue;   // the slider under the finger, where its thumb is
    private bool _scrolling, _scrollBar;                       // the settings list follows the finger
    private bool _listTouch;                                   // a finger while a drop-down list is open (2.12)
    private bool _priceSlide;                                  // the power screen's price slider under the finger
    private int _scanSlide = -1;                               // the lupa's slider under the finger (ScannerScreen.SliderAt)
    private bool _vfoTouch;                                    // a finger by the lupa's red line (ScannerScreen.VfoDown)
    private int _scanLayout = -1;                              // ScannerScreen.LayoutVersion last seen
    private double _layoutRepaintAt;                           // when to send the whole picture again after a layout change
    private long _modeSeenReset = long.MinValue;               // ScannerScreen.ModeChangedAt last seen by CheckScannerLayout
    private int _scroll0;

    /// <summary>A row's value: a slider's own value (where the finger holds it), a button row's option.</summary>
    private int SettingValue(int row) => row == _slideRow && _slideShown != int.MinValue ? _slideShown : row switch
    {
        0 => _opt.AutoOffMin,
        1 => TouchInjector.MouseMode ? 1 : 0,
        2 => _opt.DarkTheme ? 1 : 0,
        3 => _proc.Sharpen,
        4 => _panelStats ? 1 : 0,
        5 => _proc.Brightness,
        6 => _proc.Contrast,
        7 => _proc.Gamma,
        8 => _opt.ScanPopS,
        9 => RotationCode,
        10 => (int)Math.Round(_opt.PricePln * 100),
        11 => _opt.WeatherDark ? 1 : 0,
        _ when row >= PanelScreens.PlugRow0 && PowerScreen.AllPlugs is { } all && row - PanelScreens.PlugRow0 < all.Count
            => all[row - PanelScreens.PlugRow0].Id == PanelScreens.PendingDelete ? 0 : PowerScreen.PositionOf(all[row - PanelScreens.PlugRow0].Id),
        _ => 0,
    };

    /// <summary>For the web page (SettingsWeb): a row's value, and a row set as a finger would.</summary>
    internal int WebValue(int row) => SettingValue(row);
    private readonly object _webLock = new();
    internal void WebSet(int row, int value)
    {
        var rows = PanelScreens.SettingRows;
        if (row < 0 || row >= rows.Length) return;
        lock (_webLock)
        {
            if (rows[row].Options is null) SetSlider(row, Math.Clamp(value, rows[row].Min, rows[row].Max), true, fromPanel: false);
            else if (value >= 0 && value < rows[row].Options!.Length && value != SettingValue(row)) ApplySetting(row, value);
        }
    }

    /// <summary>
    /// A plug put at a place on the power screen (1 = top left, 5 = first of the second row), or
    /// hidden (0): the others close up behind it; the order kept in the options.
    /// </summary>
    private void PlacePlug(string id, int place)
    {
        var shown = PowerScreen.ShownIds;
        shown.Remove(id);
        _opt.HiddenPlugs.Remove(id);
        if (place <= 0) _opt.HiddenPlugs.Add(id);
        else shown.Insert(Math.Clamp(place - 1, 0, shown.Count), id);
        // Those on show as they stand now, then the hidden ones in their old order.
        var order = new List<string>(shown);
        foreach (var o in _opt.PlugOrder)
            if (!order.Contains(o)) order.Add(o);
        if (!order.Contains(id)) order.Add(id);
        _opt.PlugOrder = order;
        PowerScreen.Hidden = new HashSet<string>(_opt.HiddenPlugs);
        PowerScreen.Order = new List<string>(order);
    }

    /// <summary>
    /// "usuń" below a plug's places (12.12, user: "do ws serwer dobuduj usuwanie gniazdek, jak są pozycje - to
    /// na dole na liście pozycji daj usuń"): the plug off the power screen and out of the options (its place,
    /// hidden, what hangs on it goes to the wall); the poller puts it in usuniete.json - its energy and 24 h kept
    /// there, so it can be brought back - and is started anew without it ('usun &lt;id&gt;').
    /// </summary>
    private void DeletePlug(string id, string name)
    {
        if (id is PowerScreen.UpsId or PowerScreen.PrusaId) return;   // the UPS's tile: no Tuya plug to delete (12.12), only hidden
        _opt.HiddenPlugs.Remove(id);
        _opt.PlugOrder.Remove(id);
        var parents = new Dictionary<string, string>(_opt.PlugParents);
        parents.Remove(id);
        foreach (var k in parents.Where(kv => kv.Value == id).Select(kv => kv.Key).ToList()) parents.Remove(k);
        _opt.PlugParents = parents;
        _opt.Save();
        PowerScreen.Hidden = new HashSet<string>(_opt.HiddenPlugs);
        PowerScreen.Order = new List<string>(_opt.PlugOrder);
        PowerScreen.Parents = new Dictionary<string, string>(parents);
        PowerScreen.Forget(id);
        Task.Run(() => PowerScreen.RestartPoller("usun " + id));
        Console.WriteLine($"\n  [ustawienia] usunięte gniazdko: {name}");
    }

    /// <summary>A button on the panel's settings screen: applied here, and the panel told what changed.</summary>
    private void ApplySetting(int row, int option)
    {
        switch (row)
        {
            case 1:
                TouchInjector.SetMouseMode(option == 1);
                Confirm(Proto.OptTouchMode, (short)option);
                break;
            case 2:
                // The whole panel light or dark: its own screens here, its bar on the panel.
                _opt.DarkTheme = option == 1;
                _opt.Save();
                Confirm(Proto.OptDark, (short)option);
                break;
            case 11:
                _opt.WeatherDark = option == 1;
                _opt.Save();
                break;
            case 4:
                _panelStats = option == 1;
                Confirm(Proto.OptStats, (short)option);
                break;
            case 9:
                // Upside down / portrait: the picture turned here, the bar (and upside down, touch) on the panel.
                if (RotationCode == option) return;
                _opt.Rotate180 = option == 1;
                _opt.Rotate90 = option == 2;
                _opt.Save();
                Confirm(Proto.OptRotate, (short)option);
                _enc.ResetFilm();
                _forceFull = true;
                break;
            default:
                return;
        }
        Console.WriteLine($"\n  [ustawienia] {PanelScreens.SettingRows[row].Label}: {PanelScreens.SettingRows[row].Show(option)}");
    }

    /// <summary>
    /// A slider moved. While the finger holds it only the thumb and its value move; the picture
    /// changes once, when the finger lifts (commit) - 27.11 every step repainted the whole picture
    /// and the bar, dozens of times a second ("artefakty, ekran mruga").
    /// </summary>
    private void SetSlider(int row, int v, bool commit, bool fromPanel = true)
    {
        if (!commit)
        {
            _slideShown = v;
            return;
        }
        _slideShown = int.MinValue;
        // A plug's "Usunąć …?" answered (12.12): "tak, usuń" deletes it, "nie, zostaw" leaves it as it was.
        if (row >= PanelScreens.PlugRow0 && PowerScreen.AllPlugs is { } pa && row - PanelScreens.PlugRow0 < pa.Count
            && pa[row - PanelScreens.PlugRow0].Id == PanelScreens.PendingDelete)
        {
            var (pid, pname) = pa[row - PanelScreens.PlugRow0];
            PanelScreens.PendingDelete = null;
            if (v == 1) DeletePlug(pid, pname);
            return;
        }
        if (v == SettingValue(row)) return;
        switch (row)
        {
            case 0: _opt.AutoOffMin = v; Confirm(Proto.OptAutoOff, (short)v); break;
            case 3: _proc.Sharpen = v; _opt.Sharpen = _proc.Sharpen; Confirm(Proto.OptSharpen, (short)_proc.Sharpen); break;
            case 5: _proc.Brightness = v; _opt.BrightPct = _proc.Brightness; Confirm(Proto.OptBrightness, (short)_proc.Brightness); break;
            case 6: _proc.Contrast = v; _opt.Contrast = _proc.Contrast; Confirm(Proto.OptContrast, (short)_proc.Contrast); break;
            case 7: _proc.Gamma = v; _opt.Gamma = _proc.Gamma; Confirm(Proto.OptGamma, (short)_proc.Gamma); break;
            case 8: _opt.ScanPopS = v; break;
            case 10: _opt.PricePln = v / 100.0; PowerScreen.Price = _opt.PricePln; break;
            default:
                // A plug's place on the power screen (0 = hidden), or "usuń" below the places (12.12).
                if (row >= PanelScreens.PlugRow0 && PowerScreen.AllPlugs is { } all && row - PanelScreens.PlugRow0 < all.Count)
                {
                    var (id, name) = all[row - PanelScreens.PlugRow0];
                    if (v >= PanelScreens.PlugDeleteValue(all.Count))
                    {
                        // Not yet: the row asks "Usunąć …?" - on the panel with its list open at once.
                        PanelScreens.PendingDelete = id;
                        if (fromPanel) PanelScreens.OpenListAt(row, 0);
                        return;
                    }
                    PlacePlug(id, v);
                }
                else return;
                break;
        }
        _opt.Save();
        Console.WriteLine($"\n  [ustawienia] {PanelScreens.SettingRows[row].Label}: {PanelScreens.SettingRows[row].Show(SettingValue(row))}");
    }

    // ---------------------------------------------------------------- portrait
    // The panel turned 90 degrees clockwise (27.11, user's choice "caly pulpit pomniejszony"): the
    // whole landscape picture scaled to the portrait width (448 of 800: 0.56) and turned, in the
    // middle with black above and below. The panel keeps its layout (its bar, on the top rows, is
    // the user's right side); a point of its canvas (px, cy) is the user's (447 - cy, px).
    private const double PortraitS = (double)Proto.H / Proto.W;
    private const int PortraitImgH = 251;
    private const int PortraitTop = (Proto.W - PortraitImgH) / 2;
    private static int[]? _pIdx, _pSrc;
    private static byte[]? _pFx, _pFy;
    private readonly byte[] _pRgb = new byte[Proto.W * Proto.H * 3];

    private static int RotationCodeOf(Options o) => o.Rotate90 ? 2 : o.Rotate180 ? 1 : 0;
    private int RotationCode => RotationCodeOf(_opt);

    /// <summary>A point of the panel's canvas in portrait, as a point of the landscape picture.</summary>
    private static (int X, int Y) FromPortrait(int x, int y)
    {
        int ux = Proto.H - 1 - y, uy = x - PortraitTop;
        double lx = (ux + 0.5) / PortraitS - 0.5, ly = (uy + 0.5) / PortraitS - 0.5;
        return ((int)Math.Clamp(Math.Round(lx), 0, Proto.W - 1), (int)Math.Clamp(Math.Round(ly), 0, Proto.H - 1));
    }

    private static void BuildPortraitMap()
    {
        var idx = new List<int>(); var src = new List<int>(); var fx = new List<byte>(); var fy = new List<byte>();
        for (int cy = 0; cy < Proto.H; cy++)
            for (int px = 0; px < Proto.W; px++)
            {
                int ux = Proto.H - 1 - cy, uy = px - PortraitTop;
                if (uy < 0 || uy >= PortraitImgH) continue;
                double lx = Math.Clamp((ux + 0.5) / PortraitS - 0.5, 0, Proto.W - 1.001);
                double ly = Math.Clamp((uy + 0.5) / PortraitS - 0.5, 0, Proto.H - 1.001);
                int x0 = (int)lx, y0 = (int)ly;
                idx.Add(cy * Proto.W + px);
                src.Add(y0 * Proto.W + x0);
                fx.Add((byte)Math.Min(255, (int)Math.Round((lx - x0) * 256)));
                fy.Add((byte)Math.Min(255, (int)Math.Round((ly - y0) * 256)));
            }
        _pIdx = idx.ToArray(); _pSrc = src.ToArray(); _pFx = fx.ToArray(); _pFy = fy.ToArray();
    }

    /// <summary>The picture for the panel standing upright: scaled, turned, black above and below.</summary>
    private void Portrait(ushort[] cur, byte[] rgb)
    {
        if (_pIdx is null) BuildPortraitMap();
        Buffer.BlockCopy(rgb, 0, _pRgb, 0, rgb.Length);
        Array.Clear(rgb);
        Array.Clear(cur);
        var idx = _pIdx!; var src = _pSrc!; var fxs = _pFx!; var fys = _pFy!;
        const int Row = Proto.W * 3;
        for (int k = 0; k < idx.Length; k++)
        {
            int d = idx[k], a = src[k] * 3, wx = fxs[k], wy = fys[k];
            int o = d * 3;
            int c565 = 0;
            for (int c = 0; c < 3; c++)
            {
                int top = _pRgb[a + c] * (256 - wx) + _pRgb[a + 3 + c] * wx;
                int bot = _pRgb[a + Row + c] * (256 - wx) + _pRgb[a + Row + 3 + c] * wx;
                int v = (top * (256 - wy) + bot * wy) >> 16;
                rgb[o + c] = (byte)v;
                c565 = c == 0 ? (v >> 3) << 11 : c == 1 ? c565 | ((v >> 2) << 5) : c565 | (v >> 3);
            }
            cur[d] = (ushort)(((c565 & 0xFF) << 8) | (c565 >> 8));
        }
    }

    /// <summary>The picture turned by 180 degrees in place: the RGB565 copy and the 8-bit one.</summary>
    private static void Turn180(ushort[] cur, byte[] rgb)
    {
        Array.Reverse(cur);
        int n = cur.Length;
        for (int i = 0, j = n - 1; i < j; i++, j--)
        {
            int a = i * 3, b = j * 3;
            (rgb[a], rgb[b]) = (rgb[b], rgb[a]);
            (rgb[a + 1], rgb[b + 1]) = (rgb[b + 1], rgb[a + 1]);
            (rgb[a + 2], rgb[b + 2]) = (rgb[b + 2], rgb[a + 2]);
        }
    }

    private System.Drawing.Rectangle[] _exactDone = Array.Empty<System.Drawing.Rectangle>();

    private unsafe void ProcessScreen(int[] px)
    {
        // Process redoes only rows whose source changed; pixels written past it in areas that moved
        // since would otherwise stay in their exact colours (6.12).
        var exact = _screen == PanelScreens.Scanner ? ScannerScreen.ExactAreas : Array.Empty<System.Drawing.Rectangle>();
        if (!exact.AsSpan().SequenceEqual(_exactDone)) { _proc.Invalidate(); _exactDone = exact; }
        fixed (int* p = px) _proc.Process((uint*)p, _cur);
        // Areas in their exact colours, past the picture's curve (3.12): the scanner's waterfall legend is
        // the waterfall's own palette, which the panel draws without the curve too.
        if (_screen != PanelScreens.Scanner) return;
        double k = _proc.Brightness / 100.0;   // the panel's one brightness, as the waterfall's colours take it
        foreach (var r in exact)
            for (int y = Math.Max(0, r.Top); y < Math.Min(Proto.H, r.Bottom); y++)
                for (int x = Math.Max(0, r.Left); x < Math.Min(Proto.W, r.Right); x++)
                {
                    int v = px[y * Proto.W + x];
                    int r8 = (int)Math.Round(((v >> 16) & 0xFF) * k), g8 = (int)Math.Round(((v >> 8) & 0xFF) * k), b8 = (int)Math.Round((v & 0xFF) * k);
                    int c = ((r8 >> 3) << 11) | ((g8 >> 2) << 5) | (b8 >> 3);
                    _cur[y * Proto.W + x] = (ushort)((c >> 8) | ((c & 0xFF) << 8));   // byte-swapped, as Process writes it
                }
    }

    /// <summary>
    /// A finger on one of the panel's own screens (reader thread). A tap (short, in place) or a
    /// swipe is acted on when the finger lifts: on the weather screen a swipe to the left shows
    /// the next template, to the right the previous one, and a tap works as WeatherTap.
    /// </summary>
    // ---- a finger under the lupa of the panel's own screens (13.12, user: "przesuwanie paluchem pod lupą"): moved, it
    // moves the view; a tap works the place under it (as a tap there without the lupa). ----
    private bool _lpDown, _lpPan, _lupaBypass;
    private int _lpX0, _lpY0, _lpVX0, _lpVY0;

    private void LupaTouch(bool down, int x, int y, bool cancel)
    {
        if (down)
        {
            if (!_lpDown)
            {
                _lpDown = true; _lpPan = false;
                _lpX0 = x; _lpY0 = y;
                _lpVX0 = _screens.LupaX; _lpVY0 = _screens.LupaY;
            }
            if (_lpPan || Math.Abs(x - _lpX0) + Math.Abs(y - _lpY0) > 12)
            {
                _lpPan = true;
                _screens.LupaMove(_lpVX0 - (x - _lpX0) / 2, _lpVY0 - (y - _lpY0) / 2);
            }
            return;
        }
        if (!_lpDown) return;
        _lpDown = false;
        if (_lpPan || cancel) return;
        var (mx, my) = _screens.LupaMap(_lpX0, _lpY0);
        _lupaBypass = true;
        try { ScreenTouch(true, mx, my, false); ScreenTouch(false, mx, my, false); }
        finally { _lupaBypass = false; }
    }

    private void ScreenTouch(bool down, int x, int y, bool cancel)
    {
        if (!_lupaBypass && _screens.LupaOn && PanelScreens.LupaScreen(_screen))
        {
            LupaTouch(down, x, y, cancel);
            return;
        }
        long now = Environment.TickCount64;
        if (down)
        {
            if (!_stDown)
            {
                _stDown = true; _stX0 = x; _stY0 = y; _stT0 = now;
                // On a slider of the settings screen the finger moves it from the first touch on;
                // anywhere else there a finger moved up or down scrolls the list (on the scroll bar
                // at the list's own pace).
                _slideRow = _screen == PanelScreens.Settings ? PanelScreens.SliderAt(x, y) ?? -1 : -1;
                _priceSlide = _screen == PanelScreens.Power && PowerScreen.SliderAt(x, y);
                // The lupa's sliders (floor, contrast, the filter's width) follow the finger from the first touch;
                // near its red line a finger held a second moves the frequency.
                _scanSlide = _screen == PanelScreens.Scanner ? ScannerScreen.SliderAt(x, y) : -1;
                _vfoTouch = _scanSlide < 0 && _screen == PanelScreens.Scanner && ScannerScreen.VfoDown(x, y);
                if (_screen == PanelScreens.Scanner) ScannerScreen.PressDown(x, y);
                _scrolling = false;
                if (_screen == PanelScreens.Camera) CameraScreen.Down(x, y);
                if (_screen == PanelScreens.Aprs) AprsScreen.Down(x, y);
                // A finger held still on a file of the Prusa card's list asks to delete it (12.12, PowerScreen.Want).
                if (_screen == PanelScreens.Power) PowerScreen.HoldDown(x, y);
                _scrollBar = (_screen == PanelScreens.Settings && PanelScreens.OnScrollBar(x, y))
                          || (_screen == PanelScreens.Power && PowerScreen.OnViewScrollBar(x, y))
                          || (_screen == PanelScreens.Scanner && ScannerScreen.OnBufScrollBar(x, y));
                _scroll0 = _screen == PanelScreens.Power ? PowerScreen.ViewScroll
                         : _screen == PanelScreens.Scanner ? ScannerScreen.BufScroll : PanelScreens.Scroll;
                // An open drop-down list takes every finger: nothing under it moves or scrolls.
                _listTouch = _screen == PanelScreens.Settings && PanelScreens.OpenList >= 0;
                if (_listTouch) { _slideRow = -1; _scrollBar = false; _scroll0 = PanelScreens.ListScroll; }
                // The button under the finger lit blue while it holds it (12.12, PressLight; the scanner lights its own).
                if (_screen is PanelScreens.Power or PanelScreens.Settings or PanelScreens.Weather or PanelScreens.Camera or PanelScreens.Aprs
                    && _slideRow < 0 && !_priceSlide && !_listTouch && !_scrollBar) PressLight.Down(x, y);
            }
            _stX = x; _stY = y;
            PressLight.Move(x, y);
            PowerScreen.HoldMove(x, y);
            if (_scanSlide >= 0)
            {
                ScannerScreen.Slide(_scanSlide, x, y, false);
                return;
            }
            if (_vfoTouch)
            {
                ScannerScreen.VfoMove(x, y);
                return;
            }
            if (_listTouch)
            {
                // A long list follows a finger moved up or down on it.
                if (PanelScreens.ListScrolls && PanelScreens.InList(_stX0, _stY0) && (_scrolling || Math.Abs(y - _stY0) > 12))
                {
                    _scrolling = true;
                    PanelScreens.ListScroll = _scroll0 - (y - _stY0);
                }
                return;
            }
            // A finger that goes up or down from a slider scrolls the list after all, and the slider
            // stays as it was (27.11: scrolling the settings moved the sharpening by accident).
            if (_slideRow >= 0 && Math.Abs(y - _stY0) > 14 && Math.Abs(y - _stY0) > 2 * Math.Abs(x - _stX0))
            {
                _slideRow = -1;
                _slideShown = int.MinValue;
                _scrolling = true;
            }
            if (_slideRow >= 0) SetSlider(_slideRow, PanelScreens.SliderValueAt(_slideRow, x), false);
            else if (_priceSlide) PowerScreen.SlideTo(x, false);
            else if (_screen == PanelScreens.Settings && (_scrolling || _scrollBar || Math.Abs(y - _stY0) > 12))
            {
                _scrolling = true;
                int dyNow = y - _stY0;
                PanelScreens.Scroll = _scrollBar ? _scroll0 + (int)(dyNow * PanelScreens.ScrollRatio) : _scroll0 - dyNow;
            }
            else if (_screen == PanelScreens.Power && PowerScreen.ViewScrolls &&
                     (_scrolling || _scrollBar || (PowerScreen.InViewScroll(_stX0, _stY0) && Math.Abs(y - _stY0) > 12)))
            {
                // More tiles than fit, or the SUMA card's list of devices (4.12): a finger up or down (or on the bar) scrolls them.
                _scrolling = true;
                int dyNow = y - _stY0;
                PowerScreen.ViewScroll = _scrollBar ? _scroll0 + (int)(dyNow * PowerScreen.ViewScrollRatio) : _scroll0 - dyNow;
            }
            else if (_screen == PanelScreens.Scanner && ScannerScreen.BufListScrolls &&
                     (_scrolling || _scrollBar || (ScannerScreen.InBufList(_stX0, _stY0) && Math.Abs(y - _stY0) > 12)))
            {
                // The buffer's list of transmissions: a finger up or down (or on its bar) scrolls it.
                _scrolling = true;
                int dyNow = y - _stY0;
                ScannerScreen.BufScroll = _scrollBar ? _scroll0 + (int)(dyNow * ScannerScreen.BufScrollRatio) : _scroll0 - dyNow;
            }
            else if (_screen == PanelScreens.Aprs && AprsScreen.Move(x, y)) _scrolling = true;   // the map dragged, a list scrolled (13.12)
            if (_scrolling) PressLight.Cancel();
            return;
        }
        if (!_stDown) return;
        _stDown = false;
        // The camera stops when the finger lifts, whatever else the touch turns out to be; a lit button goes out.
        CameraScreen.Up();
        AprsScreen.Up();
        ScannerScreen.PressUp();
        PowerScreen.HoldUp();
        // A tap keeps its button lit a moment; anything else (a scroll, a cancel, a hold too long for a tap) puts it out.
        if (cancel || _scrolling || now - _stT0 >= 800) PressLight.Cancel(); else PressLight.Up();
        if (_scanSlide >= 0)
        {
            // Where the finger was last is what it chose, even when the touch got cancelled.
            int k = _scanSlide;
            _scanSlide = -1;
            ScannerScreen.Slide(k, _stX, _stY, true);
            return;
        }
        if (_vfoTouch)
        {
            _vfoTouch = false;
            // A finger that took the red line moved the frequency; a short one by it is a plain tap (a double
            // tap there goes back to the cards like anywhere on the lupa's waterfall).
            if (ScannerScreen.VfoUp(_stX, cancel)) return;
        }
        if (_listTouch)
        {
            // A tap on an item sets it and closes the list; a tap beside the list closes it unchanged.
            _listTouch = false;
            if (_scrolling) { _scrolling = false; return; }
            if (cancel) return;
            if (Math.Abs(_stX - _stX0) < 30 && Math.Abs(_stY - _stY0) < 30 && now - _stT0 < 800)
            {
                int listRow = PanelScreens.OpenList;
                if (PanelScreens.ListValueAt(_stX0, _stY0) is { } v)
                {
                    PanelScreens.OpenListAt(-1, 0);
                    SetSlider(listRow, v, true);
                }
                else if (!PanelScreens.InList(_stX0, _stY0)) { PanelScreens.OpenListAt(-1, 0); PanelScreens.PendingDelete = null; }
            }
            return;
        }
        if (_slideRow >= 0)
        {
            int row = _slideRow;
            _slideRow = -1;
            SetSlider(row, PanelScreens.SliderValueAt(row, _stX), true);
            return;
        }
        if (_scrolling) { _scrolling = false; return; }
        if (_priceSlide)
        {
            _priceSlide = false;
            PowerScreen.SlideTo(_stX, true);
            return;
        }
        if (cancel) return;
        int dx = _stX - _stX0, dy = _stY - _stY0;
        if (_screen == PanelScreens.Power)
        {
            if (Math.Abs(dx) < 30 && Math.Abs(dy) < 30 && now - _stT0 < 800) PowerScreen.Tap(_stX0, _stY0);
            return;
        }
        if (_screen == PanelScreens.Camera)
        {
            if (Math.Abs(dx) < 30 && Math.Abs(dy) < 30 && now - _stT0 < 800) CameraScreen.Tap(_stX0, _stY0);
            return;
        }
        if (_screen == PanelScreens.Aprs)
        {
            if (Math.Abs(dx) < 30 && Math.Abs(dy) < 30)
            {
                // Held still (13.12, user: "jeden długi klik ma unzoomować"): on the map, zoom out - the panel sends a
                // finger only after holding it 90 ms itself, so 450 ms here is about 0.55 s on the glass.
                if (now - _stT0 >= 450 && AprsScreen.Hold(_stX0, _stY0)) return;
                if (now - _stT0 < 800) AprsScreen.Tap(_stX0, _stY0);
            }
            return;
        }
        if (_screen == PanelScreens.Settings)
        {
            if (Math.Abs(dx) < 30 && Math.Abs(dy) < 30 && now - _stT0 < 800)
            {
                if (PanelScreens.ListFieldAt(_stX0, _stY0) is { } listRow) PanelScreens.OpenListAt(listRow, SettingValue(listRow));
                else if (PanelScreens.SettingsHit(_stX0, _stY0) is { } hit) ApplySetting(hit.Row, hit.Option);
            }
            return;
        }
        if (_screen == PanelScreens.Scanner)
        {
            if (Math.Abs(dx) < 30 && Math.Abs(dy) < 30 && now - _stT0 < 800) ScannerScreen.Tap(_stX0, _stY0);
            return;
        }
        if (_screen == PanelScreens.Weather)
        {
            if (Math.Abs(dx) >= 100 && Math.Abs(dx) > Math.Abs(dy) * 2)
                _screens.WeatherSwipe(dx < 0 ? +1 : -1);
            else if (Math.Abs(dx) < 30 && Math.Abs(dy) < 30 && now - _stT0 < 800)
            {
                // The weather's own light / dark (its bar) is not the moon's any more (27.11).
                _screens.WeatherTap(_stX0, _stY0);
            }
        }
    }

    /// <summary>For the panel in a browser (PanelWeb, 12.12): what the panel's bar shows, and where the panel is.</summary>
    internal (int Screen, bool Off, bool ScannerPage, bool Dark, bool Muted, bool Zoomed, int Turn, string? Ip) WebState
    {
        get
        {
            double z;
            lock (_viewLock) z = _zoom;
            string? ip = null;
            try { ip = (_client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString(); }
            catch (ObjectDisposedException) { }
            int screen = _screen;
            return (screen, _holdPause, _scannerOpen, _opt.DarkTheme, _muteShown,
                    z > 1.0001 || (screen == PanelScreens.Scanner && ScannerScreen.WaterZoom) || (_screens.LupaOn && PanelScreens.LupaScreen(screen)),
                    _opt.Rotate90 ? 90 : _opt.Rotate180 ? 180 : 0, ip);
        }
    }

    /// <summary>The picture's brightness in % (PanelWeb: the panel's exact colours - waterfalls, spectrum lines - take it too).</summary>
    internal int WebBright => _proc.Brightness;

    // ---- two fingers in the browser (13.12, user: "na mirrorze na www też mają działać gesty dwoma palcami"): the page's
    // two fingers come here straight, as the panel's own MSG_VIEW would (the panel's test finger is one finger only). ----
    private volatile bool _webGest, _webCancelDue;
    private long _webGestAt = long.MinValue / 2;

    /// <summary>A web gesture on, or just over: the panel's touches (its finger the page lifted) are not acted on.</summary>
    private bool WebGestureHolds => _webGest || Environment.TickCount64 - Interlocked.Read(ref _webGestAt) < 700;

    /// <summary>PanelWeb's two fingers: phase ViewBegin / ViewUpdate / ViewEnd, the point between them (the picture's
    /// pixels, 800 x 448) and their distance - zoom on the mirror, the APRS map, the scanner's lupa.</summary>
    internal void WebGesture(byte phase, int cx, int cy, int dist)
    {
        if (phase == Proto.ViewBegin) { _webGest = true; _webCancelDue = true; }
        Interlocked.Exchange(ref _webGestAt, Environment.TickCount64);
        HandleView(phase, cx, cy, dist);
        if (phase == Proto.ViewEnd) _webGest = false;
    }

    /// <summary>PanelWeb's mouse (12.12): on the monitor screen only; x, y = the picture's pixels (800 x 448, as the page shows it).</summary>
    internal bool WebMouse(string kind, double px, double py, int wheel)
    {
        if (_screen != PanelScreens.Monitor || _holdPause) return false;
        var (dx, dy) = PanelToDesktop(px, py);
        TouchInjector.WebMouse(kind, dx, dy, wheel);
        return true;
    }

    /// <summary>The picture's curve (PanelWeb's bar: the firmware draws its bar through it, barLutBuild).</summary>
    internal (int Bright, int Contrast, int Gamma) WebCurve => (_proc.Brightness, _proc.Contrast, _proc.Gamma);

    private (double X, double Y) PanelToDesktop(double px, double py)
    {
        if (_windowMode && MosaicToDesktop(px, py) is { } m) return m;
        if (!_windowMode && CopyToMain(px, py) is { } c) return c;
        Native.RECT src, dst;
        lock (_geomLock) { src = _geomSrc; dst = _geomDst; }
        if (dst.Width <= 0 || dst.Height <= 0 || src.Width <= 0 || src.Height <= 0)
        {
            var b = _monitor.Bounds;
            return (b.Left + b.Width / 2.0, b.Top + b.Height / 2.0);
        }
        double x = Math.Clamp(px, dst.Left, dst.Right - 1) - dst.Left + 0.5;
        double y = Math.Clamp(py, dst.Top, dst.Bottom - 1) - dst.Top + 0.5;
        return (Math.Clamp(src.Left + x * src.Width / dst.Width, src.Left, src.Right - 1),
                Math.Clamp(src.Top + y * src.Height / dst.Height, src.Top, src.Bottom - 1));
    }

    /// <summary>Desktop pixels per canvas pixel with the whole monitor fitted in.</summary>
    private static double FitScale(Native.RECT mon) =>
        Math.Max(mon.Width / (double)Proto.W, mon.Height / (double)Proto.H);

    /// <summary>
    /// The part of the monitor the panel shows: all of it at zoom 1, otherwise a canvas-shaped
    /// piece around the view centre, kept inside the monitor. 1:1 mode has a view of its own.
    /// </summary>
    private Native.RECT ViewRect(Native.RECT monitor)
    {
        // The windows side by side (Mosaic), or the whole monitor with its zoom.
        var mon = monitor;
        var key = (IntPtr.Zero, _windowMode ? 1 : 0, 0);
        if (key != _viewKey)
        {
            // The other mode: the picture is of something else now, not a cut in a film.
            _viewKey = key;
            _enc.ResetFilm();
        }
        if (_source is DuplicationSource ds)
        {
            ds.Pieces = _windowMode ? Mosaic(monitor) : null;
            ds.CursorPieces = CopyCursorPieces();
        }
        double z, cx, cy;
        lock (_viewLock) { z = _zoom; cx = _viewCx; cy = _viewCy; _baseRect = mon; }
        if (_windowMode || z <= 1.0001 || _scale == ScaleMode.OneToOne || mon.Width <= 0 || mon.Height <= 0)
        {
            ResetFilmOnViewChange(mon.Left, mon.Top, mon.Width);
            return mon;
        }
        double s = FitScale(mon) / z;
        double w = Math.Min(Proto.W * s, mon.Width), h = Math.Min(Proto.H * s, mon.Height);
        if (double.IsNaN(cx)) { cx = mon.Left + mon.Width / 2.0; cy = mon.Top + mon.Height / 2.0; }
        // Only centres that keep the view on the monitor (a glide must be able to arrive).
        cx = Mid(cx, mon.Left + w / 2, mon.Right - w / 2);
        cy = Mid(cy, mon.Top + h / 2, mon.Bottom - h / 2);
        long tick = Environment.TickCount64;
        double dt = _glideTick == 0 ? 0 : Math.Clamp((tick - _glideTick) / 1000.0, 0, 0.1);
        _glideTick = tick;
        if (_glideCancel) { _glideCancel = false; _glide = false; }
        // The magnifier follows the pointer: once it has moved and is near an edge of the view,
        // the view is to slide just enough to keep it a margin inside - and glides there, eased and
        // speed-limited (27.11, user: with a finger on the touchpad "zbyt szybko ekran chodzi").
        // A two-finger pan stays put while the pointer does not move.
        if (Native.GetCursorPos(out var pt) && pt.X >= mon.Left && pt.X < mon.Right && pt.Y >= mon.Top && pt.Y < mon.Bottom &&
            (pt.X != _followX || pt.Y != _followY))
        {
            _followX = pt.X; _followY = pt.Y;
            double tx = _glide ? _glideTx : cx, ty = _glide ? _glideTy : cy;
            double mx = w * 0.12, my = h * 0.12;
            if (pt.X < tx - w / 2 + mx) tx = pt.X + w / 2 - mx;
            if (pt.X > tx + w / 2 - mx) tx = pt.X - w / 2 + mx;
            if (pt.Y < ty - h / 2 + my) ty = pt.Y + h / 2 - my;
            if (pt.Y > ty + h / 2 - my) ty = pt.Y - h / 2 + my;
            tx = Mid(tx, mon.Left + w / 2, mon.Right - w / 2);
            ty = Mid(ty, mon.Top + h / 2, mon.Bottom - h / 2);
            if (Math.Abs(tx - cx) > 0.5 || Math.Abs(ty - cy) > 0.5) { _glideTx = tx; _glideTy = ty; _glide = true; }
        }
        if (_glide)
        {
            double ex = _glideTx - cx, ey = _glideTy - cy, dist = Math.Sqrt(ex * ex + ey * ey);
            if (dist <= 0.5) { cx = _glideTx; cy = _glideTy; _glide = false; }
            else
            {
                // Eased (a share of the way each frame), never faster than GlideMaxPanelPxS on the
                // panel, and not crawling either at the end (GlideMinPanelPxS: the blurred moving
                // picture turns sharp only once the view stops).
                double step = Math.Min(dist * (1 - Math.Exp(-dt / GlideTauS)), GlideMaxPanelPxS * s * dt);
                step = Math.Min(dist, Math.Max(step, GlideMinPanelPxS * s * dt));
                cx += ex / dist * step;
                cy += ey / dist * step;
            }
            lock (_viewLock)
            {
                if (_zoom > 1.0001 && !_glideCancel) { _viewCx = cx; _viewCy = cy; }
                else _glide = false;
            }
        }
        int iw = Math.Max(1, (int)Math.Round(w)), ih = Math.Max(1, (int)Math.Round(h));
        int l = (int)Math.Round(Math.Clamp(cx - w / 2, mon.Left, mon.Right - w));
        int t = (int)Math.Round(Math.Clamp(cy - h / 2, mon.Top, mon.Bottom - h));
        l = Math.Clamp(l, mon.Left, mon.Right - iw);
        t = Math.Clamp(t, mon.Top, mon.Bottom - ih);
        ResetFilmOnViewChange(l, t, iw);
        return new Native.RECT { Left = l, Top = t, Right = l + iw, Bottom = t + ih };
    }

    /// <summary>
    /// Two fingers on the panel (reader thread). Spreading them zooms in around the point between
    /// them, which stays under the fingers as they move, so the same gesture also pans; pinching
    /// back to the whole desktop is zoom 1. CALY EKRAN on the panel (ViewReset) jumps straight there.
    /// </summary>
    private void HandleView(byte phase, int cx, int cy, int dist)
    {
        // The scanner screen (2.12): the magnifier = the 2 m waterfall over the whole screen, or back;
        // two fingers on that waterfall zoom and move its frequencies.
        if (_screen == PanelScreens.Scanner)
        {
            bool wasZoom = ScannerScreen.WaterZoom;
            if (phase == Proto.ViewReset) ScannerScreen.ToggleZoom();
            else ScannerScreen.Gesture(phase, cx, cy, dist);
            if (wasZoom != ScannerScreen.WaterZoom) _forceFull = true;
            return;
        }
        // The lupa button on the panel's own screens (13.12): their picture twice as big, a finger moves it.
        if (phase == Proto.ViewReset && PanelScreens.LupaScreen(_screen))
        {
            _screens.LupaToggle();
            Confirm(Proto.OptZoom, (short)(_screens.LupaOn ? 200 : 100));   // the panel lights its lupa icon
            _forceFull = true;
            return;
        }
        // The APRS screen (13.12, user: "zoom dwoma palcami ... usunąć +/-"): two fingers zoom and move its map
        // (under the lupa: where they are on the map itself).
        if (_screen == PanelScreens.Aprs)
        {
            if (_screens.LupaOn) { (cx, cy) = _screens.LupaMap(cx, cy); dist /= 2; }
            AprsScreen.Gesture(phase, cx, cy, dist);
            return;
        }
        if (_screen != PanelScreens.Monitor) return;   // no zoom on the other screens of the panel's own
        Native.RECT mon;
        lock (_viewLock) mon = _baseRect.Width > 0 ? _baseRect : _monitor.Bounds;
        double s0 = FitScale(mon);
        double zMax = Math.Max(1.0, s0 * MaxMagnify);
        short zoom100;
        bool rightClick = false, toggleMode = false;
        _glideCancel = true;   // the fingers (or LUPA) place the view now, not the pointer's glide
        lock (_viewLock)
        {
            switch (phase)
            {
                case Proto.ViewBegin:
                    _gesture = true;
                    _gZoom0 = _zoom;
                    _gDist0 = Math.Max(20, dist);
                    (_gAnchorX, _gAnchorY) = PanelToDesktop(cx, cy);
                    _gTick = Environment.TickCount64;
                    _gCx0 = cx; _gCy0 = cy; _gD0 = dist; _gStray = 0;
                    _gView0 = (_zoom, _viewCx, _viewCy);
                    break;
                case Proto.ViewUpdate:
                    if (!_gesture) break;
                    _gStray = Math.Max(_gStray, Math.Max(Math.Abs(cx - _gCx0) + Math.Abs(cy - _gCy0), Math.Abs(dist - _gD0)));
                    if (_windowMode) break;   // windows side by side: no zoom
                    double z = Math.Clamp(_gZoom0 * Math.Max(20, dist) / _gDist0, 1.0, zMax);
                    double s = s0 / z;
                    _zoom = z;
                    _viewCx = _gAnchorX - (cx - Proto.W / 2.0) * s;
                    _viewCy = _gAnchorY - (cy - Proto.H / 2.0) * s;
                    break;
                case Proto.ViewEnd:
                    if (_gesture && TouchInjector.MouseMode &&
                        Environment.TickCount64 - _gTick <= TwoTapMs && _gStray <= TwoTapStrayPx &&
                        Math.Abs(cx - _gCx0) + Math.Abs(cy - _gCy0) <= TwoTapStrayPx && Math.Abs(dist - _gD0) <= TwoTapStrayPx)
                    {
                        // A two-finger tap on the touchpad: a right click. Whatever the fingers'
                        // jitter did to the view meanwhile is undone.
                        (_zoom, _viewCx, _viewCy) = _gView0;
                        rightClick = true;
                    }
                    _gesture = false;
                    break;
                case Proto.ViewReset:
                    // The right button: LUPA - the monitor pixel for pixel around the pointer,
                    // following it (see ViewRect) - or, zoomed in, CALY EKRAN back to all of it.
                    _gesture = false;
                    if (_zoom <= 1.0001)
                    {
                        _zoom = Math.Max(1.0, s0);
                        if (Native.GetCursorPos(out var lp) && lp.X >= mon.Left && lp.X < mon.Right && lp.Y >= mon.Top && lp.Y < mon.Bottom)
                        { _viewCx = lp.X; _viewCy = lp.Y; }
                        else { _viewCx = mon.Left + mon.Width / 2.0; _viewCy = mon.Top + mon.Height / 2.0; }
                    }
                    else
                    {
                        _zoom = 1.0;
                        _viewCx = _viewCy = double.NaN;
                    }
                    break;
            }
            zoom100 = (short)Math.Round(_zoom * 100);
        }
        if (zoom100 != _zoomSent)
        {
            _zoomSent = zoom100;
            Confirm(Proto.OptZoom, zoom100);
        }
        if (rightClick && !_scannerOpen) TouchInjector.RightClick(_gAnchorX, _gAnchorY);
        if (toggleMode)
        {
            _windowMode = !_windowMode;
            Confirm(Proto.OptViewMode, (short)(_windowMode ? 1 : 0));
            Console.WriteLine(_windowMode ? "\n  [widok] kopia aktywnego okna" : "\n  [widok] caly monitor");
        }
    }

    // ---------------------------------------------------------------- windows side by side
    // The user's choice (27.11): instead of the whole 1920x1080 monitor at 1/2.4, the panel shows
    // copies of the monitor's top windows (up to MosaicMax, most recently used first), each
    // fitted into its own part of the panel (at most MaxMagnify), with the Windows taskbar along
    // the bottom at full size: Start, the running programs, the notification area and the
    // clock. The monitor itself is not touched; a touch lands in the window it was on. A copy is
    // what is on the monitor there, so a window mostly covered by others is left out.
    // CALY EKRAN switches between this and the whole monitor.

    private volatile bool _windowMode = false;   // the whole monitor by default (27.11, user)
    private (IntPtr, int, int) _viewKey;            // the mode the picture was last made in
    private int _followX = int.MinValue, _followY = int.MinValue;   // the pointer the magnifier last followed
    // The magnifier's glide after the pointer (27.11): the view eases to where it should be (time
    // constant GlideTauS) and never moves faster than GlideMaxPanelPxS panel pixels a second.
    private const double GlideTauS = 0.25, GlideMaxPanelPxS = 600, GlideMinPanelPxS = 60;
    private bool _glide;                       // frame-loop thread only
    private double _glideTx, _glideTy;         // where the view centre is gliding to (desktop pixels)
    private long _glideTick;
    private volatile bool _glideCancel;        // two fingers or LUPA moved the view themselves
    private static double Mid(double v, double lo, double hi) => lo > hi ? (lo + hi) / 2 : Math.Clamp(v, lo, hi);
    private (int, int, int) _lastView = (int.MinValue, 0, 0);

    // The top-level window shown at a desktop point, for the film's rules (TileEncoder.WindowAt): looked
    // up in a list of the visible top-level windows, front to back, read again at most every 250 ms
    // (~0.3 ms). Asking WindowFromPoint instead sends a hit-test message to the window's own thread:
    // 0.24 ms a call, and the rules ask for a row of 50 tiles every frame - a quarter of the frame
    // loop's time (6.12, measured; the list gave the same window as WindowFromPoint for all 1400 tiles).
    private readonly List<(nint H, Native.RECT R)> _zWins = new();
    private long _zWinsAt = long.MinValue;
    private Native.EnumWindowsProc? _zWinsProc;

    private nint TopWindowAt(int x, int y)
    {
        long now = Environment.TickCount64;
        if (now - _zWinsAt >= 250)
        {
            _zWinsAt = now;
            _zWins.Clear();
            _zWinsProc ??= (h, _) =>
            {
                if (!Native.IsWindowVisible(h) || Native.IsIconic(h)) return true;
                // On another virtual desktop, or an app's hidden window: not on the screen.
                if (Native.DwmGetWindowAttribute(h, Native.DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0) return true;
                // Click-through overlays: WindowFromPoint looks past them too.
                long ex = (long)Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE);
                if ((ex & Native.WS_EX_TRANSPARENT) != 0 && (ex & Native.WS_EX_LAYERED) != 0) return true;
                if (Native.GetWindowRect(h, out var r) && r.Right > r.Left && r.Bottom > r.Top) _zWins.Add((h, r));
                return true;
            };
            Native.EnumWindows(_zWinsProc, IntPtr.Zero);
        }
        foreach (var (h, r) in _zWins)
            if (x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom) return h;
        return 0;
    }

    // Whether a window is SDR Oxide's (TileEncoder.NoFilmWindow), by its process; each process's
    // name is looked up once (the capture loop asks for a row of tiles every frame).
    private readonly Dictionary<uint, bool> _oxidePid = new();
    private bool IsOxideWindow(nint h)
    {
        Native.GetWindowThreadProcessId(h, out uint pid);
        if (pid == 0) return false;
        if (_oxidePid.TryGetValue(pid, out bool oxide)) return oxide;
        if (_oxidePid.Count > 500) _oxidePid.Clear();
        try
        {
            using var p = Process.GetProcessById((int)pid);
            oxide = p.ProcessName.Equals("sdroxide", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { oxide = false; }
        _oxidePid[pid] = oxide;
        return oxide;
    }

    /// <summary>
    /// The view moved or zoomed (the magnifier, a pinch, CALY EKRAN): the picture is of another
    /// place now, so a film found in the old one ends and its tiles are sent again - 27.11: bands
    /// of the old view stayed on the panel as stripes after the magnifier came on.
    /// </summary>
    private void ResetFilmOnViewChange(int left, int top, int width)
    {
        var v = (left, top, width);
        if (v == _lastView) return;
        bool first = _lastView.Item1 == int.MinValue;
        _lastView = v;
        if (first) return;
        // The view moves (a two-finger zoom or pan, the magnifier following the pointer): the whole
        // picture changes every frame. Sent as film until it settles (27.11: as tiles, a few frames
        // a second - "zoomowanie zacina"), then once more as sharp tiles (the frame loop turns it off).
        if (_enc.FilmEnabled)
        {
            if (!_enc.ForceFilm)
            {
                _forcedSince = Environment.TickCount64;
                _forcedFrames = 0;
                _forcedBytes = 0;
                _forcedThrottled = _film?.Throttled ?? 0;
            }
            _enc.ForceFilm = true;
            _viewMovingUntil = Environment.TickCount64 + 600;
        }
        else _enc.ResetFilm();
    }
    private long _viewMovingUntil, _forcedSince, _forcedBytes, _forcedThrottled;
    private int _forcedFrames;

    /// <summary>
    /// Frame loop: the view has settled - fingers off the glass (a gesture holds the film however
    /// long it pauses: 27.11, a pause of 0.35 s started the sharp repaint of the whole screen and
    /// the next move stalled behind it) and 0.6 s without a change. The film ends; the picture
    /// goes sharp, as tiles.
    /// </summary>
    private void SettleView()
    {
        if (!_enc.ForceFilm || _gesture || Environment.TickCount64 < _viewMovingUntil) return;
        _enc.ForceFilm = false;
        double secs = (Environment.TickCount64 - _forcedSince) / 1000.0;
        if (secs > 0.3)
            Console.WriteLine($"\n  [film] ruch widoku: {_forcedFrames} klatek filmu w {secs:0.0} s ({_forcedFrames / secs:0.0}/s), " +
                              $"srednio {(_forcedFrames > 0 ? _forcedBytes / _forcedFrames / 1024 : 0)} kB na klatke, " +
                              $"wstrzymane budzetem {(_film?.Throttled ?? 0) - _forcedThrottled}");
    }
    private Native.RECT _baseRect;                  // what the zoom works within (under _viewLock)
    private IReadOnlyList<(Native.RECT Src, Native.RECT Dst)>? _mosaic;
    private string _mosaicKey = "", _mosaicCells = "";
    private long _mosaicTick, _mosaicLogTick;
    private int _lastPiece = -1;                    // reader thread: the piece the last touch hit
    private const int MosaicMax = 4;
    private readonly System.Text.StringBuilder _cls = new(64);
    private readonly List<(IntPtr H, Native.RECT R)> _wins = new();
    private readonly bool[] _cover = new bool[48 * 27];
    private Native.RECT _coverMon;

    private static readonly HashSet<string> ShellClasses = new(StringComparer.Ordinal)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW", "Windows.UI.Core.CoreWindow",
        "MultitaskingViewFrame", "XamlExplorerHostIslandWindow", "ForegroundStaging", "TaskListThumbnailWnd",
        "NotifyIconOverflowWindow", "#32768", "tooltips_class32", "TopLevelWindowForOverflowXamlIsland",
        "ApplicationFrameWindow_Hidden",
    };

    private static bool WindowBounds(IntPtr h, Native.RECT mon, out Native.RECT r)
    {
        r = default;
        if (h == IntPtr.Zero || !Native.IsWindowVisible(h) || Native.IsIconic(h)) return false;
        if (Native.DwmGetWindowAttribute(h, Native.DWMWA_EXTENDED_FRAME_BOUNDS, out r,
                                         System.Runtime.InteropServices.Marshal.SizeOf<Native.RECT>()) != 0) return false;
        r = new Native.RECT
        {
            Left = Math.Max(r.Left, mon.Left), Top = Math.Max(r.Top, mon.Top),
            Right = Math.Min(r.Right, mon.Right), Bottom = Math.Min(r.Bottom, mon.Bottom),
        };
        return r.Width > 0 && r.Height > 0;
    }

    /// <summary>
    /// Marks r on the coarse coverage grid; returns the share of its cells that were still free,
    /// and in <paramref name="seen"/> the bounding box of those cells (the part of the window on
    /// the screen, clipped to r) - a maximised window behind another is copied without it.
    /// </summary>
    private double Cover(Native.RECT r, out Native.RECT seen)
    {
        var m = _coverMon;
        int cw = Math.Max(1, (m.Width + 47) / 48), ch = Math.Max(1, (m.Height + 26) / 27);
        int x0 = Math.Clamp((r.Left - m.Left) / cw, 0, 47), x1 = Math.Clamp((r.Right - 1 - m.Left) / cw, 0, 47);
        int y0 = Math.Clamp((r.Top - m.Top) / ch, 0, 26), y1 = Math.Clamp((r.Bottom - 1 - m.Top) / ch, 0, 26);
        int all = 0, free = 0, fx0 = 99, fy0 = 99, fx1 = -1, fy1 = -1;
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                all++;
                if (_cover[y * 48 + x]) continue;
                free++;
                _cover[y * 48 + x] = true;
                if (x < fx0) fx0 = x;
                if (x > fx1) fx1 = x;
                if (y < fy0) fy0 = y;
                if (y > fy1) fy1 = y;
            }
        seen = fx1 < 0 ? r : new Native.RECT
        {
            Left = Math.Max(r.Left, m.Left + fx0 * cw), Top = Math.Max(r.Top, m.Top + fy0 * ch),
            Right = Math.Min(r.Right, m.Left + (fx1 + 1) * cw), Bottom = Math.Min(r.Bottom, m.Top + (fy1 + 1) * ch),
        };
        return all == 0 ? 0 : free / (double)all;
    }

    /// <summary>The monitor's top windows worth copying, most recently used first.</summary>
    private void TopWindows(Native.RECT mon)
    {
        _wins.Clear();
        Array.Clear(_cover);
        _coverMon = mon;
        Native.EnumWindows((h, _) =>
        {
            if (!WindowBounds(h, mon, out var r)) return true;
            if (Native.DwmGetWindowAttribute(h, Native.DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0) return true;
            long ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
            _cls.Clear();
            Native.GetClassName(h, _cls, _cls.Capacity);
            string cls = _cls.ToString();
            if (cls == "Progman" || cls == "WorkerW") return true;
            // Whatever is on the screen covers what is under it, copy or not.
            double free = Cover(r, out var seen);
            if (_wins.Count >= MosaicMax) return true;
            if ((ex & Native.WS_EX_TOOLWINDOW) != 0 || ShellClasses.Contains(cls)) return true;
            if (Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero || Native.GetWindowTextLength(h) == 0) return true;
            if (free < 0.3 || seen.Width < 160 || seen.Height < 100) return true;
            _wins.Add((h, seen));
            return true;
        }, IntPtr.Zero);
    }

    /// <summary>The taskbar on this monitor's bottom edge, as Start / running programs / tray pieces; empty without one.</summary>
    private static List<Native.RECT> TaskbarParts(Native.RECT mon)
    {
        var parts = new List<Native.RECT>();
        IntPtr tray = Native.FindWindow("Shell_TrayWnd", null);
        if (tray == IntPtr.Zero || !Native.GetWindowRect(tray, out var tb)) return parts;
        if (tb.Bottom != mon.Bottom || tb.Left > mon.Left || tb.Right < mon.Right || tb.Height < 20 || tb.Height > 80) return parts;
        IntPtr notify = Native.FindWindowEx(tray, IntPtr.Zero, "TrayNotifyWnd", null);
        IntPtr rebar  = Native.FindWindowEx(tray, IntPtr.Zero, "ReBarWindow32", null);
        if (notify == IntPtr.Zero || rebar == IntPtr.Zero ||
            !Native.GetWindowRect(notify, out var nr) || !Native.GetWindowRect(rebar, out var rr)) return parts;
        int startW = Math.Min(tb.Height * 6 / 5, 60);
        int room = Proto.W - startW - nr.Width - 8;
        if (room < 100) return parts;
        parts.Add(new Native.RECT { Left = tb.Left, Top = tb.Top, Right = tb.Left + startW, Bottom = tb.Bottom });
        parts.Add(new Native.RECT { Left = rr.Left, Top = tb.Top, Right = Math.Min(rr.Right, rr.Left + room), Bottom = tb.Bottom });
        parts.Add(new Native.RECT { Left = nr.Left, Top = tb.Top, Right = nr.Right, Bottom = tb.Bottom });
        return parts;
    }

    private static Native.RECT FitInto(Native.RECT src, Native.RECT cell)
    {
        double s = Math.Min(MaxMagnify, Math.Min(cell.Width / (double)src.Width, cell.Height / (double)src.Height));
        int w = Math.Max(1, (int)(src.Width * s)), h = Math.Max(1, (int)(src.Height * s));
        int x = cell.Left + (cell.Width - w) / 2, y = cell.Top + (cell.Height - h) / 2;
        return new Native.RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
    }

    private static Native.RECT Cell(int l, int t, int r, int b) => new() { Left = l, Top = t, Right = r, Bottom = b };

    /// <summary>The parts of the panel (w x h) for n windows; of the layouts possible, the one that shows the smallest window largest.</summary>
    private static Native.RECT[] Cells(IReadOnlyList<(IntPtr H, Native.RECT R)> wins, int w, int h)
    {
        int n = wins.Count, g = 2, hw = w / 2, hh = h / 2;
        var options = n switch
        {
            1 => new[] { new[] { Cell(0, 0, w, h) } },
            2 => new[]
            {
                new[] { Cell(0, 0, hw - g, h), Cell(hw + g, 0, w, h) },
                new[] { Cell(0, 0, w, hh - g), Cell(0, hh + g, w, h) },
            },
            3 => new[]
            {
                new[] { Cell(0, 0, hw - g, h), Cell(hw + g, 0, w, hh - g), Cell(hw + g, hh + g, w, h) },
                new[] { Cell(0, 0, w, hh - g), Cell(0, hh + g, hw - g, h), Cell(hw + g, hh + g, w, h) },
            },
            _ => new[]
            {
                new[] { Cell(0, 0, hw - g, hh - g), Cell(hw + g, 0, w, hh - g), Cell(0, hh + g, hw - g, h), Cell(hw + g, hh + g, w, h) },
            },
        };
        Native.RECT[] best = options[0];
        double bestScore = -1;
        foreach (var o in options)
        {
            double score = double.MaxValue;
            for (int i = 0; i < n; i++)
                score = Math.Min(score, Math.Min(o[i].Width / (double)wins[i].R.Width, o[i].Height / (double)wins[i].R.Height));
            if (score > bestScore) { bestScore = score; best = o; }
        }
        return best;
    }

    /// <summary>The pieces for this frame: windows checked ten times a second, the same list (reference) while nothing changed.</summary>
    private IReadOnlyList<(Native.RECT Src, Native.RECT Dst)>? Mosaic(Native.RECT mon)
    {
        long now = Environment.TickCount64;
        if (_mosaic is not null && now - _mosaicTick < 100) return _mosaic;
        _mosaicTick = now;
        TopWindows(mon);
        var bar = TaskbarParts(mon);
        int stripH = bar.Count > 0 ? bar[0].Height : 0;
        int areaH = Proto.H - stripH - (stripH > 0 ? 2 : 0);
        var pieces = new List<(Native.RECT Src, Native.RECT Dst)>();
        var sb = new System.Text.StringBuilder();
        var cellKey = new System.Text.StringBuilder();
        if (_wins.Count > 0)
        {
            var cells = Cells(_wins, Proto.W, areaH);
            for (int i = 0; i < _wins.Count; i++)
            {
                var d = FitInto(_wins[i].R, cells[i]);
                pieces.Add((_wins[i].R, d));
                cellKey.Append(_wins[i].H).Append(':').Append(d.Width).Append('x').Append(d.Height).Append(';');
            }
        }
        for (int i = 0; i < bar.Count; i++)
        {
            var s = bar[i];
            int x = i == 0 ? 0 : i == 1 ? bar[0].Width + 4 : Proto.W - s.Width;
            pieces.Add((s, new Native.RECT { Left = x, Top = Proto.H - stripH, Right = x + s.Width, Bottom = Proto.H }));
        }
        foreach (var p in pieces)
            sb.Append(p.Src.Left).Append(',').Append(p.Src.Top).Append(',').Append(p.Src.Right).Append(',').Append(p.Src.Bottom)
              .Append('>').Append(p.Dst.Left).Append(',').Append(p.Dst.Top).Append(',').Append(p.Dst.Right).Append(',').Append(p.Dst.Bottom).Append(';');
        string key = sb.ToString();
        if (key != _mosaicKey)
        {
            _mosaicKey = key;
            _mosaic = pieces.Count > 0 ? pieces : null;
            // Other windows, or other places on the panel: the picture is of something else now.
            string ck = cellKey.ToString();
            if (ck != _mosaicCells)
            {
                _mosaicCells = ck;
                _enc.ResetFilm();
                if (now - _mosaicLogTick >= 1000)
                {
                    _mosaicLogTick = now;
                    var sbl = new System.Text.StringBuilder("  [okna] ");
                    for (int i = 0; i < _wins.Count; i++)
                    {
                        _cls.Clear();
                        Native.GetClassName(_wins[i].H, _cls, _cls.Capacity);
                        var r = _wins[i].R;
                        sbl.Append($"{_cls} {r.Left},{r.Top} {r.Width}x{r.Height} -> {pieces[i].Dst.Width}x{pieces[i].Dst.Height}; ");
                    }
                    Console.WriteLine(sbl.ToString());
                }
            }
        }
        return _mosaic;
    }

    // ---------------------------------------------------------------- window copies (WindowCopies)
    // The panel's own screen shows copies of the main monitor's windows; a canvas point on a copy
    // is that window's point on the main monitor, and the pointer there is drawn on the copy.

    private (IntPtr H, Native.RECT Main, Native.RECT Canvas)[] CopyCanvas()
    {
        var layout = WindowCopies.Layout;
        if (layout.Length == 0) return Array.Empty<(IntPtr, Native.RECT, Native.RECT)>();
        Native.RECT src, dst;
        lock (_geomLock) { src = _geomSrc; dst = _geomDst; }
        if (src.Width <= 0 || dst.Width <= 0 || src.Height <= 0 || dst.Height <= 0) return Array.Empty<(IntPtr, Native.RECT, Native.RECT)>();
        double sx = dst.Width / (double)src.Width, sy = dst.Height / (double)src.Height;
        var r = new (IntPtr, Native.RECT, Native.RECT)[layout.Length];
        for (int i = 0; i < layout.Length; i++)
        {
            var h = layout[i].Host;
            r[i] = (layout[i].H, layout[i].Main, new Native.RECT
            {
                Left = dst.Left + (int)Math.Round((h.Left - src.Left) * sx), Top = dst.Top + (int)Math.Round((h.Top - src.Top) * sy),
                Right = dst.Left + (int)Math.Round((h.Right - src.Left) * sx), Bottom = dst.Top + (int)Math.Round((h.Bottom - src.Top) * sy),
            });
        }
        return r;
    }

    private IReadOnlyList<(Native.RECT Src, Native.RECT Dst)>? CopyCursorPieces()
    {
        var c = CopyCanvas();
        if (c.Length == 0 || !Native.GetCursorPos(out var cp)) return null;
        // One pointer: drawn on the copy of the window that is under it on the main monitor
        // only. Windows overlap there, and drawn on every copy whose window held the point it
        // showed twice (27.11).
        IntPtr under = Native.WindowFromPoint(cp);
        if (under != IntPtr.Zero) under = Native.GetAncestor(under, Native.GA_ROOT);
        foreach (var x in c)
            if (x.H == under) return new[] { (x.Main, x.Canvas) };
        return null;
    }

    private (double X, double Y)? CopyToMain(double px, double py)
    {
        foreach (var (_, main, cv) in CopyCanvas())
        {
            if (px < cv.Left || px >= cv.Right || py < cv.Top || py >= cv.Bottom || cv.Width <= 0 || cv.Height <= 0) continue;
            return (main.Left + (px - cv.Left + 0.5) * main.Width / cv.Width,
                    main.Top + (py - cv.Top + 0.5) * main.Height / cv.Height);
        }
        return null;
    }

    private (Native.RECT View, double Scale)? CopyView(double x, double y)
    {
        foreach (var (_, main, cv) in CopyCanvas())
            if (x >= main.Left && x < main.Right && y >= main.Top && y < main.Bottom && cv.Width > 0)
                return (main, main.Width / (double)cv.Width);
        return null;
    }

    /// <summary>A canvas point through the mosaic: the piece under it (or the nearest one).</summary>
    private (double X, double Y)? MosaicToDesktop(double px, double py)
    {
        var ps = (_source as DuplicationSource)?.LastPieces;
        if (ps is null || ps.Count == 0) return null;
        int best = 0;
        double bestD = double.MaxValue;
        for (int i = 0; i < ps.Count; i++)
        {
            var d = ps[i].Dst;
            double dx = px < d.Left ? d.Left - px : px >= d.Right ? px - d.Right + 1 : 0;
            double dy = py < d.Top ? d.Top - py : py >= d.Bottom ? py - d.Bottom + 1 : 0;
            if (dx + dy < bestD) { bestD = dx + dy; best = i; }
        }
        _lastPiece = best;
        var (s, dd) = ps[best];
        double x = Math.Clamp(px, dd.Left, dd.Right - 1) - dd.Left + 0.5;
        double y = Math.Clamp(py, dd.Top, dd.Bottom - 1) - dd.Top + 0.5;
        return (Math.Clamp(s.Left + x * s.Width / dd.Width, s.Left, s.Right - 1),
                Math.Clamp(s.Top + y * s.Height / dd.Height, s.Top, s.Bottom - 1));
    }

    /// <summary>For the touchpad: the piece a desktop point is in (the one last touched first), and its scale.</summary>
    private (Native.RECT View, double Scale)? MosaicView(double x, double y)
    {
        var ps = (_source as DuplicationSource)?.LastPieces;
        if (ps is null || ps.Count == 0) return null;
        bool In(Native.RECT r) => x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom;
        int i = _lastPiece >= 0 && _lastPiece < ps.Count && In(ps[_lastPiece].Src) ? _lastPiece : -1;
        for (int k = 0; k < ps.Count && i < 0; k++) if (In(ps[k].Src)) i = k;
        if (i < 0) return null;
        return (ps[i].Src, ps[i].Src.Width / (double)Math.Max(1, ps[i].Dst.Width));
    }

    private void HandleOption(byte key, short value)
    {
        // Contrast, gamma and sharpening belong to the server since the settings screen has them
        // (27.11): the panel no longer writes them to its flash (each write blanked its picture
        // for a moment - "ekran mruga"), so what it replays on connecting may be old. The
        // server's own values go back to it instead.
        if (key is Proto.OptContrast or Proto.OptGamma or Proto.OptSharpen
            && Environment.TickCount64 - _sessionStartTick < 4000)
        {
            Confirm(key, (short)(key == Proto.OptContrast ? _proc.Contrast : key == Proto.OptGamma ? _proc.Gamma : _proc.Sharpen));
            return;
        }

        // Every setting below invalidates the reference frame, and the device
        // replays all of them the moment it connects (see sendHello in the
        // firmware) so a server restart can't leave the picture on defaults.
        // On a reconnect those replayed values are, by definition, the ones
        // already in effect — so acting on them restarted the initial repaint
        // from the top six times over while its lower rows were still being
        // delivered, which is what the panel showed as a picture assembling
        // itself in pieces. A setting that isn't changing isn't a change.
        bool unchanged = key switch
        {
            Proto.OptContrast  => value == _proc.Contrast,
            Proto.OptGamma     => value == _proc.Gamma,
            Proto.OptSharpen   => value == _proc.Sharpen,
            Proto.OptDither    => (value != 0) == _proc.Dither,
            Proto.OptScaleMode => (ScaleMode)Math.Clamp((int)value, 0, 2) == _scale,
            Proto.OptSrcRes    => value == _resIdx,
            _ => false,
        };
        if (unchanged)
        {
            // Still confirmed, so the settings page doesn't sit waiting on a
            // reply that the value it just sent is the value in force.
            Confirm(key, value);
            return;
        }

        switch (key)
        {
            case Proto.OptBrightness:
                // Applied by the device's own backlight PWM; recorded here only
                // so it can be persisted and restored.
                _opt.Brightness = value;
                _opt.Save();
                return;

            // From the panel's own settings page: kept here (the server's values are the ones in force).
            case Proto.OptContrast:
                _proc.Contrast = value;
                _opt.Contrast = _proc.Contrast;
                _opt.Save();
                Confirm(key, (short)_proc.Contrast);
                break;

            case Proto.OptGamma:
                _proc.Gamma = value;
                _opt.Gamma = _proc.Gamma;
                _opt.Save();
                Confirm(key, (short)_proc.Gamma);
                break;

            case Proto.OptSharpen:
                _proc.Sharpen = value;
                _opt.Sharpen = _proc.Sharpen;
                _opt.Save();
                Confirm(key, (short)_proc.Sharpen);
                break;

            case Proto.OptDither:
                _proc.Dither = value != 0;
                _opt.Dither = _proc.Dither;
                Confirm(key, (short)(_proc.Dither ? 1 : 0));
                break;

            case Proto.OptScaleMode:
                _scale = (ScaleMode)Math.Clamp((int)value, 0, 2);
                _opt.Scale = _scale;
                Confirm(key, (short)_scale);
                break;

            case Proto.OptSrcRes:
                ApplyResolution(value);
                return;   // ApplyResolution confirms and saves itself

            case Proto.OptPause:
                // The panel's own hold: a firmware upload, or its screen put out (6.12) - kept apart
                // from the scanner page, so the page closing by itself does not start the pictures
                // again for a dark screen.
                _holdPause = value != 0;
                _paused = _holdPause || _scannerOpen;
                if (!_paused) { _forceFull = true; _resumeAckReset = true; }
                return;

            case Proto.OptScanner:
                // The page covers the picture, so there is nothing to capture until it closes -
                // and no finger may stay down in Windows under it.
                _scannerOpen = value != 0;
                if (_scannerOpen) TouchInjector.ReleaseAll(cancel: true);
                _paused = _holdPause || _scannerOpen;
                _scanner?.PageOpened(_scannerOpen);
                ScannerWeb.PanelPage(_scannerOpen);
                if (!_paused) { _forceFull = true; _resumeAckReset = true; }
                return;

            case Proto.OptTouchMode:
                // Panel setting "symulator myszki": replayed on every connect, so nothing to save.
                TouchInjector.SetMouseMode(value != 0);
                Confirm(key, (short)(value != 0 ? 1 : 0));
                return;

            case Proto.OptStats:
                // The panel's own setting, told in its hello: for the settings screen.
                _panelStats = value != 0;
                return;

            case Proto.OptDark:
                // The moon on the panel's bar: the whole panel light or dark (27.11, user; the weather
                // screen has its own), remembered.
                if (value != 0)
                {
                    _opt.DarkTheme = !_opt.DarkTheme;
                    _opt.Save();
                    Console.WriteLine($"\n  [ustawienia] tryb {(_opt.DarkTheme ? "ciemny" : "jasny")} (ksiezyc)");
                }
                Confirm(Proto.OptDark, (short)(_opt.DarkTheme ? 1 : 0));
                return;

            case Proto.OptMuteAll:
                // The loudspeaker on the panel's bar: all sound off / on (the PC's card, as the
                // scanner page's MUTE does it).
                if (value != 0)
                {
                    bool mute = !(ScannerScreen.CardMuted ?? _muteShown);
                    ScannerScreen.SetCard(mute);
                    _muteShown = mute;
                    Console.WriteLine($"\n  [dzwiek] {(mute ? "wszystko wyciszone (karta)" : "dzwiek wlaczony")} z panelu");
                }
                Confirm(Proto.OptMuteAll, (short)(_muteShown ? 1 : 0));
                return;

            case Proto.OptScreen:
                // The panel's top bar: what to show. Off the monitor nothing goes to Windows.
                _screen = Math.Clamp((int)value, 0, PanelScreens.Aprs);
                if (_screen != PanelScreens.Monitor) TouchInjector.ReleaseAll(cancel: true);
                _stDown = false;
                _listTouch = false;
                PanelScreens.OpenListAt(-1, 0);   // an open drop-down list does not wait for the next visit
                ScannerScreen.ZoomOff();          // nor the lupa's waterfall
                ScannerScreen.ResetTouch();       // nor a finger
                PressLight.Cancel();              // nor a lit button
                // Off the scanner the panel's stores of the lupa get no rows: a picture of their own next time
                // (3.12, review: the old store came back joined to the new rows, a hidden jump in time).
                if (_screen != PanelScreens.Scanner) ScannerScreen.StoresReset();
                _forceFull = true;
                Volatile.Write(ref _screenAskedTs, Stopwatch.GetTimestamp());   // for the switch's timing line ([ekran] a->b)
                Interlocked.Increment(ref _screenReq);   // after the screen: the frame loop marks it (MarkScreen)
                Console.WriteLine($"\n  [ekran] {_screen}");
                return;

            case Proto.OptWfCodes:
                // The panel keeps coded waterfalls (3.12): codes and colour tables from now on.
                if (value != 0 && !_panelWfCodes)
                {
                    _panelWfCodes = true;
                    _panelWfView = value >= 2;
                    _panelWfStores = value >= 3;
                    _panelSpec = value >= 4;
                    _panelDash = value >= 5;   // dashed marks on its spectrum lines (the filter's edges, 3.12)
                    _panelOverlay = value >= 6;   // the scanner cards' bubbles kept on top of its waterfall (4.12)
                    _panelWfAprs = value >= 7;    // also the APRS screen's audio waterfalls (13.12)
                    ScannerScreen.StoresReset();   // a new session: the panel keeps nothing yet
                    Console.WriteLine("  wodospady: panel trzyma kody i tablice kolorow (podloga/kontrast bez wysylania obrazu)" +
                                      (_panelWfView ? ", rozciaga je przy zoomie" : "") + (_panelWfStores ? ", trzyma lupe obu radiow" : "") +
                                      (_panelOverlay ? ", dymki skanera nad wodospadem" : "") + (_panelWfAprs ? ", wodospad APRS" : ""));
                }
                return;

            case Proto.OptFilm:
                // The panel keeps a second set of JPEG tables for the film bands: send the film's,
                // then let the film go.
                if (value != 0 && _film is not null && !_panelFilm)
                {
                    var ft = _film.Tables;
                    var m = new byte[3 + ft.Length];
                    m[0] = Proto.MsgFilmTables;
                    BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(1, 2), (ushort)ft.Length);
                    ft.CopyTo(m, 3);
                    lock (_tx) _stream.Write(m);
                    _panelFilm = true;
                    Console.WriteLine($"  film: panel ma wlasne tablice JPEG filmu (jakosc {_film.Quality})");
                }
                return;

            case Proto.OptRefresh:
                // Besides once per connect, the panel only asks for this after
                // it had to throw strips away for want of a free buffer — so
                // the count is a direct reading of its buffers overflowing.
                Interlocked.Increment(ref _refreshRequests);
                _forceFull = true;
                return;

            default:
                return;
        }

        // Anything that changes the transfer curve or the framing invalidates
        // every tile, so the reference frame has to go — otherwise only the
        // parts of the desktop that happen to change afterwards would pick up
        // the new setting, leaving the screen half-adjusted.
        _forceFull = true;
        _opt.Save();
    }

    private void ApplyResolution(int index)
    {
        index = Math.Clamp(index, 0, Proto.ResTable.Length - 1);

        if (!_opt.Virtual)
        {
            // Refuse to touch the display mode of a real monitor. This exists
            // because of a real incident: mirroring the user's actual primary
            // screen (--monitor, not --virtual) still ran this same
            // negotiation on every reconnect, and each one called
            // ChangeDisplaySettingsEx on the monitor the user was actively
            // working on — repeatedly resizing their real desktop out from
            // under them. Changing resolution only makes sense for a display
            // that exists solely to be mirrored; a real monitor's mode is the
            // user's to set, in Windows' own display settings, never ours.
            _resIdx = NearestResIndex((_monitor.Bounds.Width, _monitor.Bounds.Height));
            Confirm(Proto.OptSrcRes, (short)_resIdx);
            return;
        }

        var (w, h) = Proto.ResTable[index];
        var (gotW, gotH) = Monitors.SetResolution(_monitor.Device, w, h);

        // Re-read the monitor rectangle: changing a mode moves the desktop
        // origin of every monitor to its right, so the old bounds would have us
        // capturing the wrong region.
        var refreshed = Monitors.Enumerate().FirstOrDefault(m => m.Device == _monitor.Device);
        if (refreshed is not null) _monitor = refreshed;

        _resIdx = NearestResIndex((gotW, gotH));
        _opt.ResIndex = _resIdx;
        _opt.Save();
        _forceFull = true;

        if (gotW != w || gotH != h)
            Console.WriteLine($"\n  sterownik odmowil {w}x{h}, zostalo {gotW}x{gotH}");

        // Confirm the index matching what is really in force, not what was
        // asked for, so the device's menu shows the truth.
        Confirm(Proto.OptSrcRes, (short)_resIdx);
        SendText($"{gotW}x{gotH} -> {Proto.W}x{Proto.H}");
    }

    // Mirrors REASON_SHORT_SESSIONS in the firmware — outside wifi_err_reason_t's
    // real range, so it can never collide with an actual disconnect reason.
    private const byte ShortSessionsReason = 250;
    // Mirrors REASON_LINK_DROP; the value is one of the firmware's DROP_* codes.
    private const byte LinkDropReason = 251;
    // Mirror REASON_WIFI_REJOIN / REASON_SELF_RESTART (30.11.2026): the panel rejoined WiFi after 30 s
    // without the server, or restarted after 3 minutes; the value is the time without the server, ms.
    private const byte WifiRejoinReason = 252;
    private const byte SelfRestartReason = 253;
    // Mirrors REASON_BROWNOUTS (1.12.2026): value = brownout starts in a row | the start stage the last
    // one cut << 8 | seconds slept before this start << 16 (the panel's gentle start after a power dip).
    private const byte BrownoutsReason = 254;

    private static string BootStageText(uint stage) => stage switch
    {
        1 => "start",
        2 => "ekran",
        3 => "podswietlenie",
        4 => "start WiFi",
        5 => "WiFi polaczone",
        6 => "praca z serwerem",
        _ => "nieznany",
    };

    private static string DropReasonText(byte code) => code switch
    {
        1 => "brak danych od serwera przez 4 s (timeout odczytu)",
        2 => "gniazdo zamkniete (serwer lub siec)",
        3 => "bledny naglowek paska (utrata synchronizacji strumienia)",
        4 => "nieznany typ wiadomosci (utrata synchronizacji strumienia)",
        5 => "za dlugi komunikat tekstowy",
        6 => "zapis do gniazda sie nie powiodl",
        7 => "za duze tablice JPEG",
        _ => $"kod {code}",
    };

    // esp_wifi_types.h's wifi_err_reason_t, the subset actually worth naming
    // for a station that keeps leaving the AP — everything else still prints
    // fine as a bare number.
    private static string WifiReasonText(byte reason) => reason switch
    {
        2   => "AUTH_EXPIRE (AP wygasil uwierzytelnienie)",
        3   => "AUTH_LEAVE",
        4   => "ASSOC_EXPIRE (AP wygasil skojarzenie — typowe przy braku ruchu)",
        5   => "ASSOC_TOOMANY (AP odrzucil, za duzo klientow)",
        6   => "NOT_AUTHED",
        7   => "NOT_ASSOCED",
        8   => "ASSOC_LEAVE (stacja/AP sama zakonczyla polaczenie)",
        15  => "4WAY_HANDSHAKE_TIMEOUT (zle haslo albo slaby sygnal)",
        200 => "BEACON_TIMEOUT (AP przestal byc slyszalny — typowe dla hotspotu z telefonu ktory usypia)",
        201 => "NO_AP_FOUND (siec zniknela — AP wylaczony albo poza zasiegiem)",
        202 => "AUTH_FAIL",
        203 => "ASSOC_FAIL",
        204 => "HANDSHAKE_TIMEOUT",
        _   => $"kod {reason}",
    };

    // esp_system.h's esp_reset_reason_t. ESP_RST_POWERON / ESP_RST_SW are the
    // two boring, expected ones (cold power-up; our own ESP.restart() after a
    // settings/WiFi save) — everything else is the device itself telling us
    // it crashed, and how, which used to only ever reach a serial monitor
    // nobody had plugged in.
    private static string ResetReasonText(byte reason) => reason switch
    {
        0  => "nieznany",
        1  => "wlaczenie zasilania",
        2  => "reset pinem zewnetrznym",
        3  => "restart programowy (np. zapis ustawien/WiFi)",
        4  => "PANIC / wyjatek",
        5  => "watchdog przerwan (INT_WDT)",
        6  => "watchdog zadania (TASK_WDT)",
        7  => "inny watchdog",
        8  => "lagodny start po spadku napiecia (wybudzenie z deep sleep)",
        9  => "brownout (spadek zasilania)",
        10 => "reset przez SDIO",
        _  => $"kod {reason}",
    };

    private static int NearestResIndex((int W, int H) size)
    {
        int best = 0;
        long bestErr = long.MaxValue;
        for (int i = 0; i < Proto.ResTable.Length; i++)
        {
            long err = Math.Abs((long)Proto.ResTable[i].W - size.W)
                     + Math.Abs((long)Proto.ResTable[i].H - size.H);
            if (err < bestErr) { bestErr = err; best = i; }
        }
        return best;
    }

    private void Confirm(byte key, short value)
    {
        var m = new byte[4];
        m[0] = Proto.MsgOptAck;
        m[1] = key;
        BinaryPrimitives.WriteInt16LittleEndian(m.AsSpan(2, 2), value);
        TrySend(m);
    }

    private void SendText(string s)
    {
        byte[] body = Encoding.UTF8.GetBytes(s);
        if (body.Length > 256) body = body[..256];
        var m = new byte[3 + body.Length];
        m[0] = Proto.MsgText;
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(1, 2), (ushort)body.Length);
        body.CopyTo(m, 3);
        TrySend(m);
    }

    private void TrySend(byte[] m)
    {
        try { lock (_tx) _stream.Write(m); }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        ScannerScreen.ResetTouch();
        // A finger that was down when the link went stays down in Windows otherwise.
        TouchInjector.ReleaseAll(cancel: true);
        ScannerWeb.PanelDown(this);
        SettingsWeb.PanelDown(this);
        _scanner?.Dispose();
        _udpOffer?.Dispose();
        _udp?.Dispose();
        _source.Dispose();
        _stream.Dispose();
        _client.Dispose();
        _cts.Dispose();
    }
}
