using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CydMonitor;

/// <summary>
/// The panel's scanner screen (27.11): both radios of SDR Oxide, each with its channel, frequency,
/// mode, signal and state, a spectrum line with a waterfall under it, and START / STOP / NEXT /
/// MUTE / BUFOR - drawn here below the panel's top bar, like the scanner's www page (port 7793),
/// whose event stream (/api/zdarzenia) and commands (/api/skan, /api/wycisz, /api/karta) it uses.
/// BUFOR opens the buffer page: the I/Q buffer of that radio's receiver (/api/bufor/...), its
/// transmissions, and playback heard on the PC (PcmPlayer).
///
/// The event stream is read while any panel is connected (WantState: the mute-all icon and the
/// bubble of a found channel need it on every screen), with the spectrum only while the scanner
/// screen is on show (Want).
/// </summary>
internal static class ScannerScreen
{
    private const string Web = "http://127.0.0.1:7793";
    private const int Radios = 2;
    private const int PanelH = Proto.H / Radios;          // 224 per radio
    // The waterfall is on whole 16 px tiles (x 304-783, y 48-223 of each card): the panel keeps
    // the tiles inside it from the server's (black) picture, and a tile only partly inside used
    // to paint black over its edge (27.11: "artefakty po prawej na waterfall").
    private const int LeftW = 304;                        // the text and the buttons
    // The spectrum line above the waterfall, on whole 16 px tiles since 3.12 (y 0-47 of each card): the panel
    // draws it itself and keeps the tiles out of it, and a tile only partly inside (it was y 8-45) left the
    // rows beside the strip as they were - artefacts between 2 m and 70 cm, as at the waterfall's edge on 27.11.
    private const int SpecTop = 0, SpecH = 48;
    private const int WaterTop = 48;
    private const int WaterW = Proto.W - LeftW - 16;      // 480
    private const int WaterH = PanelH - WaterTop;         // 176

    private sealed class Radio
    {
        public string State = "", Mode = "";
        public long Hz;
        public int Dbm = -140, Mem = -1, Bw, Sql;
        public bool Muted, Seen, Held;
        public bool? Scanning;   // the radio's own scanner runs, as Oxide says (null: not said)
        // The spectrum line as Oxide draws it (3.12): power per bin averaged with Oxide's spectrum time constant.
        public double[] SpecPow = Array.Empty<double>();
        public long SpecPowCenter;
        public byte[] Spectrum = Array.Empty<byte>();
        public long SpecCenter, SpecVfo, SpecSpan;
        // The waterfall kept here too, for when the server draws it (portrait): a ring of rows, ARGB.
        public readonly int[] Water = new int[WaterW * WaterH];
        public int WaterTop;
        // Oxide's floor flattening, row to row: the card's waterfall and the lupa's.
        public float[] Flat = Array.Empty<float>(), FlatZoom = Array.Empty<float>();
        // The last rows as they came (the lupa redraws its whole waterfall from them when it opens,
        // changes radio or zooms - 2.12, user: "jak zoomuję to musi widmo startować od nowa?").
        public readonly (byte[] Bins, long Center, long Vfo, long Span, int Bw, long Seq, string Mode)[] Hist = new (byte[], long, long, long, int, long, string)[ZoomH];
        public int HistNext, HistCount;
        public long RowSeq;   // the rows' running number: the filter's edges dash by it
        // The last picture of each frequency around the radio's IQ (Remember): the waterfall's dB and the spectrum
        // line's power, one value per bin over MemSpans spans, MemOrigin the first one's frequency; NaN: not seen.
        public double[] MemDb = Array.Empty<double>(), MemPow = Array.Empty<double>();
        public double MemOrigin, MemStep;
    }

    // ---- the lupa (2.12.2026, user: "lupa ... ustawiać się na waterfall, proponuję 2m", then "podwójny
    // klik na waterfall 2m albo 70cm ma otwierać zoom, lupa ma otwierać 2m ale ma tam być też
    // przełącznik 70cm", "możliwość kolejnego zoomowania 2 palcami") ----
    // One radio's waterfall over the whole screen, 800 columns, a strip above it with the radio's state,
    // channel, frequency, the 2 m / 70 cm switch and the frequency scale. The magnifier opens it on
    // 2 m (and closes it), a double tap on a card's waterfall opens it on that radio. Two fingers zoom
    // the frequency up to 10x (4x until 3.12) and move it. The panel scrolls it like the cards' waterfalls (MSG_WFLINE
    // into this rectangle, whole tiles); every change of what it shows clears it (the old rows would
    // stand in another scale for a minute).
    // 3.12: 720 wide (whole tiles), the 80 px right of it hold the levels bar (floor and contrast).
    private const int ZoomTop = 48, ZoomH = Proto.H - ZoomTop, ZoomW = 720;

    // What the lupa shows (3.12, user: "przełącznik widmo, waterfall i waterfall plus widmo", the button
    // under the levels bar): the waterfall, the spectrum, or both - the spectrum on the top third.
    public const int ViewWater = 0, ViewSpectrum = 1, ViewBoth = 2;
    private static readonly string[] ViewText = { "WODOSPAD", "WIDMO", "OBA" };
    private static volatile int _view;
    private const int BothSpecH = 128;   // whole tiles
    private static volatile int _layout;
    /// <summary>The lupa's waterfall, the panel draws it (empty: the spectrum only).</summary>
    public static Rectangle ZoomRect => _view switch
    {
        ViewSpectrum => Rectangle.Empty,
        ViewBoth => new(0, ZoomTop + BothSpecH, ZoomW, ZoomH - BothSpecH),
        _ => new(0, ZoomTop, ZoomW, ZoomH),
    };
    /// <summary>The lupa's spectrum, drawn here (empty: the waterfall only).</summary>
    private static Rectangle SpecZoomRect => _view switch
    {
        ViewSpectrum => new(0, ZoomTop, ZoomW, ZoomH),
        ViewBoth => new(0, ZoomTop, ZoomW, BothSpecH),
        _ => Rectangle.Empty,
    };
    /// <summary>The lupa's view, as kept in the settings.</summary>
    public static int View { get => _view; set => _view = Math.Clamp(value, 0, 2); }
    public static Action<int>? ViewChanged;
    /// <summary>Changes whenever the scanner screen's layout does (lupa on / off, its view): the panel keeps
    /// the old waterfall rectangles from the tiles 3 s longer, so the picture is sent again after that.</summary>
    public static int LayoutVersion => _layout;

    private static void CycleView()
    {
        _view = (_view + 1) % 3;
        _layout++;
        StoresReset();   // the lupa's rectangle is another one: the panel's stores start again
        Restart();
        ViewChanged?.Invoke(_view);
        Console.WriteLine($"\n  [skaner] lupa: widok {ViewText[_view]}");
    }
    private const double ZoomMax = 10;   // 4 until 3.12 ("zoom ma być x10 max")
    private static volatile bool _zoom;
    private static volatile int _zoomRadio;
    private static readonly double[] _zf = { 1, 1 }, _zc = { 0.5, 0.5 };   // per radio: zoom, centre (0..1 of the span)
    // The lupa's window stays on its frequencies (3.12, user: "jak przesuwam paluchem freq, to ma tam zostać; ma nic
    // nie przestawiać samo, to ja klikam CENTER i ma się centrować"): the centre of each radio's window in Hz. Oxide
    // moves the radio's IQ centre (where its data comes from) by itself - near the edge of its span after a frequency
    // moved by hand -, and the window, a fraction of that span, went with it, the red line back to the middle. Now
    // the fraction follows the IQ centre instead (RehomeZoom). The window moves by itself only while the scan runs
    // or when the tuned frequency is out of it (another channel); CENTER puts the tuned frequency in its middle.
    private static readonly double[] _holdHz = { double.NaN, double.NaN };
    private static readonly int[] _holdMem = { -2, -2 };   // the channel the held window was on

    // Radio r's window as a fraction of its IQ span now, kept on the same frequencies (under Lock). True when it
    // had to go round the tuned frequency (out of it).
    private static bool RehomeZoom(int r, Radio d)
    {
        if (d.SpecSpan <= 0) return false;
        double z = _zf[r], left0 = d.SpecCenter - d.SpecSpan / 2.0;
        double c = _zc[r];
        bool jumped = false;
        double vf0 = (d.SpecVfo - left0) / d.SpecSpan;
        if (_gActive && r == _zoomRadio) { }   // two fingers zooming: the window as they put it
        else if (ScanRuns(d) || d.Mem != _holdMem[r] || double.IsNaN(_holdHz[r]))
        {
            // The scan runs, or another channel came (arrows, NEXT, a recall): the window round the tuned frequency
            // (3.12, test: a window held from before a scan stayed off the middle all through it, a black band).
            double nc = Math.Clamp(vf0, 0.5 / z, 1 - 0.5 / z);
            jumped = Math.Abs(nc - c) > 1e-6;
            c = nc;
        }
        else
        {
            c = (_holdHz[r] - left0) / d.SpecSpan;
            double vf = vf0;
            // The tuned frequency out of the window (another channel, far off): the window goes round it. A little
            // past its edge does not count (a line dragged to the very edge, rounded to 0.5 kHz).
            double margin = 0.03 / z;
            if (vf < c - 0.5 / z - margin || vf > c + 0.5 / z + margin) { c = Math.Clamp(vf, 0.5 / z, 1 - 0.5 / z); jumped = true; }
        }
        _holdMem[r] = d.Mem;
        _zc[r] = c;
        _holdHz[r] = left0 + c * d.SpecSpan;
        return jumped;
    }

    // The window's frequencies as they are now (after the window itself was moved: two fingers).
    private static void HoldHere(int r)
    {
        lock (Lock)
        {
            var d = _r[r];
            if (d.SpecSpan > 0) _holdHz[r] = d.SpecCenter - d.SpecSpan / 2.0 + _zc[r] * d.SpecSpan;
        }
    }
    // The lupa's whole waterfall is to be redrawn from the history (and its live rows wait for that).
    private static volatile bool _imagePending;
    private static long _imageAt = long.MinValue / 2;
    private const long ImageEveryMs = 300;   // while two fingers zoom: about three redraws a second
    private static double _gD0, _gX0, _gZ0, _gC0;
    private static long _lastTapAt;
    private static int _lastTapRadio = -1;

    /// <summary>The lupa's waterfall is on show instead of the two cards.</summary>
    public static bool WaterZoom => _zoom;

    /// <summary>The magnifier tapped on the scanner screen: the 2 m waterfall over the screen, or back.</summary>
    public static void ToggleZoom()
    {
        if (_zoom) ZoomOff(); else OpenZoom(0);
    }

    /// <summary>Radio r's waterfall over the whole screen.</summary>
    public static void OpenZoom(int r)
    {
        if (_bufMode || !PanelWaterfall) return;
        bool was = _zoom;
        _zoomRadio = r;
        _zoom = true;
        if (!was) _layout++;   // 2 m <-> 70 cm in the lupa: the same rectangle, no new layout
        ShowStore();
        Console.WriteLine($"\n  [skaner] lupa: wodospad {_radioNames[r]} na caly ekran");
    }

    /// <summary>Back to the cards (the magnifier again, or leaving the scanner screen).</summary>
    public static void ZoomOff()
    {
        if (!_zoom) return;
        _zoom = false;
        _layout++;
        lock (_streams) foreach (var s in _streams) { s.Q.Clear(); s.LastOut = 0; }
        _version++;
    }

    // What the lupa shows changed: its queued rows go, and its whole waterfall is drawn again from the
    // history in the new radio / zoom / place (TakeImage).
    private static void Restart()
    {
        int r = _zoomRadio;
        lock (_streams) { _streams[ZoomStreamOf(r)].Q.Clear(); _streams[ZoomStreamOf(r)].LastOut = 0; }
        _storeRows[r] = 0;
        _imagePending = true;
        _version++;
    }

    // ---- the panel's stores (OPT_WFCODES 3, 3.12, user: switching cards / lupa lagged): the lupa of each
    // radio is kept on the panel and kept current while the scanner screen is on show (rows of the one
    // not on show come "store only"), the cards too while the lupa is open. Opening the lupa or switching
    // 2 m / 70 cm then draws from the panel's memory at once - a whole picture (288 KB over the panel's
    // slow TCP, ~1.5 s) only when the store is not whole: after a zoom, another view, a new session. ----
    /// <summary>The panel keeps the lupa of each radio and the cards apart (OPT_WFCODES 3).</summary>
    public static volatile bool PanelStores;
    private static readonly int[] _storeRows = new int[Radios];   // rows the panel's store of each radio has, as now
    private static volatile bool _storeShowDue;
    private static int ZoomStreamOf(int r) => 2 + r;

    /// <summary>The lupa of radio r as the panel keeps it: the lupa's rectangle, x tagged with the radio (stores).</summary>
    public static Rectangle StoreRect(int r)
    {
        var z = ZoomRect;
        return PanelStores && !z.IsEmpty ? new Rectangle(z.X | ((r + 1) << 12), z.Y, z.Width, z.Height) : z;
    }

    /// <summary>A new session: the panel keeps nothing yet.</summary>
    public static void StoresReset() { _storeRows[0] = _storeRows[1] = 0; }

    // The lupa opened or switched radio: the panel's store when it is whole (its colours sent, it draws it),
    // else a whole new picture.
    private static void ShowStore()
    {
        int r = _zoomRadio;
        var z = ZoomRect;
        if (PanelStores && !z.IsEmpty && _storeRows[r] >= z.Height) { _storeShowDue = true; _version++; }
        else Restart();
    }

    /// <summary>The lupa's store is to be drawn from the panel's memory now (its table sent forced).</summary>
    public static bool TakeStoreShow()
    {
        if (!_storeShowDue) return false;
        _storeShowDue = false;
        return true;
    }

    /// <summary>
    /// The lupa's whole waterfall, when it is due (opened, another radio, zoomed or moved; while two
    /// fingers zoom, at most every <see cref="ImageEveryMs"/>): its rectangle and RGB565 big-endian
    /// rows, the newest on top, drawn from the history as the live rows would have been.
    /// </summary>
    public static bool TakeImage(out Rectangle rect, out byte[] image, out int radio)
    {
        rect = StoreRect(_zoomRadio);
        image = Array.Empty<byte>();
        radio = _zoomRadio;
        if (!_zoom || !_imagePending || _bufMode || !PanelWaterfall) return false;
        if (rect.IsEmpty) { _imagePending = false; return false; }   // the spectrum only
        if (_gActive) return false;   // stretched by the panel until the fingers lift
        long now = Environment.TickCount64;
        if (now - _imageAt < ImageEveryMs) return false;
        _imagePending = false;
        _imageAt = now;
        lock (Lock)
        {
            int r = _zoomRadio, w = rect.Width;
            radio = r;
            var d = _r[r];
            double lo = _zc[r] - 0.5 / _zf[r], hi = _zc[r] + 0.5 / _zf[r];
            image = new byte[w * rect.Height];   // codes (OxideLook): the colours are the radio's table
            var flat = Array.Empty<float>();
            // Oldest first, so the flattening runs forward as it does live; the newest lands on top.
            for (int age = Math.Min(d.HistCount, rect.Height) - 1; age >= 0; age--)
            {
                var h = d.Hist[(d.HistNext - 1 - age + 2 * ZoomH) % ZoomH];
                var (rlo, rhi) = RowWindow(d, h.Center, h.Span, lo, hi);
                var hcols = Columns(h.Bins, w, rlo, rhi);
                FillGap(hcols, d, h.Center, h.Span, rlo, rhi, false);
                var codes = OxideLook.Codes(r, hcols, ref flat);
                MarkEdges(codes, h.Center, h.Vfo, h.Span, h.Bw, h.Mode, rlo, rhi, h.Seq);
                Buffer.BlockCopy(codes, 0, image, age * w, w);
            }
            d.FlatZoom = flat;
            _storeRows[r] = rect.Height;
            WebZoomImage(r, image, w, rect.Height);
        }
        lock (_streams) { _streams[ZoomStreamOf(radio)].Q.Clear(); _streams[ZoomStreamOf(radio)].LastOut = 0; }
        return true;
    }

    /// <summary>The panel keeps coded waterfalls (OPT_WFCODES): a new floor or contrast is a colour table, no picture.</summary>
    public static volatile bool PanelCodes;

    /// <summary>The waterfalls on show now and whose colours they take: the lupa's, or both cards'.</summary>
    public static List<(Rectangle Rect, int Radio, bool KeepOnly)> ActiveWaterfalls()
    {
        var list = new List<(Rectangle, int, bool)>(4);
        if (_bufMode || !PanelWaterfall) return list;
        // With stores every waterfall the panel keeps, those not on show "keep only" (no drawing).
        for (int k = 0; k < Radios; k++)
            if (!_zoom || PanelStores) list.Add((WaterRect(k), k, _zoom));
        if (!ZoomRect.IsEmpty)
            for (int r = 0; r < Radios; r++)
            {
                bool shown = _zoom && r == _zoomRadio;
                if (shown || PanelStores) list.Add((StoreRect(r), r, !shown));
            }
        return list;
    }

    // The 2 m / 70 cm switch on the strip (narrower since 3.12: CENTER went in beside it).
    private static Rectangle RadioBtn(int k) => new(Proto.W - 4 - (2 - k) * 52, 3, 48, 22);

    // CENTER (3.12, user: "brakuje mi guzika center, wciśniesz go w tą samą belkę?", "center ma centrować widok"):
    // the red line in the middle at any zoom. The radio's IQ centre goes onto its tuned frequency - the scanner page
    // has Oxide move its hardware centre there (after a frequency moved by hand Oxide leaves it where it was, so
    // the line stood off the middle, at x1 too) - and the lupa's window onto the middle of the IQ, where the tuned
    // frequency then stands.
    private static readonly Rectangle CenterBtn = new(630, 3, 58, 22);

    private static void CenterZoom()
    {
        int r = _zoomRadio;
        Post($"/api/srodek/{r}");
        Console.WriteLine($"\n  [skaner] lupa: CENTER {_radioNames[r]}");
        lock (Lock)
        {
            var d = _r[r];
            if (d.SpecSpan <= 0 || d.SpecVfo <= 0) return;
            // Round the tuned frequency at once (a part may be past the IQ until Oxide has moved there - dark).
            _holdHz[r] = d.SpecVfo;
            double c = (d.SpecVfo - (d.SpecCenter - d.SpecSpan / 2.0)) / d.SpecSpan;
            // While the scan runs the window is a place in the span (RehomeZoom): there, within the span (3.12, review).
            if (ScanRuns(d)) c = Math.Clamp(c, 0.5 / _zf[r], 1 - 0.5 / _zf[r]);
            _zc[r] = c;
        }
        Restart();
    }

    /// <summary>Two fingers on the lupa's waterfall (MSG_VIEW): spread or pinch zooms, moving moves.</summary>
    public static void Gesture(byte phase, int cx, int cy, int dist)
    {
        // The fingers lifted: heard with the lupa shut as well (3.12, review: an end that came after the lupa closed left
        // "two fingers zooming" on, and the reopened lupa's waterfall stayed black).
        if (phase == Proto.ViewEnd && _gActive && !_zoom) { _gActive = false; return; }
        if (!_zoom) return;
        int r = _zoomRadio;
        _vfoHold = _vfoGrab = false;   // two fingers: no frequency by finger
        if (phase == Proto.ViewBegin)
        {
            _gD0 = Math.Max(10, dist); _gX0 = cx; _gZ0 = _zf[r]; _gC0 = _zc[r];
            // A panel that can stretch its waterfall (OPT_WFCODES 2) shows the zoom at once from what it
            // keeps; the window that has is this one (3.12, user: "zoomowanie nadal laguje").
            _gLo0 = _zc[r] - 0.5 / _zf[r]; _gHi0 = _zc[r] + 0.5 / _zf[r];
            _gActive = PanelView && !ZoomRect.IsEmpty;
            return;
        }
        if (phase == Proto.ViewEnd)
        {
            // The fingers lifted: the sharp picture of the new window (the stretched one meanwhile).
            if (_gActive) { _gActive = false; Restart(); }
            return;
        }
        if (phase != Proto.ViewUpdate) return;
        double z = Math.Clamp(_gZ0 * Math.Max(10, dist) / _gD0, 1, ZoomMax);
        // The frequency under the fingers' first midpoint stays under their midpoint now.
        double f = _gC0 + (_gX0 / ZoomW - 0.5) / _gZ0;
        double c = f - (cx / (double)ZoomW - 0.5) / z;
        c = Math.Clamp(c, 0.5 / z, 1 - 0.5 / z);
        if (Math.Abs(z - _zf[r]) < 0.01 && Math.Abs(c - _zc[r]) < 0.002) return;
        _zf[r] = z; _zc[r] = c;
        HoldHere(r);
        _storeRows[r] = 0;   // the store holds the old window until the whole picture after the fingers lift
        if (_gActive) { _viewDue = true; _version++; }
        else Restart();
    }

    /// <summary>The panel stretches its kept waterfall (MSG_WFVIEW, OPT_WFCODES 2).</summary>
    public static volatile bool PanelView;
    private static volatile bool _gActive, _viewDue;
    private static double _gLo0, _gHi0;
    private static long _viewAt;

    /// <summary>
    /// While two fingers zoom (at most every 40 ms): how the panel is to stretch the waterfall it keeps,
    /// 16.16 - screen column i shows kept column (a + i * b) >> 16, the nearest one.
    /// </summary>
    public static bool TakeView(out Rectangle rect, out int a, out int b)
    {
        rect = StoreRect(_zoomRadio); a = 0; b = 65536;
        if (!_viewDue || !_gActive || !_zoom || rect.IsEmpty) return false;
        long now = Environment.TickCount64;
        if (now - _viewAt < 40) return false;
        _viewDue = false;
        _viewAt = now;
        int r = _zoomRadio;
        double lo1 = _zc[r] - 0.5 / _zf[r], hi1 = _zc[r] + 0.5 / _zf[r], w0 = _gHi0 - _gLo0;
        if (w0 <= 0) return false;
        double scale = (hi1 - lo1) / w0;
        // Screen column i shows the fraction lo1 + (i + 0.5) / W * (hi1 - lo1) of the span, which is kept
        // column (f - lo0) / w0 * W - 0.5; + 0.5 rounds it, the panel takes the floor.
        double a0 = (lo1 - _gLo0) / w0 * rect.Width + 0.5 * scale;
        a = (int)Math.Round(a0 * 65536);
        b = (int)Math.Round(scale * 65536);
        return true;
    }

    // ---- the frequency by finger (3.12, user: "chwytak przesuwak freq tam gdzie czerwona linia środka
    // częstotliwości, 1 s trzymania i można przesuwać freq", step 0.5 kHz; then 500 ms): a finger held within
    // 25 px of the red line takes it; the line then follows the finger over the picture as it stands, and the
    // radio is told once, where the finger lifts. Not while the finger moves (3.12, user: "jak chcę przesunąć
    // palcem częstotliwość to włącza się skan"): Oxide keeps the spectrum centred on the tuned frequency, so
    // each retune slid the picture under a still finger, the next reading under it was further on again, and
    // the radio ran away like a scan. Taking the line stops a running scan, so the picture stands still while
    // it is aimed (Oxide ends a scan on a radio told a frequency anyway). ----
    private const int VfoGrabPx = 25, VfoHoldMs = 500, VfoStepHz = 500;   // 1 s until 3.12 ("zmień na 500ms")
    private static volatile bool _vfoHold, _vfoGrab;
    private static long _vfoT0, _vfoSentAt;
    private static int _vfoX0, _vfoY0;
    private static volatile int _vfoX, _vfoShift;   // the finger's column now; the line's column minus the finger's
    // Held away from the line (3.12, user: "kliknąć i jak przytrzymam gdziekolwiek, to tam się sama kreska ustawi"):
    // the line comes to the finger when the hold is up, and the radio goes there when it lifts (moved or not).
    private static volatile bool _vfoFar;
    private static long _vfoSent = -1;
    private static int _vfoSentRadio = -1;   // the radio _vfoSent went to

    // The zoom window of radio r in Hz: its left edge and its width.
    private static (double Left, double Span) ZoomHz(Radio d, int r)
    {
        double lo = _zc[r] - 0.5 / _zf[r];
        return (d.SpecCenter - d.SpecSpan / 2.0 + lo * d.SpecSpan, d.SpecSpan / _zf[r]);
    }

    /// <summary>The frequency under column x of radio r's lupa as its picture stands now, on the 0.5 kHz
    /// steps; 0 without a picture.</summary>
    private static long HzAtX(Radio d, int r, int x)
    {
        var (left, span) = ZoomHz(d, r);
        if (span <= 0) return 0;
        return (long)Math.Round((left + Math.Clamp(x, 0, ZoomW - 1) / (double)ZoomW * span) / VfoStepHz) * VfoStepHz;
    }

    /// <summary>The lupa's column of the tuned frequency at position vx: one rule for the tick on the scale and the mark
    /// on the panel's spectrum.</summary>
    private static int VfoMarkCol(double vx) => double.IsFinite(vx) ? (int)Math.Floor(vx) : -1;

    /// <summary>The frequency radio r's lupa shows as tuned: under the line a finger holds, then the one
    /// sent until the radio has it.</summary>
    private static long VfoShownHz(Radio d, int r)
    {
        if (r != _zoomRadio) return d.SpecVfo;
        if (_vfoGrab)
        {
            long under = HzAtX(d, r, _vfoX + _vfoShift);
            if (under > 0) return under;
        }
        if (_vfoSent > 0 && _vfoSentRadio == r && Environment.TickCount64 - _vfoSentAt < 3000 && d.SpecVfo != _vfoSent) return _vfoSent;
        return d.SpecVfo;
    }

    /// <summary>A finger down on the lupa: true when it is near the red line (the hold has begun).</summary>
    public static bool VfoDown(int x, int y)
    {
        if (!_zoom || _bufMode || x >= ZoomW || y < ZoomTop - 14) return false;
        double vx;
        lock (Lock)
        {
            var d = _r[_zoomRadio];
            var (left, span) = ZoomHz(d, _zoomRadio);
            if (span <= 0) return false;
            vx = (VfoShownHz(d, _zoomRadio) - left) / span * ZoomW;
        }
        bool near = Math.Abs(x - vx) <= VfoGrabPx;
        // Away from the line only on the waterfall or the spectrum (the scale's row above them takes the line only).
        if (!near && y < ZoomTop) return false;
        _vfoGrab = false;
        _vfoT0 = Environment.TickCount64; _vfoX0 = x; _vfoY0 = y;
        // By the line: it moves as far as the finger does, from where it is - a finger a little beside it that lifts
        // again where it came down leaves the frequency as it was. Away from it: the line comes under the finger.
        _vfoFar = !near;
        _vfoX = x; _vfoShift = near ? (int)Math.Round(vx) - x : 0;
        _vfoHold = true;
        return true;
    }

    public static void VfoMove(int x, int y)
    {
        if (!_vfoHold) return;
        if (!_vfoGrab)
        {
            if (Environment.TickCount64 - _vfoT0 >= VfoHoldMs) VfoTake();
            else
            {
                // Moved before the hold was up: not a grab (and nothing else either).
                if (Math.Abs(x - _vfoX0) > 12 || Math.Abs(y - _vfoY0) > 12) _vfoHold = false;
                return;
            }
        }
        if (x != _vfoX)
        {
            _vfoX = x;
            _version++;
            // The line's part in the spectrum (the panel draws it) goes along now, not with the next row of data -
            // it lagged behind the part on the scale and the line looked broken (3.12, user: "kreska się załamuje").
            _specDue[_zoomRadio] = true;
        }
    }

    /// <summary>The finger lifted: true when it had taken the line (else the touch was a plain tap).</summary>
    public static bool VfoUp(int x, bool cancel)
    {
        bool took = _vfoGrab;
        if (took && !cancel) VfoSet(x);
        _vfoHold = _vfoGrab = false;
        _vfoFar = false;
        _specDue[_zoomRadio] = true;
        _version++;
        return took;
    }

    private const int LupaTap = -2;   // _lastTapRadio: the last tap was on the lupa's waterfall / spectrum

    // Every frame (Want): the line is taken once the finger has held still for a second.
    private static void VfoTick()
    {
        if (_vfoHold && !_vfoGrab && Environment.TickCount64 - _vfoT0 >= VfoHoldMs) VfoTake();
    }

    private static void VfoTake()
    {
        _vfoGrab = true;
        _specDue[_zoomRadio] = true;
        _version++;
        // Nothing happens to a scanner that is not running (the scanner page asks Oxide first).
        Post($"/api/skan/{_zoomRadio}/stop");
    }

    // Where the finger lifted: the frequency under the line, to the radio (unless the finger came back to
    // where it took the line).
    private static void VfoSet(int x)
    {
        if (!_vfoFar && Math.Abs(x - _vfoX0) <= 2) return;
        int r = _zoomRadio;
        long hz;
        lock (Lock) hz = HzAtX(_r[r], r, x + _vfoShift);
        if (hz <= 0) return;
        _vfoSent = hz; _vfoSentAt = Environment.TickCount64; _vfoSentRadio = r;
        Post($"/api/czest/{r}/{hz}");
        Console.WriteLine($"\n  [skaner] {_radioNames[r]}: {(hz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture)} MHz (czerwona linia przesunieta palcem)");
    }

    // ---- the lupa's settings (3.12, user: "panel solo traktujemy jako rozszerzony z ustawieniami";
    // the cards' page stays the basic one) ----
    // Right of the waterfall one upright bar, as in SDR# (user: "w jednej linii po prawej stronie, tło
    // jest zarazem legendą"): the dB scale with the waterfall's own colours painted along it, a handle at
    // the floor (below it: the background colour) and one at the top colour; closer together = more
    // contrast, a finger between them moves both. The panel's own levels, saved, independent of Oxide
    // (OxideLook). On the strip, between the frequency and the 2 m / 70 cm switch,
    // the filter's width with its value, in steps of 0.5 kHz: Oxide's own filter of that radio (the
    // scanner page's /api/bw = rigctld "M <mode> <width>", which this Oxide applies while the mode stays;
    // the next channel of a scan brings its own width).
    // The settings column right of the lupa (3.12): "jak Oxide" (Oxide's floor and ceiling at one tap), the
    // levels bar (the legend), the palette, the view.
    private static readonly Rectangle RightCol = new(ZoomW, ZoomTop, Proto.W - ZoomW, ZoomH);
    private static readonly Rectangle OxideBtn = new(ZoomW + 4, ZoomTop + 4, Proto.W - ZoomW - 8, 26);
    private static readonly Rectangle PalBtn = new(ZoomW + 4, Proto.H - 80, Proto.W - ZoomW - 8, 36);
    private static readonly Rectangle ViewBtn = new(ZoomW + 4, Proto.H - 40, Proto.W - ZoomW - 8, 36);   // WODOSPAD / WIDMO / OBA
    private const int BarX = 752, BarW = 22;                                 // the bar; figures left of it, handles right
    private const int BarTop = ZoomTop + 44, BarBottom = Proto.H - 94;
    private static readonly Rectangle LevelCol = new(ZoomW, BarTop - 14, Proto.W - ZoomW, BarBottom - BarTop + 28);   // a finger on a handle
    /// <summary>Drawn in the waterfall's own colours, past the picture's curve: the levels bar (the legend).</summary>
    // The tick of the tuned frequency on the scale too (3.12): through the picture's filters its 3 px came out as two
    // bright and two dim ones, half a pixel beside the panel's own mark on the spectrum under it.
    public static Rectangle[] ExactAreas => _zoom && !_bufMode
        ? (_tickRect.IsEmpty ? new[] { new Rectangle(BarX, BarTop, BarW, BarBottom - BarTop + 1) }
                             : new[] { new Rectangle(BarX, BarTop, BarW, BarBottom - BarTop + 1), _tickRect })
        : Array.Empty<Rectangle>();
    private static Rectangle _tickRect;   // where DrawZoom put the tick last (the live lupa)
    // The column of that tick, gold or not, and its radio (-1: none drawn): the panel's mark on the spectrum is sent in
    // the same column right after the picture (TakeSpecLines), so the two move together under a finger.
    private static int _tickCol = -1, _tickRadio = -1;
    private static bool _tickGold;
    // The tuned frequency's mark last sent to the panel's spectrum (TakeSpecLines): a moved one goes at once.
    private static int _specMarkCol = -1, _specMarkRadio = -1;
    private static bool _specMarkGold;
    private const double BarMinDb = OxideLook.FloorMin, BarMaxDb = 0;
    private static int _barMode;                                             // under the finger: 0 floor, 1 top, 2 both
    private static double _barDb0, _barFloor0, _barTop0;
    private static double DbAtY(int y) => BarMaxDb - (y - BarTop) * (BarMaxDb - BarMinDb) / (BarBottom - BarTop);
    private static int YAtDb(double db) => (int)Math.Round(BarTop + (BarMaxDb - db) * (BarBottom - BarTop) / (BarMaxDb - BarMinDb));
    private static readonly Rectangle BwBox = new(392, 0, 234, 28);      // the width's value and its track
    private const int BwTrackX0 = 496, BwTrackX1 = 616;                  // where its knob's centre travels (640 until CENTER)
    private const int BwStep = 500;
    private static int _bwDrag = -1, _bwSent = -1, _bwPosted = -1;        // Hz
    private static long _bwSentAt, _bwPostAt;
    private static int _bwSentRadio = -1, _bwGrabDx, _bwGrab0;            // the radio _bwSent went to; the finger's offset from the knob

    /// <summary>The widths this slider offers a mode (Hz), or null: not one it changes.</summary>
    private static (int Min, int Max)? BwRange(string mode) => mode.ToUpperInvariant() switch
    {
        "FM" or "AM" => (3000, 25000),
        "USB" or "LSB" => (500, 6000),
        "CW" or "CWR" => (500, 3000),
        _ => null,
    };

    /// <summary>The width to show: the one under the finger, then the one sent until the radio reports it.</summary>
    private static int BwShown(Radio d, int r)
    {
        if (_bwDrag > 0 && r == _zoomRadio) return _bwDrag;
        if (_bwSent > 0 && _bwSentRadio == r && Environment.TickCount64 - _bwSentAt < 3000 && d.Bw != _bwSent) return _bwSent;
        return d.Bw;
    }

    // The lupa's state on the strip, a button: the scan of its radio started or stopped.
    private static Rectangle _stateBtn;

    // The channel arrows on the strip while the scan is stopped (empty while it runs).
    private const int ChArrowW = 30;
    private static Rectangle _chPrev, _chNext;

    private static void StepChannel(int by)
    {
        int r = _zoomRadio;
        Post($"/api/kanal/{r}/{(by > 0 ? "nastepny" : "poprzedni")}");
        Console.WriteLine($"\n  [skaner] {_radioNames[r]}: kanal {(by < 0 ? "poprzedni" : "nastepny")} (strzalka w lupie)");
    }

    private static void DrawArrow(Graphics g, Rectangle b, int dir, bool pressed = false)
    {
        using (var bg = new SolidBrush(pressed ? Color.FromArgb(0, 120, 190) : Color.FromArgb(58, 62, 70))) g.FillRectangle(bg, b);
        float cx = b.X + b.Width / 2f, cy = b.Y + b.Height / 2f;
        var tri = dir < 0
            ? new[] { new PointF(cx + 5, cy - 7), new PointF(cx + 5, cy + 7), new PointF(cx - 6, cy) }
            : new[] { new PointF(cx - 5, cy - 7), new PointF(cx - 5, cy + 7), new PointF(cx + 6, cy) };
        g.FillPolygon(Brushes.White, tri);
    }

    // Oxide's own state decides (the scanner page asks it): the state shown here only reads the frequency,
    // so a scan held on a transmission showed ODBIÓR and a tap there asked a running scanner to start.
    private static void ToggleScan()
    {
        int r = _zoomRadio;
        Post($"/api/skan/{r}/przelacz");
        Console.WriteLine($"\n  [skaner] {_radioNames[r]}: skanowanie przelaczone (przycisk stanu w lupie)");
    }

    /// <summary>A slider of the lupa under (x, y): 0 the levels bar, 2 the filter's width; -1 none.</summary>
    public static int SliderAt(int x, int y)
    {
        if (!_zoom || _bufMode) return -1;
        if (LevelCol.Contains(x, y))
        {
            // Only a handle takes the finger, the nearer one within 18 px (3.12, user: "tylko chwytakiem
            // suwaka, nie klikiem w pozycję" - a tap meant for the view button below moved the floor).
            var (fl, rg) = OxideLook.Levels(_zoomRadio);
            double top = fl + rg;
            int yf = YAtDb(fl), yt = YAtDb(top);
            int df = Math.Abs(y - yf), dt = Math.Abs(y - yt);
            if (Math.Min(df, dt) > 18) return -1;
            _barMode = dt <= df ? 1 : 0;
            _barDb0 = DbAtY(y); _barFloor0 = fl; _barTop0 = top;
            return 0;
        }
        if (BwBox.Contains(x, y))
        {
            // Only the knob takes the finger, as on the levels bar (3.12, review: a tap on the value text set the filter to
            // its narrowest, and the next-channel arrow ends a finger's width from it). It moves by as much as the finger.
            (int Min, int Max)? range;
            int now;
            lock (Lock) { var d = _r[_zoomRadio]; range = BwRange(d.Mode); now = BwShown(d, _zoomRadio); }
            if (range is not { } rg || now <= 0 || rg.Max <= rg.Min) return -1;
            double p = Math.Clamp((now - rg.Min) / (double)(rg.Max - rg.Min), 0, 1);
            int kx = (int)Math.Round(BwTrackX0 + p * (BwTrackX1 - BwTrackX0));
            if (Math.Abs(x - kx) > 18) return -1;
            _bwGrabDx = x - kx;
            _bwGrab0 = _bwPosted = now;
            _bwPostAt = Environment.TickCount64;
            return 2;
        }
        return -1;
    }

    /// <summary>A finger on slider k at (x, y): the waterfall (or the filter) follows it; commit = it lifted.</summary>
    public static void Slide(int k, int x, int y, bool commit)
    {
        int r = _zoomRadio;
        if (k == 2)
        {
            (int Min, int Max)? range;
            lock (Lock) range = BwRange(_r[r].Mode);
            if (range is not { } rg) { _bwDrag = -1; return; }
            double p = Math.Clamp((x - _bwGrabDx - BwTrackX0) / (double)(BwTrackX1 - BwTrackX0), 0, 1);
            int hz = (int)Math.Round((rg.Min + p * (rg.Max - rg.Min)) / BwStep) * BwStep;
            long now = Environment.TickCount64;
            // Heard while the finger moves (at most four times a second), and once more where it lifts.
            if (hz != _bwPosted && (commit || now - _bwPostAt >= 250))
            {
                _bwPosted = hz; _bwPostAt = now;
                _bwSent = hz; _bwSentAt = now; _bwSentRadio = r;
                Post($"/api/bw/{r}/{hz}");
            }
            _bwDrag = commit ? -1 : hz;
            if (commit)
            {
                _bwPosted = -1;
                if (hz != _bwGrab0)
                    Console.WriteLine($"\n  [skaner] {_radioNames[r]}: szerokosc filtra {(hz / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)} kHz (z panelu)");
            }
            _version++;
            return;
        }
        if (k != 0) return;
        double db = DbAtY(y), floor = _barFloor0, topDb = _barTop0;
        if (_barMode == 0) floor = Math.Clamp(db, BarMinDb, topDb - OxideLook.RangeMin);
        else if (_barMode == 1) topDb = Math.Clamp(db, floor + OxideLook.RangeMin, BarMaxDb);
        else
        {
            double span = topDb - floor;
            floor = Math.Clamp(_barFloor0 + db - _barDb0, BarMinDb, BarMaxDb - span);
            topDb = floor + span;
        }
        OxideLook.SetLevel(r, floor, topDb - floor, commit);
        // A panel with coded waterfalls takes only the new colours (DeviceSession sends the table, the
        // panel redraws from its memory); an older one the lupa's whole waterfall again (at most every
        // ImageEveryMs while sliding).
        if (!PanelCodes) _imagePending = true;
        _version++;
        if (commit)
        {
            var (fl, rg2) = OxideLook.Levels(r);
            Console.WriteLine($"\n  [skaner] {_radioNames[r]}: wodospad - podloga {fl:0} dB, zakres {rg2:0} dB (z panelu)");
        }
    }

    /// <summary>
    /// For checking the layout without touching the panel (7804 GET /api/diag/lupa0, lupa1): radio r's
    /// lupa as it would look now, its waterfall drawn from the history the way TakeImage does it.
    /// </summary>
    public static byte[] PreviewPng(int r)
    {
        r = Math.Clamp(r, 0, Radios - 1);
        using var bmp = new Bitmap(Proto.W, Proto.H, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            DrawZoom(g, r);
        }
        var zrect = ZoomRect;   // empty: the spectrum only, all drawn above
        if (!zrect.IsEmpty)
        {
            var rows = new int[zrect.Height][];
            lock (Lock)
            {
                var d = _r[r];
                double lo = _zc[r] - 0.5 / _zf[r], hi = _zc[r] + 0.5 / _zf[r];
                var flat = Array.Empty<float>();
                var la = OxideLook.LutArgb(r);
                for (int age = Math.Min(d.HistCount, zrect.Height) - 1; age >= 0; age--)
                {
                    var h = d.Hist[(d.HistNext - 1 - age + 2 * ZoomH) % ZoomH];
                    var (rlo, rhi) = RowWindow(d, h.Center, h.Span, lo, hi);
                    var hcols = Columns(h.Bins, zrect.Width, rlo, rhi);
                    FillGap(hcols, d, h.Center, h.Span, rlo, rhi, false);
                    var codes = OxideLook.Codes(r, hcols, ref flat);
                    MarkEdges(codes, h.Center, h.Vfo, h.Span, h.Bw, h.Mode, rlo, rhi, h.Seq);
                    var row = new int[zrect.Width];
                    for (int x = 0; x < zrect.Width; x++) row[x] = la[codes[x]];
                    rows[age] = row;
                }
            }
            var data = bmp.LockBits(zrect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < zrect.Height; y++)
                    if (rows[y] is { } row) Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, zrect.Width);
            }
            finally { bmp.UnlockBits(data); }
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    // "jak Oxide": radio r's floor and ceiling as Oxide has them now; the palette: the next one (3.12, user).
    private static void LevelsFromOxide()
    {
        int r = _zoomRadio;
        OxideLook.SyncFromOxide(r);
        if (!PanelCodes) _imagePending = true;
        _version++;
        var (fl, rg) = OxideLook.Levels(r);
        Console.WriteLine($"\n  [skaner] {_radioNames[r]}: poziomy jak w Oxide (podloga {fl - OxideLook.OxideOffsetDb:0}, gora {fl + rg - OxideLook.OxideOffsetDb:0} w liczbach Oxide)");
    }

    private static void NextPalette()
    {
        OxideLook.NextPalette();
        if (!PanelCodes) _imagePending = true;
        _version++;
        Console.WriteLine($"\n  [skaner] paleta wodospadow: {OxideLook.PaletteLabel}");
    }

    /// <summary>The levels bar of radio r: its colours along the dB scale (the legend), the floor and top handles.</summary>
    private static void DrawLevelBar(Graphics g, int r, Font f)
    {
        var col = RightCol;
        using (var bg = new SolidBrush(Color.FromArgb(20, 23, 28))) g.FillRectangle(bg, col);
        using (var sep = new Pen(Color.FromArgb(44, 48, 56))) g.DrawLine(sep, col.X, col.Y, col.X, col.Bottom - 1);
        var (fl, rg) = OxideLook.Levels(r);
        double top = fl + rg;
        // The bar painted with the very colours the waterfall's codes get: it is the waterfall's legend.
        var la = OxideLook.LutArgb(r);
        int h = BarBottom - BarTop + 1;
        using (var bmp = new Bitmap(BarW, h, PixelFormat.Format32bppArgb))
        {
            var px = new int[BarW * h];
            for (int y = 0; y < h; y++)
            {
                int c = (int)Math.Clamp(Math.Round((DbAtY(BarTop + y) - OxideLook.CodeDb0) / OxideLook.CodeStep), 0, 254);
                for (int x = 0; x < BarW; x++) px[y * BarW + x] = la[c];
            }
            var data = bmp.LockBits(new Rectangle(0, 0, BarW, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try { for (int y = 0; y < h; y++) Marshal.Copy(px, y * BarW, data.Scan0 + y * data.Stride, BarW); }
            finally { bmp.UnlockBits(data); }
            g.DrawImageUnscaled(bmp, BarX, BarTop);
        }
        // The scale in Oxide's numbers (this side's dB less OxideOffsetDb, 3.12): a tick every 10, a figure every 20.
        var right = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
        using (var tick = new Pen(Color.FromArgb(90, 95, 105)))
            for (int ox = -160; ox <= 0; ox += 10)
            {
                double db = ox + OxideLook.OxideOffsetDb;
                if (db < BarMinDb || db > BarMaxDb) continue;
                int y = YAtDb(db);
                g.DrawLine(tick, BarX - 4, y, BarX - 1, y);
                if (ox % 20 == 0)
                    g.DrawString(ox.ToString(CultureInfo.InvariantCulture), f, Brushes.Gray, new RectangleF(col.X, y - 7, BarX - 5 - col.X, 14), right);
            }
        DrawHandle(g, YAtDb(fl));
        DrawHandle(g, YAtDb(top));
    }

    private static void DrawHandle(Graphics g, int y)
    {
        using (var line = new Pen(Color.FromArgb(235, 238, 242), 2)) g.DrawLine(line, BarX - 2, y, BarX + BarW + 1, y);
        using (var knob = new SolidBrush(Color.FromArgb(225, 228, 232))) g.FillRectangle(knob, BarX + BarW + 2, y - 7, 19, 14);
        using (var edge = new Pen(Color.FromArgb(70, 74, 82))) g.DrawRectangle(edge, BarX + BarW + 2, y - 7, 19, 14);
    }

    // ---- rows to the panel at an even pace ----
    // Oxide's I/Q comes in uneven lumps, so the rows did (2.12: 100 to 480 ms apart) and the panel's
    // waterfall scrolled in jerks ("lekko przycina"). Each waterfall's rows now wait in a short queue
    // and go out one per its average interval, a little faster while the queue is long, a little
    // slower while it is short - about two rows (some 300 ms) of delay for an even scroll.
    private sealed class RowStream
    {
        public readonly Queue<(byte[] Row, bool Clear)> Q = new();
        public double Iv = 150;
        public long LastIn, LastOut;
    }
    private static readonly RowStream[] _streams = { new(), new(), new(), new() };   // the cards of radio 1, 2; the lupa of radio 1, 2

    private static void Enqueue(int stream, byte[] row, bool clear)
    {
        long now = Environment.TickCount64;
        lock (_streams)
        {
            var s = _streams[stream];
            if (s.LastIn > 0) s.Iv = Math.Clamp(s.Iv * 0.85 + (now - s.LastIn) * 0.15, 60, 600);
            s.LastIn = now;
            if (s.Q.Count >= 12) s.Q.Dequeue();
            s.Q.Enqueue((row, clear));
        }
    }

    /// <summary>
    /// The panel scrolls the waterfall itself (MSG_WFLINE); false in portrait, where the picture
    /// reaches it turned and scaled: the waterfall is then drawn here, into the screen.
    /// </summary>
    public static volatile bool PanelWaterfall = true;

    private static readonly Radio[] _r = { new(), new() };
    private static readonly object Lock = new();
    private static readonly Dictionary<int, string> _names = new();
    private static readonly Dictionary<int, long> _chanHz = new();   // each channel's frequency (Hz)
    private static readonly string[] _radioNames = { "Radio 1", "Radio 2" };
    private static bool _oxide;
    private static bool? _card;
    private static long _wantTick = long.MinValue / 2, _stateTick = long.MinValue / 2;
    private static Thread? _thread;
    private static volatile bool _feedWidmo;
    private static Stream? _feed;
    private static volatile int _version;
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly HttpClient Quick = new() { Timeout = TimeSpan.FromSeconds(4) };
    /// <summary>The waterfall of radio n on the canvas: the panel draws there, the canvas stays black.</summary>
    public static Rectangle WaterRect(int n) => new(LeftW, n * PanelH + WaterTop, WaterW, WaterH);

    // ---- the panel in a browser (PanelWeb, 12.12, user: "zrób mi waterfalle w lustrze panelu web") ----
    // The panel draws the waterfalls (rows of codes, MSG_WFLINE) and the spectrum lines (MSG_SPECLINE) itself, so the
    // picture the server sends is black there. For the browser they are drawn here from what the server keeps: the
    // cards' from Radio.Water, the lupa's from its rows and whole pictures (TakeImage) kept below, the lines as the
    // server draws them when the panel does not (_selfDraw).
    [ThreadStatic] private static bool _selfDraw;
    private static volatile int _webRows;
    private static readonly int[][] _webZoom = { new int[ZoomW * ZoomH], new int[ZoomW * ZoomH] };
    private static readonly int[] _webZoomW = new int[Radios], _webZoomH = new int[Radios], _webZoomTop = new int[Radios];

    /// <summary>Changes with every waterfall row (any radio): the browser's picture is due again.</summary>
    public static int WebRows => _webRows;

    /// <summary>A row of the lupa of radio r (codes), the newest on top (under Lock).</summary>
    private static void WebZoomRow(int r, byte[] codes)
    {
        int w = codes.Length, h = ZoomRect.Height;
        if (w <= 0 || h <= 0 || w > ZoomW || h > ZoomH) return;
        if (_webZoomW[r] != w || _webZoomH[r] != h) { _webZoomW[r] = w; _webZoomH[r] = h; _webZoomTop[r] = 0; Array.Clear(_webZoom[r]); }
        int top = _webZoomTop[r] = (_webZoomTop[r] + h - 1) % h;
        var la = OxideLook.LutArgb(r);
        var ring = _webZoom[r];
        for (int x = 0; x < w; x++) ring[top * w + x] = la[codes[x]];
    }

    /// <summary>The lupa's whole picture of radio r (codes, w x h, the newest row first), as the panel got it (under Lock).</summary>
    private static void WebZoomImage(int r, byte[] image, int w, int h)
    {
        if (w <= 0 || h <= 0 || w > ZoomW || h > ZoomH || image.Length < w * h) return;
        _webZoomW[r] = w; _webZoomH[r] = h; _webZoomTop[r] = 0;
        var la = OxideLook.LutArgb(r);
        var ring = _webZoom[r];
        for (int i = 0; i < w * h; i++) ring[i] = la[image[i]];
        _webRows++;
    }

    /// <summary>
    /// For the browser: what the panel draws itself on the scanner screen, drawn into g (nothing else is touched);
    /// the rectangles drawn. None on the buffer page, or when the server draws them into the picture anyway (portrait).
    /// </summary>
    public static Rectangle[] DrawPanelParts(Graphics g)
    {
        if (_bufMode || !PanelWaterfall) return Array.Empty<Rectangle>();
        var list = new List<Rectangle>(4);
        lock (Lock)
        {
            _selfDraw = true;
            try
            {
                if (_zoom)
                {
                    int r = _zoomRadio;
                    var zr = ZoomRect;
                    int w = _webZoomW[r], h = Math.Min(_webZoomH[r], zr.Height);
                    if (!zr.IsEmpty && w > 0 && h > 0)
                    {
                        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                        try
                        {
                            for (int y = 0; y < h; y++)
                                Marshal.Copy(_webZoom[r], ((_webZoomTop[r] + y) % _webZoomH[r]) * w, data.Scan0 + y * data.Stride, w);
                        }
                        finally { bmp.UnlockBits(data); }
                        g.DrawImageUnscaled(bmp, zr.X, zr.Y);
                        list.Add(new Rectangle(zr.X, zr.Y, w, h));
                    }
                    var sr = SpecZoomRect;
                    if (!sr.IsEmpty && PanelSpec) { DrawZoomSpectrum(g, _r[r], r, sr); list.Add(sr); }
                }
                else
                    for (int n = 0; n < Radios; n++)
                    {
                        var wr = WaterRect(n);
                        DrawWaterfall(g, _r[n], wr.X, wr.Y);
                        list.Add(wr);
                        if (PanelSpec)
                        {
                            var sr = CardSpecRect(n);
                            DrawSpectrum(g, _r[n], n, sr.X, sr.Y, sr.Width, sr.Height);
                            list.Add(sr);
                        }
                    }
            }
            finally { _selfDraw = false; }
        }
        return list.ToArray();
    }

    /// <summary>
    /// The next waterfall row due (see "rows to the panel at an even pace"), its rectangle, and whether
    /// the panel is to clear the rectangle first. None on the buffer page.
    /// </summary>
    public static bool TakeRow(out Rectangle rect, out byte[] row, out bool clear, out int radio, out bool storeOnly)
    {
        rect = Rectangle.Empty; row = Array.Empty<byte>(); clear = false; radio = 0; storeOnly = false;
        lock (_streams)
        {
            if (_bufMode || !PanelWaterfall)
            {
                foreach (var st in _streams) st.Q.Clear();
                return false;
            }
            long now = Environment.TickCount64;
            for (int k = 0; k < _streams.Length; k++)
            {
                var s = _streams[k];
                bool lupa = k >= 2;
                int rad = lupa ? k - 2 : k;
                bool shown = lupa ? _zoom && rad == _zoomRadio : !_zoom;
                if (lupa && ZoomRect.IsEmpty) { s.Q.Clear(); continue; }
                // What is not on show goes only to a panel that keeps it (stores), "store only".
                if (!shown && !PanelStores) { s.Q.Clear(); continue; }
                if (s.Q.Count == 0) continue;
                double wait = s.Iv * (s.Q.Count >= 3 ? 0.8 : s.Q.Count <= 1 ? 1.15 : 1.0);
                if (s.LastOut != 0 && s.Q.Count < 5 && now - s.LastOut < wait) continue;
                (row, clear) = s.Q.Dequeue();
                s.LastOut = now;
                rect = lupa ? StoreRect(rad) : WaterRect(k);
                radio = rad;
                storeOnly = !shown;
                if (lupa) _storeRows[rad] = Math.Min(_storeRows[rad] + 1, ZoomH);
                return true;
            }
        }
        return false;
    }

    public static int Version => _version;

    // ---------------------------------------------------------------- the feed

    /// <summary>Called every frame while the scanner screen is on show: the spectrum too.</summary>
    public static void Want()
    {
        lock (Lock)
        {
            _wantTick = Environment.TickCount64;
            EnsureThread();
            VfoTick();
            // A feed opened without the spectrum: closed, so the next one asks for it.
            if (!_feedWidmo) try { _feed?.Dispose(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }
        DsdDue();
    }

    // ---- digital voice as Oxide reads it (3.12, user: "jak lecą cyfrowe, ma pojawiać się informacja na panelu
    // szczegółowym i podstawowym - DMR TG10 czy nazwa korespondenta, w Oxide się wyświetlają"): its decoder writes
    // one line per radio, dsd-status.txt in the radio's settings folder (the first radio: the folder itself, the
    // others radio-N), e.g. "DMR 2601234 > TG 260" or "D-Star SR9US /TIME > CQCQCQ"; empty when nothing digital is
    // on air. On the card after the state, in the lupa on the bubbles' line, left. ----
    private static readonly string OxideConfig = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "sdroxide", "sdroxide", "config");
    private static readonly string[] _dsd = { "", "" };
    // The decoder's line as last read and the frequency the radio stood on when it came: shown only there (3.12, test:
    // "DMR" stayed in the file for 12 minutes while the radio had moved on to an FM channel).
    private static readonly string[] _dsdRaw = { "", "" };
    private static readonly long[] _dsdHz = new long[2];
    private static long _dsdAt;
    private static readonly Color DsdColor = Color.FromArgb(90, 200, 255);

    private static void DsdDue()
    {
        long now = Environment.TickCount64;
        if (now - _dsdAt < 300) return;
        _dsdAt = now;
        for (int r = 0; r < Radios; r++)
        {
            string path = Path.Combine(r == 0 ? OxideConfig : Path.Combine(OxideConfig, $"radio-{r}"), "dsd-status.txt");
            string text = "";
            try
            {
                using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var rd = new StreamReader(f);
                text = rd.ReadToEnd().Trim();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            // "?": digital, the system not read yet - nothing worth showing.
            if (text == "?") text = "";
            bool changed;
            lock (Lock)
            {
                if (_dsdRaw[r] != text) { _dsdRaw[r] = text; _dsdHz[r] = _r[r].Hz; }
                if (text.Length > 0 && Math.Abs(_r[r].Hz - _dsdHz[r]) > 100) text = "";
                changed = _dsd[r] != text;
                _dsd[r] = text;
            }
            if (changed)
            {
                _version++;
                if (text.Length > 0) Console.WriteLine($"\n  [skaner] {_radioNames[r]}: cyfrowe {text}");
            }
        }
    }

    /// <summary>Called every frame while a panel is connected: the radios' state.</summary>
    public static void WantState()
    {
        lock (Lock)
        {
            _stateTick = Environment.TickCount64;
            EnsureThread();
        }
    }

    private static void EnsureThread()
    {
        if (_thread is not null) return;
        _thread = new Thread(Run) { IsBackground = true, Name = "scanner-screen" };
        _thread.Start();
        new Thread(BufferLoop) { IsBackground = true, Name = "scanner-buffer" }.Start();
    }

    // The spectrum stays on 3 minutes after the scanner screen was left (3.12, user: switching to it lagged):
    // Oxide's I/Q streams start only for a viewer, and starting them took a second or two before the first
    // row. The buffer's sound still stops 5 s after leaving (Shown).
    private static bool WantedWidmo() { lock (Lock) return Environment.TickCount64 - _wantTick < 180_000; }
    private static bool Shown() { lock (Lock) return Environment.TickCount64 - _wantTick < 5000; }
    private static bool WantedAny() { lock (Lock) return Environment.TickCount64 - _stateTick < 5000 || Environment.TickCount64 - _wantTick < 5000; }

    private static void Run()
    {
        while (true)
        {
            if (!WantedAny()) { Thread.Sleep(500); continue; }
            try
            {
                LoadNames();
                bool widmo = WantedWidmo();
                using var cts = new CancellationTokenSource();
                using var resp = Http.GetAsync($"{Web}/api/zdarzenia{(widmo ? "?widmo=1&biny=1024" : "")}", HttpCompletionOption.ResponseHeadersRead, cts.Token).Result;
                using var stream = resp.Content.ReadAsStream();
                lock (Lock) { _feed = stream; _feedWidmo = widmo; }
                using var reader = new StreamReader(stream);
                string ev = "";
                while (WantedAny() && (WantedWidmo() == widmo))
                {
                    string? line = reader.ReadLine();
                    if (line is null) break;
                    NamesDue();
                    if (line.StartsWith("event: ", StringComparison.Ordinal)) ev = line[7..];
                    else if (line.StartsWith("data: ", StringComparison.Ordinal)) HandleSafe(ev, line[6..]);
                }
                cts.Cancel();
            }
            catch (Exception e) when (e is HttpRequestException or IOException or AggregateException or JsonException
                                          or TaskCanceledException or ObjectDisposedException or InvalidOperationException)
            {
                if (!WantedWidmo() || _feedWidmo) Thread.Sleep(1000);
            }
            lock (Lock)
            {
                _feed = null;
                _feedWidmo = false;
                // After a reconnect the radios' states are not news (no bubble for them).
                foreach (var d in _r) d.Seen = false;
            }
        }
    }

    // The radios' and channels' names. Fetched before every connection to the events and, while one
    // lasts, again every 5 minutes (new channels in Oxide show up without a restart) - and every 30 s
    // while there are none. 2.12.2026: a server restart fetched them while port 7793 was still the old
    // server's, got nothing (silently), and the events then ran for 8 hours with no names in them:
    // every bubble said "Radio 1 / VFO" instead of "SDR 2M / SX 145.500".
    private const long NamesEveryMs = 5 * 60_000, NamesRetryMs = 30_000;
    private static long _namesAt = -NamesEveryMs, _namesTriedAt = -NamesRetryMs;
    private static bool _namesOk;

    /// <summary>Fetches the names again when they are missing or old (called from the events loop).</summary>
    private static void NamesDue()
    {
        long now = Environment.TickCount64;
        if (_namesOk ? now - _namesAt >= NamesEveryMs : now - _namesTriedAt >= NamesRetryMs) LoadNames();
    }

    private static void LoadNames()
    {
        _namesTriedAt = Environment.TickCount64;
        try
        {
            using var doc = JsonDocument.Parse(Quick.GetStringAsync($"{Web}/api/kanaly").Result);
            var names = new Dictionary<int, string>();
            var hzs = new Dictionary<int, long>();
            foreach (var k in doc.RootElement.GetProperty("kanaly").EnumerateArray())
            {
                int id = k.GetProperty("id").GetInt32();
                names[id] = k.GetProperty("nazwa").GetString() ?? "";
                if (k.TryGetProperty("hz", out var khz) && khz.ValueKind == JsonValueKind.Number) hzs[id] = khz.GetInt64();
            }
            var radios = new List<(int Id, string Name)>();
            foreach (var r in doc.RootElement.GetProperty("radia").EnumerateArray())
            {
                int id = r.GetProperty("id").GetInt32();
                if (id >= 0 && id < Radios && r.GetProperty("nazwa").GetString() is { Length: > 0 } nm) radios.Add((id, nm));
            }
            // Only a full answer replaces what is known: an empty one (Oxide's files half written) does not.
            if (radios.Count == 0) return;
            bool wasOk = _namesOk;
            lock (Lock)
            {
                _names.Clear();
                foreach (var (id, nm) in names) _names[id] = nm;
                _chanHz.Clear();
                foreach (var (id, hz) in hzs) _chanHz[id] = hz;
                foreach (var (id, nm) in radios) _radioNames[id] = nm;
            }
            _namesOk = true;
            _namesAt = Environment.TickCount64;
            if (!wasOk) Console.WriteLine($"\n  [skaner] nazwy radiow i kanalow: {radios.Count} radia, {names.Count} kanalow");
        }
        catch (Exception e) when (e is HttpRequestException or AggregateException or JsonException or KeyNotFoundException or InvalidOperationException or TaskCanceledException) { }
    }

    /// <summary>The name of the channel the radio is on, or null. Oxide keeps its last channel after a hand has
    /// tuned away (the red line, the dial) and the arrows step on from there, but its name counts only on that
    /// channel's own frequency (3.12, user: "w pamięci ma mieć tylko skąd skończył skan, nie wyświetlaj mi tego").</summary>
    private static string? OnChannel(Radio d) =>
        d.Mem >= 0 && _names.TryGetValue(d.Mem, out var nm) && nm.Length > 0 &&
        (!_chanHz.TryGetValue(d.Mem, out long chz) || Math.Abs(chz - d.Hz) <= 100) ? nm : null;

    private static string ChannelName(Radio d) => !_oxide ? "OXIDE WYŁ." : OnChannel(d) ?? "VFO";

    /// <summary>The name already says the frequency (the simplex channels' "SX 144.0125"): written beside it
    /// again, the lupa's strip showed two (3.12, user: "pomiędzy previous i next tylko jedna częstotliwość").</summary>
    private static bool NameHasHz(string name, long hz)
    {
        foreach (Match m in Regex.Matches(name, @"\d{2,4}[.,]\d{1,5}"))
            if (double.TryParse(m.Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double mhz) &&
                Math.Abs(mhz * 1e6 - hz) <= 100)
                return true;
        return false;
    }

    // Whether the radio's scanner runs: Oxide's own word on it, else the frequency moving. A scan waiting on a
    // busy channel runs (its START stays lit).
    private static bool ScanRuns(Radio d) => d.Scanning ?? (d.State == "skan" || (d.State == "tx" && !d.Held));

    // The state as the cards and the lupa write it (3.12, user: "start zielony, stop czerwony, tak samo ma być
    // na nagłówkach"): SKAN green while the scanner runs, STOP red while it stands, ODBIÓR red on a transmission.
    private static readonly Color RunGreen = Color.FromArgb(60, 200, 90), StopRed = Color.FromArgb(230, 60, 50);
    private static (string Text, Color Color) StateLabel(Radio d) => d.State switch
    {
        "off" => ("WYŁ.", Color.Gray),
        "" => ("–", Color.Gray),
        "tx" => ("ODBIÓR", StopRed),
        _ => ScanRuns(d) ? ("SKAN", RunGreen) : ("STOP", StopRed),
    };

    private static void Handle(string ev, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (ev == "stan")
        {
            lock (Lock)
            {
                _oxide = root.TryGetProperty("oxide", out var ox) && ox.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("karta", out var k) && k.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    _card = k.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("radia", out var radia))
                {
                    int i = 0;
                    foreach (var r in radia.EnumerateArray())
                    {
                        if (i >= Radios) break;
                        int n = i;
                        var d = _r[i++];
                        string was = d.State;
                        d.State = r.TryGetProperty("stan", out var s) ? s.GetString() ?? "" : "";
                        d.Hz = JLong(r, "hz", 0);
                        d.Mode = r.TryGetProperty("tryb", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
                        d.Dbm = JInt(r, "dbm", -140);
                        d.Mem = JInt(r, "mem", -1);
                        d.Muted = r.TryGetProperty("cisza", out var c) && c.ValueKind == JsonValueKind.True;
                        d.Bw = JInt(r, "bw", 0);
                        d.Sql = JInt(r, "sql", 0);
                        d.Held = r.TryGetProperty("trzymaj", out var held) && held.ValueKind == JsonValueKind.True;
                        d.Scanning = r.TryGetProperty("skanuje", out var sc) && sc.ValueKind is JsonValueKind.True or JsonValueKind.False
                            ? sc.ValueKind == JsonValueKind.True : null;
                        // A channel found: the scanner stopped on a transmission.
                        if (d.Seen && was != "tx" && d.State == "tx")
                        {
                            var pop = new PopInfo(++_popSeq, _radioNames[n], ChannelName(d), d.Hz, d.Mode, Environment.TickCount64);
                            _pops[n] = pop;
                            Console.WriteLine($"\n  [dymek] {_radioNames[n]}: {pop.Chan} {(d.Hz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture)}");
                        }
                        d.Seen = true;
                    }
                }
            }
            _version++;
        }
        else if (ev == "widmo")
        {
            int r = JInt(root, "r", -1);
            if (r < 0 || r >= Radios) return;
            var bins = Convert.FromBase64String(root.GetProperty("d").GetString() ?? "");
            if (bins.Length == 0) return;
            bool moved;
            lock (Lock)
            {
                var d = _r[r];
                var was = (d.SpecCenter, d.SpecVfo, d.SpecSpan);
                d.Spectrum = bins;
                d.SpecCenter = JLong(root, "c", d.SpecCenter);
                // The line from the row's mean ("a": eight overlapping transforms, 3.12) - the waterfall's held peaks
                // made it a comb -, averaged on like Oxide's (spectrum_speed): a row is ~0.066 s of signal; a new
                // centre (a scan hop) starts it again.
                var line = root.TryGetProperty("a", out var avg) ? Convert.FromBase64String(avg.GetString() ?? "") : bins;
                if (line.Length != bins.Length) line = bins;
                double tc = OxideLook.SpectrumTc;
                double alpha = tc <= 0 || d.SpecPow.Length != line.Length || d.SpecPowCenter != d.SpecCenter ? 1.0 : 1.0 - Math.Exp(-0.066 / tc);
                if (d.SpecPow.Length != line.Length) d.SpecPow = new double[line.Length];
                for (int i = 0; i < line.Length; i++)
                    d.SpecPow[i] += (Math.Pow(10, (-150 + line[i] * 150 / 255.0) / 10) - d.SpecPow[i]) * alpha;
                d.SpecPowCenter = d.SpecCenter;
                d.SpecVfo = JLong(root, "v", d.SpecVfo);
                d.SpecSpan = JLong(root, "s", d.SpecSpan);
                moved = was != (d.SpecCenter, d.SpecVfo, d.SpecSpan);
                // The lupa's window on its frequencies (RehomeZoom). Gone round another channel it draws no whole
                // picture (~1.5 s over the panel's TCP, the waterfall stood still meanwhile): the rows go on in the
                // new place, as with the scan's channels.
                if (moved) RehomeZoom(r, d);
                Remember(d);
                _specDue[r] = true;   // its spectrum line to the panel (TakeSpecLines)
                // As codes (OxideLook: dB, the filter's edges as thin lines); the colours - Oxide's
                // palette over this radio's floor and contrast - are a table of their own.
                var codes = OxideLook.Codes(r, Columns(bins, WaterW, 0, 1), ref d.Flat);
                long seq = ++d.RowSeq;
                MarkEdges(codes, d.SpecCenter, d.SpecVfo, d.SpecSpan, d.Bw, d.Mode, 0, 1, seq);
                d.WaterTop = (d.WaterTop + WaterH - 1) % WaterH;
                var la = OxideLook.LutArgb(r);
                for (int x = 0; x < WaterW; x++) d.Water[d.WaterTop * WaterW + x] = la[codes[x]];
                _webRows++;   // the browser's picture has a new row (PanelWeb)
                // The card: on show, or kept current on a panel that keeps it while the lupa is open.
                if (!_zoom || PanelStores) Enqueue(r, codes, false);
                d.Hist[d.HistNext] = (bins, d.SpecCenter, d.SpecVfo, d.SpecSpan, d.Bw, seq, d.Mode);
                d.HistNext = (d.HistNext + 1) % ZoomH;
                d.HistCount = Math.Min(ZoomH, d.HistCount + 1);
                // The lupa: this radio's row again, over the lupa's width and its own zoom window - on show,
                // or for the panel's store of it; not while a whole picture of it is about to come (the row
                // is in it).
                bool lupaShown = _zoom && r == _zoomRadio;
                if (!ZoomRect.IsEmpty && (lupaShown || PanelStores) && !(lupaShown && _imagePending))
                {
                    double lo = _zc[r] - 0.5 / _zf[r], hi = _zc[r] + 0.5 / _zf[r];
                    // Two fingers zooming: rows in the window the panel keeps (it stretches them with the rest).
                    if (lupaShown && _gActive) { lo = _gLo0; hi = _gHi0; }
                    var zcols = Columns(bins, ZoomRect.Width, lo, hi);
                    FillGap(zcols, d, d.SpecCenter, d.SpecSpan, lo, hi, false);
                    var zc = OxideLook.Codes(r, zcols, ref d.FlatZoom);
                    MarkEdges(zc, d.SpecCenter, d.SpecVfo, d.SpecSpan, d.Bw, d.Mode, lo, hi, seq);
                    Enqueue(ZoomStreamOf(r), zc, false);
                    WebZoomRow(r, zc);
                }
            }
            // The screen is drawn again only where a row changes it: with the lines on the panel (3.12) that is a
            // new frequency (the strip's scale, the red tick); every row used to redraw it - 30 times a second.
            if (!_bufMode && (moved || !PanelSpec || !PanelWaterfall)) _version++;
        }
    }

    // ---------------------------------------------------------------- mute all, the bubble

    /// <summary>The PC's sound card muted (the scanner page's MUTE), or null before the feed has said.</summary>
    public static bool? CardMuted { get { lock (Lock) return _card; } }

    /// <summary>All sound off (true) or on: the card, as the scanner page's MUTE does it.</summary>
    public static void SetCard(bool mute)
    {
        lock (Lock) _card = mute;
        _version++;
        Post($"/api/karta/{(mute ? 1 : 0)}");
    }

    /// <summary>A channel found: which radio, the channel, when (TickCount64). Note: an APRS message's bubble
    /// (13.12, AprsData.MessagePops) - Radio its title, Chan the sender, Note the text instead of the frequency.</summary>
    public sealed record PopInfo(int Seq, string Radio, string Chan, long Hz, string Mode, long AtMs, string? Note = null);
    private static readonly PopInfo?[] _pops = new PopInfo?[Radios];   // the last one per radio
    private static int _popSeq;

    /// <summary>The bubbles to show now: each radio's last channel found less than maxAgeMs ago, in
    /// the radios' order - both radios on a transmission = two bubbles, 2 m above 70 cm (27.11, user).</summary>
    public static List<PopInfo> Pops(long maxAgeMs)
    {
        long now = Environment.TickCount64;
        var list = new List<PopInfo>(Radios);
        lock (Lock)
            foreach (var p in _pops)
                if (p is not null && now - p.AtMs < maxAgeMs) list.Add(p);
        return list;
    }

    // A number of the feed's JSON as it comes - an integer or not, or null (a radio not read yet) -, never an exception
    // (3.12, review: "sql" null made every event throw and the feed reconnect each second; a fractional one threw an
    // exception nothing caught, and the whole server went down).
    private static long JLong(JsonElement o, string name, long none) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.TryGetInt64(out long l) ? l : (long)Math.Round(Math.Clamp(v.GetDouble(), long.MinValue / 2, long.MaxValue / 2))
            : none;

    private static int JInt(JsonElement o, string name, int none) => (int)Math.Clamp(JLong(o, name, none), int.MinValue, int.MaxValue);

    private static long _badEventAt = long.MinValue / 2;

    // One event the feed sent that could not be read: skipped (and said, at most once a minute), the feed goes on.
    private static void HandleSafe(string ev, string json)
    {
        try { Handle(ev, json); }
        catch (Exception e)
        {
            long now = Environment.TickCount64;
            if (now - _badEventAt < 60_000) return;
            _badEventAt = now;
            Console.WriteLine($"\n  [skaner] zdarzenie '{ev}' nie do odczytania, pominiete: {e.GetType().Name}: {e.Message}");
        }
    }

    // The panel's commands one after another, in the order they were made (3.12, review/test: each went on a task of
    // its own, two in flight could arrive the other way round - the filter's last width lost to an earlier one).
    private static readonly System.Threading.Channels.Channel<string> _posts = System.Threading.Channels.Channel.CreateUnbounded<string>();
    private static int _postsStarted;

    private static void Post(string path)
    {
        if (Interlocked.Exchange(ref _postsStarted, 1) == 0)
            _ = Task.Run(async () =>
            {
                await foreach (var next in _posts.Reader.ReadAllAsync())
                {
                    try { using var _ = await Quick.PostAsync(Web + next, null); }
                    catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException) { }
                }
            });
        _posts.Writer.TryWrite(path);
    }

    /// <summary>The radio's filter (its bandwidth around the tuned frequency) in pixels of a w-wide
    /// spectrum showing lo..hi (fractions) of its span, or (-1, -1).</summary>
    private static (int X0, int X1) PassBand(Radio d, int w, double lo = 0, double hi = 1) =>
        PassBand(d.SpecCenter, d.SpecVfo, d.SpecSpan, d.Bw, d.Mode, w, lo, hi);

    /// <summary>The filter's edges relative to the tuned frequency (Hz), as Oxide puts them for a width (rigctld
    /// filter_for): USB from 150 Hz above it, LSB down from 150 Hz below it (3.12, user: "jak jest SSB, dostosuj
    /// pasek BW do SSB, jak w Oxide"), the digital sidebands from 200 Hz; everything else round the frequency.</summary>
    private static (double Lo, double Hi) FilterEdges(string? mode, int bw) => (mode ?? "").ToUpperInvariant() switch
    {
        "USB" => (150, 150 + bw),
        "LSB" => (-150 - bw, -150),
        "PKTUSB" => (200, 200 + bw),
        "PKTLSB" => (-200 - bw, -200),
        _ => (-bw / 2.0, bw / 2.0),
    };

    private static (int X0, int X1) PassBand(long center, long vfo, long spanHz, int bw, string? mode, int w, double lo, double hi)
    {
        if (spanHz <= 0 || bw <= 0) return (-1, -1);
        double span = spanHz * (hi - lo);
        double left = center - spanHz / 2.0 + lo * spanHz;
        var (elo, ehi) = FilterEdges(mode, bw);
        int x0 = (int)Math.Round((vfo + elo - left) / span * w);
        int x1 = (int)Math.Round((vfo + ehi - left) / span * w);
        if (x1 - x0 < 2) { x0--; x1++; }
        // Each edge only where it is in the window: one past it is not drawn at its border (3.12, review).
        return (x0 >= 0 && x0 < w ? x0 : -1, x1 >= 0 && x1 < w ? x1 : -1);
    }

    /// <summary>
    /// The part lo..hi (fractions of the span) of a spectrum row (ScannerWeb's bytes: 0..255 for
    /// -150..0 dBFS) as w columns in dBFS, the way Oxide builds its rows: fewer columns than bins = the
    /// strongest bin of each column's slice, more = read between two bins in power (no hard blocks).
    /// </summary>
    private static double[] Columns(byte[] bins, int w, double lo, double hi)
    {
        var p = new double[bins.Length];
        for (int i = 0; i < bins.Length; i++) p[i] = Math.Pow(10, (-150 + bins[i] * 150 / 255.0) / 10);
        return ColumnsPow(p, w, lo, hi);
    }

    // ---- the gap past the IQ filled in (3.12, user: "wersja 2, żeby tam wypełnić lukę"): after a frequency moved by
    // hand Oxide centres its IQ on it, and the lupa's window, held on its frequencies, reached past the data - a dark
    // band till CENTER. Now that band shows the last picture of those frequencies, from before the move: in the
    // waterfall MemDimDb darker (it is old), the spectrum line as it was. ----
    private const int MemSpans = 4;         // the memory covers this many IQ spans, centred on the IQ
    private const double MemDimDb = 8;      // the waterfall's filled-in columns this much darker

    // The row just read into the radio's memory, moved along with its IQ centre (under Lock).
    private static void Remember(Radio d)
    {
        int n = d.Spectrum.Length;
        if (n == 0 || d.SpecSpan <= 0) return;
        double step = d.SpecSpan / (double)n;
        int len = n * MemSpans;
        if (d.MemDb.Length != len || Math.Abs(d.MemStep - step) > 1e-6)
        {
            d.MemDb = new double[len];
            d.MemPow = new double[len];
            Array.Fill(d.MemDb, double.NaN);
            Array.Fill(d.MemPow, double.NaN);
            d.MemStep = step;
            d.MemOrigin = d.SpecCenter - len / 2.0 * step;
        }
        else
        {
            int shift = (int)Math.Round((d.SpecCenter - len / 2.0 * step - d.MemOrigin) / step);
            if (shift != 0)
            {
                ShiftMem(d.MemDb, shift);
                ShiftMem(d.MemPow, shift);
                d.MemOrigin += shift * step;
            }
        }
        int first = (int)Math.Round((d.SpecCenter - d.SpecSpan / 2.0 - d.MemOrigin) / step);
        for (int i = 0; i < n; i++)
        {
            int k = first + i;
            if (k < 0 || k >= len) continue;
            d.MemDb[k] = -150 + d.Spectrum[i] * 150 / 255.0;
            if (i < d.SpecPow.Length) d.MemPow[k] = d.SpecPow[i];
        }
    }

    private static void ShiftMem(double[] a, int shift)
    {
        if (Math.Abs(shift) >= a.Length) { Array.Fill(a, double.NaN); return; }
        if (shift > 0)
        {
            Array.Copy(a, shift, a, 0, a.Length - shift);
            Array.Fill(a, double.NaN, a.Length - shift, shift);
        }
        else
        {
            Array.Copy(a, 0, a, -shift, a.Length + shift);
            Array.Fill(a, double.NaN, 0, -shift);
        }
    }

    /// <summary>A lupa row's columns past its IQ (ColumnsPow: -200 dB) from the radio's memory of those frequencies:
    /// the waterfall's (pow false) MemDimDb darker, the spectrum line's (pow true) as it was.</summary>
    private static void FillGap(double[] cols, Radio d, long rowCenter, long rowSpan, double lo, double hi, bool pow)
    {
        var mem = pow ? d.MemPow : d.MemDb;
        if (mem.Length == 0 || d.MemStep <= 0 || rowSpan <= 0) return;
        int w = cols.Length;
        double left = rowCenter - rowSpan / 2.0 + lo * rowSpan, width = (hi - lo) * rowSpan;
        for (int x = 0; x < w; x++)
        {
            if (cols[x] > -199) continue;
            double f = left + (x + 0.5) / w * width;
            int k = (int)Math.Floor((f - d.MemOrigin) / d.MemStep);
            if (k < 0 || k >= mem.Length || double.IsNaN(mem[k])) continue;
            cols[x] = pow ? 10 * Math.Log10(mem[k] + 1e-20) : mem[k] - MemDimDb;
        }
    }

    /// <summary>The window lo..hi (fractions of the IQ now) as fractions of an older row's own span: by frequency
    /// while the scan stands (the window holds its frequencies, RehomeZoom), as before while it runs (each channel
    /// of the scan in the window's place).</summary>
    private static (double Lo, double Hi) RowWindow(Radio d, long rowCenter, long rowSpan, double lo, double hi)
    {
        if (ScanRuns(d) || rowSpan <= 0 || d.SpecSpan <= 0 || (rowCenter == d.SpecCenter && rowSpan == d.SpecSpan)) return (lo, hi);
        double left = d.SpecCenter - d.SpecSpan / 2.0 + lo * d.SpecSpan, width = (hi - lo) * d.SpecSpan;
        double rlo = (left - (rowCenter - rowSpan / 2.0)) / rowSpan;
        return (rlo, rlo + width / rowSpan);
    }

    /// <summary>As <see cref="Columns(byte[], int, double, double)"/>, from power per bin. Columns past the span (a window
    /// held on its frequencies after the IQ centre moved, RehomeZoom) have no data: dark.</summary>
    private static double[] ColumnsPow(double[] p, int w, double lo, double hi)
    {
        int n = p.Length;
        double first = lo * n, range = (hi - lo) * n;
        var col = new double[w];
        for (int x = 0; x < w; x++)
        {
            double v;
            double c0 = first + x * range / w, c1 = first + (x + 1) * range / w;
            if (c1 <= 0 || c0 >= n) { col[x] = -200; continue; }
            if (range >= w)
            {
                int a = Math.Clamp((int)(first + x * range / w), 0, n - 1);
                int b = Math.Clamp((int)(first + (x + 1) * range / w), a + 1, n);
                v = 0;
                for (int k = a; k < b; k++) v = Math.Max(v, p[k]);
            }
            else
            {
                double at = first + (x + 0.5) * range / w - 0.5;
                int k = Math.Clamp((int)Math.Floor(at), 0, n - 1);
                double t = Math.Clamp(at - k, 0, 1);
                v = p[k] + (p[Math.Min(k + 1, n - 1)] - p[k]) * t;
            }
            col[x] = 10 * Math.Log10(v + 1e-20);
        }
        return col;
    }

    /// <summary>
    /// The filter's width on a row of codes showing lo..hi (fractions) of the spectrum's span: only its
    /// two edges, as the edge code (OxideLook.EdgeArgb) - the inside stays in Oxide's colours (2.12,
    /// user: "nie rozświetlaj, pozostaw tylko 2 kreski szerokości"); 3.12 "wyraźniejsze", then "za
    /// bardzo widoczne, zrób pośrodku": one pixel, a grey between the two.
    /// </summary>
    // Dashed (3.12, user: "linie BW przerywane"): DashRows rows with the edges, as many without, by the row's
    // running number - the dashes go down with the waterfall, a whole picture of it drawn again matches.
    private const int DashRows = 4;
    private static void MarkEdges(byte[] codes, long center, long vfo, long spanHz, int bw, string? mode, double lo, double hi, long seq)
    {
        if (seq / DashRows % 2 != 0) return;
        var (f0, f1) = PassBand(center, vfo, spanHz, bw, mode, codes.Length, lo, hi);
        if (f0 >= 0) codes[f0] = OxideLook.EdgeCode;
        if (f1 >= 0) codes[f1] = OxideLook.EdgeCode;
    }

    // ---------------------------------------------------------------- drawing

    // The buttons of radio n, in canvas pixels.
    private static readonly string[] BtnText = { "START", "STOP", "NEXT", "MUTE", "BUFOR" };
    private static Rectangle Btn(int n, int b) => new(6 + b * 58, n * PanelH + PanelH - 46, 54, 38);

    public static void Draw(Graphics g)
    {
        if (_bufMode) { DrawBuffer(g); return; }
        if (_zoom) { DrawZoom(g); return; }
        g.Clear(Color.FromArgb(14, 16, 20));
        using var fName = new Font("Segoe UI", 14, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fFreq = new Font("Segoe UI", 22, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fSmall = new Font("Segoe UI", 14, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fBtn = new Font("Segoe UI", 13, FontStyle.Bold, GraphicsUnit.Pixel);
        var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        lock (Lock)
        {
            for (int n = 0; n < Radios; n++)
            {
                var d = _r[n];
                int y0 = n * PanelH;
                using var card = new SolidBrush(Color.FromArgb(24, 27, 33));
                g.FillRectangle(card, 2, y0 + 2, Proto.W - 4, PanelH - 4);
                g.DrawString(_radioNames[n], fName, Brushes.Gray, 10, y0 + 6);
                // The state: scanning (green), stopped (red), a transmission, or what the stream says.
                var (st, stColor) = StateLabel(d);
                string stLine = st + (d.Muted ? " · MUTE" : "");
                using (var sb = new SolidBrush(stColor)) g.DrawString(stLine, fName, sb, 110, y0 + 6);
                // Digital voice as Oxide reads it, after the state - up to the waterfall's column (the panel's).
                if (_dsd[n].Length > 0)
                {
                    float sx = 110 + g.MeasureString(stLine + " ", fName).Width;
                    if (LeftW - 6 - sx > 20) DrawFitted(g, _dsd[n], new RectangleF(sx, y0 + 5, LeftW - 6 - sx, 20), 14, 10, DsdColor);
                }
                // The channel's name large (up to two lines), the frequency under it smaller. The name stays above the
                // frequency's row, clipped there (3.12, test: a long name's second line ran into it - "438.93Z5").
                var nameBox = new RectangleF(8, y0 + 26, LeftW - 14, 62);
                g.SetClip(nameBox);
                DrawFitted(g, ChannelName(d), nameBox, 34, 16, Color.FromArgb(235, 238, 242));
                g.ResetClip();
                string freq = d.Hz > 0 ? (d.Hz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture) : "–";
                g.DrawString(freq, fFreq, Brushes.White, 6, y0 + 94);
                float fw = g.MeasureString(freq, fFreq).Width;
                g.DrawString($"{d.Mode} {(d.Bw > 0 ? (d.Bw / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " kHz" : "")}", fSmall, Brushes.Gray, 6 + fw + 2, y0 + 101);
                // Signal: -130..-40 dBm as a bar.
                double sig = Math.Clamp((d.Dbm + 130) / 90.0, 0, 1);
                g.FillRectangle(Brushes.DimGray, 10, y0 + 128, LeftW - 112, 10);
                using (var gb = new SolidBrush(sig > 0.55 ? Color.FromArgb(60, 200, 90) : Color.FromArgb(0, 170, 255)))
                    g.FillRectangle(gb, 10, y0 + 128, (int)((LeftW - 112) * sig), 10);
                // The level in green, ending before the waterfall's column (the panel draws there).
                using (var dbmBrush = new SolidBrush(Color.FromArgb(70, 215, 100)))
                using (var fDbm = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel))
                    g.DrawString($"{d.Dbm} dBm", fDbm, dbmBrush, new RectangleF(LeftW - 98, y0 + 122, 92, 22),
                                 new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center });
                // START green while the scanner runs, STOP red while it stands (3.12, user: "start zielony, stop
                // czerwony"), as Oxide says it; NEXT blue while a finger holds it.
                bool online = d.State is not ("off" or ""), runs = online && ScanRuns(d);
                for (int b = 0; b < BtnText.Length; b++)
                {
                    var r = Btn(n, b);
                    // 12.12 (user: every button, not NEXT alone): whichever button a finger holds is blue.
                    var col = _pressed == (n, b) ? Color.FromArgb(0, 120, 190)
                            : b == 3 && d.Muted ? Color.FromArgb(200, 40, 40)
                            : b == 0 && runs ? Color.FromArgb(30, 150, 70)
                            : b == 1 && online && !runs ? Color.FromArgb(190, 45, 40)
                            : b == 4 ? Color.FromArgb(90, 70, 140)
                            : Color.FromArgb(70, 74, 82);
                    using var bb = new SolidBrush(col);
                    g.FillRectangle(bb, r);
                    g.DrawString(BtnText[b], fBtn, Brushes.White, r, center);
                }
                DrawSpectrum(g, d, n, LeftW, y0 + SpecTop, WaterW, SpecH);
                // The waterfall itself: drawn by the panel from the rows (MSG_WFLINE), here black -
                // or, in portrait, here.
                if (!PanelWaterfall) DrawWaterfall(g, d, LeftW, y0 + WaterTop);
            }
        }
    }

    /// <summary>The lupa: a strip with radio 1's state, channel and frequency over its waterfall (drawn by the panel).</summary>
    private static void DrawZoom(Graphics g) => DrawZoom(g, _zoomRadio, true);

    // live: the panel's own lupa (it sets the touch areas); not: a picture for the diagnostics page.
    private static void DrawZoom(Graphics g, int zr, bool live = false)
    {
        g.Clear(Color.Black);
        using var strip = new SolidBrush(Color.FromArgb(24, 27, 33));
        g.FillRectangle(strip, 0, 0, Proto.W, ZoomTop);
        using var fName = new Font("Segoe UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fChan = new Font("Segoe UI", 18, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fScale = new Font("Segoe UI", 11, FontStyle.Regular, GraphicsUnit.Pixel);
        lock (Lock)
        {
            var d = _r[zr];
            var (st, stColor) = StateLabel(d);
            // The radio, its state and (3.12, user) the signal in green right of it, as on its card. Each in a place
            // of its own as wide as its widest text, the same for both radios (3.12, user: "strzałki niech mają jedną
            // pozycję, niech nie skaczą" - they moved with the width of the state and of the level).
            // The radio without the "SDR " every one starts with: the room goes to the channel.
            static string Short(string n) => n.StartsWith("SDR ", StringComparison.OrdinalIgnoreCase) ? n[4..] : n;
            float tx = 8;
            g.DrawString(Short(_radioNames[zr]), fName, Brushes.Gray, tx, 4);
            tx += Math.Max(g.MeasureString(Short(_radioNames[0]) + " ", fName).Width, g.MeasureString(Short(_radioNames[1]) + " ", fName).Width);
            // The state is a button (3.12, user: "klikając tam chcę rozpoczynać i kończyć skanowanie").
            using (var fState = new Font("Segoe UI", 14, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var sb = new SolidBrush(stColor))
            using (var btn = new SolidBrush(live && _lupaPress == 3 ? Color.FromArgb(0, 120, 190) : Color.FromArgb(44, 48, 56)))
            {
                float sw = new[] { "SKAN", "STOP", "ODBIÓR", "WYŁ." }.Max(t => g.MeasureString(t, fState).Width);
                var box = new RectangleF(tx, 2, sw + 6, 23);
                g.FillRectangle(btn, box);
                g.DrawString(st, fState, sb, box, new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
                if (live) _stateBtn = Rectangle.Round(new RectangleF(box.X - 6, 0, box.Width + 12, 30));
                tx += sw + 12;
            }
            using (var fDbm = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var dbmBrush = new SolidBrush(Color.FromArgb(70, 215, 100)))
            {
                g.DrawString($"{d.Dbm} dBm", fDbm, dbmBrush, tx, 2);
                tx += g.MeasureString("-140 dBm ", fDbm).Width;
            }
            // Without "MHz" (the scale under it says it): with it the frequency got cut ("145.5000…").
            // While the red line is under a finger: the frequency it points at, in gold.
            bool vfoMoving = zr == _zoomRadio && (_vfoGrab || (_vfoSent > 0 && _vfoSentRadio == zr && Environment.TickCount64 - _vfoSentAt < 3000 && d.SpecVfo != _vfoSent));
            long shownHz = vfoMoving ? VfoShownHz(d, zr) : d.Hz;
            string freq = shownHz > 0 ? (shownHz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture) : "–";
            // The scan stopped: arrows either side of the channel step through the scan list's channels (3.12,
            // user: "jak daję stop, to na ekranie solo strzałki zmiany kanałów, najlepiej na belce"). Their places
            // are kept while the scan runs too, so the channel between them never moves either.
            var prev = new Rectangle((int)tx, 1, ChArrowW, 25);
            var next = new Rectangle(BwBox.X - 4 - ChArrowW, 1, ChArrowW, 25);
            float chanX = prev.Right + 6, chanEnd = next.X - 6;
            if (d.State is not ("off" or "") && !ScanRuns(d))
            {
                if (live) { _chPrev = prev; _chNext = next; }
                DrawArrow(g, prev, -1, live && _lupaPress == 1);
                DrawArrow(g, next, +1, live && _lupaPress == 2);
            }
            else if (live) _chPrev = _chNext = Rectangle.Empty;
            // Between the arrows one frequency only (3.12, user): the radio off its channel (tuned by hand) shows
            // the frequency alone, a channel whose name says its frequency the name alone.
            // With a name beside it the frequency keeps its place at the right and the name gives way (a long one
            // used to push the frequency out of the strip).
            string? chan = !_oxide ? "OXIDE WYŁ." : OnChannel(d);
            if (vfoMoving || chan is null || NameHasHz(chan, d.Hz))
                DrawFitted(g, vfoMoving || chan is null ? freq : chan, new RectangleF(chanX, 0, chanEnd - chanX, 24), 18, 12,
                           vfoMoving ? Color.Gold : Color.White);
            else
                using (var fFreq = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel))
                {
                    float fw = g.MeasureString(freq, fFreq).Width, room = chanEnd - fw - 4 - chanX;
                    // Too little room for a name worth reading (a letter or two): the frequency alone.
                    if (room < 40) g.DrawString(freq, fFreq, Brushes.White, chanX, 1);
                    else
                    {
                        g.DrawString(freq, fFreq, Brushes.White, chanEnd - fw, 1);
                        DrawFitted(g, chan, new RectangleF(chanX, 0, room, 24), 17, 12, Color.White);
                    }
                }
            var right = new StringFormat { Alignment = StringAlignment.Far };
            var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            // The filter's width: its value, then its slider (only in the modes it changes).
            var bwRange = BwRange(d.Mode);
            int bwHz = BwShown(d, zr);
            // "BW" in front (3.12, user: "masz dodać BW do tekstu").
            string bwTxt = bwHz > 0 ? $"BW {(bwHz / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)} kHz" : "BW –";
            using (var fBw = new Font("Segoe UI", 14, FontStyle.Bold, GraphicsUnit.Pixel))
                g.DrawString(bwTxt, fBw, bwRange is null ? Brushes.Gray : Brushes.White,
                             new RectangleF(BwBox.X, 4, BwTrackX0 - BwBox.X - 12, 20), right);
            if (bwRange is { } br)
            {
                const int ty = 14;
                double p = Math.Clamp((bwHz - br.Min) / (double)(br.Max - br.Min), 0, 1);
                int kx = (int)Math.Round(BwTrackX0 + p * (BwTrackX1 - BwTrackX0));
                using (var track = new SolidBrush(Color.FromArgb(58, 62, 70))) g.FillRectangle(track, BwTrackX0, ty - 3, BwTrackX1 - BwTrackX0, 6);
                using (var fill = new SolidBrush(Color.FromArgb(0, 120, 190))) g.FillRectangle(fill, BwTrackX0, ty - 3, kx - BwTrackX0, 6);
                using (var knob = new SolidBrush(Color.FromArgb(225, 228, 232))) g.FillRectangle(knob, kx - 7, ty - 10, 14, 20);
            }
            // The zoom, in the strip's corner above the sliders.
            string zoomTxt = _zf[zr] > 1.01 ? $"×{_zf[zr].ToString("0.0", CultureInfo.InvariantCulture)}" : "";
            g.DrawString(zoomTxt, fName, Brushes.Gold, new RectangleF(ZoomW, 28, Proto.W - ZoomW - 6, 18), right);
            // The spectrum (WIDMO / OBA), drawn here; the waterfall is the panel's.
            var sr = SpecZoomRect;
            if (!sr.IsEmpty) DrawZoomSpectrum(g, d, zr, sr);
            // The waterfall's own floor and contrast, and under them the view switch.
            using (var fSl = new Font("Segoe UI", 10, FontStyle.Regular, GraphicsUnit.Pixel))
                DrawLevelBar(g, zr, fSl);
            using (var vb = new SolidBrush(Color.FromArgb(58, 62, 70)))
            using (var lit = new SolidBrush(Color.FromArgb(0, 120, 190)))
            {
                g.FillRectangle(_lupaPress == 6 ? lit : vb, ViewBtn);
                g.FillRectangle(_lupaPress == 7 ? lit : vb, PalBtn);
                g.FillRectangle(_lupaPress == 5 ? lit : vb, OxideBtn);
            }
            using (var fView = new Font("Segoe UI", 11, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fSmall = new Font("Segoe UI", 10, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                g.DrawString(ViewText[_view], fView, Brushes.White, ViewBtn, center);
                g.DrawString("jak Oxide", fView, Brushes.White, OxideBtn, center);
                // The palette: its name under a small heading (Oxide's own when the panel follows it).
                g.DrawString(OxideLook.FollowsOxide ? "PALETA: Oxide" : "PALETA", fSmall, Brushes.Gray, new RectangleF(PalBtn.X, PalBtn.Y + 1, PalBtn.Width, 14),
                             new StringFormat { Alignment = StringAlignment.Center });
                DrawFitted(g, OxideLook.PaletteLabel, new RectangleF(PalBtn.X + 2, PalBtn.Y + 14, PalBtn.Width - 4, 20), 12, 9, Color.White);
            }
            using (var on = new SolidBrush(Color.FromArgb(0, 120, 190)))
            using (var off = new SolidBrush(Color.FromArgb(58, 62, 70)))
            {
                for (int k = 0; k < Radios; k++)
                {
                    var b = RadioBtn(k);
                    g.FillRectangle(k == zr ? on : off, b);
                    g.DrawString(k == 0 ? "2 m" : "70 cm", fName, Brushes.White, b, center);
                }
                g.FillRectangle(_lupaPress == 4 ? on : off, CenterBtn);
                using var fCtr = new Font("Segoe UI", 12, FontStyle.Bold, GraphicsUnit.Pixel);
                g.DrawString("CENTER", fCtr, Brushes.White, CenterBtn, center);
            }
            // The frequency scale along the strip's foot: the zoom window's edges, its middle, the quarters.
            if (d.SpecSpan > 0)
            {
                double lo = _zc[zr] - 0.5 / _zf[zr], span = d.SpecSpan / _zf[zr];
                double left = d.SpecCenter - d.SpecSpan / 2.0 + lo * d.SpecSpan;
                var mid = new StringFormat { Alignment = StringAlignment.Center };
                for (int q = 0; q <= 4; q++)
                {
                    int x = q * (ZoomW - 1) / 4;
                    g.DrawLine(Pens.DimGray, x, ZoomTop - 6, x, ZoomTop - 1);
                    string mhz = ((left + q * span / 4.0) / 1e6).ToString(span < 20_000 ? "0.0000" : "0.000", CultureInfo.InvariantCulture);
                    var fmt = q == 0 ? new StringFormat() : q == 4 ? right : mid;
                    var box = q == 0 ? new RectangleF(2, 28, 120, 16) : q == 4 ? new RectangleF(ZoomW - 122, 28, 120, 16) : new RectangleF(x - 60, 28, 120, 16);
                    g.DrawString(mhz, fScale, Brushes.Gray, box, fmt);
                }
                // Digital voice as Oxide reads it: on the bubbles' line (they start under the BW slider), left.
                if (_dsd[zr].Length > 0)
                    using (var fDsd = new Font("Segoe UI", 13, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var ground = new SolidBrush(Color.FromArgb(24, 27, 33)))
                    {
                        float room = ScanBubble.StripX - 8 - 4;
                        float tw = Math.Min(room, g.MeasureString(_dsd[zr], fDsd).Width + 8);
                        g.FillRectangle(ground, 4, ScanBubble.StripY, tw, ScanBubble.StripH);
                        DrawFitted(g, _dsd[zr], new RectangleF(6, ScanBubble.StripY + 1, tw - 4, ScanBubble.StripH), 13, 10, DsdColor);
                    }
                // Where the radio is tuned (gold and thick while a finger moves it), down the spectrum too.
                // The same column as the panel's mark on its spectrum (VfoMarkCol), as whole pixels: drawn with a pen
                // (anti-aliased, half pixels) the tick above stood beside the line below (3.12, user: "nad widmem nie
                // licuje się z tym co pod").
                int col = VfoMarkCol((VfoShownHz(d, zr) - left) / span * ZoomW);
                bool gold = zr == _zoomRadio && _vfoGrab;
                if (col >= 0 && col < ZoomW)
                {
                    int cx = gold ? Math.Max(0, col - 1) : col, cw = gold ? 3 : 1;
                    using var vb = new SolidBrush(gold ? Color.Gold : Color.OrangeRed);
                    // Whole pixels: the screen is drawn anti-aliased with pixel centres on whole numbers, and there a
                    // rectangle from column 250 covers half of 249..250 and half of 250..251 - the 3 px tick came out
                    // as 249 dim, 250-251 bright, 252 dim, beside the panel's 249..251 (3.12, measured on the panel).
                    var (smooth, offset) = (g.SmoothingMode, g.PixelOffsetMode);
                    g.SmoothingMode = SmoothingMode.None;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.FillRectangle(vb, cx, ZoomTop - 10, cw, 10);
                    if (!sr.IsEmpty) g.FillRectangle(vb, cx, sr.Top, cw, sr.Height);
                    (g.SmoothingMode, g.PixelOffsetMode) = (smooth, offset);
                    if (live) _tickRect = new Rectangle(cx, ZoomTop - 10, cw, 10);
                }
                else if (live) _tickRect = Rectangle.Empty;
                if (live) { _tickCol = col >= 0 && col < ZoomW ? col : -1; _tickGold = gold; _tickRadio = zr; }
            }
            else if (live) { _tickRect = Rectangle.Empty; _tickCol = -1; _tickRadio = zr; }
        }
    }

    /// <summary>
    /// The lupa's spectrum of radio r in sr: its line over the zoom window, the floor at the bottom and the
    /// top colour's level at the top (the levels bar), a line every 10 dB, the filter's edges.
    /// </summary>
    private static void DrawZoomSpectrum(Graphics g, Radio d, int r, Rectangle sr)
    {
        if (PanelSpec && PanelWaterfall && !_selfDraw) { g.FillRectangle(Brushes.Black, sr); return; }   // the panel draws it (MSG_SPECLINE)
        SpectrumBack(g, sr);
        var (fl, rg) = OxideLook.Levels(r);
        double lo = _zc[r] - 0.5 / _zf[r], hi = _zc[r] + 0.5 / _zf[r];
        float Y(double db) => (float)(sr.Bottom - 1 - Math.Clamp((db - fl) / rg, 0, 1) * (sr.Height - 2));
        using (var grid = new Pen(Color.FromArgb(40, 44, 52)))
            for (double db = Math.Ceiling(fl / 10) * 10; db < fl + rg; db += 10)
            {
                float y = Y(db);
                g.DrawLine(grid, sr.Left, y, sr.Right - 1, y);
            }
        var (f0, f1) = PassBand(d.SpecCenter, d.SpecVfo, d.SpecSpan, d.Bw, d.Mode, sr.Width, lo, hi);
        if (f0 >= 0 || f1 >= 0)
            using (var edge = new Pen(Color.FromArgb(OxideLook.EdgeArgb)) { DashPattern = new float[] { 4, 4 } })
            {
                if (f0 >= 0) g.DrawLine(edge, sr.Left + f0, sr.Top, sr.Left + f0, sr.Bottom - 1);
                if (f1 >= 0) g.DrawLine(edge, sr.Left + f1, sr.Top, sr.Left + f1, sr.Bottom - 1);
            }
        if (d.SpecPow.Length < 2 || d.SpecSpan <= 0) return;
        var cols = ColumnsPow(d.SpecPow, sr.Width, lo, hi);
        FillGap(cols, d, d.SpecCenter, d.SpecSpan, lo, hi, true);
        var pts = new PointF[sr.Width];
        for (int x = 0; x < sr.Width; x++) pts[x] = new PointF(sr.Left + x, Y(cols[x]));
        if (OxideLook.SpectrumFill is { } fc)
        {
            var poly = new PointF[sr.Width + 2];
            Array.Copy(pts, poly, sr.Width);
            poly[sr.Width] = new PointF(sr.Right - 1, sr.Bottom - 1);
            poly[sr.Width + 1] = new PointF(sr.Left, sr.Bottom - 1);
            using var fill = new SolidBrush(Color.FromArgb(90, fc));
            g.FillPolygon(fill, poly);
        }
        using (var pen = new Pen(Color.FromArgb(120, 220, 255), 1.4f)) g.DrawLines(pen, pts);
    }

    // ---- spectrum lines the panel draws itself (OPT_WFCODES 4, 3.12, user: "widmo zacina"): as tiles the line
    // was ~500 KB/s at 15 frames, drawn in pieces as datagrams came, and this server drew its whole screen again
    // for every row. Now each line goes as its row per column plus its background (gradient, grid, the filter's
    // edges, the tuned frequency) - about a kilobyte - at most every SpecEveryMs, and the panel moves it itself. ----
    /// <summary>The panel draws the spectrum lines (MSG_SPECLINE).</summary>
    public static volatile bool PanelSpec;
    /// <summary>The panel dashes a spectrum line's mark whose width has bit 7 set (OPT_WFCODES 5): the filter's edges.</summary>
    public static volatile bool PanelDash;
    private static byte EdgeMarkW => (byte)(PanelDash ? 0x81 : 1);
    private const long SpecEveryMs = 40;
    private static readonly bool[] _specDue = new bool[Radios];
    private static readonly long[] _specAt = new long[Radios + 1];

    /// <summary>One spectrum line for the panel: rectangle, row per column, colours, grid rows, upright marks.</summary>
    public sealed record SpecMsg(Rectangle Rect, ushort[] Rows, Color Line, Color Top, Color Bottom, Color Grid,
                                 ushort[] GridRows, (ushort X, Color Col, byte W)[] Marks);

    private static readonly Color LineColor = Color.FromArgb(120, 220, 255), GridColor = Color.FromArgb(40, 44, 52);

    /// <summary>The spectrum rectangle of the card of radio n.</summary>
    private static Rectangle CardSpecRect(int n) => new(LeftW, n * PanelH + SpecTop, WaterW, SpecH);

    /// <summary>The lines due now (a new row came for their radio, and not sooner than SpecEveryMs after the last).</summary>
    public static List<SpecMsg> TakeSpecLines()
    {
        var list = new List<SpecMsg>(2);
        if (!PanelSpec || _bufMode || !PanelWaterfall) return list;
        long now = Environment.TickCount64;
        lock (Lock)
        {
            if (_zoom)
            {
                int r = _zoomRadio;
                var sr = SpecZoomRect;
                if (sr.IsEmpty) return list;
                var d = _r[r];
                // The tuned frequency's mark where the picture just drawn has its tick on the scale (DrawZoom; this is
                // called right after it), not where the finger is a moment later: they moved apart under a finger -
                // the line twice a frame, the tick once (3.12, user: "nad widmem nie licuje się z tym co pod").
                int col;
                bool gold;
                if (_tickRadio == r) { col = _tickCol; gold = _tickGold; }
                else
                {
                    var (left, span) = ZoomHz(d, r);
                    col = span > 0 ? VfoMarkCol((VfoShownHz(d, r) - left) / span * ZoomW) : -1;
                    if (col >= ZoomW) col = -1;
                    gold = _vfoGrab;
                }
                // A mark that moved goes now, whatever the spacing of the rows (else the tick went ahead of it).
                bool markMoved = col != _specMarkCol || gold != _specMarkGold || r != _specMarkRadio;
                if (!markMoved && (!_specDue[r] || now - _specAt[Radios] < SpecEveryMs)) return list;
                _specDue[r] = false;
                _specAt[Radios] = now;
                (_specMarkCol, _specMarkGold, _specMarkRadio) = (col, gold, r);
                double lo = _zc[r] - 0.5 / _zf[r], hi = _zc[r] + 0.5 / _zf[r];
                var (fl, rg) = OxideLook.Levels(r);
                var grid = new List<ushort>();
                for (double db = Math.Ceiling(fl / 10) * 10; db < fl + rg && grid.Count < 16; db += 10)
                    grid.Add((ushort)Math.Round(sr.Height - 1 - (db - fl) / rg * (sr.Height - 1)));
                var marks = new List<(ushort, Color, byte)>();
                var (f0, f1) = PassBand(d.SpecCenter, d.SpecVfo, d.SpecSpan, d.Bw, d.Mode, sr.Width, lo, hi);
                if (f0 >= 0) marks.Add(((ushort)f0, Color.FromArgb(OxideLook.EdgeArgb), EdgeMarkW));
                if (f1 >= 0) marks.Add(((ushort)f1, Color.FromArgb(OxideLook.EdgeArgb), EdgeMarkW));
                if (col >= 0)
                    marks.Add(gold ? ((ushort)Math.Max(0, col - 1), Color.Gold, (byte)3) : ((ushort)col, Color.OrangeRed, (byte)1));
                list.Add(LineFor(d, r, sr, lo, hi, grid.ToArray(), marks.ToArray()));
            }
            else
                for (int n = 0; n < Radios; n++)
                {
                    if (!_specDue[n] || now - _specAt[n] < SpecEveryMs) continue;
                    _specDue[n] = false;
                    _specAt[n] = now;
                    var d = _r[n];
                    var rc = CardSpecRect(n);
                    var marks = new List<(ushort, Color, byte)>();
                    var (f0, f1) = PassBand(d, rc.Width);
                    if (f0 >= 0) marks.Add(((ushort)f0, Color.FromArgb(OxideLook.EdgeArgb), EdgeMarkW));
                    if (f1 >= 0) marks.Add(((ushort)f1, Color.FromArgb(OxideLook.EdgeArgb), EdgeMarkW));
                    if (d.SpecSpan > 0)
                    {
                        double vx = (d.SpecVfo - (d.SpecCenter - d.SpecSpan / 2.0)) / d.SpecSpan * rc.Width;
                        if (vx >= 0 && vx < rc.Width) marks.Add(((ushort)vx, Color.OrangeRed, 1));
                    }
                    list.Add(LineFor(d, n, rc, 0, 1, Array.Empty<ushort>(), marks.ToArray()));
                }
        }
        return list;
    }

    // Radio r's averaged spectrum (SpecPow) over lo..hi of its span in rect's columns, as rows of the rect.
    private static SpecMsg LineFor(Radio d, int r, Rectangle rect, double lo, double hi, ushort[] grid, (ushort, Color, byte)[] marks)
    {
        var rows = new ushort[rect.Width];
        if (d.SpecPow.Length < 2) Array.Fill(rows, (ushort)0xFFFF);
        else
        {
            var (fl, rg) = OxideLook.Levels(r);
            var cols = ColumnsPow(d.SpecPow, rect.Width, lo, hi);
            FillGap(cols, d, d.SpecCenter, d.SpecSpan, lo, hi, true);
            for (int x = 0; x < rect.Width; x++)
                rows[x] = (ushort)Math.Round((1 - Math.Clamp((cols[x] - fl) / rg, 0, 1)) * (rect.Height - 1));
        }
        var (top, bottom) = OxideLook.SpectrumGradient ?? (Color.Black, Color.Black);
        return new SpecMsg(rect, rows, LineColor, top, bottom, GridColor, grid, marks);
    }

    /// <summary>A spectrum's background as Oxide paints it: its gradient (config.toml), or black.</summary>
    private static void SpectrumBack(Graphics g, Rectangle rc)
    {
        if (OxideLook.SpectrumGradient is { } gr)
        {
            // One pixel larger each way: GDI+ wraps a gradient's last colour onto its first row.
            using var br = new LinearGradientBrush(new Rectangle(rc.X, rc.Y - 1, rc.Width, rc.Height + 2), gr.Top, gr.Bottom, LinearGradientMode.Vertical);
            g.FillRectangle(br, rc);
        }
        else g.FillRectangle(Brushes.Black, rc);
    }

    /// <summary>Text in a box, as large as fits between max and min px (two lines allowed), cut with … if even min does not.</summary>
    internal static void DrawFitted(Graphics g, string text, RectangleF box, int maxPx, int minPx, Color color)
    {
        var fmt = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, LineAlignment = StringAlignment.Near, FormatFlags = StringFormatFlags.LineLimit };
        using var brush = new SolidBrush(color);
        for (int px = maxPx; px >= minPx; px -= 2)
        {
            using var f = new Font("Segoe UI", px, FontStyle.Bold, GraphicsUnit.Pixel);
            var size = g.MeasureString(text, f, (int)box.Width, fmt);
            if (size.Height <= box.Height + 1 || px - 2 < minPx)
            {
                g.DrawString(text, f, brush, box, fmt);
                return;
            }
        }
    }

    private static void DrawSpectrum(Graphics g, Radio d, int r, int x, int y, int w, int h)
    {
        if (PanelSpec && PanelWaterfall && !_selfDraw) { g.FillRectangle(Brushes.Black, x, y, w, h); return; }   // the panel draws it
        SpectrumBack(g, new Rectangle(x, y, w, h));
        // The filter's width, as on the waterfall under it: two thin edges, nothing lit between
        // (3.12: brighter than the dim grey of 2.12, not as bright as the white tried first).
        var (f0, f1) = PassBand(d, w);
        if (f0 >= 0 || f1 >= 0)
        {
            using var edge = new Pen(Color.FromArgb(OxideLook.EdgeArgb)) { DashPattern = new float[] { 4, 4 } };   // dashed (3.12)
            if (f0 >= 0) g.DrawLine(edge, x + f0, y, x + f0, y + h - 1);
            if (f1 >= 0) g.DrawLine(edge, x + f1, y, x + f1, y + h - 1);
        }
        // The line over the radio's floor..top like Oxide's (3.12; it was the feed's fixed -150..0 dB, flat).
        if (d.SpecPow.Length < 2) return;
        var (fl, rg) = OxideLook.Levels(r);
        var cols = ColumnsPow(d.SpecPow, w, 0, 1);
        var pts = new PointF[w];
        for (int i = 0; i < w; i++) pts[i] = new PointF(x + i, y + h - 1 - (float)(Math.Clamp((cols[i] - fl) / rg, 0, 1) * (h - 2)));
        using var pen = new Pen(Color.FromArgb(120, 220, 255), 1.4f);
        g.DrawLines(pen, pts);
        // Where the radio is tuned.
        if (d.SpecSpan > 0)
        {
            float vx = x + (float)((d.SpecVfo - (d.SpecCenter - d.SpecSpan / 2.0)) / d.SpecSpan * w);
            if (vx >= x && vx < x + w) g.DrawLine(Pens.OrangeRed, vx, y, vx, y + h);
        }
    }

    private static void DrawWaterfall(Graphics g, Radio d, int x, int y)
    {
        using var bmp = new Bitmap(WaterW, WaterH, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, WaterW, WaterH), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int r = 0; r < WaterH; r++)
                Marshal.Copy(d.Water, ((d.WaterTop + r) % WaterH) * WaterW, data.Scan0 + r * data.Stride, WaterW);
        }
        finally { bmp.UnlockBits(data); }
        g.DrawImageUnscaled(bmp, x, y);
    }

    // The card button under a finger now (NEXT is lit only while held); the lupa's CENTER likewise (3.12, user:
    // "naciśnięcie ma być niebieskie, jak w NEXT").
    private static (int N, int B) _pressed = (-1, -1);
    // The lupa's button under a finger: 1 the previous channel, 2 the next, 3 the state, 4 CENTER, 5 "jak Oxide",
    // 6 the view (OBA / WODOSPAD / WIDMO), 7 the palette (0: none) - lit blue while held, as NEXT (3.12, user).
    private static volatile int _lupaPress;

    /// <summary>A finger down on the scanner screen: which button it holds, for the lit NEXT / CENTER.</summary>
    public static void PressDown(int x, int y)
    {
        if (_bufMode) return;
        if (_zoom)
        {
            int k = CenterBtn.Contains(x, y) ? 4 : _stateBtn.Contains(x, y) ? 3 : _chNext.Contains(x, y) ? 2 : _chPrev.Contains(x, y) ? 1
                  : OxideBtn.Contains(x, y) ? 5 : ViewBtn.Contains(x, y) ? 6 : PalBtn.Contains(x, y) ? 7 : 0;
            if (k != 0) { _lupaPress = k; _version++; }
            return;
        }
        for (int n = 0; n < Radios; n++)
            for (int b = 0; b < BtnText.Length; b++)
                if (Btn(n, b).Contains(x, y)) { _pressed = (n, b); _version++; return; }
    }

    /// <summary>
    /// No finger is down any more, whatever the last one left behind (a new session, another screen; 3.12, review: a lift
    /// lost with a dropped link left the red line held - the scan then stopped by itself, the line gold - or "two fingers
    /// zooming" on for good, the lupa's waterfall black and still).
    /// </summary>
    public static void ResetTouch()
    {
        _vfoHold = _vfoGrab = false;
        if (_gActive) { _gActive = false; if (_zoom) Restart(); }
        _bwDrag = -1; _bwPosted = -1;
        _lupaPress = 0;
        _pressed = (-1, -1);
        _version++;
    }

    /// <summary>The finger lifted.</summary>
    public static void PressUp()
    {
        if (_lupaPress != 0) { _lupaPress = 0; _version++; }
        if (_pressed.N < 0) return;
        _pressed = (-1, -1);
        _version++;
    }

    /// <summary>A tap on the scanner screen: a button of one of the radios, or the buffer page's.</summary>
    public static void Tap(int x, int y)
    {
        if (_bufMode) { BufferTap(x, y); return; }
        if (_zoom)
        {
            // The lupa: its 2 m / 70 cm switch, its view and state buttons take a tap; the magnifier goes back,
            // and so does a double tap on its waterfall or spectrum (3.12, user: "2x tap na ekran solo ma też
            // wracać na ekran podstawowy") - only there, so two quick taps on a button stay two presses.
            for (int k = 0; k < Radios; k++)
                if (RadioBtn(k).Contains(x, y) && k != _zoomRadio) { OpenZoom(k); return; }
            if (ViewBtn.Contains(x, y)) CycleView();
            else if (CenterBtn.Contains(x, y)) CenterZoom();
            else if (OxideBtn.Contains(x, y)) LevelsFromOxide();
            else if (PalBtn.Contains(x, y)) NextPalette();
            else if (_stateBtn.Contains(x, y)) ToggleScan();
            else if (_chPrev.Contains(x, y)) StepChannel(-1);
            else if (_chNext.Contains(x, y)) StepChannel(+1);
            else if (x < ZoomW && y >= ZoomTop - 20)
            {
                long now = Environment.TickCount64;
                if (_lastTapRadio == LupaTap && now - _lastTapAt < 500) { _lastTapAt = 0; _lastTapRadio = -1; ZoomOff(); }
                else { _lastTapAt = now; _lastTapRadio = LupaTap; }
            }
            return;
        }
        // A double tap on a radio's spectrum or waterfall opens the lupa on that radio.
        for (int n = 0; n < Radios; n++)
        {
            if (!new Rectangle(LeftW, n * PanelH + SpecTop, Proto.W - LeftW, PanelH - SpecTop).Contains(x, y)) continue;
            long now = Environment.TickCount64;
            if (_lastTapRadio == n && now - _lastTapAt < 500) { _lastTapAt = 0; OpenZoom(n); }
            else { _lastTapAt = now; _lastTapRadio = n; }
            return;
        }
        for (int n = 0; n < Radios; n++)
            for (int b = 0; b < BtnText.Length; b++)
            {
                if (!Btn(n, b).Contains(x, y)) continue;
                if (b == 4) { OpenBuffer(n); return; }
                // NEXT (3.12, user): the scan running - the next channel and it scans on (Oxide's NEXT); stopped - the
                // next channel of the scan list and it stays stopped (Oxide's NEXT started a stopped scan). The scanner
                // page asks Oxide which it is at the press.
                if (b == 2) Console.WriteLine($"\n  [skaner] {_radioNames[n]}: NEXT (karta)");
                Post(b switch
                {
                    0 => $"/api/skan/{n}/start",
                    1 => $"/api/skan/{n}/stop",
                    2 => $"/api/skan/{n}/kolejny",
                    _ => $"/api/wycisz/{n}",
                });
                return;
            }
    }

    // ---------------------------------------------------------------- the buffer page

    private static volatile bool _bufMode;
    private static volatile int _buf;                     // 0 = the 2 m receiver's buffer, 1 = the 70 cm one's
    private static BufStatus? _bst;
    private static CancellationTokenSource? _listen;      // the sound being listened to (and played here)
    private static int _listenBuf = -1;
    private static long _modeAt;

    private sealed record BufMark(double S, double E, double Hz, string N);
    private sealed record BufStatus(bool Ok, long Oldest, double At, double Behind, double Total, bool Paused, double Hz, List<BufMark> Marks);

    /// <summary>True while the buffer page is on show instead of the radios.</summary>
    public static bool BufferMode => _bufMode;

    /// <summary>What stays dark in the panel's light mode: each radio's spectrum and waterfall (none on the buffer page).</summary>
    public static Rectangle[] DarkAreas => _bufMode ? Array.Empty<Rectangle>() : _zoom ? new[] { ZoomRect, SpecZoomRect, ExactAreas.FirstOrDefault() }.Where(z => !z.IsEmpty).ToArray() :
        Enumerable.Range(0, Radios).Select(n => new Rectangle(LeftW, n * PanelH + SpecTop, Proto.W - LeftW, PanelH - SpecTop)).ToArray();
    /// <summary>When the page last changed between the radios and the buffer (TickCount64).</summary>
    public static long ModeChangedAt => Interlocked.Read(ref _modeAt);

    private static void OpenBuffer(int b)
    {
        _buf = b;
        _bufMode = true;
        lock (Lock) _bst = null;
        _bufScroll = 0;
        _bufFramed = double.NaN;
        Interlocked.Exchange(ref _modeAt, Environment.TickCount64);
        _version++;
    }

    private static void CloseBuffer()
    {
        _bufMode = false;
        StopListening();
        Interlocked.Exchange(ref _modeAt, Environment.TickCount64);
        _version++;
    }

    // Status once a second while the page is on show; the sound stops 5 s after the screen goes.
    private static void BufferLoop()
    {
        while (true)
        {
            Thread.Sleep(1000);
            if (_listen is not null && (!_bufMode || !Shown())) StopListening();
            if (!_bufMode || !Shown()) continue;
            int b = _buf;
            try
            {
                using var doc = JsonDocument.Parse(Quick.GetStringAsync($"{Web}/api/bufor/stan?b={b}").Result);
                var r = doc.RootElement;
                BufStatus st;
                if (!(r.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True))
                    st = new BufStatus(false, 0, 0, 0, 0, true, 0, ReadMarks(b));   // the player is off: the list from Oxide's file
                else
                {
                    // Every transmission still in the buffer, from Oxide's own list (the state gives
                    // only its last 80; 27.11, user: the whole list, scrolled); the state's if that fails.
                    long oldest = r.GetProperty("oldest").GetInt64();
                    var marks = ReadMarks(b).Where(m => m.E >= oldest).ToList();
                    if (marks.Count == 0 && r.TryGetProperty("marks", out var ms))
                        foreach (var m in ms.EnumerateArray())
                            marks.Add(new BufMark(m.GetProperty("s").GetDouble(), m.GetProperty("e").GetDouble(),
                                                  m.GetProperty("hz").GetDouble(), m.GetProperty("n").GetString() ?? ""));
                    st = new BufStatus(true, oldest, r.GetProperty("at").GetDouble(),
                                       r.GetProperty("behind").GetDouble(), r.GetProperty("total").GetDouble(),
                                       r.GetProperty("paused").ValueKind == JsonValueKind.True, r.GetProperty("hz").GetDouble(), marks);
                }
                if (b == _buf) { lock (Lock) _bst = st; _version++; }
                // A command given while the player was still being switched on: now it can be done.
                if (st.Ok && _pendingCmd is { } pend && pend.B == b)
                {
                    _pendingCmd = null;
                    Post($"/api/bufor/{b}/{pend.What}");
                }
            }
            catch (Exception e) when (e is HttpRequestException or AggregateException or JsonException or KeyNotFoundException
                                          or InvalidOperationException or TaskCanceledException or FormatException) { }
        }
    }

    // The buffer's sound: while it is listened to, the scanner's server keeps the playback going
    // (and Oxide's own speakers for it muted), so it is played here, on the PC's output.
    private static void StartListening(int b)
    {
        if (_listen is not null && _listenBuf == b) return;
        StopListening();
        // The panel has no loudspeaker: the sound goes to the card Oxide plays on, and only there
        // (this PC has cards in the radios' transmit paths). No such card, no listening.
        string? card = OxideOutput();
        int device = PcmPlayer.FindDevice(card);
        if (device < 0)
        {
            Console.WriteLine($"\n  [bufor] nie ma karty, na ktorej gra Oxide ('{card}') - bez dzwieku, nie slucham");
            return;
        }
        var cts = new CancellationTokenSource();
        _listen = cts;
        _listenBuf = b;
        Console.WriteLine($"\n  [bufor] {(b == 0 ? "2 m" : "70 cm")}: sluchanie z panelu, dzwiek na '{card}'");
        new Thread(() =>
        {
            try
            {
                using var player = new PcmPlayer(16000, device);
                using var resp = Http.GetAsync($"{Web}/api/bufor/dzwiek?b={b}", HttpCompletionOption.ResponseHeadersRead, cts.Token).Result;
                using var s = resp.Content.ReadAsStream();
                // A paused playback may send nothing: the read is ended by closing the stream.
                using var reg = cts.Token.Register(() => { try { s.Dispose(); } catch (Exception) { } });
                var buf = new byte[8192];
                int odd = -1;
                while (!cts.IsCancellationRequested)
                {
                    int n = s.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    // Whole samples only.
                    int start = 0;
                    if (odd >= 0) { player.Write(new[] { (byte)odd, buf[0] }); start = 1; odd = -1; }
                    int whole = (n - start) & ~1;
                    player.Write(buf.AsSpan(start, whole));
                    if (start + whole < n) odd = buf[n - 1];
                }
            }
            catch (Exception e) when (e is HttpRequestException or IOException or AggregateException or TaskCanceledException or ObjectDisposedException or OperationCanceledException) { }
        }) { IsBackground = true, Name = "scanner-buffer-sound" }.Start();
    }

    // Oxide's own sound output (config.toml audio_output), read as the scanner's server reads it.
    internal static string? OxideOutput()
    {
        try
        {
            string toml = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "sdroxide", "sdroxide", "config", "config.toml");
            var m = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(toml), @"(?m)^\s*audio_output\s*=\s*""([^""]*)""");
            return m.Success ? m.Groups[1].Value : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void StopListening()
    {
        var c = _listen;
        if (c is null) return;
        _listen = null;
        _listenBuf = -1;
        try { c.Cancel(); } catch (ObjectDisposedException) { }
        Console.WriteLine("\n  [bufor] sluchanie z panelu zakonczone");
        _version++;
    }

    private static void BufCmd(string what)
    {
        int b = _buf;
        StartListening(b);
        BufStatus? st;
        lock (Lock) st = _bst;
        // The player comes on with the listening, a moment later: the command waits for it.
        if (st is not { Ok: true }) _pendingCmd = (b, what);
        else Post($"/api/bufor/{b}/{what}");
    }

    private static (int B, string What)? _pendingCmd;

    // The buffer's transmissions straight from Oxide's own list (read only), for while its player is
    // off: the scanner's server lists them only from a running player. The file's last 64 KB.
    private static List<BufMark> ReadMarks(int b)
    {
        var marks = new List<BufMark>();
        try
        {
            string cfg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "sdroxide", "sdroxide", "config");
            string file = b == 0 ? Path.Combine(cfg, "timeshift.json") : Path.Combine(cfg, $"radio-{b}", "timeshift.json");
            using var j = JsonDocument.Parse(File.ReadAllText(file));
            string? dir = j.RootElement.TryGetProperty("dir", out var d) ? d.GetString() : null;
            bool hideData = j.RootElement.TryGetProperty("hide_voiceless", out var hv) && hv.ValueKind == JsonValueKind.True;
            bool hideQuiet = j.RootElement.TryGetProperty("hide_quiet", out var hq) && hq.ValueKind == JsonValueKind.True;
            if (string.IsNullOrEmpty(dir)) return marks;
            using var f = new FileStream(Path.Combine(dir, $"radio{b}", "transmissions.tsv"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long from = Math.Max(0, f.Length - 65536);
            f.Seek(from, SeekOrigin.Begin);
            using var rd = new StreamReader(f, System.Text.Encoding.UTF8);
            if (from > 0) rd.ReadLine();   // a cut line
            for (string? line = rd.ReadLine(); line is not null; line = rd.ReadLine())
            {
                var p = line.Split('\t', 5);
                string kind = p.Length > 4 ? p[4].Trim() : "";
                if ((hideData && kind == "data") || (hideQuiet && kind == "quiet")) continue;
                if (p.Length >= 3 && long.TryParse(p[0], CultureInfo.InvariantCulture, out long s) && long.TryParse(p[1], CultureInfo.InvariantCulture, out long e)
                    && double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double hz))
                    marks.Add(new BufMark(s / 1000.0, e / 1000.0, hz, p.Length > 3 ? p[3].Trim() : ""));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        return marks;
    }

    // The page's parts, in canvas pixels.
    private static readonly Rectangle TabA = new(8, 6, 96, 38), TabB = new(110, 6, 110, 38), BackBtn = new(Proto.W - 168, 6, 160, 38);
    private static readonly Rectangle Timeline = new(8, 90, Proto.W - 16, 36);
    // The list of transmissions (27.11, user: all of them, scrolled with a finger or the bar on
    // the right, names in their colours as on the www page).
    private const int ListTop = 132, ListRowH = 30, ListBottom = Proto.H - 66;
    private const int ListBarX = Proto.W - 12, ListBarW = 6;
    private static readonly string[] CtlText = { "⏮ POPRZ.", "−10 s", "▶ GRAJ", "+10 s", "NAST. ⏭", "NA ŻYWO" };
    private static Rectangle Ctl(int i) => new(8 + i * 131, Proto.H - 60, 125, 52);

    private static int _bufScroll;          // px the list is scrolled
    private static double _bufFramed = double.NaN;   // the framed (playing) transmission's start, to bring it into view when it changes

    /// <summary>The newest transmissions first (the list's order).</summary>
    private static List<BufMark> ListMarks(BufStatus st) => st.Marks.AsEnumerable().Reverse().ToList();
    private static int ListH(int count) => count * ListRowH;
    private static int ListMaxScroll(int count) => Math.Max(0, ListH(count) - (ListBottom - ListTop));

    /// <summary>The buffer's list scrolls (more transmissions than fit).</summary>
    public static bool BufListScrolls
    {
        get
        {
            BufStatus? st;
            lock (Lock) st = _bst;
            return _bufMode && st is not null && ListMaxScroll(st.Marks.Count) > 0;
        }
    }
    /// <summary>How far the list is scrolled (px).</summary>
    public static int BufScroll
    {
        get => _bufScroll;
        set
        {
            BufStatus? st;
            lock (Lock) st = _bst;
            int v = Math.Clamp(value, 0, st is null ? 0 : ListMaxScroll(st.Marks.Count));
            if (v != _bufScroll) { _bufScroll = v; _version++; }
        }
    }
    /// <summary>The list's height against what shows of it (a finger on the bar moves it this much faster).</summary>
    public static double BufScrollRatio
    {
        get
        {
            BufStatus? st;
            lock (Lock) st = _bst;
            return st is null ? 1 : Math.Max(1, ListH(st.Marks.Count) / (double)(ListBottom - ListTop));
        }
    }
    /// <summary>A point in the list (where a finger may scroll it), or on its bar.</summary>
    public static bool InBufList(int x, int y) => _bufMode && y >= ListTop && y < ListBottom;
    public static bool OnBufScrollBar(int x, int y) => InBufList(x, y) && x >= ListBarX - 16 && BufListScrolls;

    /// <summary>A transmission's colour, as on the scanner's www page: the hue from its channel's name.</summary>
    private static Color MarkColor(string n)
    {
        int h = 0;
        foreach (char c in n.Length > 0 ? n : "?") h = (h * 31 + c) % 360;
        return Hsl(h, 0.85, 0.55);
    }

    private static Color Hsl(double h, double s, double l)
    {
        double c = (1 - Math.Abs(2 * l - 1)) * s, hp = h / 60.0, x = c * (1 - Math.Abs(hp % 2 - 1)), m = l - c / 2;
        (double r, double g, double b) = hp switch
        {
            < 1 => (c, x, 0.0), < 2 => (x, c, 0.0), < 3 => (0.0, c, x),
            < 4 => (0.0, x, c), < 5 => (x, 0.0, c), _ => (c, 0.0, x),
        };
        return Color.FromArgb((int)Math.Round((r + m) * 255), (int)Math.Round((g + m) * 255), (int)Math.Round((b + m) * 255));
    }

    private static string Clock(double unix) =>
        DateTimeOffset.FromUnixTimeMilliseconds((long)(unix * 1000)).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private static void DrawBuffer(Graphics g)
    {
        g.Clear(Color.FromArgb(14, 16, 20));
        using var fTab = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fBig = new Font("Segoe UI", 26, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fMid = new Font("Segoe UI", 17, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fRow = new Font("Segoe UI", 17, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fRowB = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fCtl = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel);
        var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using var on = new SolidBrush(Color.FromArgb(0, 120, 190));
        using var off = new SolidBrush(Color.FromArgb(58, 62, 70));
        int b = _buf;
        g.FillRectangle(b == 0 ? on : off, TabA);
        g.DrawString("2 m", fTab, Brushes.White, TabA, center);
        g.FillRectangle(b == 1 ? on : off, TabB);
        g.DrawString("70 cm", fTab, Brushes.White, TabB, center);
        g.DrawString("BUFOR I/Q", fTab, Brushes.Gray, 236, 15);
        using (var back = new SolidBrush(Color.FromArgb(90, 70, 140))) g.FillRectangle(back, BackBtn);
        g.DrawString("↩ SKANER", fTab, Brushes.White, BackBtn, center);

        BufStatus? st;
        lock (Lock) st = _bst;
        bool listening = _listen is not null && _listenBuf == b;
        if (st is null || !st.Ok)
        {
            g.DrawString(st is null ? "Czytam bufor…" : "Odtwarzacz bufora wyłączony", fBig, Brushes.White, 8, 52);
            g.DrawString("Dotknij transmisji albo ▶ GRAJ - włączy się, dźwięk z głośników komputera.", fMid, Brushes.Gray, 10, 98);
        }
        else
        {
            string pos = st.Behind < 2 ? "NA ŻYWO" : $"−{(int)st.Behind / 60}:{(int)st.Behind % 60:00}";
            using (var pb = new SolidBrush(st.Behind < 2 ? Color.FromArgb(230, 60, 50) : Color.White)) g.DrawString(pos, fBig, pb, 8, 52);
            string line = $"{Clock(st.At)}   {(st.Hz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture)} MHz   {(st.Paused ? "PAUZA" : "GRA")}"
                        + (listening ? "   · dźwięk na PC" : "");
            g.DrawString(line, fMid, Brushes.Gray, 190, 60);
            // The buffer from the oldest second to now, as on the www page: ticks every hour / 10 min
            // / minute, each transmission in its colour (its name inside when there is room), where
            // it plays as a white line.
            using (var tl = new SolidBrush(Color.FromArgb(17, 17, 17))) g.FillRectangle(tl, Timeline);
            if (st.Total > 1)
            {
                double w0 = st.Oldest, w1 = st.Oldest + st.Total, total = st.Total;
                float X(double t) => Timeline.X + (float)((t - w0) / total * Timeline.Width);
                int step = new[] { 60, 600, 3600, 6 * 3600 }.FirstOrDefault(k => total / k <= 12, 6 * 3600);
                using (var tickB = new SolidBrush(Color.FromArgb(51, 51, 51)))
                    for (double t = Math.Ceiling(w0 / step) * step; t < w1; t += step)
                        g.FillRectangle(tickB, (float)Math.Round(X(t)), Timeline.Y, 1, Timeline.Height);
                using var fSeg = new Font("Segoe UI", 11, FontStyle.Bold, GraphicsUnit.Pixel);
                var segFmt = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter, LineAlignment = StringAlignment.Center };
                foreach (var m in st.Marks)
                {
                    float a = X(m.S), e = Math.Max(a + 2, X(m.E));
                    if (e < Timeline.X || a > Timeline.Right) continue;
                    a = Math.Max(Timeline.X, a);
                    e = Math.Min(Timeline.Right, e);
                    using (var seg = new SolidBrush(MarkColor(m.N))) g.FillRectangle(seg, a, Timeline.Y + 6, e - a, Timeline.Height - 10);
                    if (e - a > 60 && m.N.Length > 0)
                        g.DrawString(m.N, fSeg, Brushes.Black, new RectangleF(a + 3, Timeline.Y + 6, e - a - 6, Timeline.Height - 10), segFmt);
                }
                float px = X(st.At);
                g.FillRectangle(Brushes.White, Math.Clamp(px - 1, Timeline.X, Timeline.Right - 3), Timeline.Y, 3, Timeline.Height);
            }
        }
        if (st is not null)
        {
            // Every transmission, the newest first, scrolled; the one playing (between them the
            // nearest) framed, and brought into view when the frame moves on to another.
            var rows = ListMarks(st);
            double framed = double.NaN;
            if (st.Ok)
            {
                double best = double.MaxValue;
                foreach (var m in rows)
                {
                    double o = st.At < m.S ? m.S - st.At : st.At > m.E ? st.At - m.E : 0;
                    if (o < best) { best = o; framed = m.S; }
                }
            }
            int viewH = ListBottom - ListTop, maxScroll = ListMaxScroll(rows.Count);
            if (!double.IsNaN(framed) && !framed.Equals(_bufFramed))
            {
                _bufFramed = framed;
                int top = rows.FindIndex(m => m.S.Equals(framed)) * ListRowH;
                if (top < _bufScroll || top + ListRowH > _bufScroll + viewH)
                    _bufScroll = top - viewH / 2 + ListRowH / 2;
            }
            _bufScroll = Math.Clamp(_bufScroll, 0, maxScroll);
            int right = maxScroll > 0 ? ListBarX - 6 : Proto.W - 8;
            var nameFmt = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };
            using var amber = new Pen(Color.FromArgb(255, 183, 77), 2);
            g.SetClip(new Rectangle(0, ListTop, Proto.W, viewH));
            for (int i = _bufScroll / ListRowH; i < rows.Count; i++)
            {
                int y = ListTop + i * ListRowH - _bufScroll;
                if (y >= ListBottom) break;
                var m = rows[i];
                bool isFramed = m.S.Equals(framed);
                using (var rb = new SolidBrush(isFramed ? Color.FromArgb(42, 35, 22) : i % 2 == 0 ? Color.FromArgb(24, 27, 33) : Color.FromArgb(30, 33, 40)))
                    g.FillRectangle(rb, 8, y, right - 8, ListRowH - 2);
                if (isFramed) g.DrawRectangle(amber, 9, y + 1, right - 10, ListRowH - 4);
                g.DrawString(Clock(m.S), fRowB, Brushes.White, 14, y + 3);
                int dur = Math.Max(1, (int)Math.Round(m.E - m.S));
                g.DrawString(dur < 60 ? $"{dur} s" : $"{dur / 60}:{dur % 60:00}", fRow, Brushes.Gray, 104, y + 3);
                using (var nb = new SolidBrush(MarkColor(m.N)))
                    g.DrawString(m.N.Length > 0 ? m.N : "?", fRowB, nb, new RectangleF(170, y + 3, 360, ListRowH - 4), nameFmt);
                g.DrawString((m.Hz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture) + " MHz", fRow, Brushes.Gray, 540, y + 3);
            }
            g.ResetClip();
            // The bar on the right: what shows of the list.
            if (maxScroll > 0)
            {
                using var track = new SolidBrush(Color.FromArgb(40, 44, 52));
                using var thumb = new SolidBrush(Color.FromArgb(150, 156, 166));
                g.FillRectangle(track, ListBarX, ListTop, ListBarW, viewH);
                int th = Math.Max(24, (int)(viewH * (double)viewH / ListH(rows.Count)));
                g.FillRectangle(thumb, ListBarX, ListTop + (int)Math.Round((viewH - th) * (_bufScroll / (double)maxScroll)), ListBarW, th);
            }
            if (rows.Count == 0) g.DrawString("Brak transmisji w buforze.", fMid, Brushes.Gray, 14, ListTop + 4);
        }
        for (int i = 0; i < CtlText.Length; i++)
        {
            var r = Ctl(i);
            bool lit = i == 2 && st is { Ok: true, Paused: false } && listening;
            using var bb = new SolidBrush(lit ? Color.FromArgb(0, 120, 190) : i == 5 ? Color.FromArgb(150, 45, 40) : Color.FromArgb(70, 74, 82));
            g.FillRectangle(bb, r);
            string t = i == 2 ? (st is { Ok: true, Paused: false } && listening ? "❚❚ PAUZA" : "▶ GRAJ") : CtlText[i];
            g.DrawString(t, fCtl, Brushes.White, r, center);
        }
    }

    private static void BufferTap(int x, int y)
    {
        if (TabA.Contains(x, y) || TabB.Contains(x, y))
        {
            int b = TabA.Contains(x, y) ? 0 : 1;
            if (b != _buf)
            {
                StopListening();
                _buf = b;
                lock (Lock) _bst = null;
                _bufScroll = 0;
                _bufFramed = double.NaN;
                _version++;
            }
            return;
        }
        if (BackBtn.Contains(x, y)) { CloseBuffer(); return; }
        BufStatus? st;
        lock (Lock) st = _bst;
        for (int i = 0; i < CtlText.Length; i++)
        {
            if (!Ctl(i).Contains(x, y)) continue;
            bool listening = _listen is not null && _listenBuf == _buf;
            switch (i)
            {
                case 0: BufCmd("prev"); break;
                case 1: BufCmd("back"); break;
                case 2:
                    if (st is { Ok: true, Paused: false } && listening) Post($"/api/bufor/{_buf}/pause");
                    else BufCmd("play");
                    break;
                case 3: BufCmd("fwd"); break;
                case 4: BufCmd("next"); break;
                case 5: BufCmd("live"); break;
            }
            _version++;
            return;
        }
        if (st is null) return;
        if (st.Ok && Timeline.Contains(x, y) && st.Total > 1)
        {
            double unix = st.Oldest + (x - Timeline.X) / (double)Timeline.Width * st.Total;
            BufCmd("seek/" + unix.ToString("0.0", CultureInfo.InvariantCulture));
            return;
        }
        // A row (scrolled), not the bar beside the list.
        if (y < ListTop || y >= ListBottom || (BufListScrolls && x >= ListBarX - 16)) return;
        var rows = ListMarks(st);
        int k = (y - ListTop + _bufScroll) / ListRowH;
        if (k >= 0 && k < rows.Count)
            BufCmd("seek/" + rows[k].S.ToString("0.0", CultureInfo.InvariantCulture));
    }
}
