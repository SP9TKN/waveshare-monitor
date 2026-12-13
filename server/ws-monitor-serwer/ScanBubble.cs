using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;

namespace CydMonitor;

/// <summary>
/// The scanner's bubbles (27.11): when a radio stops on a transmission, its channel shows for a
/// few seconds (Options.ScanPopS) over whatever screen the panel is on, except settings - one
/// bubble per radio, one under the other (both radios on a transmission: 2 m above 70 cm). Drawn
/// into the frame after the picture controls, so tiles and film carry them like anything else.
/// </summary>
internal static class ScanBubble
{
    // W is the widest a bubble gets; each is only as wide as its text (27.11, user: "dymek musi byc
    // taki szeroki?"), at least MinW.
    public const int W = 380, MinW = 200, H = 78, Gap = 6, Slots = 2;
    private const int ScannerMaxW = 292;   // on the scanner's radios: the left column
    // In the scanner's lupa (3.12, user: "dymki mają pokazywać się na wszystkich planszach oprócz ustawień", then
    // "okienka po prawej u góry, pod suwakiem BW"): one line each, side by side in the strip's lower row from
    // under the BW slider to the right edge, over the frequency scale - the radio, state, channel and arrows
    // above stay free, and the waterfall and spectrum below are the panel's own (a bubble there would be cut).
    public const int StripX = 392, StripY = 28, StripH = 20, StripMaxW = Proto.W - StripX - 4, StripMinW = 120;
    // where they go; CornerBelow: top right under the scanner's buffer page's back button, TopLeft: over the camera's
    // picture, clear of its PTZ arrows (3.12, test: the bubble covered both)
    public const int Corner = 0, ScannerRadios = 1, LupaStrip = 2, CornerBelow = 3, TopLeft = 4;
    private const int PxW = 420;                                     // a slot's row stride: the widest of them
    private static readonly int[][] _px = { new int[PxW * H], new int[PxW * H] };   // per slot (the strip's too: StripH < H)
    private static readonly int[] _seq = { -1, -1 }, _w = { 0, 0 }, _max = { 0, 0 }, _mode = { -1, -1 };
    private static readonly Bitmap Measure = new(1, 1);
    // Where the last Apply put each bubble (the scanner cards' go to the panel as its overlay too, DeviceSession).
    private static readonly Rectangle[] _placed = new Rectangle[Slots];

    /// <summary>How many bubbles the last Apply drew.</summary>
    public static int PlacedCount { get; private set; }
    /// <summary>Bubble k of the last Apply, on the screen.</summary>
    public static Rectangle Placed(int k) => _placed[k];
    /// <summary>Screen pixel (x, y) is bubble k's own - not the screen behind its rounded corners.</summary>
    public static bool Solid(int k, int x, int y)
    {
        var r = _placed[k];
        return r.Contains(x, y) && (_px[k][(y - r.Y) * PxW + x - r.X] >>> 24) >= 128;
    }

    /// <summary>Slot k, w wide: top right, the next one below - on the scanner's radios too since 4.12 (user: "w panelu
    /// skanera daj dymki z prawej jak na mirrorze"), the panel keeping them on top of its own waterfall (MSG_OVERLAY);
    /// a panel without that gets them top left there (ScannerRadios: the waterfalls there are the panel's own).</summary>
    public static Rectangle Where(int mode, int k, int w) => mode switch
    {
        ScannerRadios => new Rectangle(4, 4 + k * (H + Gap), w, H),
        TopLeft => new Rectangle(12, 12 + k * (H + Gap), w, H),
        CornerBelow => new Rectangle(Proto.W - w - 10, 52 + k * (H + Gap), w, H),
        _ => new Rectangle(Proto.W - w - 10, 10 + k * (H + Gap), w, H),
    };

    private static string TopLine(ScannerScreen.PopInfo p) => p.Note is null ? $"● {p.Radio} · ODBIÓR" : $"● {p.Radio}";
    private static string FreqLine(ScannerScreen.PopInfo p) => p.Note is { } n ? Cut(n, 50) :
        $"{(p.Hz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture)} MHz  {p.Mode}";
    private static string Cut(string s, int n) => s.Length > n ? s[..(n - 1)] + "…" : s;
    // An APRS message's bubble is blue, the scanner's red (13.12).
    private static Color Edge(ScannerScreen.PopInfo p) => p.Note is null ? Color.FromArgb(230, 60, 50) : Color.FromArgb(70, 160, 255);
    private static Color Title(ScannerScreen.PopInfo p) => p.Note is null ? Color.FromArgb(245, 90, 80) : Color.FromArgb(110, 185, 255);

    /// <summary>As wide as the longest line (the channel at its largest size), between MinW and max.</summary>
    private static int FitWidth(ScannerScreen.PopInfo p, int max)
    {
        using var g = Graphics.FromImage(Measure);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var fTop = new Font("Segoe UI", 13, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fChan = new Font("Segoe UI", 27, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fFreq = new Font("Segoe UI", 15, FontStyle.Regular, GraphicsUnit.Pixel);
        float text = Math.Max(g.MeasureString(TopLine(p), fTop).Width,
                     Math.Max(g.MeasureString(p.Chan, fChan).Width, g.MeasureString(FreqLine(p), fFreq).Width));
        return Math.Clamp((int)Math.Ceiling(text) + 24, Math.Min(MinW, max), max);
    }

    private static GraphicsPath Rounded(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    // The lupa strip's bubble: "● radio  channel  frequency", one line.
    private static Font StripTop() => new("Segoe UI", 12, FontStyle.Bold, GraphicsUnit.Pixel);
    private static Font StripChan() => new("Segoe UI", 14, FontStyle.Bold, GraphicsUnit.Pixel);
    private static Font StripFreqFont() => new("Segoe UI", 12, FontStyle.Regular, GraphicsUnit.Pixel);

    // The radio's name without the "SDR " every one of them starts with: the strip's room goes to the channel.
    private static string StripRadio(ScannerScreen.PopInfo p) =>
        p.Radio.StartsWith("SDR ", StringComparison.OrdinalIgnoreCase) ? p.Radio[4..] : p.Radio;

    private static int FitStrip(ScannerScreen.PopInfo p, int max)
    {
        using var g = Graphics.FromImage(Measure);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var fTop = StripTop();
        using var fChan = StripChan();
        using var fFreq = StripFreqFont();
        float text = g.MeasureString($"● {StripRadio(p)}", fTop).Width + g.MeasureString(p.Chan, fChan).Width +
                     g.MeasureString(StripFreq(p), fFreq).Width + 10;
        return Math.Clamp((int)Math.Ceiling(text) + 14, Math.Min(StripMinW, max), max);
    }

    private static string StripFreq(ScannerScreen.PopInfo p) => p.Note is { } n ? Cut(n, 28) : (p.Hz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture);

    private static void RenderStrip(ScannerScreen.PopInfo p, int w, int[] px)
    {
        using var bmp = new Bitmap(w, StripH, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var path = Rounded(new RectangleF(0.5f, 0.5f, w - 1, StripH - 1), 6);
            using (var bg = new SolidBrush(Color.FromArgb(245, 26, 30, 38))) g.FillPath(bg, path);
            using (var edge = new Pen(Edge(p), 1.5f)) g.DrawPath(edge, path);
            using var fTop = StripTop();
            using var fChan = StripChan();
            using var fFreq = StripFreqFont();
            var mid = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            float x = 6;
            string top = $"● {StripRadio(p)}";
            using (var red = new SolidBrush(Title(p))) g.DrawString(top, fTop, red, new RectangleF(x, 0, w - x, StripH), mid);
            x += g.MeasureString(top, fTop).Width + 2;
            float freqW = g.MeasureString(StripFreq(p), fFreq).Width;
            g.DrawString(p.Chan, fChan, Brushes.White, new RectangleF(x, 0, Math.Max(10, w - x - freqW - 8), StripH), mid);
            g.DrawString(StripFreq(p), fFreq, Brushes.LightGray, new RectangleF(w - freqW - 6, 0, freqW + 4, StripH), mid);
        }
        var data = bmp.LockBits(new Rectangle(0, 0, w, StripH), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            Array.Clear(px);
            for (int y = 0; y < StripH; y++) Marshal.Copy(data.Scan0 + y * data.Stride, px, y * PxW, w);
        }
        finally { bmp.UnlockBits(data); }
    }

    private static void Render(ScannerScreen.PopInfo p, int w, int[] px)
    {
        using var bmp = new Bitmap(w, H, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var path = Rounded(new RectangleF(1, 1, w - 2, H - 2), 10);
            using (var bg = new SolidBrush(Color.FromArgb(245, 26, 30, 38))) g.FillPath(bg, path);
            using (var edge = new Pen(Edge(p), 2.5f)) g.DrawPath(edge, path);
            using var fTop = new Font("Segoe UI", 13, FontStyle.Bold, GraphicsUnit.Pixel);
            using var fFreq = new Font("Segoe UI", 15, FontStyle.Regular, GraphicsUnit.Pixel);
            using (var red = new SolidBrush(Title(p)))
                g.DrawString(TopLine(p), fTop, red, 10, 5);
            ScannerScreen.DrawFitted(g, p.Chan, new RectangleF(10, 21, w - 20, 34), 27, 15, Color.White);
            g.DrawString(FreqLine(p), fFreq, Brushes.LightGray, 10, 54);
        }
        var data = bmp.LockBits(new Rectangle(0, 0, w, H), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < H; y++) Marshal.Copy(data.Scan0 + y * data.Stride, px, y * PxW, w);
        }
        finally { bmp.UnlockBits(data); }
    }

    /// <summary>The bubbles over the frame (the first on top): into the 8-bit picture (JPEG, film)
    /// and the panel's RGB565. lut is the picture's own curve (brightness, contrast, gamma): the
    /// frame under the bubble has been through it already, so the bubble goes through it too
    /// (27.11, user: the popup did not follow brightness and contrast).</summary>
    public static void Apply(IReadOnlyList<ScannerScreen.PopInfo> pops, int mode, ushort[] cur, byte[] rgb, byte[] lut)
    {
        int x = StripX;   // the lupa strip: side by side from under the BW slider, each half the room when two
        int n = Math.Min(pops.Count, Slots);
        int stripMax = n > 1 ? (StripMaxW - Gap) / 2 : StripMaxW;
        for (int k = 0; k < n; k++) x = Apply(pops[k], k, mode, x, stripMax, cur, rgb, lut);
        PlacedCount = n;
    }

    private static int Apply(ScannerScreen.PopInfo p, int k, int mode, int stripX, int stripMax, ushort[] cur, byte[] rgb, byte[] lut)
    {
        int max = mode == ScannerRadios ? ScannerMaxW : mode == LupaStrip ? stripMax : W;
        var px = _px[k];
        if (p.Seq != _seq[k] || max != _max[k] || mode != _mode[k])
        {
            int w = mode == LupaStrip ? FitStrip(p, max) : FitWidth(p, max);
            if (mode == LupaStrip) RenderStrip(p, w, px); else Render(p, w, px);
            _seq[k] = p.Seq;
            _w[k] = w;
            _max[k] = max;
            _mode[k] = mode;
        }
        var r = mode == LupaStrip ? new Rectangle(stripX, StripY, Math.Max(0, Math.Min(_w[k], Proto.W - stripX)), StripH) : Where(mode, k, _w[k]);
        _placed[k] = r;
        int next = r.Right + Gap;
        for (int y = 0; y < r.Height; y++)
        {
            int row = (r.Y + y) * Proto.W + r.X;
            for (int x = 0; x < r.Width; x++)
            {
                int c = px[y * PxW + x];
                int a = (c >> 24) & 0xFF;
                if (a == 0) continue;
                int i = row + x, o = i * 3;
                int R = lut[(c >> 16) & 0xFF], G = lut[(c >> 8) & 0xFF], B = lut[c & 0xFF];
                if (a < 255)
                {
                    R = (R * a + rgb[o] * (255 - a)) / 255;
                    G = (G * a + rgb[o + 1] * (255 - a)) / 255;
                    B = (B * a + rgb[o + 2] * (255 - a)) / 255;
                }
                rgb[o] = (byte)R;
                rgb[o + 1] = (byte)G;
                rgb[o + 2] = (byte)B;
                int c565 = ((R >> 3) << 11) | ((G >> 2) << 5) | (B >> 3);
                cur[i] = (ushort)(((c565 & 0xFF) << 8) | (c565 >> 8));
            }
        }
        return next;
    }
}
