using System.Buffers.Binary;
using System.Diagnostics;

namespace CydMonitor;

/// <summary>
/// Codes the film rectangle (see TileEncoder.FilmActive) for the FILM datagrams, cut into bands of
/// up to 4 tile rows (64 px) by up to 25 tiles (400 px), each band one standalone 4:2:0 JPEG scan
/// with the film's own tables (<see cref="Tables"/>, sent to the panel as MSG_FILMTABLES).
/// Standalone, so the panel can decode band against band on both of its cores; one scan per band
/// instead of one per 16-px strip, which is what made the per-datagram JPEGs cost the panel
/// ~0.5 us a pixel (measured 26.11: esp_new_jpeg does a 400x64 band in 6 ms).
///
/// Only the bands something changed in go out (27.11: the rectangle now covers the whole player,
/// still background included, and the panel's decoders have no time to spare), plus bands a lost
/// or refused datagram belonged to, plus - every third frame - one unchanged band in turn, so the
/// panel's copy of a still band is never only as good as one set of datagrams.
///
/// Bands are coded in parallel, each with an encoder of its own (an encoder keeps per-scan state).
/// A band whose scan would not fit the panel's buffer (Proto.FilmScanMax) is left out of that
/// frame: the panel keeps the previous picture there until the next frame.
/// </summary>
internal sealed class FilmCoder
{
    private readonly JpegEncoder[] _enc = new JpegEncoder[Proto.FilmMaxBands];
    private readonly byte[][] _scan = new byte[Proto.FilmMaxBands][];
    private readonly int[] _len = new int[Proto.FilmMaxBands];
    private readonly bool[] _send = new bool[Proto.FilmMaxBands];
    private readonly bool[] _owed = new bool[Proto.FilmMaxBands];
    private readonly (int Tx, int Ty, int Tw, int Th)[] _bands = new (int, int, int, int)[Proto.FilmMaxBands];
    private readonly bool[] _half = new bool[Proto.FilmMaxBands];
    // A film this large (tiles; the whole screen is 1400) goes at half resolution: the panel decodes
    // a quarter of the pixels and doubles them (27.11: full screen ran at ~10 fps, the decoders
    // could not do more). Was 800: a video in a browser window (~900 tiles) went at half resolution
    // and its text was unreadable (27.11, "tragiczna jakosc") - now only a (near) full-screen film.
    private const int HalfFromTiles = 1200;
    private readonly byte[] _halfRgb = new byte[Proto.W / 2 * (Proto.H / 2) * 3];
    private readonly byte[] _body = new byte[Proto.DgMaxBytes];
    private readonly ParallelOptions _par = new() { MaxDegreeOfParallelism = 3 };
    private (int Tx, int Ty, int Tw, int Th) _layout = (-1, 0, 0, 0);
    private int _refreshNext, _refreshTick;
    private ushort _frame;

    public FilmCoder(int quality)
    {
        for (int i = 0; i < _enc.Length; i++)
        {
            _enc[i] = new JpegEncoder(quality);
            // EncodeScan checks the limit per MCU, so leave room for one more past it.
            _scan[i] = new byte[Proto.FilmScanMax + 4096];
        }
    }

    public int Quality => _enc[0].Quality;

    /// <summary>
    /// While the view moves (a zoom, a pan): the half-size picture is softened before coding. A
    /// zoomed desktop is fine text, its JPEG came out so large that the panel's decoding budget let
    /// only ~10 frames a second through (27.11, "zoom sie zacina"); the sharp picture follows as
    /// tiles once the view settles.
    /// </summary>
    public bool Fast { get; set; }
    private readonly byte[] _blurTmp = new byte[Proto.W / 2 * (Proto.H / 2) * 3];

    /// <summary>One [1 2 1] pass each way over a part of the half-size picture.</summary>
    private void Soften(int hx0, int hy0, int hx1, int hy1)
    {
        int stride = Proto.W / 2 * 3;
        for (int y = hy0; y < hy1; y++)
        {
            int row = y * stride;
            for (int x = hx0; x < hx1; x++)
            {
                int o = row + 3 * x, l = row + 3 * Math.Max(hx0, x - 1), r = row + 3 * Math.Min(hx1 - 1, x + 1);
                for (int c = 0; c < 3; c++)
                    _blurTmp[o + c] = (byte)((_halfRgb[l + c] + 2 * _halfRgb[o + c] + _halfRgb[r + c] + 2) >> 2);
            }
        }
        for (int y = hy0; y < hy1; y++)
        {
            int row = y * stride, up = Math.Max(hy0, y - 1) * stride, dn = Math.Min(hy1 - 1, y + 1) * stride;
            for (int x = hx0; x < hx1; x++)
            {
                int o = 3 * x;
                for (int c = 0; c < 3; c++)
                    _halfRgb[row + o + c] = (byte)((_blurTmp[up + o + c] + 2 * _blurTmp[row + o + c] + _blurTmp[dn + o + c] + 2) >> 2);
            }
        }
    }

    /// <summary>The film's DQT + DHT segments (MSG_FILMTABLES); the same for every band.</summary>
    public byte[] Tables => _enc[0].Tables;

    // For the diagnostics line.
    public long Frames, Bands, Bytes, Datagrams, Oversize, Skipped, Throttled;
    public double LastEncodeMs, MaxEncodeMs, LastCostUs;

    // The panel's decoding cost model (esp_new_jpeg, measured 26.11 on one core without load:
    // 400x448 q70 23 KB in 34.7 ms, q85 36 KB in 41.8 ms -> ~0.12 us a pixel + ~0.55 us a byte)
    // and its budget: two cores, with WiFi, the tiles and the LCD's refills taking their share
    // (27.11: ~4.1 Mpx/s at q70 with both cores at 90-95%).
    private const double CostUsPerPixel = 0.12;
    private const double CostUsPerByte  = 0.55;
    /// <summary>Decoding time the panel may spend on film per second, in single-core-unloaded microseconds.</summary>
    public double BudgetUsPerSecond { get; set; } = 1_100_000;
    private long _nextAllowed;

    /// <summary>
    /// Codes the bands of the rectangle (in tiles) that have to go from <paramref name="rgb"/>
    /// (FrameProcessor.SoftRgb) and queues their datagrams: all of them with <paramref name="all"/>
    /// (a new rectangle, a repaint), otherwise those <paramref name="changed"/> says moved (tx, ty,
    /// tw, th in tiles) and those owed. The last datagram carries FRAME_END when
    /// <paramref name="endsFrame"/>. Returns the bytes queued.
    /// </summary>
    public int Submit(byte[] rgb, int tx0, int ty0, int tw, int th, UdpEngine engine, bool endsFrame,
                      bool all, Func<int, int, int, int, bool> changed)
    {
        // Band layout: rows of FilmBandHTiles, each split into as few equal columns as keep a
        // band within FilmMaxWTiles. The same rectangle always gives the same bands, so band i
        // stays on the same place - and on the same panel core - from frame to frame.
        int n = 0;
        bool halfMode = tw * th >= HalfFromTiles;
        if (halfMode)
        {
            // Half resolution: bands as wide as the rectangle (the panel decodes 400 px), of an
            // even number of tiles each way (the half-size scan has whole 16-px blocks); an odd
            // last column or row goes at full resolution.
            int ew = tw & ~1;
            for (int r = 0; r < th && n < Proto.FilmMaxBands; r += Proto.FilmBandHTiles)
            {
                int bh = Math.Min(Proto.FilmBandHTiles, th - r);
                int eh = bh & ~1;
                if (eh > 0 && ew > 0) { _half[n] = true; _bands[n++] = (tx0, ty0 + r, ew, eh); }
                if (eh < bh && n < Proto.FilmMaxBands) { _half[n] = false; _bands[n++] = (tx0, ty0 + r + eh, Math.Min(tw, Proto.FilmMaxWTiles), 1); }
                if (eh < bh && tw > Proto.FilmMaxWTiles && n < Proto.FilmMaxBands) { _half[n] = false; _bands[n++] = (tx0 + Proto.FilmMaxWTiles, ty0 + r + eh, tw - Proto.FilmMaxWTiles, 1); }
                if (ew < tw && eh > 0 && n < Proto.FilmMaxBands) { _half[n] = false; _bands[n++] = (tx0 + ew, ty0 + r, 1, eh); }
            }
            // The half-size picture of the rectangle, 2 x 2 averaged.
            int hw = Proto.W / 2;
            for (int y = ty0 * Proto.TileH / 2; y < (ty0 + th) * Proto.TileH / 2; y++)
            {
                int s0 = (2 * y) * Proto.W * 3, s1 = s0 + Proto.W * 3, d = y * hw * 3;
                for (int x = tx0 * Proto.TileW / 2; x < (tx0 + tw) * Proto.TileW / 2; x++)
                {
                    int a = s0 + 6 * x, b2 = s1 + 6 * x, o = d + 3 * x;
                    for (int c = 0; c < 3; c++)
                        _halfRgb[o + c] = (byte)((rgb[a + c] + rgb[a + 3 + c] + rgb[b2 + c] + rgb[b2 + 3 + c] + 2) >> 2);
                }
            }
            if (Fast)
            {
                int hx0 = tx0 * Proto.TileW / 2, hy0 = ty0 * Proto.TileH / 2;
                int hx1 = (tx0 + tw) * Proto.TileW / 2, hy1 = (ty0 + th) * Proto.TileH / 2;
                Soften(hx0, hy0, hx1, hy1);
                Soften(hx0, hy0, hx1, hy1);
            }
        }
        else
        {
            int cols = (tw + Proto.FilmMaxWTiles - 1) / Proto.FilmMaxWTiles;
            for (int r = 0; r < th && n < Proto.FilmMaxBands; r += Proto.FilmBandHTiles)
            {
                int bh = Math.Min(Proto.FilmBandHTiles, th - r);
                int done = 0;
                for (int c = 0; c < cols && n < Proto.FilmMaxBands; c++)
                {
                    int bw = (tw - done) / (cols - c);
                    _half[n] = false;
                    _bands[n++] = (tx0 + done, ty0 + r, bw, bh);
                    done += bw;
                }
            }
        }
        if (_layout != (tx0, ty0, tw, th))
        {
            // Another rectangle: band i is somewhere else now, nothing owed carries over.
            _layout = (tx0, ty0, tw, th);
            all = true;
            Array.Clear(_owed);
        }

        uint lost = engine.TakeFilmLost();
        int count = 0;
        for (int i = 0; i < n; i++)
        {
            var b = _bands[i];
            _send[i] = all || _owed[i] || ((lost >> i) & 1) != 0 || changed(b.Tx, b.Ty, b.Tw, b.Th);
            _owed[i] = false;
            if (_send[i]) count++;
        }
        if (count < n && ++_refreshTick >= 3)
        {
            _refreshTick = 0;
            for (int k = 0; k < n; k++)
            {
                int i = (_refreshNext + k) % n;
                if (_send[i]) continue;
                _send[i] = true;
                count++;
                _refreshNext = i + 1;
                break;
            }
        }
        Skipped += n - count;
        if (count == 0) return 0;

        // The panel's decoders can take only so much: past that, it used to drop bands of its own
        // accord, unevenly and band by band (27.11: jerky motion, bands of two frames side by
        // side at fast scene changes). Here the cost of the frame is estimated and, when it would
        // overrun the budget, the whole frame waits for the next capture - its bands are owed, so
        // nothing that changed is lost - which spaces the frames evenly instead.
        long now = Stopwatch.GetTimestamp();
        if (!all && now < _nextAllowed)
        {
            for (int i = 0; i < n; i++) if (_send[i]) _owed[i] = true;
            Throttled++;
            return 0;
        }

        long t0 = Stopwatch.GetTimestamp();
        Parallel.For(0, n, _par, i =>
        {
            if (!_send[i]) { _len[i] = 0; return; }
            var b = _bands[i];
            _len[i] = _half[i]
                ? _enc[i].EncodeScan(_halfRgb, Proto.W / 2 * 3, b.Tx * Proto.TileW / 2, b.Ty * Proto.TileH / 2,
                                     b.Tw * Proto.TileW / 2, b.Th * Proto.TileH / 2, _scan[i], 0, Proto.FilmScanMax)
                : _enc[i].EncodeScan(rgb, Proto.W * 3, b.Tx * Proto.TileW, b.Ty * Proto.TileH,
                                     b.Tw * Proto.TileW, b.Th * Proto.TileH, _scan[i], 0, Proto.FilmScanMax);
        });
        LastEncodeMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        if (LastEncodeMs > MaxEncodeMs) MaxEncodeMs = LastEncodeMs;

        // Which datagram is the last one, for FRAME_END; which bands the frame has, for the
        // panel; and what decoding them will cost it.
        int lastBand = -1;
        ushort mask = 0;
        double costUs = 0;
        for (int i = 0; i < n; i++)
        {
            if (!_send[i] || _len[i] <= 0) continue;
            lastBand = i;
            mask |= (ushort)(1 << i);
            costUs += _bands[i].Tw * _bands[i].Th * Proto.TileW * Proto.TileH * CostUsPerPixel / (_half[i] ? 4 : 1) + _len[i] * CostUsPerByte;
        }
        _nextAllowed = now + (long)(costUs / BudgetUsPerSecond * Stopwatch.Frequency);
        LastCostUs = costUs;

        _frame++;
        int bytes = 0;
        for (int i = 0; i < n; i++)
        {
            if (!_send[i]) continue;
            int len = _len[i];
            if (len <= 0) { Oversize++; continue; }
            var b = _bands[i];
            int frags = (len + Proto.FilmFragBytes - 1) / Proto.FilmFragBytes;
            for (int f = 0; f < frags; f++)
            {
                int off = f * Proto.FilmFragBytes;
                int part = Math.Min(Proto.FilmFragBytes, len - off);
                var d = _body.AsSpan();
                BinaryPrimitives.WriteUInt16LittleEndian(d, _frame);
                d[2] = (byte)i;
                d[3] = (byte)f;
                d[4] = (byte)frags;
                d[5] = (byte)b.Tx; d[6] = (byte)b.Ty; d[7] = (byte)b.Tw; d[8] = (byte)b.Th;
                BinaryPrimitives.WriteUInt16LittleEndian(d.Slice(9, 2), (ushort)len);
                BinaryPrimitives.WriteUInt16LittleEndian(d.Slice(11, 2), mask);
                _scan[i].AsSpan(off, part).CopyTo(d.Slice(Proto.FilmHdrBytes - 8));
                int bodyLen = Proto.FilmHdrBytes - 8 + part;
                // Refused (the film queue is full): the panel will not get this band whole, so it
                // goes again next frame whatever it shows by then.
                if (!engine.SubmitFilm(d[..bodyLen], endsFrame && i == lastBand && f == frags - 1, _half[i]))
                    _owed[i] = true;
                bytes += 8 + bodyLen;
                Datagrams++;
            }
            Bands++;
        }
        Frames++;
        Bytes += bytes;
        return bytes;
    }
}
