using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace CydMonitor;

/// <summary>
/// The panel's power screen (27.11): the Tuya metering plugs of the user's account, from the files
/// tuya\poller.py keeps in %LOCALAPPDATA%\ws-monitor-serwer (plugs on this network every 5 s, the
/// rest through the Tuya cloud every 3 minutes):
///  - tuya-stan.json      now: W, A, V, on / off, today's and this month's kWh per plug;
///  - tuya-historia.json  the power, a mean per minute, of the last 24 h per plug;
///  - tuya-energia.json   Wh per plug and day.
/// Three views: the tiles (and the SUMA bar over them); a plug's card (a tap on its tile: readings,
/// cost, charts, on / off - off asked twice); the SUMA card (a tap on the bar: totals, cost, the
/// price of a kWh on a slider, charts, the plugs side by side). The server keeps the program
/// running: the day's and month's sums are only counted while it runs.
/// </summary>
internal static class PowerScreen
{
    private static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Options.DataFolder);
    private static readonly string StateFile = Path.Combine(Dir, "tuya-stan.json");
    private static readonly string HistFile = Path.Combine(Dir, "tuya-historia.json");
    private static readonly string EnergyFile = Path.Combine(Dir, "tuya-energia.json");
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private const int PollerPort = 7801;

    private static long _nextCheck, _nextLoad, _nextHist;
    private static string _raw = "";
    private static volatile int _version;
    private static List<Plug> _all = new();
    private static HashSet<string> _hidden = new();
    private static List<string> _order = new();
    /// <summary>The plugs on show: all but those hidden in the panel's settings, in the chosen order
    /// (27.11, user: position 1 = top left, 5 = bottom left); plugs never placed follow in the
    /// state's order.</summary>
    private static List<Plug> Shown
    {
        get
        {
            var order = _order;
            return _all.Where(p => !_hidden.Contains(p.Id))
                       .OrderBy(p => order.IndexOf(p.Id) is int k and >= 0 ? k : int.MaxValue)
                       .ToList();
        }
    }
    /// <summary>Every plug of the account (the settings list them, to place or hide).</summary>
    public static IReadOnlyList<(string Id, string Name)> AllPlugs => _all.Select(p => (p.Id, p.Name)).ToList();
    /// <summary>Plugs left off the screen (their ids), from the options.</summary>
    public static HashSet<string> Hidden { get => _hidden; set { _hidden = value; _version++; } }
    /// <summary>The tiles' order (plug ids), from the options.</summary>
    public static List<string> Order { get => _order; set { _order = value; _version++; } }
    /// <summary>The plugs on show, as ids in their order on the screen.</summary>
    public static List<string> ShownIds => Shown.Select(p => p.Id).ToList();
    /// <summary>A plug's place on the screen (1 = top left), 0 when hidden.</summary>
    public static int PositionOf(string id) => ShownIds.IndexOf(id) + 1;

    /// <summary>What a browser shows of a plug next to its place (SettingsWeb).</summary>
    public sealed record PlugInfo(string Id, string Name, string Src, bool? Online, double? W);
    public static IReadOnlyList<PlugInfo> Infos => _all.Select(p => new PlugInfo(p.Id, p.Name, p.Src, p.Online, p.W)).ToList();
    private static Dictionary<string, List<(long Min, double W)>> _hist = new();
    private static Dictionary<string, Dictionary<string, double>> _days = new();

    // What is on show: null = the tiles, "" = the SUMA card, else a plug's id.
    private static volatile string? _sel;
    private static volatile bool _confirm;
    private static volatile string _msg = "";
    private static double _price = 1.20, _priceShown = double.NaN;

    /// <summary>The price of a kWh in zl, kept by the session in its options.</summary>
    public static double Price { get => _price; set { _price = Math.Clamp(value, 0.10, 5.00); _version++; } }
    /// <summary>Set by the session: a new price chosen on the SUMA card (to be saved).</summary>
    public static Action<double>? PriceChanged;

    private sealed record Plug(string Id, string Name, bool? Online, string Src, bool? On, double? W, double? A, double? V,
                               long? Age, double Today, double Month);

    public static int Version => _version;

    // ---------------------------------------------------------------- the program and its files

    private static string? Script()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            string p = Path.Combine(d.FullName, "tuya", "poller.py");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    /// <summary>
    /// Called every frame (any screen): every 30 s, if the state is older than a minute, the
    /// program is started (it runs one copy at a time by itself).
    /// </summary>
    public static void KeepRunning()
    {
        long now = Environment.TickCount64;
        if (now < _nextCheck) return;
        _nextCheck = now + 30_000;
        try
        {
            if (File.Exists(StateFile) && DateTime.UtcNow - File.GetLastWriteTimeUtc(StateFile) < TimeSpan.FromSeconds(60)) return;
            if (StartPoller()) Console.WriteLine("\n  [prad] uruchamiam odczyt gniazdek Tuya (tuya\\poller.py)");
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            Console.WriteLine($"\n  [prad] nie moge uruchomic odczytu Tuya: {e.Message}");
        }
    }

    private static bool StartPoller()
    {
        if (Script() is not { } script) return false;
        var psi = new ProcessStartInfo("pythonw.exe", $"\"{script}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(script)!,
        };
        Process.Start(psi)?.Dispose();
        return true;
    }

    /// <summary>
    /// The account's device list fetched from the Tuya cloud again (tuya\urzadzenia.py: devices
    /// added in the Tuya app, with their keys) - "Szukaj nowych urządzeń" on the web page. Its
    /// output (names, categories; no keys), or why it failed.
    /// </summary>
    public static (bool Ok, string Output) FetchDeviceList()
    {
        if (Script() is not { } script) return (false, "brak tuya\\poller.py");
        string dir = Path.GetDirectoryName(script)!;
        try
        {
            var psi = new ProcessStartInfo("python.exe", $"\"{Path.Combine(dir, "urzadzenia.py")}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEndAsync();
            string output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(90_000)) { try { p.Kill(); } catch (InvalidOperationException) { } return (false, "chmura Tuya nie odpowiada"); }
            return (p.ExitCode == 0, p.ExitCode == 0 ? output : (output + err.Result).Trim());
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return (false, e.Message);
        }
    }

    /// <summary>
    /// The program started anew - it builds its list of plugs when it starts: asked to save and
    /// stop ('przeladuj'), then started once its one-copy lock (UDP 127.0.0.1:7801) is free.
    /// </summary>
    public static void RestartPoller()
    {
        try
        {
            using (var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                u.Client.ReceiveTimeout = 6000;
                byte[] cmd = Encoding.ASCII.GetBytes("przeladuj");
                u.Send(cmd, cmd.Length, new IPEndPoint(IPAddress.Loopback, PollerPort));
                var from = new IPEndPoint(IPAddress.Any, 0);
                try { u.Receive(ref from); } catch (SocketException) { }   // not running: just start it
            }
            for (int i = 0; i < 60; i++)
            {
                try { using var free = new UdpClient(new IPEndPoint(IPAddress.Loopback, PollerPort)); break; }
                catch (SocketException) { Thread.Sleep(200); }
            }
            StartPoller();
            _nextLoad = 0;
            Console.WriteLine("\n  [prad] odczyt gniazdek Tuya uruchomiony od nowa (nowa lista urzadzen)");
        }
        catch (Exception e) when (e is SocketException or System.ComponentModel.Win32Exception or IOException)
        {
            Console.WriteLine($"\n  [prad] ponowne uruchomienie odczytu Tuya: {e.Message}");
        }
    }

    /// <summary>The files again: the state at most every 2 s, the history every 20 s.</summary>
    public static void Load()
    {
        long now = Environment.TickCount64;
        if (now >= _nextLoad)
        {
            _nextLoad = now + 2000;
            LoadState();
        }
        if (now >= _nextHist)
        {
            _nextHist = now + 20_000;
            LoadHistory();
        }
        if (_priceShown != _price) { _priceShown = _price; _version++; }
    }

    private static void LoadState()
    {
        string raw;
        try { raw = File.ReadAllText(StateFile); }
        catch (IOException) { return; }
        if (raw == _raw) return;
        _raw = raw;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var list = new List<Plug>();
            foreach (var p in doc.RootElement.GetProperty("plugs").EnumerateArray())
            {
                static double? D(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
                static bool? B(JsonElement e, string k) => e.TryGetProperty(k, out var v) ? v.ValueKind == JsonValueKind.True ? true : v.ValueKind == JsonValueKind.False ? false : null : null;
                list.Add(new Plug(p.GetProperty("id").GetString() ?? "", p.GetProperty("name").GetString() ?? "?", B(p, "online"),
                                  p.TryGetProperty("src", out var s) ? s.GetString() ?? "" : "", B(p, "on"),
                                  D(p, "w"), D(p, "a"), D(p, "v"), (long?)D(p, "age"),
                                  D(p, "today_kwh") ?? 0, D(p, "month_kwh") ?? 0));
            }
            _all = list;
            _version++;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
    }

    private static void LoadHistory()
    {
        try
        {
            using var h = JsonDocument.Parse(File.ReadAllText(HistFile));
            var hist = new Dictionary<string, List<(long, double)>>();
            foreach (var kv in h.RootElement.EnumerateObject())
            {
                var l = new List<(long, double)>();
                foreach (var pt in kv.Value.EnumerateArray()) l.Add((pt[0].GetInt64(), pt[1].GetDouble()));
                hist[kv.Name] = l;
            }
            _hist = hist;
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or KeyNotFoundException) { }
        try
        {
            using var en = JsonDocument.Parse(File.ReadAllText(EnergyFile));
            var days = new Dictionary<string, Dictionary<string, double>>();
            foreach (var kv in en.RootElement.EnumerateObject())
            {
                var d = new Dictionary<string, double>();
                foreach (var day in kv.Value.EnumerateObject()) d[day.Name] = day.Value.GetDouble();
                days[kv.Name] = d;
            }
            _days = days;
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException) { }
        _version++;
    }

    // ---------------------------------------------------------------- formats

    private static string Kwh(double v) => v.ToString(v < 1 ? "0.000" : v < 10 ? "0.00" : "0.0", Inv).Replace('.', ',');
    private static string Num(double v, string f) => v.ToString(f, Inv).Replace('.', ',');
    private static string Zl(double kwh) => Num(kwh * _price, kwh * _price < 10 ? "0.00" : "0.0") + " zł";

    // ---------------------------------------------------------------- layout

    // Four tiles a row; more than two rows scroll (27.11, user: "jak bedzie wiecej urzadzen to zrob
    // przesuwna belke") - the tiles keep the two-row height and a bar shows on the right.
    private const int Gap = 6, Top = 46, Cols = 4, VisibleRows = 2;
    private const int TileBarX = Proto.W - 9, TileBarW = 6, TileBarRoom = 14;
    private static int _tileScroll;
    private static int TileRows(int count) => (count + Cols - 1) / Cols;
    private static bool Scrolls(int count) => TileRows(count) > VisibleRows;
    private static int TileH(int count)
    {
        int rows = Scrolls(count) ? VisibleRows : Math.Max(1, TileRows(count));
        return (Proto.H - Top - Gap * (rows + 1)) / rows;
    }
    private static int TilesH(int count) => Gap + TileRows(count) * (TileH(count) + Gap);
    private static int TileMaxScroll(int count) => Scrolls(count) ? Math.Max(0, TilesH(count) - (Proto.H - Top)) : 0;
    /// <summary>The tiles scroll (more than two rows of them, on the tiles view).</summary>
    public static bool TilesScroll => _sel is null && Scrolls(Shown.Count);
    /// <summary>How far the tiles are scrolled (px).</summary>
    public static int TileScroll
    {
        get => _tileScroll;
        set
        {
            int v = Math.Clamp(value, 0, TileMaxScroll(Shown.Count));
            if (v != _tileScroll) { _tileScroll = v; _version++; }
        }
    }
    /// <summary>The tiles' height against what shows of them: a finger on the bar moves them this much faster.</summary>
    public static double TileScrollRatio => TilesH(Shown.Count) / (double)(Proto.H - Top);
    /// <summary>A finger came down on the tiles' scroll bar.</summary>
    public static bool OnTileScrollBar(int x, int y) => TilesScroll && x >= TileBarX - 18 && y >= Top;
    private static readonly Rectangle SumBar = new(6, 4, Proto.W - 12, 40);
    private static readonly Rectangle BackBtn = new(8, 6, 150, 36);
    private static readonly Rectangle OnOffBtn = new(12, 330, 230, 52);
    private static readonly Rectangle YesBtn = new(12, 330, 112, 52), NoBtn = new(130, 330, 112, 52);
    // The SUMA card's price slider.
    private static readonly Rectangle PriceTrack = new(26, 360, 200, 8);
    private const double PriceMin = 0.30, PriceMax = 2.50;

    /// <summary>Tile i of count, where it is now (scrolled; room kept for the bar when it scrolls).</summary>
    private static Rectangle Tile(int i, int count)
    {
        bool sc = Scrolls(count);
        int tw = (Proto.W - (sc ? TileBarRoom : 0) - Gap * (Cols + 1)) / Cols, th = TileH(count);
        int y = Top + Gap + (i / Cols) * (th + Gap) - (sc ? _tileScroll : 0);
        return new Rectangle(Gap + (i % Cols) * (tw + Gap), y, tw, th);
    }

    // ---------------------------------------------------------------- touch

    /// <summary>A tap on the power screen.</summary>
    public static void Tap(int x, int y)
    {
        var plugs = Shown;
        string? sel = _sel;
        if (sel is null)
        {
            if (SumBar.Contains(x, y)) { Open(""); return; }
            if (y < Top || (Scrolls(plugs.Count) && x >= TileBarX - 4)) return;
            for (int i = 0; i < plugs.Count; i++)
                if (Tile(i, plugs.Count).Contains(x, y)) { Open(plugs[i].Id); return; }
            return;
        }
        if (BackBtn.Contains(x, y)) { Open(null); return; }
        if (sel.Length == 0) return;   // the SUMA card: the slider goes through SlideTo
        var p = plugs.FirstOrDefault(q => q.Id == sel);
        if (p is null) return;
        if (_confirm)
        {
            if (YesBtn.Contains(x, y)) { _confirm = false; Switch(p, false); }
            else if (NoBtn.Contains(x, y)) { _confirm = false; _msg = ""; }
            _version++;
            return;
        }
        if (OnOffBtn.Contains(x, y))
        {
            // Off is asked again (a fridge, the UPS); on goes at once.
            if (p.On == true) _confirm = true;
            else Switch(p, true);
            _version++;
        }
    }

    private static void Open(string? sel)
    {
        _sel = sel;
        _confirm = false;
        _msg = "";
        _nextHist = 0;   // the charts fresh
        _version++;
    }

    /// <summary>The finger came down on the SUMA card's price slider.</summary>
    public static bool SliderAt(int x, int y) =>
        _sel is "" && x >= PriceTrack.Left - 14 && x <= PriceTrack.Right + 14 && y >= PriceTrack.Top - 22 && y <= PriceTrack.Bottom + 22;

    /// <summary>The price where the finger is (step 0.01 zl); kept when it lifts.</summary>
    public static void SlideTo(int x, bool commit)
    {
        double f = Math.Clamp((x - PriceTrack.Left) / (double)PriceTrack.Width, 0, 1);
        Price = Math.Round((PriceMin + f * (PriceMax - PriceMin)) * 100) / 100;
        if (commit) PriceChanged?.Invoke(_price);
    }

    /// <summary>On / off through the program (it holds the plugs' connections): 'przelacz id 0|1'.</summary>
    private static void Switch(Plug p, bool on)
    {
        _msg = on ? "włączam…" : "wyłączam…";
        _version++;
        Console.WriteLine($"\n  [prad] {p.Name}: {(on ? "wlacz" : "wylacz")} (z panelu)");
        _ = Task.Run(async () =>
        {
            try
            {
                using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                byte[] cmd = Encoding.ASCII.GetBytes($"przelacz {p.Id} {(on ? 1 : 0)}");
                await u.SendAsync(cmd, cmd.Length, new IPEndPoint(IPAddress.Loopback, PollerPort));
                var t = u.ReceiveAsync();
                string answer = await Task.WhenAny(t, Task.Delay(8000)) == t ? Encoding.UTF8.GetString(t.Result.Buffer) : "brak odpowiedzi";
                // Done: the button itself says it (27.11, user: the text under it was redundant).
                _msg = answer == "ok" ? "" : $"nie udało się: {answer}";
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { _msg = "nie udało się: program odczytu nie działa"; }
            _nextLoad = 0;
            _version++;
        });
    }

    // ---------------------------------------------------------------- drawing

    public static void Draw(Graphics g)
    {
        g.Clear(Color.FromArgb(14, 16, 20));
        var plugs = Shown;
        if (plugs.Count == 0)
        {
            using var fHead = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel);
            using var fMid = new Font("Segoe UI", 15, FontStyle.Regular, GraphicsUnit.Pixel);
            g.DrawString("Prąd: czekam na odczyty gniazdek Tuya…", fHead, Brushes.White, 16, 20);
            g.DrawString("Program tuya\\poller.py uruchamia się sam; pierwszy odczyt w ciągu kilkunastu sekund.", fMid, Brushes.Gray, 16, 52);
            return;
        }
        string? sel = _sel;
        if (sel is null) DrawTiles(g, plugs);
        else if (sel.Length == 0) DrawSum(g, plugs);
        else if (plugs.FirstOrDefault(p => p.Id == sel) is { } p) DrawPlug(g, p);
        else DrawTiles(g, plugs);
    }

    private static readonly Color Blue = Color.FromArgb(120, 200, 255), Green = Color.FromArgb(70, 215, 100), Gold = Color.FromArgb(255, 205, 90);

    private static void DrawTiles(Graphics g, List<Plug> plugs)
    {
        using var fName = new Font("Segoe UI", 16, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fBig = new Font("Segoe UI", 30, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fMid = new Font("Segoe UI", 15, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fSmall = new Font("Segoe UI", 12, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fLine = new Font("Segoe UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fSum = new Font("Segoe UI", 24, FontStyle.Bold, GraphicsUnit.Pixel);
        // The totals over what reports (offline plugs' last values are not counted as now): a bar
        // of its own, large; a tap on it opens the SUMA card.
        double w = plugs.Where(p => p.Online != false).Sum(p => p.W ?? 0);
        double amps = plugs.Where(p => p.Online != false).Sum(p => p.A ?? 0);
        double today = plugs.Sum(p => p.Today), month = plugs.Sum(p => p.Month);
        using (var bar = new SolidBrush(Color.FromArgb(30, 44, 60))) g.FillRectangle(bar, SumBar);
        using var blue = new SolidBrush(Blue);
        using var gold = new SolidBrush(Gold);
        g.DrawString("SUMA", fMid, Brushes.Gray, 14, 14);
        g.DrawString($"{Num(w, "0")} W", fSum, Brushes.White, 62, 8);
        g.DrawString($"{Num(amps, "0.00")} A", fSum, Brushes.LightGray, 186, 8);
        g.DrawString($"dziś {Kwh(today)} kWh", fSum, blue, 306, 8);
        g.DrawString(Zl(month) + " / mies.", fSum, gold, 560, 8);

        using var card = new SolidBrush(Color.FromArgb(26, 29, 36));
        using var cardOff = new SolidBrush(Color.FromArgb(20, 21, 24));
        using var green = new SolidBrush(Green);
        using var grey = new SolidBrush(Color.FromArgb(90, 94, 102));
        // Scrolled tiles stay under the SUMA bar; the bar on the right shows where the view is.
        _tileScroll = Math.Clamp(_tileScroll, 0, TileMaxScroll(plugs.Count));
        g.SetClip(new Rectangle(0, Top, Proto.W, Proto.H - Top));
        if (Scrolls(plugs.Count))
        {
            using var track = new SolidBrush(Color.FromArgb(40, 44, 52));
            using var thumb = new SolidBrush(Color.FromArgb(150, 156, 166));
            int viewH = Proto.H - Top - 4;
            g.FillRectangle(track, TileBarX, Top + 2, TileBarW, viewH);
            int thH = Math.Max(30, (int)(viewH / TileScrollRatio));
            int max = Math.Max(1, TileMaxScroll(plugs.Count));
            g.FillRectangle(thumb, TileBarX, Top + 2 + (int)Math.Round((viewH - thH) * (_tileScroll / (double)max)), TileBarW, thH);
        }
        // One size for every name (27.11, user: names of different sizes looked bad): the largest,
        // up to 17 px, at which the longest fits its tile; the tag (na żywo / co 3 min) went down to
        // the power's row to leave the names the whole width.
        int nameW = Tile(0, plugs.Count).Width - 30, namePx = 17;
        for (; namePx > 12; namePx--)
        {
            using var f = new Font("Segoe UI", namePx, FontStyle.Bold, GraphicsUnit.Pixel);
            if (plugs.All(p => g.MeasureString(p.Name, f).Width <= nameW)) break;
        }
        using var fNames = new Font("Segoe UI", namePx, FontStyle.Bold, GraphicsUnit.Pixel);
        var nameFmt = new StringFormat(StringFormatFlags.NoWrap) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
        for (int i = 0; i < plugs.Count; i++)
        {
            var p = plugs[i];
            var r = Tile(i, plugs.Count);
            if (r.Bottom < Top || r.Top > Proto.H) continue;
            int x = r.X, y = r.Y, tw = r.Width, th = r.Height;
            bool off = p.Online == false;
            g.FillRectangle(off ? cardOff : card, r);
            g.FillEllipse(off ? grey : p.On == true ? green : grey, x + 8, y + 11, 10, 10);
            // No "na żywo" (27.11, user: the green dot says it): only what differs from the usual.
            string tag = off ? "offline" : p.Src == "chmura" ? "co 3 min" : "";
            var size = g.MeasureString(tag, fSmall);
            g.DrawString(tag, fSmall, off ? Brushes.IndianRed : Brushes.Gray, x + tw - size.Width - 6, y + 46);
            g.DrawString(p.Name, fNames, off ? Brushes.Gray : Brushes.White, new RectangleF(x + 24, y + 4, nameW, 24), nameFmt);
            g.DrawString(p.W is double pw ? $"{Num(pw, pw < 100 ? "0.0" : "0")} W" : "– W", fBig, off ? Brushes.DimGray : Brushes.White, x + 8, y + 30);
            g.DrawString($"{(p.A is double a ? Num(a, "0.000") : "–")} A   {(p.V is double v ? Num(v, "0.0") : "–")} V", fMid, off ? Brushes.DimGray : Brushes.LightGray, x + 10, y + 74);
            // The last 24 h of its power, small (27.11, user: charts on the main card too).
            if (_hist.TryGetValue(p.Id, out var hs) && hs.Count >= 2)
                Spark(g, new Rectangle(x + 10, y + 98, tw - 20, th - 98 - 50), hs, off);
            g.DrawString($"dziś {Kwh(p.Today)} kWh · {Zl(p.Today)}", fLine, off ? Brushes.DimGray : blue, x + 10, y + th - 44);
            g.DrawString($"mies. {Kwh(p.Month)} kWh · {Zl(p.Month)}", fLine, off ? Brushes.DimGray : gold, x + 10, y + th - 24);
        }
        g.ResetClip();
    }

    /// <summary>A plug's last 24 h in a small box: a line with its area, scaled to its own peak.</summary>
    private static void Spark(Graphics g, Rectangle r, List<(long Min, double W)> h, bool dim)
    {
        if (r.Height < 10) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60, from = now - 1440;
        var vis = h.Where(q => q.Min >= from).ToList();
        if (vis.Count < 2) return;
        double max = Math.Max(1, vis.Max(q => q.W));
        using var bg = new SolidBrush(Color.FromArgb(20, 23, 29));
        g.FillRectangle(bg, r);
        var pts = vis.Select(q => new PointF(r.Right - r.Width * (now - q.Min) / 1440f, r.Bottom - (float)(r.Height * q.W / max))).ToList();
        using var fill = new SolidBrush(dim ? Color.FromArgb(30, 120, 120, 120) : Color.FromArgb(55, 120, 200, 255));
        using var pen = new Pen(dim ? Color.DimGray : Blue, 1.2f);
        var poly = new List<PointF>(pts) { new(pts[^1].X, r.Bottom), new(pts[0].X, r.Bottom) };
        g.FillPolygon(fill, poly.ToArray());
        g.DrawLines(pen, pts.ToArray());
    }

    private static void DrawHeader(Graphics g, string title, Plug? p)
    {
        using var fBtn = new Font("Segoe UI", 16, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fTitle = new Font("Segoe UI", 24, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fSmall = new Font("Segoe UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using (var b = new SolidBrush(Color.FromArgb(90, 70, 140))) g.FillRectangle(b, BackBtn);
        g.DrawString("↩ WSZYSTKIE", fBtn, Brushes.White, BackBtn, center);
        g.DrawString(title, fTitle, Brushes.White, 172, 7);
        if (p is not null)
        {
            string tag = p.Online == false ? "offline" : p.Src == "lan" ? "odczyt na żywo (co 5 s)" : "odczyt z chmury (co 3 min)";
            g.DrawString(tag, fSmall, p.Online == false ? Brushes.IndianRed : Brushes.Gray, 172 + g.MeasureString(title, fTitle).Width + 6, 17);
        }
    }

    private static void DrawPlug(Graphics g, Plug p)
    {
        DrawHeader(g, p.Name, p);
        using var fBig = new Font("Segoe UI", 40, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fMid = new Font("Segoe UI", 18, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fVal = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fBtn = new Font("Segoe UI", 20, FontStyle.Bold, GraphicsUnit.Pixel);
        var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        bool off = p.Online == false;
        g.DrawString(p.W is double pw ? $"{Num(pw, pw < 100 ? "0.0" : "0")} W" : "– W", fBig, off ? Brushes.DimGray : Brushes.White, 10, 54);
        g.DrawString($"{(p.A is double a ? Num(a, "0.000") : "–")} A    {(p.V is double v ? Num(v, "0.0") : "–")} V", fMid, Brushes.LightGray, 14, 112);
        using var blue = new SolidBrush(Blue);
        using var gold = new SolidBrush(Gold);
        g.DrawString("dziś", fMid, Brushes.Gray, 14, 150);
        g.DrawString($"{Kwh(p.Today)} kWh", fVal, blue, 86, 151);
        g.DrawString(Zl(p.Today), fVal, gold, 180, 151);
        g.DrawString("miesiąc", fMid, Brushes.Gray, 14, 180);
        g.DrawString($"{Kwh(p.Month)} kWh", fVal, blue, 86, 181);
        g.DrawString(Zl(p.Month), fVal, gold, 180, 181);
        // A whole month at today's pace, for a sense of scale.
        var days = _days.TryGetValue(p.Id, out var dd) ? dd : new();
        double avgW = AverageW(p.Id);
        if (avgW > 0)
        {
            double perMonth = avgW * 24 * 30 / 1000.0;
            g.DrawString($"przy średniej {Num(avgW, "0.0")} W z 24 h:", fMid, Brushes.Gray, 14, 218);
            g.DrawString($"≈ {Kwh(perMonth)} kWh · {Zl(perMonth)} / 30 dni", fVal, gold, 14, 244);
        }
        g.DrawString($"cena {Num(_price, "0.00")} zł/kWh (karta SUMA)", fMid, Brushes.DimGray, 14, 286);

        // On / off, off asked twice.
        if (_confirm)
        {
            using (var y = new SolidBrush(Color.FromArgb(200, 40, 40))) g.FillRectangle(y, YesBtn);
            using (var n = new SolidBrush(Color.FromArgb(70, 74, 82))) g.FillRectangle(n, NoBtn);
            g.DrawString("TAK, wyłącz", fBtn, Brushes.White, YesBtn, center);
            g.DrawString("NIE", fBtn, Brushes.White, NoBtn, center);
        }
        else
        {
            bool on = p.On == true;
            using (var b = new SolidBrush(on ? Color.FromArgb(40, 150, 70) : Color.FromArgb(70, 74, 82))) g.FillRectangle(b, OnOffBtn);
            g.DrawString(on ? "WŁĄCZONE — wyłącz" : "WYŁĄCZONE — włącz", fBtn, Brushes.White, OnOffBtn, center);
        }
        if (_msg.Length > 0) g.DrawString(_msg, fMid, Brushes.LightGray, 14, 392);

        // Charts on the right: the power of the last 24 h, the energy of the last 30 days.
        var series = _hist.TryGetValue(p.Id, out var h) ? h : new();
        DrawPowerChart(g, new Rectangle(262, 52, Proto.W - 270, 182), "Moc — ostatnie 24 h", series);
        DrawDaysChart(g, new Rectangle(262, 250, Proto.W - 270, 190), days);
    }

    /// <summary>The plug's mean power over its 24-hour history (W).</summary>
    private static double AverageW(string id)
    {
        if (!_hist.TryGetValue(id, out var h) || h.Count < 10) return 0;
        return h.Average(x => x.W);
    }

    private static void DrawSum(Graphics g, List<Plug> plugs)
    {
        DrawHeader(g, "SUMA", null);
        using var fBig = new Font("Segoe UI", 40, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fMid = new Font("Segoe UI", 18, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fVal = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fSmall = new Font("Segoe UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        using var blue = new SolidBrush(Blue);
        using var gold = new SolidBrush(Gold);
        double w = plugs.Where(p => p.Online != false).Sum(p => p.W ?? 0);
        double amps = plugs.Where(p => p.Online != false).Sum(p => p.A ?? 0);
        double today = plugs.Sum(p => p.Today), month = plugs.Sum(p => p.Month);
        g.DrawString($"{Num(w, "0")} W", fBig, Brushes.White, 10, 54);
        g.DrawString($"{Num(amps, "0.00")} A  (online: {plugs.Count(p => p.Online != false)} z {plugs.Count})", fMid, Brushes.LightGray, 14, 112);
        g.DrawString("dziś", fMid, Brushes.Gray, 14, 150);
        g.DrawString($"{Kwh(today)} kWh", fVal, blue, 86, 151);
        g.DrawString(Zl(today), fVal, gold, 180, 151);
        g.DrawString("miesiąc", fMid, Brushes.Gray, 14, 180);
        g.DrawString($"{Kwh(month)} kWh", fVal, blue, 86, 181);
        g.DrawString(Zl(month), fVal, gold, 180, 181);
        double avgW = plugs.Sum(p => AverageW(p.Id));
        if (avgW > 0)
        {
            double perMonth = avgW * 24 * 30 / 1000.0;
            g.DrawString($"przy średniej {Num(avgW, "0")} W z 24 h:", fMid, Brushes.Gray, 14, 218);
            g.DrawString($"≈ {Kwh(perMonth)} kWh · {Zl(perMonth)} / 30 dni", fVal, gold, 14, 244);
        }
        // The price of a kWh: a slider.
        g.DrawString("Cena prądu", fMid, Brushes.Gray, 14, 300);
        g.DrawString($"{Num(_price, "0.00")} zł/kWh", fVal, gold, 130, 301);
        using (var track = new SolidBrush(Color.FromArgb(58, 62, 70))) g.FillRectangle(track, PriceTrack);
        double f = Math.Clamp((_price - PriceMin) / (PriceMax - PriceMin), 0, 1);
        int tx = PriceTrack.Left + (int)Math.Round(f * PriceTrack.Width);
        using (var on = new SolidBrush(Color.FromArgb(0, 120, 190))) g.FillRectangle(on, PriceTrack.Left, PriceTrack.Top, tx - PriceTrack.Left, PriceTrack.Height);
        g.FillEllipse(Brushes.White, tx - 13, PriceTrack.Top + 4 - 13, 26, 26);
        using (var edge = new Pen(Color.FromArgb(0, 120, 190), 3f)) g.DrawEllipse(edge, tx - 13, PriceTrack.Top + 4 - 13, 26, 26);
        g.DrawString($"{Num(PriceMin, "0.00")}", fSmall, Brushes.DimGray, PriceTrack.Left - 8, PriceTrack.Bottom + 14);
        g.DrawString($"{Num(PriceMax, "0.00")} zł", fSmall, Brushes.DimGray, PriceTrack.Right - 30, PriceTrack.Bottom + 14);

        // The summed power of the last 24 h, and the plugs side by side this month.
        DrawPowerChart(g, new Rectangle(262, 52, Proto.W - 270, 170), "Moc wszystkich — ostatnie 24 h", SumHistory());
        DrawShares(g, new Rectangle(262, 236, Proto.W - 270, 204), plugs);
    }

    /// <summary>The plugs' minute histories added up; a plug read every 3 min counts its last value for up to 10.</summary>
    private static List<(long Min, double W)> SumHistory()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60, from = now - 1440;
        var sum = new double[1441];
        bool any = false;
        foreach (var h in _hist.Values)
        {
            int k = 0;
            double last = double.NaN;
            long lastMin = long.MinValue;
            for (long m = from; m <= now; m++)
            {
                while (k < h.Count && h[k].Min <= m) { last = h[k].W; lastMin = h[k].Min; k++; }
                if (!double.IsNaN(last) && m - lastMin <= 10) { sum[m - from] += last; any = true; }
            }
        }
        var list = new List<(long, double)>();
        if (!any) return list;
        for (int i = 0; i <= 1440; i++) if (sum[i] > 0) list.Add((from + i, sum[i]));
        return list;
    }

    private static void DrawPowerChart(Graphics g, Rectangle r, string title, List<(long Min, double W)> pts)
    {
        using var fT = new Font("Segoe UI", 14, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fS = new Font("Segoe UI", 11, FontStyle.Regular, GraphicsUnit.Pixel);
        using (var bg = new SolidBrush(Color.FromArgb(22, 25, 31))) g.FillRectangle(bg, r);
        g.DrawString(title, fT, Brushes.LightGray, r.X + 6, r.Y + 4);
        var plot = new Rectangle(r.X + 40, r.Y + 26, r.Width - 48, r.Height - 46);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60, from = now - 1440;
        var vis = pts.Where(p => p.Min >= from).ToList();
        double max = vis.Count > 0 ? Math.Max(5, vis.Max(p => p.W) * 1.1) : 10;
        using var grid = new Pen(Color.FromArgb(45, 50, 60));
        for (int i = 0; i <= 4; i++)
        {
            int y = plot.Bottom - plot.Height * i / 4;
            g.DrawLine(grid, plot.Left, y, plot.Right, y);
            g.DrawString(Num(max * i / 4, max < 20 ? "0.0" : "0"), fS, Brushes.Gray, r.X + 2, y - 7);
        }
        // Hours along the bottom, every 6.
        var local = DateTimeOffset.FromUnixTimeSeconds(now * 60).ToLocalTime();
        for (int hBack = 0; hBack <= 24; hBack += 6)
        {
            float x = plot.Right - plot.Width * hBack / 24f;
            g.DrawLine(grid, x, plot.Top, x, plot.Bottom);
            string lab = hBack == 0 ? "teraz" : local.AddHours(-hBack).ToString("HH:mm", Inv);
            g.DrawString(lab, fS, Brushes.Gray, Math.Min(x - 14, plot.Right - 30), plot.Bottom + 2);
        }
        if (vis.Count < 2)
        {
            g.DrawString("historia zbiera się od 27.11, 15:30 - wykres zapełni się w ciągu doby", fS, Brushes.DimGray, plot.X + 6, plot.Y + plot.Height / 2 - 8);
            return;
        }
        var line = new List<PointF>();
        PointF? prev = null;
        long prevMin = 0;
        using var pen = new Pen(Blue, 1.6f);
        using var fill = new SolidBrush(Color.FromArgb(50, 120, 200, 255));
        void Flush()
        {
            if (line.Count >= 2)
            {
                g.DrawLines(pen, line.ToArray());
                var poly = new List<PointF>(line) { new(line[^1].X, plot.Bottom), new(line[0].X, plot.Bottom) };
                g.FillPolygon(fill, poly.ToArray());
            }
            line.Clear();
        }
        foreach (var (m, w) in vis)
        {
            var pt = new PointF(plot.Right - plot.Width * (now - m) / 1440f, plot.Bottom - (float)(plot.Height * Math.Min(1, w / max)));
            if (prev is not null && m - prevMin > 15) Flush();   // a gap: not drawn across
            line.Add(pt);
            prev = pt;
            prevMin = m;
        }
        Flush();
    }

    private static void DrawDaysChart(Graphics g, Rectangle r, Dictionary<string, double> daysWh)
    {
        using var fT = new Font("Segoe UI", 14, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fS = new Font("Segoe UI", 11, FontStyle.Regular, GraphicsUnit.Pixel);
        using (var bg = new SolidBrush(Color.FromArgb(22, 25, 31))) g.FillRectangle(bg, r);
        var today = DateTime.Today;
        double total = 0;
        var vals = new double[30];
        for (int i = 0; i < 30; i++)
        {
            string key = today.AddDays(i - 29).ToString("yyyy-MM-dd", Inv);
            vals[i] = daysWh.TryGetValue(key, out var wh) ? wh / 1000.0 : 0;
            total += vals[i];
        }
        g.DrawString($"Zużycie dzienne — 30 dni: {Kwh(total)} kWh · {Zl(total)}", fT, Brushes.LightGray, r.X + 6, r.Y + 4);
        var plot = new Rectangle(r.X + 40, r.Y + 26, r.Width - 48, r.Height - 46);
        double max = Math.Max(0.01, vals.Max() * 1.15);
        using var grid = new Pen(Color.FromArgb(45, 50, 60));
        for (int i = 0; i <= 3; i++)
        {
            int y = plot.Bottom - plot.Height * i / 3;
            g.DrawLine(grid, plot.Left, y, plot.Right, y);
            g.DrawString(Num(max * i / 3, max < 1 ? "0.00" : "0.0"), fS, Brushes.Gray, r.X + 2, y - 7);
        }
        float bw = plot.Width / 30f;
        using var bar = new SolidBrush(Gold);
        using var barToday = new SolidBrush(Color.FromArgb(255, 235, 150));
        for (int i = 0; i < 30; i++)
        {
            if (vals[i] <= 0) continue;
            float h = (float)(plot.Height * vals[i] / max);
            g.FillRectangle(i == 29 ? barToday : bar, plot.X + i * bw + 1, plot.Bottom - h, Math.Max(1, bw - 2), h);
        }
        for (int i = 4; i < 30; i += 5)
            g.DrawString(today.AddDays(i - 29).ToString("dd.MM", Inv), fS, Brushes.Gray, plot.X + i * bw - 10, plot.Bottom + 2);
    }

    /// <summary>The plugs side by side: this month's kWh and zl, the largest first.</summary>
    private static void DrawShares(Graphics g, Rectangle r, List<Plug> plugs)
    {
        using var fT = new Font("Segoe UI", 14, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fS = new Font("Segoe UI", 12, FontStyle.Regular, GraphicsUnit.Pixel);
        using (var bg = new SolidBrush(Color.FromArgb(22, 25, 31))) g.FillRectangle(bg, r);
        g.DrawString("Ten miesiąc — urządzenia", fT, Brushes.LightGray, r.X + 6, r.Y + 4);
        var rows = plugs.OrderByDescending(p => p.Month).ToList();
        double max = Math.Max(0.001, rows.Count > 0 ? rows.Max(p => p.Month) : 0);
        int rowH = Math.Max(16, (r.Height - 30) / Math.Max(1, rows.Count));
        using var bar = new SolidBrush(Gold);
        for (int i = 0; i < rows.Count; i++)
        {
            var p = rows[i];
            int y = r.Y + 26 + i * rowH;
            g.DrawString(p.Name.Length > 14 ? p.Name[..14] + "…" : p.Name, fS, Brushes.LightGray, r.X + 6, y + 1);
            float bw = (float)((r.Width - 260) * p.Month / max);
            g.FillRectangle(bar, r.X + 118, y + 4, Math.Max(1, bw), rowH - 8);
            g.DrawString($"{Kwh(p.Month)} kWh · {Zl(p.Month)}", fS, Brushes.LightGray, r.Right - 136, y + 1);
        }
    }

    /// <summary>The view's state, for the screen's cache key.</summary>
    public static string Key => $"{_version}:{_sel}:{_confirm}:{_msg}:{_price}";
}
