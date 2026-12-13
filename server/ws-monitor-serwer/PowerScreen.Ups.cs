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
/// The UPS on the power screen (12.12.2026): the APC Smart-UPS SUA1500I in front of the 3D printer, behind the Tuya
/// plug that switches it on only for printing (tuya.txt: ups_gniazdko) (it draws ~30 W itself). ups\ups.py reads it through NUT
/// on the Netgear - only while that plug is on - and writes %LOCALAPPDATA%\ws-monitor-serwer\ups-*.json; it takes
/// commands on UDP 127.0.0.1:7806 ('polecenie', 'ustaw', 'wycisz_usypianie'; it answers 'ok ...' or 'blad ...').
/// A tile "UPS panel sterowania" right of its plug's (user: place 4, the rest one on), drawn like the plugs' tiles; its
/// card laid out like a plug's: the readings and the plug's on / off on the left, on the right four tabs - the charts
/// (session, 24 h, 7 and 30 days), the history (sessions, events, the battery's assessment), the settings the user
/// wanted on the panel ("czułość, alarm i próg niskiej baterii daj na ws tez") and the commands, the risky ones asked
/// twice like a plug's off. No notifications, no pausing the print (user).
/// </summary>
internal static partial class PowerScreen
{
    public const string UpsId = "ups-sua1500";
    private const string UpsName = "UPS panel sterowania";
    private const int UpsPort = 7806;
    // Paths through a method: Dir is a field of the other part of the class, whose initializers may run after these.
    private static string UpsFile(string name) => Path.Combine(Dir, name);

    private static bool IsUps(Plug p) => p.Id == UpsId;
    /// <summary>A metering plug: not a dehumidifier, not the UPS (its power is in its plug's reading already).</summary>
    private static bool IsMeter(Plug p) => p.H is null && p.Id != UpsId && p.Id != PrusaId;   // nor the printer's tile (12.12)
    private static Plug UpsEntry() => new(UpsId, UpsName, true, "ups", null, null, null, null, null, 0, 0);
    /// <summary>The Tuya plug that switches the UPS on: tuya.txt "ups_gniazdko = its name in the app, or its id"
    /// (LocalSettings; 12.12: kept out of the public code).</summary>
    private static string? UpsPlugKey => LocalSettings.Get("ups_gniazdko");
    private static Plug? UpsPlug => UpsPlugKey is not { } k ? null
        : _all.FirstOrDefault(p => p.Id == k) ?? _all.FirstOrDefault(p => p.Name == k && IsMeter(p));
    /// <summary>The plug's name for the texts, as the app names it.</summary>
    private static string UpsPlugLabel => UpsPlug?.Name ?? UpsPlugKey ?? "UPS";

    // ---------------------------------------------------------------- the script's files

    private sealed record UpsMin(long T, double? Vin, double? Vmin, double? Vmax, double? W, double? Pw, double? Ld, double? Vb, double? Tb);
    private static string _upsRaw = "";
    private static JsonElement? _ups;                    // ups-stan.json: now, the session, the assessment, the settings
    private static long _upsT;                           // its time (epoch s): older than 90 s = the script is not running
    private static bool _upsDeadShown;
    private static List<UpsMin> _upsHist = new();        // ups-historia.json: a minute each, 30 days of work
    private static JsonElement? _upsSess, _upsEvents;    // ups-sesje.json, ups-zdarzenia.json
    private static DateTime _upsHistStamp, _upsSessStamp, _upsEventsStamp;
    private static long _upsNextLoad, _upsNextHist;

    private static long NowS => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static bool UpsDead => _ups is null || NowS - _upsT > 90;
    /// <summary>wylaczony / start / praca / usypianie / usypia; "" when the script is not running.</summary>
    private static string UpsState => UpsDead ? "" : Str(_ups, "stan") ?? "";
    /// <summary>The UPS answers: its readings, commands and settings work.</summary>
    private static bool UpsWorking => UpsState is "praca" or "usypianie" or "usypia";
    private static JsonElement? UpsNow => Get(Get(_ups, "ups"), "teraz");
    private static HashSet<string> UpsFlags => (Str(UpsNow, "status") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();

    private static JsonElement? Get(JsonElement? e, string k) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(k, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    private static double? Dbl(JsonElement? e, string k) => Get(e, k) switch
    {
        { ValueKind: JsonValueKind.Number } v => v.GetDouble(),
        { ValueKind: JsonValueKind.String } v when double.TryParse(v.GetString(), NumberStyles.Float, Inv, out var d) => d,
        _ => null,
    };

    private static string? Str(JsonElement? e, string k) => Get(e, k) switch
    {
        { ValueKind: JsonValueKind.String } v => v.GetString(),
        { ValueKind: JsonValueKind.Number } v => v.GetRawText(),
        { ValueKind: JsonValueKind.True } => "1",
        { ValueKind: JsonValueKind.False } => "0",
        _ => null,
    };

    /// <summary>With the plugs' state (Load): ups-stan.json at most every 2 s, the history files every 20 s if they changed.</summary>
    private static void LoadUps()
    {
        long now = Environment.TickCount64;
        if (now >= _upsNextLoad)
        {
            _upsNextLoad = now + 2000;
            try
            {
                string raw = File.ReadAllText(UpsFile("ups-stan.json"));
                if (raw != _upsRaw)
                {
                    _upsRaw = raw;
                    using var doc = JsonDocument.Parse(raw);
                    _ups = doc.RootElement.Clone();
                    _upsT = (long)(Dbl(_ups, "t") ?? 0);
                    // A setting tapped on the card stands until the state says the same.
                    lock (_upsPending)
                        foreach (var k in _upsPending.Keys.ToList())
                            if (UpsSettingOfState(k) == _upsPending[k].Value) _upsPending.Remove(k);
                    _version++;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
            bool dead = UpsDead;
            if (dead != _upsDeadShown) { _upsDeadShown = dead; _version++; }
            if (_upsAsk is not null && now > _upsAskUntil) { _upsAsk = null; _version++; }
        }
        if (now >= _upsNextHist)
        {
            _upsNextHist = now + 20_000;
            LoadUpsHistory();
        }
    }

    private static bool UpsChanged(string name, ref DateTime seen)
    {
        try
        {
            var t = File.GetLastWriteTimeUtc(UpsFile(name));
            if (t == seen) return false;
            seen = t;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void LoadUpsHistory()
    {
        bool changed = false;
        if (UpsChanged("ups-historia.json", ref _upsHistStamp))
            try
            {
                using var d = JsonDocument.Parse(File.ReadAllText(UpsFile("ups-historia.json")));
                var l = new List<UpsMin>();
                foreach (var m in d.RootElement.EnumerateArray())
                    l.Add(new UpsMin((long)(Dbl(m, "t") ?? 0), Dbl(m, "vin"), Dbl(m, "vmin"), Dbl(m, "vmax"), Dbl(m, "w"), Dbl(m, "pw"),
                                     Dbl(m, "ld"), Dbl(m, "vb"), Dbl(m, "tb")));
                _upsHist = l;
                changed = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { _upsHistStamp = default; }
        if (UpsChanged("ups-sesje.json", ref _upsSessStamp))
            try
            {
                using var d = JsonDocument.Parse(File.ReadAllText(UpsFile("ups-sesje.json")));
                _upsSess = d.RootElement.Clone();
                changed = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { _upsSessStamp = default; }
        if (UpsChanged("ups-zdarzenia.json", ref _upsEventsStamp))
            try
            {
                using var d = JsonDocument.Parse(File.ReadAllText(UpsFile("ups-zdarzenia.json")));
                _upsEvents = d.RootElement.Clone();
                changed = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { _upsEventsStamp = default; }
        if (changed) _version++;
    }

    private static string? UpsScript()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            string p = Path.Combine(d.FullName, "ups", "ups.py");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    /// <summary>
    /// With the poller's check (every 30 s): ups.py writes its state at least every 30 s; older than 90 s, it is started
    /// (it runs one copy at a time by itself) - only with its NUT logins (ups.txt) beside it.
    /// </summary>
    private static void KeepUpsRunning()
    {
        try
        {
            string state = UpsFile("ups-stan.json");
            if (File.Exists(state) && DateTime.UtcNow - File.GetLastWriteTimeUtc(state) < TimeSpan.FromSeconds(90)) return;
            if (UpsScript() is not { } script || !File.Exists(Path.Combine(Path.GetDirectoryName(script)!, "ups.txt"))) return;
            var psi = new ProcessStartInfo("pythonw.exe", $"\"{script}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(script)!,
            };
            Process.Start(psi)?.Dispose();
            Console.WriteLine("\n  [ups] uruchamiam nadzor UPS-a (ups\\ups.py)");
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            Console.WriteLine($"\n  [ups] nie moge uruchomic ups.py: {e.Message}");
        }
    }

    // ---------------------------------------------------------------- words

    private static string Dur(double s)
    {
        s = Math.Max(0, Math.Round(s));
        if (s < 90) return Num(s, "0") + " s";
        if (s < 3600) return Num(Math.Round(s / 60), "0") + " min";
        long h = (long)(s / 3600), m = (long)Math.Round((s - h * 3600) / 60);
        if (m == 60) { h++; m = 0; }
        return m == 0 ? $"{h} h" : $"{h} h {m} min";
    }

    /// <summary>Short, for the tile: minutes up to 99, then "2 h 05".</summary>
    private static string DurShort(double s)
    {
        s = Math.Max(0, Math.Round(s));
        if (s < 90) return Num(s, "0") + " s";
        if (s < 100 * 60) return Num(Math.Round(s / 60), "0") + " min";
        long h = (long)(s / 3600), m = (long)Math.Round((s - h * 3600) / 60);
        if (m == 60) { h++; m = 0; }
        return $"{h} h {m:00}";
    }

    private static string When(double epoch)
    {
        var t = DateTimeOffset.FromUnixTimeSeconds((long)epoch).ToLocalTime().DateTime;
        if (t.Date == DateTime.Today) return t.ToString("HH:mm", Inv);
        if (t.Date == DateTime.Today.AddDays(-1)) return "wczoraj " + t.ToString("HH:mm", Inv);
        return t.ToString("d.MM HH:mm", Inv);
    }

    private static string? V1(double? v, string unit, string f = "0.0") => v is double d ? Num(d, f) + " " + unit : null;

    /// <summary>The UPS's reason for its last switch to battery (APC: input.transfer.reason), in words.</summary>
    private static string Reason(string? r)
    {
        if (string.IsNullOrWhiteSpace(r)) return "UPS nie podaje";
        string l = r.ToLowerInvariant();
        (string Key, string Pl)[] map =
        {
            ("no transfer", "nie było przejścia"), ("input voltage out of range", "napięcie poza zakresem"), ("blackout", "zanik napięcia"),
            ("brownout", "za niskie napięcie"), ("low line", "za niskie napięcie"), ("high line", "za wysokie napięcie"),
            ("sag", "chwilowy spadek napięcia"), ("spike", "chwilowy skok napięcia"), ("rate of voltage", "gwałtowna zmiana napięcia"),
            ("frequency", "zła częstotliwość sieci"), ("distortion", "zniekształcona sieć"), ("self test", "test UPS-a"),
            ("test", "test UPS-a"), ("out of range", "poza zakresem"),
        };
        foreach (var (k, pl) in map) if (l.Contains(k)) return pl;
        return r;
    }

    /// <summary>The battery test's result (ups.test.result), in words.</summary>
    private static string TestText(string? t)
    {
        if (string.IsNullOrWhiteSpace(t)) return "–";
        string l = t.ToLowerInvariant();
        if (l.Contains("no test")) return "nie było testu";
        if (l.Contains("progress")) return "w toku…";
        if (l.Contains("passed")) return "zaliczony";
        if (l.Contains("warning")) return "ostrzeżenie";
        if (l.Contains("error") || l.Contains("fail")) return "nieudany";
        if (l.Contains("abort")) return "przerwany";
        if (l.Contains("scheduled")) return "zaplanowany";
        return t;
    }

    /// <summary>Why the script cannot read the UPS (NUT's error), in words.</summary>
    private static string NutText(string err) => err switch
    {
        "DRIVER-NOT-CONNECTED" => "UPS niepodłączony do routera (kabel USB?)",
        "DATA-STALE" => "UPS nie odświeża danych",
        "UNKNOWN-UPS" => "serwer NUT nie zna tego UPS-a",
        "ACCESS-DENIED" => "serwer NUT odmawia (login)",
        _ when err.StartsWith("sieć") => "brak łączności z routerem (NUT)",
        _ => "NUT: " + err,
    };

    private static string Verdict => Str(Get(_ups, "ocena"), "ocena") ?? "za mało danych";
    /// <summary>Short, after "bateria" on the tile: no verdict yet = "bez oceny".</summary>
    /// <summary>The assessment in points, "9/10" (12.12, user: a scale of 1-10); null without data.</summary>
    private static string? VerdictPoints => Dbl(Get(_ups, "ocena"), "punkty") is double p ? $"{p:0}/10" : null;
    private static string VerdictShort => VerdictPoints ?? (Verdict == "za mało danych" ? "bez oceny" : Verdict);
    private static string VerdictLong => VerdictPoints is { } vp ? $"{vp} · {Verdict}" : Verdict;

    private static Brush VerdictBrush(string v) => v switch
    {
        "dobra" => new SolidBrush(Green),
        "do obserwacji" => new SolidBrush(Gold),
        "do wymiany" => new SolidBrush(Color.OrangeRed),
        _ => new SolidBrush(Color.Gray),
    };

    private static Brush MsgBrush(string m) => m.StartsWith("nie ") ? Brushes.IndianRed : m.EndsWith('…') ? Brushes.LightGray : Brushes.LightGreen;

    private static readonly StringFormat Trim1 = new(StringFormatFlags.NoWrap) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
    private static readonly StringFormat Center = new() { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
    private static readonly StringFormat MidLeft = new() { LineAlignment = StringAlignment.Center };

    // ---------------------------------------------------------------- the tile

    /// <summary>
    /// The tile's small chart: the printer's power over the session running, else the last one, across the whole box
    /// (the UPS works only while printing - 24 h like the plugs' would leave a sliver at the right edge).
    /// </summary>
    private static void UpsSpark(Graphics g, Rectangle r, bool dim)
    {
        if (r.Height < 10) return;
        var s = Get(_ups, "sesja") ?? Get(_ups, "ostatnia_sesja");
        if (Dbl(s, "start") is not double st) return;
        double end = Get(_ups, "sesja") is not null ? NowS : Dbl(s, "koniec") ?? NowS;
        if (end - st < 300) end = st + 300;
        var vis = _upsHist.Where(m => m.T >= st - 60 && m.T <= end && m.W is not null).ToList();
        if (vis.Count < 2) return;
        double max = Math.Max(1, vis.Max(m => m.W!.Value));
        using var bg = new SolidBrush(Color.FromArgb(20, 23, 29));
        g.FillRectangle(bg, r);
        using var fill = new SolidBrush(dim ? Color.FromArgb(30, 120, 120, 120) : Color.FromArgb(55, 120, 200, 255));
        using var pen = new Pen(dim ? Color.DimGray : Blue, 1.2f);
        var line = new List<PointF>();
        long prev = vis[0].T;
        void Flush()
        {
            if (line.Count >= 2)
            {
                g.FillPolygon(fill, line.Concat(new[] { new PointF(line[^1].X, r.Bottom), new PointF(line[0].X, r.Bottom) }).ToArray());
                g.DrawLines(pen, line.ToArray());
            }
            line.Clear();
        }
        foreach (var m in vis)
        {
            if (m.T - prev > 300) Flush();   // a gap: not drawn across
            line.Add(new PointF(r.Left + (float)(r.Width * (m.T - st) / (end - st)), r.Bottom - (float)(r.Height * m.W!.Value / max)));
            prev = m.T;
        }
        Flush();
    }

    /// <summary>The UPS's tile under its name (DrawTiles drew the card and the name): its dot, tag and readings.</summary>
    private static void UpsTileBody(Graphics g, Rectangle r)
    {
        using var fBig = new Font("Segoe UI", 30, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fMid = new Font("Segoe UI", 15, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fSmall = new Font("Segoe UI", 12, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fLine = new Font("Segoe UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        using var blue = new SolidBrush(Blue);
        using var gold = new SolidBrush(Gold);
        using var green = new SolidBrush(Green);
        using var grey = new SolidBrush(Color.FromArgb(90, 94, 102));
        using var card = new SolidBrush(Color.FromArgb(26, 29, 36));
        int x = r.X, y = r.Y, tw = r.Width, th = r.Height;
        string st = UpsState;
        bool dead = UpsDead, work = UpsWorking;
        var now = UpsNow;
        var fl = UpsFlags;
        bool ob = work && fl.Contains("OB");
        string err = Str(_ups, "blad") ?? "";
        // The dot green while the UPS answers; the tag only for what differs from the usual (like the plugs').
        g.FillEllipse(card, x + 6, y + 9, 14, 14);
        g.FillEllipse(work ? green : grey, x + 8, y + 11, 10, 10);
        // A battery test (its own at turn-on, or from the panel) also goes on the battery, the mains there: not an outage.
        bool testOb = ob && Str(now, "ob_rodzaj") == "test";
        string tag = dead ? "skrypt nie działa" : ob ? (testOb ? "test baterii" : "na baterii") : work && fl.Contains("OFF") ? "wyjście wył." : st switch
        {
            "start" => err.Length > 0 ? "brak łączności" : "łączę…",
            "usypianie" => "usypiam",
            "usypia" => "zasypia",
            _ => "",
        };
        bool meant = st is "usypianie" or "usypia" || testOb;
        if (st is "usypianie" or "usypia") tag = st == "usypia" ? "zasypia" : "usypiam";
        bool bad = dead || (ob && !meant) || tag == "brak łączności";
        var size = g.MeasureString(tag, fSmall);
        g.DrawString(tag, fSmall, bad ? Brushes.IndianRed : Brushes.Gray, x + tw - size.Width - 6, y + 46);
        var spark = new Rectangle(x + 10, y + 98, tw - 20, th - 98 - 50);
        var line = new RectangleF(x + 10, y + 74, tw - 20, 20);
        var last = Get(_ups, "ostatnia_sesja");
        {
            if (work && now is { } n)
            {
                // Its battery large, how long it would last and the printer's power under it.
                double? lad = Dbl(n, "ladunek"), rt = Dbl(n, "czas_pracy_s"), w = Dbl(n, "w");
                g.DrawString(lad is double l ? $"{Num(l, "0")} %" : "– %", fBig, ob ? (meant ? gold : Brushes.OrangeRed) : Brushes.White, x + 8, y + 30);
                string mid = (rt is double t ? $"zapas {DurShort(t)}" : "zapas –") + (w is double ww ? $" · {Num(ww, ww < 100 ? "0.0" : "0")} W" : "");
                if (g.MeasureString(mid, fMid).Width > line.Width && rt is double t2) mid = $"zapas {DurShort(t2)}";
                g.DrawString(mid, fMid, Brushes.LightGray, line, Trim1);
                UpsSpark(g, spark, false);
                string net = string.Join(" · ", new[] { V1(Dbl(n, "vin"), "V", "0") is { } vi ? "sieć " + vi : null,
                                                        V1(Dbl(n, "vbat"), "V") is { } vb ? "bat. " + vb : null }.Where(s => s is not null));
                g.DrawString(st == "usypianie" ? "gniazdko wył. – usypiam" : st == "usypia" ? "UPS zasypia…" : net, fLine,
                             st is "usypianie" or "usypia" ? gold : blue, new RectangleF(x + 10, y + th - 44, tw - 16, 18), Trim1);
                string temp = V1(Dbl(n, "temp_bat"), "°C", "0") is { } tb ? " · " + tb : "";
                g.DrawString($"bateria {VerdictShort}{temp}", fLine, Verdict == "do wymiany" || fl.Contains("RB") ? Brushes.OrangeRed : gold,
                             new RectangleF(x + 10, y + th - 24, tw - 16, 18), Trim1);
                return;
            }
            if (dead)
            {
                g.DrawString("–", fBig, Brushes.DimGray, x + 8, y + 30);
                g.DrawString("ups.py nie działa", fMid, Brushes.IndianRed, line, Trim1);
                UpsSpark(g, spark, true);
                g.DrawString("serwer uruchomi go sam", fLine, Brushes.DimGray, new RectangleF(x + 10, y + th - 44, tw - 16, 18), Trim1);
                return;
            }
            if (st == "start")
            {
                g.DrawString("łączę…", fBig, Brushes.White, x + 8, y + 30);
                double since = Dbl(_ups, "t") is double t0 && Dbl(Get(_ups, "sesja"), "start") is double s0 ? t0 - s0 : 0;
                g.DrawString(err.Length > 0 ? NutText(err) : $"szukam UPS-a od {Dur(since)}", fMid, err.Length > 0 ? Brushes.IndianRed : Brushes.LightGray, line, Trim1);
                UpsSpark(g, spark, true);
                g.DrawString($"gniazdko „{UpsPlugLabel}” wł.", fLine, blue, new RectangleF(x + 10, y + th - 44, tw - 16, 18), Trim1);
                g.DrawString($"bateria {VerdictShort}", fLine, gold, new RectangleF(x + 10, y + th - 24, tw - 16, 18), Trim1);
                return;
            }
            // Off: since when, the last session, the battery's assessment.
            g.DrawString("wyłączony", fBig, Brushes.DimGray, x + 8, y + 30);
            g.DrawString(Dbl(_ups, "wylaczony_od") is double od ? $"od {When(od)}" : "nie jest odpytywany", fMid, Brushes.Gray, line, Trim1);
            UpsSpark(g, spark, true);
            string sess = Dbl(last, "czas_s") is double cs ? $"sesja {Dur(cs)}" + (Dbl(last, "wh_wyjscie") is double wh ? $" · {Num(wh, "0")} Wh" : "") : "brak sesji";
            g.DrawString(sess, fLine, blue, new RectangleF(x + 10, y + th - 44, tw - 16, 18), Trim1);
            g.DrawString($"bateria {VerdictShort}", fLine, Verdict == "do wymiany" ? Brushes.OrangeRed : gold, new RectangleF(x + 10, y + th - 24, tw - 16, 18), Trim1);
        }
    }

    // ---------------------------------------------------------------- the card

    // The right side's tabs (y 50-88) over its area (y 96-440), like the dehumidifier's mode buttons.
    private static readonly string[] UpsTabs = { "Wykresy", "Historia", "Ustawienia", "Polecenia" };
    private static Rectangle UpsTab(int i) => new(262 + i * 134, 50, 128, 38);
    private static volatile int _upsTab;
    private static volatile int _upsSeries = 3, _upsRange = 1;
    private static readonly string[] UpsSeriesNames = { "sieć V", "moc W", "bateria %", "bateria V", "temp. °C" };
    /// <summary>The chips' order on screen (13.12, the user's): battery V, battery %, power W, temperature °C, mains V.</summary>
    private static readonly int[] UpsSeriesOrder = { 3, 2, 1, 4, 0 };
    private static readonly string[] UpsRangeNames = { "sesja", "24 h", "7 dni", "30 dni" };
    private static Rectangle UpsChip(int i) => new(262 + i * 107, 96, 101, 30);
    private static Rectangle UpsRangeBtn(int i) => new(262 + i * 134, 400, 128, 40);

    /// <summary>The card opened: the charts of the session while it runs, else of the last 24 h.</summary>
    private static void UpsOpened()
    {
        _upsTab = 0;
        _upsAsk = null;
        _upsRange = 0;   // the session running, else the last one: the UPS works only while printing
        _upsNextLoad = _upsNextHist = 0;
    }

    private static void TapUps(int x, int y)
    {
        // The UPS's plug on / off, off asked twice - as on the plug's own card.
        var plug = UpsPlug;
        if (_confirm)
        {
            if (YesBtn.Contains(x, y)) { _confirm = false; if (plug is not null) Switch(plug, false); }
            else if (NoBtn.Contains(x, y)) { _confirm = false; _msg = ""; }
            _version++;
            return;
        }
        if (plug is not null && OnOffBtn.Contains(x, y))
        {
            if (plug.On == true) _confirm = true;
            else Switch(plug, true);
            _version++;
            return;
        }
        for (int i = 0; i < UpsTabs.Length; i++)
            if (UpsTab(i).Contains(x, y)) { _upsTab = i; _upsAsk = null; _version++; return; }
        switch (_upsTab)
        {
            case 0:
                for (int i = 0; i < UpsSeriesOrder.Length; i++)
                    if (UpsChip(i).Contains(x, y)) { _upsSeries = UpsSeriesOrder[i]; _version++; return; }
                for (int i = 0; i < UpsRangeNames.Length; i++)
                    if (UpsRangeBtn(i).Contains(x, y)) { _upsRange = i; _version++; return; }
                break;
            case 2: TapUpsSettings(x, y); break;
            case 3: TapUpsCommands(x, y); break;
        }
    }

    private static void DrawUps(Graphics g)
    {
        DrawHeader(g, UpsName, null);
        using var fTitle = new Font("Segoe UI", 24, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fTag = new Font("Segoe UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fBig = new Font("Segoe UI", 40, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fSmall = new Font("Segoe UI", 14, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fLab = new Font("Segoe UI", 15, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fVal = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fTab = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel);
        using var blue = new SolidBrush(Blue);
        using var gold = new SolidBrush(Gold);
        using var btn = new SolidBrush(Color.FromArgb(58, 63, 74));
        using var sel = new SolidBrush(Color.FromArgb(0, 110, 180));
        string st = UpsState;
        bool dead = UpsDead, work = UpsWorking;
        var now = UpsNow;
        var fl = UpsFlags;
        bool ob = work && fl.Contains("OB");
        // On the battery because the plug was switched off to put it to sleep, or for a battery test (the UPS's own at
        // turn-on, or from the panel): meant, gold - not an outage, red.
        bool testOb = ob && Str(now, "ob_rodzaj") == "test";
        bool meant = st is "usypianie" or "usypia" || testOb;
        Brush obBrush = meant ? gold : Brushes.OrangeRed;
        string err = Str(_ups, "blad") ?? "";

        // The header's tag, as a plug's says where its reading comes from.
        double? countdown = Dbl(now, "odliczanie_s");
        string tag = dead ? "skrypt ups.py nie działa" : st switch
        {
            "praca" or "usypianie" or "usypia" when countdown is double c => $"UPS wyłączy wyjście za {Dur(c)}",
            "praca" => testOb ? "test baterii – UPS chwilę na baterii" : ob ? "NA BATERII – odczyt co 5 s" : "odczyt na żywo (co 5 s)",
            "usypianie" => "gniazdko wyłączone – usypiam UPS",
            "usypia" => "UPS zasypia",
            "start" => err.Length > 0 ? NutText(err) : "szukam UPS-a…",
            _ => "wyłączony – nie odpytywany (0 W)",
        };
        bool tagBad = dead || (ob && !meant) || countdown is not null || (st == "start" && err.Length > 0);
        g.DrawString(tag, fTag, tagBad ? Brushes.IndianRed : meant ? gold : Brushes.Gray,
                     172 + g.MeasureString(UpsName, fTitle).Width + 6, 17);

        // ---- the left: the readings
        int ry = 118;
        using var fValSmall = new Font("Segoe UI", 13, FontStyle.Bold, GraphicsUnit.Pixel);
        void Row(string label, string? value, Brush? brush = null)
        {
            // A value too long for the column a size smaller (then cut with "…" if it still does not fit).
            string v = value ?? "–";
            var f = g.MeasureString(v, fVal).Width > 168 ? fValSmall : fVal;
            g.DrawString(label, fLab, Brushes.Gray, 14, ry);
            g.DrawString(v, f, brush ?? Brushes.LightGray, new RectangleF(86, ry + (f == fVal ? 0 : 1), 168, 22), Trim1);
            ry += 23;
        }
        using var verdict = VerdictBrush(Verdict);
        var last = Get(_ups, "ostatnia_sesja");
        if (work && now is { } n)
        {
            double? rt = Dbl(n, "czas_pracy_s");
            g.DrawString(rt is double t ? Dur(t) : "–", fBig, ob ? obBrush : Brushes.White, 10, 48);
            g.DrawString(ob ? "zostało pracy na baterii (wg UPS-a)" : "wytrzyma na baterii (wg UPS-a)", fSmall, Brushes.Gray, 14, 96);
            string? bat = string.Join(" · ", new[] { V1(Dbl(n, "ladunek"), "%", "0"), V1(Dbl(n, "vbat"), "V") }.Where(s => s is not null));
            Row("bateria", bat.Length > 0 ? bat : null, blue);
            Row("temp.", V1(Dbl(n, "temp_bat"), "°C", "0"));
            // The watts: this UPS gives only its load in %; the script's watts are that × its 980 W rating, marked "≈".
            string? watts = V1(Dbl(n, "w"), "W", "0");
            if (watts is not null && Get(n, "w_szac")?.ValueKind == JsonValueKind.True) watts = "≈ " + watts;
            string? load = string.Join(" · ", new[] { watts, V1(Dbl(n, "obc_proc"), "%", "0") }.Where(s => s is not null));
            Row("obciąż.", load.Length > 0 ? load : null, Brushes.White);
            // In a test the mains is there (only the UPS runs from its battery for a moment).
            string? net = ob && !testOb ? "brak – UPS na baterii"
                : string.Join(" · ", new[] { V1(Dbl(n, "vin"), "V"), V1(Dbl(n, "hz"), "Hz") }.Where(s => s is not null));
            Row("sieć", net is { Length: > 0 } ? net : null, ob && !testOb ? obBrush : null);
            string? outp = string.Join(" · ", new[] { V1(Dbl(n, "vout"), "V"), V1(Dbl(n, "hz_out"), "Hz") }.Where(s => s is not null));
            Row("wyjście", outp.Length > 0 ? outp : null);
            // This Smart-UPS (fw 601) does not report the output current: the script's estimate from the power, marked "≈".
            string? amps = V1(Dbl(n, "aout"), "A", "0.00");
            Row("prąd", amps is not null && Get(n, "aout_szac")?.ValueKind == JsonValueKind.True ? "≈ " + amps : amps);
            // The flags in words (na sieci, ładuje...), the important ones red.
            string[] order = { "OL", "OB", "LB", "RB", "OVER", "FSD", "TRIM", "BOOST", "CHRG", "CAL", "OFF", "BYPASS" };
            var fo = Get(n, "flagi");
            var words = fl.Where(f => !(f == "DISCHRG" && fl.Contains("OB")))
                          .OrderBy(f => Array.IndexOf(order, f) is int k and >= 0 ? k : 99)
                          .Select(f => f == "OFF" ? "wyjście wył." : Str(fo, f) ?? f).ToList();
            bool alarm = fl.Overlaps(new[] { "LB", "RB", "OVER", "FSD" }) || (ob && !meant);
            using var green = new SolidBrush(Green);
            // The output off (by a command): the printer has no power - gold, not the green of all well.
            Row("status", words.Count > 0 ? string.Join(" · ", words) : null, alarm ? Brushes.OrangeRed : ob || fl.Contains("OFF") ? gold : green);
            // The last move to the battery as the script saw it (test / plug / outage, with when); else what NUT says.
            var trans = Get(n, "przejscie");
            string? why = Str(trans, "powod") switch
            {
                "autotest po włączeniu" => "autotest",            // the column is narrow: the short word, with when
                "napięcie sieci poza zakresem" => "napięcie sieci",
                "zła częstotliwość sieci" => "częstotliwość sieci",
                "gniazdko wyłączone" => "gniazdko wył.",
                var w => w,
            };
            Row("przyczyna", why is null ? Reason(Str(n, "przyczyna")) : Dbl(trans, "t") is double wt ? $"{why} · {When(wt)}" : why);
            Row("ocena", VerdictLong, verdict);
        }
        else if (dead)
        {
            g.DrawString("–", fBig, Brushes.DimGray, 10, 48);
            g.DrawString("skrypt UPS-a (ups.py) nie działa", fSmall, Brushes.IndianRed, 14, 96);
            g.DrawString("Serwer uruchamia go sam w ciągu pół minuty. Bez niego panel nie widzi UPS-a, a UPS nie zaśnie " +
                         $"po wyłączeniu gniazdka „{UpsPlugLabel}”.", fSmall, Brushes.Gray, new RectangleF(14, 122, 236, 120));
        }
        else if (st == "start")
        {
            g.DrawString("łączę…", fBig, Brushes.White, 10, 48);
            double since = Dbl(_ups, "t") is double t0 && Dbl(Get(_ups, "sesja"), "start") is double s0 ? t0 - s0 : 0;
            g.DrawString($"szukam UPS-a od {Dur(since)}", fSmall, Brushes.Gray, 14, 96);
            g.DrawString(err.Length > 0 ? NutText(err) : "czekam na odpowiedź serwera NUT", fVal, err.Length > 0 ? Brushes.IndianRed : Brushes.LightGray,
                         new RectangleF(14, 118, 236, 44));
            ry = 166;
            var plug = Get(_ups, "gniazdko");
            Row("gniazdko", Str(plug, "stan") switch { "wl" => "włączone", "wyl" => "wyłączone", _ => Str(plug, "powod") ?? "nieznany" } +
                            (Dbl(plug, "w") is double pw ? $" · {Num(pw, "0")} W" : ""));
            Row("ocena", VerdictLong, verdict);
        }
        else
        {
            g.DrawString("wyłączony", fBig, Brushes.DimGray, 10, 48);
            double? od = Dbl(_ups, "wylaczony_od");
            g.DrawString(od is double o ? $"od {When(o)} ({Dur(NowS - o)})" : "nie jest odpytywany", fSmall, Brushes.Gray, 14, 96);
            if (last is not null)
            {
                Row("sesja", Dbl(last, "czas_s") is double cs ? Dur(cs) : null);
                Row("drukarka", V1(Dbl(last, "wh_wyjscie"), "Wh", "0"), blue);
                Row("gniazdko", V1(Dbl(last, "wh_wejscie"), "Wh", "0"), gold);
                Row("bateria", Dbl(last, "ladunek_koniec") is double lk ? $"{Num(lk, "0")} % na koniec" : null);
                Row("zaniki", Get(last, "zaniki") is { ValueKind: JsonValueKind.Array } z ? z.GetArrayLength().ToString(Inv) : "0");
                Row("test", TestText(Str(last, "test_wynik")));
            }
            else Row("sesje", "jeszcze żadnej");
            Row("ocena", VerdictLong, verdict);
        }

        // The UPS's plug: the UPS on for printing, off afterwards (the script then puts it to sleep).
        var plugRow = UpsPlug;
        if (plugRow is not null)
        {
            using var fBtn = new Font("Segoe UI", 19, FontStyle.Bold, GraphicsUnit.Pixel);
            if (_confirm)
            {
                using (var yb = new SolidBrush(Color.FromArgb(200, 40, 40))) FillBtn(g, yb, YesBtn);
                using (var nb = new SolidBrush(Color.FromArgb(70, 74, 82))) FillBtn(g, nb, NoBtn);
                g.DrawString("TAK, wyłącz", fBtn, Brushes.White, YesBtn, Center);
                g.DrawString("NIE", fBtn, Brushes.White, NoBtn, Center);
            }
            else
            {
                bool on = plugRow.On == true;
                using (var b = new SolidBrush(on ? Color.FromArgb(40, 150, 70) : Color.FromArgb(70, 74, 82))) FillBtn(g, b, OnOffBtn);
                g.DrawString(on ? "ZASILANIE — wyłącz" : "ZASILANIE — włącz", fBtn, Brushes.White, OnOffBtn, Center);
            }
        }
        if (_msg.Length > 0) g.DrawString(_msg, fSmall, MsgBrush(_msg), new RectangleF(14, 390, 240, 54));
        else if (plugRow is not null && !_confirm)
            g.DrawString($"gniazdko „{UpsPlugLabel}”: wyłączone usypia UPS (0 W), włączone go budzi", fSmall, Brushes.DimGray, new RectangleF(14, 390, 240, 54));

        // ---- the right: the tabs
        for (int i = 0; i < UpsTabs.Length; i++)
        {
            var r = UpsTab(i);
            FillBtn(g, i == _upsTab ? sel : btn, r);
            g.DrawString(UpsTabs[i], fTab, Brushes.White, r, Center);
        }
        switch (_upsTab)
        {
            case 0:
                for (int i = 0; i < UpsSeriesOrder.Length; i++)
                {
                    var r = UpsChip(i);
                    FillBtn(g, UpsSeriesOrder[i] == _upsSeries ? sel : btn, r);
                    g.DrawString(UpsSeriesNames[UpsSeriesOrder[i]], fVal, Brushes.White, r, Center);
                }
                DrawUpsChart(g, new Rectangle(262, 132, Proto.W - 270, 262));
                for (int i = 0; i < UpsRangeNames.Length; i++)
                {
                    var r = UpsRangeBtn(i);
                    FillBtn(g, i == _upsRange ? sel : btn, r);
                    g.DrawString(UpsRangeNames[i], fTab, Brushes.White, r, Center);
                }
                break;
            case 1: DrawUpsHistory(g); break;
            case 2: DrawUpsSettings(g); break;
            case 3: DrawUpsCommands(g); break;
        }
    }

    // ---------------------------------------------------------------- the charts

    /// <summary>A round scale over lo..hi in four steps (1, 2, 2.5, 5 x 10^n), at least minSpan wide.</summary>
    private static (double Lo, double Hi, double Step) NiceScale(double lo, double hi, double minSpan, bool zero)
    {
        if (zero) lo = Math.Min(0, lo);
        if (hi - lo < minSpan)
        {
            double c = (hi + lo) / 2;
            lo = zero ? 0 : c - minSpan / 2;
            hi = zero ? Math.Max(hi, minSpan) : c + minSpan / 2;
        }
        double[] fs = { 1, 2, 2.5, 5 };
        for (int e = -2; e <= 6; e++)
            foreach (var f in fs)
            {
                double step = f * Math.Pow(10, e), l = Math.Floor(lo / step + 1e-9) * step;
                if (l + 4 * step >= hi - 1e-9) return (l, l + 4 * step, step);
            }
        return (lo, hi, (hi - lo) / 4);
    }

    /// <summary>The chosen series over the chosen time, from the minutes of ups-historia.json.</summary>
    private static void DrawUpsChart(Graphics g, Rectangle r)
    {
        using var fT = new Font("Segoe UI", 14, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fS = new Font("Segoe UI", 11, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fStat = new Font("Segoe UI", 12, FontStyle.Regular, GraphicsUnit.Pixel);
        using (var bg = new SolidBrush(Color.FromArgb(22, 25, 31))) g.FillRectangle(bg, r);
        var plot = new Rectangle(r.X + 44, r.Y + 28, r.Width - 54, r.Height - 48);
        int series = _upsSeries, range = _upsRange;
        string name = series switch { 0 => "Napięcie sieci", 1 => "Moc", 2 => "Bateria", 3 => "Napięcie baterii", _ => "Temperatura baterii" };
        string unit = series switch { 0 => "V", 1 => "W", 2 => "%", 3 => "V", _ => "°C" };
        long now = NowS, from, to;
        string span;
        if (range == 0)
        {
            var cur = Get(_ups, "sesja");
            var s = cur ?? Get(_ups, "ostatnia_sesja");
            if (Dbl(s, "start") is not double st)
            {
                g.DrawString($"{name} — sesja", fT, Brushes.LightGray, r.X + 6, r.Y + 4);
                g.DrawString($"jeszcze nie było sesji – wykres pokaże się po włączeniu gniazdka „{UpsPlugLabel}”", fS, Brushes.DimGray,
                             plot.X + 6, plot.Y + plot.Height / 2 - 8);
                return;
            }
            from = (long)st;
            to = cur is null && Dbl(s, "koniec") is double k ? (long)k : now;
            if (to - from < 600) to = from + 600;
            span = cur is not null ? $"sesja od {When(from)}" : $"ostatnia sesja ({When(from)})";
        }
        else
        {
            long len = range switch { 1 => 86400, 2 => 7 * 86400, _ => 30 * 86400 };
            from = now - len;
            to = now;
            span = UpsRangeNames[range];
        }
        g.DrawString($"{name} — {span}", fT, Brushes.LightGray, r.X + 6, r.Y + 4);
        var vis = _upsHist.Where(m => m.T >= from - 60 && m.T <= to).OrderBy(m => m.T).ToList();
        Func<UpsMin, double?> val = series switch { 0 => m => m.Vin, 1 => m => m.W, 2 => m => m.Ld, 3 => m => m.Vb, _ => m => m.Tb };
        var vals = vis.Select(val).OfType<double>().ToList();
        string F(double v) => Num(v, series is 3 ? "0.0" : "0");
        string stats = vals.Count == 0 ? "" : series == 1
            ? $"drukarka śr. {F(vals.Average())} W" + (vis.Select(m => m.Pw).OfType<double>().ToList() is { Count: > 0 } pws ? $" · z gniazdka śr. {F(pws.Average())} W" : "")
            : $"min {F(vals.Min())} · śr. {F(vals.Average())} · max {F(vals.Max())} {unit}";
        var sw = g.MeasureString(stats, fStat).Width;
        g.DrawString(stats, fStat, Brushes.Gray, r.Right - sw - 6, r.Y + 6);

        // The scale: the battery 0-100 %, the power from 0, the rest round about what there is.
        var all = new List<double>(vals);
        if (series == 0) { all.AddRange(vis.Select(m => m.Vmin).OfType<double>()); all.AddRange(vis.Select(m => m.Vmax).OfType<double>()); }
        if (series == 1) all.AddRange(vis.Select(m => m.Pw).OfType<double>());
        var (lo, hi, step) = series == 2 ? (0.0, 100.0, 25.0)
            : all.Count == 0 ? NiceScale(series == 0 ? 225 : series == 3 ? 26 : 20, series == 0 ? 235 : series == 3 ? 28 : 30, 4, series == 1)
            : NiceScale(all.Min(), all.Max() * (series == 1 ? 1.1 : 1), series switch { 0 => 10, 1 => 10, 3 => 1, _ => 4 }, series == 1);
        using var grid = new Pen(Color.FromArgb(45, 50, 60));
        for (int i = 0; i <= 4; i++)
        {
            int y = plot.Bottom - plot.Height * i / 4;
            g.DrawLine(grid, plot.Left, y, plot.Right, y);
            g.DrawString(Num(lo + step * i, step < 1 ? "0.0" : "0"), fS, Brushes.Gray, r.X + 2, y - 7);
        }
        // Times along the bottom: the session's in quarters, 24 h every 6 h, the days every day / 5 days.
        var ticks = new List<(long T, string Label)>();
        string Local(long t, string f) => DateTimeOffset.FromUnixTimeSeconds(t).ToLocalTime().ToString(f, Inv);
        if (range == 0) for (int i = 0; i <= 4; i++) { long t = from + (to - from) * i / 4; ticks.Add((t, Local(t, "HH:mm"))); }
        else if (range == 1) for (int h = 24; h >= 0; h -= 6) ticks.Add((now - h * 3600L, h == 0 ? "teraz" : Local(now - h * 3600L, "HH:mm")));
        else for (int d = range == 2 ? 7 : 30; d >= 0; d -= range == 2 ? 1 : 5) ticks.Add((now - d * 86400L, d == 0 ? "teraz" : Local(now - d * 86400L, "dd.MM")));
        float X(long t) => plot.Left + (float)(plot.Width * (t - from) / (double)(to - from));
        float Y(double v) => plot.Bottom - (float)(plot.Height * Math.Clamp((v - lo) / (hi - lo), -0.02, 1.02));
        foreach (var (t, lab) in ticks)
        {
            float x = X(t);
            g.DrawLine(grid, x, plot.Top, x, plot.Bottom);
            g.DrawString(lab, fS, Brushes.Gray, Math.Clamp(x - 14, plot.Left - 10, plot.Right - 30), plot.Bottom + 2);
        }
        if (vals.Count < 2)
        {
            g.DrawString("brak odczytów w tym czasie – UPS pracuje tylko podczas druku", fS, Brushes.DimGray, plot.X + 6, plot.Y + plot.Height / 2 - 8);
            return;
        }
        // The minutes to pixel columns (30 days are many minutes): a mean per column; a gap of over 5 min is not drawn across.
        List<List<(float X, double V, double Lo, double Hi)>> Runs(Func<UpsMin, double?> get, Func<UpsMin, double?>? lowOf = null, Func<UpsMin, double?>? highOf = null)
        {
            var runs = new List<List<(float, double, double, double)>>();
            List<(float, double, double, double)>? run = null;
            int col = int.MinValue;
            double sum = 0, mn = double.MaxValue, mx = double.MinValue;
            int cnt = 0;
            long prevT = long.MinValue;
            void Flush()
            {
                if (cnt > 0 && run is not null) run.Add((col, sum / cnt, mn, mx));
                sum = 0; cnt = 0; mn = double.MaxValue; mx = double.MinValue;
            }
            foreach (var m in vis)
            {
                if (get(m) is not double v) continue;
                if (run is null || m.T - prevT > 300) { Flush(); run = new(); runs.Add(run); col = int.MinValue; }
                int c = (int)X(m.T);
                if (c != col) { Flush(); col = c; }
                sum += v; cnt++;
                mn = Math.Min(mn, lowOf?.Invoke(m) ?? v);
                mx = Math.Max(mx, highOf?.Invoke(m) ?? v);
                prevT = m.T;
            }
            Flush();
            return runs;
        }
        if (series == 0)
            using (var band = new SolidBrush(Color.FromArgb(45, 120, 200, 255)))
                foreach (var run in Runs(val, m => m.Vmin, m => m.Vmax).Where(q => q.Count >= 2))
                    g.FillPolygon(band, run.Select(p => new PointF(p.X, Y(p.Hi)))
                                           .Concat(Enumerable.Reverse(run).Select(p => new PointF(p.X, Y(p.Lo)))).ToArray());
        using var pen = new Pen(series == 4 ? Gold : Blue, 1.6f);
        using var fill = new SolidBrush(Color.FromArgb(50, 120, 200, 255));
        foreach (var run in Runs(val))
        {
            var pts = run.Select(p => new PointF(p.X, Y(p.V))).ToArray();
            if (pts.Length == 1) { g.FillRectangle(series == 4 ? Brushes.Gold : Brushes.LightSkyBlue, pts[0].X - 1, pts[0].Y - 1, 3, 3); continue; }
            if (series == 1)
                g.FillPolygon(fill, pts.Concat(new[] { new PointF(pts[^1].X, plot.Bottom), new PointF(pts[0].X, plot.Bottom) }).ToArray());
            g.DrawLines(pen, pts);
        }
        if (series == 1)
        {
            // What the plug draws for it on the same scale: the UPS's own losses are the gap.
            using var gp = new Pen(Gold, 1.4f);
            foreach (var run in Runs(m => m.Pw))
            {
                var pts = run.Select(p => new PointF(p.X, Y(p.V))).ToArray();
                if (pts.Length >= 2) g.DrawLines(gp, pts);
            }
            using var gold = new SolidBrush(Gold);
            using var blue = new SolidBrush(Blue);
            g.DrawString("drukarka", fS, blue, plot.Left + 6, plot.Top + 2);
            g.DrawString("z gniazdka (z UPS-em)", fS, gold, plot.Left + 66, plot.Top + 2);
        }
    }

    // ---------------------------------------------------------------- the history

    private static void DrawUpsHistory(Graphics g)
    {
        using var fT = new Font("Segoe UI", 14, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fRow = new Font("Segoe UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fSmall = new Font("Segoe UI", 12, FontStyle.Regular, GraphicsUnit.Pixel);
        using var bg = new SolidBrush(Color.FromArgb(22, 25, 31));
        using var blue = new SolidBrush(Blue);
        using var gold = new SolidBrush(Gold);
        const int X0 = 262, W0 = Proto.W - 270;

        // Totals of every session so far (the script keeps up to 500).
        var stat = new Rectangle(X0, 96, W0, 58);
        g.FillRectangle(bg, stat);
        int n = 0, outages = 0;
        double secs = 0, whOut = 0, whIn = 0;
        var sess = _upsSess is { ValueKind: JsonValueKind.Array } sa ? sa.EnumerateArray().ToList() : new List<JsonElement>();
        foreach (var s in sess)
        {
            n++;
            secs += Dbl(s, "czas_s") ?? 0;
            whOut += Dbl(s, "wh_wyjscie") ?? 0;
            whIn += Dbl(s, "wh_wejscie") ?? 0;
            if (Get(s, "zaniki") is { ValueKind: JsonValueKind.Array } z) outages += z.GetArrayLength();
        }
        if (n == 0)
            g.DrawString("Jeszcze żadnej sesji druku – podsumowania pojawią się po pierwszym wyłączeniu UPS-a.", fRow, Brushes.Gray,
                         new RectangleF(X0 + 6, stat.Y + 6, W0 - 12, 46));
        else
        {
            double loss = Math.Max(0, whIn - whOut) / 1000;
            g.DrawString($"Sesje druku: {n} · razem {Dur(secs)} · drukarka {Kwh(whOut / 1000)} kWh · z gniazdka {Kwh(whIn / 1000)} kWh",
                         fRow, Brushes.LightGray, new RectangleF(X0 + 6, stat.Y + 6, W0 - 12, 20), Trim1);
            string pct = whIn > 0 ? $" ({Num(loss * 1000 / whIn * 100, "0")} %)" : "";
            g.DrawString($"Straty samego UPS-a: {Kwh(loss)} kWh{pct} · {Zl(loss)} · zaniki prądu: {outages}", fRow, gold,
                         new RectangleF(X0 + 6, stat.Y + 30, W0 - 12, 20), Trim1);
        }

        // The battery's assessment and why.
        var oc = new Rectangle(X0, 160, W0, 76);
        g.FillRectangle(bg, oc);
        using (var vb = VerdictBrush(Verdict)) g.DrawString($"Ocena baterii: {VerdictLong}", fT, vb, X0 + 6, oc.Y + 4);
        var why = Get(Get(_ups, "ocena"), "powody") is { ValueKind: JsonValueKind.Array } pa ? pa.EnumerateArray().Select(p => p.GetString() ?? "").ToList() : new();
        for (int i = 0; i < Math.Min(3, why.Count); i++)
            g.DrawString("• " + why[i], fSmall, Brushes.Gray, new RectangleF(X0 + 6, oc.Y + 24 + i * 16, W0 - 12, 16), Trim1);

        // The last sessions, the newest first.
        var sb = new Rectangle(X0, 242, W0, 96);
        g.FillRectangle(bg, sb);
        g.DrawString("Ostatnie sesje", fT, Brushes.LightGray, X0 + 6, sb.Y + 3);
        int ry = sb.Y + 23;
        foreach (var s in Enumerable.Reverse(sess).Take(4))
        {
            g.DrawString(When(Dbl(s, "start") ?? 0), fSmall, Brushes.LightGray, new RectangleF(X0 + 6, ry, 104, 18), Trim1);
            g.DrawString(Dbl(s, "czas_s") is double cs ? Dur(cs) : "–", fSmall, Brushes.White, new RectangleF(X0 + 112, ry, 84, 18), Trim1);
            g.DrawString(V1(Dbl(s, "wh_wyjscie"), "Wh", "0") ?? "–", fSmall, blue, new RectangleF(X0 + 198, ry, 66, 18), Trim1);
            g.DrawString(Dbl(s, "ladunek_min") is double lm ? $"bat. min {Num(lm, "0")} %" : "", fSmall, Brushes.LightGray, new RectangleF(X0 + 266, ry, 96, 18), Trim1);
            g.DrawString(Str(s, "koniec_powod") ?? "", fSmall, Brushes.Gray, new RectangleF(X0 + 364, ry, W0 - 370, 18), Trim1);
            ry += 18;
        }
        if (n == 0) g.DrawString("–", fSmall, Brushes.DimGray, X0 + 6, ry);

        // The last events, the newest first: outages and errors red, commands and settings blue.
        var eb = new Rectangle(X0, 344, W0, 96);
        g.FillRectangle(bg, eb);
        g.DrawString("Zdarzenia", fT, Brushes.LightGray, X0 + 6, eb.Y + 3);
        ry = eb.Y + 23;
        var evs = _upsEvents is { ValueKind: JsonValueKind.Array } ea ? ea.EnumerateArray().ToList() : new List<JsonElement>();
        foreach (var e in Enumerable.Reverse(evs).Take(4))
        {
            string kind = Str(e, "rodzaj") ?? "";
            Brush b = kind is "blad" or "alarm" or "zanik" ? Brushes.IndianRed : kind is "polecenie" or "ustawienie" or "test" ? blue : Brushes.LightGray;
            g.DrawString(When(Dbl(e, "t") ?? 0), fSmall, Brushes.Gray, new RectangleF(X0 + 6, ry, 92, 18), Trim1);
            g.DrawString(Str(e, "tekst") ?? "", fSmall, b, new RectangleF(X0 + 100, ry, W0 - 106, 18), Trim1);
            ry += 18;
        }
        if (evs.Count == 0) g.DrawString("–", fSmall, Brushes.DimGray, X0 + 6, ry);
    }

    // ---------------------------------------------------------------- the settings

    // A setting tapped shows at once, until the state says so (or for 20 s); - / + go to the UPS once the taps stop.
    private static readonly Dictionary<string, (string Value, long Until)> _upsPending = new();
    private static int _upsStepSeq;
    private const string OptMute = "opcja:wycisz_przy_usypianiu";

    /// <summary>A setting's value in the state: the UPS's (string, as NUT gives it), or the script's option ("1" / "0").</summary>
    private static string? UpsSettingOfState(string key) => key == OptMute
        ? Str(Get(_ups, "opcje"), "wycisz_przy_usypianiu")
        : Str(Get(Get(_ups, "ustawienia"), key), "wartosc");

    private static string? UpsSetting(string key)
    {
        lock (_upsPending)
            if (_upsPending.TryGetValue(key, out var p))
            {
                if (Environment.TickCount64 < p.Until) return p.Value;
                _upsPending.Remove(key);
            }
        return UpsSettingOfState(key);
    }

    private static void UpsHold(string key, string value)
    {
        lock (_upsPending) _upsPending[key] = (value, Environment.TickCount64 + 20_000);
        _version++;
    }

    private sealed record UpsSet(string Label, string Key, (string Text, string Value)[]? Choices = null, double Step = 0, string Unit = "");

    private static readonly UpsSet[] UpsSets =
    {
        new("Czułość na zakłócenia sieci", "input.sensitivity", Choices: Array.Empty<(string, string)>()),   // values from the UPS (LIST ENUM)
        new("Alarm dźwiękowy", "ups.beeper.status", Choices: new[] { ("wł.", "enabled"), ("wył.", "disabled"), ("wycisz", "muted") }),
        new("Wyciszaj alarm przy usypianiu", OptMute, Choices: new[] { ("tak", "1"), ("nie", "0") }),
        new("Niska bateria: zostało czasu", "battery.runtime.low", Step: 30, Unit: "s"),
        new("Niska bateria: poziom", "battery.charge.low", Step: 5, Unit: "%"),
        new("Ostrzeżenie: poziom baterii", "battery.charge.warning", Step: 5, Unit: "%"),
    };
    private static int UpsSetY(int i) => 98 + i * 50;
    private const int SetCtlX = 474, SetCtlW = Proto.W - 8 - SetCtlX;

    private static Rectangle UpsChoiceBtn(int i, int k, int n)
    {
        int w = (SetCtlW - (n - 1) * 6) / n;
        return new Rectangle(SetCtlX + k * (w + 6), UpsSetY(i), w, 44);
    }
    private static Rectangle UpsMinusBtn(int i) => new(SetCtlX, UpsSetY(i), 60, 44);
    private static Rectangle UpsPlusBtn(int i) => new(Proto.W - 8 - 60, UpsSetY(i), 60, 44);

    /// <summary>The sensitivity's values: what the UPS allows (LIST ENUM), low to high; else the usual three.</summary>
    private static (string Text, string Value)[] Sensitivities()
    {
        var allowed = Get(Get(Get(_ups, "ustawienia"), "input.sensitivity"), "dozwolone") is { ValueKind: JsonValueKind.Array } a
            ? a.EnumerateArray().Select(v => v.GetString() ?? "").Where(v => v.Length > 0).ToList()
            : new List<string> { "low", "medium", "high" };
        int Rank(string v) => v.ToLowerInvariant() switch { "low" => 0, "medium" or "normal" => 1, "high" => 2, _ => 3 };
        string Word(string v) => v.ToLowerInvariant() switch { "low" => "niska", "medium" or "normal" => "średnia", "high" => "wysoka", _ => v };
        return allowed.OrderBy(Rank).Select(v => (Word(v), v)).ToArray();
    }

    /// <summary>Whether the UPS reports the setting, and lets it be changed (LIST RW), and its range (LIST RANGE).</summary>
    private static (bool Known, bool Writable, double Lo, double Hi) UpsSetMeta(UpsSet s)
    {
        if (s.Key == OptMute) return (true, true, 0, 1);
        var u = Get(Get(_ups, "ustawienia"), s.Key);
        if (u is null) return (false, false, 0, 0);
        // The beeper goes through its commands (beeper.*), the rest through SET VAR where LIST RW allows it.
        var cmds = UpsCommands();
        bool writable = s.Key == "ups.beeper.status" ? cmds.Count == 0 || cmds.Any(c => c.StartsWith("beeper."))
                                                     : Get(u, "zapis") is { ValueKind: JsonValueKind.True };
        double lo = 0, hi = s.Unit == "%" ? 100 : 3600;
        if (Get(u, "zakres") is { ValueKind: JsonValueKind.Array } z && z.GetArrayLength() == 2
            && z[0].ValueKind == JsonValueKind.Number && z[1].ValueKind == JsonValueKind.Number)
        {
            lo = z[0].GetDouble();
            hi = z[1].GetDouble();
        }
        return (true, writable, lo, hi);
    }

    private static string UpsSetText(UpsSet s, string? v)
    {
        if (v is null || !double.TryParse(v, NumberStyles.Float, Inv, out var d)) return v ?? "–";
        return s.Unit == "s" ? Dur(d) : Num(d, "0") + " " + s.Unit;
    }

    private static void DrawUpsSettings(Graphics g)
    {
        using var fLab = new Font("Segoe UI", 15, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fBtn = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fVal = new Font("Segoe UI", 20, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fSmall = new Font("Segoe UI", 14, FontStyle.Regular, GraphicsUnit.Pixel);
        using var btn = new SolidBrush(Color.FromArgb(58, 63, 74));
        using var sel = new SolidBrush(Color.FromArgb(0, 110, 180));
        using var dis = new SolidBrush(Color.FromArgb(36, 39, 46));
        using var selDis = new SolidBrush(Color.FromArgb(30, 62, 88));
        bool work = UpsWorking, dead = UpsDead;
        for (int i = 0; i < UpsSets.Length; i++)
        {
            var s = UpsSets[i];
            int y = UpsSetY(i);
            var (known, writable, lo, hi) = UpsSetMeta(s);
            // The script's own option works with the UPS off too; the UPS's settings only while it answers.
            bool can = known && writable && (s.Key == OptMute ? !dead : work);
            g.DrawString(s.Label, fLab, known ? Brushes.LightGray : Brushes.DimGray, new RectangleF(268, y, SetCtlX - 274, 44), MidLeft);
            if (!known)
            {
                g.DrawString(dead ? "–" : "UPS tego nie podaje", fSmall, Brushes.DimGray, new RectangleF(SetCtlX, y, SetCtlW, 44), MidLeft);
                continue;
            }
            string? v = UpsSetting(s.Key);
            if (s.Choices is not null)
            {
                var ch = s.Key == "input.sensitivity" ? Sensitivities() : s.Choices;
                for (int k = 0; k < ch.Length; k++)
                {
                    var r = UpsChoiceBtn(i, k, ch.Length);
                    bool on = string.Equals(v, ch[k].Value, StringComparison.OrdinalIgnoreCase)
                              || (s.Key == "input.sensitivity" && v is "normal" or "medium" && ch[k].Value is "normal" or "medium");
                    FillBtn(g, on ? (can ? sel : selDis) : (can ? btn : dis), r, can);
                    g.DrawString(ch[k].Text, fBtn, can ? Brushes.White : Brushes.Gray, r, Center);
                }
                continue;
            }
            var mi = UpsMinusBtn(i);
            var pl = UpsPlusBtn(i);
            double? d = double.TryParse(v, NumberStyles.Float, Inv, out var dv) ? dv : null;
            FillBtn(g, can ? btn : dis, mi, can);
            FillBtn(g, can ? btn : dis, pl, can);
            g.DrawString("−", fVal, can && d > lo ? Brushes.White : Brushes.DimGray, mi, Center);
            g.DrawString("+", fVal, can && d < hi ? Brushes.White : Brushes.DimGray, pl, Center);
            g.DrawString(UpsSetText(s, v), fVal, can ? Brushes.White : Brushes.Gray, new RectangleF(mi.Right, y, pl.X - mi.Right, 44), Center);
            if (!writable && work)
                g.DrawString("tylko odczyt", fSmall, Brushes.DimGray, new RectangleF(268, y + 28, SetCtlX - 274, 18), Trim1);
        }
        string note = dead ? "Skrypt ups.py nie działa – ustawienia pokażą się, gdy ruszy."
                    : work ? "Zapisują się w samym UPS-ie. „Wyciszaj przy usypianiu”: bez piszczenia, gdy po wyłączeniu gniazdka UPS przechodzi na baterię."
                    : "UPS wyłączony – widać ostatnie znane wartości; zmienić je można, gdy UPS pracuje.";
        g.DrawString(note, fSmall, Brushes.Gray, new RectangleF(268, 400, Proto.W - 276, 44));
    }

    private static void TapUpsSettings(int x, int y)
    {
        bool work = UpsWorking, dead = UpsDead;
        for (int i = 0; i < UpsSets.Length; i++)
        {
            var s = UpsSets[i];
            var (known, writable, lo, hi) = UpsSetMeta(s);
            bool can = known && writable && (s.Key == OptMute ? !dead : work);
            if (!can || y < UpsSetY(i) || y >= UpsSetY(i) + 44) continue;
            string? v = UpsSetting(s.Key);
            if (s.Choices is not null)
            {
                var ch = s.Key == "input.sensitivity" ? Sensitivities() : s.Choices;
                for (int k = 0; k < ch.Length; k++)
                {
                    if (!UpsChoiceBtn(i, k, ch.Length).Contains(x, y)) continue;
                    string value = ch[k].Value;
                    if (s.Key == OptMute) { UpsHold(s.Key, value); UpsSend($"wycisz_usypianie {value}", "wyciszanie przy usypianiu", s.Key); }
                    else if (s.Key == "ups.beeper.status")
                    {
                        // The beeper through its commands: enable / disable (older UPS: on / off), mute = the alarm sounding now.
                        var cmds = UpsCommands();
                        string cmd = value switch
                        {
                            "enabled" => cmds.Contains("beeper.enable") || cmds.Count == 0 ? "beeper.enable" : "beeper.on",
                            "disabled" => cmds.Contains("beeper.disable") || cmds.Count == 0 ? "beeper.disable" : "beeper.off",
                            _ => "beeper.mute",
                        };
                        UpsHold(s.Key, value);
                        UpsSend($"polecenie {cmd}", ch[k].Text == "wycisz" ? "wyciszam alarm" : $"alarm {ch[k].Text}", s.Key);
                    }
                    else if (!string.Equals(v, value, StringComparison.OrdinalIgnoreCase))
                    {
                        UpsHold(s.Key, value);
                        UpsSend($"ustaw {s.Key} {value}", $"czułość: {ch[k].Text}", s.Key);
                    }
                    return;
                }
                return;
            }
            bool plus = UpsPlusBtn(i).Contains(x, y);
            if (!plus && !UpsMinusBtn(i).Contains(x, y)) return;
            if (!double.TryParse(v, NumberStyles.Float, Inv, out var now)) return;
            double next = Math.Clamp(now + (plus ? s.Step : -s.Step), lo, hi);
            if (next == now) return;
            // At once on the card; to the UPS once the taps stop (one command for 120 -> 240 s, not four).
            string text = Num(next, "0").Replace(',', '.');
            UpsHold(s.Key, text);
            int seq = Interlocked.Increment(ref _upsStepSeq);
            string key = s.Key, label = $"{s.Label.ToLowerInvariant()}: {UpsSetText(s, text)}";
            _ = Task.Run(async () =>
            {
                await Task.Delay(800);
                if (seq == Volatile.Read(ref _upsStepSeq)) UpsSend($"ustaw {key} {text}", label, key);
            });
            return;
        }
    }

    // ---------------------------------------------------------------- the commands

    private sealed record UpsCmd(string Cmd, string Label, int Row, string? Ask = null);

    private static readonly string[] UpsCmdRows = { "Testy", "Drukarka (wyjście UPS-a)", "UPS" };
    private static readonly UpsCmd[] UpsCmds =
    {
        new("test.battery.start.quick", "Test baterii", 0),
        new("test.battery.start.deep", "Test głęboki", 0,
            "Głęboki test rozładowuje baterię prawie do końca (kalibracja czasu pracy); drukarka przez ten czas jest na baterii. Uruchomić?"),
        new("test.battery.stop", "Przerwij test", 0),
        new("test.panel.start", "Test diod i brzęczyka", 0),
        new("load.on", "Włącz drukarkę", 1),
        new("load.off", "Wyłącz drukarkę", 1, "Wyłączyć drukarkę (wyjście UPS-a)? Trwający wydruk przepadnie."),
        new("shutdown.reboot", "Restart drukarki", 1, "Restart drukarki: UPS wyłączy wyjście i po chwili je włączy. Trwający wydruk przepadnie. Zrobić?"),
        new("shutdown.return", "Uśpij teraz", 2),
        new("shutdown.stop", "Odwołaj wyłączenie", 2),
        new("shutdown.stayoff", "Wyłącz UPS na stałe", 2,
            "Wyłączyć UPS na stałe? Drukarka straci prąd, a UPS włączysz potem tylko guzikiem na nim (gniazdko go nie obudzi)."),
    };
    private static string? _upsAsk;          // a risky command waiting for "TAK"
    private static long _upsAskUntil;
    private static readonly Rectangle UpsAskYes = new(268, 386, 250, 48), UpsAskNo = new(530, 386, Proto.W - 8 - 530 - 6, 48);

    private static Rectangle UpsCmdBtn(UpsCmd c)
    {
        var inRow = UpsCmds.Where(q => q.Row == c.Row).ToList();
        int n = inRow.Count, k = inRow.IndexOf(c);
        int w = (Proto.W - 270 - (n - 1) * 6) / n;
        return new Rectangle(262 + k * (w + 6), 96 + c.Row * 76 + 20, w, 48);
    }

    private static List<string> UpsCommands() =>
        Get(Get(_ups, "katalog"), "polecenia") is { ValueKind: JsonValueKind.Object } o ? o.EnumerateObject().Select(p => p.Name).ToList() : new();

    /// <summary>A command can go now: the UPS answers and has it; tests only on the mains; "uśpij teraz" only while it is being put to sleep.</summary>
    private static bool UpsCmdOk(UpsCmd c)
    {
        if (!UpsWorking) return false;
        var cmds = UpsCommands();
        if (cmds.Count > 0 && !cmds.Contains(c.Cmd)) return false;
        var fl = UpsFlags;
        if (c.Cmd is "test.battery.start.quick" or "test.battery.start.deep" or "test.panel.start" && fl.Contains("OB")) return false;
        if (c.Cmd == "shutdown.return") return UpsState == "usypianie" && fl.Contains("OB");
        return true;
    }

    private static void DrawUpsCommands(Graphics g)
    {
        using var fRow = new Font("Segoe UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fBtn = new Font("Segoe UI", 16, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fSmall = new Font("Segoe UI", 14, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fAsk = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
        using var btn = new SolidBrush(Color.FromArgb(58, 63, 74));
        using var risky = new SolidBrush(Color.FromArgb(120, 44, 44));
        using var dis = new SolidBrush(Color.FromArgb(36, 39, 46));
        using var bg = new SolidBrush(Color.FromArgb(22, 25, 31));
        string? ask = _upsAsk;
        for (int r = 0; r < UpsCmdRows.Length; r++)
            g.DrawString(UpsCmdRows[r], fRow, Brushes.Gray, 266, 96 + r * 76);
        foreach (var c in UpsCmds)
        {
            var b = UpsCmdBtn(c);
            bool ok = UpsCmdOk(c) && ask is null;
            FillBtn(g, !ok ? dis : c.Ask is not null ? risky : btn, b, ok);
            if (ask == c.Cmd) using (var edge = new Pen(Color.FromArgb(230, 80, 80), 3f)) g.DrawRectangle(edge, b.X + 1, b.Y + 1, b.Width - 3, b.Height - 3);
            g.DrawString(c.Label, fBtn, ok || ask == c.Cmd ? Brushes.White : Brushes.Gray, new RectangleF(b.X + 4, b.Y, b.Width - 8, b.Height), Center);
        }
        var box = new Rectangle(262, 328, Proto.W - 270, 112);
        g.FillRectangle(bg, box);
        if (ask is not null && UpsCmds.FirstOrDefault(c => c.Cmd == ask) is { } q)
        {
            g.DrawString(q.Ask, fAsk, Brushes.White, new RectangleF(box.X + 6, box.Y + 6, box.Width - 12, 52));
            using (var yb = new SolidBrush(Color.FromArgb(200, 40, 40))) FillBtn(g, yb, UpsAskYes);
            using (var nb = new SolidBrush(Color.FromArgb(70, 74, 82))) FillBtn(g, nb, UpsAskNo);
            using var fBig = new Font("Segoe UI", 19, FontStyle.Bold, GraphicsUnit.Pixel);
            g.DrawString("TAK, " + q.Label.ToLowerInvariant(), fBig, Brushes.White, UpsAskYes, Center);
            g.DrawString("NIE", fBig, Brushes.White, UpsAskNo, Center);
            return;
        }
        var lines = new List<(string, Brush)>();
        if (UpsDead) lines.Add(("Skrypt ups.py nie działa – polecenia nie dojdą do UPS-a.", Brushes.IndianRed));
        else if (!UpsWorking) lines.Add(($"UPS wyłączony – polecenia działają, gdy gniazdko „{UpsPlugLabel}” jest włączone i UPS odpowiada.", Brushes.Gray));
        else
        {
            var now = UpsNow;
            // With its time (12.12: the UPS forgets its result after a few minutes; ups.py keeps the last one, test_t).
            string testWhen = Dbl(now, "test_t") is double tt && !(Str(now, "test") ?? "").Contains("progress", StringComparison.OrdinalIgnoreCase)
                ? " · " + When(tt) : "";
            lines.Add(($"Ostatni test baterii: {TestText(Str(now, "test"))}{testWhen}", Brushes.LightGray));
            if (Dbl(now, "odliczanie_s") is double c) lines.Add(($"UPS wyłączy wyjście za {Dur(c)} – „Odwołaj wyłączenie” zatrzyma to.", Brushes.IndianRed));
            if (UpsState == "usypianie") lines.Add(("Gniazdko wyłączone: UPS zaśnie sam po pomiarze; „Uśpij teraz” – bez czekania.", Brushes.LightGray));
            lines.Add(("Czerwone przyciski pytają jeszcze raz – jak wyłączanie gniazdek. Testy tylko przy zasilaniu z sieci.", Brushes.Gray));
        }
        int ly = box.Y + 8;
        foreach (var (t, b) in lines)
        {
            var size = g.MeasureString(t, fSmall, box.Width - 12);
            g.DrawString(t, fSmall, b, new RectangleF(box.X + 6, ly, box.Width - 12, size.Height + 2));
            ly += (int)size.Height + 4;
        }
    }

    private static void TapUpsCommands(int x, int y)
    {
        if (_upsAsk is { } ask)
        {
            if (UpsAskYes.Contains(x, y) && UpsCmds.FirstOrDefault(c => c.Cmd == ask) is { } q)
            {
                _upsAsk = null;
                if (UpsCmdOk(q)) UpsSend($"polecenie {q.Cmd}", q.Label.ToLowerInvariant());
            }
            else if (UpsAskNo.Contains(x, y)) _upsAsk = null;
            _version++;
            return;
        }
        foreach (var c in UpsCmds)
        {
            if (!UpsCmdBtn(c).Contains(x, y) || !UpsCmdOk(c)) continue;
            if (c.Ask is not null)
            {
                _upsAsk = c.Cmd;
                _upsAskUntil = Environment.TickCount64 + 30_000;   // unanswered for 30 s: as if "NIE"
                _msg = "";
            }
            else UpsSend($"polecenie {c.Cmd}", c.Label.ToLowerInvariant());
            _version++;
            return;
        }
    }

    /// <summary>
    /// A command to ups.py (it does it in its loop, through NUT with the admin's login): 'polecenie X', 'ustaw X Y',
    /// 'wycisz_usypianie 0|1'. It answers 'ok ...' or 'blad ...'; a setting tapped goes back to the UPS's if it failed.
    /// </summary>
    private static void UpsSend(string cmd, string what, string? pendingKey = null)
    {
        _msg = what + "…";
        _version++;
        Console.WriteLine($"\n  [ups] {cmd} (z panelu)");
        _ = Task.Run(async () =>
        {
            string answer;
            try
            {
                using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                byte[] b = Encoding.UTF8.GetBytes(cmd);
                await u.SendAsync(b, b.Length, new IPEndPoint(IPAddress.Loopback, UpsPort));
                var t = u.ReceiveAsync();
                answer = await Task.WhenAny(t, Task.Delay(25_000)) == t ? Encoding.UTF8.GetString(t.Result.Buffer) : "blad skrypt UPS-a nie odpowiada";
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or AggregateException) { answer = "blad skrypt UPS-a nie działa"; }
            bool ok = answer.StartsWith("ok");
            int sp = answer.IndexOf(' ');
            string text = sp > 0 ? answer[(sp + 1)..] : "";
            if (!ok && pendingKey is not null) lock (_upsPending) _upsPending.Remove(pendingKey);
            _msg = ok ? $"zrobione: {what}" : $"nie udało się: {(text.Length > 0 ? text : answer)}";
            _upsNextLoad = 0;
            _version++;
        });
    }
}
