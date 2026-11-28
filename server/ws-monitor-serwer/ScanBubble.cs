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
    public const int W = 360, MinW = 200, H = 78, Gap = 6, Slots = 2;
    private const int ScannerMaxW = 292;   // on the scanner's radios: the left column
    private static readonly int[][] _px = { new int[W * H], new int[W * H] };   // per slot
    private static readonly int[] _seq = { -1, -1 }, _w = { 0, 0 }, _max = { 0, 0 };
    private static readonly Bitmap Measure = new(1, 1);

    /// <summary>Slot k, w wide: top right, the next one below; on the scanner's radios top left
    /// (the waterfalls there are the panel's own).</summary>
    public static Rectangle Where(bool scannerRadios, int k, int w) =>
        scannerRadios ? new Rectangle(4, 4 + k * (H + Gap), w, H) : new Rectangle(Proto.W - w - 10, 10 + k * (H + Gap), w, H);

    private static string TopLine(ScannerScreen.PopInfo p) => $"● {p.Radio} · ODBIÓR";
    private static string FreqLine(ScannerScreen.PopInfo p) =>
        $"{(p.Hz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture)} MHz  {p.Mode}";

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
            using (var edge = new Pen(Color.FromArgb(230, 60, 50), 2.5f)) g.DrawPath(edge, path);
            using var fTop = new Font("Segoe UI", 13, FontStyle.Bold, GraphicsUnit.Pixel);
            using var fFreq = new Font("Segoe UI", 15, FontStyle.Regular, GraphicsUnit.Pixel);
            using (var red = new SolidBrush(Color.FromArgb(245, 90, 80)))
                g.DrawString(TopLine(p), fTop, red, 10, 5);
            ScannerScreen.DrawFitted(g, p.Chan, new RectangleF(10, 21, w - 20, 34), 27, 15, Color.White);
            g.DrawString(FreqLine(p), fFreq, Brushes.LightGray, 10, 54);
        }
        var data = bmp.LockBits(new Rectangle(0, 0, w, H), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < H; y++) Marshal.Copy(data.Scan0 + y * data.Stride, px, y * W, w);
        }
        finally { bmp.UnlockBits(data); }
    }

    /// <summary>The bubbles over the frame (the first on top): into the 8-bit picture (JPEG, film)
    /// and the panel's RGB565. lut is the picture's own curve (brightness, contrast, gamma): the
    /// frame under the bubble has been through it already, so the bubble goes through it too
    /// (27.11, user: the popup did not follow brightness and contrast).</summary>
    public static void Apply(IReadOnlyList<ScannerScreen.PopInfo> pops, bool scannerRadios, ushort[] cur, byte[] rgb, byte[] lut)
    {
        for (int k = 0; k < pops.Count && k < Slots; k++) Apply(pops[k], k, scannerRadios, cur, rgb, lut);
    }

    private static void Apply(ScannerScreen.PopInfo p, int k, bool scannerRadios, ushort[] cur, byte[] rgb, byte[] lut)
    {
        int max = scannerRadios ? ScannerMaxW : W;
        var px = _px[k];
        if (p.Seq != _seq[k] || max != _max[k])
        {
            int w = FitWidth(p, max);
            Render(p, w, px);
            _seq[k] = p.Seq;
            _w[k] = w;
            _max[k] = max;
        }
        var r = Where(scannerRadios, k, _w[k]);
        for (int y = 0; y < r.Height; y++)
        {
            int row = (r.Y + y) * Proto.W + r.X;
            for (int x = 0; x < r.Width; x++)
            {
                int c = px[y * W + x];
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
    }
}
