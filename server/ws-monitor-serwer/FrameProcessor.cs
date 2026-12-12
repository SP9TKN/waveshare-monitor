namespace CydMonitor;

/// <summary>
/// Turns captured BGRA into the panel's pixel format, applying the picture
/// controls on the way.
///
/// This is where "contrast" and "gamma" actually happen. The ILI9341 has no
/// contrast register — unlike a desktop monitor there is no hardware control to
/// forward a DDC/CI request to — so the only place the transfer curve can be
/// changed is while the pixels are still 8 bits per channel, here. Brightness
/// is the opposite case and is handled on the device instead, by the backlight
/// PWM: dimming with light loses no colour resolution, whereas scaling the
/// pixel values would throw away the low end of every channel.
///
/// Output is stored byte-swapped: each ushort holds an RGB565 value whose
/// halves are already in the order the panel's SPI stream wants. Writing such
/// a value out little-endian therefore emits panel-native bytes, and a run of
/// them can be memcpy'd to the wire, which is what lets the firmware DMA
/// straight from the socket buffer without touching a single pixel. See the
/// endianness note in protocol.h.
/// </summary>
internal sealed unsafe class FrameProcessor
{
    // Ordered 4x4 Bayer. Quantising 24-bit colour to 5/6/5 throws away 3 bits
    // of red and blue, which shows up as hard contour rings across any gradient
    // — a desktop wallpaper or a window's title bar makes them obvious.
    // Perturbing each pixel by a repeating sub-threshold pattern converts those
    // rings into a fine texture the eye integrates away at this pixel density.
    private static readonly int[] Bayer =
    [
         0,  8,  2, 10,
        12,  4, 14,  6,
         3, 11,  1,  9,
        15,  7, 13,  5,
    ];

    private readonly byte[] _lut = new byte[256];
    private int _contrast;
    private int _gamma = 100;
    private int _sharpen;

    // Holds R,G,B (in that order per pixel) after the contrast/gamma LUT but
    // before sharpening or dithering — the intermediate a sharpen pass needs
    // to read neighbouring pixels from, which the single-pass-per-pixel loop
    // below can't do directly against the source (that's packed BGRA, and by
    // the time a neighbour is read it may not have been LUT'd yet).
    private readonly byte[] _lutRgb = new byte[Proto.W * Proto.H * 3];

    // Only what changed is made again (6.12, the user: the server took 30% of the processor). The
    // last source is kept, and each row is compared with it: the span from its first to its last
    // changed pixel goes through both passes, the rest of the picture is already right in dst and in
    // SoftRgb from the frames before. Measured on the mirror: a desktop where only a waterfall and a
    // clock move, and this was 40% of the frame loop's time with every pixel done every frame.
    // Anything that alters the output another way - a picture setting, or the session drawing into
    // dst or SoftRgb after this (bubbles, a turned picture) - calls Invalidate, and the next frame is
    // made whole.
    private readonly uint[] _lastSrc = new uint[Proto.W * Proto.H];
    private readonly int[] _spanLo = new int[Proto.H], _spanHi = new int[Proto.H];
    private ushort[]? _lastDst;
    private volatile int _gen;       // bumped by Invalidate (any thread)
    private int _genDone = -1;       // the _gen the frame in dst was made for

    /// <summary>The next <see cref="Process"/> does every pixel again.</summary>
    public void Invalidate() => Interlocked.Increment(ref _gen);

    // Areas drawn over after Process (Redo): per row, the span the next Process makes again from the source.
    private readonly int[] _redoLo = new int[Proto.H], _redoHi = new int[Proto.H];
    private bool _redoAny;

    /// <summary>
    /// The next <see cref="Process"/> makes <paramref name="r"/> again from the source, changed or not:
    /// the session drew into dst and SoftRgb there (a scanner bubble). Frame-loop thread only. A bubble
    /// on show for seconds every so often had every frame made whole again (6.12).
    /// </summary>
    public void Redo(System.Drawing.Rectangle r)
    {
        int x0 = Math.Max(0, r.Left), x1 = Math.Min(Proto.W - 1, r.Right - 1);
        int y0 = Math.Max(0, r.Top), y1 = Math.Min(Proto.H - 1, r.Bottom - 1);
        if (x0 > x1 || y0 > y1) return;
        for (int y = y0; y <= y1; y++)
        {
            if (x0 < _redoLo[y]) _redoLo[y] = x0;
            if (x1 > _redoHi[y]) _redoHi[y] = x1;
        }
        _redoAny = true;
    }

    public bool Dither
    {
        get => _dither;
        set { _dither = value; Invalidate(); }
    }
    private volatile bool _dither = true;

    /// <summary>
    /// The last frame after contrast/gamma but before sharpening, dithering or
    /// quantisation to RGB565: 8 bits per channel, R,G,B, <see
    /// cref="Proto.W"/>*3 bytes per row. This is what JPEG strips are coded
    /// from. Sharpening is for text on a small screen; applied ahead of JPEG
    /// it adds halos the codec can't represent at a sane quality, and they
    /// come out as ringing around every edge of a moving picture.
    /// </summary>
    public byte[] SoftRgb => _lutRgb;

    /// <summary>The 8-bit curve (contrast, gamma, brightness): for pixels drawn by the panel itself (the waterfall).</summary>
    public byte[] Lut => _lut;

    public int Contrast
    {
        get => _contrast;
        set { _contrast = Math.Clamp(value, -64, 64); BuildLut(); }
    }

    public int Gamma
    {
        get => _gamma;
        set { _gamma = Math.Clamp(value, 50, 300); BuildLut(); }
    }

    /// <summary>
    /// 10..100 %: the picture scaled down, for a panel whose backlight is only on or off (the
    /// Waveshare 7", 27.11) - it costs the low end of every channel, but there is no other way.
    /// </summary>
    public int Brightness
    {
        get => _bright;
        set { _bright = Math.Clamp(value, 10, 100); BuildLut(); }
    }
    private int _bright = 100;

    /// <summary>
    /// 0..100. Unsharp masking: each pixel is pushed further away from a
    /// blur of its four neighbours, by this much. Exists because the GPU
    /// downscale (mip chain + trilinear, see DuplicationSource) is a smooth
    /// filter chosen specifically to avoid aliasing on a 6x+ reduction —
    /// which costs some perceived sharpness that a cheap desktop monitor's
    /// own scaler would usually claw back with exactly this kind of filter.
    /// 0 skips the second pass entirely rather than running it with a
    /// no-op amount, so leaving this off costs nothing.
    /// </summary>
    public int Sharpen
    {
        get => _sharpen;
        set { _sharpen = Math.Clamp(value, 0, 100); Invalidate(); }
    }

    public FrameProcessor()
    {
        Array.Fill(_redoLo, Proto.W);
        Array.Fill(_redoHi, -1);
        BuildLut();
    }

    // Rebuilt from the inbound reader thread while the frame loop may be
    // reading it. A torn read costs at most one frame drawn with a mix of the
    // old and new curve, and every setting that calls this also forces a full
    // repaint immediately afterwards, so the mixed frame is overwritten before
    // anyone can see it. Locking the hot loop against a 256-byte table rebuild
    // would cost more than the defect.
    private void BuildLut()
    {
        // The usual photo-editing contrast curve: pivot around mid-grey and
        // scale the distance from it. The -255..255 form is what the factor
        // expression below is defined for, so the protocol's -64..64 (a range
        // that fits a menu with a sane step size) is widened by 4.
        double c = Math.Clamp(_contrast * 4, -255, 255);
        double factor = (259.0 * (c + 255.0)) / (255.0 * (259.0 - c));
        double exp = 100.0 / _gamma;

        for (int i = 0; i < 256; i++)
        {
            double v = factor * (i - 128.0) + 128.0;
            v = Math.Clamp(v, 0, 255) / 255.0;
            v = Math.Pow(v, exp) * _bright / 100.0;
            _lut[i] = (byte)Math.Clamp((int)Math.Round(v * 255.0), 0, 255);
        }
        Invalidate();
    }

    /// <param name="src">BGRA, <see cref="Proto.W"/> x <see cref="Proto.H"/>, top row first.</param>
    /// <param name="dst">Receives byte-swapped RGB565, same dimensions.</param>
    public void Process(uint* src, ushort[] dst)
    {
        const int W = Proto.W, H = Proto.H;

        // Which part of each row changed since the frame dst holds: [_spanLo, _spanHi], empty when
        // lo > hi. Everything, the first time and after Invalidate.
        int gen = _gen;
        bool whole = gen != _genDone || !ReferenceEquals(dst, _lastDst);
        _genDone = gen;
        _lastDst = dst;
        bool any = false;
        bool redo = _redoAny;
        _redoAny = false;
        fixed (uint* last = _lastSrc)
        {
            for (int y = 0; y < H; y++)
            {
                var now = new ReadOnlySpan<uint>(src + y * W, W);
                var was = new Span<uint>(last + y * W, W);
                int lo = whole ? 0 : now.CommonPrefixLength(was), hi = -1;
                if (lo < W)
                {
                    hi = W - 1;
                    if (!whole) while (now[hi] == was[hi]) hi--;
                    now.Slice(lo, hi - lo + 1).CopyTo(was.Slice(lo));
                }
                // Drawn over since the last frame (Redo): made again from the source there as well.
                if (redo && _redoLo[y] <= _redoHi[y])
                {
                    lo = Math.Min(lo, _redoLo[y]);
                    hi = Math.Max(hi, _redoHi[y]);
                    _redoLo[y] = W;
                    _redoHi[y] = -1;
                }
                _spanLo[y] = lo;
                _spanHi[y] = hi;
                if (lo <= hi) any = true;
            }
        }
        if (!any) return;

        // Pass 1: contrast/gamma only, into the 8-bit-per-channel
        // intermediate. Split out from the original single-pass loop
        // because pass 2 (sharpen) needs a pixel's already-LUT'd neighbours,
        // which aren't available yet while still walking the raw BGRA source.
        fixed (byte* lut = _lut)
        fixed (byte* rgb = _lutRgb)
        {
            for (int y = 0; y < H; y++)
            {
                uint* sRow = src + y * W;
                byte* rgbRow = rgb + y * W * 3;
                for (int x = _spanLo[y], xEnd = _spanHi[y]; x <= xEnd; x++)
                {
                    uint p = sRow[x];
                    int o = x * 3;
                    rgbRow[o]     = lut[(int)((p >> 16) & 0xFF)];   // R
                    rgbRow[o + 1] = lut[(int)((p >> 8) & 0xFF)];    // G
                    rgbRow[o + 2] = lut[(int)(p & 0xFF)];           // B
                }
            }
        }

        // Pass 2: sharpen (if on), dither (if on), quantise to RGB565.
        fixed (ushort* dp = dst)
        fixed (byte* rgb = _lutRgb)
        fixed (int* bayer = Bayer)
        {
            bool dither = Dither;
            // User-requested, twice now: first 3x over the original 0..1
            // mapping, then still more on top of that — 4.5x total, so 100
            // means amount=4.5 (each pixel pushed four and a half times its
            // own distance from the local blur).
            double amount = _sharpen / 100.0 * 4.5;
            bool sharpen = _sharpen > 0;

            for (int y = 0; y < H; y++)
            {
                // The pixels whose result can have changed: the row's own span, and with sharpening
                // also the spans of the rows above and below, one pixel wider (the blur's neighbours).
                int xFrom = _spanLo[y], xTo = _spanHi[y];
                if (sharpen)
                {
                    if (y > 0) { xFrom = Math.Min(xFrom, _spanLo[y - 1]); xTo = Math.Max(xTo, _spanHi[y - 1]); }
                    if (y < H - 1) { xFrom = Math.Min(xFrom, _spanLo[y + 1]); xTo = Math.Max(xTo, _spanHi[y + 1]); }
                    if (xFrom > xTo) continue;
                    xFrom = Math.Max(0, xFrom - 1);
                    xTo = Math.Min(W - 1, xTo + 1);
                }
                if (xFrom > xTo) continue;

                byte* rgbRow = rgb + y * W * 3;
                byte* rgbUp = rgb + Math.Max(0, y - 1) * W * 3;
                byte* rgbDown = rgb + Math.Min(H - 1, y + 1) * W * 3;
                ushort* dRow = dp + y * W;
                int* bRow = bayer + ((y & 3) << 2);

                for (int x = xFrom; x <= xTo; x++)
                {
                    int o = x * 3;
                    int r = rgbRow[o], g = rgbRow[o + 1], b = rgbRow[o + 2];

                    if (sharpen)
                    {
                        int xl = Math.Max(0, x - 1) * 3, xr = Math.Min(W - 1, x + 1) * 3;
                        // Cheap 4-neighbour (not full 3x3) blur estimate —
                        // plenty for an amount that's tuned by eye on a
                        // 320x240 panel, and a quarter of the reads.
                        int rB = (rgbRow[xl] + rgbRow[xr] + rgbUp[o] + rgbDown[o]) >> 2;
                        int gB = (rgbRow[xl + 1] + rgbRow[xr + 1] + rgbUp[o + 1] + rgbDown[o + 1]) >> 2;
                        int bB = (rgbRow[xl + 2] + rgbRow[xr + 2] + rgbUp[o + 2] + rgbDown[o + 2]) >> 2;
                        r = (int)Math.Clamp(r + amount * (r - rB), 0, 255);
                        g = (int)Math.Clamp(g + amount * (g - gB), 0, 255);
                        b = (int)Math.Clamp(b + amount * (b - bB), 0, 255);
                    }

                    int r5, g6, b5;
                    if (dither)
                    {
                        int t = bRow[x & 3];
                        // Red and blue lose 3 bits, green loses 2, so the
                        // perturbation each channel needs differs: up to 7 for
                        // the 5-bit channels, up to 3 for the 6-bit one.
                        r5 = Math.Min(31, (r + (t >> 1)) >> 3);
                        g6 = Math.Min(63, (g + (t >> 2)) >> 2);
                        b5 = Math.Min(31, (b + (t >> 1)) >> 3);
                    }
                    else
                    {
                        r5 = r >> 3;
                        g6 = g >> 2;
                        b5 = b >> 3;
                    }

                    int c565 = (r5 << 11) | (g6 << 5) | b5;
                    dRow[x] = (ushort)(((c565 & 0xFF) << 8) | (c565 >> 8));
                }
            }
        }
    }
}
