using System.Drawing;

namespace CydMonitor;

/// <summary>
/// A button lit blue while a finger holds it (12.12, user: "w trakcie naciskania zapala się button na niebiesko,
/// zgodnie z logiką buttonów ws ekranu" - as the scanner's NEXT and the camera's switches): on the power screen
/// (every card's buttons, not the tiles), the settings screen, the weather bar and the camera's switches.
/// DeviceSession.ScreenTouch tells where the finger came down; the drawing asks <see cref="Lit"/> for every button
/// it fills. The first picture after the finger came down only notes the buttons under it, and the last one drawn
/// (the one on top: a question box over the buttons) takes the touch for good (<see cref="FrameDone"/>); from the
/// next picture on that one alone is lit, until the finger lifts and <see cref="AfterMs"/> after, so a short tap
/// shows too. The finger moved 30 px away (no tap any more), a scroll, or a hold too long for a tap puts it out.
/// </summary>
internal static class PressLight
{
    public static readonly Color Blue = Color.FromArgb(0, 120, 190), Lighter = Color.FromArgb(70, 175, 240);
    private const int AfterMs = 250;
    private static readonly object Lock = new();
    private static Point? _at;                         // where the finger came down (screen pixels)
    private static (Rectangle R, int Dy)? _cand;       // the last button drawn under it, before one took it
    private static (Rectangle R, int Dy)? _claimed;    // the button that took the touch
    private static long _until = long.MaxValue;        // lit till then; long.MaxValue while the finger is down
    private static int _version;

    /// <summary>A finger came down on one of the panel's own screens.</summary>
    public static void Down(int x, int y)
    {
        lock (Lock) { _at = new Point(x, y); _cand = null; _claimed = null; _until = long.MaxValue; _version++; }
    }

    /// <summary>The finger moved: 30 px away from where it came down it is no tap any more.</summary>
    public static void Move(int x, int y)
    {
        lock (Lock)
            if (_at is { } p && _until == long.MaxValue && (Math.Abs(x - p.X) >= 30 || Math.Abs(y - p.Y) >= 30)) Clear();
    }

    /// <summary>The finger lifted as a tap: the button stays lit a moment longer.</summary>
    public static void Up()
    {
        lock (Lock) if (_at is not null && _until == long.MaxValue) _until = Environment.TickCount64 + AfterMs;
    }

    /// <summary>No tap after all (a scroll, a slider, a cancelled touch, another screen).</summary>
    public static void Cancel()
    {
        lock (Lock) if (_at is not null) Clear();
    }

    private static void Clear() { _at = null; _cand = null; _claimed = null; _until = long.MaxValue; _version++; }

    /// <summary>For the screens' drawing keys: changes whenever a button lights or goes out.</summary>
    public static int Key
    {
        get
        {
            lock (Lock)
            {
                if (_at is not null && Environment.TickCount64 >= _until) Clear();
                return _version;
            }
        }
    }

    /// <summary>
    /// True when button r is the one held; dy: how far its drawing is moved up (a scrolled list drawn with
    /// TranslateTransform(0, -dy)), so r is in the drawing's own coordinates.
    /// </summary>
    public static bool Lit(Rectangle r, int dy = 0)
    {
        lock (Lock)
        {
            if (_at is not { } p) return false;
            if (_claimed is { } c) return c.R == r && c.Dy == dy;
            if (r.Contains(p.X, p.Y + dy)) _cand = (r, dy);
            return false;
        }
    }

    /// <summary>A picture drawn: the first after the finger came down gives the touch to the button on top.</summary>
    public static void FrameDone()
    {
        lock (Lock)
        {
            if (_at is null || _claimed is not null || _cand is null) return;
            _claimed = _cand;
            _cand = null;
            _version++;   // drawn again at once, lit
        }
    }

    /// <summary>The colour of a lit button: blue, or a lighter blue on a button that is blue already (as the camera's).</summary>
    public static Color LitColor(Color normal) =>
        normal.R < 40 && normal.G is >= 90 and <= 150 && normal.B >= 150 ? Lighter : Blue;

    /// <summary>Fills button r, lit blue while held; can = false (a dead button) never lights.</summary>
    public static void Fill(Graphics g, Brush normal, Rectangle r, bool can = true, int dy = 0)
    {
        if (can && Lit(r, dy))
        {
            using var b = new SolidBrush(LitColor((normal as SolidBrush)?.Color ?? Color.Black));
            g.FillRectangle(b, r);
        }
        else g.FillRectangle(normal, r);
    }
}

internal static partial class PowerScreen
{
    /// <summary>A card's button (12.12): lit blue while a finger holds it - see <see cref="PressLight"/>. Not for the tiles.</summary>
    internal static void FillBtn(Graphics g, Brush normal, Rectangle r, bool can = true) => PressLight.Fill(g, normal, r, can);
}
