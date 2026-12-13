using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace CydMonitor;

/// <summary>
/// The panel's own screens, drawn here and sent like the mirror (27.11): the panel's top bar
/// picks one (OPT_SCREEN). 0 is the mirror of the monitor, 1 the scanner (the panel's own page
/// for now), and these: the weather from the Heltec V3's four templates, power (Tuya), settings.
/// </summary>
internal sealed class PanelScreens
{
    public const int Monitor = 0, Scanner = 1, Weather = 2, Power = 3, Settings = 4, Camera = 5, Aprs = 6;

    private readonly Options _opt;
    private readonly int[] _pixels = new int[Proto.W * Proto.H];
    private string _drawnKey = "";

    public PanelScreens(Options opt) => _opt = opt;

    // ---- the lupa on the panel's own screens (13.12, user: "lupa niech działa na wszystkich ekranach panelu", "przesuwanie
    // paluchem pod lupą"): the picture twice as big, pixels doubled (sharp), a quarter of it - from (LupaX, LupaY) - over
    // the whole screen; a finger moves the view, a tap works the place under it (DeviceSession maps it). ----
    public bool LupaOn { get; private set; }
    public int LupaX { get; private set; }
    public int LupaY { get; private set; }
    public static bool LupaScreen(int screen) => screen is Weather or Power or Settings or Camera or Aprs;

    public void LupaToggle()
    {
        LupaOn = !LupaOn;
        if (LupaOn) LupaMove(Proto.W / 4, Proto.H / 4);   // the middle
    }

    public void LupaOff() => LupaOn = false;

    public void LupaMove(int x, int y)
    {
        LupaX = Math.Clamp(x, 0, Proto.W / 2);
        LupaY = Math.Clamp(y, 0, Proto.H / 2);
    }

    /// <summary>A point of the magnified picture as a point of the screen's own.</summary>
    public (int X, int Y) LupaMap(int x, int y) => (LupaX + x / 2, LupaY + y / 2);

    /// <summary>The screen's picture, 0xAARRGGBB, W x H; true when it is new since the last call.</summary>
    public bool Render(int screen, out int[] pixels)
    {
        pixels = _pixels;
        bool light = !_opt.DarkTheme && screen != Weather;
        string key = (light ? "L" : "") + screen switch
        {
            Scanner => $"k{ScannerScreen.Version}",
            Power => $"p{PowerScreen.Key}",
            Camera => $"c{CameraScreen.Version}",
            Aprs => $"a{AprsScreen.Version}",
            Settings => $"u{_scroll}:{OpenList}:{_listScroll}:{PendingDelete}:{string.Join(',', Enumerable.Range(0, SettingRows.Length).Select(r => SettingValue?.Invoke(r) ?? 0))}",
            Weather => $"w{_opt.WeatherIndex}{_opt.WeatherDark}{WeatherPages.Stamp(_opt.WeatherIndex)}{WeatherPages.Busy}{WeatherBar}",
            _ => $"s{screen}",
        };
        // A button lit while a finger holds it (12.12, PressLight): every screen but the scanner (it lights its own).
        if (screen != Scanner) key += $"|b{PressLight.Key}";
        bool lupa = LupaOn && LupaScreen(screen);
        if (lupa) key += $"|z{LupaX},{LupaY}";
        if (key == _drawnKey) return false;
        _drawnKey = key;
        using var bmp = new Bitmap(Proto.W, Proto.H, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            AprsScreen.Magnified = lupa && screen == Aprs;
            if (lupa)
            {
                // Under the lupa drawn twice as big rather than its pixels doubled (13.12, user: "czy jak zoomuję
                // rozdzielczość może być lepsza"): text, lines and symbols sharp; only pictures (map tiles, the camera) grow.
                g.ScaleTransform(2, 2);
                g.TranslateTransform(-LupaX, -LupaY);
            }
            switch (screen)
            {
                case Scanner: ScannerScreen.Draw(g); break;
                case Weather: DrawWeather(g); break;
                case Power: PowerScreen.Draw(g); break;
                case Camera: CameraScreen.Draw(g); break;
                case Aprs: AprsScreen.Draw(g); break;
                default: DrawSettings(g); break;
            }
        }
        if (screen != Scanner) PressLight.FrameDone();
        var data = bmp.LockBits(new Rectangle(0, 0, Proto.W, Proto.H), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try { Marshal.Copy(data.Scan0, _pixels, 0, _pixels.Length); }
        finally { bmp.UnlockBits(data); }
        if (light)
        {
            var keep = screen switch
            {
                Scanner => ScannerScreen.DarkAreas,
                Camera => CameraScreen.VideoAreas,
                Aprs => AprsScreen.KeepAreas,
                _ => Array.Empty<Rectangle>(),
            };
            // Under the lupa where they are now: twice as big, moved by the view.
            if (lupa) keep = keep.Select(r => new Rectangle((r.X - LupaX) * 2, (r.Y - LupaY) * 2, r.Width * 2, r.Height * 2)).ToArray();
            Lighten(_pixels, keep);
        }
        return true;
    }

    /// <summary>
    /// The panel's light mode for its own screens (27.11, user: light / dark for every screen, the
    /// weather keeping its own): the dark drawing turned light pixel by pixel - invert, then hue
    /// +180 degrees (the weather's dark mode the other way round): backgrounds go light, text dark,
    /// colours keep their hue. What reads better dark stays dark (keep): the scanner's spectrum and
    /// waterfall, the camera's picture.
    /// </summary>
    private static void Lighten(int[] px, Rectangle[] keep)
    {
        int lastIn = 0, lastOut = 0;
        bool have = false;
        for (int y = 0; y < Proto.H; y++)
        {
            int row = y * Proto.W;
            for (int x = 0; x < Proto.W; x++)
            {
                bool skip = false;
                foreach (var k in keep)
                    if (x >= k.Left && x < k.Right && y >= k.Top && y < k.Bottom) { skip = true; break; }
                if (skip) continue;
                int i = row + x, c = px[i];
                if (have && c == lastIn) { px[i] = lastOut; continue; }   // flat areas: the same colour again
                int r = 255 - ((c >> 16) & 255), g = 255 - ((c >> 8) & 255), b = 255 - (c & 255);
                int nr = Math.Clamp((-588 * r + 1464 * g + 147 * b) >> 10, 0, 255);
                int ng = Math.Clamp((436 * r + 440 * g + 147 * b) >> 10, 0, 255);
                int nb = Math.Clamp((436 * r + 1464 * g - 877 * b) >> 10, 0, 255);
                int o = (int)(0xFF000000u | (uint)(nr << 16) | (uint)(ng << 8) | (uint)nb);
                lastIn = c; lastOut = o; have = true;
                px[i] = o;
            }
        }
    }

    // ---------------------------------------------------------------- settings
    /// <summary>A row of the settings screen: buttons (Options), or a value from Min to Max shown by Fmt -
    /// a slider, or with List a drop-down list of the values (a plug's place, 2.12.2026: "suwaki nie pasują").</summary>
    public sealed record SettingRow(string Label, string[]? Options, int Min = 0, int Max = 0, Func<int, string>? Fmt = null, bool List = false)
    {
        public bool Slider => Options is null && !List;
        public string Show(int v) => Options is null ? Fmt?.Invoke(v) ?? v.ToString() : Options[Math.Clamp(v, 0, Options.Length - 1)];
    }

    /// <summary>The settings screen's rows (DeviceSession applies them): sliders for the values, buttons for on / off.</summary>
    private static readonly SettingRow[] BaseRows =
    {
        new("Wygaszanie ekranu", null, 0, 60, v => v == 0 ? "nigdy" : $"{v} min"),
        new("Sterowanie palcem", new[] { "dotyk Windows", "gładzik" }),
        // The whole panel light or dark (the moon on the bar too); the weather has its own (row 11).
        new("Tryb ciemny", new[] { "wył.", "wł." }),
        // Up to 60: above it the filter (4.5x at 100) rings round every edge (27.11: 72 "popsulo ekran").
        new("Wyostrzenie obrazu", null, 0, 60),
        new("Statystyki na pasku", new[] { "wył.", "wł." }),
        new("Jasność", null, 10, 100),
        new("Kontrast", null, -32, 32, v => v > 0 ? "+" + v : v.ToString()),
        // Invariant culture only: the project runs with InvariantGlobalization (pl-PL threw, 27.11).
        new("Gamma", null, 50, 200, v => (v / 100.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture).Replace('.', ',')),
        new("Dymek skanera", null, 0, 10, v => v == 0 ? "wył." : $"{v} s"),
        new("Orientacja ekranu", new[] { "normalna", "180°", "pion 90°" }),
        new("Cena prądu (za kWh)", null, 30, 250, v => (v / 100.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture).Replace('.', ',') + " zł"),
        new("Pogoda: tryb ciemny", new[] { "wył.", "wł." }),
    };

    /// <summary>The first plug row: after it one row per Tuya plug, its place on the power screen.</summary>
    public static int PlugRow0 => BaseRows.Length;

    /// <summary>The rows: the fixed ones, then one per plug of the power screen - a drop-down list from
    /// "ukryte" (0) to its place 1..N, 1 the top left tile, 5 the first of the second row (27.11,
    /// user: add / remove devices, then their order; a slider until 2.12).</summary>
    public static SettingRow[] SettingRows
    {
        get
        {
            var plugs = PowerScreen.AllPlugs;
            if (plugs.Count == 0) return BaseRows;
            var rows = new SettingRow[BaseRows.Length + plugs.Count];
            BaseRows.CopyTo(rows, 0);
            // Below the places "usuń" (12.12, user: "dobuduj usuwanie gniazdek ... na dole na liście pozycji
            // daj usuń"): its value is one past the last place (DeviceSession.SetSlider, PlugDeleteValue).
            // A plug whose "usuń" waits for its answer: the row asks (PendingDelete).
            int n = plugs.Count;
            var pend = PendingDelete;
            // The UPS's tile (12.12) is no plug of the Tuya account: placed or hidden, never deleted - no "usuń".
            for (int i = 0; i < n; i++)
                rows[BaseRows.Length + i] = plugs[i].Id == pend
                    ? new SettingRow($"Usunąć {plugs[i].Name}?", null, 0, 1, v => v == 1 ? "tak, usuń" : "nie, zostaw", List: true)
                    : new SettingRow("Prąd: " + plugs[i].Name, null, 0, plugs[i].Id is PowerScreen.UpsId or PowerScreen.PrusaId ? n : n + 1, v => PlugPlace(v, n), List: true);
            return rows;
        }
    }

    // "usuń" asks first (12.12, user: "Nie ma pytania „na pewno?” ... dodaj"): the plug's row turns into
    // "Usunąć …?" with "nie, zostaw" (0) / "tak, usuń" (1); unanswered for 60 s, or a tap beside the list,
    // and it is the plug's row again, nothing deleted.
    private static string? _pendingDelete;
    private static long _pendingUntil;
    /// <summary>The plug (id) whose deletion waits for "tak, usuń", or null.</summary>
    public static string? PendingDelete
    {
        get => _pendingDelete is { } id && Environment.TickCount64 < _pendingUntil ? id : null;
        set { _pendingDelete = value; _pendingUntil = Environment.TickCount64 + 60_000; }
    }
    private static string PlugPlace(int v, int n) => v == 0 ? "ukryte" : v > n ? "usuń" : $"poz. {v}";
    /// <summary>A plug row's value meaning "usuń": one past the last place.</summary>
    public static int PlugDeleteValue(int plugs) => plugs + 1;
    /// <summary>Set by the session: a row's value (a slider's own value, a button row's option).</summary>
    public Func<int, int>? SettingValue;
    /// <summary>Set by the session: a line about the link, at the bottom.</summary>
    public Func<string>? SettingInfo;
    private const int RowH = 46, RowTop = 4, OptX = 290;
    private const int TrackX0 = OptX + 16, TrackX1 = Proto.W - 108;   // a slider's track; its value right of it
    // The list scrolls (27.11: ten rows do not fit): what shows of it, and the bar on the right.
    private const int ViewH = Proto.H - 26;
    private const int ContentH = RowTop + 11 * RowH;   // rows + room to spare; see MaxScroll
    private const int BarX = Proto.W - 10, BarW = 6;
    public static int MaxScroll => Math.Max(0, RowTop + SettingRows.Length * RowH + 6 - ViewH);
    private static int _scroll;
    /// <summary>How far the list is scrolled (px).</summary>
    public static int Scroll { get => _scroll; set => _scroll = Math.Clamp(value, 0, MaxScroll); }
    /// <summary>The list's height against what shows of it: a finger on the scroll bar moves the list this much faster.</summary>
    public static double ScrollRatio => (RowTop + SettingRows.Length * RowH + 6) / (double)ViewH;
    /// <summary>A finger came down on the scroll bar.</summary>
    public static bool OnScrollBar(int x, int y) => x >= BarX - 18 && y < ViewH;

    private static Rectangle OptRect(int row, int opt, int count)
    {
        int w = (Proto.W - OptX - 20) / count;
        return new Rectangle(OptX + opt * w, RowTop + row * RowH + 4, w - 6, RowH - 8);
    }

    /// <summary>The slider row a finger came down on, if any (anywhere right of the labels).</summary>
    public static int? SliderAt(int x, int y)
    {
        if (y >= ViewH || x < OptX - 24 || x >= BarX - 18) return null;
        int yy = y + _scroll;
        if (yy < RowTop) return null;
        int row = (yy - RowTop) / RowH;
        return row < SettingRows.Length && SettingRows[row].Slider ? row : null;
    }

    /// <summary>A slider's value for a finger at x.</summary>
    public static int SliderValueAt(int row, int x)
    {
        var r = SettingRows[row];
        double f = Math.Clamp((x - TrackX0) / (double)(TrackX1 - TrackX0), 0, 1);
        return r.Min + (int)Math.Round(f * (r.Max - r.Min));
    }

    // ---- drop-down lists (List rows: a plug's place) ----
    // The row's field shows the value; a tap opens the list over the screen, under the field (or above
    // it, when it does not fit there); the current value lit; it scrolls when longer than the screen.
    private const int FieldX0 = OptX, FieldX1 = Proto.W - 30;
    private const int ListW = 230, ItemH = 40;
    private static int _openList = -1, _listScroll;

    private static Rectangle FieldRect(int row) => new(FieldX0, RowTop + row * RowH + 4, FieldX1 - FieldX0, RowH - 8);

    /// <summary>The row whose list is open, or -1.</summary>
    public static int OpenList => _openList < SettingRows.Length ? _openList : -1;

    /// <summary>Opens the list of a row, scrolled so its current value shows; -1 closes it.</summary>
    public static void OpenListAt(int row, int current)
    {
        _openList = row;
        _listScroll = 0;
        if (row < 0 || row >= SettingRows.Length) { _openList = -1; return; }
        var r = SettingRows[row];
        var box = ListRect();
        ListScroll = (current - r.Min) * ItemH - (box.Height - ItemH) / 2;
    }

    private static int ListItems => OpenList >= 0 ? SettingRows[OpenList].Max - SettingRows[OpenList].Min + 1 : 0;

    /// <summary>The open list's box, on the screen.</summary>
    private static Rectangle ListRect()
    {
        int row = OpenList;
        if (row < 0) return Rectangle.Empty;
        int h = Math.Min(ListItems * ItemH, ViewH - 12);
        var f = FieldRect(row);
        f.Offset(0, -_scroll);
        int x = FieldX1 - ListW;
        int y = f.Bottom + 2;
        if (y + h > ViewH - 4) y = f.Top - 2 - h;   // above the field instead
        if (y < 4) y = Math.Max(4, (ViewH - h) / 2);
        return new Rectangle(x, y, ListW, h);
    }

    /// <summary>How far the open list is scrolled (px).</summary>
    public static int ListScroll
    {
        get => _listScroll;
        set => _listScroll = Math.Clamp(value, 0, Math.Max(0, ListItems * ItemH - ListRect().Height));
    }

    /// <summary>Whether the open list is longer than its box.</summary>
    public static bool ListScrolls => OpenList >= 0 && ListItems * ItemH > ListRect().Height;

    /// <summary>A point inside the open list's box.</summary>
    public static bool InList(int x, int y) => OpenList >= 0 && ListRect().Contains(x, y);

    /// <summary>The value of the open list's item under a finger, if any.</summary>
    public static int? ListValueAt(int x, int y)
    {
        var box = ListRect();
        if (OpenList < 0 || !box.Contains(x, y)) return null;
        int i = (y - box.Y + _listScroll) / ItemH;
        return i >= 0 && i < ListItems ? SettingRows[OpenList].Min + i : null;
    }

    /// <summary>The List row whose field a finger tapped, if any.</summary>
    public static int? ListFieldAt(int x, int y)
    {
        if (y >= ViewH) return null;
        int yy = y + _scroll;
        for (int r = 0; r < SettingRows.Length; r++)
            if (SettingRows[r].List && FieldRect(r).Contains(x, yy)) return r;
        return null;
    }

    private void DrawSettings(Graphics g)
    {
        g.Clear(Color.FromArgb(14, 16, 20));
        using var fl = new Font("Segoe UI", 18, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fo = new Font("Segoe UI", 16, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fi = new Font("Segoe UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using var on = new SolidBrush(Color.FromArgb(0, 120, 190));
        using var off = new SolidBrush(Color.FromArgb(58, 62, 70));
        using var thumbEdge = new Pen(Color.FromArgb(0, 120, 190), 3f);
        g.SetClip(new Rectangle(0, 0, Proto.W, ViewH));
        g.TranslateTransform(0, -_scroll);
        for (int r = 0; r < SettingRows.Length; r++)
        {
            var row = SettingRows[r];
            int val = SettingValue?.Invoke(r) ?? 0;
            int y0 = RowTop + r * RowH;
            g.DrawString(row.Label, fl, Brushes.White, 14, y0 + 11);
            if (row.List)
            {
                // The field: the value and a down arrow; lit while its list is open.
                var fr = FieldRect(r);
                PressLight.Fill(g, r == OpenList ? on : off, fr, dy: _scroll);
                g.DrawString(row.Show(val), fo, Brushes.White, new RectangleF(fr.X + 14, fr.Y, fr.Width - 50, fr.Height),
                             new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center });
                int ax = fr.Right - 26, ay = fr.Y + fr.Height / 2 - 3;
                g.FillPolygon(Brushes.White, new[] { new Point(ax, ay), new Point(ax + 14, ay), new Point(ax + 7, ay + 8) });
                continue;
            }
            if (row.Slider)
            {
                // The track, filled up to the thumb, and the value right of it.
                int cy = y0 + RowH / 2;
                double f = Math.Clamp((val - row.Min) / (double)Math.Max(1, row.Max - row.Min), 0, 1);
                int tx = TrackX0 + (int)Math.Round(f * (TrackX1 - TrackX0));
                g.FillRectangle(off, TrackX0, cy - 4, TrackX1 - TrackX0, 8);
                if (tx > TrackX0) g.FillRectangle(on, TrackX0, cy - 4, tx - TrackX0, 8);
                g.FillEllipse(Brushes.White, tx - 13, cy - 13, 26, 26);
                g.DrawEllipse(thumbEdge, tx - 13, cy - 13, 26, 26);
                g.DrawString(row.Show(val), fo, Brushes.White, new RectangleF(TrackX1 + 20, y0 + 4, BarX - 18 - TrackX1 - 20, RowH - 8),
                             new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center });
                continue;
            }
            var opts = row.Options!;
            for (int o = 0; o < opts.Length; o++)
            {
                var rc = OptRect(r, o, opts.Length);
                PressLight.Fill(g, o == val ? on : off, rc, dy: _scroll);
                g.DrawString(opts[o], fo, Brushes.White, rc, center);
            }
        }
        g.ResetTransform();
        g.ResetClip();
        // The scroll bar: the track and, on it, what shows of the list.
        if (MaxScroll > 0)
        {
            using var track = new SolidBrush(Color.FromArgb(40, 44, 52));
            using var thumb = new SolidBrush(Color.FromArgb(150, 156, 166));
            g.FillRectangle(track, BarX, 2, BarW, ViewH - 4);
            int th = Math.Max(30, (int)((ViewH - 4) / ScrollRatio));
            int ty = 2 + (int)Math.Round((ViewH - 4 - th) * (_scroll / (double)MaxScroll));
            g.FillRectangle(thumb, BarX, ty, BarW, th);
        }
        g.DrawString(SettingInfo?.Invoke() ?? "", fi, Brushes.Gray, 14, Proto.H - 21);
        DrawOpenList(g, fo, on);
    }

    /// <summary>The open drop-down list over the settings, the rest dimmed.</summary>
    private void DrawOpenList(Graphics g, Font fo, Brush on)
    {
        int row = OpenList;
        if (row < 0) return;
        var r = SettingRows[row];
        int cur = SettingValue?.Invoke(row) ?? 0;
        var box = ListRect();
        using (var dim = new SolidBrush(Color.FromArgb(150, 0, 0, 0))) g.FillRectangle(dim, 0, 0, Proto.W, ViewH);
        using (var bg = new SolidBrush(Color.FromArgb(34, 38, 46))) g.FillRectangle(bg, box);
        using var sep = new Pen(Color.FromArgb(52, 56, 64));
        var left = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center };
        g.SetClip(box);
        for (int i = 0; i < ListItems; i++)
        {
            int y = box.Y + i * ItemH - _listScroll;
            if (y + ItemH < box.Y || y > box.Bottom) continue;
            int v = r.Min + i;
            if (v == cur) g.FillRectangle(on, box.X, y, box.Width, ItemH);
            else if (i > 0) g.DrawLine(sep, box.X + 10, y, box.Right - 10, y);
            g.DrawString(r.Show(v), fo, Brushes.White, new RectangleF(box.X + 16, y, box.Width - 30, ItemH), left);
        }
        g.ResetClip();
        if (ListScrolls)
        {
            // A thin bar inside the right edge: what of the list shows.
            int total = ListItems * ItemH;
            int th = Math.Max(24, box.Height * box.Height / total);
            int ty = box.Y + (int)Math.Round((box.Height - th) * (_listScroll / (double)(total - box.Height)));
            using var thumb = new SolidBrush(Color.FromArgb(150, 156, 166));
            g.FillRectangle(thumb, box.Right - 6, ty, 4, th);
        }
        using var edge = new Pen(Color.FromArgb(0, 120, 190), 2f);
        g.DrawRectangle(edge, box);
    }

    /// <summary>A tap on the settings screen: the row and option it hit, if any.</summary>
    public static (int Row, int Option)? SettingsHit(int x, int y)
    {
        if (y >= ViewH) return null;
        int yy = y + _scroll;
        for (int r = 0; r < SettingRows.Length; r++)
        {
            if (SettingRows[r].Options is not { } opts) continue;
            for (int o = 0; o < opts.Length; o++)
                if (OptRect(r, o, opts.Length).Contains(x, yy)) return (r, o);
        }
        return null;
    }

    private static void DrawNote(Graphics g, string title, string line1, string line2)
    {
        g.Clear(Color.FromArgb(18, 18, 22));
        using var big = new Font("Segoe UI", 30, FontStyle.Bold, GraphicsUnit.Pixel);
        using var mid = new Font("Segoe UI", 18, FontStyle.Regular, GraphicsUnit.Pixel);
        g.DrawString(title, big, Brushes.White, 30, 40);
        g.DrawString(line1, mid, Brushes.Gainsboro, new RectangleF(30, 110, Proto.W - 60, 120));
        g.DrawString(line2, mid, Brushes.Gray, new RectangleF(30, 230, Proto.W - 60, 120));
    }

    /// <summary>How much of the empty height above and below a weather template it is stretched into:
    /// 0 = its own proportions, 1 = the full screen height. 0 since 3.12 (user: "zrób je bez rozciągania";
    /// 0.5 from 2.12, "rozciągnąć na wysokości przynajmniej o połowę").</summary>
    private const double WeatherStretch = 0;

    private void DrawWeather(Graphics g)
    {
        int i = Math.Clamp(_opt.WeatherIndex, 0, WeatherPages.Count - 1);
        bool dark = _opt.WeatherDark;
        g.Clear(dark ? Color.Black : Color.White);
        using var img = WeatherPages.Load(i);
        if (img is null)
        {
            using var f = new Font("Segoe UI", 20, FontStyle.Regular, GraphicsUnit.Pixel);
            g.DrawString($"Pogoda {i + 1}/{WeatherPages.Count}: pobieram z Heltec (ok. 30 s)...", f,
                         dark ? Brushes.White : Brushes.Black, 30, Proto.H / 2 - 14);
            return;
        }
        // The template's drawing only (the photo has an empty margin below it), as large as it
        // fits, in the middle.
        var src = ContentBox((Bitmap)img);
        double s = Math.Min(Proto.W / (double)src.Width, Proto.H / (double)src.Height);
        int w = (int)(src.Width * s), h = (int)(src.Height * s);
        // The template is wider than the screen's shape, so in its own proportions it leaves empty bands
        // above and below. From 2.12 it took half of them, stretched in height only; since 3.12 it keeps its
        // own proportions (WeatherStretch 0, user: "zrób je bez rozciągania").
        h = Math.Min(Proto.H, h + (int)Math.Round((Proto.H - h) * WeatherStretch));
        var dst = new Rectangle((Proto.W - w) / 2, (Proto.H - h) / 2, w, h);
        using var pic = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var gp = Graphics.FromImage(pic))
        {
            gp.InterpolationMode = InterpolationMode.HighQualityBicubic;
            gp.DrawImage(img, new Rectangle(0, 0, w, h), src, GraphicsUnit.Pixel);
        }
        if (dark) InvertKeepHue(pic);
        g.DrawImage(pic, dst.X, dst.Y);
        if (WeatherBar) { DrawWeatherBar(g, i, dark); return; }
        // Which template, and a hint that the edges switch it.
        using var small = new Font("Segoe UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        string tag = $"{i + 1}/{WeatherPages.Count} · {(dark ? "ciemny" : "jasny")}{(WeatherPages.Busy ? " · odświeżam" : "")}";
        // An old picture says so where it is seen, with when it was taken (3.12, test: a 6-day-old one looked current).
        if (WeatherPages.Old(i) && WeatherPages.TakenAt(i) is { } taken)
        {
            using var warn = new Font("Segoe UI", 16, FontStyle.Bold, GraphicsUnit.Pixel);
            string old = $"obraz z {taken:dd.MM HH:mm} · odświeżam…";
            var ws = g.MeasureString(old, warn);
            using (var wb = new SolidBrush(Color.FromArgb(220, 120, 60, 0))) g.FillRectangle(wb, 8, 8, ws.Width + 12, ws.Height + 6);
            g.DrawString(old, warn, Brushes.White, 14, 11);
        }
        var size = g.MeasureString(tag, small);
        using var back = new SolidBrush(dark ? Color.FromArgb(200, 0, 0, 0) : Color.FromArgb(200, 255, 255, 255));
        g.FillRectangle(back, Proto.W - size.Width - 10, Proto.H - size.Height - 4, size.Width + 8, size.Height + 2);
        g.DrawString(tag, small, Brushes.Gray, Proto.W - size.Width - 6, Proto.H - size.Height - 3);
    }

    /// <summary>The part of the photo that is not the page background (its corner colour), plus a 4 px margin.</summary>
    private static Rectangle ContentBox(Bitmap b)
    {
        var bg = b.GetPixel(b.Width - 1, b.Height - 1);
        int x0 = b.Width, y0 = b.Height, x1 = -1, y1 = -1;
        for (int y = 0; y < b.Height; y += 2)
            for (int x = 0; x < b.Width; x += 2)
            {
                var c = b.GetPixel(x, y);
                if (Math.Abs(c.R - bg.R) + Math.Abs(c.G - bg.G) + Math.Abs(c.B - bg.B) < 40) continue;
                if (x < x0) x0 = x;
                if (x > x1) x1 = x;
                if (y < y0) y0 = y;
                if (y > y1) y1 = y;
            }
        if (x1 < 0) return new Rectangle(0, 0, b.Width, b.Height);
        x0 = Math.Max(0, x0 - 4); y0 = Math.Max(0, y0 - 4);
        x1 = Math.Min(b.Width - 1, x1 + 5); y1 = Math.Min(b.Height - 1, y1 + 5);
        return new Rectangle(x0, y0, x1 - x0 + 1, y1 - y0 + 1);
    }

    /// <summary>
    /// The gallery's own dark mode, pixel by pixel: CSS invert(1) then hue-rotate(180deg) - white
    /// turns black, black white, and colours keep their hue. (27.11: done with a GDI+ colour
    /// matrix it came out all black on the panel.)
    /// </summary>
    private static void InvertKeepHue(Bitmap b)
    {
        var data = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            int n = data.Stride / 4 * b.Height;
            var px = new int[n];
            Marshal.Copy(data.Scan0, px, 0, n);
            for (int k = 0; k < n; k++)
            {
                int c = px[k];
                int r = 255 - ((c >> 16) & 255), gg = 255 - ((c >> 8) & 255), bl = 255 - (c & 255);
                int nr = (int)(-0.574 * r + 1.430 * gg + 0.144 * bl);
                int ng = (int)(0.426 * r + 0.430 * gg + 0.144 * bl);
                int nb = (int)(0.426 * r + 1.430 * gg - 0.856 * bl);
                nr = Math.Clamp(nr, 0, 255); ng = Math.Clamp(ng, 0, 255); nb = Math.Clamp(nb, 0, 255);
                px[k] = (int)(0xFF000000u | (uint)(nr << 16) | (uint)(ng << 8) | (uint)nb);
            }
            Marshal.Copy(px, 0, data.Scan0, n);
        }
        finally { b.UnlockBits(data); }
    }

    // The weather screen's bar, as on the Heltec's own gallery page: it slides in at a tap and
    // goes again after BarMs. Buttons: previous, which template, next, light / dark.
    private const int BarH = 48, BarMs = 6000;
    private long _barUntil;
    private static readonly Rectangle BtnPrev = new(150, Proto.H - 44, 90, 40);
    private static readonly Rectangle BtnLabel = new(250, Proto.H - 44, 110, 40);
    private static readonly Rectangle BtnNext = new(370, Proto.H - 44, 90, 40);
    private static readonly Rectangle BtnMode = new(490, Proto.H - 44, 170, 40);
    public bool WeatherBar => Environment.TickCount64 < _barUntil;

    private static void DrawWeatherBar(Graphics g, int i, bool dark)
    {
        using var back = new SolidBrush(Color.FromArgb(235, 0, 0, 0));
        g.FillRectangle(back, 0, Proto.H - BarH, Proto.W, BarH);
        var blue = Color.FromArgb(0, 170, 255);
        using var pen = new Pen(blue, 2);
        using var fill = new SolidBrush(Color.FromArgb(34, 34, 34));
        using var text = new SolidBrush(blue);
        using var font = new Font("Segoe UI", 18, FontStyle.Bold, GraphicsUnit.Pixel);
        var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        foreach (var (r, label) in new[] { (BtnPrev, "\u25C0"), (BtnNext, "\u25B6"), (BtnMode, dark ? "Tryb: ciemny" : "Tryb: jasny") })
        {
            PressLight.Fill(g, fill, r);
            g.DrawRectangle(pen, r);
            g.DrawString(label, font, text, r, fmt);
        }
        g.DrawString($"{i + 1}/{WeatherPages.Count}{(WeatherPages.Busy ? " ..." : "")}", font, text, BtnLabel, fmt);
    }

    private void WeatherStep(int d)
    {
        _opt.WeatherIndex = (_opt.WeatherIndex + d + WeatherPages.Count) % WeatherPages.Count;
        _opt.Save();
        WeatherPages.Want(_opt.WeatherIndex);
    }

    /// <summary>A swipe on the weather screen: to the left the next template, to the right the previous.</summary>
    public void WeatherSwipe(int d) => WeatherStep(d);

    /// <summary>
    /// A tap on the weather screen: the left third shows the previous template, the right third
    /// the next, the middle switches light / dark. Remembered in settings.json.
    /// </summary>
    public void WeatherTap(int x, int y)
    {
        long now = Environment.TickCount64;
        if (WeatherBar && y >= Proto.H - BarH)
        {
            if (BtnPrev.Contains(x, y)) WeatherStep(-1);
            else if (BtnNext.Contains(x, y)) WeatherStep(+1);
            else if (BtnMode.Contains(x, y)) { _opt.WeatherDark = !_opt.WeatherDark; _opt.Save(); }
        }
        // Any tap shows the bar (again), for BarMs from now.
        _barUntil = now + BarMs;
    }
}

/// <summary>
/// The Heltec V3's weather templates (http://192.168.0.25/gallery1..4): pages that draw their
/// picture in a canvas with JavaScript, served slowly (~10 s a page). A windowless Edge
/// photographs them in the background, always the whole set of four in a row (the one on show
/// first): every 5 minutes while the weather screen is open, every 10 while it is not - from the
/// server's start (4.12, user: "muszę zawsze czekać jak ją włączę?", and the charts as fresh on
/// every template) - and the panel shows the last photos straight away.
/// </summary>
internal static class WeatherPages
{
    public const int Count = 4;
    // Through the server (4.12): the Heltec's pages with the charts' gaps filled from its memory (WeatherHistory).
    private static readonly string Url = $"http://127.0.0.1:{SettingsWeb.Port}/gallery";
    private const int RefreshMs = 300_000;      // the set again while the weather screen is open
    private const int BackgroundMs = 600_000;   // and while it is not
    private const int RetryMs = 120_000;        // after a template the Heltec did not give

    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Options.DataFolder, "pogoda");
    private static readonly object Lock = new();
    private static int _want = -1;
    private static long _wantTick;
    private static Thread? _thread;
    private static volatile bool _busy;

    public static bool Busy => _busy;

    public static string PathOf(int i) => Path.Combine(Dir, $"pogoda{i + 1}.png");

    private static double AgeMs(int i)
    {
        try { return File.Exists(PathOf(i)) ? (DateTime.UtcNow - File.GetLastWriteTimeUtc(PathOf(i))).TotalMilliseconds : double.MaxValue; }
        catch (IOException) { return double.MaxValue; }
    }

    /// <summary>When the template's picture was taken (local time), or null without one.</summary>
    public static DateTime? TakenAt(int i)
    {
        try { return File.Exists(PathOf(i)) ? File.GetLastWriteTime(PathOf(i)) : null; }
        catch (IOException) { return null; }
    }

    /// <summary>The picture is older than the background keeps it (the Heltec has not given a new one): said on it.</summary>
    public static bool Old(int i) => TakenAt(i) is { } t && (DateTime.Now - t).TotalMilliseconds > BackgroundMs + RetryMs;

    /// <summary>The photo's time, to tell when it changed.</summary>
    public static long Stamp(int i)
    {
        try { return File.Exists(PathOf(i)) ? File.GetLastWriteTimeUtc(PathOf(i)).Ticks : 0; }
        catch (IOException) { return 0; }
    }

    public static Image? Load(int i)
    {
        try
        {
            if (!File.Exists(PathOf(i))) return null;
            using var fs = new FileStream(PathOf(i), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            ms.Position = 0;
            return new Bitmap(ms);
        }
        catch (Exception e) when (e is IOException or ArgumentException) { return null; }
    }

    /// <summary>The template on show; called every frame while the weather screen is.</summary>
    public static void Want(int i)
    {
        lock (Lock)
        {
            _want = i;
            _wantTick = Environment.TickCount64;
            EnsureThread();
        }
    }

    /// <summary>From the server's start: the photos kept fresh whether the weather screen is open or not.</summary>
    public static void Start() { lock (Lock) EnsureThread(); }

    private static void EnsureThread()
    {
        if (_thread is not null) return;
        _thread = new Thread(Run) { IsBackground = true, Name = "weather-pages", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    private static void Run()
    {
        Directory.CreateDirectory(Dir);
        long retryAt = 0;
        while (true)
        {
            int i;
            bool shown;
            lock (Lock) { i = _want; shown = i >= 0 && Environment.TickCount64 - _wantTick < 10_000; }
            double every = shown ? RefreshMs : BackgroundMs;
            if (Environment.TickCount64 >= retryAt && Enumerable.Range(0, Count).Any(k => AgeMs(k) > every))
            {
                // The whole set, the one on show (or the last shown) first, so after switching the charts are as fresh
                // as on the one before (4.12, user: "wszystkie świeże naraz"); one taken a moment ago (a set cut short
                // by a template the Heltec did not give, started again) is kept.
                int first = Math.Max(0, i);
                for (int k = 0; k < Count; k++)
                {
                    int o = (first + k) % Count;
                    if (AgeMs(o) <= 60_000) continue;
                    if (!Shoot(o)) { retryAt = Environment.TickCount64 + RetryMs; break; }
                }
            }
            Thread.Sleep(1000);
        }
    }

    private static string? EdgePath() =>
        new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft\Edge\Application\msedge.exe"),
        }.FirstOrDefault(File.Exists);

    /// <summary>The Heltec gives its data (taken into the charts' memory too): else no photo - Edge would take
    /// its own error page over the last good one.</summary>
    private static bool HeltecUp() => WeatherHistory.Read();

    /// <summary>A template photographed; false when there was nothing to take (no Edge, the Heltec silent).</summary>
    private static bool Shoot(int i)
    {
        string? edge = EdgePath();
        if (edge is null) { Console.WriteLine("\n  [pogoda] brak Microsoft Edge - nie mam czym zrobic zdjecia szablonu"); return false; }
        if (!HeltecUp()) { Console.WriteLine($"\n  [pogoda] Heltec nie odpowiada - zostaje ostatnie zdjecie szablonu {i + 1}"); return false; }
        string tmp = Path.Combine(Dir, $"nowe{i + 1}.png");
        _busy = true;
        try
        {
            if (File.Exists(tmp)) File.Delete(tmp);
            var psi = new ProcessStartInfo(edge)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in new[]
            {
                "--headless=new", "--disable-gpu", "--hide-scrollbars", "--mute-audio", "--no-first-run",
                $"--user-data-dir={Path.Combine(Dir, "edge-profil")}", $"--window-size={Proto.W},{Proto.H}",
                "--virtual-time-budget=25000", $"--screenshot={tmp}", $"{Url}{i + 1}",
            }) psi.ArgumentList.Add(a);
            var sw = Stopwatch.StartNew();
            using var p = Process.Start(psi);
            if (p is null) return false;
            if (!p.WaitForExit(90_000)) { try { p.Kill(true); } catch (InvalidOperationException) { } }
            // Edge's first process can be gone a second before its screenshot is on disk (4.12: the photo came at
            // 11:32:23, the check at :22 called it a failure): up to 5 s for the file to be there and stop growing.
            long size = -1;
            for (int w = 0; w < 25; w++)
            {
                long now = File.Exists(tmp) ? new FileInfo(tmp).Length : -1;
                if (now > 1000 && now == size) break;
                size = now;
                Thread.Sleep(200);
            }
            if (File.Exists(tmp) && new FileInfo(tmp).Length > 1000)
            {
                File.Move(tmp, PathOf(i), overwrite: true);
                Console.WriteLine($"\n  [pogoda] szablon {i + 1} odswiezony ({sw.Elapsed.TotalSeconds:F0} s)");
                return true;
            }
            Console.WriteLine($"\n  [pogoda] szablon {i + 1}: Heltec nie odpowiedzial");
            return false;
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            Console.WriteLine($"\n  [pogoda] zdjecie szablonu {i + 1} nieudane: {e.Message}");
            return false;
        }
        finally { _busy = false; }
    }
}
