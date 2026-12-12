using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace CydMonitor;

/// <summary>
/// The panel's camera screen (27.11, screen 5): the Tuya camera.
///  - The picture: the camera's RTSP server (port 8554, "YGTek RTSP Server 2.0") serves WITHOUT a
///    login - /profile0 = 1280 x 720, /profile1 = 640 x 360, both H.264 15 a second (its ONVIF on
///    6688 wants a login nobody knows, so it is not used). ffmpeg (tools\ffmpeg\ffmpeg.exe) turns
///    the small one into frames (BGRA, 600 x 338, every one the camera sends) while the screen is
///    on show; the picture is ~0.2-0.3 s behind (the camera's own delay).
///  - Pan / tilt (hold a direction, let go to stop) and the switches (privacy, night vision, LED,
///    motion tracking, picture flip): commands to tuya\poller.py ("kamera dp value"), which holds the
///    camera's local connection; its state comes back in tuya-stan.json.
/// 7.12: a second source, the mini camera (Linklemo / XC Things, MiniCam.cs): 640 x 480 MJPEG
/// straight from the camera, no cloud. Both cameras are live while the screen is open (user 7.12:
/// connected only once the screen is entered, as the Tuya camera always was): the chosen one big,
/// the other small under the arrows; a tap on the small one swaps them (remembered in
/// kamera-zrodlo.txt). The mini camera serves one viewer at a time, so the phone app gets it back
/// when the screen closes. Its address: mini_kamera_ip in tuya.txt, else 192.168.0.200 (reserved
/// for it on the router).
/// The mini camera can be switched off on its own screen ("Wyłącz"): then it is not looked for at all
/// and its small picture becomes a button that switches it on again (mini-kamera.txt).
/// </summary>
internal static partial class CameraScreen
{
    private const int VW = 600, VH = 338;
    private static readonly Rectangle Video = new(6, 6, VW, VH);
    // The mini camera's picture: 4:3, as tall as the screen allows (the switches are not used for it).
    private const int MW = 580, MH = 435;
    private static readonly Rectangle MiniVideo = new(6, 6, MW, MH);
    // The other camera, small, under the arrows (a tap anywhere in the box swaps the two). The mini
    // camera's 4:3 fills the box's height; the Tuya camera's 16:9 its width.
    private static readonly Rectangle ThumbBox = new(614, 222, 176, 128);
    private static readonly Rectangle MiniThumb = new(617, 222, 170, 128);
    private static readonly Rectangle TuyaThumb = new(614, 236, 176, 99);   // on the mini camera's view (a tap swaps)
    // The mini camera's own 180° switch (user 7.12), under the small picture.
    private static readonly Rectangle MiniFlipBtn = new(614, 380, 86, 36);
    // Its night vision (user 7.12 "przelacznik noktowizji", beside the 180° switch): auto -> off -> on -> auto.
    private static readonly Rectangle MiniIrBtn = new(704, 380, 86, 36);
    private static volatile int _miniIr;          // 1 always on, 2 off, 3 automatic, 0 not known yet
    private static volatile MiniCam? _miniCam;   // the live connection, for the switch
    private static volatile int _miniFlip;        // 1 upright, 4 rotated 180°, 0 not known yet
    // The last power report (MiniCam.Power): battery %, -1 = none yet; state 2 charging / 0 battery; mA.
    private static volatile int _battPct = -1, _wifiLevel = -1, _battCharge;
    private const long BatteryEveryMs = 60_000;   // a side connection for a fresh report this often (user 7.12)
    private static int _battSideBusy;
    // The microphone icon next to the battery (user 7.12): a tap listens to the camera on the PC's
    // speakers (the card Oxide plays on; the panel has none). Off after every entry to the screen.
    private static readonly Rectangle MicBtn = new(740, 6, 50, 46);
    private static volatile bool _miniMic;
    // The camera's microphone is quiet (user 7.12 "cicho gra"): amplified, the peaks bent softly instead of clipped.
    // Set with - / + under the icon (user 7.12: "jeszcze za cicho" at +12 dB), 3 dB a step, kept in mini-mikrofon.txt.
    private const int MicDbMin = 0, MicDbMax = 46, MicDbStep = 3;   // 46: user 7.12 "daj do 46 db" (45 + 3 stops at 46)
    private static readonly string MicFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Options.DataFolder, "mini-mikrofon.txt");
    private static volatile int _micDb = LoadMicDb();
    private static double MicGain => Math.Pow(10, _micDb / 20.0);
    private static readonly Rectangle MicMinusBtn = new(614, 58, 40, 28), MicPlusBtn = new(750, 58, 40, 28);
    // The recordings panel (SD card, 7.12): between the loudness and the Tuya camera's small picture.
    private static readonly Rectangle RecPanel = new(606, 94, 188, 134);
    private static volatile int _sdTotal = -1, _sdUsed, _sdNewestType;
    private static long _sdNewestMs;
    private static int _sdBusy;
    // Playback from the card (user 7.12): "Odtwórz" shows the recordings in the big picture, a day timeline
    // under it (a tap plays from there), "◀ 5 min" / "5 min ▶" (1 min until 9.12), "Na żywo", "Pobierz" (start / stop, an MP4
    // in Documents\Nagrania mini kamery). Live: "Skasuj wszystko" formats the card on a second tap.
    private static readonly Rectangle RecPlayBtn = new(612, 160, 176, 30), RecFormatBtn = new(612, 194, 176, 28);
    private static readonly Rectangle RecBackBtn = new(612, 140, 85, 34), RecFwdBtn = new(703, 140, 85, 34);
    private static readonly Rectangle RecLiveBtn = new(612, 180, 85, 44), RecSaveBtn = new(703, 180, 85, 44);
    private static readonly Rectangle Timeline = new(6, 444, MW, 32);
    private const long DayMs = 86_400_000;
    private static long _playCmd = -1;            // for RunMini: > 0 play from (Unix ms), 0 back to live, -1 nothing
    private static volatile bool _playing;        // the big picture shows the card
    private static long _playPosMs;               // the played picture's own time
    private static long _seekFrom, _seekUntil;    // a jump: its time, and until when (tick) old frames are dropped
    private static volatile string _playMsg = "";
    private static long _playMsgUntil;
    private static volatile List<(long StartMs, long EndMs, int Type)> _recs = new();   // the timeline, merged
    private static int _recsBusy;
    private static MiniSaver? _saver;             // "Pobierz" running
    private static long _formatConfirmUntil;      // "Skasuj wszystko" asked once: a second tap before this formats
    private static volatile bool _formatWanted;
    private static volatile string _formatMsg = "";
    private static long _formatMsgUntil;
    private static readonly string SaveDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Nagrania mini kamery");
    // A tapped button flashes blue for a moment (user 7.12: "guziki niech maja chwilowy niebieski na nacisku");
    // one that is blue already flashes a lighter blue.
    private static Rectangle _flashRect;
    private static long _flashUntil;
    private const int FlashMs = 300;
    private static void Flash(Rectangle r) { _flashRect = r; _flashUntil = Environment.TickCount64 + FlashMs; _version++; }
    // 12.12 (user: "w trakcie naciskania"): also lit while the finger still holds it (PressLight).
    private static Color Btn(Rectangle r, Color normal) =>
        (_flashUntil != 0 && r == _flashRect) || PressLight.Lit(r) ? (normal.ToArgb() == Color.FromArgb(0, 120, 190).ToArgb() ? Color.FromArgb(70, 175, 240) : Color.FromArgb(0, 120, 190)) : normal;
    private static readonly object MicStatLock = new();
    private static double _micSumSq; private static int _micPeak, _micN;
    private const long RenewLiveMs = 120_000;     // LiveViewStart again this often (see RunMini)
    private static readonly string SourceFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Options.DataFolder, "kamera-zrodlo.txt");
    // The mini camera switched off on the panel (user 7.12: "so the server does not run for nothing"):
    // not looked for, no small picture, an "on" button in its place. Remembered in mini-kamera.txt.
    private static readonly string MiniOnFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Options.DataFolder, "mini-kamera.txt");
    private static readonly Rectangle MiniOffBtn = new(614, 344, 176, 30);
    private static volatile bool _miniOn = LoadMiniOn();
    private static volatile bool _mini = LoadSource() && _miniOn;
    private static byte[]? _miniFrame;
    private static int _miniFrames, _miniFps;
    private static volatile string _miniStatus = "";
    private static Thread? _miniThread;
    private static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Options.DataFolder);
    private static readonly string StateFile = Path.Combine(Dir, "tuya-stan.json");
    private static readonly object Lock = new();
    private static byte[]? _frame;
    private static int _frames;
    private static volatile int _version;
    private static volatile string _status = "";
    private static long _wantTick = long.MinValue / 2, _nextState;
    private static Thread? _thread;
    private static Dictionary<string, JsonElement> _dps = new();
    private static string _camName = "Kamera";
    private static int _moving = -1;   // the direction button held, or -1
    private static readonly Dictionary<string, long> _heldUntil = new();   // switch dp -> keep the tapped value until

    public static int Version => _version;
    /// <summary>The pictures' places, big and small (they stay as they are in the panel's light mode).</summary>
    public static Rectangle[] VideoAreas => _mini ? new[] { MiniVideo, TuyaThumb } : _miniOn ? new[] { Video, MiniThumb } : new[] { Video };

    // ---------------------------------------------------------------- buttons
    private static readonly (string Text, string Dir, Rectangle R)[] Pad =
    {
        ("▲", "0", new Rectangle(670, 16, 64, 58)),
        ("◀", "6", new Rectangle(614, 80, 64, 58)),
        ("■", "",  new Rectangle(682, 80, 40, 58)),
        ("▶", "2", new Rectangle(726, 80, 64, 58)),
        ("▼", "4", new Rectangle(670, 144, 64, 58)),
    };
    private static readonly (string Label, string Dp)[] Toggles =
    {
        ("Prywatność", "105"), ("Noktowizja", "108"), ("Dioda", "101"), ("Śledzenie", "161"), ("Obrót 180°", "103"),
    };
    private static Rectangle ToggleRect(int i) => new(6 + i * 158, 354, 152, 86);

    // ---------------------------------------------------------------- the picture

    /// <summary>Called every frame while the camera screen is on show.</summary>
    public static void Want()
    {
        bool entry;
        lock (Lock)
        {
            entry = Environment.TickCount64 - _wantTick >= 5000;
            if (entry) _miniMic = false;   // a new entry: the microphone starts off
            _wantTick = Environment.TickCount64;
            if (_thread is null)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "camera" };
                _thread.Start();
            }
        }
        StartMini();
        if (entry) SendCheck();
        long now = Environment.TickCount64;
        if (now >= _nextState)
        {
            _nextState = now + 2000;
            LoadState();
        }
        if (_cmdMsgUntil != 0 && now >= _cmdMsgUntil) { _cmdMsgUntil = 0; _version++; }   // the message goes
        if (_playMsgUntil != 0 && now >= _playMsgUntil) { _playMsgUntil = 0; _playMsg = ""; _version++; }
        if (_formatMsgUntil != 0 && now >= _formatMsgUntil) { _formatMsgUntil = 0; _formatMsg = ""; _version++; }
        if (_formatConfirmUntil != 0 && now >= _formatConfirmUntil) { _formatConfirmUntil = 0; _version++; }   // not confirmed: back to normal
        if (_flashUntil != 0 && now >= _flashUntil) { _flashUntil = 0; _version++; }   // the tap's flash ends
    }

    private static bool Wanted() { lock (Lock) return Environment.TickCount64 - _wantTick < 5000; }
    // Both run while the screen is open, whichever is big: the swap is instant.
    private static bool TuyaWanted() => Wanted();
    private static bool MiniWanted() => _miniOn && Wanted();
    // 9.12 (user: recordings only on motion): with motion watching the mini camera's connection runs
    // whenever the camera is switched on, the screen open or not (the screen shares it: one viewer only).
    private static bool MiniRun() => _miniOn && (Wanted() || MotionEnabled);

    /// <summary>The mini camera's thread (and the motion watcher's): from the server's start, so motion
    /// is watched with no panel; before 9.12 only from the first entry to the camera screen.</summary>
    public static void StartMini()
    {
        lock (Lock)
        {
            if (_miniThread is not null) return;
            _miniThread = new Thread(RunMini) { IsBackground = true, Name = "mini-camera" };
            _miniThread.Start();
            StartMotion();
        }
    }

    private static Dictionary<string, string> Config()
    {
        var cfg = new Dictionary<string, string>();
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            string f = Path.Combine(d.FullName, "tuya.txt");
            if (!File.Exists(f)) continue;
            foreach (var line in File.ReadAllLines(f))
            {
                var t = line.Trim();
                int eq = t.IndexOf('=');
                if (t.Length == 0 || t.StartsWith('#') || eq < 0) continue;
                cfg[t[..eq].Trim()] = t[(eq + 1)..].Trim();
            }
            cfg["__root"] = d.FullName;
            break;
        }
        return cfg;
    }

    private static void Run()
    {
        while (true)
        {
            if (!TuyaWanted()) { Thread.Sleep(500); continue; }
            var cfg = Config();
            cfg.TryGetValue("__root", out var root);
            string ffmpeg = Path.Combine(root ?? "", "tools", "ffmpeg", "ffmpeg.exe");
            string ip = CameraIp(root) ?? "192.168.0.46";
            if (!File.Exists(ffmpeg)) { Status("brak ffmpeg (tools\\ffmpeg\\ffmpeg.exe)"); Thread.Sleep(5000); continue; }
            // The RTSP login, if the camera asks for one (6.12: after a firmware/router change it wants a
            // digest login on every path). Kept in tuya.txt (not in git): kamera_login / kamera_haslo. Without
            // them the address has no credentials, as before. Both are URL-escaped and never logged (Mask).
            cfg.TryGetValue("kamera_login", out var camUser);
            cfg.TryGetValue("kamera_haslo", out var camPw);
            string cred = !string.IsNullOrEmpty(camUser)
                ? $"{Uri.EscapeDataString(camUser)}:{Uri.EscapeDataString(camPw ?? "")}@" : "";
            string url = $"rtsp://{cred}{ip}:8554/profile1";
            Status("łączę z obrazem…");
            // nobuffer / low_delay: the picture as fresh as possible (steering the camera by it).
            // Every frame as the camera sends it (15 a second): "-r 10" held the picture back
            // ~0.35 s more (measured 27.11 by the camera's clock overlay: 0.6 s -> 0.2-0.26 s).
            // -timeout 5 s (microseconds): after a network drop the camera went silent and ffmpeg waited for
            // ever, so the screen never came back (6.12); now ffmpeg ends and the loop reconnects.
            var psi = new ProcessStartInfo(ffmpeg,
                $"-hide_banner -loglevel error -fflags nobuffer -flags low_delay -rtsp_transport tcp -timeout 5000000 -i \"{url}\" -an -vf scale={VW}:{VH} -fps_mode passthrough -f rawvideo -pix_fmt bgra -")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            try
            {
                using var p = Process.Start(psi)!;
                var err = new StringBuilder();
                p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (err) err.AppendLine(e.Data); };
                p.BeginErrorReadLine();
                var s = p.StandardOutput.BaseStream;
                var buf = new byte[VW * VH * 4];
                long since = Environment.TickCount64;
                int count = 0;
                while (TuyaWanted())
                {
                    int got = 0;
                    while (got < buf.Length)
                    {
                        int n = s.Read(buf, got, buf.Length - got);
                        if (n <= 0) break;
                        got += n;
                    }
                    if (got < buf.Length) break;
                    lock (Lock) { _frame = (byte[])buf.Clone(); _frames++; }
                    if (count++ == 0) Log($"{_camName}: obraz jest");
                    _status = "";
                    _version++;
                }
                Log($"{_camName}: koniec obrazu po {(Environment.TickCount64 - since) / 1000} s, {count} klatek"
                    + (TuyaWanted() ? " (strumień się urwał)" : " (ekran kamery zamknięty)"));
                try { if (!p.HasExited) p.Kill(); } catch (InvalidOperationException) { }
                string e2;
                lock (err) e2 = err.ToString().Trim();
                if (!string.IsNullOrEmpty(camPw)) e2 = e2.Replace(camPw, "***").Replace(Uri.EscapeDataString(camPw), "***");
                if (TuyaWanted()) { Status("obraz przerwany" + (e2.Length > 0 ? ": " + e2.Split('\n')[^1] : "")); Thread.Sleep(3000); }
            }
            catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Status("ffmpeg: " + e.Message);
                Thread.Sleep(5000);
            }
            lock (Lock) _frame = null;
        }
    }

    private static void Status(string s) { _status = s; _version++; Log($"{_camName}: {s}"); }

    // Every connection, its end and why, in the server's log (7.12: "why does the camera drop sometimes").
    private static void Log(string s) => Console.WriteLine($"\n  [kamera] {s}");

    // ---------------------------------------------------------------- the mini camera (7.12)

    private static bool LoadSource()
    {
        try { return File.Exists(SourceFile) && File.ReadAllText(SourceFile).Trim() == "mini"; }
        catch (IOException) { return false; }
    }

    private static void SetSource(bool mini)
    {
        _mini = mini;
        if (!mini) _miniMic = false;   // its icon is on the mini camera's own view only
        if (!mini && _playing) Interlocked.Exchange(ref _playCmd, 0);   // the recordings live on that view too: back to live
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SourceFile)!);
            File.WriteAllText(SourceFile, mini ? "mini" : "tuya");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        _version++;   // both pictures keep coming: only their places change
    }

    private static bool LoadMiniOn()
    {
        try { return !File.Exists(MiniOnFile) || File.ReadAllText(MiniOnFile).Trim() != "wyl"; }
        catch (IOException) { return true; }
    }

    /// <summary>The mini camera on or off. Off: its connection ends at once (RunMini sees MiniWanted
    /// false), the Tuya camera takes the big place, nothing is looked for until it is switched on.</summary>
    private static void SetMiniOn(bool on)
    {
        _miniOn = on;
        if (!on) { _miniStatus = ""; SetSource(false); }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MiniOnFile)!);
            File.WriteAllText(MiniOnFile, on ? "wl" : "wyl");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Log(on ? "mini: włączona na panelu" : "mini: wyłączona na panelu");
        _version++;
    }

    private static string _miniLogged = "";
    /// <summary>The mini camera's state on its screen and in the log; with the screen closed (watching
    /// motion) the same line is logged once, not every search (a camera that is off is looked for every ~18 s).</summary>
    private static void MiniStatus(string s)
    {
        _miniStatus = s;
        _version++;
        if (!Wanted() && (s == _miniLogged || s.StartsWith("szukam"))) return;
        _miniLogged = s;
        Log("mini: " + s);
    }

    private static void RunMini()
    {
        while (true)
        {
            if (!MiniRun()) { Thread.Sleep(300); continue; }
            var cfg = Config();
            CamConfigCheck(force: true);
            if (!MiniRun()) continue;
            // The address: "ustawienia kamery.txt" (9.12), else tuya.txt, else the one the router keeps for it.
            var ip = _camIp is { } own && IPAddress.TryParse(own, out var a0) ? a0
                : cfg.TryGetValue("mini_kamera_ip", out var ipText) && IPAddress.TryParse(ipText, out var a) ? a : IPAddress.Parse("192.168.0.200");
            string prefix = cfg.TryGetValue("mini_kamera_prefix", out var pf) && pf.Length > 0 ? pf : MiniCam.DefaultPrefix;
            MiniStatus("szukam kamery…");
            var found = MiniCam.Discover(ip, prefix, 15, MiniRun);
            if (found is null)
            {
                if (MiniRun()) { MiniStatus($"kamera {ip} nie odpowiada – wyłączona albo rozładowana?"); Thread.Sleep(3000); }
                continue;
            }
            MiniStatus("łączę…");
            bool stalled = false;   // the picture stopped on a live connection (maybe the phone app took the camera)
            try
            {
                MiniCam? self = null;
                using var cam = new MiniCam(ip, prefix, j => MiniJpeg(j, self));
                self = cam;
                PcmPlayer? player = null;
                var micLock = new object();
                bool sound = false;       // the player is open (the icon on)
                bool liveAudio = false;   // the camera's live sound asked for (a recording brings its own)
                cam.OnAudio = pcm =>
                {
                    if (_playing) _saver?.Audio(pcm);
                    else MotionAudio(pcm);   // live: kept for a motion recording
                    if (!sound) return;
                    var loud = MicAmplify(pcm);
                    lock (micLock) player?.Write(loud);
                };
                long micStatAt = Environment.TickCount64 + 10_000;
                try
                {
                cam.Connect(found.Value.Did, found.Value.Lsign, found.Value.Port);
                MiniStatus("czekam na obraz…");
                _miniCam = cam;
                if (cam.GetFlip() is { } flip) { _miniFlip = flip; _version++; }
                if (cam.GetIrCut() is { } ir) { _miniIr = ir; _version++; }
                long lastAsk = Environment.TickCount64, fpsAt = Environment.TickCount64, renewAt = Environment.TickCount64 + RenewLiveMs;
                long battAt = Environment.TickCount64 + BatteryEveryMs;
                long sdAt = Environment.TickCount64 + 2000;
                long recsAt = long.MaxValue, playStartTick = 0, audioRetryAt = 0;
                bool playIdleSaid = false, formatPending = false, screen = Wanted();
                (int, int, int)? lastPower = null;
                int asks = 0, fpsFrames = 0;
                Interlocked.Exchange(ref _playCmd, -1);   // a tap from an older connection does not count
                while (MiniRun() && cam.Alive)
                {
                    Thread.Sleep(250);
                    long now = Environment.TickCount64;
                    // The screen opened or closed while the connection goes on (motion watching).
                    bool screenNow = Wanted();
                    if (screenNow != screen)
                    {
                        screen = screenNow;
                        if (screen)
                        {
                            battAt = now; sdAt = now;   // fresh battery and card for the opened screen
                            // and the switches, which the phone app may have changed meanwhile
                            _ = Task.Run(() =>
                            {
                                try
                                {
                                    if (cam.GetFlip() is { } f) _miniFlip = f;
                                    if (cam.GetIrCut() is { } i) _miniIr = i;
                                    _version++;
                                }
                                catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or InvalidDataException) { }
                            });
                        }
                        else
                        {
                            if (_playing) Interlocked.Exchange(ref _playCmd, 0);   // nobody watches the recording: back to live
                            _miniMic = false;                                       // the PC's speakers stop with the screen
                            lock (Lock) _miniFrame = null;                          // no old picture on the next entry
                        }
                    }
                    // This connection's report (sent once, after the login), then a side connection's every minute.
                    if (cam.Power is { } pw && pw != lastPower) { lastPower = pw; SetBattery(pw); }
                    if (screen && now >= battAt) { battAt = now + BatteryEveryMs; BatteryRefresh(ip, prefix); }
                    if (screen && now >= sdAt) { sdAt = now + 60_000; SdRefresh(cam); }
                    if (sound && now >= micStatAt) { micStatAt = now + 10_000; MicLevelLog(); }
                    // The card: play from a time, or back to live (taps), or format it ("Skasuj wszystko").
                    long cmd = Interlocked.Exchange(ref _playCmd, -1);
                    if (_formatWanted) { _formatWanted = false; formatPending = true; if (_playing) cmd = 0; }
                    if (cmd > 0)
                    {
                        StopSave();   // a jump ends a file being saved
                        if (liveAudio) { cam.AudioStop(); liveAudio = false; }
                        // 9.12 (user: "cos nie dziala"): a second HistoryPlay while one plays is IGNORED by the
                        // camera (tested: it played on from the old place, so every "◀ 1 min" counted from
                        // there); after HistoryPause it jumps at once. The old place's frames still on the
                        // way are dropped (MiniJpeg) until the new place's come.
                        if (_playing) cam.HistoryPause();
                        Interlocked.Exchange(ref _seekFrom, cmd);
                        Interlocked.Exchange(ref _seekUntil, now + 3000);
                        if (cam.HistoryPlay(cmd))
                        {
                            bool first = !_playing;
                            _playing = true;
                            Interlocked.Exchange(ref _playPosMs, cmd);
                            playStartTick = now;
                            playIdleSaid = false;
                            _playMsg = ""; _playMsgUntil = 0;
                            Log($"mini: odtwarzam nagranie od {DateTimeOffset.FromUnixTimeMilliseconds(cmd).ToLocalTime():HH:mm:ss}");
                            if (first) { recsAt = now + 60_000; RecsRefresh(cam); }
                        }
                        else { PlayMsg("kamera nie przyjęła odtwarzania"); Log("mini: odtwarzanie – kamera nie przyjęła"); }
                        _version++;
                    }
                    else if (cmd == 0 && _playing)
                    {
                        StopSave();
                        cam.HistoryPause();
                        _playing = false;
                        recsAt = long.MaxValue;
                        lastAsk = now;
                        asks = 0;
                        try { cam.RequestVideo(); }
                        catch (Exception e) when (e is TimeoutException or IOException) { Log("mini: powrót na żywo – " + e.Message); }
                        Log("mini: z powrotem na żywo");
                        _version++;
                    }
                    if (formatPending) { formatPending = false; FormatCard(cam); }
                    if (_playing && now >= recsAt) { recsAt = now + 60_000; RecsRefresh(cam); }
                    // The sound: the player while the icon is on; the live microphone only when live.
                    if (_miniMic != sound)
                    {
                        if (_miniMic) { sound = OpenPlayer(micLock, ref player); if (!sound) _miniMic = false; audioRetryAt = 0; }
                        else { lock (micLock) { player?.Dispose(); player = null; } sound = false; Log("mini: dźwięk wył."); }
                        _version++;
                    }
                    // Motion watching keeps the live sound on too (a motion recording carries it).
                    bool wantLive = (sound || MotionEnabled) && !_playing;
                    if (wantLive != liveAudio && (!wantLive || now >= audioRetryAt))
                    {
                        if (wantLive)
                        {
                            liveAudio = cam.AudioStart();
                            if (sound || !liveAudio) Log(liveAudio ? "mini: mikrofon wł." : "mini: mikrofon – kamera nie przyjęła");
                            if (!liveAudio) { audioRetryAt = now + 60_000; if (sound) { _miniMic = false; _version++; } }
                        }
                        else { cam.AudioStop(); liveAudio = false; }
                    }
                    if (now >= renewAt)
                    {
                        // The camera ended every connection after 300-320 s (and beeped on the reconnect, 7.12).
                        renewAt = now + RenewLiveMs;
                        int? code = cam.RenewLive();
                        if (screen || code is null)
                            Log($"mini: odnawiam podgląd po {(now - cam.StartedTick) / 1000} s – odpowiedź {(code is { } c ? c.ToString() : "brak")}");
                    }
                    if (now - fpsAt >= 2000)
                    {
                        int fps = (int)Math.Round((cam.Frames - fpsFrames) * 1000.0 / (now - fpsAt));
                        fpsFrames = cam.Frames;
                        fpsAt = now;
                        if (fps != _miniFps) { _miniFps = fps; _version++; }
                    }
                    if (now - cam.LastRecvTick > 10000) { MiniStatus("kamera przestała odpowiadać"); break; }
                    if (_playing)
                    {
                        // No asking for the live picture while a recording plays: a long silence is its end.
                        if (!playIdleSaid && now - Math.Max(cam.LastFrameTick, playStartTick) > 8000)
                        {
                            playIdleSaid = true;
                            StopSave();
                            PlayMsg("dalej nie ma nagrań – stuknij oś albo Na żywo", 600_000);
                            Log("mini: odtwarzanie – brak obrazu od 8 s (koniec nagrań?)");
                        }
                        continue;
                    }
                    long idle = now - Math.Max(cam.LastFrameTick, cam.StartedTick);
                    if (idle < 3000) { asks = 0; continue; }
                    if (now - lastAsk < 3000) continue;
                    // No picture for 3 s: ask again (cheap), twice, then a new connection.
                    if (++asks > 2) { MiniStatus("obraz stanął – łączę od nowa"); stalled = true; break; }
                    lastAsk = now;
                    Log($"mini: brak klatek od {idle / 1000} s – proszę o obraz ponownie");
                    cam.RequestVideo();
                }
                if (!cam.Alive && MiniRun()) MiniStatus("połączenie zerwane" + (cam.Error is { } err ? ": " + err : ""));
                Log($"mini: koniec połączenia po {(Environment.TickCount64 - cam.StartedTick) / 1000} s, {cam.Frames} klatek"
                    + (MiniRun() ? "" : _miniOn ? " (ekran kamery zamknięty)" : " (mini kamera wyłączona)"));
                }
                finally
                {
                    _miniCam = null;
                    StopSave();
                    MotionLost();
                    _playing = false;
                    lock (micLock) { player?.Dispose(); player = null; }
                }
            }
            catch (Exception e) when (e is IOException or SocketException or InvalidDataException or AggregateException
                                          or ObjectDisposedException or TimeoutException or System.Security.Cryptography.CryptographicException)
            {
                MiniStatus("mini kamera: " + (e is AggregateException ag ? ag.InnerException?.Message ?? e.Message : e.Message));
                Thread.Sleep(2000);
            }
            _miniFps = 0;
            lock (Lock) _miniFrame = null;
            _version++;
            // The picture stopped with nobody at the screen: the phone app may have the camera (it serves one
            // viewer). A minute's pause before taking it back; an opened screen reconnects at once.
            if (stalled)
                for (int i = 0; i < 200 && MiniRun() && !Wanted(); i++) Thread.Sleep(300);
        }
    }

    /// <summary>One JPEG from the mini camera, scaled to the picture's place once, here (not in Draw).</summary>
    private static void MiniFrame(byte[] jpeg)
    {
        try
        {
            using var ms = new MemoryStream(jpeg);
            using var img = Image.FromStream(ms, false, false);
            using var bmp = new Bitmap(MW, MH, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(img, 0, 0, MW, MH);
            }
            var buf = new byte[MW * MH * 4];
            var data = bmp.LockBits(new Rectangle(0, 0, MW, MH), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try { Marshal.Copy(data.Scan0, buf, 0, buf.Length); }
            finally { bmp.UnlockBits(data); }
            lock (Lock) { _miniFrame = buf; _miniFrames++; }
            _miniStatus = "";
            _version++;
        }
        catch (Exception e) when (e is ArgumentException or ExternalException or OutOfMemoryException) { }   // a broken frame: skipped
    }

    /// <summary>The sound on (the microphone icon): the PC's output, Oxide's card, never a radio's. Live it
    /// carries the camera's microphone, during playback the recording's sound (both 8000 Hz). False when
    /// the card is not there (the icon goes back off).</summary>
    private static bool OpenPlayer(object micLock, ref PcmPlayer? player)
    {
        string? card = ScannerScreen.OxideOutput();
        int device = PcmPlayer.FindDevice(card);
        if (device < 0) { Log($"mini: dźwięk – nie ma karty, na której gra Oxide ('{card}')"); return false; }
        try { lock (micLock) player = new PcmPlayer(8000, device); }
        catch (IOException e) { Log("mini: dźwięk – " + e.Message); return false; }
        Log($"mini: dźwięk wł. (na '{card}')");
        return true;
    }

    /// <summary>A picture from the camera: live ones while live, the card's while playing (the other kind,
    /// arriving around a switch, is dropped). While playing, its time moves the timeline and "Pobierz" keeps it.</summary>
    private static void MiniJpeg(byte[] jpeg, MiniCam? cam)
    {
        if (cam is null) return;
        bool fromCard = cam.LastFrameFromCard;
        if (fromCard != _playing) return;
        if (fromCard)
        {
            long ts = cam.LastFrameTs;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // Just after a jump: the old place's frames are dropped until one from the new place comes.
            if (Interlocked.Read(ref _seekUntil) != 0)
            {
                long from = Interlocked.Read(ref _seekFrom);
                bool newPlace = ts >= from - 61_000 && ts <= from + 30_000;
                if (!newPlace && Environment.TickCount64 < Interlocked.Read(ref _seekUntil)) return;
                Interlocked.Exchange(ref _seekUntil, 0);
            }
            if (ts > now - 60 * DayMs && ts < now + DayMs)
            {
                Interlocked.Exchange(ref _playPosMs, ts);
                _saver?.Frame(jpeg, ts);
            }
        }
        else MotionFrame(jpeg);   // live: watched for motion
        if (Wanted()) MiniFrame(jpeg);   // scaled for the panel only while its screen is open
    }

    private static void PlayMsg(string s, long ms = 6000)
    {
        _playMsg = s;
        _playMsgUntil = Environment.TickCount64 + ms;
        _version++;
    }

    /// <summary>The timeline's recordings: the camera days covering the played local day (the camera's
    /// days are UTC+8), merged into ranges. In the background, on entering playback and every minute.</summary>
    private static void RecsRefresh(MiniCam cam)
    {
        if (Interlocked.Exchange(ref _recsBusy, 1) == 1) return;
        _ = Task.Run(() =>
        {
            try
            {
                long pos = Interlocked.Read(ref _playPosMs);
                long t0 = DayStart(pos > 0 ? pos : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                var first = DateTimeOffset.FromUnixTimeMilliseconds(t0).ToOffset(MiniCam.CameraZone).Date;
                var last = DateTimeOffset.FromUnixTimeMilliseconds(t0 + DayMs - 1).ToOffset(MiniCam.CameraZone).Date;
                var all = new List<(long StartMs, long LengthMs, int Type)>();
                for (var d = first; d <= last; d = d.AddDays(1))
                {
                    var day = cam.Recordings(d);
                    if (day is null) return;   // no answer: the old timeline stays
                    all.AddRange(day);
                }
                all.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
                var merged = new List<(long StartMs, long EndMs, int Type)>();
                foreach (var (st, len, type) in all)
                {
                    long end = st + Math.Max(len, 1000);
                    if (merged.Count > 0 && merged[^1].Type == type && st <= merged[^1].EndMs + 3000)
                        merged[^1] = (merged[^1].StartMs, Math.Max(merged[^1].EndMs, end), type);
                    else merged.Add((st, end, type));
                }
                _recs = merged;
                _version++;
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or InvalidDataException) { }
            finally { Volatile.Write(ref _recsBusy, 0); }
        });
    }

    /// <summary>The local midnight of the day <paramref name="ms"/> falls in (Unix ms).</summary>
    private static long DayStart(long ms)
    {
        var local = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime();
        return new DateTimeOffset(local.Date, TimeZoneInfo.Local.GetUtcOffset(local.Date)).ToUnixTimeMilliseconds();
    }

    /// <summary>A time to play from, moved into a recording: inside one it stays, else the nearest one
    /// (its start when it lies after, its last minute when before).</summary>
    private static long Snap(long ms)
    {
        var recs = _recs;
        if (recs.Count == 0) return ms;
        long best = ms, bestGap = long.MaxValue;
        foreach (var r in recs)
        {
            if (ms >= r.StartMs && ms < r.EndMs) return ms;
            long gap = ms < r.StartMs ? r.StartMs - ms : ms - r.EndMs;
            if (gap < bestGap) { bestGap = gap; best = ms < r.StartMs ? r.StartMs : Math.Max(r.StartMs, r.EndMs - 60_000); }
        }
        return best;
    }

    private const long PlayStepMs = 300_000;   // user 9.12: "zmien 1min na 5min" (was 60 s)

    /// <summary>◀ / ▶ 5 minutes (sign -1 / +1), within the recordings: past either end it stops at the
    /// oldest recording, or at the newest finished minute.</summary>
    private static void PlayStep(int sign)
    {
        long pos = Interlocked.Read(ref _playPosMs);
        if (pos <= 0) return;
        var recs = _recs;
        long target = pos + sign * PlayStepMs;
        if (recs.Count > 0)
        {
            long last = Math.Max(recs[^1].StartMs, recs[^1].EndMs - 60_000);   // the newest minute's start
            if (sign > 0 && pos >= last - 5000) { PlayMsg("dalej nie ma nagrań – stuknij Na żywo"); return; }
            if (sign < 0 && pos - recs[0].StartMs < 2000) { PlayMsg("wcześniej nie ma nagrań"); return; }
            target = sign < 0 ? Math.Max(target, recs[0].StartMs) : Math.Min(target, last);
            target = Snap(target);
        }
        Interlocked.Exchange(ref _playCmd, target);
    }

    /// <summary>"Skasuj wszystko" confirmed: the card is formatted, its progress shown in the panel.</summary>
    private static void FormatCard(MiniCam cam)
    {
        _formatMsg = "kasuję kartę…";
        _formatMsgUntil = 0;
        _version++;
        Log("mini: KASUJĘ CAŁĄ KARTĘ (Skasuj wszystko, potwierdzone na panelu)");
        _ = Task.Run(() =>
        {
            try
            {
                if (!cam.StorageFormat()) { _formatMsg = "kamera nie przyjęła kasowania"; Log("mini: kasowanie karty – kamera nie przyjęła"); return; }
                int silent = 0;
                for (int i = 0; i < 90 && cam.Alive; i++)
                {
                    Thread.Sleep(1000);
                    if (cam.StorageFormatRate() is not { } rate) { if (++silent >= 5) break; continue; }
                    silent = 0;
                    _formatMsg = $"kasuję kartę… {rate}%";
                    _version++;
                    if (rate >= 100) break;
                }
                _formatMsg = "karta skasowana";
                _recs = new();
                Interlocked.Exchange(ref _sdNewestMs, 0);
                Log("mini: karta skasowana");
                Thread.Sleep(2000);
                SdRefresh(cam);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or InvalidDataException) { }
            finally { _formatMsgUntil = Environment.TickCount64 + 10_000; _version++; }
        });
    }

    /// <summary>"Pobierz": the first tap starts keeping what is played, the second makes the file.</summary>
    private static void SaveTap()
    {
        if (_saver is not null) { StopSave(); return; }
        try
        {
            _saver = new MiniSaver(Path.Combine(Dir, "zapis-nagrania", DateTime.Now.ToString("yyyyMMdd-HHmmss")));
            Log("mini: zapis nagrania – start");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { PlayMsg("nie da się zacząć zapisu: " + e.Message); }
        _version++;
    }

    private static void StopSave()
    {
        var s = Interlocked.Exchange(ref _saver, null);
        if (s is null) return;
        var cfg = Config();
        cfg.TryGetValue("__root", out var root);
        s.Finish(Path.Combine(root ?? "", "tools", "ffmpeg", "ffmpeg.exe"), SaveDir, _micDb);
        _version++;
    }

    /// <summary>The played recording kept for an MP4 (user 7.12: "Pobierz", start / stop). The camera hands
    /// out no files (FileStart answers empty), so the pictures (JPEG) and the sound (16-bit PCM, 8000 Hz) are
    /// kept as they come, in real time as the Linklemo app does, and ffmpeg joins them afterwards. The
    /// sound gets the panel's microphone gain (it is as quiet as the microphone).</summary>
    private sealed class MiniSaver
    {
        private readonly object _lock = new();
        private readonly string _tmp;
        private FileStream? _v, _a;
        private int _frames;
        private long _first, _last, _audio;

        public MiniSaver(string tmp)
        {
            _tmp = tmp;
            Directory.CreateDirectory(tmp);
            _v = new FileStream(Path.Combine(tmp, "obraz.mjpeg"), FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
            _a = new FileStream(Path.Combine(tmp, "dzwiek.pcm"), FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 14);
        }

        /// <summary>Seconds kept so far (by the pictures' own times).</summary>
        public int Seconds { get { lock (_lock) return _frames < 2 ? 0 : (int)((_last - _first) / 1000); } }

        public void Frame(byte[] jpeg, long ts)
        {
            lock (_lock)
            {
                if (_v is null) return;
                _v.Write(jpeg);
                if (_frames++ == 0) _first = ts;
                _last = ts;
            }
        }

        public void Audio(byte[] pcm)
        {
            lock (_lock)
            {
                if (_a is null || _frames == 0) return;   // from the first picture on: both start together
                _a.Write(pcm);
                _audio += pcm.Length;
            }
        }

        /// <summary>The file made (in the background). <paramref name="motion"/>: a motion recording - its own
        /// name, no messages on the panel (nobody asked for it there), "ruch" in the log.</summary>
        public void Finish(string ffmpeg, string outDir, int gainDb, bool motion = false)
        {
            int frames; long first, last, audio;
            lock (_lock)
            {
                _v?.Dispose(); _a?.Dispose(); _v = _a = null;
                frames = _frames; first = _first; last = _last; audio = _audio;
            }
            string what = motion ? "ruch" : "zapis nagrania";
            void Msg(string s, long ms = 6000) { if (!motion) PlayMsg(s, ms); }
            if (frames < 2 || last <= first) { Cleanup(); Msg("za krótko – nic nie zapisano"); Log($"mini: {what} – za krótki, nic"); return; }
            double fps = Math.Clamp((frames - 1) / ((last - first) / 1000.0), 1, 30);
            string name = $"{(motion ? "ruch" : "mini kamera")} {DateTimeOffset.FromUnixTimeMilliseconds(first).ToLocalTime():yyyy-MM-dd HH.mm.ss}.mp4";
            string outFile = Path.Combine(outDir, name);
            string inv(double v) => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            string args = $"-hide_banner -loglevel error -y -f mjpeg -framerate {inv(fps)} -i \"{Path.Combine(_tmp, "obraz.mjpeg")}\" "
                + (audio > 0 ? $"-f s16le -ar 8000 -ac 1 -i \"{Path.Combine(_tmp, "dzwiek.pcm")}\" -af volume={gainDb}dB,alimiter=limit=0.9 -c:a aac -b:a 48k " : "")
                + $"-c:v libx264 -preset veryfast -crf 23 -pix_fmt yuv420p -movflags +faststart \"{outFile}\"";
            Msg($"zapisuję plik ({(last - first) / 1000} s)…", 120_000);
            _ = Task.Run(() =>
            {
                try
                {
                    Directory.CreateDirectory(outDir);
                    var psi = new ProcessStartInfo(ffmpeg, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
                    using var p = Process.Start(psi)!;
                    try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    string err = p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(300_000)) { try { p.Kill(); } catch (InvalidOperationException) { } }
                    if (p.HasExited && p.ExitCode == 0 && File.Exists(outFile))
                    {
                        Log($"mini: {what} – {outFile} ({(last - first) / 1000} s, {frames} klatek, {new FileInfo(outFile).Length / 1024} KB)");
                        Msg("zapisano: " + name, 10_000);
                        Cleanup();
                    }
                    else
                    {
                        Log($"mini: {what} – ffmpeg nie zrobił pliku: {err.Trim().Split('\n')[^1]} (surowe dane zostały w {_tmp})");
                        Msg("zapis nie wyszedł – szczegóły w logu", 10_000);
                    }
                }
                catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    Log($"mini: {what} – " + e.Message);
                    Msg("zapis nie wyszedł – szczegóły w logu", 10_000);
                }
            });
        }

        private void Cleanup()
        {
            try { Directory.Delete(_tmp, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The gain on 16-bit PCM; above 3/4 of full scale the level bends towards full scale
    /// (no hard clipping). The level before the gain is counted for <see cref="MicLevelLog"/>.</summary>
    private static byte[] MicAmplify(byte[] pcm)
    {
        var o = new byte[pcm.Length];
        const double knee = 24000, room = 32767 - knee;
        double gain = MicGain;
        double sumSq = 0; int peak = 0;
        for (int i = 0; i + 1 < pcm.Length; i += 2)
        {
            int x = (short)(pcm[i] | pcm[i + 1] << 8);
            sumSq += (double)x * x;
            peak = Math.Max(peak, Math.Abs(x));
            double y = x * gain, a = Math.Abs(y);
            if (a > knee) a = knee + room * (a - knee) / (a - knee + room);
            short v = (short)Math.Round(Math.Sign(y) * a);
            o[i] = (byte)v;
            o[i + 1] = (byte)(v >> 8);
        }
        lock (MicStatLock) { _micSumSq += sumSq; _micPeak = Math.Max(_micPeak, peak); _micN += pcm.Length / 2; }
        return o;
    }

    private static int LoadMicDb()
    {
        try { return File.Exists(MicFile) && int.TryParse(File.ReadAllText(MicFile).Trim(), out int d) ? Math.Clamp(d, MicDbMin, MicDbMax) : 24; }
        catch (IOException) { return 24; }
    }

    private static void SetMicDb(int db)
    {
        db = Math.Clamp(db, MicDbMin, MicDbMax);
        if (db == _micDb) return;
        _micDb = db;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MicFile)!);
            File.WriteAllText(MicFile, db.ToString());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Log($"mini: mikrofon wzmocnienie +{db} dB");
        _version++;
    }

    private static void MicLevelLog()
    {
        double sumSq; int peak, n;
        lock (MicStatLock) { sumSq = _micSumSq; peak = _micPeak; n = _micN; _micSumSq = 0; _micPeak = 0; _micN = 0; }
        if (n == 0) { Log("mini: mikrofon – brak dźwięku od kamery przez 10 s"); return; }
        static string Db(double v) => v <= 0 ? "-inf" : $"{20 * Math.Log10(v / 32768.0):F0}";
        Log($"mini: mikrofon 10 s: szczyt {Db(peak)} dBFS, średnio {Db(Math.Sqrt(sumSq / n))} dBFS (przed wzmocnieniem +{_micDb} dB)");
    }

    /// <summary>The card's state and its newest recording, asked on the live connection in the background.</summary>
    private static void SdRefresh(MiniCam cam)
    {
        if (Interlocked.Exchange(ref _sdBusy, 1) == 1) return;
        _ = Task.Run(() =>
        {
            try
            {
                if (cam.StorageInfo() is { } si) { _sdTotal = si.TotalMb; _sdUsed = si.UsedMb; }
                if (cam.NewestRecording() is { } nr) { Interlocked.Exchange(ref _sdNewestMs, nr.StartMs + nr.LengthMs); _sdNewestType = nr.Type; }
                _version++;
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or InvalidDataException) { }
            finally { Volatile.Write(ref _sdBusy, 0); }
        });
    }

    private static bool Charging(int code) => code == 1 || code == 139;

    private static void SetBattery((int Wifi, int Percent, int Charge) pw)
    {
        if (pw.Percent == _battPct && pw.Wifi == _wifiLevel && pw.Charge == _battCharge) return;
        // The log only on a new % or state: the current changes often while charging.
        if (pw.Percent != _battPct || pw.Charge != _battCharge) Log($"mini: bateria {pw.Percent}%, {(Charging(pw.Charge) ? "ładuje" : "na baterii")} (kod {pw.Charge}), Wi-Fi {pw.Wifi}");
        _battPct = pw.Percent; _wifiLevel = pw.Wifi; _battCharge = pw.Charge;
        _version++;
    }

    /// <summary>A fresh power report: the camera sends it after every login and has no working "get"
    /// (7.12), so a short control-only connection beside the view (tested: the view goes on).</summary>
    private static void BatteryRefresh(IPAddress ip, string prefix)
    {
        if (Interlocked.Exchange(ref _battSideBusy, 1) == 1) return;
        _ = Task.Run(() =>
        {
            try
            {
                var found = MiniCam.Discover(ip, prefix, 3, MiniWanted);
                if (found is null) return;
                using var side = new MiniCam(ip, prefix, _ => { });
                side.Connect(found.Value.Did, found.Value.Lsign, found.Value.Port, video: false);
                for (int i = 0; i < 30 && side.Power is null; i++) Thread.Sleep(100);
                if (side.Power is { } pw) SetBattery(pw);
            }
            catch (Exception e) when (e is IOException or SocketException or InvalidDataException or AggregateException
                                          or ObjectDisposedException or TimeoutException or System.Security.Cryptography.CryptographicException) { }
            finally { Volatile.Write(ref _battSideBusy, 0); }
        });
    }

    private static string? CameraIp(string? root)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root ?? "", "tuya", "urzadzenia.json")));
            foreach (var d in doc.RootElement.GetProperty("devices").EnumerateArray())
                if (d.TryGetProperty("category", out var c) && c.GetString() == "cdsxj" && d.TryGetProperty("ip", out var ip) && ip.GetString() is { Length: > 0 } s)
                {
                    _camName = d.TryGetProperty("name", out var n) ? n.GetString() ?? _camName : _camName;
                    return s;
                }
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException) { }
        return null;
    }

    // ---------------------------------------------------------------- state and commands

    private static void LoadState()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(StateFile));
            if (!doc.RootElement.TryGetProperty("camera", out var cam) || cam.ValueKind != JsonValueKind.Object) return;
            var dps = new Dictionary<string, JsonElement>();
            if (cam.TryGetProperty("dps", out var d))
                foreach (var kv in d.EnumerateObject()) dps[kv.Name] = kv.Value.Clone();
            // A switch just tapped keeps its new value for a moment, whatever an older file says.
            long now = Environment.TickCount64;
            lock (_heldUntil)
                foreach (var (dp, until) in _heldUntil)
                    if (now < until && _dps.TryGetValue(dp, out var mine)) dps[dp] = mine;
            if (cam.TryGetProperty("name", out var n)) _camName = n.GetString() ?? _camName;
            string before = string.Join(",", _dps.Select(kv => kv.Key + kv.Value.ToString()));
            _dps = dps;
            if (before != string.Join(",", dps.Select(kv => kv.Key + kv.Value.ToString()))) _version++;
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException) { }
    }

    /// <summary>A command to tuya\poller.py. Sent at once, in the order of the touches (a quick
    /// tap's stop must not overtake its start); only the answer is awaited in the background.</summary>
    private static void Send(string dp, string json)
    {
        UdpClient u;
        try
        {
            u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            byte[] cmd = Encoding.UTF8.GetBytes($"kamera {dp} {json}");
            u.Send(cmd, cmd.Length, new IPEndPoint(IPAddress.Loopback, 7801));
        }
        catch (SocketException) { CommandProblem("program kamery (tuya\\poller.py) nie działa"); return; }
        _ = Task.Run(async () =>
        {
            using (u)
            {
                try
                {
                    var t = u.ReceiveAsync();
                    // The LAN try (up to 3 s) and then the cloud: allow for both.
                    if (await Task.WhenAny(t, Task.Delay(8000)) == t && Encoding.UTF8.GetString(t.Result.Buffer) != "ok")
                        CommandProblem("kamera nie przyjęła polecenia");
                }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { CommandProblem("program kamery (tuya\\poller.py) nie działa"); }
            }
            _nextState = 0;
        });
    }

    /// <summary>The camera screen opened (12.12): tuya\poller.py checks at once whether the camera answers on
    /// the LAN, so the first arrow goes the working way (LAN, else straight through the cloud) without its
    /// 3 s LAN timeout. No answer is awaited.</summary>
    private static void SendCheck()
    {
        try
        {
            using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            byte[] cmd = Encoding.UTF8.GetBytes("kamera_sprawdz");
            u.Send(cmd, cmd.Length, new IPEndPoint(IPAddress.Loopback, 7801));
        }
        catch (SocketException) { }
    }

    // A failed command, shown under the arrows for 5 s (the picture hides the status line).
    private static volatile string _cmdMsg = "";
    private static long _cmdMsgUntil;
    private static void CommandProblem(string s)
    {
        _cmdMsg = s;
        _cmdMsgUntil = Environment.TickCount64 + 5000;
        _version++;
    }

    private static bool On(string dp) => _dps.TryGetValue(dp, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>The mini camera's 180° switch: shown at once, sent over the live connection in the
    /// background (the camera answers within ~3 s); on a refusal the camera's own value comes back.</summary>
    private static void MiniFlipTap()
    {
        var cam = _miniCam;
        if (cam is null) return;   // not connected yet: nothing to tell
        int next = _miniFlip == 4 ? 1 : 4;
        _miniFlip = next;
        _version++;
        _ = Task.Run(() =>
        {
            bool ok = cam.SetFlip(next);
            Log($"mini: obrót 180° {(next == 4 ? "wł." : "wył.")}{(ok ? "" : " – kamera nie przyjęła")}");
            if (!ok) { _miniFlip = cam.GetFlip() ?? 0; _version++; }
        });
    }

    /// <summary>The mini camera's night vision: auto -> off -> on -> auto (as the Tuya camera's switch). Shown
    /// at once, sent in the background; on a refusal the camera's own value comes back.</summary>
    private static void MiniIrTap()
    {
        var cam = _miniCam;
        if (cam is null || _miniIr == 0) return;   // not connected / not known yet
        int next = _miniIr == 3 ? 2 : _miniIr == 2 ? 1 : 3;
        _miniIr = next;
        _version++;
        _ = Task.Run(() =>
        {
            bool ok = cam.SetIrCut(next);
            Log($"mini: noktowizja {(next == 3 ? "auto" : next == 2 ? "wył." : "wł.")}{(ok ? "" : " – kamera nie przyjęła")}");
            if (!ok) { _miniIr = cam.GetIrCut() ?? 0; _version++; }
        });
    }

    /// <summary>A finger down: on a direction, the camera starts moving that way.</summary>
    public static void Down(int x, int y)
    {
        if (_mini) return;   // the mini camera has no pan / tilt
        for (int i = 0; i < Pad.Length; i++)
            if (Pad[i].R.Contains(x, y))
            {
                if (Pad[i].Dir.Length == 0) { Send("116", "true"); return; }
                _moving = i;
                Send("119", JsonSerializer.Serialize(Pad[i].Dir));
                _version++;
                return;
            }
    }

    /// <summary>The finger up: a held direction stops.</summary>
    public static void Up()
    {
        if (_moving < 0) return;
        _moving = -1;
        Send("116", "true");
        _version++;
    }

    /// <summary>A tap: one of the switches.</summary>
    public static void Tap(int x, int y)
    {
        if (TappedButton(x, y) is { } hit) Flash(hit);
        if (_mini ? TuyaThumb.Contains(x, y) : ThumbBox.Contains(x, y))
        {
            if (!_miniOn) SetMiniOn(true);   // the "on" button in the small picture's place
            else SetSource(!_mini);
            return;
        }
        if (_mini && _playing)
        {
            if (Timeline.Contains(x, y))
            {
                long pos = Interlocked.Read(ref _playPosMs);
                long t0 = DayStart(pos > 0 ? pos : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                long at = t0 + (long)((x - Timeline.X) * (double)DayMs / Timeline.Width);
                Interlocked.Exchange(ref _playCmd, Snap(at));
                return;
            }
            if (RecBackBtn.Contains(x, y)) { PlayStep(-1); return; }
            if (RecFwdBtn.Contains(x, y)) { PlayStep(1); return; }
            if (RecLiveBtn.Contains(x, y)) { Interlocked.Exchange(ref _playCmd, 0); return; }
            if (RecSaveBtn.Contains(x, y)) { SaveTap(); return; }
        }
        else if (_mini && _sdTotal > 0 && _miniCam is not null)
        {
            if (RecPlayBtn.Contains(x, y))
            {
                // From the newest finished recording's start (the camera lists finished minutes only).
                long newest = Interlocked.Read(ref _sdNewestMs);
                long start = newest > 0 ? newest - 60_000 : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 120_000;
                Interlocked.Exchange(ref _playCmd, start);
                return;
            }
            if (RecFormatBtn.Contains(x, y))
            {
                long now = Environment.TickCount64;
                if (_formatConfirmUntil != 0 && now < _formatConfirmUntil) { _formatConfirmUntil = 0; _formatWanted = true; }
                else _formatConfirmUntil = now + 5000;
                _version++;
                return;
            }
        }
        if (_mini)
        {
            if (MiniFlipBtn.Contains(x, y)) MiniFlipTap();
            else if (MiniIrBtn.Contains(x, y)) MiniIrTap();
            else if (MicBtn.Contains(x, y)) { _miniMic = !_miniMic; _version++; }
            else if (MicMinusBtn.Contains(x, y)) SetMicDb(_micDb - MicDbStep);
            else if (MicPlusBtn.Contains(x, y)) SetMicDb(_micDb + MicDbStep);
            else if (MiniOffBtn.Contains(x, y)) SetMiniOn(false);
            return;
        }
        for (int i = 0; i < Toggles.Length; i++)
        {
            if (!ToggleRect(i).Contains(x, y)) continue;
            string dp = Toggles[i].Dp;
            if (dp == "108")
            {
                // Night vision: auto -> off -> on -> auto.
                string cur = _dps.TryGetValue("108", out var v) ? v.ToString() : "0";
                string next = cur == "0" ? "1" : cur == "1" ? "2" : "0";
                Send("108", JsonSerializer.Serialize(next));
                _dps["108"] = JsonDocument.Parse(JsonSerializer.Serialize(next)).RootElement.Clone();
            }
            else
            {
                bool now = !On(dp);
                Send(dp, now ? "true" : "false");
                _dps[dp] = JsonDocument.Parse(now ? "true" : "false").RootElement.Clone();
            }
            lock (_heldUntil) _heldUntil[dp] = Environment.TickCount64 + 3000;
            _version++;
            return;
        }
    }

    /// <summary>The button under a tap on the current view, for its flash (the arrows have their own blue while held).</summary>
    private static Rectangle? TappedButton(int x, int y)
    {
        var list = new List<Rectangle>();
        if (_mini)
        {
            list.AddRange(new[] { MicBtn, MicMinusBtn, MicPlusBtn, MiniOffBtn, MiniFlipBtn, MiniIrBtn });
            if (_playing) list.AddRange(new[] { RecBackBtn, RecFwdBtn, RecLiveBtn, RecSaveBtn });
            else if (_sdTotal > 0) list.AddRange(new[] { RecPlayBtn, RecFormatBtn });
        }
        else
        {
            for (int i = 0; i < Toggles.Length; i++) list.Add(ToggleRect(i));
            if (!_miniOn) list.Add(ThumbBox);
        }
        foreach (var r in list) if (r.Contains(x, y)) return r;
        return null;
    }

    // ---------------------------------------------------------------- drawing

    public static void Draw(Graphics g)
    {
        g.Clear(Color.FromArgb(14, 16, 20));
        using var fBtn = new Font("Segoe UI", 26, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fT = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fS = new Font("Segoe UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        byte[]? frame, mini;
        lock (Lock) { frame = _frame; mini = _miniFrame; }
        // The other camera, small, the same place on both: a tap swaps them.
        if (_mini) DrawThumb(g, TuyaThumb, frame, VW, VH, _camName, _status, fS);
        else if (_miniOn) DrawThumb(g, MiniThumb, mini, MW, MH, "Mini kamera", _miniStatus, fS);
        else
        {
            // Switched off: a button to switch it on again.
            var r = ThumbBox;
            using (var bb = new SolidBrush(Btn(r, Color.FromArgb(58, 62, 70)))) g.FillRectangle(bb, r);
            g.DrawString("Mini kamera", fT, Brushes.White, new RectangleF(r.X, r.Y + 14, r.Width, 22), center);
            g.DrawString("wyłączona", fBtn, Brushes.LightGray, new RectangleF(r.X, r.Y + 40, r.Width, 38), center);
            g.DrawString("stuknij, by włączyć", fS, Brushes.LightGray, new RectangleF(r.X, r.Y + 88, r.Width, 22), center);
            using var edge = new Pen(Color.FromArgb(90, 96, 106));
            g.DrawRectangle(edge, r.X, r.Y, r.Width - 1, r.Height - 1);
        }
        if (_mini) { DrawMini(g, mini, fT, fS, center); return; }
        if (frame is not null)
        {
            using var bmp = new Bitmap(VW, VH, PixelFormat.Format32bppArgb);
            var data = bmp.LockBits(new Rectangle(0, 0, VW, VH), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try { Marshal.Copy(frame, 0, data.Scan0, frame.Length); }
            finally { bmp.UnlockBits(data); }
            g.DrawImageUnscaled(bmp, Video.X, Video.Y);
        }
        else
        {
            using (var bg = new SolidBrush(Color.FromArgb(24, 27, 33))) g.FillRectangle(bg, Video);
            g.DrawString(_camName, fT, Brushes.LightGray, new RectangleF(Video.X, Video.Y + 110, Video.Width, 24), center);
            g.DrawString(_status.Length > 0 ? _status : "czekam na obraz…", fS, Brushes.Gray,
                         new RectangleF(Video.X + 20, Video.Y + 140, Video.Width - 40, 80), center);
        }
        // Pan / tilt.
        using var pad = new SolidBrush(Color.FromArgb(58, 62, 70));
        using var held = new SolidBrush(Color.FromArgb(0, 120, 190));
        for (int i = 0; i < Pad.Length; i++)
        {
            g.FillRectangle(i == _moving ? held : pad, Pad[i].R);
            g.DrawString(Pad[i].Text, Pad[i].Dir.Length == 0 ? fT : fBtn, Brushes.White, Pad[i].R, center);
        }
        g.DrawString("przytrzymaj, by obracać", fS, Brushes.Gray, 616, 203);
        // Messages over the bottom of the picture (the small camera took their old place).
        string msg = Environment.TickCount64 < _cmdMsgUntil ? _cmdMsg : On("105") ? "tryb prywatności: obraz wyłączony" : "";
        if (msg.Length > 0)
        {
            var band = new Rectangle(Video.X, Video.Bottom - 24, Video.Width, 24);
            using (var bb = new SolidBrush(Color.FromArgb(200, 14, 16, 20))) g.FillRectangle(bb, band);
            g.DrawString(msg, fS, Brushes.IndianRed, new RectangleF(band.X + 8, band.Y, band.Width - 16, band.Height),
                         new StringFormat { LineAlignment = StringAlignment.Center });
        }
        // The switches.
        for (int i = 0; i < Toggles.Length; i++)
        {
            var r = ToggleRect(i);
            string dp = Toggles[i].Dp;
            string val;
            bool lit;
            if (dp == "108")
            {
                string v = _dps.TryGetValue("108", out var e) ? e.ToString() : "0";
                val = v == "1" ? "wył." : v == "2" ? "wł." : "auto";
                lit = v != "1";
            }
            else
            {
                lit = On(dp);
                val = lit ? "wł." : "wył.";
            }
            using (var tb = new SolidBrush(Btn(r, lit ? Color.FromArgb(0, 120, 190) : Color.FromArgb(58, 62, 70)))) g.FillRectangle(tb, r);
            g.DrawString(Toggles[i].Label, fT, Brushes.White, new RectangleF(r.X, r.Y + 10, r.Width, 26), center);
            g.DrawString(val, fBtn, Brushes.White, new RectangleF(r.X, r.Y + 36, r.Width, 40), center);
        }
    }

    /// <summary>The other camera, small: its picture scaled into <paramref name="r"/>, its name on a band at the bottom.</summary>
    private static void DrawThumb(Graphics g, Rectangle r, byte[]? frame, int w, int h, string name, string status, Font fS)
    {
        if (frame is not null)
        {
            using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try { Marshal.Copy(frame, 0, data.Scan0, frame.Length); }
            finally { bmp.UnlockBits(data); }
            var q = g.InterpolationMode;
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.DrawImage(bmp, r);
            g.InterpolationMode = q;
        }
        else
        {
            using (var bg = new SolidBrush(Color.FromArgb(24, 27, 33))) g.FillRectangle(bg, r);
            g.DrawString(status.Length > 0 ? status : "łączę…", fS, Brushes.Gray, new RectangleF(r.X + 6, r.Y + 6, r.Width - 12, r.Height - 30),
                         new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
        }
        var band = new Rectangle(r.X, r.Bottom - 20, r.Width, 20);
        using (var bb = new SolidBrush(Color.FromArgb(190, 14, 16, 20))) g.FillRectangle(bb, band);
        g.DrawString("⇄ " + name, fS, Brushes.White, new RectangleF(band.X, band.Y, band.Width, band.Height),
                     new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap });
        using var edge = new Pen(Color.FromArgb(90, 96, 106));
        g.DrawRectangle(edge, r.X, r.Y, r.Width - 1, r.Height - 1);
    }

    private static void DrawMic(Graphics g, Rectangle r, Color c, bool crossed)
    {
        var sm = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float cx = r.X + r.Width / 2f, top = r.Y + 8;
        using (var body = new GraphicsPath())
        {
            // The capsule: 12 wide, 20 tall, round at both ends.
            body.AddArc(cx - 6, top, 12, 12, 180, 180);
            body.AddArc(cx - 6, top + 8, 12, 12, 0, 180);
            body.CloseFigure();
            using var b = new SolidBrush(c);
            g.FillPath(b, body);
        }
        using (var pen = new Pen(c, 2.4f))
        {
            g.DrawArc(pen, cx - 11, top + 4, 22, 22, 0, 180);           // the holder
            g.DrawLine(pen, cx, top + 26, cx, top + 31);                 // the stem
            g.DrawLine(pen, cx - 7, top + 32, cx + 7, top + 32);         // the base
        }
        if (crossed)
        {
            using var strike = new Pen(Color.IndianRed, 3f);
            g.DrawLine(strike, r.X + 10, r.Bottom - 8, r.Right - 10, r.Y + 8);
        }
        g.SmoothingMode = sm;
    }

    /// <summary>The played day under the picture: 0-24 h, the recordings blue (continuous) or orange
    /// (motion), the played moment a white line. A tap plays from there (Tap).</summary>
    private static void DrawTimeline(Graphics g, long pos, Font fS)
    {
        var r = Timeline;
        long t0 = DayStart(pos > 0 ? pos : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        float X(long ms) => r.X + (float)((ms - t0) * (double)r.Width / DayMs);
        var bar = new RectangleF(r.X, r.Y, r.Width, 14);
        using (var bg = new SolidBrush(Color.FromArgb(40, 44, 52))) g.FillRectangle(bg, bar);
        using (var cont = new SolidBrush(Color.FromArgb(0, 120, 190)))
        using (var motion = new SolidBrush(Color.FromArgb(230, 140, 30)))
        {
            foreach (var rec in _recs)
            {
                if (rec.EndMs <= t0 || rec.StartMs >= t0 + DayMs) continue;
                float a = Math.Max(X(rec.StartMs), r.X), b = Math.Min(X(rec.EndMs), r.Right);
                g.FillRectangle(rec.Type == 12 ? motion : cont, a, bar.Y, Math.Max(2, b - a), bar.Height);
            }
            // The motion the server saw (9.12; its recordings are on the PC, the card keeps ~2 h).
            foreach (var (st, en) in MotionMarks())
            {
                if (en <= t0 || st >= t0 + DayMs) continue;
                float a = Math.Max(X(st), r.X), b = Math.Min(X(en), r.Right);
                g.FillRectangle(motion, a, bar.Y, Math.Max(2, b - a), bar.Height);
            }
        }
        using var tick = new Pen(Color.FromArgb(110, 116, 126));
        using var fSmall = new Font("Segoe UI", 11, FontStyle.Regular, GraphicsUnit.Pixel);
        for (int h = 0; h <= 24; h++)
        {
            float x = r.X + h * r.Width / 24f;
            g.DrawLine(tick, x, bar.Bottom, x, bar.Bottom + (h % 3 == 0 ? 5 : 3));
            if (h % 3 == 0 && h < 24) g.DrawString(h.ToString(), fSmall, Brushes.Gray, x + 2, bar.Bottom + 2);
        }
        if (pos > 0)
        {
            using var mark = new Pen(Color.White, 2);
            float x = X(pos);
            g.DrawLine(mark, x, r.Y - 2, x, bar.Bottom + 2);
        }
    }

    private static void DrawMini(Graphics g, byte[]? frame, Font fT, Font fS, StringFormat center)
    {
        if (frame is not null)
        {
            using var bmp = new Bitmap(MW, MH, PixelFormat.Format32bppArgb);
            var data = bmp.LockBits(new Rectangle(0, 0, MW, MH), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try { Marshal.Copy(frame, 0, data.Scan0, frame.Length); }
            finally { bmp.UnlockBits(data); }
            g.DrawImageUnscaled(bmp, MiniVideo.X, MiniVideo.Y);
        }
        else
        {
            using (var bg = new SolidBrush(Color.FromArgb(24, 27, 33))) g.FillRectangle(bg, MiniVideo);
            g.DrawString("Mini kamera", fT, Brushes.LightGray, new RectangleF(MiniVideo.X, MiniVideo.Y + 170, MiniVideo.Width, 24), center);
            g.DrawString(_miniStatus.Length > 0 ? _miniStatus : "czekam na obraz…", fS, Brushes.Gray,
                         new RectangleF(MiniVideo.X + 20, MiniVideo.Y + 200, MiniVideo.Width - 40, 80), center);
        }
        // The column on the right (user 7.12: battery and microphone at the top, then the recordings).
        const float x = 600;
        string net = _wifiLevel >= 0 ? $"Wi-Fi {_wifiLevel}/6" : "";
        if (_miniFps > 0 || net.Length > 0) g.DrawString((_miniFps > 0 ? $"{_miniFps} kl./s, 640×480   " : "") + net, fS, Brushes.Gray, x, 424);
        // A recording, not live: said on the picture itself.
        if (_playing)
        {
            long pos = Interlocked.Read(ref _playPosMs);
            string tag = pos > 0 ? $"▶ nagranie z {DateTimeOffset.FromUnixTimeMilliseconds(pos).ToLocalTime():HH:mm:ss}" : "▶ nagranie";
            var size = g.MeasureString(tag, fT);
            var tagR = new RectangleF(MiniVideo.X + 6, MiniVideo.Y + 6, size.Width + 12, 24);
            using (var tb = new SolidBrush(Color.FromArgb(200, 120, 30, 30))) g.FillRectangle(tb, tagR);
            g.DrawString(tag, fT, Brushes.White, tagR, new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
        }
        // A problem while the picture is still there: a band over the bottom of the picture.
        if (frame is not null && _miniStatus.Length > 0)
        {
            var band = new Rectangle(MiniVideo.X, MiniVideo.Bottom - 24, MiniVideo.Width, 24);
            using (var bb = new SolidBrush(Color.FromArgb(200, 14, 16, 20))) g.FillRectangle(bb, band);
            g.DrawString(_miniStatus, fS, Brushes.IndianRed, new RectangleF(band.X + 8, band.Y, band.Width - 16, band.Height),
                         new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap });
        }
        // The battery, white, where the phone note was (user 7.12: "procenty i mA").
        if (_battPct >= 0)
        {
            g.DrawString($"Bateria {_battPct}%", fT, Brushes.White, new RectangleF(x, 8, 136, 22));
            // 0 battery, 1 in between, 2 charging (the LOQ); 3 charging, 4 charged = the charging LED off (user 7.12).
            // From the Linklemo app: the third number 1 or 139 = charging (it is not mA); the app has no "full" state.
            string how = !Charging(_battCharge) ? "na baterii" : _battPct >= 100 ? "pełna, na zasilaczu" : "ładuje";
            g.DrawString(how, fS, Brushes.White, new RectangleF(x, 30, 136, 20),
                         new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap });
        }
        else g.DrawString("Bateria: czekam na odczyt", fS, Brushes.White, new RectangleF(x, 8, 136, 40));
        // The microphone: blue while listening, crossed out while off.
        using (var mb = new SolidBrush(Btn(MicBtn, _miniMic ? Color.FromArgb(0, 120, 190) : Color.FromArgb(58, 62, 70)))) g.FillRectangle(mb, MicBtn);
        DrawMic(g, MicBtn, _miniMic ? Color.White : Color.FromArgb(200, 204, 210), crossed: !_miniMic);
        // Switch the mini camera off (the "on" button then takes the small picture's place).
        // The microphone's loudness: - +NN dB +.
        // the - / + buttons
        {
            using (var b1 = new SolidBrush(Btn(MicMinusBtn, Color.FromArgb(58, 62, 70)))) g.FillRectangle(b1, MicMinusBtn);
            using (var b2 = new SolidBrush(Btn(MicPlusBtn, Color.FromArgb(58, 62, 70)))) g.FillRectangle(b2, MicPlusBtn);
        }
        using (var fPm = new Font("Segoe UI", 20, FontStyle.Bold, GraphicsUnit.Pixel))
        {
            g.DrawString("−", fPm, _micDb > MicDbMin ? Brushes.White : Brushes.Gray, MicMinusBtn, center);
            g.DrawString("+", fPm, _micDb < MicDbMax ? Brushes.White : Brushes.Gray, MicPlusBtn, center);
        }
        g.DrawString($"+{_micDb} dB", fT, Brushes.White, new RectangleF(MicMinusBtn.Right, MicMinusBtn.Y, MicPlusBtn.X - MicMinusBtn.Right, MicMinusBtn.Height), center);
        // The recordings (SD card).
        using (var rp = new SolidBrush(Color.FromArgb(30, 34, 41))) g.FillRectangle(rp, RecPanel);
        var oneLine = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
        if (_playing)
        {
            long pos = Interlocked.Read(ref _playPosMs);
            g.DrawString("Odtwarzanie", fT, Brushes.White, RecPanel.X + 6, RecPanel.Y + 4);
            if (pos > 0)
                g.DrawString($"{DateTimeOffset.FromUnixTimeMilliseconds(pos).ToLocalTime():HH:mm:ss}", fT, Brushes.White,
                             new RectangleF(RecPanel.X, RecPanel.Y + 4, RecPanel.Width - 6, 22), new StringFormat { Alignment = StringAlignment.Far });
            var saver = _saver;
            string line = saver is not null ? $"zapis {saver.Seconds / 60}:{saver.Seconds % 60:00} – stuknij Pobierz, by skończyć" : _playMsg;
            if (line.Length > 0)
                g.DrawString(line, fS, saver is not null ? Brushes.IndianRed : Brushes.LightGray, new RectangleF(RecPanel.X + 6, RecPanel.Y + 25, RecPanel.Width - 10, 18), oneLine);
            using (var bx = new SolidBrush(Btn(RecBackBtn, Color.FromArgb(58, 62, 70)))) g.FillRectangle(bx, RecBackBtn);
            using (var bx = new SolidBrush(Btn(RecFwdBtn, Color.FromArgb(58, 62, 70)))) g.FillRectangle(bx, RecFwdBtn);
            using (var bx = new SolidBrush(Btn(RecLiveBtn, Color.FromArgb(58, 62, 70)))) g.FillRectangle(bx, RecLiveBtn);
            using (var sb = new SolidBrush(Btn(RecSaveBtn, saver is not null ? Color.FromArgb(170, 40, 40) : Color.FromArgb(58, 62, 70)))) g.FillRectangle(sb, RecSaveBtn);
            g.DrawString("◀ 5 min", fT, Brushes.White, RecBackBtn, center);
            g.DrawString("5 min ▶", fT, Brushes.White, RecFwdBtn, center);
            g.DrawString("Na żywo", fT, Brushes.White, RecLiveBtn, center);
            g.DrawString(saver is not null ? $"Zapis\n{saver.Seconds / 60}:{saver.Seconds % 60:00}" : "Pobierz", fT, Brushes.White, RecSaveBtn, center);
            DrawTimeline(g, pos, fS);
        }
        else
        {
            g.DrawString("Nagrania (karta SD)", fT, Brushes.White, RecPanel.X + 6, RecPanel.Y + 4);
            if (_sdTotal > 0)
            {
                g.DrawString($"zajęte {_sdUsed} z {_sdTotal} MB", fS, Brushes.White, RecPanel.X + 6, RecPanel.Y + 26);
                long newest = Interlocked.Read(ref _sdNewestMs);
                string info = _formatMsg.Length > 0 ? _formatMsg
                    : MotionEnabled ? MotionInfo()
                    : newest > 0 ?$"{(_sdNewestType switch { 255 => "nagrywa ciągle", 12 => "nagrywa przy ruchu", _ => $"typ {_sdNewestType}" })}, ost. {DateTimeOffset.FromUnixTimeMilliseconds(newest).ToLocalTime():HH:mm}"
                    : "brak nagrań";
                g.DrawString(info, fS, _formatMsg.Length > 0 ? Brushes.White : Brushes.LightGray, new RectangleF(RecPanel.X + 6, RecPanel.Y + 44, RecPanel.Width - 10, 18), oneLine);
                using (var bx = new SolidBrush(Btn(RecPlayBtn, Color.FromArgb(58, 62, 70)))) g.FillRectangle(bx, RecPlayBtn);
                g.DrawString("▶ Odtwórz", fT, Brushes.White, RecPlayBtn, center);
                bool confirm = _formatConfirmUntil != 0;
                using (var fb = new SolidBrush(Btn(RecFormatBtn, confirm ? Color.FromArgb(170, 40, 40) : Color.FromArgb(58, 62, 70)))) g.FillRectangle(fb, RecFormatBtn);
                g.DrawString(confirm ? "Na pewno? Stuknij znowu" : "Skasuj wszystko", fS, Brushes.White, RecFormatBtn, center);
            }
            else g.DrawString(_sdTotal == 0 ? "brak karty" : "czekam na odczyt karty", fS, Brushes.Gray, RecPanel.X + 6, RecPanel.Y + 26);
        }
        using (var ob = new SolidBrush(Btn(MiniOffBtn, Color.FromArgb(58, 62, 70)))) g.FillRectangle(ob, MiniOffBtn);
        g.DrawString("Wyłącz mini kamerę", fS, Brushes.White, MiniOffBtn, center);
        // The 180° switch (the camera turns the picture itself, the phone app too).
        bool live = _miniCam is not null && _miniFlip != 0;
        bool turned = _miniFlip == 4;
        using (var bb = new SolidBrush(Btn(MiniFlipBtn, turned ? Color.FromArgb(0, 120, 190) : Color.FromArgb(58, 62, 70)))) g.FillRectangle(bb, MiniFlipBtn);
        DrawTwoLine(g, MiniFlipBtn, "Obrót 180°", !live ? "—" : turned ? "wł." : "wył.", live, fS, fT);
        // Night vision: blue while it is not off (auto or on), as the Tuya camera's switch.
        int ir = _miniCam is not null ? _miniIr : 0;
        using (var ib = new SolidBrush(Btn(MiniIrBtn, ir is 1 or 3 ? Color.FromArgb(0, 120, 190) : Color.FromArgb(58, 62, 70)))) g.FillRectangle(ib, MiniIrBtn);
        DrawTwoLine(g, MiniIrBtn, "Noktowizja", ir switch { 1 => "wł.", 2 => "wył.", 3 => "auto", _ => "—" }, ir != 0, fS, fT);
    }

    private static void DrawTwoLine(Graphics g, Rectangle r, string label, string value, bool known, Font fS, Font fT)
    {
        var c = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        var brush = known ? Brushes.White : Brushes.Gray;
        g.DrawString(label, fS, brush, new RectangleF(r.X, r.Y + 1, r.Width, 17), c);
        g.DrawString(value, fT, brush, new RectangleF(r.X, r.Y + 17, r.Width, 19), c);
    }
}
