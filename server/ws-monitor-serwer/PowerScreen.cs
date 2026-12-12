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
/// running: the day's and month's sums are only counted while it runs. From 7 days before the
/// Tuya cloud's free plan ends (tuya-plan.json), a bar over the tiles and its card remind to extend it.
/// </summary>
internal static partial class PowerScreen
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
            var list = _all.Where(p => !_hidden.Contains(p.Id))
                           .OrderBy(p => order.IndexOf(p.Id) is int k and >= 0 ? k : int.MaxValue)
                           .ToList();
            // The UPS's tile (12.12, user: right of the UPS's own plug, tuya.txt: ups_gniazdko): until
            // it is placed in the settings, right after its plug's tile - the ones after it one place on.
            int u = order.Contains(UpsId) ? -1 : list.FindIndex(p => p.Id == UpsId);
            if (u >= 0)
            {
                var ups = list[u];
                list.RemoveAt(u);
                string? upsPlugId = UpsPlug?.Id;
                int k = upsPlugId is null ? -1 : list.FindIndex(p => p.Id == upsPlugId);
                list.Insert(k >= 0 ? k + 1 : list.Count, ups);
            }
            // The printer's tile (12.12, prusa-wifi on the router): likewise right after the printer's plug (prusa_gniazdko) until placed.
            int q = order.Contains(PrusaId) ? -1 : list.FindIndex(p => p.Id == PrusaId);
            if (q >= 0)
            {
                var pr = list[q];
                list.RemoveAt(q);
                string? prPlugId = PrusaPlug?.Id;
                int k = prPlugId is null ? -1 : list.FindIndex(p => p.Id == prPlugId);
                list.Insert(k >= 0 ? k + 1 : list.Count, pr);
            }
            return list;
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
    // Plugs deleted on the panel (12.12): left out of the state at once - the poller's file still has them
    // until its next copy writes it.
    private static readonly HashSet<string> _deleted = new();
    /// <summary>A plug deleted on the panel: off the screens now (its card closed if open).</summary>
    public static void Forget(string id)
    {
        lock (_deleted) _deleted.Add(id);
        _all = _all.Where(p => p.Id != id).ToList();
        if (_sel == id) _sel = null;
        _version++;
    }
    /// <summary>A plug's place on the screen (1 = top left), 0 when hidden.</summary>
    public static int PositionOf(string id) => ShownIds.IndexOf(id) + 1;

    // Plugs plugged in behind another (4.12, user: two measuring plugs hang behind other ones - "chodzi mi
    // tylko o sumy"): the tiles and cards show what each plug measures, the sums take such a plug once.
    private static Dictionary<string, string> _parents = new();
    /// <summary>Plug id -> the plug it hangs on, from the options (the settings web page sets it).</summary>
    public static Dictionary<string, string> Parents { get => _parents; set { _parents = value; _version++; } }
    private static string? ParentOf(string id) => _parents.TryGetValue(id, out var p) ? p : null;
    /// <summary>The metering plugs (not the dehumidifiers), for the settings web page.</summary>
    public static IReadOnlyList<(string Id, string Name)> Meters => _all.Where(IsMeter).Select(p => (p.Id, p.Name)).ToList();

    /// <summary>A plug whose power is already in another's reading: a plug up its chain is among these
    /// (ids) and has its value (has) - then a sum leaves it out; else (the one up offline, hidden) it counts.</summary>
    private static bool Covered(string id, ICollection<string> ids, Func<string, bool> has)
    {
        var seen = new HashSet<string> { id };
        for (string? up = ParentOf(id); up is not null && seen.Add(up); up = ParentOf(up))
            if (ids.Contains(up) && has(up)) return true;
        return false;
    }

    /// <summary>The meters' totals, each plug once: now (W, A - the online ones), today's and this month's kWh.</summary>
    private static (double W, double A, double Today, double Month) Totals(List<Plug> meters)
    {
        var byId = meters.GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First());
        var ids = byId.Keys;
        bool reads(string id) => byId[id].Online != false && byId[id].W is not null;
        var now = meters.Where(p => p.Online != false && !Covered(p.Id, ids, reads)).ToList();
        var energy = meters.Where(p => !Covered(p.Id, ids, _ => true)).ToList();
        return (now.Sum(p => p.W ?? 0), now.Sum(p => p.A ?? 0), energy.Sum(p => p.Today), energy.Sum(p => p.Month));
    }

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
                               long? Age, double Today, double Month, Dehum? H = null);

    /// <summary>A dehumidifier's readings and settings (4.12: two Anslut 20 L) - a tile and a card of its
    /// own, no power: the room's humidity and temperature, the humidity wanted (30-80 % by 5), the fan, the
    /// timer, faults (FULL = the tank); its mode (Continuities / Auto / Sleep) read when its card opens.</summary>
    private sealed record Dehum(int? Hum, int? Temp, int? Target, string? Fan, string? Countdown, string[] Faults, string? Mode = null);

    // A dehumidifier's setting tapped on the card shows at once, until the state says so (or for 20 s).
    private static readonly Dictionary<string, (object Value, long Until)> _pending = new();
    private static int _targetSeq;
    private static readonly string HumFile = Path.Combine(Dir, "tuya-wilgotnosc.json");
    private static Dictionary<string, List<(long Min, double W)>> _humHist = new();

    // The Tuya cloud's state from the program (4.12, user: to know at once why the dehumidifiers do not react):
    // the monthly quota used up, the free plan expired, no answer (the internet), another refusal.
    private static (bool Warn, string Kind, string Msg, long Since) _cloud = (false, "", "", 0);

    /// <summary>The device goes through the cloud now and the cloud fails: its tile and card say so.</summary>
    private static bool CloudHits(Plug p) => _cloud.Warn && p.Online != false && (p.Src == "chmura" || p.H is not null);

    // Short on the tiles (it shares the row with the big reading), whole on the cards' header.
    private static string CloudTileTag => _cloud.Kind switch
    {
        "limit" => "limit chmury",
        "plan" => "plan wygasł",
        "siec" => "brak chmury",
        _ => "błąd chmury",
    };

    private static string CloudTag => _cloud.Kind switch
    {
        "limit" => "chmura: limit",
        "plan" => "chmura: plan wygasł",
        "siec" => "chmura nie odpowiada",
        _ => "chmura: błąd",
    };

    private static string CloudText
    {
        get
        {
            var t = DateTimeOffset.FromUnixTimeSeconds(_cloud.Since).ToLocalTime();
            string since = t.Date == DateTime.Today ? t.ToString("HH:mm", Inv) : t.ToString("d.MM HH:mm", Inv);
            return _cloud.Kind switch
            {
                "limit" => $"Chmura Tuya: wyczerpany miesięczny limit zapytań (od {since}). Do początku miesiąca osuszacze nie " +
                           "przyjmą poleceń z panelu, a urządzenia czytane z chmury się nie odświeżą. Aplikacja Tuya i przyciski działają.",
                "plan" => $"Chmura Tuya: wygasł darmowy plan projektu (od {since}). Przedłuż go za darmo: platform.tuya.com → " +
                          "Cloud → Cloud Services → IoT Core → View details → Extend. Do tego czasu osuszacze nie przyjmą poleceń z panelu.",
                "siec" => $"Chmura Tuya nie odpowiada od {since} (internet?). Osuszacze nie przyjmą poleceń z panelu; gniazdka " +
                          "w sieci domowej działają.",
                _ => $"Chmura Tuya odmawia od {since}: {_cloud.Msg}",
            };
        }
    }

    // The reminder to extend the Tuya cloud's free plan (4.12, user: "znasz termin daj przypomnienie na panelu"):
    // Tuya's API does not say when the trial ends, so the date is kept in tuya-plan.json ({"koniec": "yyyy-MM-dd
    // HH:mm:ss"}, written by hand from the Tuya page; without it there is no reminder). A gold bar over the tiles
    // from 7 days before (user's choice), red once it has passed; its card says how to extend, and "przedłużone"
    // moves the date by six months, as Tuya does - offered only while the bar shows, so a second tap cannot add
    // another half year.
    private static readonly string PlanFile = Path.Combine(Dir, "tuya-plan.json");
    private const int PlanWarnDays = 7, PlanMonths = 6;
    private const string PlanSel = "\u0001plan";   // the reminder's card in _sel (never a device id)
    private static DateTime? _planEnds;
    private static bool _planRead;
    private static volatile bool _planDue;
    private static string _planShown = "";

    /// <summary>When the free plan ends: the file's date, read once; null without it (no reminder).</summary>
    private static DateTime? PlanEnds
    {
        get
        {
            if (_planRead) return _planEnds;
            _planRead = true;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(PlanFile));
                if (DateTime.TryParseExact(doc.RootElement.GetProperty("koniec").GetString(), "yyyy-MM-dd HH:mm:ss", Inv,
                                           DateTimeStyles.None, out var d)) _planEnds = d;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
                                          or KeyNotFoundException or InvalidOperationException) { }
            return _planEnds;
        }
    }

    /// <summary>The bar on or off and its day count, checked with every load of the power screen.</summary>
    private static void PlanCheck()
    {
        var now = DateTime.Now;
        bool due = PlanEnds is DateTime ends && now >= ends.Date.AddDays(-PlanWarnDays);
        string shown = PlanEnds is DateTime e && due ? $"{(e.Date - now.Date).Days}:{now >= e}" : "";
        if (due == _planDue && shown == _planShown) return;
        _planDue = due;
        _planShown = shown;
        _version++;
    }

    /// <summary>"przedłużone" confirmed: the end six months on, saved.</summary>
    private static void PlanExtend()
    {
        if (PlanEnds is not DateTime ends) return;
        var next = ends.AddMonths(PlanMonths);
        _planEnds = next;
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(PlanFile, JsonSerializer.Serialize(new { koniec = next.ToString("yyyy-MM-dd HH:mm:ss", Inv) }));
            _msg = $"Zapisane. Przypomnienie wróci {next.Date.AddDays(-PlanWarnDays).ToString("d.MM.yyyy", Inv)}.";
            Console.WriteLine($"\n  [prad] plan Tuya przedluzony (z panelu): koniec {next.ToString("yyyy-MM-dd HH:mm", Inv)}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _msg = $"nie udało się zapisać: {e.Message}";
        }
        PlanCheck();
        _version++;
    }

    private static string PlanBarText(DateTime ends)
    {
        var now = DateTime.Now;
        if (now >= ends) return $"⚠  Tuya: darmowy plan chmury wygasł {ends.ToString("d.MM", Inv)} – przedłuż go, dotknij tutaj";
        int days = (ends.Date - now.Date).Days;
        string when = days switch { 0 => "dziś", 1 => "jutro", _ => $"za {days} dni" };
        return $"⚠  Tuya: darmowy plan chmury kończy się {when} ({ends.ToString("d.MM", Inv)} o {ends.ToString("HH:mm", Inv)}) – przedłuż, dotknij tutaj";
    }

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
        KeepUpsRunning();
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
    public static void RestartPoller(string command = "przeladuj")
    {
        try
        {
            using (var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                u.Client.ReceiveTimeout = 6000;
                // 'przeladuj', or 'usun <id>' (12.12: a plug deleted on the panel - the poller notes it, saves and stops).
                byte[] cmd = Encoding.UTF8.GetBytes(command);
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
            Console.WriteLine(command == "przeladuj" ? "\n  [prad] odczyt gniazdek Tuya uruchomiony od nowa (nowa lista urzadzen)"
                                                     : "\n  [prad] odczyt gniazdek Tuya uruchomiony od nowa (gniazdko usuniete)");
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
        PlanCheck();
        LoadUps();
        LoadPrusa();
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
            static double? D(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
            static bool? B(JsonElement e, string k) => e.TryGetProperty(k, out var v) ? v.ValueKind == JsonValueKind.True ? true : v.ValueKind == JsonValueKind.False ? false : null : null;
            static string? S(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            HashSet<string> deleted;
            lock (_deleted) deleted = new HashSet<string>(_deleted);
            foreach (var p in doc.RootElement.GetProperty("plugs").EnumerateArray())
                if (!deleted.Contains(p.GetProperty("id").GetString() ?? ""))
                list.Add(new Plug(p.GetProperty("id").GetString() ?? "", p.GetProperty("name").GetString() ?? "?", B(p, "online"),
                                  S(p, "src") ?? "", B(p, "on"),
                                  D(p, "w"), D(p, "a"), D(p, "v"), (long?)D(p, "age"),
                                  D(p, "today_kwh") ?? 0, D(p, "month_kwh") ?? 0));
            // The dehumidifiers (4.12): tiles among the plugs, in the same order and hidden the same way.
            if (doc.RootElement.TryGetProperty("dehumidifiers", out var dehums) && dehums.ValueKind == JsonValueKind.Array)
                foreach (var p in dehums.EnumerateArray())
                {
                    if (deleted.Contains(p.GetProperty("id").GetString() ?? "")) continue;
                    var faults = p.TryGetProperty("faults", out var fs) && fs.ValueKind == JsonValueKind.Array
                        ? fs.EnumerateArray().Select(f => f.GetString() ?? "").Where(f => f.Length > 0).ToArray() : Array.Empty<string>();
                    list.Add(new Plug(p.GetProperty("id").GetString() ?? "", p.GetProperty("name").GetString() ?? "?", B(p, "online"),
                                      S(p, "src") ?? "", B(p, "on"), null, null, null, (long?)D(p, "age"), 0, 0,
                                      new Dehum((int?)D(p, "humidity"), (int?)D(p, "temp"), (int?)D(p, "target"),
                                                S(p, "fan"), S(p, "countdown"), faults, S(p, "mode"))));
                }
            list.Add(UpsEntry());   // the UPS's tile (12.12): placed and hidden like a plug's, its readings from ups.py
            list.Add(PrusaEntry());   // the printer's tile (12.12): the same, its readings from prusa-wifi on the router
            _all = list;
            _cloud = doc.RootElement.TryGetProperty("cloud", out var cl) && cl.ValueKind == JsonValueKind.Object
                ? (B(cl, "warn") == true, S(cl, "kind") ?? "", S(cl, "msg") ?? "", (long)(D(cl, "since") ?? 0))
                : (false, "", "", 0);
            // A setting tapped on a card stands until the state says the same.
            lock (_pending)
                foreach (var p in list.Where(q => q.H is not null))
                    foreach (var (code, now) in new (string, object?)[] { ("switch", p.On), ("dehumidify_set_value", p.H!.Target),
                                                                          ("fan_speed_enum", p.H.Fan), ("countdown_set", p.H.Countdown),
                                                                          ("mode", p.H.Mode) })
                        if (_pending.TryGetValue($"{p.Id}|{code}", out var pend) && Equals(pend.Value, now))
                            _pending.Remove($"{p.Id}|{code}");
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
        try
        {
            using var hh = JsonDocument.Parse(File.ReadAllText(HumFile));
            var hum = new Dictionary<string, List<(long, double)>>();
            foreach (var kv in hh.RootElement.EnumerateObject())
                hum[kv.Name] = kv.Value.EnumerateArray().Select(pt => (pt[0].GetInt64(), pt[1].GetDouble())).ToList();
            _humHist = hum;
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or KeyNotFoundException) { }
        _version++;
    }

    // ---------------------------------------------------------------- formats

    private static string Kwh(double v) => v.ToString(v < 1 ? "0.000" : v < 10 ? "0.00" : "0.0", Inv).Replace('.', ',');
    private static string Num(double v, string f) => v.ToString(f, Inv).Replace('.', ',');
    private static string Zl(double kwh) => Num(kwh * _price, kwh * _price < 10 ? "0.00" : "0.0") + " zł";

    // ---------------------------------------------------------------- layout

    // Four tiles a row; more than two rows scroll (27.11, user: "jak bedzie wiecej urzadzen to zrob
    // przesuwna belke") - the tiles keep the two-row height and a bar shows on the right.
    private const int Gap = 6, Cols = 4, VisibleRows = 2;
    // The tiles start under the SUMA bar, and under the plan's reminder bar while it shows.
    private static int Top => _planDue ? 82 : 46;
    private static readonly Rectangle PlanBar = new(6, 48, Proto.W - 12, 32);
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
    private static bool TilesScroll => _sel is null && Scrolls(Shown.Count);
    /// <summary>The tiles' height against what shows of them: a finger on the bar moves them this much faster.</summary>
    private static double TileScrollRatio => TilesH(Shown.Count) / (double)(Proto.H - Top);

    // The SUMA card's devices of this month (4.12, user: "jak dojdą nowe to zabraknie miejsca. zrób tam belkę"):
    // the rows share the box down to 19 px each (9 devices fill it as before); more scroll, with a bar like the tiles'.
    private static readonly Rectangle ShareBox = new(262, 236, Proto.W - 270, 204);
    private const int ShareTop = 26, ShareRowMin = 19;
    private static int _shareScroll;
    private static int ShareViewH => ShareBox.Height - ShareTop - 4;
    private static int ShareCount => Shown.Count(IsMeter);
    private static int ShareRowH(int n) => Math.Max(ShareRowMin, ShareViewH / Math.Max(1, n));
    private static int ShareMaxScroll(int n) => Math.Max(0, n * ShareRowH(n) - ShareViewH);

    /// <summary>What is on show scrolls: the tiles (more than two rows), the SUMA card's list of devices, or the Prusa
    /// card's list of the printer's card or its console (12.12, PowerScreen.Prusa.cs).</summary>
    public static bool ViewScrolls => _sel is null ? TilesScroll : _sel == PrusaId ? PrScrolls : _sel == "" && ShareMaxScroll(ShareCount) > 0;
    /// <summary>How far it is scrolled (px).</summary>
    public static int ViewScroll
    {
        get => _sel is null ? _tileScroll : _sel == PrusaId ? PrScroll : _shareScroll;
        set
        {
            if (_sel is null)
            {
                int v = Math.Clamp(value, 0, TileMaxScroll(Shown.Count));
                if (v != _tileScroll) { _tileScroll = v; _version++; }
            }
            else if (_sel == PrusaId) PrScroll = value;
            else if (_sel == "")
            {
                int v = Math.Clamp(value, 0, ShareMaxScroll(ShareCount));
                if (v != _shareScroll) { _shareScroll = v; _version++; }
            }
        }
    }
    /// <summary>Its whole height against what shows of it: a finger on the bar moves it this much faster.</summary>
    public static double ViewScrollRatio => _sel is null ? TileScrollRatio : _sel == PrusaId ? PrScrollRatio
        : ShareCount * ShareRowH(ShareCount) / (double)ShareViewH;
    /// <summary>A finger came down on its scroll bar.</summary>
    public static bool OnViewScrollBar(int x, int y) => ViewScrolls && (_sel is null
        ? x >= TileBarX - 18 && y >= Top
        : _sel == PrusaId ? PrOnBar(x, y)
        : x >= ShareBox.Right - 26 && x < ShareBox.Right + 8 && y >= ShareBox.Y + ShareTop && y < ShareBox.Bottom);
    /// <summary>A finger that came down here and goes up or down scrolls it (the tiles: anywhere under the SUMA bar).</summary>
    public static bool InViewScroll(int x, int y) => _sel is null ? y >= Top : _sel == PrusaId ? PrInView(x, y) : ShareBox.Contains(x, y);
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
            if (_planDue && PlanBar.Contains(x, y)) { Open(PlanSel); return; }
            if (y < Top || (Scrolls(plugs.Count) && x >= TileBarX - 4)) return;
            for (int i = 0; i < plugs.Count; i++)
                if (Tile(i, plugs.Count).Contains(x, y)) { Open(plugs[i].Id); return; }
            return;
        }
        if (BackBtn.Contains(x, y)) { Open(null); return; }
        if (sel == PlanSel) { TapPlan(x, y); return; }
        if (sel.Length == 0) return;   // the SUMA card: the slider goes through SlideTo
        var p = plugs.FirstOrDefault(q => q.Id == sel);
        if (p is null) return;
        if (IsUps(p)) { TapUps(x, y); return; }
        if (IsPrusa(p)) { TapPrusa(x, y); return; }
        if (p.H is not null) { TapDehum(p, x, y); return; }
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
        if (sel == "") _shareScroll = 0;   // the SUMA card's list from its top (the largest)
        if (sel == UpsId) UpsOpened();
        if (sel == PrusaId) PrusaOpened();
        _version++;
        // A dehumidifier's card: the program reads it whole now - its mode is not in the 3-minute reads
        // (4.12, user: the mode read only when the card opens; the program does it at most every 30 s).
        if (sel is { Length: > 0 } && _all.FirstOrDefault(q => q.Id == sel) is { H: not null })
            _ = Task.Run(async () =>
            {
                try
                {
                    using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                    byte[] cmd = Encoding.ASCII.GetBytes($"odswiez {sel}");
                    await u.SendAsync(cmd, cmd.Length, new IPEndPoint(IPAddress.Loopback, PollerPort));
                    var t = u.ReceiveAsync();
                    await Task.WhenAny(t, Task.Delay(10_000));
                }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
                _nextLoad = 0;
                _version++;
            });
    }

    // The plan's card: "przedłużone +6 mies.", then the new date asked to be confirmed (as on Tuya's page).
    private static readonly Rectangle ExtendBtn = new(12, 408, 300, 52);
    private static readonly Rectangle PlanYesBtn = new(12, 408, 146, 52), PlanNoBtn = new(166, 408, 146, 52);

    private static void TapPlan(int x, int y)
    {
        if (_confirm)
        {
            if (PlanYesBtn.Contains(x, y)) { _confirm = false; PlanExtend(); }
            else if (PlanNoBtn.Contains(x, y)) _confirm = false;
            _version++;
            return;
        }
        if (_planDue && ExtendBtn.Contains(x, y)) { _confirm = true; _msg = ""; _version++; }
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

    // ---- a dehumidifier's card (4.12, user: on / off asked twice, the humidity wanted, the fan, the timer) ----
    private static readonly Rectangle MinusBtn = new(12, 130, 62, 46), PlusBtn = new(180, 130, 62, 46);
    private static readonly Rectangle FanLowBtn = new(12, 210, 112, 42), FanHighBtn = new(130, 210, 112, 42);
    // The timer (4.12, user: "nie" and - / + by an hour, 1-24 h - the device's range).
    private static readonly Rectangle TimerOffBtn = new(12, 288, 60, 40), TimerMinusBtn = new(78, 288, 48, 40), TimerPlusBtn = new(194, 288, 48, 40);
    private static int _timerSeq;
    // The mode (4.12, user: "tryby nocny auto itp"): the device's three, under the chart.
    private static readonly string[] ModeCodes = { "Continuities", "Auto", "Sleep" };
    private static readonly string[] ModeNames = { "ciągły", "auto", "nocny" };
    private static Rectangle ModeBtn(int i) => new(268 + i * ((Proto.W - 276) / 3), 330, (Proto.W - 276) / 3 - 8, 42);
    private static string ModeText(string? code) => Array.IndexOf(ModeCodes, code) is int k and >= 0 ? ModeNames[k] : code ?? "";
    private static int TimerHours(string? code) => code is { Length: > 1 } && code[^1] == 'h' && int.TryParse(code[..^1], out int h) ? h : 0;
    private const int TargetMin = 30, TargetMax = 80, TargetStep = 5;

    /// <summary>The value on show: a setting just tapped, else the state's.</summary>
    private static T? Showing<T>(Plug p, string code, T? state)
    {
        lock (_pending)
        {
            if (_pending.TryGetValue($"{p.Id}|{code}", out var v))
            {
                if (Environment.TickCount64 < v.Until && v.Value is T t) return t;
                _pending.Remove($"{p.Id}|{code}");
            }
        }
        return state;
    }

    private static bool? ShownOn(Plug p) => Showing<bool?>(p, "switch", p.On);
    private static int? ShownTarget(Plug p) => Showing<int?>(p, "dehumidify_set_value", p.H?.Target);

    private static void TapDehum(Plug p, int x, int y)
    {
        if (_confirm)
        {
            if (YesBtn.Contains(x, y)) { _confirm = false; Set(p, "switch", false); }
            else if (NoBtn.Contains(x, y)) { _confirm = false; _msg = ""; }
            _version++;
            return;
        }
        if (OnOffBtn.Contains(x, y))
        {
            if (ShownOn(p) == true) _confirm = true;   // off asked twice
            else Set(p, "switch", true);
            _version++;
            return;
        }
        if (MinusBtn.Contains(x, y) || PlusBtn.Contains(x, y))
        {
            // At once on the card; to the device once the taps stop (one command for 40 -> 60, not four).
            int now = ShownTarget(p) ?? 50;
            int t = Math.Clamp(now + (PlusBtn.Contains(x, y) ? TargetStep : -TargetStep), TargetMin, TargetMax);
            if (t == now) return;
            Hold(p, "dehumidify_set_value", t);
            int seq = Interlocked.Increment(ref _targetSeq);
            _ = Task.Run(async () =>
            {
                await Task.Delay(800);
                if (seq == Volatile.Read(ref _targetSeq)) Set(p, "dehumidify_set_value", t);
            });
            return;
        }
        if (FanLowBtn.Contains(x, y)) { Set(p, "fan_speed_enum", "low"); return; }
        if (FanHighBtn.Contains(x, y)) { Set(p, "fan_speed_enum", "high"); return; }
        if (TimerOffBtn.Contains(x, y)) { Interlocked.Increment(ref _timerSeq); Set(p, "countdown_set", "cancel"); return; }
        if (TimerMinusBtn.Contains(x, y) || TimerPlusBtn.Contains(x, y))
        {
            // Like the humidity: at once on the card, to the device once the taps stop; - from 1 h = none.
            int h = TimerHours(Showing(p, "countdown_set", p.H?.Countdown));
            int n = Math.Clamp(h + (TimerPlusBtn.Contains(x, y) ? 1 : -1), 0, 24);
            if (n == h) return;
            string code = n == 0 ? "cancel" : $"{n}h";
            Hold(p, "countdown_set", code);
            int seq = Interlocked.Increment(ref _timerSeq);
            _ = Task.Run(async () =>
            {
                await Task.Delay(800);
                if (seq == Volatile.Read(ref _timerSeq)) Set(p, "countdown_set", code);
            });
            return;
        }
        for (int i = 0; i < ModeCodes.Length; i++)
            if (ModeBtn(i).Contains(x, y)) { Set(p, "mode", ModeCodes[i]); return; }
    }

    private static void Hold(Plug p, string code, object value)
    {
        lock (_pending) _pending[$"{p.Id}|{code}"] = (value, Environment.TickCount64 + 20_000);
        _version++;
    }

    /// <summary>A dehumidifier's setting through the program: 'ustaw id code json' (it answers 'ok' or why not).</summary>
    private static void Set(Plug p, string code, object value)
    {
        Hold(p, code, value);
        _msg = "";
        string json = JsonSerializer.Serialize(value);
        Console.WriteLine($"\n  [prad] {p.Name}: {code} = {json} (z panelu)");
        _ = Task.Run(async () =>
        {
            string answer;
            try
            {
                using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                byte[] cmd = Encoding.UTF8.GetBytes($"ustaw {p.Id} {code} {json}");
                await u.SendAsync(cmd, cmd.Length, new IPEndPoint(IPAddress.Loopback, PollerPort));
                var t = u.ReceiveAsync();
                answer = await Task.WhenAny(t, Task.Delay(10_000)) == t ? Encoding.UTF8.GetString(t.Result.Buffer) : "brak odpowiedzi";
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { answer = "program odczytu nie działa"; }
            if (answer != "ok")
            {
                lock (_pending) _pending.Remove($"{p.Id}|{code}");   // back to what the device says
                _msg = $"nie udało się: {answer}";
            }
            _nextLoad = 0;
            _version++;
        });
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
        else if (sel.Length == 0) DrawSum(g, plugs.Where(IsMeter).ToList());   // the meters only
        else if (sel == PlanSel) DrawPlan(g);
        else if (plugs.FirstOrDefault(p => p.Id == sel) is { } p) { if (IsUps(p)) DrawUps(g); else if (IsPrusa(p)) DrawPrusa(g); else if (p.H is not null) DrawDehum(g, p); else DrawPlug(g, p); }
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
        // of its own, large; a tap on it opens the SUMA card. The meters only (not the dehumidifiers).
        var meters = plugs.Where(IsMeter).ToList();
        var (w, amps, today, month) = Totals(meters);   // a plug behind another once
        using (var bar = new SolidBrush(Color.FromArgb(30, 44, 60))) g.FillRectangle(bar, SumBar);
        using var blue = new SolidBrush(Blue);
        using var gold = new SolidBrush(Gold);
        g.DrawString("SUMA", fMid, Brushes.Gray, 14, 14);
        g.DrawString($"{Num(w, "0")} W", fSum, Brushes.White, 62, 8);
        g.DrawString($"{Num(amps, "0.00")} A", fSum, Brushes.LightGray, 186, 8);
        g.DrawString($"dziś {Kwh(today)} kWh", fSum, blue, 306, 8);
        g.DrawString(Zl(month) + " / mies.", fSum, gold, 560, 8);
        if (_planDue && PlanEnds is DateTime ends)
        {
            // The plan's reminder: gold, red once the plan has ended; a tap opens its card.
            bool over = DateTime.Now >= ends;
            using var planBg = new SolidBrush(over ? Color.FromArgb(78, 26, 26) : Color.FromArgb(66, 52, 14));
            using var planFg = new SolidBrush(over ? Color.FromArgb(255, 150, 140) : Gold);
            using var fPlan = new Font("Segoe UI", 16, FontStyle.Bold, GraphicsUnit.Pixel);
            g.FillRectangle(planBg, PlanBar);
            g.DrawString(PlanBarText(ends), fPlan, planFg, PlanBar,
                         new StringFormat(StringFormatFlags.NoWrap) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter });
        }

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
            bool on = (p.H is null ? p.On : ShownOn(p)) == true;
            g.FillEllipse(off ? grey : on ? green : grey, x + 8, y + 11, 10, 10);
            // No "na żywo" (27.11, user: the green dot says it): only what differs from the usual.
            bool cloudBad = CloudHits(p);
            string tag = off ? "offline" : cloudBad ? CloudTileTag : p.Src == "chmura" ? "co 3 min" : "";
            var size = g.MeasureString(tag, fSmall);
            g.DrawString(tag, fSmall, off || cloudBad ? Brushes.IndianRed : Brushes.Gray, x + tw - size.Width - 6, y + 46);
            g.DrawString(p.Name, fNames, off ? Brushes.Gray : Brushes.White, new RectangleF(x + 24, y + 4, nameW, 24), nameFmt);
            if (IsUps(p))
            {
                UpsTileBody(g, r);   // its dot, tag and readings: what ups.py says (12.12)
                continue;
            }
            if (IsPrusa(p))
            {
                PrusaTileBody(g, r);   // the print's progress and temperatures: what prusa-wifi says (12.12)
                continue;
            }
            if (p.H is { } hd)
            {
                // A dehumidifier (4.12, user: no watts): the room's humidity and temperature, what it is set to.
                bool dim = off || !on;
                string hum = hd.Hum is int hv ? $"{hv} %" : "– %";
                g.DrawString(hum, fBig, off ? Brushes.DimGray : Brushes.White, x + 8, y + 30);
                // The temperature in the second line: beside the humidity it met the "co 3 min" tag.
                string fan = Showing(p, "fan_speed_enum", hd.Fan) switch { "low" => "wolno", "high" => "szybko", var f => f ?? "–" };
                string temp = hd.Temp is int tv ? $"{tv} °C · " : "";
                g.DrawString($"{temp}cel {(ShownTarget(p) is int tg ? tg.ToString(Inv) : "–")} % · {fan}", fMid, dim ? Brushes.DimGray : Brushes.LightGray, x + 10, y + 74);
                if (_humHist.TryGetValue(p.Id, out var hh) && hh.Count >= 2)
                    HumSpark(g, new Rectangle(x + 10, y + 98, tw - 20, th - 98 - 50), hh, off);
                // On: its mode and timer (the green dot says it is on); off: just that.
                int th1 = TimerHours(Showing(p, "countdown_set", hd.Countdown));
                string mode = ModeText(Showing(p, "mode", hd.Mode));
                string state = !on ? "wyłączony"
                             : string.Join(" · ", new[] { mode.Length > 0 ? $"tryb {mode}" : "włączony", th1 > 0 ? $"timer {th1} h" : "" }.Where(t => t.Length > 0));
                g.DrawString(state, fLine, off ? Brushes.DimGray : on ? blue : Brushes.Gray, x + 10, y + th - 44);
                if (hd.Faults.Length > 0)
                    g.DrawString(FaultText(hd.Faults[0]) + (hd.Faults.Length > 1 ? $" (+{hd.Faults.Length - 1})" : ""), fLine, Brushes.OrangeRed, x + 10, y + th - 24);
                continue;
            }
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

    /// <summary>The plan's card: when it ends, what stops without it, how to extend it, "przedłużone".</summary>
    private static void DrawPlan(Graphics g)
    {
        DrawHeader(g, "Plan chmury Tuya", null);
        using var fBig = new Font("Segoe UI", 26, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fText = new Font("Segoe UI", 16, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fPath = new Font("Segoe UI", 16, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fBtn = new Font("Segoe UI", 20, FontStyle.Bold, GraphicsUnit.Pixel);
        var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        if (PlanEnds is not DateTime ends) return;   // opened only from the bar, which needs the date
        bool over = DateTime.Now >= ends;
        using var gold = new SolidBrush(Gold);
        using var red = new SolidBrush(Color.FromArgb(255, 150, 140));
        string date = $"{ends.ToString("d.MM.yyyy", Inv)} o {ends.ToString("HH:mm", Inv)}";
        g.DrawString(over ? $"Wygasł {date}" : $"Kończy się {date}", fBig, over ? red : gold, 14, 54);
        g.DrawString("Darmowy plan projektu w chmurze Tuya (IoT Core i pakiet zapytań 0,2 USD na miesiąc). Bez niego " +
                     "osuszacze nie przyjmą poleceń z panelu, a urządzenia czytane z chmury się nie odświeżą; gniazdka " +
                     "w sieci domowej działają dalej.", fText, Brushes.LightGray, new RectangleF(14, 98, Proto.W - 28, 66));
        g.DrawString("Przedłużenie jest darmowe, Tuya zatwierdza je zwykle w kilka godzin:", fText, Brushes.LightGray, 14, 174);
        g.DrawString("platform.tuya.com → Cloud → Cloud Services → IoT Core → View details → Extend", fPath, Brushes.White, 14, 200);
        g.DrawString("W formularzu jak ostatnio: 6 Months, System Integrator (SI), Less than 50, opis projektu, kontakt.",
                     fText, Brushes.Gray, 14, 226);
        g.DrawString("Po zatwierdzeniu sprawdź w Cloud → My Subscriptions, że obie daty (IoT Core i Cloud Develop Base " +
                     "Resource Trial) przesunęły się o pół roku, i dotknij „przedłużone”.", fText, Brushes.LightGray,
                     new RectangleF(14, 262, Proto.W - 28, 46));
        var next = ends.AddMonths(PlanMonths);
        if (_confirm)
        {
            g.DrawString($"Nowy koniec: {next.ToString("d.MM.yyyy", Inv)} o {next.ToString("HH:mm", Inv)} – zgadza się z Tuya?",
                         fPath, gold, 14, 376);
            using (var b = new SolidBrush(Color.FromArgb(150, 120, 30))) FillBtn(g, b, PlanYesBtn);
            using (var b = new SolidBrush(Color.FromArgb(70, 74, 84))) FillBtn(g, b, PlanNoBtn);
            g.DrawString("tak", fBtn, Brushes.White, PlanYesBtn, center);
            g.DrawString("nie", fBtn, Brushes.White, PlanNoBtn, center);
        }
        else if (_planDue)
        {
            using (var b = new SolidBrush(Color.FromArgb(150, 120, 30))) FillBtn(g, b, ExtendBtn);
            g.DrawString("przedłużone +6 mies.", fBtn, Brushes.White, ExtendBtn, center);
        }
        if (_msg.Length > 0)
            g.DrawString(_msg, fText, _msg.StartsWith("nie ") ? Brushes.IndianRed : Brushes.LightGreen, _confirm || _planDue ? 326 : 14, 424);
        else if (!_planDue)
            g.DrawString($"Przypomnienie pokaże się {ends.Date.AddDays(-PlanWarnDays).ToString("d.MM.yyyy", Inv)}.", fText, Brushes.Gray, 14, 424);
    }

    // The device's fault names (its mapping): the tank in words, the rest as the codes it shows.
    private static string FaultText(string f) => f == "FULL" ? "PEŁNY ZBIORNIK" : $"usterka {f}";

    /// <summary>A dehumidifier's last 24 h of the room's humidity in a small box, scaled to its own span.</summary>
    private static void HumSpark(Graphics g, Rectangle r, List<(long Min, double W)> h, bool dim)
    {
        if (r.Height < 10) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60, from = now - 1440;
        var vis = h.Where(q => q.Min >= from).ToList();
        if (vis.Count < 2) return;
        double lo = vis.Min(q => q.W) - 2, hi = vis.Max(q => q.W) + 2;
        using var bg = new SolidBrush(Color.FromArgb(20, 23, 29));
        g.FillRectangle(bg, r);
        using var pen = new Pen(dim ? Color.DimGray : Blue, 1.2f);
        var line = new List<PointF>();
        long prev = vis[0].Min;
        foreach (var (m, v) in vis)
        {
            if (m - prev > 15) { if (line.Count >= 2) g.DrawLines(pen, line.ToArray()); line.Clear(); }   // a gap: not drawn across
            line.Add(new PointF(r.Right - r.Width * (now - m) / 1440f, r.Bottom - (float)(r.Height * (v - lo) / (hi - lo))));
            prev = m;
        }
        if (line.Count >= 2) g.DrawLines(pen, line.ToArray());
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
        using (var b = new SolidBrush(Color.FromArgb(90, 70, 140))) FillBtn(g, b, BackBtn);
        g.DrawString("↩ WSZYSTKIE", fBtn, Brushes.White, BackBtn, center);
        g.DrawString(title, fTitle, Brushes.White, 172, 7);
        if (p is not null)
        {
            bool cloudBad = CloudHits(p);
            string tag = p.Online == false ? "offline" : cloudBad ? CloudTag : p.Src == "lan" ? "odczyt na żywo (co 5 s)" : "odczyt z chmury (co 3 min)";
            g.DrawString(tag, fSmall, p.Online == false || cloudBad ? Brushes.IndianRed : Brushes.Gray, 172 + g.MeasureString(title, fTitle).Width + 6, 17);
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
            using (var y = new SolidBrush(Color.FromArgb(200, 40, 40))) FillBtn(g, y, YesBtn);
            using (var n = new SolidBrush(Color.FromArgb(70, 74, 82))) FillBtn(g, n, NoBtn);
            g.DrawString("TAK, wyłącz", fBtn, Brushes.White, YesBtn, center);
            g.DrawString("NIE", fBtn, Brushes.White, NoBtn, center);
        }
        else
        {
            bool on = p.On == true;
            using (var b = new SolidBrush(on ? Color.FromArgb(40, 150, 70) : Color.FromArgb(70, 74, 82))) FillBtn(g, b, OnOffBtn);
            g.DrawString(on ? "WŁĄCZONE — wyłącz" : "WYŁĄCZONE — włącz", fBtn, Brushes.White, OnOffBtn, center);
        }
        if (_msg.Length > 0) g.DrawString(_msg, fMid, Brushes.LightGray, 14, 392);

        // Charts on the right: the power of the last 24 h, the energy of the last 30 days.
        var series = _hist.TryGetValue(p.Id, out var h) ? h : new();
        DrawPowerChart(g, new Rectangle(262, 52, Proto.W - 270, 182), "Moc — ostatnie 24 h", series);
        DrawDaysChart(g, new Rectangle(262, 250, Proto.W - 270, 190), days);
    }

    /// <summary>A dehumidifier's card: the room's humidity and temperature, the humidity wanted - / +, the fan,
    /// the timer, on / off (off asked twice); its faults and the room's humidity of the last 24 h on the right.</summary>
    private static void DrawDehum(Graphics g, Plug p)
    {
        var hd = p.H!;
        DrawHeader(g, p.Name, p);
        using var fBig = new Font("Segoe UI", 40, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fMid = new Font("Segoe UI", 18, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fVal = new Font("Segoe UI", 22, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fBtn = new Font("Segoe UI", 20, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fSmall = new Font("Segoe UI", 14, FontStyle.Regular, GraphicsUnit.Pixel);
        var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        bool off = p.Online == false;
        string hum = hd.Hum is int hv ? $"{hv} %" : "– %";
        g.DrawString(hum, fBig, off ? Brushes.DimGray : Brushes.White, 10, 50);
        float tx = 18 + g.MeasureString(hum, fBig).Width;
        if (hd.Temp is int tv) g.DrawString($"{tv} °C", fMid, Brushes.LightGray, tx, 58);
        g.DrawString("w pomieszczeniu", fSmall, Brushes.Gray, tx, 82);

        using var btn = new SolidBrush(Color.FromArgb(58, 63, 74));
        using var sel = new SolidBrush(Color.FromArgb(0, 110, 180));
        // The humidity wanted.
        g.DrawString("Wilgotność docelowa", fSmall, Brushes.Gray, 12, 110);
        int? target = ShownTarget(p);
        FillBtn(g, btn, MinusBtn, target > TargetMin);
        FillBtn(g, btn, PlusBtn, target < TargetMax);
        g.DrawString("−", fVal, target <= TargetMin ? Brushes.DimGray : Brushes.White, MinusBtn, center);
        g.DrawString("+", fVal, target >= TargetMax ? Brushes.DimGray : Brushes.White, PlusBtn, center);
        g.DrawString(target is int t ? $"{t} %" : "–", fVal, Brushes.White, new RectangleF(MinusBtn.Right, MinusBtn.Y, PlusBtn.X - MinusBtn.Right, MinusBtn.Height), center);
        // The fan.
        g.DrawString("Wentylator", fSmall, Brushes.Gray, 12, 190);
        string? fan = Showing(p, "fan_speed_enum", hd.Fan);
        FillBtn(g, fan == "low" ? sel : btn, FanLowBtn);
        FillBtn(g, fan == "high" ? sel : btn, FanHighBtn);
        g.DrawString("wolno", fBtn, Brushes.White, FanLowBtn, center);
        g.DrawString("szybko", fBtn, Brushes.White, FanHighBtn, center);
        // The timer: off after 1 / 2 / 3 h, or none.
        g.DrawString("Wyłącz po", fSmall, Brushes.Gray, 12, 268);
        int hours = TimerHours(Showing(p, "countdown_set", hd.Countdown));
        FillBtn(g, hours == 0 ? sel : btn, TimerOffBtn);
        g.DrawString("nie", fSmall, Brushes.White, TimerOffBtn, center);
        FillBtn(g, btn, TimerMinusBtn, hours > 0);
        FillBtn(g, btn, TimerPlusBtn, hours < 24);
        g.DrawString("−", fVal, hours == 0 ? Brushes.DimGray : Brushes.White, TimerMinusBtn, center);
        g.DrawString("+", fVal, hours >= 24 ? Brushes.DimGray : Brushes.White, TimerPlusBtn, center);
        g.DrawString(hours > 0 ? $"{hours} h" : "–", fVal, hours > 0 ? Brushes.White : Brushes.DimGray,
                     new RectangleF(TimerMinusBtn.Right, TimerMinusBtn.Y, TimerPlusBtn.X - TimerMinusBtn.Right, TimerMinusBtn.Height), center);

        // On / off, off asked twice (user).
        if (_confirm)
        {
            using (var y = new SolidBrush(Color.FromArgb(200, 40, 40))) FillBtn(g, y, YesBtn);
            using (var n = new SolidBrush(Color.FromArgb(70, 74, 82))) FillBtn(g, n, NoBtn);
            g.DrawString("TAK, wyłącz", fBtn, Brushes.White, YesBtn, center);
            g.DrawString("NIE", fBtn, Brushes.White, NoBtn, center);
        }
        else
        {
            bool on = ShownOn(p) == true;
            using (var b = new SolidBrush(on ? Color.FromArgb(40, 150, 70) : Color.FromArgb(70, 74, 82))) FillBtn(g, b, OnOffBtn);
            g.DrawString(on ? "WŁĄCZONY — wyłącz" : "WYŁĄCZONY — włącz", fBtn, Brushes.White, OnOffBtn, center);
        }
        if (_msg.Length > 0) g.DrawString(_msg, fMid, Brushes.LightGray, 14, 392);

        // The right: the room's humidity of the last 24 h with the line of the humidity wanted, the faults under it.
        var series = _humHist.TryGetValue(p.Id, out var h) ? h : new();
        DrawHumChart(g, new Rectangle(262, 52, Proto.W - 270, 250), series, target);
        g.DrawString("Tryb", fSmall, Brushes.Gray, 268, 310);
        string? mode = Showing(p, "mode", hd.Mode);
        for (int i = 0; i < ModeCodes.Length; i++)
        {
            var r = ModeBtn(i);
            FillBtn(g, mode == ModeCodes[i] ? sel : btn, r);
            g.DrawString(ModeNames[i], fBtn, Brushes.White, r, center);
        }
        int fy = 384;
        if (CloudHits(p))
        {
            // Why the buttons do nothing now - instead of the faults (they are as old as the last reading).
            using var warn = new SolidBrush(Color.FromArgb(255, 120, 100));
            g.DrawString("⚠ " + CloudText, fSmall, warn, new RectangleF(268, fy - 4, Proto.W - 276, Proto.H - fy));
            return;
        }
        if (hd.Faults.Length == 0)
            g.DrawString("bez usterek", fMid, Brushes.Gray, 268, fy);
        foreach (var f in hd.Faults.Take(2))
        {
            g.DrawString("⚠ " + FaultText(f) + (f == "FULL" ? " — opróżnij" : ""), fVal, Brushes.OrangeRed, 268, fy);
            fy += 32;
        }
    }

    private static void DrawHumChart(Graphics g, Rectangle r, List<(long Min, double W)> pts, int? target)
    {
        using var fT = new Font("Segoe UI", 14, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fS = new Font("Segoe UI", 11, FontStyle.Regular, GraphicsUnit.Pixel);
        using (var bg = new SolidBrush(Color.FromArgb(22, 25, 31))) g.FillRectangle(bg, r);
        g.DrawString("Wilgotność w pomieszczeniu — ostatnie 24 h", fT, Brushes.LightGray, r.X + 6, r.Y + 4);
        var plot = new Rectangle(r.X + 40, r.Y + 26, r.Width - 48, r.Height - 46);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60, from = now - 1440;
        var vis = pts.Where(p => p.Min >= from).ToList();
        // From 5 under the lowest to 5 over the highest (the line of the humidity wanted included), by 5 %.
        double lo = vis.Count > 0 ? vis.Min(p => p.W) : 40, hi = vis.Count > 0 ? vis.Max(p => p.W) : 60;
        if (target is int tg) { lo = Math.Min(lo, tg); hi = Math.Max(hi, tg); }
        // Four steps of a whole 5 % each, so the scale reads round numbers.
        lo = Math.Max(0, Math.Floor((lo - 5) / 5) * 5);
        double step = Math.Max(5, Math.Ceiling((Math.Ceiling((hi + 5) / 5) * 5 - lo) / 4 / 5) * 5);
        hi = lo + 4 * step;
        if (hi > 100) { hi = 100; lo = Math.Max(0, hi - 4 * step); }
        using var grid = new Pen(Color.FromArgb(45, 50, 60));
        for (int i = 0; i <= 4; i++)
        {
            int y = plot.Bottom - plot.Height * i / 4;
            g.DrawLine(grid, plot.Left, y, plot.Right, y);
            g.DrawString(Num(lo + (hi - lo) * i / 4, "0") + " %", fS, Brushes.Gray, r.X + 2, y - 7);
        }
        var local = DateTimeOffset.FromUnixTimeSeconds(now * 60).ToLocalTime();
        for (int hBack = 0; hBack <= 24; hBack += 6)
        {
            float x = plot.Right - plot.Width * hBack / 24f;
            g.DrawLine(grid, x, plot.Top, x, plot.Bottom);
            string lab = hBack == 0 ? "teraz" : local.AddHours(-hBack).ToString("HH:mm", Inv);
            g.DrawString(lab, fS, Brushes.Gray, Math.Min(x - 14, plot.Right - 30), plot.Bottom + 2);
        }
        float Y(double v) => plot.Bottom - (float)(plot.Height * (v - lo) / (hi - lo));
        if (target is int t)
        {
            using var dash = new Pen(Gold, 1.4f) { DashStyle = DashStyle.Dash };
            g.DrawLine(dash, plot.Left, Y(t), plot.Right, Y(t));
            using var gold = new SolidBrush(Gold);
            g.DrawString($"cel {t} %", fS, gold, plot.Left + 4, Y(t) - 15);
        }
        if (vis.Count < 2)
        {
            g.DrawString("wykres zapełni się w ciągu doby", fS, Brushes.DimGray, plot.X + 6, plot.Y + plot.Height / 2 - 8);
            return;
        }
        using var pen = new Pen(Blue, 1.8f);
        var line = new List<PointF>();
        long prev = vis[0].Min;
        foreach (var (m, v) in vis)
        {
            if (m - prev > 15) { if (line.Count >= 2) g.DrawLines(pen, line.ToArray()); line.Clear(); }   // a gap: not drawn across
            line.Add(new PointF(plot.Right - plot.Width * (now - m) / 1440f, Y(v)));
            prev = m;
        }
        if (line.Count >= 2) g.DrawLines(pen, line.ToArray());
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
        var (w, amps, today, month) = Totals(plugs);   // a plug behind another once
        g.DrawString($"{Num(w, "0")} W", fBig, Brushes.White, 10, 54);
        g.DrawString($"{Num(amps, "0.00")} A  (online: {plugs.Count(p => p.Online != false)} z {plugs.Count})", fMid, Brushes.LightGray, 14, 112);
        g.DrawString("dziś", fMid, Brushes.Gray, 14, 150);
        g.DrawString($"{Kwh(today)} kWh", fVal, blue, 86, 151);
        g.DrawString(Zl(today), fVal, gold, 180, 151);
        g.DrawString("miesiąc", fMid, Brushes.Gray, 14, 180);
        g.DrawString($"{Kwh(month)} kWh", fVal, blue, 86, 181);
        g.DrawString(Zl(month), fVal, gold, 180, 181);
        var plugIds = plugs.Select(p => p.Id).ToHashSet();
        double avgW = plugs.Where(p => !Covered(p.Id, plugIds, up => AverageW(up) > 0)).Sum(p => AverageW(p.Id));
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
        DrawShares(g, ShareBox, plugs);
    }

    /// <summary>The plugs' minute histories added up; a plug read every 3 min counts its last value for up to 10.</summary>
    private static List<(long Min, double W)> SumHistory()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60, from = now - 1440;
        // Each plug's value per minute, then added up - a plug behind another only in the minutes that one has none (4.12).
        var at = new Dictionary<string, double[]>();
        foreach (var (id, h) in _hist)
        {
            var a = new double[1441];
            Array.Fill(a, double.NaN);
            int k = 0;
            double last = double.NaN;
            long lastMin = long.MinValue;
            for (long m = from; m <= now; m++)
            {
                while (k < h.Count && h[k].Min <= m) { last = h[k].W; lastMin = h[k].Min; k++; }
                if (!double.IsNaN(last) && m - lastMin <= 10) a[m - from] = last;
            }
            at[id] = a;
        }
        var list = new List<(long, double)>();
        var ids = at.Keys;
        for (int i = 0; i <= 1440; i++)
        {
            double sum = 0;
            foreach (var (id, a) in at)
                if (!double.IsNaN(a[i]) && !Covered(id, ids, up => !double.IsNaN(at[up][i]))) sum += a[i];
            if (sum > 0) list.Add((from + i, sum));
        }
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
        int rowH = ShareRowH(rows.Count), maxScroll = ShareMaxScroll(rows.Count);
        _shareScroll = Math.Clamp(_shareScroll, 0, maxScroll);
        // Scrolling: the rows narrower by the bar's room, drawn only inside the list.
        int right = maxScroll > 0 ? r.Right - TileBarRoom : r.Right;
        var view = new Rectangle(r.X, r.Y + ShareTop, r.Width, ShareViewH);
        using var bar = new SolidBrush(Gold);
        g.SetClip(view);
        for (int i = 0; i < rows.Count; i++)
        {
            var p = rows[i];
            int y = view.Y + i * rowH - _shareScroll;
            if (y + rowH < view.Y || y > view.Bottom) continue;
            g.DrawString(p.Name.Length > 14 ? p.Name[..14] + "…" : p.Name, fS, Brushes.LightGray, r.X + 6, y + 1);
            float bw = (float)((right - r.X - 260) * p.Month / max);
            g.FillRectangle(bar, r.X + 118, y + 4, Math.Max(1, bw), rowH - 8);
            g.DrawString($"{Kwh(p.Month)} kWh · {Zl(p.Month)}", fS, Brushes.LightGray, right - 136, y + 1);
        }
        g.ResetClip();
        if (maxScroll > 0)
        {
            using var track = new SolidBrush(Color.FromArgb(40, 44, 52));
            using var thumb = new SolidBrush(Color.FromArgb(150, 156, 166));
            int bx = r.Right - 9, viewH = view.Height - 4;
            g.FillRectangle(track, bx, view.Y + 2, TileBarW, viewH);
            int thH = Math.Max(24, (int)(viewH * view.Height / (double)(rows.Count * rowH)));
            g.FillRectangle(thumb, bx, view.Y + 2 + (int)Math.Round((viewH - thH) * (_shareScroll / (double)maxScroll)), TileBarW, thH);
        }
    }

    /// <summary>The view's state, for the screen's cache key.</summary>
    public static string Key => $"{_version}:{_sel}:{_confirm}:{_msg}:{_price}";
}
