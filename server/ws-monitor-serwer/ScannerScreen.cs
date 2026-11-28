using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Net.Http;
using System.Text.Json;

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
    private const int SpecTop = 8, SpecH = 38;            // the spectrum line, above the waterfall
    private const int WaterTop = 48;
    private const int WaterW = Proto.W - LeftW - 16;      // 480
    private const int WaterH = PanelH - WaterTop;         // 176

    private sealed class Radio
    {
        public string State = "", Mode = "";
        public long Hz;
        public int Dbm = -140, Mem = -1, Bw, Sql;
        public bool Muted, Seen;
        public byte[] Spectrum = Array.Empty<byte>();
        public long SpecCenter, SpecVfo, SpecSpan;
        // The waterfall kept here too, for when the server draws it (portrait): a ring of rows, ARGB.
        public readonly int[] Water = new int[WaterW * WaterH];
        public int WaterTop;
    }

    /// <summary>
    /// The panel scrolls the waterfall itself (MSG_WFLINE); false in portrait, where the picture
    /// reaches it turned and scaled: the waterfall is then drawn here, into the screen.
    /// </summary>
    public static volatile bool PanelWaterfall = true;

    private static readonly Radio[] _r = { new(), new() };
    private static readonly object Lock = new();
    private static readonly Dictionary<int, string> _names = new();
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
    private static readonly int[] Palette = MakePalette();
    // New waterfall rows for the panel (it scrolls the waterfall itself): radio, RGB565 big-endian.
    private static readonly System.Collections.Concurrent.ConcurrentQueue<(int Radio, byte[] Row)> _rows = new();

    /// <summary>The waterfall of radio n on the canvas: the panel draws there, the canvas stays black.</summary>
    public static Rectangle WaterRect(int n) => new(LeftW, n * PanelH + WaterTop, WaterW, WaterH);

    /// <summary>The next waterfall row to send, if any (none on the buffer page).</summary>
    public static bool TakeRow(out int radio, out byte[] row)
    {
        if (!_bufMode && PanelWaterfall && _rows.TryDequeue(out var r)) { radio = r.Radio; row = r.Row; return true; }
        if (_bufMode || !PanelWaterfall) _rows.Clear();
        radio = 0; row = Array.Empty<byte>();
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
            // A feed opened without the spectrum: closed, so the next one asks for it.
            if (!_feedWidmo) try { _feed?.Dispose(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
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

    private static bool WantedWidmo() { lock (Lock) return Environment.TickCount64 - _wantTick < 5000; }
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
                using var resp = Http.GetAsync($"{Web}/api/zdarzenia{(widmo ? "?widmo=1" : "")}", HttpCompletionOption.ResponseHeadersRead, cts.Token).Result;
                using var stream = resp.Content.ReadAsStream();
                lock (Lock) { _feed = stream; _feedWidmo = widmo; }
                using var reader = new StreamReader(stream);
                string ev = "";
                while (WantedAny() && (WantedWidmo() == widmo))
                {
                    string? line = reader.ReadLine();
                    if (line is null) break;
                    if (line.StartsWith("event: ", StringComparison.Ordinal)) ev = line[7..];
                    else if (line.StartsWith("data: ", StringComparison.Ordinal)) Handle(ev, line[6..]);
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

    private static void LoadNames()
    {
        try
        {
            using var doc = JsonDocument.Parse(Quick.GetStringAsync($"{Web}/api/kanaly").Result);
            lock (Lock)
            {
                _names.Clear();
                foreach (var k in doc.RootElement.GetProperty("kanaly").EnumerateArray())
                    _names[k.GetProperty("id").GetInt32()] = k.GetProperty("nazwa").GetString() ?? "";
                foreach (var r in doc.RootElement.GetProperty("radia").EnumerateArray())
                {
                    int id = r.GetProperty("id").GetInt32();
                    if (id >= 0 && id < Radios) _radioNames[id] = r.GetProperty("nazwa").GetString() ?? _radioNames[id];
                }
            }
        }
        catch (Exception e) when (e is HttpRequestException or AggregateException or JsonException or KeyNotFoundException or InvalidOperationException or TaskCanceledException) { }
    }

    private static string ChannelName(Radio d) =>
        !_oxide ? "OXIDE WYŁ." : d.Mem >= 0 && _names.TryGetValue(d.Mem, out var nm) && nm.Length > 0 ? nm : "VFO";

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
                        d.Hz = r.TryGetProperty("hz", out var hz) ? hz.GetInt64() : 0;
                        d.Mode = r.TryGetProperty("tryb", out var m) ? m.GetString() ?? "" : "";
                        d.Dbm = r.TryGetProperty("dbm", out var db) ? db.GetInt32() : -140;
                        d.Mem = r.TryGetProperty("mem", out var mem) && mem.ValueKind == JsonValueKind.Number ? mem.GetInt32() : -1;
                        d.Muted = r.TryGetProperty("cisza", out var c) && c.ValueKind == JsonValueKind.True;
                        d.Bw = r.TryGetProperty("bw", out var bw) ? bw.GetInt32() : 0;
                        d.Sql = r.TryGetProperty("sql", out var sql) ? sql.GetInt32() : 0;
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
            int r = root.GetProperty("r").GetInt32();
            if (r < 0 || r >= Radios) return;
            var bins = Convert.FromBase64String(root.GetProperty("d").GetString() ?? "");
            if (bins.Length == 0) return;
            lock (Lock)
            {
                var d = _r[r];
                d.Spectrum = bins;
                d.SpecCenter = root.GetProperty("c").GetInt64();
                d.SpecVfo = root.GetProperty("v").GetInt64();
                d.SpecSpan = root.GetProperty("s").GetInt64();
                // The filter's pass band, lighter down the waterfall, its edges as thin lines.
                var (f0, f1) = PassBand(d, WaterW);
                var rgb565 = new byte[WaterW * 2];
                d.WaterTop = (d.WaterTop + WaterH - 1) % WaterH;
                int ring = d.WaterTop * WaterW;
                for (int x = 0; x < WaterW; x++)
                {
                    int c = Palette[bins[x * bins.Length / WaterW]];
                    if (x == f0 || x == f1) c = Blend(c, 0xC8C8C8, 150);
                    else if (x > f0 && x < f1) c = Blend(c, 0xFFFFFF, 60);
                    d.Water[ring + x] = c;
                    int v = ((c >> 8) & 0xF800) | ((c >> 5) & 0x07E0) | ((c >> 3) & 0x001F);
                    rgb565[2 * x] = (byte)(v >> 8);
                    rgb565[2 * x + 1] = (byte)v;
                }
                if (_rows.Count < 64) _rows.Enqueue((r, rgb565));
            }
            if (!_bufMode) _version++;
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

    /// <summary>A channel found: which radio, the channel, when (TickCount64).</summary>
    public sealed record PopInfo(int Seq, string Radio, string Chan, long Hz, string Mode, long AtMs);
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

    private static void Post(string path)
    {
        _ = Task.Run(async () =>
        {
            try { using var _ = await Quick.PostAsync(Web + path, null); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }
        });
    }

    /// <summary>The radio's filter (its bandwidth around the tuned frequency) in pixels of a w-wide spectrum, or (-1, -1).</summary>
    private static (int X0, int X1) PassBand(Radio d, int w)
    {
        if (d.SpecSpan <= 0 || d.Bw <= 0) return (-1, -1);
        double left = d.SpecCenter - d.SpecSpan / 2.0;
        int x0 = (int)Math.Round((d.SpecVfo - d.Bw / 2.0 - left) / d.SpecSpan * w);
        int x1 = (int)Math.Round((d.SpecVfo + d.Bw / 2.0 - left) / d.SpecSpan * w);
        if (x1 < 0 || x0 >= w) return (-1, -1);
        if (x1 - x0 < 2) { x0--; x1++; }
        return (Math.Max(0, x0), Math.Min(w - 1, x1));
    }

    private static int Blend(int argb, int rgb, int a)
    {
        int r = (((argb >> 16) & 0xFF) * (255 - a) + ((rgb >> 16) & 0xFF) * a) / 255;
        int g = (((argb >> 8) & 0xFF) * (255 - a) + ((rgb >> 8) & 0xFF) * a) / 255;
        int b = ((argb & 0xFF) * (255 - a) + (rgb & 0xFF) * a) / 255;
        return unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
    }

    // Black - blue - cyan - yellow - red - white, as SDR waterfalls go.
    private static int[] MakePalette()
    {
        var stops = new (int V, Color C)[]
        {
            (0, Color.FromArgb(0, 0, 0)), (60, Color.FromArgb(0, 0, 90)), (110, Color.FromArgb(0, 60, 200)),
            (150, Color.FromArgb(0, 200, 220)), (190, Color.FromArgb(240, 230, 0)), (225, Color.FromArgb(255, 60, 0)),
            (255, Color.FromArgb(255, 255, 255)),
        };
        var p = new int[256];
        for (int v = 0; v < 256; v++)
        {
            int k = 0;
            while (k < stops.Length - 2 && v > stops[k + 1].V) k++;
            var (v0, c0) = stops[k];
            var (v1, c1) = stops[k + 1];
            double t = Math.Clamp((v - v0) / (double)Math.Max(1, v1 - v0), 0, 1);
            p[v] = Color.FromArgb((int)(c0.R + (c1.R - c0.R) * t), (int)(c0.G + (c1.G - c0.G) * t), (int)(c0.B + (c1.B - c0.B) * t)).ToArgb();
        }
        return p;
    }

    // ---------------------------------------------------------------- drawing

    // The buttons of radio n, in canvas pixels.
    private static readonly string[] BtnText = { "START", "STOP", "NEXT", "MUTE", "BUFOR" };
    private static Rectangle Btn(int n, int b) => new(6 + b * 58, n * PanelH + PanelH - 46, 54, 38);

    public static void Draw(Graphics g)
    {
        if (_bufMode) { DrawBuffer(g); return; }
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
                // The state: scanning, stopped on a station, or what the stream says.
                string st = d.State switch { "skan" => "SKAN", "stop" => "STOP", "off" => "WYŁ.", "tx" => "ODBIÓR", "" => "–", _ => d.State.ToUpperInvariant() };
                var stColor = d.State switch { "skan" => Color.FromArgb(0, 170, 255), "stop" => Color.FromArgb(60, 200, 90), "tx" => Color.FromArgb(230, 60, 50), _ => Color.Gray };
                using (var sb = new SolidBrush(stColor)) g.DrawString(st + (d.Muted ? " · MUTE" : ""), fName, sb, 110, y0 + 6);
                // The channel's name large (up to two lines), the frequency under it smaller.
                DrawFitted(g, ChannelName(d), new RectangleF(8, y0 + 26, LeftW - 14, 66), 34, 20, Color.FromArgb(235, 238, 242));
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
                for (int b = 0; b < BtnText.Length; b++)
                {
                    var r = Btn(n, b);
                    var col = b == 3 && d.Muted ? Color.FromArgb(200, 40, 40)
                            : b == 0 && d.State == "skan" ? Color.FromArgb(0, 120, 190)
                            : b == 4 ? Color.FromArgb(90, 70, 140)
                            : Color.FromArgb(70, 74, 82);
                    using var bb = new SolidBrush(col);
                    g.FillRectangle(bb, r);
                    g.DrawString(BtnText[b], fBtn, Brushes.White, r, center);
                }
                DrawSpectrum(g, d, LeftW, y0 + SpecTop, WaterW, SpecH);
                // The waterfall itself: drawn by the panel from the rows (MSG_WFLINE), here black -
                // or, in portrait, here.
                if (!PanelWaterfall) DrawWaterfall(g, d, LeftW, y0 + WaterTop);
            }
        }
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

    private static void DrawSpectrum(Graphics g, Radio d, int x, int y, int w, int h)
    {
        g.FillRectangle(Brushes.Black, x, y, w, h);
        // The filter's pass band, as on the waterfall under it.
        var (f0, f1) = PassBand(d, w);
        if (f0 >= 0)
        {
            using var band = new SolidBrush(Color.FromArgb(70, 255, 255, 255));
            g.FillRectangle(band, x + f0, y, f1 - f0 + 1, h);
        }
        var s = d.Spectrum;
        if (s.Length < 2) return;
        var pts = new PointF[w];
        for (int i = 0; i < w; i++) pts[i] = new PointF(x + i, y + h - 1 - s[i * s.Length / w] * (h - 2) / 255f);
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

    /// <summary>A tap on the scanner screen: a button of one of the radios, or the buffer page's.</summary>
    public static void Tap(int x, int y)
    {
        if (_bufMode) { BufferTap(x, y); return; }
        for (int n = 0; n < Radios; n++)
            for (int b = 0; b < BtnText.Length; b++)
            {
                if (!Btn(n, b).Contains(x, y)) continue;
                if (b == 4) { OpenBuffer(n); return; }
                Post(b switch
                {
                    0 => $"/api/skan/{n}/start",
                    1 => $"/api/skan/{n}/stop",
                    2 => $"/api/skan/{n}/next",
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
    public static Rectangle[] DarkAreas => _bufMode ? Array.Empty<Rectangle>() :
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
            if (_listen is not null && (!_bufMode || !WantedWidmo())) StopListening();
            if (!_bufMode || !WantedWidmo()) continue;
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
    private static string? OxideOutput()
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
