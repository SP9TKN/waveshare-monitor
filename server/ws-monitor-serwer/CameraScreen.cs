using System.Diagnostics;
using System.Drawing;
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
/// </summary>
internal static class CameraScreen
{
    private const int VW = 600, VH = 338;
    private static readonly Rectangle Video = new(6, 6, VW, VH);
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
    /// <summary>The picture's place (it stays as it is in the panel's light mode).</summary>
    public static Rectangle VideoArea => Video;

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
        lock (Lock)
        {
            _wantTick = Environment.TickCount64;
            if (_thread is null)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "camera" };
                _thread.Start();
            }
        }
        long now = Environment.TickCount64;
        if (now >= _nextState)
        {
            _nextState = now + 2000;
            LoadState();
        }
        if (_cmdMsgUntil != 0 && now >= _cmdMsgUntil) { _cmdMsgUntil = 0; _version++; }   // the message goes
    }

    private static bool Wanted() { lock (Lock) return Environment.TickCount64 - _wantTick < 5000; }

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
            if (!Wanted()) { Thread.Sleep(500); continue; }
            var cfg = Config();
            cfg.TryGetValue("__root", out var root);
            string ffmpeg = Path.Combine(root ?? "", "tools", "ffmpeg", "ffmpeg.exe");
            string ip = CameraIp(root) ?? "192.168.0.46";
            if (!File.Exists(ffmpeg)) { Status("brak ffmpeg (tools\\ffmpeg\\ffmpeg.exe)"); Thread.Sleep(5000); continue; }
            string url = $"rtsp://{ip}:8554/profile1";
            Status("łączę z obrazem…");
            // nobuffer / low_delay: the picture as fresh as possible (steering the camera by it).
            // Every frame as the camera sends it (15 a second): "-r 10" held the picture back
            // ~0.35 s more (measured 27.11 by the camera's clock overlay: 0.6 s -> 0.2-0.26 s).
            var psi = new ProcessStartInfo(ffmpeg,
                $"-hide_banner -loglevel error -fflags nobuffer -flags low_delay -rtsp_transport tcp -i \"{url}\" -an -vf scale={VW}:{VH} -fps_mode passthrough -f rawvideo -pix_fmt bgra -")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            try
            {
                using var p = Process.Start(psi)!;
                var err = new StringBuilder();
                p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (err) err.AppendLine(e.Data); };
                p.BeginErrorReadLine();
                var s = p.StandardOutput.BaseStream;
                var buf = new byte[VW * VH * 4];
                while (Wanted())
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
                    _status = "";
                    _version++;
                }
                try { if (!p.HasExited) p.Kill(); } catch (InvalidOperationException) { }
                string e2;
                lock (err) e2 = err.ToString().Trim();
                if (Wanted()) { Status("obraz przerwany" + (e2.Length > 0 ? ": " + e2.Split('\n')[^1] : "")); Thread.Sleep(3000); }
            }
            catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Status("ffmpeg: " + e.Message);
                Thread.Sleep(5000);
            }
            lock (Lock) _frame = null;
        }
    }

    private static void Status(string s) { _status = s; _version++; }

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

    /// <summary>A finger down: on a direction, the camera starts moving that way.</summary>
    public static void Down(int x, int y)
    {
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

    // ---------------------------------------------------------------- drawing

    public static void Draw(Graphics g)
    {
        g.Clear(Color.FromArgb(14, 16, 20));
        using var fBtn = new Font("Segoe UI", 26, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fT = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fS = new Font("Segoe UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        byte[]? frame;
        lock (Lock) frame = _frame;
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
        g.DrawString("przytrzymaj, by obracać", fS, Brushes.Gray, 616, 210);
        bool privacy = On("105");
        if (privacy) g.DrawString("tryb prywatności: obraz wyłączony", fS, Brushes.IndianRed, 616, 232);
        if (Environment.TickCount64 < _cmdMsgUntil)
            g.DrawString(_cmdMsg, fS, Brushes.IndianRed, new RectangleF(612, 254, 186, 40));
        // The switches.
        using var on = new SolidBrush(Color.FromArgb(0, 120, 190));
        using var off = new SolidBrush(Color.FromArgb(58, 62, 70));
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
            g.FillRectangle(lit ? on : off, r);
            g.DrawString(Toggles[i].Label, fT, Brushes.White, new RectangleF(r.X, r.Y + 10, r.Width, 26), center);
            g.DrawString(val, fBtn, Brushes.White, new RectangleF(r.X, r.Y + 36, r.Width, 40), center);
        }
    }
}
