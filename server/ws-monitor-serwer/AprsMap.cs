using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;

namespace CydMonitor;

/// <summary>
/// The APRS screen's map (13.12.2026): Web Mercator tiles of the layers APRSBox has switched on (its map_sources:
/// OpenStreetMap, OpenTopoMap, satellite, CARTO with its key, elevation), taken from APRSBox's own tile cache
/// first (data\cache\desktop-map-tiles), then from this server's (%LOCALAPPDATA%\ws-monitor-serwer\aprs-kafelki),
/// and only then fetched - in the background, a few at a time, never twice in 5 min after a failure. The elevation
/// layer is APRSBox's own painting of raw elevation tiles (its cache keeps them as .jpg); a tile it has not painted is
/// painted here the same way (13.12, user: "nie wczytuje się mapa wysokości"): see PaintElevation.
/// The APRS symbols: APRSBox's sheets (hessu's aprs-symbols, 24 px, 16 x 6, primary / alternate / overlays).
/// </summary>
internal static class AprsMap
{
    public sealed record Layer(int Id, string Name, string Url, int MinZ, int MaxZ, string[] Subs, string Key, bool Painted, bool IsDefault, string Attribution)
    {
        /// <summary>The name without its bracket ("Satelita (Esri)" -> "Satelita").</summary>
        public string Short => Name.IndexOf(" (") is > 0 and var b ? Name[..b] : Name;
    }

    private static readonly object Lock = new();
    private static Layer[] _layers = Array.Empty<Layer>();
    private static long _layersAt = long.MinValue / 2;
    private static readonly Dictionary<(int L, int Z, int X, int Y), Bitmap> _mem = new();
    private static readonly LinkedList<(int L, int Z, int X, int Y)> _lru = new();
    private const int MemTiles = 64;
    private static readonly HashSet<(int, int, int, int)> _pending = new();
    private static readonly Dictionary<(int, int, int, int), long> _failed = new();
    private static readonly SemaphoreSlim Gate = new(3, 3);
    private static readonly HttpClient Http = MakeHttp();
    private static Dictionary<int, string[]> _cacheDirs = new();
    private static long _cacheDirsAt = long.MinValue / 2;
    private static int _version;
    private static Bitmap?[] _sheets = new Bitmap?[3];
    private static bool _sheetsTried;

    /// <summary>Changes when a fetched tile arrives (the screen draws again).</summary>
    public static int Version => Volatile.Read(ref _version);

    private static HttpClient MakeHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        // A plain name of the program (the tile servers ask for one); nothing about the station or the house.
        h.DefaultRequestHeaders.UserAgent.ParseAdd("ws-monitor-serwer/1.0");
        return h;
    }

    private static string OwnCache => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ws-monitor-serwer", "aprs-kafelki");

    /// <summary>The layers APRSBox has switched on, in its order (read again every 5 min).</summary>
    public static Layer[] Layers(AprsDb? db)
    {
        long now = Environment.TickCount64;
        if (db is null || now - _layersAt < 300_000 && _layers.Length > 0) return _layers;
        _layersAt = now;
        var list = new List<Layer>();
        foreach (var r in db.Rows("SELECT id, name, url_template, min_zoom, max_zoom, subdomains, api_key, is_default, attribution FROM map_sources " +
                                  "WHERE enabled = 1 ORDER BY sort_order, id"))
        {
            string url = r[2] as string ?? "", key = r[6] as string ?? "";
            if (url.Length == 0 || url.Contains("{apiKey}") && key.Length == 0) continue;   // CARTO without its key
            // Its attribution as text: the HTML links out, the entities in.
            string attr = System.Text.RegularExpressions.Regex.Replace(r[8] as string ?? "", "<[^>]*>", "")
                .Replace("&copy;", "©").Replace("&amp;", "&").Replace("&nbsp;", " ").Trim();
            list.Add(new Layer((int)(r[0] as long? ?? 0), r[1] as string ?? "?", url, (int)(r[3] as long? ?? 0), (int)(r[4] as long? ?? 19),
                               (r[5] as string ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), key,
                               url.Contains("terrarium"), r[7] is long d && d == 1, attr));
        }
        if (list.Count > 0) _layers = list.ToArray();
        return _layers;
    }

    // ---------------------------------------------------------------- projection (Web Mercator, 256 px tiles)

    public static double WorldX(double lon, int z) => (lon + 180.0) / 360.0 * 256.0 * (1 << z);
    public static double WorldY(double lat, int z)
    {
        double s = Math.Sin(Math.Clamp(lat, -85.05, 85.05) * Math.PI / 180.0);
        return (0.5 - Math.Log((1 + s) / (1 - s)) / (4 * Math.PI)) * 256.0 * (1 << z);
    }
    public static double Lon(double wx, int z) => wx / (256.0 * (1 << z)) * 360.0 - 180.0;
    public static double Lat(double wy, int z)
    {
        double n = Math.PI - 2.0 * Math.PI * wy / (256.0 * (1 << z));
        return 180.0 / Math.PI * Math.Atan(Math.Sinh(n));
    }

    // ---------------------------------------------------------------- drawing the tiles

    /// <summary>The map of layer l centred on (lat, lon) at zoom z, into r. Missing tiles: a coarser one blown up, else grey.</summary>
    public static void Draw(Graphics g, Rectangle r, Layer l, double lat, double lon, int z)
    {
        double cx = WorldX(lon, z), cy = WorldY(lat, z);
        double left = cx - r.Width / 2.0, top = cy - r.Height / 2.0;
        int tx0 = (int)Math.Floor(left / 256), ty0 = (int)Math.Floor(top / 256);
        int tx1 = (int)Math.Floor((left + r.Width - 1) / 256), ty1 = (int)Math.Floor((top + r.Height - 1) / 256);
        int n = 1 << z;
        var state = g.Save();
        g.SetClip(r);
        g.InterpolationMode = InterpolationMode.Bilinear;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        using var grey = new SolidBrush(Color.FromArgb(40, 42, 46));
        for (int ty = ty0; ty <= ty1; ty++)
            for (int tx = tx0; tx <= tx1; tx++)
            {
                int dx = r.X + (int)Math.Round(tx * 256 - left), dy = r.Y + (int)Math.Round(ty * 256 - top);
                var dest = new Rectangle(dx, dy, 256, 256);
                if (ty < 0 || ty >= n) { g.FillRectangle(grey, dest); continue; }
                int wx = ((tx % n) + n) % n;
                if (Tile(l, z, wx, ty, fetch: true) is { } bmp) { g.DrawImage(bmp, dest); continue; }
                // A coarser tile of this place blown up meanwhile (from memory or disk, nothing fetched for it).
                bool drawn = false;
                for (int up = 1; up <= 4 && z - up >= 0 && !drawn; up++)
                {
                    int px = wx >> up, py = ty >> up, part = 256 >> up;
                    if (Tile(l, z - up, px, py, fetch: false) is { } cb)
                    {
                        var src = new Rectangle((wx - (px << up)) * part, (ty - (py << up)) * part, part, part);
                        g.DrawImage(cb, dest, src, GraphicsUnit.Pixel);
                        drawn = true;
                    }
                }
                if (!drawn) g.FillRectangle(grey, dest);
            }
        g.Restore(state);
    }

    /// <summary>One tile: memory, APRSBox's cache, this server's cache; fetch = ask for it in the background when none.</summary>
    private static Bitmap? Tile(Layer l, int z, int x, int y, bool fetch)
    {
        var key = (l.Id, z, x, y);
        lock (Lock)
        {
            if (_mem.TryGetValue(key, out var b)) { _lru.Remove(key); _lru.AddFirst(key); return b; }
        }
        Bitmap? bmp = null;
        // APRSBox names a tile by its URL's ending: .png, .jpg (the painted elevation), .bin (none, e.g. Esri's satellite).
        foreach (var dir in CacheDirs(l.Id))
        {
            string p = Path.Combine(dir, z.ToString(CultureInfo.InvariantCulture), x.ToString(CultureInfo.InvariantCulture), y.ToString(CultureInfo.InvariantCulture));
            if ((bmp = Load(p + ".png") ?? Load(p + ".jpg") ?? Load(p + ".bin")) is not null) break;
        }
        string own = Path.Combine(OwnCache, l.Id.ToString(CultureInfo.InvariantCulture), z.ToString(CultureInfo.InvariantCulture),
                                  x.ToString(CultureInfo.InvariantCulture), y.ToString(CultureInfo.InvariantCulture));
        bmp ??= Load(own + ".png") ?? Load(own + ".jpg");
        if (bmp is null)
        {
            if (fetch && z >= l.MinZ && z <= l.MaxZ) Fetch(l, z, x, y);
            return null;
        }
        lock (Lock)
        {
            _mem[key] = bmp;
            _lru.AddFirst(key);
            while (_lru.Count > MemTiles)
            {
                var last = _lru.Last!.Value;
                _lru.RemoveLast();
                if (_mem.Remove(last, out var old)) old.Dispose();
            }
        }
        return bmp;
    }

    /// <summary>APRSBox's cache folders of a layer: "id-name" (a renamed layer keeps its old folder too).</summary>
    private static string[] CacheDirs(int id)
    {
        long now = Environment.TickCount64;
        if (now - _cacheDirsAt > 300_000)
        {
            _cacheDirsAt = now;
            var d = new Dictionary<int, string[]>();
            if (AprsData.Folder is { } f && Directory.Exists(Path.Combine(f, "data", "cache", "desktop-map-tiles")))
                foreach (var dir in Directory.GetDirectories(Path.Combine(f, "data", "cache", "desktop-map-tiles")))
                {
                    string name = Path.GetFileName(dir);
                    int dash = name.IndexOf('-');
                    if (dash > 0 && int.TryParse(name[..dash], out int lid))
                        d[lid] = d.TryGetValue(lid, out var a) ? a.Append(dir).ToArray() : new[] { dir };
                }
            _cacheDirs = d;
        }
        return _cacheDirs.TryGetValue(id, out var dirs) ? dirs : Array.Empty<string>();
    }

    private static Bitmap? Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var img = Image.FromStream(fs);
            var b = new Bitmap(256, 256, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(b)) g.DrawImage(img, new Rectangle(0, 0, 256, 256));
            return b;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or OutOfMemoryException) { return null; }
    }

    private static void Fetch(Layer l, int z, int x, int y)
    {
        var key = (l.Id, z, x, y);
        lock (Lock)
        {
            if (_pending.Contains(key)) return;
            if (_failed.TryGetValue(key, out long at) && Environment.TickCount64 - at < 300_000) return;
            if (_pending.Count > 40) return;   // the view moved on: what is asked for now matters more
            _pending.Add(key);
        }
        _ = Task.Run(async () =>
        {
            await Gate.WaitAsync();
            try
            {
                string sub = l.Subs.Length > 0 ? l.Subs[(x + y) % l.Subs.Length] : "";
                string url = l.Url.Replace("{s}", sub).Replace("{z}", z.ToString(CultureInfo.InvariantCulture))
                    .Replace("{x}", x.ToString(CultureInfo.InvariantCulture)).Replace("{y}", y.ToString(CultureInfo.InvariantCulture))
                    .Replace("{r}", "").Replace("{apiKey}", l.Key);
                var bytes = await Http.GetByteArrayAsync(url);
                string ext = ".png";
                bool keep = true;
                if (l.Painted)
                {
                    // The elevation: painted as APRSBox paints it, its relief shading from Esri (up to zoom 16).
                    byte[]? shade = null;
                    if (z <= ElevationShadeMaxZ)
                        try { shade = await Http.GetByteArrayAsync(ElevationShadeUrl.Replace("{z}", z.ToString(CultureInfo.InvariantCulture))
                                  .Replace("{x}", x.ToString(CultureInfo.InvariantCulture)).Replace("{y}", y.ToString(CultureInfo.InvariantCulture))); }
                        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }
                    bytes = PaintElevation(bytes, shade);
                    ext = ".jpg";
                    keep = shade is not null || z > ElevationShadeMaxZ;   // one without its shading is painted again next time
                }
                string dir = Path.Combine(OwnCache, l.Id.ToString(CultureInfo.InvariantCulture), z.ToString(CultureInfo.InvariantCulture), x.ToString(CultureInfo.InvariantCulture));
                Directory.CreateDirectory(dir);
                string tmp = Path.Combine(dir, y + ".tmp"), dst = Path.Combine(dir, y + ext);
                await File.WriteAllBytesAsync(tmp, bytes);
                File.Move(tmp, dst, true);
                if (!keep)
                {
                    // Shown now, from memory, but not kept on disk.
                    var b = Load(dst);
                    try { File.Delete(dst); } catch (IOException) { }
                    if (b is not null) lock (Lock) { _mem[key] = b; _lru.AddFirst(key); }
                }
                Interlocked.Increment(ref _version);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException
                                          or ArgumentException or ExternalException)
            {
                lock (Lock) _failed[key] = Environment.TickCount64;
            }
            finally
            {
                Gate.Release();
                lock (Lock) _pending.Remove(key);
            }
        });
    }

    // ---------------------------------------------------------------- the elevation layer (APRSBox's app\desktop\tiles.py)
    // AWS Terrain Tiles carry the height in the colours (terrarium: R * 256 + G + B / 256 - 32768 m); APRSBox paints one
    // fixed colour per height (ELEVATION_RAMP, linear between its points) multiplied by Esri's World Hillshade, JPEG 85.

    private const int ElevationShadeMaxZ = 16;
    private const string ElevationShadeUrl = "https://server.arcgisonline.com/ArcGIS/rest/services/Elevation/World_Hillshade/MapServer/tile/{z}/{y}/{x}";
    private static readonly (int M, int R, int G, int B)[] ElevationRamp =
    {
        (100, 38, 115, 60), (200, 86, 156, 78), (250, 136, 186, 92), (300, 186, 208, 108), (400, 232, 224, 128),
        (500, 228, 190, 108), (700, 204, 146, 86), (900, 170, 108, 66), (1100, 138, 92, 72), (1300, 160, 150, 150),
        (1550, 240, 240, 240),
    };
    private static int[]? _elevationTable;

    /// <summary>(R &lt;&lt; 8 | G) of a terrarium pixel -> RGB, as APRSBox's _elevation_colour_table (Python's round: to even).</summary>
    private static int[] ElevationTable()
    {
        if (_elevationTable is { } t) return t;
        var table = new int[65536];
        for (int key = 0; key < 65536; key++)
        {
            double m = Math.Clamp(key - 32768, ElevationRamp[0].M, ElevationRamp[^1].M);
            var c = ElevationRamp[^1];
            int r = c.R, g = c.G, b = c.B;
            for (int i = 0; i + 1 < ElevationRamp.Length; i++)
            {
                var (lo, hi) = (ElevationRamp[i], ElevationRamp[i + 1]);
                if (lo.M <= m && m <= hi.M)
                {
                    double share = (m - lo.M) / (hi.M - lo.M);
                    r = (int)Math.Round(lo.R + (hi.R - lo.R) * share);
                    g = (int)Math.Round(lo.G + (hi.G - lo.G) * share);
                    b = (int)Math.Round(lo.B + (hi.B - lo.B) * share);
                    break;
                }
            }
            table[key] = (r << 16) | (g << 8) | b;
        }
        return _elevationTable = table;
    }

    /// <summary>A terrarium tile painted with the height colours and the relief shading (multiplied), as JPEG 85.</summary>
    private static byte[] PaintElevation(byte[] terrarium, byte[]? shade)
    {
        var table = ElevationTable();
        int[] Pixels(byte[] data, out int w, out int h)
        {
            using var ms = new MemoryStream(data);
            using var img = Image.FromStream(ms);
            w = img.Width; h = img.Height;
            using var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
            using (var g = Graphics.FromImage(bmp)) { g.InterpolationMode = InterpolationMode.NearestNeighbor; g.DrawImage(img, new Rectangle(0, 0, w, h)); }
            var px = new int[w * h];
            var d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try { for (int y = 0; y < h; y++) System.Runtime.InteropServices.Marshal.Copy(d.Scan0 + y * d.Stride, px, y * w, w); }
            finally { bmp.UnlockBits(d); }
            return px;
        }
        var src = Pixels(terrarium, out int tw, out int th);
        var outPx = new int[tw * th];
        for (int i = 0; i < src.Length; i++) outPx[i] = table[(src[i] >> 8) & 0xFFFF];
        if (shade is not null)
        {
            try
            {
                var sh = Pixels(shade, out int sw, out int shh);
                if (sw == tw && shh == th)
                    for (int i = 0; i < outPx.Length; i++)
                    {
                        int a = outPx[i], s = sh[i];
                        int r = ((a >> 16) & 255) * ((s >> 16) & 255) / 255, g = ((a >> 8) & 255) * ((s >> 8) & 255) / 255, b = (a & 255) * (s & 255) / 255;
                        outPx[i] = (r << 16) | (g << 8) | b;
                    }
            }
            catch (Exception e) when (e is ArgumentException or ExternalException) { }   // the colours without the shading
        }
        using var res = new Bitmap(tw, th, PixelFormat.Format32bppRgb);
        var rd = res.LockBits(new Rectangle(0, 0, tw, th), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try { for (int y = 0; y < th; y++) System.Runtime.InteropServices.Marshal.Copy(outPx, y * tw, rd.Scan0 + y * rd.Stride, tw); }
        finally { res.UnlockBits(rd); }
        using var outMs = new MemoryStream();
        var codec = ImageCodecInfo.GetImageEncoders().First(e => e.FormatID == ImageFormat.Jpeg.Guid);
        using var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 85L);
        res.Save(outMs, codec, ep);
        return outMs.ToArray();
    }

    // ---------------------------------------------------------------- symbols

    /// <summary>APRS symbol (table, code) centred on (cx, cy), size px; false when the sheets are not there.</summary>
    public static bool Symbol(Graphics g, char table, char code, int cx, int cy, int size = 22)
    {
        LoadSheets();
        int idx = code - 33;
        if (idx < 0 || idx >= 96) return false;
        bool alt = table != '/';
        var sheet = _sheets[alt ? 1 : 0];
        if (sheet is null) return false;
        var dest = new Rectangle(cx - size / 2, cy - size / 2, size, size);
        int cell = sheet.Width / 16;
        g.DrawImage(sheet, dest, new Rectangle(idx % 16 * cell, idx / 16 * cell, cell, cell), GraphicsUnit.Pixel);
        // An overlay character (an alternate symbol with a letter or digit for its table).
        if (alt && table != '\\' && char.IsLetterOrDigit(table) && _sheets[2] is { } ov)
        {
            int oi = table - 33, oc = ov.Width / 16;
            g.DrawImage(ov, dest, new Rectangle(oi % 16 * oc, oi / 16 * oc, oc, oc), GraphicsUnit.Pixel);
        }
        return true;
    }

    private static void LoadSheets()
    {
        if (_sheetsTried) return;
        _sheetsTried = true;
        if (AprsData.Folder is not { } f) { _sheetsTried = false; return; }
        for (int i = 0; i < 3; i++)
        {
            string p = Path.Combine(f, "app", "static", "icons", "png", $"aprs-symbols-24-{i}@2x.png");
            if (!File.Exists(p)) p = Path.Combine(f, "app", "static", "icons", "png", $"aprs-symbols-24-{i}.png");
            try
            {
                if (File.Exists(p))
                {
                    using var img = Image.FromFile(p);
                    _sheets[i] = new Bitmap(img);
                }
            }
            catch (Exception e) when (e is IOException or ArgumentException or OutOfMemoryException) { }
        }
    }
}
