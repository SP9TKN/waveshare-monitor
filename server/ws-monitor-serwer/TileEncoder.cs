using System.Buffers.Binary;
using System.Numerics;

namespace CydMonitor;

/// <summary>
/// Turns the difference between two frames into strips on the wire.
///
/// This class is the reason the 30 fps target is reachable. A raw 320x240
/// RGB565 frame is 153.6 KB; at 30 fps that is 37 Mbit/s, which an ESP32's WiFi
/// will not sustain. Two reductions bring it inside the link's budget:
///
///  * Only changed 16x16 tiles are sent, coalesced along each tile row into
///    strips so a wide change costs one address-window setup on the panel
///    instead of twenty. On an idle desktop this alone takes a frame to nearly
///    nothing.
///  * Each strip is encoded in whichever of five schemes comes out smallest.
///    This matters precisely in the worst case the first reduction doesn't
///    help with — a full repaint. Desktop pixels are overwhelmingly flat
///    colour: window chrome is one or two colours per tile, text is two, and
///    both collapse to a bitmask over a tiny palette. A full-screen repaint
///    that would be 153.6 KB raw typically leaves here at 25-40 KB, which is
///    what keeps a worst-case frame inside 30 ms rather than 130.
///
/// Photographic content (a full-screen photo, a video) has no such structure
/// and would fall through to ENC_RAW — measured at ~420 KB/s of link against
/// 153.6 KB per full screen, under three screens a second. Those strips go
/// out as JPEG instead (see <see cref="Jpeg"/>), at roughly a tenth of the
/// bytes; the loss is confined to content that is moving, and made good once
/// it stops (see the refine note in Encode).
/// </summary>
/// <summary>One strip of an encoded frame as a UDP rectangle: tile row/column/width, mode, body location.</summary>
internal readonly record struct StripRef(int Tx, int Ty, int Tw, byte Mode, int Offset, int Length);

internal sealed class TileEncoder
{
    private const int MaxStripPx = Proto.W * Proto.TileH;

    private readonly byte[]   _out  = new byte[256 * 1024];
    private readonly ushort[] _tmp  = new ushort[MaxStripPx];
    private readonly ushort[] _pal  = new ushort[17];
    private readonly bool[]   _dirty = new bool[Proto.TilesX];
    private readonly bool[]   _motion = new bool[Proto.TilesX];

    // Per tile: whether what the device shows there came from a JPEG (and so
    // is only approximately the source), and how many consecutive frames the
    // source has held still. Together they decide when a lossy tile gets
    // re-sent exactly — see the refine note in Encode.
    private readonly bool[] _lossy = new bool[Proto.TilesX * Proto.TilesY];
    private readonly byte[] _still = new byte[Proto.TilesX * Proto.TilesY];
    // One bit per recent frame, newest lowest: did this tile change? The
    // basis for telling motion (video, a waterfall) from content that merely
    // updates now and then (a meter, a clock, a readout).
    private readonly byte[] _history = new byte[Proto.TilesX * Proto.TilesY];
    private bool _lastWasJpeg;
    private byte[] _soft = [];   // this frame's pre-sharpen 8-bit pixels, for JPEG

    // ~0.5 s at the usual rate: long enough to be past the gaps between
    // frames of a video running slower than capture, short enough that a
    // paused picture sharpens before anyone looks for the blur.
    private const int RefineAfterFrames = 12;

    // Below this a lossless mode is already cheap, and JPEG's fixed per-block
    // cost plus its loss of fidelity can't pay for themselves.
    private const int JpegMinLossless = 2048;

    // Changed in at least this many of the last 8 frames to count as moving.
    private const int MotionMinFrames = 3;

    private readonly bool[] _changedAll = new bool[Proto.TilesX * Proto.TilesY];

    // UDP data plane (protocol v5). A tile forced here goes out on the next Encode
    // even if it still equals prev: that is how a datagram the device never
    // acknowledged is made good - with the tile's *current* content, not a replay.
    private readonly bool[] _forceTile = new bool[Proto.TilesX * Proto.TilesY];

    // ---------------------------------------------------------------- film rectangle
    // A film plays in a fixed rectangle: a player window, half the screen, the whole screen.
    // While one is found here its tiles leave this encoder's path altogether - the session codes
    // the rectangle as standalone JPEG bands (FilmCoder, FILM datagrams, decoded on both of the
    // panel's cores) - and prev is left alone there; every tile that leaves the rectangle (it
    // shrinks, moves, the film ends) is forced, so it goes out losslessly the ordinary way.
    //
    // Motion is judged frame to frame here (against the previous capture, not against prev,
    // which inside the rectangle stays stale on purpose). The film is first found from its core:
    // tiles that changed in at least six of the last eight frames, a dense block (at least 60%
    // of its bounding box, every edge at least 80%) of at least 6% of the screen that keeps the
    // same box for FilmEnterFrames. A talk show's still background never gets there, so the
    // rectangle then grows to the whole picture the first time the picture changes all at once
    // (a cut, a camera move: GrowFilm) - before 27.11 that background went the tiles' way at
    // ~16 fps while the core ran at 30, and every cut stuttered. An edge that does not change
    // for FilmShrinkFrames goes back to the tiles. The film ends when its rectangle holds fewer
    // moving tiles than a quarter of its core for FilmExitFrames, and starts over elsewhere when
    // the core settles outside the rectangle for FilmMoveFrames.

    /// <summary>Set by the session: FILM datagrams are possible (UDP, JPEG on, panel ready, not --no-film).</summary>
    public bool FilmEnabled { get; set; }
    public bool FilmActive { get; private set; }
    public int FilmTx0 { get; private set; }
    public int FilmTy0 { get; private set; }
    public int FilmTw { get; private set; }
    public int FilmTh { get; private set; }
    /// <summary>The film rectangle has to be coded this frame: something in it changed, it is new, or the picture is being repainted.</summary>
    public bool FilmMoved { get; private set; }
    /// <summary>Every band of it has to go, changed or not: the rectangle is new or different, or the picture is being repainted.</summary>
    public bool FilmFull { get; private set; }

    // 1.5% (21 tiles, e.g. 7x3): a film in a window copy of the mosaic is small (27.11: a player
    // of 9x6 tiles went the tiles' way, losslessly, at 6 fps for the whole panel).
    private const int FilmMinTiles     = Proto.TilesX * Proto.TilesY * 15 / 1000;
    private const int FilmEnterFrames  = 10;    // ~0.35 s
    private const int FilmExitFrames   = 15;    // ~0.5 s
    private const int FilmMoveFrames   = 30;    // ~1 s: a rectangle that flips costs a lossless repaint
    // ~8 s. Was 60 s (15 s made still rows of a picture come and go), but then a rectangle grown
    // over a whole browser window kept the page's text in the film - JPEG, half size - for
    // minutes (27.11: "jakosc napisow tragiczna").
    private const int FilmShrinkFrames = 240;
    private readonly ushort[] _lastCap = new ushort[Proto.W * Proto.H];
    private readonly ushort[] _fhist = new ushort[Proto.TilesX * Proto.TilesY];

    /// <summary>
    /// Set by the session: captures a second. The film rules below are written for 30; at 60
    /// (27.11: capturing every desktop frame, so a film frame goes out the moment it shows -
    /// at 30 a 25 fps film reached the panel 33 or 67 ms apart, a judder five times a second)
    /// the same times take twice as many frames, and a film changes in fewer of them.
    /// </summary>
    public int FramesPerSecond { get; set; } = 30;
    private int K => Math.Clamp(FramesPerSecond / 30, 1, 2);
    private readonly bool[] _filmy = new bool[Proto.TilesX * Proto.TilesY];
    private readonly bool[] _movedNow = new bool[Proto.TilesX * Proto.TilesY];
    private readonly int[] _lastMove = new int[Proto.TilesX * Proto.TilesY];
    private readonly int[] _ffStack = new int[Proto.TilesX * Proto.TilesY];
    private readonly bool[] _ffSeen = new bool[Proto.TilesX * Proto.TilesY];
    private int _frameNo;
    private (int X0, int Y0, int X1, int Y1) _core;   // the block the rectangle was found from

    /// <summary>
    /// Set by the session: the top-level window at the middle of tile (tx, ty), 0 for none. The
    /// rectangle only grows over tiles of the window the film plays in (27.11: a cut that came
    /// together with the chat window beside the player scrolling grew it to the whole screen,
    /// 50x25 tiles, and the panel's decoders - 100% - could no longer keep up).
    /// </summary>
    public Func<int, int, nint>? WindowAt { get; set; }

    /// <summary>
    /// Set by the session: true for a top-level window that never goes as film - SDR Oxide's
    /// (2.12, user: "oxide to nie film, nie zamieniaj go na jpg"). Its waterfall changes every frame
    /// like a film, but around it are numbers, scales and fine lines, and as JPEG all of that went
    /// soft. Its tiles stay lossless, whatever the rate. Only the view's own zoom or pan
    /// (<see cref="ForceFilm"/>, a second or so) still sends the whole picture as film.
    /// </summary>
    public Func<nint, bool>? NoFilmWindow { get; set; }
    private readonly bool[] _noFilm = new bool[Proto.TilesX * Proto.TilesY];
    private int _noFilmRow = -1;

    /// <summary>
    /// Which tiles show a <see cref="NoFilmWindow"/>: one row of tiles a frame (the whole picture
    /// in about half a second), all of them the first time.
    /// </summary>
    private void RefreshNoFilm()
    {
        if (WindowAt is null || NoFilmWindow is null) return;
        int from = _noFilmRow < 0 ? 0 : _noFilmRow, to = _noFilmRow < 0 ? Proto.TilesY : _noFilmRow + 1;
        for (int ty = from; ty < to; ty++)
            for (int tx = 0; tx < Proto.TilesX; tx++)
            {
                nint w = WindowAt(tx, ty);
                _noFilm[ty * Proto.TilesX + tx] = w != 0 && NoFilmWindow(w);
            }
        _noFilmRow = (to) % Proto.TilesY;
    }

    /// <summary>Most of the tiles ax..bx, ay..by show a <see cref="NoFilmWindow"/>.</summary>
    private bool MostlyNoFilm(int ax, int ay, int bx, int by)
    {
        int n = 0, k = 0;
        for (int ty = ay; ty <= by; ty++)
            for (int tx = ax; tx <= bx; tx++) { n++; if (_noFilm[ty * Proto.TilesX + tx]) k++; }
        return k * 10 >= n * 6;
    }
    private readonly int[] _winStamp = new int[Proto.TilesX * Proto.TilesY];
    private readonly bool[] _winSame = new bool[Proto.TilesX * Proto.TilesY];
    private int _winPass;
    private nint _winFilm;

    /// <summary>What happened to the rectangle this frame, for the log; null = nothing.</summary>
    public string? FilmEvent { get; private set; }

    /// <summary>Starts a pass of <see cref="SameWindow"/>: the film's window is the one under the core's middle.</summary>
    private void WindowPass()
    {
        _winPass++;
        _winFilm = WindowAt?.Invoke((_core.X0 + _core.X1) / 2, (_core.Y0 + _core.Y1) / 2) ?? 0;
    }

    private bool SameWindow(int t)
    {
        if (WindowAt is null || _winFilm == 0) return true;
        if (_winStamp[t] != _winPass)
        {
            _winStamp[t] = _winPass;
            _winSame[t] = WindowAt(t % Proto.TilesX, t / Proto.TilesX) == _winFilm;
        }
        return _winSame[t];
    }

    private int ColShare(int tx, int y0, int y1)
    {
        int k = 0;
        for (int ty = y0; ty <= y1; ty++) if (_filmy[ty * Proto.TilesX + tx]) k++;
        return k;
    }

    private int RowShare(int ty, int x0, int x1)
    {
        int k = 0;
        for (int tx = x0; tx <= x1; tx++) if (_filmy[ty * Proto.TilesX + tx]) k++;
        return k;
    }
    private (int X0, int Y0, int X1, int Y1) _cand = (-1, 0, 0, 0);
    private int _candFrames, _exitFrames;

    private bool InFilm(int tx, int ty) =>
        FilmActive && tx >= FilmTx0 && tx < FilmTx0 + FilmTw && ty >= FilmTy0 && ty < FilmTy0 + FilmTh;

    private static bool NearlySame((int X0, int Y0, int X1, int Y1) a, (int X0, int Y0, int X1, int Y1) b) =>
        a.X0 >= 0 && b.X0 >= 0 &&
        Math.Abs(a.X0 - b.X0) <= 1 && Math.Abs(a.Y0 - b.Y0) <= 1 &&
        Math.Abs(a.X1 - b.X1) <= 1 && Math.Abs(a.Y1 - b.Y1) <= 1;

    /// <summary>True when any tile of the band (in tiles) changed since the last frame; FilmCoder skips the others.</summary>
    public bool FilmBandChanged(int tx0, int ty0, int tw, int th)
    {
        for (int ty = ty0; ty < ty0 + th; ty++)
            for (int tx = tx0; tx < tx0 + tw; tx++)
                if (_movedNow[ty * Proto.TilesX + tx]) return true;
        return false;
    }

    /// <summary>The rectangle becomes x0..x1, y0..y1 (inclusive, tiles); tiles it leaves are forced.</summary>
    private void SetRect(int x0, int y0, int x1, int y1)
    {
        if (FilmActive)
            for (int ty = FilmTy0; ty < FilmTy0 + FilmTh; ty++)
                for (int tx = FilmTx0; tx < FilmTx0 + FilmTw; tx++)
                    if (tx < x0 || tx > x1 || ty < y0 || ty > y1) _forceTile[ty * Proto.TilesX + tx] = true;
        FilmTx0 = x0;
        FilmTy0 = y0;
        FilmTw = x1 - x0 + 1;
        FilmTh = y1 - y0 + 1;
        FilmActive = true;
        FilmMoved = FilmFull = true;
    }

    private void StartFilm((int X0, int Y0, int X1, int Y1) box)
    {
        FilmEvent = $"film {(FilmActive ? "przeniesiony na" : "start")} [{box.X0},{box.Y0} {box.X1 - box.X0 + 1}x{box.Y1 - box.Y0 + 1}]";
        _core = box;
        _exitFrames = 0;
        SetRect(box.X0, box.Y0, box.X1, box.Y1);
    }

    /// <summary>
    /// The picture is now of something else (the panel copies another window, or switched to the
    /// whole monitor): a film found in the old one ends, and the motion history starts over -
    /// otherwise the change of the whole picture reads as a cut and grows the rectangle over all
    /// of it (27.11: 50x28 tiles of a still editor sent as film).
    /// </summary>
    public void ResetFilm()
    {
        _forceFilm = false;
        if (FilmActive) EndFilm();
        Array.Clear(_fhist);
        Array.Clear(_filmy);
        _cand = (-1, 0, 0, 0);
        _candFrames = 0;
        _skipFilmFrames = 2;
    }
    private int _skipFilmFrames;

    /// <summary>
    /// The whole picture as film, whatever moves - set while the view zooms or pans (27.11: every
    /// step of a two-finger zoom repainted all the tiles, a few frames a second, "zacina"). Off,
    /// the film ends: its tiles go again, losslessly, and detection starts over.
    /// </summary>
    public bool ForceFilm
    {
        get => _forceFilm;
        set
        {
            if (value == _forceFilm) return;
            if (value) _forceFilm = true;
            else ResetFilm();
        }
    }
    private bool _forceFilm;

    private void EndFilm()
    {
        FilmEvent = "film koniec";
        for (int ty = FilmTy0; ty < FilmTy0 + FilmTh; ty++)
            for (int tx = FilmTx0; tx < FilmTx0 + FilmTw; tx++)
                _forceTile[ty * Proto.TilesX + tx] = true;
        FilmActive = false;
    }

    /// <summary>
    /// Grows the rectangle to the whole picture when it changes all at once: from the tiles that
    /// changed this frame inside the rectangle, over every changed tile touching them, and taken
    /// only if that box changed (nearly) whole in this one frame - a cut or a camera move fills a
    /// player's picture like that, a window updating beside it does not.
    /// </summary>
    private bool GrowFilm()
    {
        int sp = 0, inside = 0;
        Array.Clear(_ffSeen);
        for (int ty = FilmTy0; ty < FilmTy0 + FilmTh; ty++)
            for (int tx = FilmTx0; tx < FilmTx0 + FilmTw; tx++)
            {
                int t = ty * Proto.TilesX + tx;
                _ffSeen[t] = true;
                if (!_movedNow[t]) continue;
                inside++;
                _ffStack[sp++] = t;
            }
        if (inside * 2 < FilmTw * FilmTh) return false;
        WindowPass();
        int x0 = FilmTx0, y0 = FilmTy0, x1 = FilmTx0 + FilmTw - 1, y1 = FilmTy0 + FilmTh - 1;
        while (sp > 0)
        {
            int t = _ffStack[--sp];
            int tx = t % Proto.TilesX, ty = t / Proto.TilesX;
            if (tx < x0) x0 = tx;
            if (tx > x1) x1 = tx;
            if (ty < y0) y0 = ty;
            if (ty > y1) y1 = ty;
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = tx + dx, ny = ty + dy;
                    if ((uint)nx >= Proto.TilesX || (uint)ny >= Proto.TilesY) continue;
                    int u = ny * Proto.TilesX + nx;
                    if (_ffSeen[u] || !_movedNow[u]) continue;
                    _ffSeen[u] = true;
                    if (!SameWindow(u) || _noFilm[u]) continue;
                    _ffStack[sp++] = u;
                }
        }
        // Never an edge ShrinkFilm would take away again at once (27.11: 29 <-> 30 columns every
        // few seconds beside an editor, each flip a full film frame and a hiccup on the panel).
        bool Foreign(int ax, int ay, int bx, int by)
        {
            if (MostlyNoFilm(ax, ay, bx, by)) return true;
            if (WindowAt is null || _winFilm == 0) return false;
            int n = 0, k = 0;
            for (int ty = ay; ty <= by; ty++)
                for (int tx = ax; tx <= bx; tx++) { n++; if (!SameWindow(ty * Proto.TilesX + tx)) k++; }
            return k * 10 >= n * 6;
        }
        while (x1 > FilmTx0 + FilmTw - 1 && Foreign(x1, y0, x1, y1)) x1--;
        while (x0 < FilmTx0 && Foreign(x0, y0, x0, y1)) x0++;
        while (y1 > FilmTy0 + FilmTh - 1 && Foreign(x0, y1, x1, y1)) y1--;
        while (y0 < FilmTy0 && Foreign(x0, y0, x1, y0)) y0++;
        if (x0 == FilmTx0 && y0 == FilmTy0 && x1 == FilmTx0 + FilmTw - 1 && y1 == FilmTy0 + FilmTh - 1) return false;
        int changed = 0, area = (x1 - x0 + 1) * (y1 - y0 + 1);
        for (int ty = y0; ty <= y1; ty++)
            for (int tx = x0; tx <= x1; tx++)
                if (_movedNow[ty * Proto.TilesX + tx]) changed++;
        if (changed * 100 < area * 85) return false;
        FilmEvent = $"film rosnie do [{x0},{y0} {x1 - x0 + 1}x{y1 - y0 + 1}] (ciecie sceny)";
        SetRect(x0, y0, x1, y1);
        return true;
    }

    /// <summary>
    /// One edge of the grown rectangle goes back to the tiles: one that has not changed for
    /// FilmShrinkFrames, or (checked every 10 frames) one that lies mostly over another window
    /// - a window moved over the player, or the player moved away.
    /// </summary>
    private bool ShrinkFilm()
    {
        int x0 = FilmTx0, y0 = FilmTy0, x1 = FilmTx0 + FilmTw - 1, y1 = FilmTy0 + FilmTh - 1;
        bool Still(int ax, int ay, int bx, int by)
        {
            for (int ty = ay; ty <= by; ty++)
                for (int tx = ax; tx <= bx; tx++)
                    if (_frameNo - _lastMove[ty * Proto.TilesX + tx] < FilmShrinkFrames * K) return false;
            return true;
        }
        bool checkWin = WindowAt is not null && _frameNo % 10 == 0;
        if (checkWin) WindowPass();
        bool Foreign(int ax, int ay, int bx, int by)
        {
            if (!checkWin || _winFilm == 0) return false;
            int n = 0, k = 0;
            for (int ty = ay; ty <= by; ty++)
                for (int tx = ax; tx <= bx; tx++)
                {
                    n++;
                    if (!SameWindow(ty * Proto.TilesX + tx)) k++;
                }
            return k * 10 >= n * 6;
        }
        // An edge over Oxide goes back to the tiles at once (NoFilmWindow).
        bool Gone(int ax, int ay, int bx, int by) => MostlyNoFilm(ax, ay, bx, by) || Still(ax, ay, bx, by) || Foreign(ax, ay, bx, by);
        (int, int, int, int) to;
        if (x0 < _core.X0 && Gone(x0, y0, x0, y1)) to = (x0 + 1, y0, x1, y1);
        else if (x1 > _core.X1 && Gone(x1, y0, x1, y1)) to = (x0, y0, x1 - 1, y1);
        else if (y0 < _core.Y0 && Gone(x0, y0, x1, y0)) to = (x0, y0 + 1, x1, y1);
        else if (y1 > _core.Y1 && Gone(x0, y1, x1, y1)) to = (x0, y0, x1, y1 - 1);
        else return false;
        SetRect(to.Item1, to.Item2, to.Item3, to.Item4);
        FilmEvent = $"film zweza sie do [{FilmTx0},{FilmTy0} {FilmTw}x{FilmTh}]";
        return true;
    }

    private void UpdateFilm(ushort[] cur)
    {
        _frameNo++;
        FilmEvent = null;
        if (_forceFilm && FilmEnabled)
        {
            // The view is moving: the whole picture is the film, every frame it changed. Every
            // tile's change is noted - the bands that go are picked by it (FilmBandChanged); 27.11
            // without it only a band or two went a frame, the rest stayed old ("masakra").
            bool any = false;
            DiffTiles(cur, _lastCap, _movedNow);
            for (int t = 0; t < _fhist.Length; t++)
            {
                bool moved = _movedNow[t];
                if (moved) { _lastMove[t] = _frameNo; any = true; }
            }
            Array.Copy(cur, _lastCap, cur.Length);
            if (!FilmActive || FilmTx0 != 0 || FilmTy0 != 0 || FilmTw != Proto.TilesX || FilmTh != Proto.TilesY)
            {
                FilmEvent = "film: caly ekran (ruch widoku)";
                _core = (0, 0, Proto.TilesX - 1, Proto.TilesY - 1);
                _exitFrames = 0;
                SetRect(0, 0, Proto.TilesX - 1, Proto.TilesY - 1);
                return;
            }
            FilmFull = false;
            FilmMoved = any;
            return;
        }
        if (_skipFilmFrames > 0)
        {
            // Right after ResetFilm: the change of the whole picture is not motion.
            _skipFilmFrames--;
            Array.Copy(cur, _lastCap, cur.Length);
            FilmMoved = FilmFull = false;
            return;
        }
        RefreshNoFilm();
        int x0 = Proto.TilesX, y0 = Proto.TilesY, x1 = -1, y1 = -1, n = 0, nIn = 0;
        bool movedIn = false;
        DiffTiles(cur, _lastCap, _movedNow);
        for (int t = 0; t < _fhist.Length; t++)
        {
            int tx = t % Proto.TilesX, ty = t / Proto.TilesX;
            bool moved = _movedNow[t];
            if (moved) _lastMove[t] = _frameNo;
            _fhist[t] = (ushort)((_fhist[t] << 1) | (moved ? 1 : 0));
            bool inRect = InFilm(tx, ty);
            if (inRect && moved) movedIn = true;
            // A film changes nearly every captured frame; a terminal or a log window streaming
            // text next to it changes often, but not that often.
            // Six changes in the last ~0.27 s: 8 captures at 30 a second, 16 at 60.
            // Oxide's tiles never count (NoFilmWindow): no film starts from its waterfall.
            bool filmy = !_noFilm[t] && BitOperations.PopCount((uint)(_fhist[t] & (K == 2 ? 0xFFFF : 0xFF))) >= 6;
            _filmy[t] = filmy;
            if (!filmy) continue;
            n++;
            if (inRect) nIn++;
            if (tx < x0) x0 = tx;
            if (tx > x1) x1 = tx;
            if (ty < y0) y0 = ty;
            if (ty > y1) y1 = ty;
        }
        Array.Copy(cur, _lastCap, cur.Length);

        // Trim edges that are mostly still: moving tiles beside the film (a cursor, a window
        // updating next to it) must not widen the core.
        if (n > 0)
        {
            // Always the weakest edge first, until every edge is at least 80% film: trimming in
            // a fixed order made two different boxes win in turn (27.11: the rectangle flapped
            // between 25x27 and 30x23 beside a busy window, and every flip sent the tiles that
            // left it again, losslessly - 60-70 strips a frame).
            while (x1 > x0 && y1 > y0)
            {
                int h = y1 - y0 + 1, w = x1 - x0 + 1;
                int sl = ColShare(x0, y0, y1) * 1000 / h, sr = ColShare(x1, y0, y1) * 1000 / h;
                int st = RowShare(y0, x0, x1) * 1000 / w, sb = RowShare(y1, x0, x1) * 1000 / w;
                int worst = Math.Min(Math.Min(sl, sr), Math.Min(st, sb));
                if (worst >= 800) break;
                if (worst == sl) x0++;
                else if (worst == sr) x1--;
                else if (worst == st) y0++;
                else y1--;
            }
            n = 0;
            for (int ty = y0; ty <= y1; ty++)
                for (int tx = x0; tx <= x1; tx++)
                    if (_filmy[ty * Proto.TilesX + tx]) n++;
        }

        bool valid = false;
        if (FilmEnabled && n >= FilmMinTiles)
        {
            int area = (x1 - x0 + 1) * (y1 - y0 + 1);
            valid = n * 10 >= area * 6;
        }
        var box = (x0, y0, x1, y1);
        if (valid && NearlySame(box, _cand)) _candFrames++;
        else { _cand = valid ? box : (-1, 0, 0, 0); _candFrames = valid ? 1 : 0; }

        FilmMoved = false;
        FilmFull = false;
        if (!FilmEnabled)
        {
            if (FilmActive) EndFilm();
            return;
        }
        if (!FilmActive)
        {
            if (_candFrames >= FilmEnterFrames * K) StartFilm(_cand);
            return;
        }
        int coreArea = (_core.X1 - _core.X0 + 1) * (_core.Y1 - _core.Y0 + 1);
        if (nIn * 4 < coreArea)
        {
            if (++_exitFrames >= FilmExitFrames * K) { EndFilm(); return; }
        }
        else _exitFrames = 0;
        bool shifted = Math.Abs(_cand.X0 - _core.X0) > 2 || Math.Abs(_cand.Y0 - _core.Y0) > 2 ||
                       Math.Abs(_cand.X1 - _core.X1) > 2 || Math.Abs(_cand.Y1 - _core.Y1) > 2;
        if (_candFrames >= FilmMoveFrames * K && _cand.X0 >= 0 && shifted)
        {
            // The moving part moved within the picture: the same film, the rectangle stays (it
            // only ever starts again from a core that settled outside it).
            bool within = _cand.X0 >= FilmTx0 - 1 && _cand.Y0 >= FilmTy0 - 1 &&
                          _cand.X1 <= FilmTx0 + FilmTw && _cand.Y1 <= FilmTy0 + FilmTh;
            if (!within) { StartFilm(_cand); return; }
            _core = _cand;
            if (_core.X0 < FilmTx0 || _core.Y0 < FilmTy0 || _core.X1 >= FilmTx0 + FilmTw || _core.Y1 >= FilmTy0 + FilmTh)
            {
                SetRect(Math.Min(_core.X0, FilmTx0), Math.Min(_core.Y0, FilmTy0),
                        Math.Max(_core.X1, FilmTx0 + FilmTw - 1), Math.Max(_core.Y1, FilmTy0 + FilmTh - 1));
                return;
            }
        }
        if (GrowFilm() || ShrinkFilm()) return;
        FilmMoved = movedIn;
    }

    /// <summary>
    /// Largest encoded payload one strip may carry, in bytes; 0 = unlimited (TCP).
    /// A strip is one datagram's rectangle on the UDP path, so it has to fit: an
    /// over-long run of tiles is split in halves until each half does.
    /// </summary>
    public int SplitLimit { get; set; }

    /// <summary>Widest strip, in tiles. Bounds the device's decode buffer on the UDP path.</summary>
    public int MaxRunTiles { get; set; } = Proto.TilesX;

    /// <summary>Marks a tile to be sent on the next <see cref="Encode"/> whatever it compares to.</summary>
    public void ForceTile(int t) { if ((uint)t < (uint)_forceTile.Length) _forceTile[t] = true; }

    /// <summary>Marks every tile of one tile row (the periodic sweep that heals any divergence nothing else noticed).</summary>
    public void ForceRow(int ty)
    {
        if ((uint)ty >= Proto.TilesY) return;
        for (int tx = 0; tx < Proto.TilesX; tx++) _forceTile[ty * Proto.TilesX + tx] = true;
    }

    // JPEG is only used at all while a large share of the screen is moving —
    // a film full-screen or in a big window. Below that everything goes
    // lossless and keeps the user's sharpening: an SDR waterfall, spectrum and
    // meters, or an APRS packet list, looked washed out and lost contrast as
    // unsharpened 4:2:0 JPEG, and had nothing to gain from it. Entry and exit
    // thresholds differ, and each switch must hold for a run of frames, so a
    // scene cut or a paused frame doesn't drop a film out of video mode and a
    // burst of scrolling doesn't pull a desktop into it.
    private const int VideoEnterTiles = Proto.TilesX * Proto.TilesY * 40 / 100;
    private const int VideoExitTiles  = Proto.TilesX * Proto.TilesY * 25 / 100;
    private const int VideoEnterFrames = 8;    // ~0.3 s at 25-30 fps
    private const int VideoExitFrames  = 15;   // ~0.5 s
    private bool _videoMode;
    private int  _videoVotes;

    /// <summary>True while JPEG is in use for moving content; for the diagnostics line.</summary>
    public bool VideoMode => _videoMode;

    private void UpdateVideoMode(int movingTiles)
    {
        bool want = _videoMode ? movingTiles >= VideoExitTiles : movingTiles >= VideoEnterTiles;
        if (want == _videoMode) { _videoVotes = 0; return; }
        if (++_videoVotes >= (want ? VideoEnterFrames : VideoExitFrames))
        {
            _videoMode = want;
            _videoVotes = 0;
        }
    }

    /// <summary>JPEG strips allowed at all (3.12: not on the panel's own screens - their text and thin lines, the lupa's
    /// gold tick, came out blurred; only the mirror and the camera move like video).</summary>
    public bool LossyAllowed { get; set; } = true;

    /// <summary>
    /// A big one-off change on one of the panel's own screens (13.12, user: the APRS map "widać kwadraty", "czarne
    /// kwadraty", "zrób to płynniejsze"): its changed tiles inside this rectangle (tile units; empty: none) may go as JPEG
    /// now - a tenth of the lossless size, in at once instead of square by square over a few tenths of a second - and
    /// are sent again exactly once they have held still (the refine above). The rest of the screen stays lossless.
    /// NOT SET NOW (13.12: tried and taken back at the user's word - always empty).
    /// </summary>
    public System.Drawing.Rectangle BurstTiles { get; set; }

    /// <summary>Lossy coder for photographic strips; null keeps everything lossless.</summary>
    public JpegEncoder? Jpeg { get; set; }

    /// <summary>JPEG strips in the last <see cref="Encode"/>, for the diagnostics line.</summary>
    public int JpegCount { get; private set; }

    public int StripCount { get; private set; }
    public int PayloadLength { get; private set; }
    public ReadOnlySpan<byte> Payload => _out.AsSpan(0, PayloadLength);

    /// <summary>Counters for the diagnostics line; purely informational.</summary>
    public long TotalStrips { get; private set; }
    public long ModeCounts0 { get; private set; }
    public long ModeCountsRaw { get; private set; }

    /// <summary>
    /// Encodes <paramref name="cur"/> against <paramref name="prev"/> and
    /// updates <paramref name="prev"/> to match for every tile it emitted.
    ///
    /// The caller must not call this for a frame it is not going to send:
    /// <paramref name="prev"/> tracks what the device has been *told*, so
    /// updating it for a frame that gets dropped would leave those tiles
    /// permanently stale. Skipping the call instead is harmless — the next
    /// frame's diff simply covers both changes.
    /// </summary>
    /// <summary>
    /// Most bytes this may put on the wire in one frame. A full repaint is
    /// roughly 36 KB and used to go out as a single burst of ~15 full-width
    /// strips; the device only has four staging buffers (CYD_STRIP_BUFFERS),
    /// so it ran out, dropped the strips it had nowhere to put, and asked for
    /// a full refresh — which is the largest frame there is, so it ran out
    /// again. Measured on hardware as a repaint that never completed: the
    /// dropped strips left permanently unpainted regions, because prev has
    /// already been updated for them and nothing marks them dirty again.
    /// Capping the frame here breaks that loop at the only place that can:
    /// tiles past the cap keep their old prev, stay dirty, and are picked up
    /// by the next frame, so a big repaint arrives over a few frames instead
    /// of failing as one.
    /// </summary>
    public int MaxFrameBytes { get; set; } = 16 * 1024;

    /// <summary>
    /// Tile row a capped full repaint still has to reach, or -1 when no
    /// repaint is outstanding. A forced repaint cannot simply be dropped
    /// when <see cref="MaxFrameBytes"/> cuts the frame short: the rows left
    /// over are only re-sent if they look different from prev, and the whole
    /// point of forcing is that they may not — a black region against a
    /// freshly-zeroed prev compares equal, so it would never be sent and the
    /// device would keep whatever was on those pixels before. Remembering
    /// where the repaint stopped is what makes "force" mean the whole frame
    /// rather than the first 16 KB of it.
    /// </summary>
    private int _forceResumeRow = -1;

    /// <summary>
    /// Tile row an ordinary (unforced) scan should begin at, so a frame
    /// budget exhausted part way down doesn't hand the next frame's budget
    /// straight back to the rows that just used it. See the note in Encode.
    /// </summary>
    private int _scanStartRow;

    /// <summary>
    /// True while a forced repaint has been cut short by <see
    /// cref="MaxFrameBytes"/> and still owes the device the rows below where
    /// it stopped. The frame loop uses this to deliver the remainder without
    /// waiting out its usual send interval between each piece: the cap exists
    /// to protect the device's staging buffers from one oversized frame, not
    /// to spread a repaint over wall-clock time, and pacing the pieces is
    /// what made a fresh connection visibly crawl into view instead of
    /// snapping in.
    /// </summary>
    public bool RepaintPending => _forceResumeRow >= 0;

    /// <param name="softRgb">The same frame before sharpening, as 8-bit R,G,B (see FrameProcessor.SoftRgb); JPEG strips are coded from this.</param>
    /// <param name="tiles">False: detection only (motion, film, video mode); no strips, prev untouched, so every change is still owed and goes out with a later frame.</param>
    /// <summary>The last frame stopped at the byte budget: more of this picture follows in the next frames. NOT READ NOW
    /// (13.12: it was for the panel's off-screen composing of the APRS screen, taken back).</summary>
    public bool CutShort { get; private set; }

    public void Encode(ushort[] cur, ushort[] prev, bool forceFull, byte[] softRgb, bool tiles = true)
    {
        int p = 0;
        CutShort = false;
        StripCount = 0;
        JpegCount = 0;
        _soft = softRgb;

        if (forceFull) { _forceResumeRow = 0; _scanStartRow = 0; }

        // Change detection for every tile up front, rather than row by row as
        // the scan reaches them, so the video decision below sees the whole
        // screen — the byte budget often stops the scan part way down.
        int moving = 0;
        // The tiles' own history moves only on frames that send tiles (at most 30 a second):
        // its counts (RefineAfterFrames, MotionMinFrames, video mode) mean what they always did.
        if (tiles)
        {
            DiffTiles(cur, prev, _changedAll);
            for (int t = 0; t < _changedAll.Length; t++)
            {
                bool changed = _changedAll[t];
                if (changed) _still[t] = 0;
                else if (_still[t] < byte.MaxValue) _still[t]++;
                _history[t] = (byte)((_history[t] << 1) | (changed ? 1 : 0));
            }
        }
        UpdateFilm(cur);
        if (forceFull && FilmActive) FilmMoved = FilmFull = true;
        if (!tiles) { PayloadLength = 0; return; }
        // The film rectangle has a path of its own; only the rest of the screen decides video mode.
        for (int t = 0; t < _changedAll.Length; t++)
            if (!InFilm(t % Proto.TilesX, t / Proto.TilesX) && BitOperations.PopCount(_history[t]) >= MotionMinFrames)
                moving++;
        UpdateVideoMode(moving);
        if (!tiles) { PayloadLength = 0; return; }

        for (int k = 0; k < Proto.TilesY; k++)
        {
            // Ordinary frames resume the scan where the byte budget cut the
            // last one off, wrapping around, instead of restarting at the
            // top every time. With content that dirties the whole screen at
            // once — a video is the obvious case — always starting at row 0
            // meant the upper rows consumed the whole budget, were dirty
            // again by the next frame, and consumed it again: the lower part
            // of the screen could go unsent indefinitely while the top
            // updated, which reads as heavy stutter rather than as the
            // bandwidth limit it actually is. Rotating the starting row
            // spends the same bytes but spreads them over the whole picture.
            // A forced repaint keeps its own strictly top-down order, since
            // _forceResumeRow's contract is "everything below here still
            // owes an unconditional repaint".
            int ty = _forceResumeRow >= 0 ? k : (_scanStartRow + k) % Proto.TilesY;
            int y0 = ty * Proto.TileH;
            bool forceRow = _forceResumeRow >= 0 && ty >= _forceResumeRow;

            for (int tx = 0; tx < Proto.TilesX; tx++)
            {
                int t = ty * Proto.TilesX + tx;
                if (InFilm(tx, ty))
                {
                    // FilmCoder sends these; prev stays as it is (see the film note above).
                    _dirty[tx] = false;
                    _motion[tx] = false;
                    continue;
                }
                bool changed = _changedAll[t];
                // A tile last sent as JPEG is only an approximation of what is
                // on screen. Once it has held still long enough that it is no
                // longer part of something moving, send it again losslessly:
                // otherwise a paused video, or a page that was scrolled through
                // and then left, would stay slightly blurred for as long as it
                // stayed put. The wait matters — video often runs slower than
                // the capture rate, so plenty of tiles sit unchanged for a
                // frame or two between video frames, and refining those would
                // send the whole picture raw every other frame.
                bool refine = _lossy[t] && _still[t] >= RefineAfterFrames;
                _dirty[tx] = forceRow || changed || refine || _forceTile[t];
                // Lossy only in video mode, and there for any tile that changed
                // this frame. A stricter per-tile rule (changing in several of
                // the last few frames) was tried to stop an SDR window's meters
                // and readouts flickering between JPEG and lossless — but with
                // the frame-level video mode that desktop never gets JPEG at
                // all, and inside a film the per-tile rule backfired: tiles in
                // dark or still parts of the picture missed it, chopped strips
                // into pieces too narrow for JPEG, and sent them raw — measured
                // as 17-45% raw strips and the frame rate swinging 7-25 fps,
                // against 27-28 fps with this simpler rule.
                _motion[tx] = (_videoMode && changed && LossyAllowed) ||
                              (changed && tx >= BurstTiles.Left && tx < BurstTiles.Right && ty >= BurstTiles.Top && ty < BurstTiles.Bottom);
            }

            // Runs of dirty tiles, broken wherever the motion mode changes, so
            // a static label beside a waterfall never gets pulled into a JPEG
            // strip and a moving strip never gets forced lossless by a
            // neighbour that isn't.
            int run = 0;
            bool runMotion = false;
            for (int tx = 0; tx <= Proto.TilesX; tx++)
            {
                bool d = tx < Proto.TilesX && _dirty[tx];
                bool m = d && _motion[tx];
                if (d && (run == 0 || m == runMotion))
                {
                    if (run == 0) runMotion = m;
                    run++;
                    continue;
                }
                if (run == 0) continue;

                p = EmitRun(cur, prev, tx - run, run, ty, p, runMotion);

                // This tile ended the run by being dirty in the other mode:
                // it starts the next one rather than being skipped.
                run = d ? 1 : 0;
                runMotion = m;

                // Checked after emitting rather than before: a strip's encoded
                // size isn't known until it has been written, and stopping
                // mid-strip would put a half-written payload on the wire.
                if (p >= MaxFrameBytes)
                {
                    CutShort = true;
                    // Resume at this row, not the next one: the row may be
                    // only half emitted, and re-sending the part that already
                    // went out costs one duplicate strip, where skipping the
                    // rest would leave a hole.
                    if (_forceResumeRow >= 0) _forceResumeRow = ty;
                    // Next frame picks up from the row that ran out of
                    // budget, so every band gets its turn at the wire.
                    _scanStartRow = ty;
                    PayloadLength = p;
                    return;
                }
            }
        }

        // Reached the bottom without being cut short, so any outstanding
        // repaint is now complete and every dirty tile went out — where the
        // next scan starts no longer matters.
        _forceResumeRow = -1;
        _scanStartRow = 0;
        PayloadLength = p;
    }

    /// <summary>
    /// Emits <paramref name="n"/> consecutive dirty tiles of row <paramref name="ty"/> as
    /// one strip, or - when <see cref="MaxRunTiles"/> or <see cref="SplitLimit"/> say it is
    /// too wide or too long for one UDP datagram - as several. Owns the per-strip
    /// bookkeeping (lossy flags, forced flags, strip count), so a split stays consistent.
    /// </summary>
    private int EmitRun(ushort[] cur, ushort[] prev, int tx0, int n, int ty, int p, bool allowJpeg)
    {
        int rowBase = ty * Proto.TilesX;
        while (n > MaxRunTiles)
        {
            p = EmitRun(cur, prev, tx0, MaxRunTiles, ty, p, allowJpeg);
            tx0 += MaxRunTiles;
            n -= MaxRunTiles;
        }

        bool wasLossy = false;
        for (int i = 0; i < n; i++) wasLossy |= _lossy[rowBase + tx0 + i];

        int start = p;
        p = EmitStrip(cur, prev, tx0 * Proto.TileW, ty * Proto.TileH, n * Proto.TileW, Proto.TileH, p, allowJpeg, wasLossy);

        if (SplitLimit > 0 && n > 1 && p - start - Proto.StripHeaderBytes > SplitLimit)
        {
            // Too long for one datagram. Discard the attempt (prev already holds these
            // tiles' current content, so emitting the halves is harmless) and go again
            // with two narrower strips. A single tile always fits: 512 bytes raw.
            int left = n / 2;
            p = EmitRun(cur, prev, tx0, left, ty, start, allowJpeg);
            return EmitRun(cur, prev, tx0 + left, n - left, ty, p, allowJpeg);
        }

        for (int i = 0; i < n; i++)
        {
            _lossy[rowBase + tx0 + i] = _lastWasJpeg;
            _forceTile[rowBase + tx0 + i] = false;
        }
        StripCount++;
        return p;
    }

    /// <summary>
    /// Describes the strips of the last <see cref="Encode"/> as UDP rectangles:
    /// tile coordinates, mode, and where the body sits inside <see cref="Payload"/>.
    /// </summary>
    public void GetStrips(List<StripRef> into)
    {
        into.Clear();
        var payload = Payload;
        int p = 0;
        for (int s = 0; s < StripCount; s++)
        {
            int x = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(p, 2));
            int y = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(p + 2, 2));
            int w = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(p + 4, 2));
            byte mode = payload[p + 8];
            int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(p + 9, 4));
            into.Add(new StripRef(x / Proto.TileW, y / Proto.TileH, w / Proto.TileW, mode, p + Proto.StripHeaderBytes, len));
            p += Proto.StripHeaderBytes + len;
        }
    }

    /// <summary>
    /// For every tile, whether <paramref name="a"/> and <paramref name="b"/> differ inside it - the same
    /// answer as <see cref="TileDiffers"/> tile by tile, found a pixel row at a time: a row the same in
    /// both (most rows, on a desktop) is one vectorised compare of 1600 bytes instead of fifty 32-byte
    /// pieces 1600 bytes apart (7.12: tile by tile it was two passes of 1400 tiles a frame).
    /// </summary>
    internal static void DiffTiles(ushort[] a, ushort[] b, bool[] diff)
    {
        if (Proto.TileW != 16 || !System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated
            || Proto.TilesX * Proto.TileW != Proto.W || Proto.TilesY * Proto.TileH != Proto.H)
        {
            for (int t = 0; t < diff.Length; t++)
                diff[t] = TileDiffers(a, b, t % Proto.TilesX, (t / Proto.TilesX) * Proto.TileH);
            return;
        }
        Array.Clear(diff);
        ref ushort ra = ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(a);
        ref ushort rb = ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(b);
        for (int y = 0; y < Proto.H; y++)
        {
            int lo = new ReadOnlySpan<ushort>(a, y * Proto.W, Proto.W).CommonPrefixLength(new ReadOnlySpan<ushort>(b, y * Proto.W, Proto.W));
            if (lo == Proto.W) continue;
            int row = (y / Proto.TileH) * Proto.TilesX;
            int t0 = lo / Proto.TileW;
            diff[row + t0] = true;
            for (int tx = t0 + 1; tx < Proto.TilesX; tx++)
            {
                if (diff[row + tx]) continue;
                nuint i = (nuint)(y * Proto.W + tx * Proto.TileW);
                if (System.Runtime.Intrinsics.Vector256.LoadUnsafe(ref ra, i) != System.Runtime.Intrinsics.Vector256.LoadUnsafe(ref rb, i))
                    diff[row + tx] = true;
            }
        }
    }

    private static bool TileDiffers(ushort[] cur, ushort[] prev, int tx, int y0)
    {
        int x0 = tx * Proto.TileW;
        // A tile row is 16 pixels, 32 bytes: one 256-bit compare (6.12 - pixel by pixel this was a tenth
        // of the frame loop, most tiles being the same and so read to the end).
        if (Proto.TileW == 16 && System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated)
        {
            ref ushort c = ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(cur);
            ref ushort p = ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(prev);
            for (int y = 0; y < Proto.TileH; y++)
            {
                nuint i = (nuint)((y0 + y) * Proto.W + x0);
                if (System.Runtime.Intrinsics.Vector256.LoadUnsafe(ref c, i) != System.Runtime.Intrinsics.Vector256.LoadUnsafe(ref p, i))
                    return true;
            }
            return false;
        }
        for (int y = 0; y < Proto.TileH; y++)
        {
            int i = (y0 + y) * Proto.W + x0;
            // Explicit loop with an early exit rather than SequenceEqual: these
            // spans are 32 bytes, short enough that the vectorised path's setup
            // costs more than it saves, and most tiles differ in their first
            // few pixels or not at all.
            for (int x = 0; x < Proto.TileW; x++)
                if (cur[i + x] != prev[i + x]) return true;
        }
        return false;
    }

    private int EmitStrip(ushort[] cur, ushort[] prev, int x, int y, int w, int h, int p, bool allowJpeg, bool wasLossy)
    {
        int px = w * h;

        // Gather to a contiguous buffer so every encoder below is a flat scan,
        // and copy into prev in the same pass — this strip is going out, so it
        // becomes what the device is known to be showing.
        for (int row = 0; row < h; row++)
        {
            int src = (y + row) * Proto.W + x;
            Array.Copy(cur, src, _tmp, row * w, w);
            Array.Copy(cur, src, prev, src, w);
        }

        var span = _tmp.AsSpan(0, px);
        Analyse(span, out bool allEqual, out int nPal, out int runs);

        int solidSize = allEqual ? 2 : int.MaxValue;
        int pal1Size  = nPal is > 0 and <= 2 ? 4 + ((px + 7) >> 3) : int.MaxValue;
        int pal4Size  = nPal is > 0 and <= 16 ? 1 + nPal * 2 + ((px + 1) >> 1) : int.MaxValue;
        int rleSize   = runs * 3;
        int rawSize   = px * 2;

        int best = Math.Min(Math.Min(solidSize, pal1Size), Math.Min(Math.Min(pal4Size, rleSize), rawSize));

        byte mode;
        int  bodyStart = p + Proto.StripHeaderBytes;
        int  bodyLen;

        // JPEG only for strips of tiles in motion (see the note in Encode),
        // and only where it beats every lossless mode — flat UI, text and
        // runs come out small above even while they move, so a dragged window
        // stays sharp. The bar to switch into JPEG is a clear win; the bar to
        // stay in it, for tiles already going out as JPEG, is only not losing
        // much. Without that gap, content whose sizes sit near each other
        // alternated between the two frame to frame, and the soft/sharp
        // difference between them read as flicker. The cap handed to the
        // encoder also lets it give up part way through instead of finishing
        // a scan that was never going to be chosen.
        int jpegLen = -1;
        if (allowJpeg && Jpeg is not null && best >= JpegMinLossless)
        {
            int cap = wasLossy ? best * 12 / 10 : best * 8 / 10;
            jpegLen = Jpeg.EncodeScan(_soft, Proto.W * 3, x, y, w, h, _out, bodyStart, Math.Min(Proto.JpegMaxScan, cap));
        }
        _lastWasJpeg = jpegLen > 0;

        if (_lastWasJpeg)           { mode = Proto.EncJpeg;  bodyLen = jpegLen; JpegCount++; }
        else if (best == solidSize) { mode = Proto.EncSolid; bodyLen = WriteSolid(span, bodyStart); }
        else if (best == pal1Size)  { mode = Proto.EncPal1;  bodyLen = WritePal1(span, nPal, bodyStart); }
        else if (best == pal4Size)  { mode = Proto.EncPal4;  bodyLen = WritePal4(span, nPal, bodyStart); }
        else if (best == rleSize)   { mode = Proto.EncRle;   bodyLen = WriteRle(span, bodyStart); }
        else                        { mode = Proto.EncRaw;   bodyLen = WriteRaw(span, bodyStart); }

        var hdr = _out.AsSpan(p, Proto.StripHeaderBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[..2], (ushort)x);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[2..4], (ushort)y);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[4..6], (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[6..8], (ushort)h);
        hdr[8] = mode;
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[9..13], (uint)bodyLen);

        TotalStrips++;
        if (mode == Proto.EncRaw) ModeCountsRaw++;
        if (mode == Proto.EncSolid) ModeCounts0++;

        return bodyStart + bodyLen;
    }

    /// <summary>
    /// One pass that gathers everything the size estimates need: whether the
    /// strip is flat, how many distinct colours it holds (abandoned past 16,
    /// where the palette modes stop being applicable), and how many runs it
    /// would take. Doing this once and writing only the winner avoids encoding
    /// the same strip five times to compare.
    /// </summary>
    private void Analyse(ReadOnlySpan<ushort> px, out bool allEqual, out int nPal, out int runs)
    {
        ushort first = px[0];
        allEqual = true;
        int n = 0;
        runs = 0;

        ushort runColour = first;
        int runLen = 0;

        for (int i = 0; i < px.Length; i++)
        {
            ushort c = px[i];
            if (c != first) allEqual = false;

            if (n >= 0)
            {
                bool found = false;
                for (int k = 0; k < n; k++)
                    if (_pal[k] == c) { found = true; break; }
                if (!found)
                {
                    if (n == 16) n = -1;        // too many; palette modes are out
                    else _pal[n++] = c;
                }
            }

            if (i == 0) { runColour = c; runLen = 1; }
            else if (c == runColour && runLen < 255) runLen++;
            else
            {
                runs++;
                runColour = c;
                runLen = 1;
            }
        }
        if (runLen > 0) runs++;
        nPal = n < 0 ? 0 : n;   // 0 means "not usable", callers test for > 0
    }

    private int WriteSolid(ReadOnlySpan<ushort> px, int at)
    {
        // Stored values are already byte-swapped, so writing them
        // little-endian emits the panel's native order. Same trick throughout.
        BinaryPrimitives.WriteUInt16LittleEndian(_out.AsSpan(at, 2), px[0]);
        return 2;
    }

    private int WriteRaw(ReadOnlySpan<ushort> px, int at)
    {
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(px);
        bytes.CopyTo(_out.AsSpan(at, bytes.Length));
        return bytes.Length;
    }

    private int WriteRle(ReadOnlySpan<ushort> px, int at)
    {
        int p = at;
        int i = 0;
        while (i < px.Length)
        {
            ushort c = px[i];
            int n = 1;
            while (i + n < px.Length && px[i + n] == c && n < 255) n++;
            _out[p++] = (byte)n;
            BinaryPrimitives.WriteUInt16LittleEndian(_out.AsSpan(p, 2), c);
            p += 2;
            i += n;
        }
        return p - at;
    }

    private int WritePal1(ReadOnlySpan<ushort> px, int nPal, int at)
    {
        int p = at;
        // Always emit two entries even for a single-colour palette, so the
        // decoder's index is unconditionally valid.
        BinaryPrimitives.WriteUInt16LittleEndian(_out.AsSpan(p, 2), _pal[0]); p += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(_out.AsSpan(p, 2), nPal > 1 ? _pal[1] : _pal[0]); p += 2;

        int bytes = (px.Length + 7) >> 3;
        _out.AsSpan(p, bytes).Clear();
        for (int i = 0; i < px.Length; i++)
            if (nPal > 1 && px[i] == _pal[1])
                _out[p + (i >> 3)] |= (byte)(0x80 >> (i & 7));
        return (p - at) + bytes;
    }

    private int WritePal4(ReadOnlySpan<ushort> px, int nPal, int at)
    {
        int p = at;
        _out[p++] = (byte)nPal;
        for (int k = 0; k < nPal; k++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(_out.AsSpan(p, 2), _pal[k]);
            p += 2;
        }

        int bytes = (px.Length + 1) >> 1;
        _out.AsSpan(p, bytes).Clear();
        for (int i = 0; i < px.Length; i++)
        {
            int idx = 0;
            for (int k = 0; k < nPal; k++)
                if (_pal[k] == px[i]) { idx = k; break; }
            if ((i & 1) == 0) _out[p + (i >> 1)] |= (byte)(idx << 4);
            else              _out[p + (i >> 1)] |= (byte)idx;
        }
        return (p - at) + bytes;
    }
}
