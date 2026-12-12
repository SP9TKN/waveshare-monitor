using System.Drawing;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CydMonitor;

/// <summary>
/// The 3D printer on the power screen (12.12.2026): the Prusa MK3S+ on the router's USB, driven by prusa-wifi on the
/// router (tuya.txt: prusa_adres - it takes PrusaSlicer's files, copies them to the printer's card and prints them
/// from there, or over USB). A tile "Prusa — wydruk" right of the printer's plug (tuya.txt: prusa_gniazdko) (user: "chcę mieć podgląd w
/// zakładce elektrycznej na drukarkę"): the print's progress, time left, the temperatures. Its card laid out like the
/// UPS's: the readings on the left, on the right four tabs - the print (and the copy to the card), the card's files (a
/// tap prints one, asked first), the controls (pause / resume / cancel, heating, homing) and the printer's console.
/// Read only while the power screen (or the settings) shows: every 3 s, every 1.5 s with the card open.
/// </summary>
internal static partial class PowerScreen
{
    public const string PrusaId = "prusa-wifi";
    private const string PrusaName = "Prusa — wydruk";
    /// <summary>prusa-wifi's address: tuya.txt "prusa_adres", e.g. http://192.168.1.1:8080 (LocalSettings; 12.12: kept out
    /// of the public code). Missing: nothing is asked, the tile says so.</summary>
    private static string PrusaUrl => (LocalSettings.Get("prusa_adres") ?? "").Trim().TrimEnd('/');
    private const string NoPrusaUrl = "brak prusa_adres w tuya.txt";
    /// <summary>The printer's Tuya plug: tuya.txt "prusa_gniazdko = its name in the app, or its id" (LocalSettings).</summary>
    private static string? PrusaPlugKey => LocalSettings.Get("prusa_gniazdko");
    private static readonly HttpClient PrusaHttp = new() { Timeout = TimeSpan.FromSeconds(5) };

    private static bool IsPrusa(Plug p) => p.Id == PrusaId;
    private static Plug PrusaEntry() => new(PrusaId, PrusaName, true, "prusa", null, null, null, null, null, 0, 0);
    private static Plug? PrusaPlug => PrusaPlugKey is not { } k ? null
        : _all.FirstOrDefault(p => p.Id == k) ?? _all.FirstOrDefault(p => p.Name == k && IsMeter(p));
    /// <summary>The printer plug's name as the app names it (the web page's section title, PrusaWeb).</summary>
    public static string PrusaPlugLabel => PrusaPlug?.Name ?? "Drukarka 3D";

    // ---------------------------------------------------------------- the router's answers

    /// <summary>One answer of /api/stan: the printer's state, the files kept on the router, the console (when asked).</summary>
    private sealed record PrusaSnap(JsonElement Stan, JsonElement? Files, string[] Cons);
    private static volatile PrusaSnap? _prs;
    private static string _prSig = "";
    private static long _prOkAt, _prNext;
    private static int _prBusy;
    private static volatile string _prErr = "";
    private static bool _prDeadShown;
    // Fields that change with every answer without anything to show: left out when comparing.
    private static readonly Regex PrusaVolatile = new("\"(teraz|temp_czas|zajeta_czas|wolny_ram)\":\\d+", RegexOptions.Compiled);

    /// <summary>The router has not answered for 15 s (or not at all yet).</summary>
    private static bool PrusaDead => _prOkAt == 0 || Environment.TickCount64 - Volatile.Read(ref _prOkAt) > 15_000;
    private static JsonElement? PrSt => _prs?.Stan;
    private static string PrPol => Str(PrSt, "polaczenie") ?? "";
    private static JsonElement? PrDruk => Get(PrSt, "druk");
    private static JsonElement? PrZapis => Get(PrSt, "zapis");
    private static string PrDrukStan => Str(PrDruk, "stan") ?? "";
    /// <summary>A print runs (or is paused, or being cancelled) - from the card it goes on even without the connection.</summary>
    private static bool PrActive => PrDrukStan is "drukuje" or "pauza" or "anulowanie";
    private static bool PrCopying => Str(PrZapis, "stan") == "zapis";
    /// <summary>The router answers and the printer answers it.</summary>
    private static bool PrReady => !PrusaDead && PrPol == "gotowa";
    private static bool PrTempOk => PrReady && (Dbl(PrSt, "teraz") ?? 0) - (Dbl(PrSt, "temp_czas") ?? 0) < 15;

    /// <summary>With the plugs' state (Load): the router asked again when it is time, in the background.</summary>
    private static void LoadPrusa()
    {
        long now = Environment.TickCount64;
        bool dead = PrusaDead;
        if (dead != _prDeadShown) { _prDeadShown = dead; _version++; }
        if (_prAsk is not null && now > _prAskUntil) { _prAsk = null; _version++; }
        if (now < Volatile.Read(ref _prNext)) return;
        bool open = _sel == PrusaId;
        Volatile.Write(ref _prNext, now + (open ? 1500 : 3000));
        if (Interlocked.Exchange(ref _prBusy, 1) == 1) return;
        bool cons = open && _prTab == PrTabKonsola;
        // The temperatures' history (prusa-wifi 1.1, /api/historia): only what is new, every 10 s - at once with the charts open.
        bool hist = now >= _prHistNext || (open && _prTab == PrTabWykresy && now >= _prHistNext - 8_000);
        _ = Task.Run(async () =>
        {
            try
            {
                if (PrusaUrl.Length == 0) throw new InvalidOperationException(NoPrusaUrl);
                string raw = await PrusaHttp.GetStringAsync($"{PrusaUrl}/api/stan?konsola={(cons ? 1 : 0)}");
                Volatile.Write(ref _prOkAt, Environment.TickCount64);
                _prErr = "";
                string sig = PrusaVolatile.Replace(raw, "");
                if (sig != _prSig)
                {
                    using var doc = JsonDocument.Parse(raw);
                    var root = doc.RootElement;
                    var st = root.GetProperty("stan").Clone();
                    JsonElement? files = root.TryGetProperty("pliki", out var f) && f.ValueKind == JsonValueKind.Array ? f.Clone() : null;
                    string[] lines = root.TryGetProperty("konsola", out var k) && k.ValueKind == JsonValueKind.Array
                        ? k.EnumerateArray().Select(e => e.GetString() ?? "").ToArray()
                        : cons ? Array.Empty<string>() : _prs?.Cons ?? Array.Empty<string>();
                    if (cons) PrConsKeep(_prs?.Cons ?? Array.Empty<string>(), lines);
                    _prs = new PrusaSnap(st, files, lines);
                    _prSig = sig;
                    _version++;
                }
                if (hist) await LoadPrusaHistory();
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                _prErr = e is TaskCanceledException ? "router nie odpowiada" : e.Message;
            }
            finally { Volatile.Write(ref _prBusy, 0); }
        });
    }

    // ---- the temperatures' history (for the charts): samples every 5 s from prusa-wifi, the last 24 h kept here
    private readonly record struct PrSample(long T, float D, float DC, float S, float SC);
    private static volatile PrSample[] _prHist = Array.Empty<PrSample>();
    private static long _prHistNext;
    private static volatile int _prHistState;   // 0 not asked yet, 1 the router keeps it, -1 an older prusa-wifi without it

    private static async Task LoadPrusaHistory()
    {
        _prHistNext = Environment.TickCount64 + 10_000;
        var have = _prHist;
        long od = have.Length > 0 ? have[^1].T : 0;
        using var r = await PrusaHttp.GetAsync($"{PrusaUrl}/api/historia?od={od}");
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            if (_prHistState != -1) { _prHistState = -1; _version++; }
            _prHistNext = Environment.TickCount64 + 60_000;
            return;
        }
        r.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        var add = new List<PrSample>();
        if (doc.RootElement.TryGetProperty("probki", out var pr) && pr.ValueKind == JsonValueKind.Array)
            foreach (var p in pr.EnumerateArray())
                if (p.GetArrayLength() >= 5)
                    add.Add(new PrSample(p[0].GetInt64(), (float)p[1].GetDouble(), (float)p[2].GetDouble(), (float)p[3].GetDouble(), (float)p[4].GetDouble()));
        bool first = _prHistState != 1;
        _prHistState = 1;
        if (add.Count == 0 && !first) return;   // nothing new
        long cut = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 86_400;
        _prHist = have.Where(s => s.T >= cut).Concat(add.Where(s => s.T > od)).ToArray();
        _version++;
    }

    /// <summary>
    /// What the card's and the web page's buttons do, by name: prusa-wifi's actions (POST /api/akcja) and the G-code of the
    /// presets (POST /api/gcode). It answers {"ok": true} or {"blad": "..."}; null = no such button.
    /// </summary>
    private static (string Path, object Body)? PrusaRequest(string key, string? plik) => key switch
    {
        "pauza" or "wznow" or "anuluj" or "polacz" or "rozlacz" or "sd-lista" => ("/api/akcja", new { akcja = key }),
        "sd-drukuj" or "sd-usun" when plik is { Length: > 0 and <= 64 } && plik.All(c => c > ' ' && c < 127 && !"'\"\\<>`&;*".Contains(c)) =>
            ("/api/akcja", new { akcja = key, plik }),
        _ when PrHeat(key) is { } h => ("/api/gcode", new { gcode = $"M104 S{h.Nozzle}\nM140 S{h.Bed}" }),
        "zimno" => ("/api/gcode", new { gcode = "M104 S0\nM140 S0" }),
        "g28" => ("/api/gcode", new { gcode = "G28 W" }),           // all axes, without the bed's mesh (as PrusaSlicer's start)
        "m84" => ("/api/gcode", new { gcode = "M84" }),
        _ => null,
    };

    /// <summary>A button's action sent to prusa-wifi; what it answered (the panel's card and the web page, PrusaWeb).</summary>
    public static async Task<(bool Ok, string Text)> PrusaRun(string key, string? plik, string from)
    {
        if (PrusaRequest(key, plik) is not { } q) return (false, "nieznane polecenie");
        if (PrusaUrl.Length == 0) return (false, NoPrusaUrl);
        string json = JsonSerializer.Serialize(q.Body);
        Console.WriteLine($"\n  [prusa] {q.Path} {json} ({from})");
        try
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var r = await PrusaHttp.PostAsync(PrusaUrl + q.Path, content);
            string raw = await r.Content.ReadAsStringAsync();
            Volatile.Write(ref _prNext, 0);
            _prHistNext = 0;
            if (r.IsSuccessStatusCode) return (true, "");
            string text = "";
            try
            {
                using var d = JsonDocument.Parse(raw);
                text = Str(d.RootElement, "blad") ?? "";
            }
            catch (JsonException) { }
            return (false, text.Length > 0 ? text : $"HTTP {(int)r.StatusCode}");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return (false, "router nie odpowiada"); }
    }

    /// <summary>A button tapped on the card: "…" under its left side until prusa-wifi answers, then what it did.</summary>
    private static void PrusaSend(string key, string what, string? plik = null)
    {
        _msg = what + "…";
        _version++;
        _ = Task.Run(async () =>
        {
            var (ok, text) = await PrusaRun(key, plik, "z panelu");
            _msg = ok ? $"zrobione: {what}" : $"nie udało się: {text}";
            _version++;
        });
    }

    /// <summary>prusa-wifi's answer to a GET, as it is (the web page's /api/prusa/stan and /api/prusa/historia, PrusaWeb).</summary>
    public static async Task<(int Code, byte[] Body)> PrusaGet(string pathAndQuery)
    {
        if (PrusaUrl.Length == 0) return (502, Encoding.UTF8.GetBytes($"{{\"blad\":\"{NoPrusaUrl}\"}}"));
        try
        {
            using var r = await PrusaHttp.GetAsync(PrusaUrl + pathAndQuery);
            return ((int)r.StatusCode, await r.Content.ReadAsByteArrayAsync());
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return (502, Encoding.UTF8.GetBytes("{\"blad\":\"router nie odpowiada\"}"));
        }
    }

    /// <summary>The printer's plug (tuya.txt: prusa_gniazdko): its power now and its last 24 h (a mean per minute), for the web page's chart.</summary>
    public static string PrusaPowerJson()
    {
        var p = PrusaPlug;
        var h = p is not null && _hist.TryGetValue(p.Id, out var l) ? l : new List<(long Min, double W)>();
        var sb = new StringBuilder("{\"w\":");
        sb.Append(p?.W is double w ? w.ToString("0.0", Inv) : "null").Append(",\"online\":").Append(p?.Online == false ? "false" : "true").Append(",\"minuty\":[");
        for (int i = 0; i < h.Count; i++)
            sb.Append(i > 0 ? "," : "").Append('[').Append(h[i].Min).Append(',').Append(h[i].W.ToString("0.0", Inv)).Append(']');
        return sb.Append("]}").ToString();
    }

    // ---------------------------------------------------------------- words

    private static string Pliki(int n) => n == 1 ? "1 plik"
        : n % 10 is >= 2 and <= 4 && n % 100 is not (>= 12 and <= 14) ? $"{n} pliki" : $"{n} plików";

    private static string Size(double b) => b < 1024 * 1024 ? Num(Math.Max(1, Math.Round(b / 1024)), "0") + " kB" : Num(b / (1024 * 1024), "0.0") + " MB";

    private static string Temp(double t) => Num(Math.Round(t), "0");

    /// <summary>"180/215°" while heating to a target, "215°" once there (within 2°), "24°" with the heater off.</summary>
    private static string TempPair(double now, double target) => target > 0 && Math.Abs(now - target) > 2 ? $"{Temp(now)}/{Temp(target)}°" : $"{Temp(now)}°";

    private static double PrTemp(string k) => Dbl(Get(PrSt, "temp"), k) ?? 0;

    private static string DrukWord(string stan) => stan switch
    {
        "drukuje" => "drukuje",
        "pauza" => "pauza",
        "anulowanie" => "anulowanie…",
        "zakonczony" => "zakończony",
        "anulowany" => "anulowany",
        "blad" => "błąd",
        _ => stan,
    };

    private static string Zrodlo(JsonElement? d) => Str(d, "zrodlo") == "sd" ? "z karty" : "przez USB";

    /// <summary>
    /// The minutes left and when the print ends (user 12.12: "szacunek ile zostało druku w minutach i o której się
    /// skończy"): the printer's own (M73 - PrusaSlicer's estimate in the file), else from the progress so far (Est: shown
    /// with "≈", after 2 min and 1 %); null when not known yet.
    /// </summary>
    private static (double Min, bool Est)? LeftMin(JsonElement? d)
    {
        if (Dbl(d, "pozostalo_min") is double m && m >= 0) return (m, false);
        double pct = Dbl(d, "procent") ?? 0, s = Dbl(d, "czas_s") ?? 0;
        return pct >= 1 && pct < 100 && s >= 120 ? (s / 60 * (100 - pct) / pct, true) : null;
    }

    /// <summary>"58 min", "≈ 140 min" - in minutes, as asked.</summary>
    private static string LeftText((double Min, bool Est) l) => (l.Est ? "≈ " : "") + Num(Math.Round(l.Min), "0") + " min";

    /// <summary>"14:43", "jutro 03:10", "14.12 09:00" ("ok. " before an estimate's).</summary>
    private static string EndText((double Min, bool Est) l)
    {
        var t = DateTime.Now.AddMinutes(l.Min);
        string hm = t.ToString("HH:mm", Inv);
        return (l.Est ? "ok. " : "") + (t.Date == DateTime.Today ? hm : t.Date == DateTime.Today.AddDays(1) ? "jutro " + hm : t.ToString("dd.MM", Inv) + " " + hm);
    }

    /// <summary>
    /// A file's name as shown (user 12.12: ".gco? daj .gcode. i najlepiej pełną nazwę pliku"): the card's long name as the
    /// printer gives it - its firmware keeps only 52 characters of it, so a longer one comes cut, shown "…" before
    /// ".gcode"; an 8.3 name with ".gcode" for its ".GCO". A name from PrusaSlicer (prusa-wifi's index) is whole already.
    /// </summary>
    private static string NiceName(string n)
    {
        if (n.Length == 0 || n.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".bgcode", StringComparison.OrdinalIgnoreCase)) return n;
        bool cut = n.Length >= 52;
        foreach (var e in new[] { ".gcod", ".gco", ".gc", ".g", "." })
            if (n.EndsWith(e, StringComparison.OrdinalIgnoreCase)) { n = n[..^e.Length]; break; }
        return n.TrimEnd() + (cut ? "…" : "") + ".gcode";
    }

    /// <summary>The print's file by its card's name when the card knows it (a print started on the printer: its 8.3 name).</summary>
    private static string PrintName(JsonElement? d)
    {
        string p = Str(d, "plik") ?? "";
        string n = p.TrimStart('/');
        if (SdFiles().FirstOrDefault(f => f.Name.Equals(n, StringComparison.OrdinalIgnoreCase)) is { } f) return f.Title;
        return Str(d, "zrodlo") == "sd" && Regex.IsMatch(n, @"^[^.\s]{1,8}\.[A-Za-z]{1,3}$") ? NiceName(n) : p;
    }

    /// <summary>A file's name that breaks into lines after "_" and "-" (a zero-width space there), not inside a word.</summary>
    private static string Breakable(string n) => n.Replace("_", "_\u200B").Replace("-", "-\u200B");

    /// <summary>A name in a box, as many lines as it takes (up to what fits), smaller before it is cut.</summary>
    private static void WrapName(Graphics g, string text, Brush b, RectangleF area, bool bold, params int[] sizes)
    {
        text = Breakable(text);
        using var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter };
        for (int i = 0; i < sizes.Length; i++)
        {
            using var f = new Font("Segoe UI", sizes[i], bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
            if (i < sizes.Length - 1 && g.MeasureString(text, f, (int)area.Width).Height > area.Height + 1) continue;
            g.DrawString(text, f, b, area, sf);
            return;
        }
    }

    /// <summary>When a finished print ended: its start plus how long it ran.</summary>
    private static string? Ended(JsonElement? d) =>
        Dbl(d, "start") is double s && s > 0 ? When(s + (Dbl(d, "czas_s") ?? 0)) : null;

    /// <summary>A print or a copy finished, whichever was later (the tile and the card show the last one).</summary>
    private static (JsonElement? Druk, JsonElement? Zapis) PrLast()
    {
        var d = PrDruk;
        var z = PrZapis;
        if (d is null || z is null) return (d, z);
        return (Dbl(z, "start") ?? 0) > (Dbl(d, "start") ?? 0) ? (null, z) : (d, null);
    }

    private static string ZapisWord(string? stan) => stan switch
    {
        "gotowe" => "skopiowany na kartę",
        "blad" => "kopia nieudana",
        "przerwany" => "kopia przerwana",
        _ => stan ?? "",
    };

    private static int SdCount => Get(PrSt, "sd_pliki") is { ValueKind: JsonValueKind.Array } a ? a.GetArrayLength() : 0;

    private static void BigFit(Graphics g, string text, Brush b, float x, float y, float w, int px)
    {
        for (; px > 18; px -= 2)
        {
            using var f = new Font("Segoe UI", px, FontStyle.Bold, GraphicsUnit.Pixel);
            if (g.MeasureString(text, f).Width <= w) { g.DrawString(text, f, b, x, y + (40 - px) / 4f); return; }
        }
        using var fs = new Font("Segoe UI", px, FontStyle.Bold, GraphicsUnit.Pixel);
        g.DrawString(text, fs, b, new RectangleF(x, y, w, px + 8), Trim1);
    }

    /// <summary>A progress bar: the done part filled, its percent in the middle when there is room.</summary>
    private static readonly Color BarBlue = Color.FromArgb(0, 110, 180), BarGold = Color.FromArgb(150, 120, 30), BarGreen = Color.FromArgb(40, 150, 70);

    private static void PrBar(Graphics g, Rectangle r, double pct, Brush fill, Font? f, string? label = null)
    {
        using var bg = new SolidBrush(Color.FromArgb(20, 23, 29));
        g.FillRectangle(bg, r);
        int w = (int)Math.Round(r.Width * Math.Clamp(pct / 100, 0, 1));
        if (w > 0) g.FillRectangle(fill, r.X, r.Y, w, r.Height);
        if (f is not null) g.DrawString(label ?? Num(Math.Floor(pct * 10) / 10, "0.0") + " %", f, Brushes.White, r, Center);
    }

    /// <summary>
    /// A button's fill: lit blue while a finger holds it and a moment after (user 12.12: "jak klikam na buttony to ma na
    /// chwilę zapalać się button na niebiesko") - PressLight, the same for every card; can = false (a dead button) never lights.
    /// </summary>
    private static void PrBtn(Graphics g, Brush b, Rectangle r, bool can = true) => FillBtn(g, b, r, can);

    // ---------------------------------------------------------------- the tile

    private static void PrusaTileBody(Graphics g, Rectangle r)
    {
        using var fMid = new Font("Segoe UI", 15, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fSmall = new Font("Segoe UI", 12, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fLine = new Font("Segoe UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        using var blue = new SolidBrush(Blue);
        using var gold = new SolidBrush(Gold);
        using var green = new SolidBrush(Green);
        using var grey = new SolidBrush(Color.FromArgb(90, 94, 102));
        using var card = new SolidBrush(Color.FromArgb(26, 29, 36));
        int x = r.X, y = r.Y, tw = r.Width, th = r.Height;
        var snap = _prs;
        bool dead = PrusaDead, ready = PrReady, active = PrActive, copying = PrCopying;
        string pol = PrPol;
        var d = PrDruk;
        var z = PrZapis;
        // The dot green while the printer answers; gold for a print from the card going on without the connection.
        g.FillEllipse(card, x + 6, y + 9, 14, 14);
        g.FillEllipse(ready ? green : active && !dead ? gold : grey, x + 8, y + 11, 10, 10);
        var mid = new RectangleF(x + 10, y + 74, tw - 20, 20);
        var l1 = new RectangleF(x + 10, y + th - 44, tw - 16, 18);
        // The file's name under the bar, whole (2 lines at 13 px, 3 at 11 px), above the last line.
        var nameArea = new RectangleF(x + 10, y + 120, tw - 16, th - 26 - 120);
        void Name(string n, Brush b) => WrapName(g, n, b, nameArea, false, 13, 12, 11);
        var l2 = new RectangleF(x + 10, y + th - 24, tw - 16, 18);
        float bigW = tw - 16;

        void Tag(string t, Brush b)
        {
            var size = g.MeasureString(t, fSmall);
            g.DrawString(t, fSmall, b, x + tw - size.Width - 6, y + 46);
            bigW = tw - 16 - size.Width - 8;
        }

        string temps()
        {
            string full = $"dysza {TempPair(PrTemp("dysza"), PrTemp("dysza_cel"))} · stół {TempPair(PrTemp("stol"), PrTemp("stol_cel"))}";
            return g.MeasureString(full, fMid).Width <= mid.Width ? full : $"{TempPair(PrTemp("dysza"), PrTemp("dysza_cel"))} · {TempPair(PrTemp("stol"), PrTemp("stol_cel"))}";
        }

        // The print's percent bar, always there (user 12.12: "dodaj procentowy pasek stanu wydruku").
        using var fBar = new Font("Segoe UI", 13, FontStyle.Bold, GraphicsUnit.Pixel);
        var barR = new Rectangle(x + 10, y + 98, tw - 20, 18);
        using var barBlue = new SolidBrush(BarBlue);
        using var barGold = new SolidBrush(BarGold);
        using var barGreen = new SolidBrush(BarGreen);
        using var barGrey = new SolidBrush(Color.FromArgb(70, 74, 82));
        string PctText(double p) => Num(Math.Floor(p), "0") + " %";
        if (snap is null || dead)
        {
            PrBar(g, barR, 0, barGrey, fBar, "–");
            Tag(snap is null && _prErr.Length == 0 ? "" : "brak odpowiedzi", Brushes.IndianRed);
            BigFit(g, "–", Brushes.DimGray, x + 8, y + 30, bigW, 30);
            g.DrawString(snap is null && _prErr.Length == 0 ? "czekam na router…" : "router nie odpowiada", fMid,
                         snap is null && _prErr.Length == 0 ? Brushes.Gray : Brushes.IndianRed, mid, Trim1);
            g.DrawString("prusa-wifi na Netgearze", fLine, Brushes.DimGray, l1, Trim1);
            return;
        }
        if (active)
        {
            string stan = PrDrukStan;
            bool paused = stan == "pauza";
            if (!ready) Tag("bez połączenia", gold);
            else if (paused) Tag(Get(d, "pauza_drukarki")?.ValueKind == JsonValueKind.True ? "czeka na panel" : "PAUZA", gold);
            else if (stan == "anulowanie") Tag("anulowanie…", gold);
            else Tag(Zrodlo(d), Brushes.Gray);
            double pct = Dbl(d, "procent") ?? 0;
            BigFit(g, $"{Num(Math.Floor(pct), "0")} %", paused ? gold : Brushes.White, x + 8, y + 30, bigW, 30);
            if (PrTempOk) g.DrawString(temps(), fMid, Brushes.LightGray, mid, Trim1);
            else g.DrawString(ready ? "czekam na temperatury" : "druk z karty trwa dalej", fMid, ready ? Brushes.Gray : gold, mid, Trim1);
            PrBar(g, barR, pct, paused ? barGold : barBlue, fBar, PctText(pct));
            Name(PrintName(d), blue);
            // "zostało 58 min · koniec 14:43", shorter when the tile is narrow
            string left = $"trwa {DurShort(Dbl(d, "czas_s") ?? 0)}";
            if (LeftMin(d) is { } lm)
            {
                string m = LeftText(lm), e = EndText(lm);
                left = new[] { $"zostało {m} · koniec {e}", $"{m} · koniec {e}", $"{m} · do {e}" }
                    .FirstOrDefault(t => g.MeasureString(t, fLine).Width <= l2.Width) ?? $"{m} · {e}";
            }
            g.DrawString(left, fLine, gold, l2, Trim1);
            return;
        }
        if (copying)
        {
            Tag("kopiuję na kartę", Brushes.Gray);
            double pct = Dbl(z, "procent") ?? 0;
            BigFit(g, $"{Num(Math.Floor(pct), "0")} %", Brushes.White, x + 8, y + 30, bigW, 30);
            string speed = Dbl(z, "kb_na_s") is double kb && kb > 0 ? $"{Num(kb, "0.0")} kB/s" : "zaczynam…";
            string left = Dbl(z, "pozostalo_s") is double ps && ps > 0 ? $" · zostało {DurShort(ps)}" : "";
            g.DrawString(speed + left, fMid, Brushes.LightGray, mid, Trim1);
            PrBar(g, barR, pct, barBlue, fBar, "kopia " + PctText(pct));
            Name(Str(z, "plik") ?? "", blue);
            g.DrawString(Get(z, "drukuj_po")?.ValueKind == JsonValueKind.True ? "potem drukuje z karty" : "tylko kopia na kartę", fLine, gold, l2, Trim1);
            return;
        }
        // Idle, or not connected: what the printer is, then the last print or copy.
        (string big, Brush bb, string midText, Brush mb) = pol switch
        {
            "gotowa" => ("gotowa", Brushes.White, PrTempOk ? temps() : "czekam na temperatury", PrTempOk ? Brushes.LightGray : Brushes.Gray),
            "czeka" => ("wyłączona?", Brushes.DimGray, "nie odpowiada", Brushes.Gray),
            "rozlaczona" => ("rozłączona", Brushes.DimGray, "połącz na karcie kafelka", Brushes.Gray),
            "brak" => ("brak USB", Brushes.DimGray, "niewpięta w router", Brushes.IndianRed),
            _ => ("–", Brushes.DimGray, pol, Brushes.Gray),
        };
        BigFit(g, big, bb, x + 8, y + 30, bigW, 30);
        g.DrawString(midText, fMid, mb, mid, Trim1);
        var (ld, lz) = PrLast();
        string oczekuje = Str(PrSt, "oczekuje") ?? "";
        if (ld is { } last)
        {
            string stan = Str(last, "stan") ?? "";
            double pct = stan == "zakonczony" ? 100 : Dbl(last, "procent") ?? 0;
            PrBar(g, barR, pct, stan == "zakonczony" ? barGreen : barGrey, fBar, PctText(pct));
            Name(PrintName(last), pol == "gotowa" ? blue : Brushes.Gray);
            string when = Ended(last) is { } e ? " " + e : "";
            g.DrawString(stan == "blad" ? "błąd: " + (Str(last, "komunikat") ?? "") : $"{DrukWord(stan)}{when} · {DurShort(Dbl(last, "czas_s") ?? 0)}",
                         fLine, stan == "blad" ? Brushes.OrangeRed : gold, l2, Trim1);
            return;
        }
        PrBar(g, barR, 0, barGrey, fBar, "0 %");
        if (lz is { } lastCopy)
        {
            Name(Str(lastCopy, "plik") ?? "", pol == "gotowa" ? blue : Brushes.Gray);
            string stan = Str(lastCopy, "stan") ?? "";
            g.DrawString(ZapisWord(stan) + (stan == "gotowe" && Str(lastCopy, "sd_nazwa") is { Length: > 0 } sn ? $" ({NiceName(sn)})" : ""), fLine,
                         stan == "blad" ? Brushes.OrangeRed : gold, l2, Trim1);
            return;
        }
        if (pol == "gotowa")
            g.DrawString(Get(PrSt, "sd_karta")?.ValueKind == JsonValueKind.True ? "karta: " + Pliki(SdCount) : "karta: brak listy", fLine, blue, l1, Trim1);
        g.DrawString(oczekuje.Length > 0 ? "czeka: " + oczekuje : "Wyślij i drukuj: " + (Str(PrSt, "drukuj_z") == "usb" ? "przez USB" : "przez kartę"),
                     fLine, oczekuje.Length > 0 ? gold : Brushes.Gray, l2, Trim1);
    }

    // ---------------------------------------------------------------- the card

    // The tabs' order (12.12, user: "wydruk, sterowanie, karta, wykresy, konsola tak ułóż buttony").
    private static readonly string[] PrTabs = { "Wydruk", "Sterowanie", "Karta SD", "Wykresy", "Konsola" };
    private const int PrTabWydruk = 0, PrTabSter = 1, PrTabSd = 2, PrTabWykresy = 3, PrTabKonsola = 4;
    private static Rectangle PrTab(int i) => new(262 + i * 107, 50, 101, 38);
    private static volatile int _prTab;
    private static int _prRange;
    private static readonly string[] PrRangeNames = { "sesja", "wydruk", "24 h" };
    private static Rectangle PrRangeBtn(int i) => new(262 + i * 178, 400, 172, 40);
    private static volatile string? _prAsk;          // waiting for "TAK": "anuluj", "sd:<name>" (print it), "del:<name>" (delete it)
    private static long _prAskUntil;
    // The card's list (12.12, user: "odśwież listę, strony usuń – dzięki temu będzie więcej miejsca i dodaj pasek
    // przesuwania po boku"): the rows fill the tab down to its bottom and scroll - a finger up or down on them, or on
    // the bar at the side - like the SUMA card's list (PowerScreen.ViewScroll sends the Prusa card here). The button
    // "Odśwież listę" is gone: the list is read again each time the tab opens.
    private const int PrSdRowH = 40, PrSdBarRoom = 20;
    private static int _prSdScroll;
    private static long _prSdRead;
    /// <summary>The line under the list (a print or a copy going on: no new print from the card till it ends).</summary>
    private static bool PrSdHint => PrReady && (PrActive || PrCopying) && SdFiles().Count > 0;
    /// <summary>Where the list shows: down to the tab's bottom, over the line when there is one, over the question's box.</summary>
    private static Rectangle PrSdView =>
        new(262, 96, Proto.W - 270, (_prAsk is not null ? PrAskBox.Y - 4 : PrSdHint ? 416 : 440) - 96);
    private static int PrSdContentH(int n) => Math.Max(0, n * PrSdRowH - 3);
    private static int PrSdMaxScroll(int n) => Math.Max(0, PrSdContentH(n) - PrSdView.Height);
    /// <summary>The rows' right edge: narrower by the bar's room when the list scrolls.</summary>
    private static int PrSdRight(int n) => PrSdView.Right - (PrSdMaxScroll(n) > 0 ? PrSdBarRoom : 0);
    private static bool PrSdScrolls => _prTab == PrTabSd && PrReady && PrSdMaxScroll(SdFiles().Count) > 0;
    private static int PrSdScroll
    {
        get => _prSdScroll;
        set
        {
            int v = Math.Clamp(value, 0, PrSdMaxScroll(SdFiles().Count));
            if (v != _prSdScroll) { _prSdScroll = v; _version++; }
        }
    }
    /// <summary>The list's height against what shows of it: a finger on the bar moves it this much faster.</summary>
    private static double PrSdScrollRatio => PrSdContentH(SdFiles().Count) / (double)Math.Max(1, PrSdView.Height);
    private static bool PrSdOnBar(int x, int y)
    {
        var v = PrSdView;
        return PrSdScrolls && x >= v.Right - PrSdBarRoom - 6 && x < v.Right + 8 && y >= v.Y && y < v.Bottom;
    }
    private static bool PrSdInView(int x, int y) => _prTab == PrTabSd && PrSdView.Contains(x, y);

    /// <summary>The list's row under the finger (its file's place in SdFiles), -1 beside the rows or on the bar.</summary>
    private static int PrSdRowAt(int x, int y, int count)
    {
        var v = PrSdView;
        if (!v.Contains(x, y) || x >= PrSdRight(count)) return -1;
        int off = y - v.Y + _prSdScroll, k = off / PrSdRowH;
        return k >= count || off % PrSdRowH >= PrSdRowH - 3 ? -1 : k;
    }

    /// <summary>The asked row stays in sight above the question's box.</summary>
    private static void PrSdKeepAbove(int k)
    {
        int bottom = (k + 1) * PrSdRowH - 3, viewH = PrSdView.Height;
        if (bottom - _prSdScroll > viewH) _prSdScroll = bottom - viewH;
    }

    // Deleting from the card (12.12, user: "dodaj kasowanie z karty sd, jak długo przytrzyma się plik"): a finger held
    // still on a file of the list for PrHoldMs asks "Usunąć z karty?" at once, while it still holds it (the frame loop
    // calls Want, as the scanner's red line); the finger lifted after that is no tap. Only with the printer idle, as a
    // print from the card: M30 closes the card's open file first, so a delete during a print from the card would end it.
    private const long PrHoldMs = 800;
    private static volatile int _prHoldX = -1, _prHoldY;
    private static long _prHoldT0;

    /// <summary>A finger went down on the Power screen (DeviceSession): a hold may begin on the Prusa card's list.</summary>
    public static void HoldDown(int x, int y)
    {
        _prHoldX = -1;
        if (_sel != PrusaId || _prTab != PrTabSd || _prAsk is not null || PrSdOnBar(x, y)) return;
        if (PrSdRowAt(x, y, SdFiles().Count) < 0) return;
        Interlocked.Exchange(ref _prHoldT0, Environment.TickCount64);
        _prHoldY = y;
        _prHoldX = x;
    }

    /// <summary>The finger moved (DeviceSession): moved off its place it scrolls the list, no hold.</summary>
    public static void HoldMove(int x, int y)
    {
        int x0 = _prHoldX;
        if (x0 >= 0 && (Math.Abs(x - x0) > 12 || Math.Abs(y - _prHoldY) > 12)) _prHoldX = -1;
    }

    /// <summary>The finger lifted (DeviceSession): a hold not yet long enough is no hold.</summary>
    public static void HoldUp() => _prHoldX = -1;

    /// <summary>Every frame on the Power screen (DeviceSession): a hold long enough asks to delete the file under it.</summary>
    public static void Want()
    {
        int x = _prHoldX;
        if (x < 0 || Environment.TickCount64 - Interlocked.Read(ref _prHoldT0) < PrHoldMs) return;
        int y = _prHoldY;
        _prHoldX = -1;
        PressLight.Cancel();
        if (_sel != PrusaId || _prTab != PrTabSd || _prAsk is not null) return;
        var files = SdFiles();
        int k = PrSdRowAt(x, y, files.Count);
        if (k < 0) return;
        if (!(PrReady && !PrActive && !PrCopying))
            _msg = "usuwanie z karty po końcu wydruku albo kopiowania";
        else
        {
            PrAskSet("del:" + files[k].Name);
            PrSdKeepAbove(k);
        }
        _version++;
    }

    // The console scrolls (12.12, user: "dziennik zdarzeń na karcie prusa wydruk mógłby się przesuwać?", "dodaj belkę"):
    // a finger up or down on the lines, or on the bar at the side, as the card's list. It shows the newest lines at the
    // bottom; moved up it stays on the same lines while new ones come (kept as the distance from the bottom).
    private const int PrConsLineH = 16, PrConsBarRoom = 20;
    private static readonly Rectangle PrConsView = new(262, 96, Proto.W - 270, 344);
    private static int _prConsBack;   // px from the bottom: 0 = the newest lines in sight
    private static int PrConsCount => _prs?.Cons.Length ?? 0;
    private static int PrConsContentH(int n) => n * PrConsLineH + 8;
    private static int PrConsMaxScroll(int n) => Math.Max(0, PrConsContentH(n) - PrConsView.Height);
    private static bool PrConsScrolls => _prTab == PrTabKonsola && PrConsMaxScroll(PrConsCount) > 0;
    /// <summary>How far from the top the console is scrolled (px).</summary>
    private static int PrConsScroll
    {
        get { int m = PrConsMaxScroll(PrConsCount); return m - Math.Clamp(_prConsBack, 0, m); }
        set
        {
            int m = PrConsMaxScroll(PrConsCount), b = m - Math.Clamp(value, 0, m);
            if (b != _prConsBack) { _prConsBack = b; _version++; }
        }
    }
    private static double PrConsScrollRatio => PrConsContentH(PrConsCount) / (double)PrConsView.Height;
    private static bool PrConsOnBar(int x, int y)
    {
        var v = PrConsView;
        return PrConsScrolls && x >= v.Right - PrConsBarRoom - 6 && x < v.Right + 8 && y >= v.Y && y < v.Bottom;
    }
    private static bool PrConsInView(int x, int y) => _prTab == PrTabKonsola && PrConsView.Contains(x, y);

    /// <summary>New lines came with the console moved up: it moves up with them, so the same lines stay in sight.</summary>
    private static void PrConsKeep(string[] old, string[] now)
    {
        if (_prConsBack <= 0 || old.Length == 0 || now.Length == 0) return;
        int i = Array.LastIndexOf(now, old[^1]);
        if (i >= 0) _prConsBack += (now.Length - 1 - i) * PrConsLineH;
    }

    // What scrolls on the Prusa card (PowerScreen.ViewScroll*): the console on its tab, otherwise the card's list.
    private static bool PrScrolls => _prTab == PrTabKonsola ? PrConsScrolls : PrSdScrolls;
    private static int PrScroll
    {
        get => _prTab == PrTabKonsola ? PrConsScroll : PrSdScroll;
        set { if (_prTab == PrTabKonsola) PrConsScroll = value; else PrSdScroll = value; }
    }
    private static double PrScrollRatio => _prTab == PrTabKonsola ? PrConsScrollRatio : PrSdScrollRatio;
    private static bool PrOnBar(int x, int y) => _prTab == PrTabKonsola ? PrConsOnBar(x, y) : PrSdOnBar(x, y);
    private static bool PrInView(int x, int y) => _prTab == PrTabKonsola ? PrConsInView(x, y) : PrSdInView(x, y);

    /// <summary>The tab opened: the card's list read again (no button for it any more), unless the printer is busy.</summary>
    private static void PrSdRefresh()
    {
        long now = Environment.TickCount64;
        if (!PrReady || PrActive || PrCopying || now - _prSdRead < 5_000) return;
        _prSdRead = now;
        _ = PrusaRun("sd-lista", null, "z panelu: zakładka Karta SD");
    }

    private static readonly Rectangle PrPauseBtn = new(262, 392, 262, 48), PrCancelBtn = new(530, 392, Proto.W - 8 - 530, 48),
                                      PrCopyCancelBtn = new(262, 392, Proto.W - 270, 48);
    private static readonly Rectangle PrAskBox = new(262, 328, Proto.W - 270, 112);
    private static readonly RectangleF SmallLine = new(14, 96, 240, 20);   // the card's line under its big reading

    // Heating presets (12.12, user: "pla pet flex 1 linia, asa abs wyłącz grzanie 2 linia"): the printer's own "Preheat"
    // menu, nozzle / bed °C (Prusa-Firmware 3.14.1, variants/MK3S.h). PET 230/85 took the place of the earlier 240/85.
    private sealed record PrHeatSet(string Key, string Name, int Nozzle, int Bed);
    private static readonly PrHeatSet[] PrHeats =
    {
        new("pla", "PLA", 215, 60), new("pet", "PET", 230, 85), new("flex", "FLEX", 240, 50),
        new("asa", "ASA", 260, 105), new("abs", "ABS", 255, 100),
    };
    private static PrHeatSet? PrHeat(string key) => Array.Find(PrHeats, h => h.Key == key);

    private sealed record PrCmd(string Key, string Label, int Row);
    private static PrCmd PrHeatCmd(string key, int row) => PrHeat(key) is { } h ? new(key, $"{h.Name} {h.Nozzle}/{h.Bed}", row) : new(key, key, row);
    // Four rows of buttons (40 px, so they fit above the box under them): "Wydruk", heating in two rows under one label,
    // "Ruch i połączenie". PrCmdRowY: each row's buttons' top; a row's label 17 px above it (none over heating's second).
    private static readonly string?[] PrCmdRows = { "Wydruk", "Grzanie (dysza / stół °C)", null, "Ruch i połączenie" };
    private static readonly int[] PrCmdRowY = { 113, 175, 219, 281 };
    private static readonly PrCmd[] PrCmds =
    {
        new("pauza", "Pauza", 0), new("wznow", "Wznów", 0), new("anuluj", "Anuluj", 0),
        PrHeatCmd("pla", 1), PrHeatCmd("pet", 1), PrHeatCmd("flex", 1),
        PrHeatCmd("asa", 2), PrHeatCmd("abs", 2), new("zimno", "Wyłącz grzanie", 2),
        new("g28", "Bazowanie", 3), new("m84", "Silniki wył.", 3), new("rozlacz", "Rozłącz", 3),
    };

    private static Rectangle PrCmdBtn(PrCmd c)
    {
        var inRow = PrCmds.Where(q => q.Row == c.Row).ToList();
        int n = inRow.Count, k = inRow.IndexOf(c);
        int w = (Proto.W - 270 - (n - 1) * 6) / n;
        return new Rectangle(262 + k * (w + 6), PrCmdRowY[c.Row], w, 40);
    }

    /// <summary>A control can go now: pause / resume / cancel by the print's state; heating, homing, motors only with nothing printing.</summary>
    private static bool PrCmdOk(string key)
    {
        if (PrusaDead) return false;
        string stan = PrDrukStan;
        bool idle = PrReady && !PrActive && !PrCopying;
        return key switch
        {
            "pauza" => PrReady && stan == "drukuje",
            "wznow" => PrReady && stan == "pauza",
            "anuluj" => PrReady && (stan is "drukuje" or "pauza" || PrCopying),
            "rozlacz" => PrPol is "gotowa" or "czeka" && !PrActive && !PrCopying,
            _ => idle,
        };
    }

    private static void PrCmdDo(string key) => PrusaSend(key, key switch
    {
        "pauza" => "pauza",
        "wznow" => "wznawiam",
        "anuluj" => PrCopying ? "przerywam kopiowanie" : "anuluję wydruk",
        _ when PrHeat(key) is { } h => "grzanie " + h.Name,
        "zimno" => "wyłączam grzanie",
        "g28" => "bazowanie",
        "m84" => "wyłączam silniki",
        "rozlacz" => "rozłączam",
        _ => key,
    });

    /// <summary>
    /// A button lit green for what the printer does now (user 12.12: "jak trwa grzanie to niech button pali się na zielono…
    /// jak się chłodzi to też ma być zielony button chłodzenia"): a material while its targets are set, "Wyłącz grzanie"
    /// while both heaters are off and the nozzle or the bed is still warm.
    /// </summary>
    private static bool PrCmdLit(string key)
    {
        if (!PrTempOk || PrActive) return false;
        double dc = PrTemp("dysza_cel"), sc = PrTemp("stol_cel");
        bool Is(double a, double b) => Math.Abs(a - b) < 0.5;
        return key switch
        {
            "zimno" => dc < 0.5 && sc < 0.5 && (PrTemp("dysza") > 45 || PrTemp("stol") > 35),
            _ => PrHeat(key) is { } h && Is(dc, h.Nozzle) && Is(sc, h.Bed),
        };
    }

    private static string PrAskText(string ask)
    {
        if (ask.StartsWith("sd:"))
        {
            string n = ask[3..];
            string opis = SdFiles().FirstOrDefault(f => f.Name == n)?.Title ?? n;
            return $"Drukować z karty: {opis}? Sprawdź, czy stół jest pusty.";
        }
        if (ask.StartsWith("del:"))
        {
            string n = ask[4..];
            string opis = SdFiles().FirstOrDefault(f => f.Name == n)?.Title ?? n;
            return $"Usunąć z karty: {opis}? Tego nie da się cofnąć.";
        }
        return PrCopying ? "Przerwać kopiowanie na kartę? Niedokończony plik zostanie na karcie." : "Anulować wydruk? Tego nie da się wznowić.";
    }

    private static string PrAskYesLabel(string ask) =>
        ask.StartsWith("sd:") ? "TAK, drukuj" : ask.StartsWith("del:") ? "TAK, usuń" : PrCopying ? "TAK, przerwij" : "TAK, anuluj";

    private static void PrAskDo(string ask)
    {
        if (ask.StartsWith("sd:")) { if (PrReady && !PrActive && !PrCopying) PrusaSend("sd-drukuj", "drukuję z karty", ask[3..]); }
        else if (ask.StartsWith("del:")) { if (PrReady && !PrActive && !PrCopying) PrusaSend("sd-usun", "usuwam z karty", ask[4..]); }
        else if (PrCmdOk("anuluj")) PrCmdDo("anuluj");
    }

    private static void PrAskSet(string ask)
    {
        _prAsk = ask;
        _prAskUntil = Environment.TickCount64 + 30_000;   // unanswered for 30 s: as if "NIE"
        _msg = "";
    }

    /// <summary>A file on the printer's card: its 8.3 name, what to show for it, when it got there (null = unknown).</summary>
    private sealed record PrSdFile(string Name, long Size, string Title, DateTime? Added);

    /// <summary>
    /// The card's files, the newest first (user 12.12: "od najnowszego do najstarszego wrzuconego pliku"). The title: what
    /// prusa-wifi wrote there (its name from PrusaSlicer), else the card's long name (M20 L), else the 8.3 name. The date:
    /// prusa-wifi's own (the files it wrote; the printer has no clock and stamps them 2000-01-01), else the card's (FAT,
    /// a file copied by a PC). Files without a date last, in the card's reverse order (newer ones are usually further on).
    /// </summary>
    private static List<PrSdFile> SdFiles()
    {
        if (Get(PrSt, "sd_pliki") is not { ValueKind: JsonValueKind.Array } a) return new();
        var list = new List<PrSdFile>();
        foreach (var f in a.EnumerateArray())
        {
            string name = Str(f, "nazwa") ?? "";
            if (name.Length == 0) continue;
            string title = Str(f, "opis") is { Length: > 0 } o ? o : NiceName(Str(f, "dluga") is { Length: > 0 } dl ? dl : name);
            DateTime? added = Dbl(f, "kiedy") is double k && k > 0 ? DateTimeOffset.FromUnixTimeSeconds((long)k).LocalDateTime
                : DateTime.TryParseExact(Str(f, "data_fat") ?? "", "yyyy-MM-dd HH:mm", Inv, DateTimeStyles.None, out var fd) ? fd : null;
            list.Add(new PrSdFile(name, (long)(Dbl(f, "rozmiar") ?? 0), title, added));
        }
        var dated = list.Where(f => f.Added is not null).OrderByDescending(f => f.Added).ToList();
        var undated = list.Where(f => f.Added is null).Reverse();
        return dated.Concat(undated).ToList();
    }

    /// <summary>"dziś 13:05", "wczoraj 18:40", "10.12 09:15", "03.11.2025 09:15".</summary>
    private static string SdWhen(DateTime t)
    {
        var today = DateTime.Today;
        string hm = t.ToString("HH:mm", Inv);
        return t.Date == today ? "dziś " + hm : t.Date == today.AddDays(-1) ? "wczoraj " + hm
             : t.Year == today.Year ? t.ToString("dd.MM", Inv) + " " + hm : t.ToString("dd.MM.yyyy", Inv) + " " + hm;
    }

    /// <summary>The left side's button: "Połącz" while not connected, "Rozłącz" while the printer does not answer.</summary>
    private static string? PrLeftButton =>
        PrusaDead || _prs is null ? null : PrPol == "rozlaczona" ? "polacz" : PrPol == "czeka" && !PrActive && !PrCopying ? "rozlacz" : null;

    private static bool PrNoReset => Get(PrSt, "auto_laczenie")?.ValueKind == JsonValueKind.True;

    private static void PrusaOpened()
    {
        _prTab = PrTabWydruk;
        _prAsk = null;
        _prHoldX = -1;
        _prSdScroll = 0;
        _prConsBack = 0;
        Volatile.Write(ref _prNext, 0);
    }

    private static void TapPrusa(int x, int y)
    {
        // "Połącz": without ";C32u2_RMD" sent yet, opening the port resets the printer - asked first.
        if (_confirm && PrLeftButton != "polacz") _confirm = false;   // the state moved on: the question is gone
        if (_confirm)
        {
            if (YesBtn.Contains(x, y)) { _confirm = false; if (PrLeftButton == "polacz") PrusaSend("polacz", "łączę z drukarką"); }
            else if (NoBtn.Contains(x, y)) { _confirm = false; _msg = ""; }
            _version++;
            return;
        }
        if (PrLeftButton is { } lb && OnOffBtn.Contains(x, y))
        {
                        if (lb == "rozlacz") PrusaSend("rozlacz", "rozłączam");
            else if (PrNoReset) PrusaSend("polacz", "łączę z drukarką");
            else { _confirm = true; _msg = ""; }
            _version++;
            return;
        }
        for (int i = 0; i < PrTabs.Length; i++)
            if (PrTab(i).Contains(x, y))
            {
                _prTab = i;
                _prAsk = null;
                if (i is PrTabKonsola or PrTabWykresy) Volatile.Write(ref _prNext, 0);   // the console, the history at once
                if (i == PrTabKonsola) _prConsBack = 0;                                    // the newest lines
                if (i == PrTabWykresy) _prHistNext = 0;
                if (i == PrTabSd) { _prSdScroll = 0; PrSdRefresh(); }   // from the top (the newest), read again
                _version++;
                return;
            }
        if (_prAsk is { } ask)
        {
            if (UpsAskYes.Contains(x, y)) { _prAsk = null; PrAskDo(ask); }
            else if (UpsAskNo.Contains(x, y)) _prAsk = null;
            _version++;
            return;
        }
        switch (_prTab)
        {
            case PrTabWydruk:
                if (PrCopying)
                {
                    if (PrCopyCancelBtn.Contains(x, y) && PrCmdOk("anuluj")) { PrAskSet("anuluj"); }
                }
                else if (PrPauseBtn.Contains(x, y))
                {
                    if (PrCmdOk("pauza")) { PrCmdDo("pauza"); }
                    else if (PrCmdOk("wznow")) { PrCmdDo("wznow"); }
                }
                else if (PrCancelBtn.Contains(x, y) && PrCmdOk("anuluj")) { PrAskSet("anuluj"); }
                _version++;
                break;
            case PrTabWykresy:
                for (int i = 0; i < PrRangeNames.Length; i++)
                    if (PrRangeBtn(i).Contains(x, y)) { _prRange = i; _version++; return; }
                break;
            case PrTabSd:
            {
                var files = SdFiles();
                bool can = PrReady && !PrActive && !PrCopying;
                int k = can ? PrSdRowAt(x, y, files.Count) : -1;   // -1: beside the rows, or on the bar
                if (k < 0) break;
                PrAskSet("sd:" + files[k].Name);
                PrSdKeepAbove(k);
                _version++;
                return;
            }
            case PrTabSter:
                foreach (var c in PrCmds)
                {
                    if (!PrCmdBtn(c).Contains(x, y) || !PrCmdOk(c.Key)) continue;
                                        if (c.Key == "anuluj") PrAskSet("anuluj");
                    else PrCmdDo(c.Key);
                    _version++;
                    return;
                }
                break;
        }
    }

    private static void DrawPrusa(Graphics g)
    {
        DrawHeader(g, PrusaName, null);
        using var fTitle = new Font("Segoe UI", 24, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fTag = new Font("Segoe UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fSmall = new Font("Segoe UI", 14, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fLab = new Font("Segoe UI", 15, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fVal = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fValSmall = new Font("Segoe UI", 13, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fTab = new Font("Segoe UI", 16, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fBtn = new Font("Segoe UI", 19, FontStyle.Bold, GraphicsUnit.Pixel);
        using var blue = new SolidBrush(Blue);
        using var gold = new SolidBrush(Gold);
        using var green = new SolidBrush(Green);
        using var btn = new SolidBrush(Color.FromArgb(58, 63, 74));
        using var sel = new SolidBrush(Color.FromArgb(0, 110, 180));
        var snap = _prs;
        bool dead = PrusaDead, ready = PrReady, active = PrActive, copying = PrCopying;
        string pol = PrPol;
        var d = PrDruk;
        var z = PrZapis;

        // The header's tag: where the readings come from, or why there are none.
        (string tag, Brush tb) = snap is null && _prErr.Length == 0 ? ("czekam na router…", Brushes.Gray)
            : dead ? ("router nie odpowiada (prusa-wifi)", Brushes.IndianRed)
            : pol switch
            {
                "gotowa" => ("odczyt na żywo (co 1,5 s)", Brushes.Gray),
                "czeka" => ("drukarka nie odpowiada (wyłączona?)", gold),
                "rozlaczona" => ("drukarka nie połączona", Brushes.Gray),
                "brak" => ("drukarka niewpięta w USB routera", Brushes.IndianRed),
                _ => (pol, Brushes.Gray),
            };
        g.DrawString(tag, fTag, tb, 172 + g.MeasureString(PrusaName, fTitle).Width + 6, 17);

        // ---- the left: the readings
        int ry = 118;
        void Row(string label, string? value, Brush? brush = null)
        {
            string v = value ?? "–";
            var f = g.MeasureString(v, fVal).Width > 168 ? fValSmall : fVal;
            g.DrawString(label, fLab, Brushes.Gray, 14, ry);
            g.DrawString(v, f, brush ?? Brushes.LightGray, new RectangleF(86, ry + (f == fVal ? 0 : 1), 168, 22), Trim1);
            ry += 23;
        }
        // The file's whole name: as many lines as it takes, up to three (user 12.12: "najlepiej pełną nazwę pliku").
        void RowName(string label, string value, Brush brush)
        {
            g.DrawString(label, fLab, Brushes.Gray, 14, ry);
            value = Breakable(value);
            int lh = (int)Math.Ceiling(fValSmall.GetHeight(g));
            bool one = g.MeasureString(value, fVal).Width <= 168;
            int lines = one ? 1 : Math.Clamp((int)Math.Ceiling(g.MeasureString(value, fValSmall, 168).Height / lh - 0.1), 1, 3);
            if (one) g.DrawString(value, fVal, brush, new RectangleF(86, ry, 168, 22), Trim1);
            else g.DrawString(value, fValSmall, brush, new RectangleF(86, ry + 1, 168, lines * lh + 1), new StringFormat { Trimming = StringTrimming.EllipsisCharacter });
            ry += one ? 23 : lines * lh + 6;
        }
        // "215 °C" at its target (within 2°) or with the heater off, "180 → 215 °C" while heating.
        string tempRow(string k, string kc) => !PrTempOk ? "–"
            : PrTemp(kc) > 0 && Math.Abs(PrTemp(k) - PrTemp(kc)) > 2 ? $"{Temp(PrTemp(k))} → {Temp(PrTemp(kc))} °C" : $"{Temp(PrTemp(k))} °C";
        var plug = PrusaPlug;
        string? power = plug is null ? null : plug.Online == false ? "gniazdko offline" : plug.W is double pw ? $"{Num(pw, pw < 100 ? "0.0" : "0")} W" : null;
        if (snap is null || dead)
        {
            BigFit(g, "–", Brushes.DimGray, 10, 48, 240, 40);
            g.DrawString(snap is null && _prErr.Length == 0 ? "czekam na odpowiedź routera" : "prusa-wifi na routerze nie odpowiada", fSmall,
                         snap is null && _prErr.Length == 0 ? Brushes.Gray : Brushes.IndianRed, 14, 96);
            g.DrawString("Netgear (most, pokój dziecka) – program prusa-wifi, port 8080. Bez niego nie ma podglądu ani wysyłania " +
                         "z PrusaSlicera; wydruk z karty trwa dalej na drukarce.", fSmall, Brushes.Gray, new RectangleF(14, 122, 236, 100));
            ry = 230;
            Row("moc", power, blue);
        }
        else if (active)
        {
            string stan = PrDrukStan;
            double pct = Dbl(d, "procent") ?? 0;
            BigFit(g, $"{Num(Math.Floor(pct), "0")} %", stan == "pauza" ? gold : Brushes.White, 10, 48, 240, 40);
            string what = stan switch
            {
                "pauza" => Get(d, "pauza_drukarki")?.ValueKind == JsonValueKind.True ? "pauza – dokończ na panelu drukarki" : "pauza",
                "anulowanie" => "anulowanie…",
                _ => "drukuje " + Zrodlo(d),
            };
            g.DrawString(ready ? what : "brak połączenia – druk z karty trwa", fSmall, stan == "pauza" || !ready ? gold : Brushes.Gray, SmallLine, Trim1);
            RowName("plik", PrintName(d), blue);
            Row("trwa", Dur(Dbl(d, "czas_s") ?? 0));
            var lm = LeftMin(d);
            Row("zostało", lm is { } l1 ? LeftText(l1) : "–", gold);
            Row("koniec", lm is { } l2 ? EndText(l2) : "–", gold);
            Row("dysza", tempRow("dysza", "dysza_cel"));
            Row("stół", tempRow("stol", "stol_cel"));
            Row("moc", power, blue);
        }
        else if (copying)
        {
            double pct = Dbl(z, "procent") ?? 0;
            BigFit(g, $"{Num(Math.Floor(pct), "0")} %", Brushes.White, 10, 48, 240, 40);
            g.DrawString(Get(z, "drukuj_po")?.ValueKind == JsonValueKind.True ? "kopiuje na kartę, potem drukuje" : "kopiuje na kartę", fSmall, Brushes.Gray, SmallLine, Trim1);
            RowName("plik", Str(z, "plik") ?? "–", blue);
            Row("na karcie", Str(z, "sd_nazwa") is { Length: > 0 } sdn ? NiceName(sdn) : null);
            Row("prędkość", Dbl(z, "kb_na_s") is double kb && kb > 0 ? $"{Num(kb, "0.0")} kB/s" : null);
            Row("zostało", Dbl(z, "pozostalo_s") is double ps && ps > 0 ? Dur(ps) : null, gold);
            Row("dysza", tempRow("dysza", "dysza_cel"));
            Row("stół", tempRow("stol", "stol_cel"));
            Row("moc", power, blue);
        }
        else
        {
            (string big, Brush bb, string small) = pol switch
            {
                "gotowa" => ("gotowa", Brushes.White, "nic się nie drukuje"),
                "czeka" => ("wyłączona?", Brushes.DimGray, "port otwarty, drukarka nie odpowiada"),
                "rozlaczona" => ("rozłączona", Brushes.DimGray, "drukarka wpięta, nie połączona"),
                "brak" => ("brak USB", Brushes.DimGray, "drukarka niewpięta w USB routera"),
                _ => ("–", Brushes.DimGray, pol),
            };
            BigFit(g, big, bb, 10, 48, 240, 40);
            g.DrawString(small, fSmall, Brushes.Gray, SmallLine, Trim1);
            Row("dysza", tempRow("dysza", "dysza_cel"));
            Row("stół", tempRow("stol", "stol_cel"));
            Row("moc", power, blue);
            Row("karta", pol != "gotowa" ? null : Get(PrSt, "sd_karta")?.ValueKind == JsonValueKind.True ? Pliki(SdCount) : "brak listy");
            Row("druk", Str(PrSt, "drukuj_z") == "usb" ? "przez USB" : "przez kartę");
            var (ld, lz) = PrLast();
            if (ld is { } last)
            {
                string stan = Str(last, "stan") ?? "";
                Row("ostatni", $"{DrukWord(stan)}{(Ended(last) is { } e ? " " + e : "")}", stan == "zakonczony" ? green : stan == "blad" ? Brushes.OrangeRed : gold);
            }
            else if (lz is { } lc) Row("ostatni", ZapisWord(Str(lc, "stan")), gold);
            Row("firmware", Str(PrSt, "firmware") is { Length: > 0 } fw ? fw : null);
        }

        // ---- the left's bottom: "Połącz" / "Rozłącz", the progress, what the last tap did
        string? lb = PrLeftButton;
        string hint = "";
        if (_confirm && lb == "polacz")
        {
            using (var yb = new SolidBrush(Color.FromArgb(150, 120, 30))) PrBtn(g, yb, YesBtn);
            using (var nb = new SolidBrush(Color.FromArgb(70, 74, 82))) PrBtn(g, nb, NoBtn);
            g.DrawString("POŁĄCZ", fBtn, Brushes.White, YesBtn, Center);
            g.DrawString("NIE", fBtn, Brushes.White, NoBtn, Center);
            hint = "Połączenie zresetuje drukarkę (przerwie wydruk z jej karty, jeśli trwa). Połączyć?";
        }
        else if (lb is not null)
        {
            using (var b = new SolidBrush(lb == "polacz" ? Color.FromArgb(0, 110, 180) : Color.FromArgb(70, 74, 82))) PrBtn(g, b, OnOffBtn);
            g.DrawString(lb == "polacz" ? "POŁĄCZ" : "ROZŁĄCZ", fBtn, Brushes.White, OnOffBtn, Center);
            hint = lb == "polacz" ? (PrNoReset ? "bez resetu drukarki" : "uwaga: połączenie resetuje drukarkę")
                                  : "drukarka bez prądu? połączy się sama, gdy go dostanie";
        }
        else if (active || copying)
        {
            double pct = Dbl(active ? d : z, "procent") ?? 0;
            using var bar = new SolidBrush(active && PrDrukStan == "pauza" ? BarGold : BarBlue);
            PrBar(g, new Rectangle(12, 334, 230, 30), pct, bar, fVal);
        }
        if (_msg.Length > 0) g.DrawString(_msg, fSmall, MsgBrush(_msg), new RectangleF(14, 390, 240, 54));
        else if (hint.Length > 0) g.DrawString(hint, fSmall, _confirm ? gold : Brushes.DimGray, new RectangleF(14, 390, 240, 54));

        // ---- the right: the tabs
        for (int i = 0; i < PrTabs.Length; i++)
        {
            var r = PrTab(i);
            PrBtn(g, i == _prTab ? sel : btn, r);
            g.DrawString(PrTabs[i], fTab, Brushes.White, r, Center);
        }
        switch (_prTab)
        {
            case PrTabWydruk: DrawPrusaPrint(g); break;
            case PrTabWykresy: DrawPrusaCharts(g); break;
            case PrTabSd: DrawPrusaSd(g); break;
            case PrTabSter: DrawPrusaCmds(g); break;
            case PrTabKonsola: DrawPrusaConsole(g); break;
        }
        if (_prAsk is { } ask && _prTab is not (PrTabKonsola or PrTabWykresy))
        {
            using var bg = new SolidBrush(Color.FromArgb(22, 25, 31));
            using var fAsk = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
            g.FillRectangle(bg, PrAskBox);
            g.DrawString(PrAskText(ask), fAsk, Brushes.White, new RectangleF(PrAskBox.X + 6, PrAskBox.Y + 6, PrAskBox.Width - 12, 52));
            using (var yb = new SolidBrush(Color.FromArgb(200, 40, 40))) PrBtn(g, yb, UpsAskYes);
            using (var nb = new SolidBrush(Color.FromArgb(70, 74, 82))) PrBtn(g, nb, UpsAskNo);
            g.DrawString(PrAskYesLabel(ask), fBtn, Brushes.White, UpsAskYes, Center);
            g.DrawString("NIE", fBtn, Brushes.White, UpsAskNo, Center);
        }
    }

    /// <summary>The "Wydruk" tab: the print running (or the copy to the card), else the last one; pause / cancel under it.</summary>
    private static void DrawPrusaPrint(Graphics g)
    {
        using var fLab = new Font("Segoe UI", 15, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fVal = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fHead = new Font("Segoe UI", 16, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fText = new Font("Segoe UI", 15, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fBtn = new Font("Segoe UI", 19, FontStyle.Bold, GraphicsUnit.Pixel);
        using var blue = new SolidBrush(Blue);
        using var gold = new SolidBrush(Gold);
        using var green = new SolidBrush(Green);
        using var grey = new SolidBrush(Color.FromArgb(90, 94, 102));
        using var barBlue = new SolidBrush(BarBlue);
        using var barGold = new SolidBrush(BarGold);
        using var barGreen = new SolidBrush(BarGreen);
        using var btn = new SolidBrush(Color.FromArgb(58, 63, 74));
        using var risky = new SolidBrush(Color.FromArgb(120, 44, 44));
        using var dis = new SolidBrush(Color.FromArgb(36, 39, 46));
        int ry = 100;
        const int vx = 380;
        void RowR(string label, string? value, Brush? b = null)
        {
            g.DrawString(label, fLab, Brushes.Gray, 266, ry);
            g.DrawString(value ?? "–", fVal, b ?? Brushes.LightGray, new RectangleF(vx, ry, Proto.W - vx - 12, 22), Trim1);
            ry += 24;
        }
        // The file's whole name, in two lines when it takes them.
        void RowRName(string label, string value, Brush b)
        {
            g.DrawString(label, fLab, Brushes.Gray, 266, ry);
            value = Breakable(value);
            float w = Proto.W - vx - 12;
            int lh = (int)Math.Ceiling(fVal.GetHeight(g));
            int lines = Math.Clamp((int)Math.Ceiling(g.MeasureString(value, fVal, (int)w).Height / lh - 0.1), 1, 2);
            g.DrawString(value, fVal, b, new RectangleF(vx, ry, w, lines * lh + 1), new StringFormat { Trimming = StringTrimming.EllipsisCharacter });
            ry += lines == 1 ? 24 : lines * lh + 6;
        }
        if (_prs is null) { g.DrawString("Brak odczytu z routera.", fText, Brushes.Gray, 266, ry); return; }
        bool active = PrActive, copying = PrCopying;
        var (ld, lz) = active ? (PrDruk, null) : copying ? (null, PrZapis) : PrLast();
        if (ld is { } d)
        {
            string stan = Str(d, "stan") ?? "";
            double pct = stan == "zakonczony" ? 100 : Dbl(d, "procent") ?? 0;
            g.DrawString(active ? "Wydruk" : "Ostatni wydruk", fHead, active ? Brushes.White : Brushes.Gray, 266, ry);
            ry += 26;
            PrBar(g, new Rectangle(266, ry, Proto.W - 266 - 12, 26), pct,
                  stan switch { "pauza" => barGold, "zakonczony" => barGreen, "drukuje" or "anulowanie" => barBlue, _ => grey }, fVal);
            ry += 34;
            RowRName("plik", PrintName(d), blue);
            string st = DrukWord(stan) + (stan == "pauza" && Get(d, "pauza_drukarki")?.ValueKind == JsonValueKind.True ? " – drukarka czeka, dokończ na jej panelu" : "");
            RowR("stan", st, stan is "pauza" or "anulowanie" ? gold : stan == "blad" ? Brushes.OrangeRed : stan == "zakonczony" ? green : Brushes.White);
            RowR("źródło", Str(d, "zrodlo") == "sd" ? "karta drukarki (wydruk nie zależy od routera)" : "router przez USB (zanik prądu routera przerwie wydruk)");
            RowR("start", Dbl(d, "start") is double s && s > 0 ? When(s) : null);
            RowR("trwa", Dur(Dbl(d, "czas_s") ?? 0));
            if (active) RowR("zostało", LeftMin(d) is { } lm ? $"{LeftText(lm)} · koniec {EndText(lm)}" : "jeszcze nie wiadomo (po 2 min druku)", gold);
            else RowR("koniec", Ended(d));
            if (Dbl(d, "ponowienia") is double rep && rep > 0) RowR("ponowienia", Num(rep, "0") + " (powtórzone linie USB)");
            if (Str(d, "komunikat") is { Length: > 0 } km) RowR("komunikat", km, stan == "blad" ? Brushes.OrangeRed : gold);
        }
        else if (lz is { } z)
        {
            string stan = Str(z, "stan") ?? "";
            g.DrawString(copying ? "Kopiowanie na kartę drukarki" : "Ostatnia kopia na kartę", fHead, copying ? Brushes.White : Brushes.Gray, 266, ry);
            ry += 26;
            PrBar(g, new Rectangle(266, ry, Proto.W - 266 - 12, 26), stan == "gotowe" ? 100 : Dbl(z, "procent") ?? 0,
                  stan == "gotowe" ? barGreen : copying ? barBlue : grey, fVal);
            ry += 34;
            RowRName("plik", Str(z, "plik") ?? "–", blue);
            RowR("na karcie", Str(z, "sd_nazwa") is { Length: > 0 } sdn ? NiceName(sdn) : null);
            RowR("stan", copying ? "kopiuje" : ZapisWord(stan), stan == "blad" ? Brushes.OrangeRed : copying ? Brushes.White : gold);
            RowR("linie", $"{Num(Dbl(z, "linie") ?? 0, "#,0").Replace(',', ' ')} / {Num(Dbl(z, "linie_razem") ?? 0, "#,0").Replace(',', ' ')}");
            if (copying)
            {
                RowR("prędkość", Dbl(z, "kb_na_s") is double kb && kb > 0 ? $"{Num(kb, "0.0")} kB/s · {Num(Dbl(z, "linii_na_s") ?? 0, "0")} linii/s" : null);
                RowR("zostało", Dbl(z, "pozostalo_s") is double ps && ps > 0 ? Dur(ps) : null, gold);
            }
            else RowR("trwało", Dur(Dbl(z, "czas_s") ?? 0));
            RowR("potem", Get(z, "drukuj_po")?.ValueKind == JsonValueKind.True ? "druk z karty" : "nic (tylko kopia)");
            if (Str(z, "komunikat") is { Length: > 0 } km) RowR("komunikat", km, stan == "blad" ? Brushes.OrangeRed : gold);
        }
        else
        {
            g.DrawString("Nic się jeszcze nie drukowało od startu programu.", fHead, Brushes.Gray, 266, ry);
            ry += 32;
        }
        if (!active && !copying)
        {
            // How files get here, and what the router holds now (deleted after the copy or the print).
            string oczekuje = Str(PrSt, "oczekuje") ?? "";
            if (oczekuje.Length > 0) { RowR("czeka", oczekuje + " (na drukarkę)", gold); }
            int n = _prs.Files is { ValueKind: JsonValueKind.Array } fa ? fa.GetArrayLength() : 0;
            RowR("w routerze", n == 0 ? "brak plików" : Pliki(n) + " (znikną po użyciu)");
            g.DrawString($"Pliki wysyłasz z PrusaSlicera: „Wyślij do drukarki” (drukarka „prusa-wifi”, {Regex.Replace(PrusaUrl, "^https?://", "")}).",
                         fText, Brushes.DimGray, new RectangleF(266, Math.Max(ry + 6, 300), Proto.W - 278, 44));
            return;
        }
        if (_prAsk is not null) return;   // the question covers the buttons
        bool paused = PrDrukStan == "pauza";
        bool pOk = PrCmdOk("pauza") || PrCmdOk("wznow"), cOk = PrCmdOk("anuluj");
        var cancel = copying ? PrCopyCancelBtn : PrCancelBtn;   // a copy cannot pause: its button alone, the whole width
        if (!copying)
        {
            PrBtn(g, pOk ? btn : dis, PrPauseBtn, pOk);
            g.DrawString(paused ? "Wznów" : "Pauza", fBtn, pOk ? Brushes.White : Brushes.Gray, PrPauseBtn, Center);
        }
        PrBtn(g, cOk ? risky : dis, cancel, cOk);
        g.DrawString(copying ? "Przerwij kopiowanie na kartę" : "Anuluj wydruk", fBtn, cOk ? Brushes.White : Brushes.Gray, cancel, Center);
    }

    /// <summary>
    /// The "Karta SD" tab: the card's files, the newest first, two lines each - the whole name (user 12.12: "daj dłuższe
    /// nazwy, niepotrzebnie je ucinasz"), when it got to the card and its size; a tap prints one, asked first. The list
    /// scrolls with a bar at its side (no pages, no button: it is read again each time the tab opens).
    /// </summary>
    private static void DrawPrusaSd(Graphics g)
    {
        using var fInfo = new Font("Segoe UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fText = new Font("Segoe UI", 15, FontStyle.Regular, GraphicsUnit.Pixel);
        using var row = new SolidBrush(Color.FromArgb(34, 38, 46));
        using var dis = new SolidBrush(Color.FromArgb(26, 28, 34));
        using var gold = new SolidBrush(Gold);
        using var mark = new Pen(Color.FromArgb(230, 80, 80), 3f);
        var files = SdFiles();
        bool ready = PrReady, can = ready && !PrActive && !PrCopying;
        string? asked = _prAsk is { } a ? a.StartsWith("sd:") ? a[3..] : a.StartsWith("del:") ? a[4..] : null : null;
        if (!ready)
            g.DrawString(PrusaDead ? "Router nie odpowiada." : "Brak połączenia z drukarką – lista karty po „Połącz”.", fText, Brushes.Gray,
                         new RectangleF(266, 100, Proto.W - 278, 44));
        else if (Get(PrSt, "sd_karta")?.ValueKind != JsonValueKind.True)
            g.DrawString("Brak karty w drukarce albo lista jeszcze nieznana – czytam ją przy każdym otwarciu tej zakładki.", fText,
                         Brushes.Gray, new RectangleF(266, 100, Proto.W - 278, 44));
        else if (files.Count == 0)
            g.DrawString("Karta jest pusta.", fText, Brushes.Gray, 266, 100);
        if (!ready || files.Count == 0) return;
        var v = PrSdView;
        int maxScroll = PrSdMaxScroll(files.Count);
        _prSdScroll = Math.Clamp(_prSdScroll, 0, maxScroll);
        int right = PrSdRight(files.Count);
        var noWrap = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };
        g.SetClip(v);
        for (int k = _prSdScroll / PrSdRowH; k < files.Count; k++)
        {
            var r = new Rectangle(v.X, v.Y + k * PrSdRowH - _prSdScroll, right - v.X, PrSdRowH - 3);
            if (r.Y >= v.Bottom) break;
            var f = files[k];
            // Only its part in sight lights up and takes the finger (not the tabs above the list).
            PrBtn(g, can ? row : dis, Rectangle.Intersect(r, v), can);
            if (asked == f.Name) g.DrawRectangle(mark, r.X + 1, r.Y + 1, r.Width - 3, r.Height - 3);
            // The name the whole width, smaller rather than cut (down to 12 px), cut with "…" only past that.
            float w = r.Width - 14;
            int px = 16;
            for (; px > 11; px--)
            {
                using var ft = new Font("Segoe UI", px, FontStyle.Bold, GraphicsUnit.Pixel);
                if (g.MeasureString(f.Title, ft).Width <= w) break;
            }
            using (var fName = new Font("Segoe UI", px, FontStyle.Bold, GraphicsUnit.Pixel))
                g.DrawString(f.Title, fName, can ? Brushes.White : Brushes.Gray, new RectangleF(r.X + 7, r.Y + 1 + (16 - px) / 2f, w, 21), noWrap);
            string when = f.Added is { } t ? "wgrany " + SdWhen(t) : "data nieznana";
            string rest = " · " + Size(f.Size);
            g.DrawString(when, fInfo, f.Added is null ? Brushes.DimGray : gold, r.X + 8, r.Y + 20);
            float ww = g.MeasureString(when, fInfo).Width;
            g.DrawString(rest, fInfo, Brushes.Gray, new RectangleF(r.X + 8 + ww - 4, r.Y + 20, r.Width - ww - 12, 18), noWrap);
        }
        g.ResetClip();
        if (maxScroll > 0)
        {
            // The bar at the side, like the SUMA card's list but wider (a finger on it moves the list).
            using var track = new SolidBrush(Color.FromArgb(40, 44, 52));
            using var thumb = new SolidBrush(Color.FromArgb(150, 156, 166));
            int bx = v.Right - 10, viewH = v.Height;
            g.FillRectangle(track, bx, v.Y, 8, viewH);
            int thH = Math.Max(30, (int)(viewH * (double)viewH / PrSdContentH(files.Count)));
            g.FillRectangle(thumb, bx, v.Y + (int)Math.Round((viewH - thH) * (_prSdScroll / (double)maxScroll)), 8, thH);
        }
        if (_prAsk is null && PrSdHint)
            g.DrawString("Trwa wydruk albo kopiowanie – nowy wydruk z karty po jego końcu.", fInfo, Brushes.Gray, 266, 421);
    }

    /// <summary>The "Sterowanie" tab: four rows of buttons like the UPS's commands, cancel asked first.</summary>
    private static void DrawPrusaCmds(Graphics g)
    {
        using var fRow = new Font("Segoe UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fBtn = new Font("Segoe UI", 16, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fSmall = new Font("Segoe UI", 14, FontStyle.Regular, GraphicsUnit.Pixel);
        using var btn = new SolidBrush(Color.FromArgb(58, 63, 74));
        using var risky = new SolidBrush(Color.FromArgb(120, 44, 44));
        using var dis = new SolidBrush(Color.FromArgb(36, 39, 46));
        using var bg = new SolidBrush(Color.FromArgb(22, 25, 31));
        using var lit = new SolidBrush(BarGreen);
        string? ask = _prAsk;
        for (int r = 0; r < PrCmdRows.Length; r++)
            if (PrCmdRows[r] is { } rowName) g.DrawString(rowName, fRow, Brushes.Gray, 266, PrCmdRowY[r] - 17);
        foreach (var c in PrCmds)
        {
            var b = PrCmdBtn(c);
            bool ok = PrCmdOk(c.Key) && ask is null;
            string label = c.Key == "anuluj" && PrCopying ? "Przerwij kopię" : c.Label;
            bool on = PrCmdLit(c.Key);
            PrBtn(g, on ? lit : !ok ? dis : c.Key == "anuluj" ? risky : btn, b, ok);
            g.DrawString(label, fBtn, ok || on ? Brushes.White : Brushes.Gray, new RectangleF(b.X + 4, b.Y, b.Width - 8, b.Height), Center);
        }
        if (ask is not null) return;   // DrawPrusa draws the question in the box
        g.FillRectangle(bg, PrAskBox);
        var lines = new List<(string, Brush)>();
        if (PrusaDead) lines.Add(("Router nie odpowiada – polecenia nie dojdą do drukarki.", Brushes.IndianRed));
        else if (!PrReady) lines.Add(("Drukarka nie jest połączona – polecenia działają po „Połącz” (lewa strona karty).", Brushes.Gray));
        else if (PrActive || PrCopying)
            lines.Add(("W trakcie wydruku albo kopiowania działają tylko Pauza, Wznów i Anuluj – grzanie i ruch po jego końcu.", Brushes.LightGray));
        else
        {
            string? now = Array.Find(PrHeats, h => PrCmdLit(h.Key)) is { } heat ? "Grzeje pod " + heat.Name : PrCmdLit("zimno") ? "Stygnie" : null;
            if (now is not null)
                lines.Add(($"{now}: dysza {TempPair(PrTemp("dysza"), PrTemp("dysza_cel"))}, stół {TempPair(PrTemp("stol"), PrTemp("stol_cel"))}.", Brushes.LightGreen));
            lines.Add(("Grzanie: dysza / stół w °C, wyłącza się „Wyłącz grzanie” (drukarka sama po 30 min bezczynności).", Brushes.LightGray));
            lines.Add(("Bazowanie: wszystkie osie, bez siatki stołu (G28 W). Silniki wył.: oś da się przesunąć ręką.", Brushes.Gray));
        }
        int ly = PrAskBox.Y + 8;
        foreach (var (t, b) in lines)
        {
            var size = g.MeasureString(t, fSmall, PrAskBox.Width - 12);
            g.DrawString(t, fSmall, b, new RectangleF(PrAskBox.X + 6, ly, PrAskBox.Width - 12, size.Height + 2));
            ly += (int)size.Height + 4;
        }
    }

    // ---------------------------------------------------------------- the charts

    private static readonly Color PrNozzle = Color.FromArgb(255, 130, 80), PrBed = Color.FromArgb(255, 205, 90);

    /// <summary>
    /// The time the charts show: "sesja" - the printer's last run without a break over a minute in the temperatures (on
    /// since then, or its last one when it is off), "wydruk" - the print running or the last one, "24 h". Null with why not.
    /// </summary>
    private static (long From, long To, string Name)? PrChartSpan(PrSample[] h, out string why)
    {
        long now = NowS;
        why = "";
        switch (_prRange)
        {
            case 0:
            {
                if (h.Length == 0)
                {
                    why = _prHistState == -1 ? "prusa-wifi na routerze bez historii temperatur (wersja 1.0) – będzie po aktualizacji"
                        : _prHistState == 0 ? "czekam na historię temperatur z routera…" : "brak odczytów temperatur (drukarka wyłączona albo niepołączona)";
                    return null;
                }
                int i = h.Length - 1;
                while (i > 0 && h[i].T - h[i - 1].T <= 60) i--;
                long from = h[i].T, to = now - h[^1].T <= 60 ? now : h[^1].T;
                bool live = to == now;
                if (to - from < 600) from = to - 600;
                return (from, to, live ? $"sesja od {When(h[i].T)}" : $"ostatnia sesja ({When(h[i].T)})");
            }
            case 1:
            {
                var d = PrDruk;
                if (Dbl(d, "start") is not double st || st <= 0) { why = "od startu programu nie było jeszcze wydruku"; return null; }
                long from = (long)st, to = PrActive ? now : (long)(st + (Dbl(d, "czas_s") ?? 0));
                if (to - from < 600) to = from + 600;
                return (from, to, (PrActive ? "wydruk od " : "ostatni wydruk ") + When(st));
            }
            default:
                return (now - 86_400, now, "ostatnie 24 h");
        }
    }

    /// <summary>
    /// The "Wykresy" tab (user 12.12: "wykres obecnej sesji - temperatura dysza, temperatura stół, moc pobierana"): the
    /// nozzle and the bed from prusa-wifi's samples (every 5 s, their targets dashed), the power from the plug "Drukarka
    /// Prusa" (a mean per minute); the time chosen under them.
    /// </summary>
    private static void DrawPrusaCharts(Graphics g)
    {
        using var fTab = new Font("Segoe UI", 16, FontStyle.Bold, GraphicsUnit.Pixel);
        using var btn = new SolidBrush(Color.FromArgb(58, 63, 74));
        using var sel = new SolidBrush(Color.FromArgb(0, 110, 180));
        var h = _prHist;
        var span = PrChartSpan(h, out string why);
        long now = NowS;
        (long from, long to, string name) = span ?? (now - 3600, now, "ostatnia godzina");
        var r1 = new Rectangle(262, 96, Proto.W - 270, 94);
        var r2 = new Rectangle(262, 192, Proto.W - 270, 94);
        var r3 = new Rectangle(262, 288, Proto.W - 270, 106);
        var vis = h.Where(p => p.T >= from - 10 && p.T <= to + 10).ToArray();
        string? tWhy = span is null ? why : vis.Length < 2 ? (_prHistState == -1 ? "prusa-wifi bez historii temperatur (wersja 1.0)"
            : "brak odczytów temperatur w tym czasie") : null;
        string NowT(string k, string kc) => PrTempOk ? (PrTemp(kc) > 0 ? $"teraz {Temp(PrTemp(k))} / {Temp(PrTemp(kc))} °C" : $"teraz {Temp(PrTemp(k))} °C") : "";
        PrChart(g, r1, "Dysza — " + name, NowT("dysza", "dysza_cel"), PrNozzle, "°C", from, to, false,
                vis.Select(p => (p.T, (double)p.D)).ToList(), vis.Select(p => (p.T, (double)p.DC)).ToList(), 20, tWhy);
        PrChart(g, r2, "Stół", NowT("stol", "stol_cel"), PrBed, "°C", from, to, false,
                vis.Select(p => (p.T, (double)p.S)).ToList(), vis.Select(p => (p.T, (double)p.SC)).ToList(), 20, tWhy);
        // The power: the plug's minutes (their middle), with its reading now at the right edge.
        var plug = PrusaPlug;
        var pts = new List<(long T, double V)>();
        List<(long Min, double W)>? ph = null;
        if (plug is not null && _hist.TryGetValue(plug.Id, out var hl)) ph = hl;
        if (ph is not null)
            foreach (var (m, w) in ph)
                if (m * 60 + 30 >= from - 60 && m * 60 + 30 <= to + 60) pts.Add((m * 60 + 30, w));
        if (to == now && plug?.W is double pw && plug.Online != false) pts.Add((now, pw));
        double wh = ph is null ? 0 : ph.Where(q => q.Min * 60 >= from && q.Min * 60 < to).Sum(q => q.W) / 60;
        string pNow = (plug?.W is double w0 ? $"teraz {Num(w0, w0 < 100 ? "0.0" : "0")} W" : "") + (wh >= 0.05 ? $" · zużyte {Num(wh / 1000, wh < 10_000 ? "0.000" : "0.00")} kWh" : "");
        string? pWhy = plug is null ? (PrusaPlugKey is { } pk ? $"brak gniazdka „{pk}” na liście" : "brak prusa_gniazdko w tuya.txt") : pts.Count < 2 ? "brak odczytów gniazdka w tym czasie" : null;
        PrChart(g, r3, "Moc (gniazdko)", pNow, Blue, "W", from, to, true, pts, null, 120, pWhy);
        for (int i = 0; i < PrRangeNames.Length; i++)
        {
            var r = PrRangeBtn(i);
            PrBtn(g, i == _prRange ? sel : btn, r);
            g.DrawString(PrRangeNames[i], fTab, Brushes.White, r, Center);
        }
    }

    /// <summary>
    /// One chart: a line (filled under for the power), its target dashed; a gap over gapS not drawn across; the times under
    /// the plot only when it is the last one (withTimes). Values to pixel columns as their mean.
    /// </summary>
    private static void PrChart(Graphics g, Rectangle r, string title, string right, Color color, string unit, long from, long to, bool withTimes,
                                List<(long T, double V)> pts, List<(long T, double V)>? target, int gapS, string? why)
    {
        using var fT = new Font("Segoe UI", 13, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fS = new Font("Segoe UI", 11, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fR = new Font("Segoe UI", 12, FontStyle.Regular, GraphicsUnit.Pixel);
        using (var bg = new SolidBrush(Color.FromArgb(22, 25, 31))) g.FillRectangle(bg, r);
        using (var tb = new SolidBrush(color)) g.DrawString(title, fT, tb, r.X + 6, r.Y + 3);
        var rw = g.MeasureString(right, fR).Width;
        g.DrawString(right, fR, Brushes.LightGray, r.Right - rw - 6, r.Y + 4);
        var plot = new Rectangle(r.X + 40, r.Y + 22, r.Width - 48, r.Height - 22 - (withTimes ? 18 : 6));
        var all = pts.Select(p => p.V).Concat(target?.Select(p => p.V) ?? Enumerable.Empty<double>()).Where(v => v > -50).ToList();
        var (lo, hi, step) = NiceScale(0, all.Count > 0 ? all.Max() * (unit == "W" ? 1.1 : 1.05) : unit == "W" ? 40 : 60, unit == "W" ? 20 : 40, true);
        using var grid = new Pen(Color.FromArgb(45, 50, 60));
        for (int i = 0; i <= 4; i++)
        {
            int y = plot.Bottom - plot.Height * i / 4;
            g.DrawLine(grid, plot.Left, y, plot.Right, y);
            if (i % 2 == 0) g.DrawString(Num(lo + step * i, step < 1 ? "0.0" : "0"), fS, Brushes.Gray, r.X + 2, y - 7);
        }
        // Times: quarters of the session / the print, 24 h every 6 h; the lines on every chart, the labels under the last.
        var ticks = new List<(long T, string Label)>();
        string Local(long t) => DateTimeOffset.FromUnixTimeSeconds(t).ToLocalTime().ToString("HH:mm", Inv);
        long now = NowS;
        if (to - from > 80_000) for (int hb = 24; hb >= 0; hb -= 6) ticks.Add((now - hb * 3600L, hb == 0 ? "teraz" : Local(now - hb * 3600L)));
        else for (int i = 0; i <= 4; i++) { long t = from + (to - from) * i / 4; ticks.Add((t, i == 4 && to == now ? "teraz" : Local(t))); }
        float X(long t) => plot.Left + (float)(plot.Width * (t - from) / (double)Math.Max(1, to - from));
        float Y(double v) => plot.Bottom - (float)(plot.Height * Math.Clamp((v - lo) / (hi - lo), -0.02, 1.02));
        foreach (var (t, lab) in ticks)
        {
            float x = X(t);
            g.DrawLine(grid, x, plot.Top, x, plot.Bottom);
            if (withTimes) g.DrawString(lab, fS, Brushes.Gray, Math.Clamp(x - 14, plot.Left - 10, plot.Right - 30), plot.Bottom + 2);
        }
        if (why is not null)
        {
            g.DrawString(why, fS, Brushes.DimGray, plot.X + 6, plot.Y + plot.Height / 2 - 8);
            return;
        }
        List<List<PointF>> Runs(List<(long T, double V)> src)
        {
            var runs = new List<List<PointF>>();
            List<PointF>? run = null;
            int col = int.MinValue;
            double sum = 0;
            int cnt = 0;
            long last = long.MinValue;
            void Close() { if (run is not null && cnt > 0) run.Add(new PointF(plot.Left + col, Y(sum / cnt))); cnt = 0; sum = 0; }
            foreach (var (t, v) in src.Where(p => p.T >= from - gapS && p.T <= to + gapS).OrderBy(p => p.T))
            {
                int c = (int)Math.Round(X(t) - plot.Left);
                if (run is null || t - last > gapS)
                {
                    Close();
                    run = new List<PointF>();
                    runs.Add(run);
                    col = c;
                }
                else if (c != col) { Close(); col = c; }
                sum += v;
                cnt++;
                last = t;
            }
            Close();
            return runs;
        }
        var clip = g.Clip;
        g.SetClip(new Rectangle(plot.X, plot.Y - 2, plot.Width + 1, plot.Height + 4));
        if (target is not null)
        {
            using var dash = new Pen(Color.FromArgb(150, color), 1.2f) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash };
            foreach (var run in Runs(target))
                if (run.Count >= 2) g.DrawLines(dash, run.ToArray());
        }
        using var pen = new Pen(color, 1.8f);
        using var fill = new SolidBrush(Color.FromArgb(45, color));
        foreach (var run in Runs(pts))
        {
            if (run.Count < 2) continue;
            if (unit == "W") g.FillPolygon(fill, run.Concat(new[] { new PointF(run[^1].X, plot.Bottom), new PointF(run[0].X, plot.Bottom) }).ToArray());
            g.DrawLines(pen, run.ToArray());
        }
        g.Clip = clip;
    }

    /// <summary>The "Konsola" tab: the printer's last lines as prusa-wifi keeps them (read only - no keyboard on the panel).</summary>
    private static void DrawPrusaConsole(Graphics g)
    {
        using var fMono = new Font("Consolas", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fText = new Font("Segoe UI", 15, FontStyle.Regular, GraphicsUnit.Pixel);
        using var bg = new SolidBrush(Color.FromArgb(20, 23, 29));
        using var sent = new SolidBrush(Color.FromArgb(150, 190, 230));
        using var note = new SolidBrush(Gold);
        var box = PrConsView;
        g.FillRectangle(bg, box);
        var lines = _prs?.Cons ?? Array.Empty<string>();
        if (lines.Length == 0)
        {
            g.DrawString(PrusaDead ? "Router nie odpowiada." : "Konsola pusta (albo jeszcze nie odczytana).", fText, Brushes.Gray, box.X + 8, box.Y + 8);
            return;
        }
        const int lh = PrConsLineH;
        int maxScroll = PrConsMaxScroll(lines.Length), scroll = PrConsScroll;
        int right = box.Right - (maxScroll > 0 ? PrConsBarRoom : 0);
        var fmt = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };
        g.SetClip(box);
        for (int i = Math.Max(0, (scroll - 4) / lh); i < lines.Length; i++)
        {
            int y = box.Y + 4 + i * lh - scroll;
            if (y >= box.Bottom) break;
            string l = lines[i];
            // prusa-wifi's marks: "> " sent, "< " the printer's answer, "! " its own note (gold); errors red.
            Brush b = l.Contains("Error", StringComparison.OrdinalIgnoreCase) || l.Contains("błąd", StringComparison.OrdinalIgnoreCase) ? Brushes.IndianRed
                    : l.StartsWith(">") ? sent : l.StartsWith("!") ? note : Brushes.LightGray;
            g.DrawString(l, fMono, b, new RectangleF(box.X + 6, y, right - box.X - 12, lh), fmt);
        }
        g.ResetClip();
        if (maxScroll > 0)
        {
            // The bar at the side, as the card's list's (a finger on it moves the lines).
            using var track = new SolidBrush(Color.FromArgb(40, 44, 52));
            using var thumb = new SolidBrush(Color.FromArgb(150, 156, 166));
            int bx = box.Right - 10, viewH = box.Height;
            g.FillRectangle(track, bx, box.Y, 8, viewH);
            int thH = Math.Max(30, (int)(viewH * (double)viewH / PrConsContentH(lines.Length)));
            g.FillRectangle(thumb, bx, box.Y + (int)Math.Round((viewH - thH) * (scroll / (double)maxScroll)), 8, thH);
        }
    }
}
