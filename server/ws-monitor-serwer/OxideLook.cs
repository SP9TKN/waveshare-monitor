using System.Drawing;
using System.Globalization;
using System.Text.RegularExpressions;

namespace CydMonitor;

/// <summary>
/// SDR Oxide's waterfall look for the panel's own waterfalls (2.12.2026, user: "chciałbym po prostu
/// mieć te same kolory na ekranie i monitorze"):
///  * the palette chosen in Oxide (config.toml waterfall_palette), the same gradients as Oxide's
///    colormap.rs;
///  * the levels (floor, contrast) are the panel's own since 3.12: the lupa's sliders, saved in
///    settings.json, independent of Oxide (user: "niezależnie"). Oxide's floor and ceiling (data\app.ron,
///    the views of radio 0 and radio 1: db_floor / db_ceil) gave only the starting point, once;
///  * Oxide's floor flattening (flatten: a quiet column lifted to its neighbours' floor, never
///    lowered, at most 20 dB, smoothed over rows);
///  * the palette and flattening re-read whenever Oxide saves its files.
/// The spectrum here is this server's own (ScannerWeb: 2048 points over the 250 kS/s I/Q, each
/// column the strongest of four bins), Oxide's is 4096 points with held peaks per row: the noise
/// reads higher here by about <see cref="OffsetDb"/> - part of that starting point.
/// </summary>
internal static class OxideLook
{
    /// <summary>dB this side's waterfall reads above Oxide's for the same noise (see the class note).</summary>
    // 5 dB estimated, then 3 dB darker twice (2.12, user looking at both: "dalej zbyt jasno daj ciemniej
    // o 3db", "daj jeszcze 3db ciemniej").
    public static readonly double[] OffsetDb = { 9.0, 9.0 };   // then 2 dB brighter ("daj 2db jaśniej")

    /// <summary>Oxide's floor-to-ceiling range is widened this much on the panel (the floor stays): less
    /// contrast (2.12, user: "kontrast za duży"; this side's rows average two transforms where Oxide
    /// draws held peaks, so the same range looks harder here).</summary>
    public const float RangeScale = 1.5f;   // 1.25, then "i mniej kontrastu"

    private const float FlattenMaxLiftDb = 20f, FlattenAlpha = 0.08f;
    private const int FlattenSegments = 128;
    private const long CheckEveryMs = 5000;

    private static readonly object Lock = new();
    private static int[] _lut = Gradient(Anchors(0));
    private static int _palette;
    private static readonly float[] _floor = { -80f, -90f }, _ceil = { -40f, -40f };
    private static readonly bool[] _flatten = { true, true }, _auto = { false, false };
    private static readonly bool[] _logged = new bool[2];
    private static DateTime _ronAt, _tomlAt;
    private static long _checkedAt = long.MinValue / 2;

    private static string Data => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "sdroxide", "data");
    private static string Config => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "sdroxide", "sdroxide", "config");

    /// <summary>The palette, ARGB, 256 entries.</summary>
    public static int[] Lut
    {
        get
        {
            Refresh();
            int own = _panelPalette;
            if (own < 0) return _lut;
            lock (Lock)
            {
                if (_ownLutIndex != own) { _ownLut = Gradient(Anchors(own)); _ownLutIndex = own; }
                return _ownLut!;
            }
        }
    }

    // ---- the panel's own palette (3.12, user: "abym mógł ustawić kolory jak chcę"): one of Oxide's 14, or
    // -1 = whatever Oxide uses (config.toml). The lupa's PALETA button steps through them; kept in settings. ----
    public static readonly string[] PaletteNames =
        { "Classic", "Viridis", "Gray", "Icom", "Neon", "Synthwave", "Matrix", "Tron", "Amber", "Rainbow", "Blue", "Calmer", "Compline", "Lauds" };
    private static volatile int _panelPalette = -1;
    private static int[]? _ownLut;
    private static int _ownLutIndex = -2;
    public static Action<int>? PaletteChanged;

    /// <summary>The panel's palette (index into <see cref="PaletteNames"/>), or -1 to follow Oxide.</summary>
    public static int PanelPalette { get => _panelPalette; set => _panelPalette = Math.Clamp(value, -1, PaletteNames.Length - 1); }

    /// <summary>The palette shown: the panel's own, or Oxide's while it follows Oxide (<see cref="FollowsOxide"/>).</summary>
    public static string PaletteLabel => PaletteNames[_panelPalette >= 0 ? _panelPalette : Math.Clamp(_palette, 0, PaletteNames.Length - 1)];
    public static bool FollowsOxide => _panelPalette < 0;

    /// <summary>The next palette: Oxide's own, then each of the 14 in Oxide's order, then Oxide's again.</summary>
    public static void NextPalette()
    {
        int p = _panelPalette + 1;
        PanelPalette = p >= PaletteNames.Length ? -1 : p;
        PaletteChanged?.Invoke(_panelPalette);
    }

    // ---- Oxide's spectrum line (3.12, user: "pasek widma zachowuje się inaczej, ma inną rozpiętość, zrób
    // tak samo"): Oxide maps it over the view's db_floor..db_ceil like the waterfall, averages it (config.toml
    // spectrum_speed: Fast 0, Medium 0.1 s, Slow 0.2 s, sdroxide-types ui.rs spectrum_avg_tc), draws it on a
    // gradient (spectrum_gradient, gradient_top / gradient_bottom) and fills under it only with spectrum_fill. ----
    /// <summary>Oxide's spectrum averaging time constant in seconds (0 = none).</summary>
    public static double SpectrumTc { get; private set; } = 0.1;
    /// <summary>The spectrum's background, top and bottom (a gradient), or null for black.</summary>
    public static (Color Top, Color Bottom)? SpectrumGradient { get; private set; } = (Color.FromArgb(64, 0, 0), Color.Black);
    /// <summary>Fill under the line (Oxide's spectrum_fill), its colour.</summary>
    public static Color? SpectrumFill { get; private set; }

    private static void ReadSpectrumLook(string cfg)
    {
        string speed = Regex.Match(cfg, @"(?m)^\s*spectrum_speed\s*=\s*""(\w+)""").Groups[1].Value;
        SpectrumTc = speed switch { "Slow" => 0.2, "Fast" or "Faster" or "Fastest" => 0.0, _ => 0.1 };
        Color? Rgb(string key)
        {
            var c = Regex.Match(cfg, key + @"\s*=\s*\[\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)");
            return c.Success ? Color.FromArgb(Math.Min(255, int.Parse(c.Groups[1].Value)), Math.Min(255, int.Parse(c.Groups[2].Value)),
                                              Math.Min(255, int.Parse(c.Groups[3].Value))) : null;
        }
        bool gradient = !Regex.IsMatch(cfg, @"(?m)^\s*spectrum_gradient\s*=\s*false");
        SpectrumGradient = gradient ? (Rgb("gradient_top") ?? Color.FromArgb(64, 0, 0), Rgb("gradient_bottom") ?? Color.Black) : null;
        SpectrumFill = Regex.IsMatch(cfg, @"(?m)^\s*spectrum_fill\s*=\s*true") ? Rgb("spectrum_fill_color") ?? Color.FromArgb(120, 220, 255) : null;
    }

    // ---- Oxide's numbers (3.12, user: "nie umiem ustawić takiego samego widoku jak w Oxide"): this side's
    // spectrum reads about OxideOffsetDb higher than Oxide's for the same noise (its own FFT and scaling;
    // 9 dB by eye on 2.12; measured 3.12 on 70 cm from a screenshot of Oxide and the panel's own colours, same
    // levels: the noise sat ~1 dB lower in the palette with 10, so 9). The levels bar shows Oxide's numbers,
    // and its "jak Oxide" button takes Oxide's floor and ceiling as they are. ----
    public const double OxideOffsetDb = 7;   // 9 with 512 points; 3.12 at 1024: Oxide's line on its own dB scale (screenshot) -84.8 vs ours -78.4, palette 7.8

    /// <summary>Radio r's levels as Oxide has them (app.ron): its floor and ceiling, on this side's scale.</summary>
    public static void SyncFromOxide(int r)
    {
        Refresh();
        double floor, ceil;
        lock (Lock) { floor = _floor[r]; ceil = _ceil[r]; }
        SetLevel(r, floor + OxideOffsetDb, ceil - floor, commit: true);
    }

    /// <summary>Re-reads Oxide's files when they changed (at most every few seconds).</summary>
    public static void Refresh()
    {
        long now = Environment.TickCount64;
        if (now - _checkedAt < CheckEveryMs) return;
        _checkedAt = now;
        try
        {
            string toml = Path.Combine(Config, "config.toml");
            var t = File.Exists(toml) ? File.GetLastWriteTimeUtc(toml) : default;
            if (t != _tomlAt)
            {
                _tomlAt = t;
                string cfg = File.ReadAllText(toml);
                var m = Regex.Match(cfg, @"(?m)^\s*waterfall_palette\s*=\s*(\d+)");
                int p = m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
                ReadSpectrumLook(cfg);
                if (p != _palette || _lut is null)
                {
                    lock (Lock) { _palette = p; _lut = Gradient(Anchors(p)); }
                    Console.WriteLine($"\n  [skaner] paleta wodospadu z Oxide: {p}");
                }
            }
            string ron = Path.Combine(Data, "app.ron");
            var r = File.Exists(ron) ? File.GetLastWriteTimeUtc(ron) : default;
            if (r != _ronAt)
            {
                _ronAt = r;
                ReadViews(File.ReadAllText(ron));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException) { }
    }

    // app.ron: "view" is radio 0's view, "view:1" radio 1's (one line each, RON inside a string whose
    // own quotes are escaped, driver:\"rtlsdr\" - the value runs to the first unescaped quote; 2.12:
    // read up to the first quote it stopped before db_floor, and every radio looked like FIT on).
    private static void ReadViews(string text)
    {
        foreach (Match m in Regex.Matches(text, "\"view(?::(\\d+))?\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\""))
        {
            int radio = m.Groups[1].Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            if (radio < 0 || radio > 1) continue;
            string v = m.Groups[2].Value;
            float? Num(string key)
            {
                var k = Regex.Match(v, key + @":(-?[\d.]+)");
                return k.Success && float.TryParse(k.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : null;
            }
            bool? Flag(string key)
            {
                var k = Regex.Match(v, key + @":(true|false)");
                return k.Success ? k.Groups[1].Value == "true" : null;
            }
            bool changed;
            lock (Lock)
            {
                var was = (_floor[radio], _ceil[radio], _flatten[radio], _auto[radio]);
                if (Num("db_floor") is { } fl && Num("db_ceil") is { } ce && ce > fl) { _floor[radio] = fl; _ceil[radio] = ce; }
                _flatten[radio] = Flag("flatten") ?? true;
                _auto[radio] = Flag("auto_fit") ?? true;
                changed = was != (_floor[radio], _ceil[radio], _flatten[radio], _auto[radio]) || !_logged[radio];
                _logged[radio] = true;
            }
            // Oxide saves the file often; only a change is news.
            if (changed)
                Console.WriteLine($"\n  [skaner] Oxide, radio {radio + 1}: tlo {_floor[radio]} dB, gora {_ceil[radio]} dB" +
                                  $"{(_auto[radio] ? ", FIT" : "")}{(_flatten[radio] ? ", wyrownanie tla" : "")} (poziomy panelu wlasne, z suwakow lupy)");
        }
    }

    // ---- the panel's own levels (3.12, user: floor and contrast sliders on the lupa, "niezależnie" of
    // Oxide): per radio the floor in dB on this side's scale and the range from the floor to the top
    // colour in dB. Oxide still gives the palette and the flattening; its levels (and FIT) only the
    // starting point, once, when nothing is saved yet: the look the panel had on 2.12. ----
    public const double FloorMin = -120, FloorMax = -10, RangeMin = 10, RangeMax = 120;   // the levels bar: -120..0 dB
    private static readonly double[] _ownFloor = { double.NaN, double.NaN }, _ownRange = { double.NaN, double.NaN };

    /// <summary>The levels settled (a slider let go, or the first ones taken from Oxide): to be saved.</summary>
    public static Action<double[], double[]>? LevelsChanged;

    /// <summary>The levels from the settings (null or NaN entries: none yet).</summary>
    public static void SetLevels(double[]? floor, double[]? range)
    {
        lock (Lock)
            for (int r = 0; r < 2; r++)
            {
                _ownFloor[r] = floor is { Length: > 1 } f && !double.IsNaN(f[r]) ? Math.Clamp(f[r], FloorMin, FloorMax) : double.NaN;
                _ownRange[r] = range is { Length: > 1 } g && !double.IsNaN(g[r]) ? Math.Clamp(g[r], RangeMin, RangeMax) : double.NaN;
            }
    }

    /// <summary>Radio r's floor (dB, this side's scale) and floor-to-top range (dB) on the panel.</summary>
    public static (double Floor, double Range) Levels(int r)
    {
        Refresh();
        bool fresh = false;
        double[] floors, ranges;
        lock (Lock)
        {
            for (int k = 0; k < 2; k++)
            {
                if (!double.IsNaN(_ownFloor[k]) && !double.IsNaN(_ownRange[k])) continue;
                // Once: what the panel showed until now - Oxide's floor raised by OffsetDb, its range widened by RangeScale.
                _ownFloor[k] = Math.Clamp(Math.Round(_floor[k] + OffsetDb[k]), FloorMin, FloorMax);
                _ownRange[k] = Math.Clamp(Math.Round((_ceil[k] - _floor[k]) * RangeScale), RangeMin, RangeMax);
                fresh = true;
            }
            floors = (double[])_ownFloor.Clone();
            ranges = (double[])_ownRange.Clone();
        }
        if (fresh) LevelsChanged?.Invoke(floors, ranges);
        return (floors[r], ranges[r]);
    }

    /// <summary>A slider moved (commit: let go, then saved through LevelsChanged).</summary>
    public static void SetLevel(int r, double? floor, double? range, bool commit)
    {
        Levels(r);
        double[] floors, ranges;
        lock (Lock)
        {
            if (floor is { } f) _ownFloor[r] = Math.Clamp(Math.Round(f), FloorMin, FloorMax);
            if (range is { } g) _ownRange[r] = Math.Clamp(Math.Round(g), RangeMin, RangeMax);
            floors = (double[])_ownFloor.Clone();
            ranges = (double[])_ownRange.Clone();
        }
        if (commit) LevelsChanged?.Invoke(floors, ranges);
    }

    // ---- codes (3.12): a waterfall's pixels as the signal in dB, one byte each - the scanner page's own
    // byte scale (-150..0 dBFS in 150/255 dB steps), 255 = the filter's edge. The colours are a table
    // per radio (floor, contrast, palette): the panel keeps the codes, a new floor or contrast is only
    // a new table (DeviceSession: MSG_WFLUT), drawn from its memory at once. ----
    public const double CodeDb0 = -150, CodeStep = 150.0 / 255;
    public const byte EdgeCode = 255;
    /// <summary>The filter's edges: between the dim grey of 2.12 and the white of 3.12 ("zrób pośrodku"), then 15 %
    /// brighter and dashed (3.12, user: "linie BW 15 procent widoczniejsze, ale przerywane").</summary>
    public const int EdgeArgb = unchecked((int)0xFFA1A1A7);

    /// <summary>
    /// One row of radio r: columns in dBFS (this side's scale) to codes, flattened as Oxide does (in dB).
    /// flat holds the row-to-row flattening state for this width (resized as needed).
    /// </summary>
    public static byte[] Codes(int r, double[] dbfs, ref float[] flat)
    {
        Refresh();
        bool flatten;
        lock (Lock) flatten = _flatten[r];
        int n = dbfs.Length;
        var db = new float[n];
        for (int i = 0; i < n; i++) db[i] = (float)dbfs[i];
        if (flatten)
        {
            if (flat.Length != n) flat = new float[n];
            FlattenDb(db, flat);
        }
        var codes = new byte[n];
        for (int i = 0; i < n; i++) codes[i] = (byte)Math.Clamp(Math.Round((db[i] - CodeDb0) / CodeStep), 0, 254);
        return codes;
    }

    /// <summary>Radio r's colours for the codes, ARGB: its floor and contrast over Oxide's palette, the edge grey at 255.</summary>
    public static int[] LutArgb(int r)
    {
        var (fl, rg) = Levels(r);
        var pal = Lut;
        var lut = new int[256];
        for (int c = 0; c < 255; c++)
        {
            double db = CodeDb0 + c * CodeStep;
            lut[c] = pal[(int)Math.Clamp(Math.Round((db - fl) / rg * 255), 0, 255)];
        }
        lut[EdgeCode] = EdgeArgb;
        return lut;
    }

    // Oxide's flatten_offsets + apply_offsets (waterfall_gpu.rs), as Flatten below but on dB, so the
    // codes do not depend on the floor and contrast: each column lifted towards the row's mean by the
    // difference to its neighbourhood's mean, never lowered, at most FlattenMaxLiftDb, the lift moving
    // 8 % of the way per row.
    // A column at or below NoDataDb has no data (a lupa window past its radio's IQ, ScannerScreen.ColumnsPow): left out of
    // the baseline and the means, never lifted (3.12, review: those columns pulled the baseline down - the flattening
    // went off for the real ones - and built up a lift that showed as a bright band once data came back).
    private const float NoDataDb = -199f;

    private static void FlattenDb(float[] db, float[] prev)
    {
        int n = db.Length;
        if (n == 0) return;
        float baseline = 0;
        int have = 0;
        foreach (var v in db)
            if (v > NoDataDb) { baseline += v; have++; }
        if (have == 0) return;
        baseline /= have;
        int seg = Math.Max(4, n / FlattenSegments);
        int segs = (n + seg - 1) / seg;
        var means = new float[segs];
        for (int s = 0; s < segs; s++)
        {
            int lo = s * seg, hi = Math.Min(n, (s + 1) * seg);
            float sum = 0;
            int k = 0;
            for (int i = lo; i < hi; i++)
                if (db[i] > NoDataDb) { sum += db[i]; k++; }
            means[s] = k > 0 ? sum / k : baseline;   // a stretch with no data: nothing to lift
        }
        float Get(int s) => s < 0 ? means[0] : s >= segs ? means[segs - 1] : means[s];
        for (int i = 0; i < n; i++)
        {
            if (db[i] <= NoDataDb) { prev[i] = 0; continue; }
            float t = i / (float)seg - 0.5f;
            float s0 = MathF.Floor(t);
            float f = t - s0;
            float at = Get((int)s0) + (Get((int)s0 + 1) - Get((int)s0)) * f;
            float target = Math.Clamp(baseline - at, 0f, FlattenMaxLiftDb);
            prev[i] = Math.Clamp(prev[i] + (target - prev[i]) * FlattenAlpha, 0f, FlattenMaxLiftDb);
            db[i] += prev[i];
        }
    }

    // ---- Oxide's palettes (colormap.rs), by index ----

    private static (float T, int R, int G, int B)[] Anchors(int index) => index switch
    {
        0 => new[] { (0f, 0, 0, 0), (0.25f, 0, 0, 160), (0.45f, 0, 180, 200), (0.60f, 40, 200, 60), (0.75f, 230, 230, 40), (0.90f, 240, 60, 30), (1f, 255, 255, 255) },
        1 => new[] { (0f, 68, 1, 84), (0.25f, 59, 82, 139), (0.50f, 33, 145, 140), (0.75f, 94, 201, 98), (1f, 253, 231, 37) },
        3 => new[] { (0f, 0, 0, 0), (0.12f, 0, 0, 92), (0.30f, 0, 40, 210), (0.46f, 0, 170, 220), (0.58f, 0, 210, 180), (0.70f, 40, 210, 40), (0.83f, 235, 235, 30), (0.93f, 242, 130, 20), (1f, 230, 20, 20) },
        4 => new[] { (0f, 0, 0, 0), (0.18f, 24, 0, 48), (0.38f, 96, 0, 140), (0.56f, 210, 0, 190), (0.72f, 255, 44, 130), (0.86f, 70, 220, 255), (1f, 235, 255, 255) },
        5 => new[] { (0f, 8, 0, 20), (0.22f, 58, 0, 92), (0.42f, 150, 12, 130), (0.60f, 240, 40, 110), (0.75f, 255, 96, 74), (0.88f, 255, 158, 44), (1f, 255, 232, 120) },
        6 => new[] { (0f, 0, 0, 0), (0.30f, 0, 36, 8), (0.55f, 0, 150, 40), (0.78f, 46, 240, 88), (1f, 200, 255, 205) },
        7 => new[] { (0f, 0, 0, 0), (0.28f, 0, 18, 58), (0.52f, 0, 168, 232), (0.72f, 120, 238, 255), (0.86f, 244, 252, 255), (1f, 255, 150, 26) },
        8 => new[] { (0f, 0, 0, 0), (0.18f, 26, 12, 0), (0.38f, 92, 42, 0), (0.56f, 176, 86, 0), (0.72f, 255, 176, 0), (0.88f, 255, 210, 96), (1f, 255, 234, 204) },
        9 => new[] { (0f, 0, 0, 0), (0.10f, 40, 0, 70), (0.22f, 90, 0, 200), (0.34f, 0, 80, 255), (0.46f, 0, 200, 230), (0.58f, 0, 220, 80), (0.70f, 200, 240, 0), (0.80f, 255, 180, 0), (0.90f, 255, 70, 30), (1f, 255, 255, 255) },
        10 => new[] { (0f, 0, 0, 32), (0.15f, 0, 0, 80), (0.28f, 0, 0, 145), (0.38f, 30, 144, 255), (0.46f, 255, 255, 255), (0.54f, 255, 255, 0), (0.66f, 254, 109, 22), (0.78f, 255, 0, 0), (0.89f, 198, 0, 0), (1f, 117, 0, 0) },
        11 => new[] { (0f, 0, 0, 0), (0.26f, 9, 21, 34), (0.50f, 16, 90, 104), (0.68f, 80, 190, 190), (0.82f, 139, 224, 219), (0.93f, 214, 246, 244), (1f, 243, 183, 111) },
        12 => new[] { (0f, 0, 0, 0), (0.22f, 15, 17, 20), (0.40f, 40, 44, 52), (0.56f, 81, 87, 97), (0.70f, 139, 145, 154), (0.84f, 180, 192, 200), (0.93f, 224, 220, 212), (1f, 212, 204, 180) },
        13 => new[] { (0f, 0, 0, 0), (0.24f, 26, 29, 33), (0.42f, 74, 77, 81), (0.56f, 90, 107, 90), (0.68f, 100, 117, 125), (0.80f, 139, 102, 102), (0.92f, 184, 181, 176), (1f, 240, 239, 235) },
        _ => new[] { (0f, 0, 0, 0), (1f, 255, 255, 255) },   // Gray (2) and anything unknown
    };

    // Oxide's gradient(): piecewise linear, truncated to a byte as Rust's `as u8` does.
    private static int[] Gradient((float T, int R, int G, int B)[] a)
    {
        var lut = new int[256];
        for (int i = 0; i < 256; i++)
        {
            float t = i / 255f;
            int k = 0;
            while (k < a.Length - 2 && t > a[k + 1].T) k++;
            var (t0, r0, g0, b0) = a[k];
            var (t1, r1, g1, b1) = a[k + 1];
            float f = t1 > t0 ? Math.Clamp((t - t0) / (t1 - t0), 0f, 1f) : 0f;
            int r = (int)(r0 + f * (r1 - r0)), g = (int)(g0 + f * (g1 - g0)), b = (int)(b0 + f * (b1 - b0));
            lut[i] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
        }
        return lut;
    }
}
