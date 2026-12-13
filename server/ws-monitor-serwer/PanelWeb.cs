using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace CydMonitor;

/// <summary>
/// The panel in a browser, clickable (12.12, user: "przebuduj podgląd ekranu panelu - nie bmp a w pełni klikalny
/// panel ale w wersji web"; chosen: a mirror of the panel, not a second one). http://server:7804/ekran shows:
///  - the panel's top bar, drawn by the page as the firmware draws it (its icons, which screen, dark, sound, lupa);
///  - under it the picture exactly as this server sends it to the panel (DeviceSession hands every picture to
///    <see cref="Frame"/>; taken only while a page is looking, at most ~11 a second, as JPEG);
///  - when the panel shows its own full-screen scanner page (the server sends nothing then), the panel's own
///    screenshot (its /api/screen.bmp, ~0.8 s each).
/// A click, a hold, a drag or the mouse wheel goes to the panel's test finger (its POST /api/touch), which runs
/// through the panel's whole touch path: the bar (screens, moon, sound, lupa, screen off) works as on the glass,
/// a dark screen wakes, the panel's own screens and the Windows mirror take it as a finger. No firmware change.
/// </summary>
internal static class PanelWeb
{
    /// <summary>The bubbles on the picture now (DeviceSession, every frame): the page's own APRS waterfall leaves them uncovered.</summary>
    internal static volatile Rectangle[] Bubbles = Array.Empty<Rectangle>();
    private static readonly object Lock = new();
    private static DeviceSession? _session;
    private static ushort[]? _px;                          // the last picture taken (RGB565, bytes swapped, as sent)
    private static int _ver;                               // changes with the picture
    private static long _frameAt;                          // when one was last looked at (frame thread only)
    private static long _askedAt = long.MinValue / 2;      // when a page last asked
    private const int MinFrameMs = 90;
    private const int WantMs = 6000;                       // no page asked this long: nothing is taken
    private static readonly object JpegLock = new();
    private static byte[]? _jpeg;
    private static string _jpegTag = "";
    private static long _servedAt;
    private const int RowsEveryMs = 120;                   // the scanner's waterfalls: a new picture at most this often
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly SemaphoreSlim ShotGate = new(1, 1);

    public static void Up(DeviceSession s) { lock (Lock) { _session = s; _ver++; } }

    public static void Down(DeviceSession s) { lock (Lock) if (ReferenceEquals(_session, s)) _session = null; }

    /// <summary>The picture about to go to the panel (frame thread): kept for the page, if one is looking.</summary>
    public static void Frame(ushort[] cur)
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _askedAt) > WantMs || now - _frameAt < MinFrameMs) return;
        _frameAt = now;
        lock (Lock)
        {
            if (_px is { } old && old.Length == cur.Length && old.AsSpan().SequenceEqual(cur)) return;
            if (_px is null || _px.Length != cur.Length) _px = new ushort[cur.Length];
            cur.CopyTo(_px, 0);
            _ver++;
            Monitor.PulseAll(Lock);
        }
    }

    // ---------------------------------------------------------------- HTTP (from SettingsWeb, port 7804)

    public static void Serve(Stream ns, string method, string path, string target, Dictionary<string, string> form)
    {
        switch (path)
        {
            case "/ekran":
                Send(ns, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(Page));
                return;
            case "/api/panel/stan":
                Interlocked.Exchange(ref _askedAt, Environment.TickCount64);
                Send(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(StateJson()));
                return;
            case "/api/panel/klatka":
                FrameReply(ns, Query(target, "po"));
                return;
            case "/api/panel/zrzut":
                Shot(ns);
                return;
            case "/api/panel/dotyk" when method == "POST":
                Send(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(Touch(form)));
                return;
            case "/api/panel/mysz" when method == "POST":
                Send(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(Mouse(form)));
                return;
            case "/api/panel/wodospad":
                Send(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(WaterfallJson(Query(target, "od"), Query(target, "pal") is not null)));
                return;
            case "/api/panel/gest" when method == "POST":
                Send(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(Gesture(form)));
                return;
            default:
                Send(ns, 404, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("nie ma"));
                return;
        }
    }

    private static string StateJson()
    {
        DeviceSession? s;
        int ver;
        lock (Lock) { s = _session; ver = _ver; }
        if (s is null) return "{\"polaczony\":false}";
        var w = s.WebState;
        var k = s.WebCurve;
        return JsonSerializer.Serialize(new
        {
            polaczony = true, ekran = w.Screen, wyl = w.Off, skaner = w.ScannerPage, ciemny = w.Dark,
            cisza = w.Muted, lupa = w.Zoomed, obrot = w.Turn, wersja = ver, ip = w.Ip,
            jasnosc = k.Bright, kontrast = k.Contrast, gamma = k.Gamma,
        });
    }

    /// <summary>
    /// The picture newer than po ("frame.rows", as X-Wersja gave it), as JPEG; waits up to 1.2 s for one, 204 when
    /// none came. On the scanner screen the waterfalls move without the server's picture changing (the panel draws
    /// them): a new waterfall row is a new picture too, at most every <see cref="RowsEveryMs"/>.
    /// </summary>
    private static void FrameReply(Stream ns, string? po)
    {
        long now = Environment.TickCount64;
        Interlocked.Exchange(ref _askedAt, now);
        int a = int.MinValue, b = int.MinValue;
        if (po is not null)
        {
            var p = po.Split('.');
            if (!int.TryParse(p[0], out a)) a = int.MinValue;
            if (p.Length < 2 || !int.TryParse(p[1], out b)) b = int.MinValue;
        }
        var (parts, bright) = PanelParts();
        bool scan = parts != 0;
        ushort[]? copy = null;
        int ver, rows = 0;
        lock (Lock)
        {
            long end = now + 1200;
            for (;;)
            {
                // The APRS screen's waterfall: the page draws it itself (/api/panel/wodospad), its rows make no new picture.
                rows = parts == 1 ? ScannerScreen.WebRows : 0;
                bool rowsDue = scan && rows != b && Environment.TickCount64 - Interlocked.Read(ref _servedAt) >= RowsEveryMs;
                if (_px is not null && (_ver != a || rowsDue)) break;
                long left = end - Environment.TickCount64;
                if (left <= 0) break;
                Monitor.Wait(Lock, (int)Math.Min(left, scan ? 30 : left));
            }
            ver = _ver;
            if (_px is not null && (_ver != a || (scan && rows != b))) copy = (ushort[])_px.Clone();
        }
        if (copy is null) { Send(ns, 204, "text/plain", []); return; }
        Interlocked.Exchange(ref _servedAt, Environment.TickCount64);
        string tag = $"{ver}.{rows}";
        byte[] jpeg;
        lock (JpegLock)
        {
            if (_jpegTag != tag || _jpeg is null) { _jpeg = Jpeg(copy, parts, bright); _jpegTag = tag; }
            jpeg = _jpeg;
        }
        Send(ns, 200, "image/jpeg", jpeg, $"X-Wersja: {tag}\r\n");
    }

    /// <summary>
    /// The APRS screen's audio waterfall for the page (13.12, user: "widmo audio nadal przycina" - in this view): the rows
    /// after od (its row count), oldest first, as palette codes (base64), up to the waterfall's height; the page queues
    /// them and moves them in at the server's pace (tempo, rows a second), a fraction of a row every browser frame -
    /// instead of a JPEG of the whole screen 8 times a second. Waits up to 0.4 s for a row. k 0: no waterfall the panel
    /// draws itself (another screen or tab, no audio): the picture has it. pal: the palette (256 x RGB) as well; jas:
    /// the panel's brightness (%); dymki: the bubbles over it (the picture shows them).
    /// </summary>
    private static string WaterfallJson(string? od, bool pal)
    {
        Interlocked.Exchange(ref _askedAt, Environment.TickCount64);
        DeviceSession? s;
        lock (Lock) s = _session;
        int k = s is not null && s.WebState.Screen == PanelScreens.Aprs ? AprsScreen.PanelWf : 0;
        long n = AprsAudio.RowCount;
        if (k == 0) return $"{{\"k\":0,\"n\":{n}}}";
        long from = long.TryParse(od, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) && v >= 0 && v <= n ? v : 0;
        long end = Environment.TickCount64 + 400;
        while (from == n && Environment.TickCount64 < end)
        {
            Thread.Sleep(15);
            n = AprsAudio.RowCount;
        }
        var r = AprsScreen.PanelWfRect(k);
        bool big = k == 2;
        long first = Math.Max(from + 1, n - r.Height + 1);
        var rows = new MemoryStream();
        long got = first - 1;
        for (long i = first; i <= n; i++)
            if (AprsAudio.Row(big, i) is { } row) { rows.Write(row); got = i; }
        var dymki = new List<int[]>();
        foreach (var d in Bubbles)
            if (d.IntersectsWith(r)) dymki.Add(new[] { d.X, d.Y, d.Width, d.Height });
        string? palB64 = null;
        if (pal)
        {
            var p = new byte[768];
            for (int c = 0; c < 256; c++) { int rgb = AprsAudio.Rgb(c); p[3 * c] = (byte)(rgb >> 16); p[3 * c + 1] = (byte)(rgb >> 8); p[3 * c + 2] = (byte)rgb; }
            palB64 = Convert.ToBase64String(p);
        }
        return JsonSerializer.Serialize(new
        {
            k, x = r.X, y = r.Y, w = r.Width, h = r.Height, od = first - 1, n = got,
            tempo = (double)AprsAudio.Rate / AprsAudio.Hop, jas = s!.WebBright,
            rows = Convert.ToBase64String(rows.ToArray()), pal = palB64, dymki,
        });
    }

    /// <summary>Waterfalls the panel draws itself on the screen shown: 1 the scanner's, 2 the APRS screen's (13.12), 0 none.</summary>
    private static (int Parts, int Bright) PanelParts()
    {
        DeviceSession? s;
        lock (Lock) s = _session;
        if (s is null) return (0, 100);
        int screen = s.WebState.Screen;
        return (screen == PanelScreens.Scanner ? 1 : screen == PanelScreens.Aprs && AprsScreen.PanelWf > 0 ? 2 : 0, s.WebBright);
    }

    private static byte[] Jpeg(ushort[] px, int parts, int bright)
    {
        int w = Proto.W, h = Math.Min(Proto.H, px.Length / Proto.W);
        var rgb = new int[w * h];
        for (int i = 0; i < rgb.Length; i++)
        {
            int v = px[i];
            int c = (v >> 8) | ((v & 0xFF) << 8);   // the bytes swapped back (as Process writes them)
            int r5 = c >> 11, g6 = (c >> 5) & 63, b5 = c & 31;
            rgb[i] = (((r5 << 3) | (r5 >> 2)) << 16) | (((g6 << 2) | (g6 >> 4)) << 8) | ((b5 << 3) | (b5 >> 2));
        }
        if (parts != 0) AddPanelParts(px, rgb, w, h, bright, parts);
        using var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        var d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try
        {
            var row = new byte[w * 3];
            for (int y = 0; y < h; y++)
            {
                int o = y * w;
                for (int x = 0; x < w; x++)
                {
                    int c = rgb[o + x];
                    row[x * 3] = (byte)c;
                    row[x * 3 + 1] = (byte)(c >> 8);
                    row[x * 3 + 2] = (byte)(c >> 16);
                }
                Marshal.Copy(row, 0, d.Scan0 + y * d.Stride, row.Length);
            }
        }
        finally { bmp.UnlockBits(d); }
        using var ms = new MemoryStream();
        var codec = ImageCodecInfo.GetImageEncoders().First(e => e.FormatID == ImageFormat.Jpeg.Guid);
        using var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 88L);
        bmp.Save(ms, codec, ep);
        return ms.ToArray();
    }

    /// <summary>
    /// The scanner screen's waterfalls and spectrum lines (ScannerScreen.DrawPanelParts) into the picture, where the
    /// server's picture is black - the panel's bubbles drawn over its waterfall (in the server's picture) stay on top.
    /// </summary>
    private static void AddPanelParts(ushort[] px, int[] rgb, int w, int h, int bright, int kind)
    {
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        Rectangle[] rects;
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            rects = kind == 2 ? AprsScreen.DrawPanelParts(g) : ScannerScreen.DrawPanelParts(g);
        }
        if (rects.Length == 0) return;
        // The panel draws them in their exact colours times the picture's brightness (DeviceSession.ProcessScreen, SendSpecLines).
        double k = Math.Clamp(bright, 10, 100) / 100.0;
        var scale = new byte[256];
        for (int i = 0; i < 256; i++) scale[i] = (byte)Math.Round(i * k);
        var parts = new int[w * h];
        var d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try { for (int y = 0; y < h; y++) Marshal.Copy(d.Scan0 + y * d.Stride, parts, y * w, w); }
        finally { bmp.UnlockBits(d); }
        foreach (var r0 in rects)
        {
            var r = Rectangle.Intersect(r0, new Rectangle(0, 0, w, h));
            if (r.IsEmpty) continue;
            // The server's black there, through the panel's curve: the commonest value in the rectangle.
            var count = new Dictionary<ushort, int>();
            for (int y = r.Top; y < r.Bottom; y += 3)
                for (int x = r.Left; x < r.Right; x += 5)
                {
                    ushort v = px[y * w + x];
                    count[v] = count.GetValueOrDefault(v) + 1;
                }
            ushort black = count.MaxBy(kv => kv.Value).Key;
            for (int y = r.Top; y < r.Bottom; y++)
                for (int x = r.Left; x < r.Right; x++)
                {
                    int i = y * w + x;
                    int c = parts[i];
                    if (px[i] == black && ((uint)c >> 24) != 0) rgb[i] = (scale[(c >> 16) & 0xFF] << 16) | (scale[(c >> 8) & 0xFF] << 8) | scale[c & 0xFF];
                }
        }
    }

    /// <summary>The panel's own screenshot (its whole glass, the bar too) - for its own scanner page.</summary>
    private static void Shot(Stream ns)
    {
        string? ip = Ip();
        if (ip is null) { Send(ns, 502, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("panel niepołączony")); return; }
        if (!ShotGate.Wait(3000)) { Send(ns, 204, "text/plain", []); return; }
        try
        {
            using var cts = new CancellationTokenSource(4000);
            var bytes = Http.GetByteArrayAsync($"http://{ip}/api/screen.bmp", cts.Token).GetAwaiter().GetResult();
            Send(ns, 200, "image/bmp", bytes);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            Send(ns, 502, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("panel nie oddał zrzutu"));
        }
        finally { ShotGate.Release(); }
    }

    /// <summary>One move of the panel's test finger: down at x,y (or sliding to x2,y2) for ms, then up.</summary>
    private static string Touch(Dictionary<string, string> form)
    {
        Interlocked.Exchange(ref _askedAt, Environment.TickCount64);
        DeviceSession? s;
        lock (Lock) s = _session;
        if (s is null) return "{\"ok\":false,\"blad\":\"panel niepołączony z serwerem\"}";
        var w = s.WebState;
        if (w.Ip is null) return "{\"ok\":false,\"blad\":\"nie znam adresu panelu\"}";
        int Num(string k, int def, int max) => int.TryParse(form.GetValueOrDefault(k), out int v) ? Math.Clamp(v, 0, max) : def;
        int x = Num("x", 0, LcdW - 1), y = Num("y", 0, LcdH - 1);
        int x2 = Num("x2", x, LcdW - 1), y2 = Num("y2", y, LcdH - 1), ms = Math.Max(20, Num("ms", 80, 10000));
        if (w.Turn == 180)
        {
            // The page shows the panel standing upright; the glass's own pixels are the other way round.
            (x, y, x2, y2) = (LcdW - 1 - x, LcdH - 1 - y, LcdW - 1 - x2, LcdH - 1 - y2);
        }
        try
        {
            using var cts = new CancellationTokenSource(3000);
            using var body = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["x"] = x.ToString(), ["y"] = y.ToString(), ["x2"] = x2.ToString(), ["y2"] = y2.ToString(), ["ms"] = ms.ToString(),
            });
            using var r = Http.PostAsync($"http://{w.Ip}/api/touch", body, cts.Token).GetAwaiter().GetResult();
            return r.IsSuccessStatusCode ? "{\"ok\":true}" : $"{{\"ok\":false,\"blad\":\"panel odpowiedział {(int)r.StatusCode}\"}}";
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return "{\"ok\":false,\"blad\":\"panel nie odpowiada\"}";
        }
    }

    /// <summary>
    /// The computer's own mouse on the monitor screen (12.12, user: one mouse, not two): it moves, clicks and scrolls
    /// 710q's cursor itself - the page hides its own over the picture, so the cursor the picture draws is the only one.
    /// A phone's finger keeps the panel's test finger (Touch). x, y: the picture's pixels (800 x 448).
    /// </summary>
    private static string Mouse(Dictionary<string, string> form)
    {
        Interlocked.Exchange(ref _askedAt, Environment.TickCount64);
        DeviceSession? s;
        lock (Lock) s = _session;
        if (s is null) return "{\"ok\":false,\"blad\":\"panel niepołączony z serwerem\"}";
        string kind = form.GetValueOrDefault("typ") ?? "";
        if (kind is not ("ruch" or "lewy_dol" or "lewy_gora" or "prawy_dol" or "prawy_gora" or "kolko"))
            return "{\"ok\":false,\"blad\":\"nieznany ruch myszy\"}";
        int Num(string k, int min, int max) => int.TryParse(form.GetValueOrDefault(k), out int v) ? Math.Clamp(v, min, max) : 0;
        int x = Num("x", 0, LcdW - 1), y = Num("y", 0, LcdH - BarH - 1), d = Num("d", -2400, 2400);
        return s.WebMouse(kind, x, y, d) ? "{\"ok\":true}" : "{\"ok\":false,\"blad\":\"mysz działa na ekranie monitora\"}";
    }

    /// <summary>
    /// Two fingers on the page (13.12, user: "na mirrorze na www też mają działać gesty dwoma palcami"): f = b (they came),
    /// u (moved), e (parted); x, y = the point between them, d = their distance (the glass's pixels, 800 x 480). Straight to
    /// the server as the panel's own MSG_VIEW: zoom on the mirror, the APRS map, the scanner's lupa.
    /// </summary>
    private static string Gesture(Dictionary<string, string> form)
    {
        Interlocked.Exchange(ref _askedAt, Environment.TickCount64);
        DeviceSession? s;
        lock (Lock) s = _session;
        if (s is null) return "{\"ok\":false,\"blad\":\"panel niepołączony z serwerem\"}";
        byte phase;
        switch (form.GetValueOrDefault("f"))
        {
            case "b": phase = Proto.ViewBegin; break;
            case "u": phase = Proto.ViewUpdate; break;
            case "e": phase = Proto.ViewEnd; break;
            default: return "{\"ok\":false,\"blad\":\"nieznany gest\"}";
        }
        int Num(string k, int max) => int.TryParse(form.GetValueOrDefault(k), out int v) ? Math.Clamp(v, 0, max) : 0;
        int x = Num("x", LcdW - 1), y = Num("y", LcdH - 1), d = Num("d", 2000);
        // The page shows the picture upright, as this server draws it: its pixels are the picture's (the bar off).
        s.WebGesture(phase, x, Math.Clamp(y - BarH, 0, LcdH - BarH - 1), d);
        return "{\"ok\":true}";
    }

    // The panel's glass: the picture's 800 x 448 under the firmware's 32-pixel bar.
    private const int LcdW = 800, LcdH = 480, BarH = 32;

    private static string? Ip()
    {
        DeviceSession? s;
        lock (Lock) s = _session;
        return s?.WebState.Ip;
    }

    private static string? Query(string target, string key)
    {
        int q = target.IndexOf('?');
        if (q < 0) return null;
        foreach (var part in target[(q + 1)..].Split('&'))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && part[..eq] == key) return Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return null;
    }

    private static void Send(Stream s, int code, string type, byte[] body, string extra = "")
    {
        string reason = code switch { 200 => "OK", 204 => "No Content", 404 => "Not Found", 502 => "Bad Gateway", _ => "OK" };
        string head = $"HTTP/1.1 {code} {reason}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\n{extra}" +
                      "Access-Control-Allow-Origin: *\r\nAccess-Control-Expose-Headers: X-Wersja\r\n" +
                      "Cache-Control: no-store\r\nConnection: close\r\n\r\n";
        s.Write(Encoding.ASCII.GetBytes(head));
        s.Write(body);
    }

    // ---------------------------------------------------------------- the page

    private const string Page = """
<!doctype html><html lang=pl><head><meta charset=utf-8>
<meta name=viewport content="width=device-width, initial-scale=1">
<title>Panel WS</title>
<style>
html,body{margin:0;height:100%;background:#0b0c0e;color:#ccc;font:13px system-ui,sans-serif}
#wrap{display:flex;flex-direction:column;align-items:center;justify-content:center;gap:6px;padding:8px;box-sizing:border-box;min-height:100%}
#panel{position:relative;width:min(calc(100vw - 16px),calc((100vh - 78px) * 800 / 480));aspect-ratio:800/480;
  background:#000;box-shadow:0 0 0 1px #333;touch-action:none;user-select:none;-webkit-user-select:none;cursor:default;overflow:hidden}
#panel.mysz{cursor:none}
#bar{position:absolute;left:0;top:0;width:100%;height:6.6667%;display:block}
#img{position:absolute;left:0;top:6.6667%;width:100%;height:93.3333%;-webkit-user-drag:none;pointer-events:none}
#img.cale{top:0;height:100%}
/* The APRS screen's audio waterfall, drawn by this page over the picture (13.12): pixel for pixel, smooth. */
#wf{position:absolute;display:none;pointer-events:none;image-rendering:pixelated;filter:brightness(var(--j,1))}
#zaslona{position:absolute;left:0;right:0;top:6.6667%;bottom:0;display:none;align-items:center;justify-content:center;
  text-align:center;background:rgba(0,0,0,.66);color:#eee;font-size:clamp(14px,2.2vw,22px);padding:24px;box-sizing:border-box;pointer-events:none}
#stopka{color:#777;text-align:center;max-width:900px;line-height:1.5}
/* The browser's own brightness (12.12, user: "suwak jasnosci tylko dla lustra panelu www"): the panel stays as it is. */
#img,#bar{filter:brightness(var(--j,1))}
#jas{display:flex;align-items:center;gap:10px;color:#aaa}
#jas input{width:min(260px,50vw);accent-color:#0078be}
#jasv{min-width:46px;cursor:pointer;color:#ddd;font-variant-numeric:tabular-nums}
#blad{color:#f85149}
/* A phone turned sideways (12.12, user: "telefon w pionie normal, a w poziomie full screen, bez informacji i suwaka
   na dole ... wykrycie orientacji"): the panel alone, as big as the window allows. Upright: as before. */
@media (orientation: landscape) and (pointer: coarse) {
  html,body{background:#000}
  #wrap{padding:0;gap:0;min-height:100vh;min-height:100dvh}
  #panel{width:min(100vw,calc(100vh * 800 / 480));width:min(100vw,calc(100dvh * 800 / 480));box-shadow:none}
  #jas,#stopka{display:none}
}
</style></head><body><div id=wrap>
<div id=panel><canvas id=bar width=800 height=32></canvas><img id=img alt="" draggable=false><canvas id=wf></canvas><div id=zaslona></div></div>
<div id=jas>Jasność podglądu (tylko ta strona) <input type=range id=jasnosc min=50 max=300 step=5 value=100> <span id=jasv title="dwuklik: 100%">100%</span></div>
<div id=stopka>Kliknięcie = dotknięcie panelu · przytrzymanie = przytrzymanie palca · przeciągnięcie = przesunięcie palcem · kółko myszy = przewinięcie. Na ekranie monitora mysz komputera jest myszą 710q (ruch, klik, prawy klik, kółko). <span id=blad></span></div>
</div><script>
(() => {
  const P = document.getElementById('panel'), img = document.getElementById('img'), bar = document.getElementById('bar');
  const zas = document.getElementById('zaslona'), blad = document.getElementById('blad');
  const g = bar.getContext('2d');
  // The brightness of this page's picture only, kept in this browser.
  const jas = document.getElementById('jasnosc'), jasv = document.getElementById('jasv');
  const ustawJ = v => { jas.value = v; P.style.setProperty('--j', v / 100); jasv.textContent = v + '%'; localStorage.setItem('lustro-jasnosc', v); };
  ustawJ(+(localStorage.getItem('lustro-jasnosc') || 100));
  jas.addEventListener('input', () => ustawJ(+jas.value));
  jasv.addEventListener('dblclick', () => ustawJ(100));
  const czekaj = ms => new Promise(r => setTimeout(r, ms));
  let st = { polaczony: false }, wersja = '-1', wcisniety = -1, bladDo = 0;

  // ---- the bar, as the panel's firmware draws it (40 x 32 cells; screens left, sound / lupa / moon / off right)
  const LEWE = [0, 10, 1, 2, 3, 9, 4], PRAWE = [8, 5, 6, 7];   // 13.12: APRS (10) after the monitor, as on the panel
  const ikonaX = b => { const s = LEWE.indexOf(b); return s >= 0 ? s * 40 : 800 - (4 - PRAWE.indexOf(b)) * 40; };
  const ikonaPod = x => x < 280 ? LEWE[Math.floor(x / 40)] : x >= 640 ? PRAWE[Math.min(3, Math.floor((x - 640) / 40))] : -1;
  function rysujPasek() {
    const ciemny = st.ciemny !== false;
    const BG = ciemny ? 'rgb(16,20,16)' : 'rgb(226,229,234)', BTN = ciemny ? 'rgb(57,65,99)' : 'rgb(190,205,225)';
    const FG = ciemny ? '#fff' : 'rgb(40,44,52)';
    g.fillStyle = BG; g.fillRect(0, 0, 800, 32);
    for (const b of [...LEWE, ...PRAWE]) {
      const x = ikonaX(b), cx = x + 20, cy = 16;
      const aktywna = (b < 5 && b === st.ekran) || (b === 9 && st.ekran === 5) || (b === 10 && st.ekran === 6) || (b === 5 && st.lupa) || (b === 6 && st.ciemny);
      const wcis = b === wcisniety, czerwony = !wcis && b === 8 && st.cisza;
      const bg = wcis ? 'rgb(211,211,211)' : czerwony ? 'rgb(206,40,41)' : aktywna ? BTN : BG;
      const fg = wcis ? '#000' : czerwony ? '#fff' : FG;
      g.fillStyle = bg; g.beginPath(); g.roundRect(x + 2, 2, 36, 28, 5); g.fill();
      ikona(b, cx, cy, fg, bg);
    }
    // The middle: where the panel is (the panel itself shows its link's figures there).
    g.fillStyle = ciemny ? 'rgb(150,150,150)' : 'rgb(90,94,102)'; g.font = '15px Consolas, monospace'; g.textAlign = 'center';
    g.fillText(st.polaczony ? 'lustro panelu · ' + (st.ip || '') : 'panel niepołączony', 460, 21);
    krzywa();
  }
  // The panel draws its bar through the picture's own curve (firmware barLutBuild: contrast, gamma,
  // brightness), so the bar is as bright as the picture under it; the same here (12.12).
  function krzywa() {
    const c0 = st.kontrast || 0, gm = st.gamma || 100, br = st.jasnosc == null ? 100 : st.jasnosc;
    if (c0 === 0 && gm === 100 && br >= 100) return;
    const c = Math.max(-255, Math.min(255, c0 * 4)), f = (259 * (c + 255)) / (255 * (259 - c));
    const ex = 100 / Math.max(50, Math.min(300, gm)), b = Math.max(10, Math.min(100, br)) / 100;
    const lut = new Uint8ClampedArray(256);
    for (let i = 0; i < 256; i++) { const v = Math.max(0, Math.min(255, f * (i - 128) + 128)) / 255; lut[i] = Math.round(Math.pow(v, ex) * b * 255); }
    const d = g.getImageData(0, 0, bar.width, bar.height), p = d.data;
    for (let i = 0; i < p.length; i += 4) { p[i] = lut[p[i]]; p[i + 1] = lut[p[i + 1]]; p[i + 2] = lut[p[i + 2]]; }
    g.putImageData(d, 0, 0);
  }
  function ikona(b, cx, cy, fg, bg) {
    g.save(); g.fillStyle = fg; g.strokeStyle = fg; g.lineWidth = 2; g.lineCap = 'round';
    const kolo = (x, y, r, kol) => { g.fillStyle = kol || fg; g.beginPath(); g.arc(x, y, r, 0, 7); g.fill(); g.fillStyle = fg; };
    const linia = (pts) => { g.beginPath(); g.moveTo(pts[0], pts[1]); for (let i = 2; i < pts.length; i += 2) g.lineTo(pts[i], pts[i + 1]); g.stroke(); };
    if (b === 0) { g.strokeRect(cx - 11, cy - 9, 22, 14); g.fillRect(cx - 2, cy + 6, 4, 3); g.fillRect(cx - 7, cy + 9, 14, 2); }
    else if (b === 1) {
      const px = [-13, -8, -6, -4, -1, 2, 4, 6, 9, 13], py = [7, 7, -7, 7, 7, 2, -2, 7, 7, 7], p = [];
      for (let i = 0; i < 10; i++) p.push(cx + px[i], cy + py[i] - 0.5);
      linia(p); g.fillRect(cx - 13, cy + 10, 26, 1.5);
    }
    else if (b === 2) {
      g.lineWidth = 1.5; g.beginPath(); g.arc(cx - 5, cy - 4, 6, 0, 7); g.stroke();
      for (let a = 0; a < 8; a++) { const r = a * 0.785398; linia([cx - 5 + 8.5 * Math.cos(r), cy - 4 + 8.5 * Math.sin(r), cx - 5 + 10.5 * Math.cos(r), cy - 4 + 10.5 * Math.sin(r)]); }
      kolo(cx + 2, cy + 3, 6); kolo(cx + 9, cy + 5, 4); kolo(cx - 4, cy + 6, 4); g.fillRect(cx - 4, cy + 5, 13, 5);
    }
    else if (b === 3) {
      g.beginPath(); g.moveTo(cx + 4, cy - 12); g.lineTo(cx - 7, cy + 2); g.lineTo(cx + 1, cy + 2); g.fill();
      g.beginPath(); g.moveTo(cx - 4, cy + 12); g.lineTo(cx + 7, cy - 2); g.lineTo(cx - 1, cy - 2); g.fill();
    }
    else if (b === 4) {
      for (let a = 0; a < 8; a++) { const r = a * 0.785398; kolo(cx + 9 * Math.cos(r), cy + 9 * Math.sin(r), 3); }
      kolo(cx, cy, 8); kolo(cx, cy, 3, bg);
    }
    else if (b === 5) {
      g.beginPath(); g.arc(cx - 3, cy - 3, 7.5, 0, 7); g.stroke();
      g.lineWidth = 3; linia([cx + 3, cy + 3, cx + 10, cy + 10]);
    }
    else if (b === 6) { kolo(cx, cy, 10); kolo(cx + 6, cy - 4, 9, bg); }
    else if (b === 7) {
      g.lineWidth = 2.5; g.beginPath(); g.arc(cx, cy + 1, 9, -Math.PI / 2 + 0.55, Math.PI * 1.5 - 0.55); g.stroke();
      g.fillRect(cx - 1, cy - 11, 3, 11);
    }
    else if (b === 10) {
      // APRS (13.12): the GPS crosshair, as the firmware draws it
      g.lineWidth = 2; g.beginPath(); g.arc(cx, cy, 5.5, 0, 7); g.stroke();   // as tall as the monitor's icon (13.12)
      kolo(cx, cy, 2);
      g.fillRect(cx - 1, cy - 10, 3, 4); g.fillRect(cx - 1, cy + 7, 3, 4); g.fillRect(cx - 10, cy - 1, 4, 3); g.fillRect(cx + 7, cy - 1, 4, 3);
    }
    else if (b === 9) {
      g.beginPath(); g.roundRect(cx - 12, cy - 7, 17, 14, 3); g.fill();
      g.beginPath(); g.moveTo(cx + 6, cy); g.lineTo(cx + 12, cy - 6); g.lineTo(cx + 12, cy + 6); g.fill();
      kolo(cx - 4, cy, 3, bg);
    }
    else if (b === 8) {
      g.fillRect(cx - 11, cy - 4, 6, 8);
      g.beginPath(); g.moveTo(cx - 6, cy - 4); g.lineTo(cx + 1, cy - 11); g.lineTo(cx + 1, cy + 11); g.lineTo(cx - 6, cy + 4); g.fill();
      if (st.cisza) { g.lineWidth = 3; linia([cx + 4, cy - 6, cx + 12, cy + 6]); linia([cx + 4, cy + 6, cx + 12, cy - 6]); }
      else { g.lineWidth = 1.5; g.beginPath(); g.arc(cx + 1, cy, 5.5, -1.05, 1.05); g.stroke(); g.beginPath(); g.arc(cx + 1, cy, 10.5, -1.05, 1.05); g.stroke(); }
    }
    g.restore();
  }

  // ---- the APRS screen's audio waterfall, drawn here (13.12, user: "widmo audio nadal przycina" - in this view): the
  // panel draws it itself, and the picture here came as a JPEG of the whole screen at most 8 times a second. Now its
  // rows come as the panel gets them (a few a request), wait in a small queue and move in at the server's pace - a
  // fraction of a row every browser frame, the queue kept about 6 deep (a little faster or slower to stay there).
  const WF = document.getElementById('wf'), wg = WF.getContext('2d');
  const ring = document.createElement('canvas'), rg = ring.getContext('2d');
  let wfK = 0, wfX = 0, wfY = 0, wfW = 0, wfH = 0, wfN = 0, wfPal = null, wfJas = -1, wfLut = null, wfTempo = 19.5;
  let wfQ = [], wfPos = 0.999, wfLast = 0, wfDymki = [], wfStart = true;
  const b64 = t => { const s = atob(t || ''), a = new Uint8Array(s.length); for (let i = 0; i < s.length; i++) a[i] = s.charCodeAt(i); return a; };
  function wfLutBuild() {
    const k = Math.max(10, Math.min(100, wfJas)) / 100;
    wfLut = new Uint32Array(256);
    for (let c = 0; c < 256; c++)
      wfLut[c] = (255 << 24 | Math.round(wfPal[3 * c + 2] * k) << 16 | Math.round(wfPal[3 * c + 1] * k) << 8 | Math.round(wfPal[3 * c] * k)) >>> 0;
  }
  function wfWpisz(row) {   // the ring one row down, the row on top
    rg.drawImage(ring, 0, 0, wfW, wfH, 0, 1, wfW, wfH);
    const id = rg.createImageData(wfW, 1), d = new Uint32Array(id.data.buffer);
    for (let i = 0; i < wfW; i++) d[i] = wfLut[row[i]];
    rg.putImageData(id, 0, 0);
  }
  function wfUkryj() { if (wfK) { wfK = 0; WF.style.display = 'none'; wfQ = []; } }
  function wfUstaw(j) {
    if (!j.k || st.skaner || st.ekran !== 6 || !st.polaczony) { wfUkryj(); if (j.n != null) wfN = j.n; return; }
    if (j.pal) wfPal = b64(j.pal);
    if (!wfPal) return;
    if (j.jas !== wfJas) { wfJas = j.jas; wfLutBuild(); }
    const nowy = j.k !== wfK || j.w !== wfW || j.h !== wfH || j.x !== wfX || j.y !== wfY;
    if (nowy) {
      wfK = j.k; wfX = j.x; wfY = j.y; wfW = j.w; wfH = j.h;
      ring.width = wfW; ring.height = wfH + 1;
      rg.fillStyle = '#000'; rg.fillRect(0, 0, wfW, wfH + 1);
      WF.style.left = wfX / 8 + '%'; WF.style.top = (wfY + 32) / 4.8 + '%';
      WF.style.width = wfW / 8 + '%'; WF.style.height = wfH / 4.8 + '%';
      WF.style.display = 'block';
      wfQ = []; wfPos = 0.999; wfStart = true;
    }
    wfDymki = j.dymki || [];
    if (j.tempo) wfTempo = j.tempo;
    const rows = b64(j.rows), cnt = Math.floor(rows.length / wfW);
    // A new waterfall or rows missed (behind more than it shows): straight in, as the panel shows it now.
    const prosto = nowy || j.od !== wfN;
    if (prosto) { for (const q of wfQ) wfWpisz(q); wfQ = []; }
    for (let i = 0; i < cnt; i++) {
      const row = rows.subarray(i * wfW, (i + 1) * wfW);
      if (prosto) wfWpisz(row); else wfQ.push(row);
    }
    while (wfQ.length > 60) wfWpisz(wfQ.shift());
    wfN = j.n;
  }
  async function wfPobierz() {
    for (;;) {
      let j = null;
      try {
        const r = await fetch('/api/panel/wodospad?od=' + wfN + (wfPal ? '' : '&pal=1'), { cache: 'no-store' });
        j = await r.json();
      } catch { }
      if (j) wfUstaw(j); else { wfUkryj(); await czekaj(1000); }
      await czekaj(wfK ? 120 : 600);
    }
  }
  function wfKlatka(t) {
    requestAnimationFrame(wfKlatka);
    if (!wfK) { wfLast = t; return; }
    const dt = wfLast ? Math.min(0.1, (t - wfLast) / 1000) : 0;
    wfLast = t;
    const n = wfQ.length;
    if (wfStart && n >= 4) wfStart = false;   // a few in hand before it starts moving
    const tempo = wfStart || !n ? 0 : wfTempo * Math.max(0.6, Math.min(2.5, 1 + (n - 6) * 0.04));
    wfPos += dt * tempo;
    while (wfPos >= 1 && wfQ.length) { wfWpisz(wfQ.shift()); wfPos -= 1; }
    if (!wfQ.length) { wfPos = Math.min(wfPos, 0.999); if (n) wfStart = false; }
    // The canvas pixel for pixel of the screen it is shown on.
    const dpr = window.devicePixelRatio || 1, cw = Math.max(1, Math.round(WF.clientWidth * dpr)), ch = Math.max(1, Math.round(WF.clientHeight * dpr));
    if (WF.width !== cw || WF.height !== ch) { WF.width = cw; WF.height = ch; }
    const sx = cw / wfW, sy = ch / wfH;
    wg.imageSmoothingEnabled = false;
    // Row 0 of the ring is the newest, coming in: wfPos 0 hidden above, 1 wholly in.
    wg.drawImage(ring, 0, 0, wfW, wfH + 1, 0, (wfPos - 1) * sy, cw, (wfH + 1) * sy);
    // The bubbles over it: the picture's (it has them), not the waterfall.
    for (const [x, y, w, h] of wfDymki) wg.clearRect((x - wfX) * sx, (y - wfY) * sy, w * sx, h * sy);
  }
  requestAnimationFrame(wfKlatka);
  wfPobierz();
  window.wfStan = () => ({ k: wfK, kolejka: wfQ.length, poz: wfPos, start: wfStart });   // for checking it from outside

  // ---- the finger: one request at a time, in order; a newer move replaces one not sent yet
  const kolejka = []; let wysyla = false;
  const DOTYK = '/api/panel/dotyk', MYSZ = '/api/panel/mysz', GEST = '/api/panel/gest';
  function wyslij(p, ruch, url = DOTYK) {
    const ost = kolejka[kolejka.length - 1];
    if (ost && ost.url === url && p.typ === 'kolko' && ost.p.typ === 'kolko') { ost.p.d += p.d; ost.p.x = p.x; ost.p.y = p.y; }
    else if (ruch && ost && ost.ruch && ost.url === url) kolejka[kolejka.length - 1] = { p, ruch, url };
    else kolejka.push({ p, ruch, url });
    if (!wysyla) dalej();
  }
  async function dalej() {
    wysyla = true;
    while (kolejka.length) {
      const { p, url } = kolejka.shift();
      try {
        const r = await fetch(url, { method: 'POST', body: new URLSearchParams(p) });
        const j = await r.json();
        if (!j.ok && !(url === MYSZ && p.typ === 'ruch')) pokazBlad(j.blad || (url === MYSZ ? 'serwer nie przyjął myszy' : 'panel nie przyjął dotyku'));
      } catch { pokazBlad('serwer nie odpowiada'); }
    }
    wysyla = false;
  }
  function pokazBlad(t) { blad.textContent = t; bladDo = Date.now() + 4000; }
  const xy = e => {
    const r = P.getBoundingClientRect();
    return [Math.max(0, Math.min(799, Math.round((e.clientX - r.left) * 800 / r.width))),
            Math.max(0, Math.min(479, Math.round((e.clientY - r.top) * 480 / r.height)))];
  };
  let palec = null, trzymaj = 0, kolkoDo = 0;
  // Two fingers (13.12): gest = { a, b } while both are down; gestReszta = the one left after the other lifted.
  let gest = null;
  const gestReszta = new Set();
  const gestP = f => {
    const a = gest.a, b = gest.b;
    return { f, x: Math.round((a.x + b.x) / 2), y: Math.round((a.y + b.y) / 2), d: Math.round(Math.hypot(a.x - b.x, a.y - b.y)) };
  };
  // ---- the computer's mouse on the monitor screen (12.12): 710q's own cursor - moves, buttons, wheel. One cursor:
  // the page hides its own over the picture (#panel.mysz) and the picture draws 710q's. A finger (phone) stays the panel's.
  const PRZYCISK = { 0: 'lewy', 2: 'prawy' };
  let myszDol = {}, myszNad = false;
  const pulpit = y => st.polaczony && st.ekran === 0 && !st.wyl && !st.skaner && y >= 32;
  const myszTu = (e, y) => {
    const tu = e.pointerType === 'mouse' && pulpit(y);
    if (tu !== myszNad) { myszNad = tu; P.classList.toggle('mysz', tu); }
    return tu;
  };
  const myszPusc = () => {
    for (const b of Object.keys(myszDol)) wyslij({ typ: PRZYCISK[b] + '_gora', x: myszDol[b].x, y: myszDol[b].y }, false, MYSZ);
    myszDol = {};
  };
  // ---- full screen on a phone turned sideways (12.12, user chose: the first touch, no button). A page may hide the
  // browser's bars only on a touch, so the first touch while sideways asks for it and does not go to the panel; the
  // next ones do. Turned upright again, the page leaves full screen. A browser without it (or saying no): touches as ever.
  // The asking is done when the finger LIFTS: a touch's pointerdown gives the page no right to it (the browser said no,
  // user 12.12 "nie wchodzi pelny ekran"), its pointerup does.
  const poziomo = matchMedia('(orientation: landscape) and (pointer: coarse)');
  const pelny = () => document.fullscreenElement || document.webkitFullscreenElement;
  const umie = () => !!(document.documentElement.requestFullscreen || document.documentElement.webkitRequestFullscreen);
  let odmowa = false, czekaPelny = null;   // czekaPelny: the touch that asks for full screen when it lifts
  const naPelny = () => {
    const el = document.documentElement, f = el.requestFullscreen || el.webkitRequestFullscreen;
    try {
      const r = f.call(el, { navigationUI: 'hide' });
      if (r && r.catch) r.catch(() => { odmowa = true; });
    } catch { odmowa = true; }
  };
  const obrot = () => {
    odmowa = false;
    if (!poziomo.matches && pelny()) {
      const w = document.exitFullscreen || document.webkitExitFullscreen;
      try { const r = w.call(document); if (r && r.catch) r.catch(() => {}); } catch { }
    }
  };
  if (poziomo.addEventListener) poziomo.addEventListener('change', obrot); else poziomo.addListener(obrot);
  P.addEventListener('pointerdown', e => {
    if (e.pointerType === 'touch' && !palec && czekaPelny === null && poziomo.matches && !pelny() && !odmowa && umie()) {
      e.preventDefault(); czekaPelny = e.pointerId; return;
    }
    if (czekaPelny !== null) return;   // a second finger while the first one waits to lift
    if (gest || gestReszta.has(e.pointerId)) return;   // a third finger
    if (e.pointerType === 'touch' && palec && e.pointerId !== palec.id) {
      // A second finger (13.12): two fingers zoom - the mirror, the APRS map, the lupa - straight to the server, as the
      // panel's own two fingers do; the panel's finger lifts, and the server takes that lift for nothing.
      if (palec.y >= 32 && st.polaczony && !st.wyl && !st.skaner) {
        e.preventDefault();
        P.setPointerCapture(e.pointerId);
        clearInterval(trzymaj);
        const [x, y] = xy(e), p0 = palec;
        gest = { a: { id: p0.id, x: p0.x, y: p0.y }, b: { id: e.pointerId, x, y } };
        palec = null;
        wyslij(gestP('b'), false, GEST);
        wyslij({ x: p0.x, y: p0.y, ms: 20 });
      }
      return;
    }
    if (!palec) {
      const [mx, my] = xy(e);
      if (myszTu(e, my)) {
        e.preventDefault();
        if (!(e.button in PRZYCISK)) return;
        P.setPointerCapture(e.pointerId);
        myszDol[e.button] = { x: mx, y: my - 32 };
        wyslij({ typ: PRZYCISK[e.button] + '_dol', x: mx, y: my - 32 }, false, MYSZ);
        return;
      }
    }
    if (e.button > 0 || palec) return;
    e.preventDefault();
    P.setPointerCapture(e.pointerId);
    const [x, y] = xy(e);
    palec = { id: e.pointerId, x, y };
    wyslij({ x, y, ms: 2500 });
    // Held longer: the panel's finger would lift after 2.5 s, so it is held again every second.
    trzymaj = setInterval(() => palec && wyslij({ x: palec.x, y: palec.y, ms: 2500 }, true), 1000);
    if (y < 32 && !(st.skaner)) { wcisniety = ikonaPod(x); rysujPasek(); }
  });
  P.addEventListener('pointermove', e => {
    if (gest && (e.pointerId === gest.a.id || e.pointerId === gest.b.id)) {
      const [x, y] = xy(e), f = e.pointerId === gest.a.id ? gest.a : gest.b;
      if (f.x === x && f.y === y) return;
      f.x = x; f.y = y;
      wyslij(gestP('u'), true, GEST);
      return;
    }
    if (!palec && e.pointerType === 'mouse') {
      const [mx, my] = xy(e);
      if (myszTu(e, my)) {
        for (const b in myszDol) myszDol[b] = { x: mx, y: my - 32 };
        wyslij({ typ: 'ruch', x: mx, y: my - 32 }, true, MYSZ);
      } else if (Object.keys(myszDol).length) myszPusc();
      return;
    }
    if (!palec || e.pointerId !== palec.id) return;
    const [x, y] = xy(e);
    if (x === palec.x && y === palec.y) return;
    palec.x = x; palec.y = y;
    wyslij({ x, y, ms: 2500 }, true);
  });
  const pusc = e => {
    if (czekaPelny !== null && e.pointerId === czekaPelny) {
      czekaPelny = null;
      if (e.type === 'pointerup') naPelny();
      return;
    }
    if (gest && (e.pointerId === gest.a.id || e.pointerId === gest.b.id)) {
      // One of the two lifted: the gesture ends; the other finger does nothing more till it lifts too.
      wyslij(gestP('e'), false, GEST);
      gestReszta.add(e.pointerId === gest.a.id ? gest.b.id : gest.a.id);
      gest = null;
      return;
    }
    if (gestReszta.delete(e.pointerId)) return;
    if (!palec && e.pointerType === 'mouse') {
      const b = e.type === 'pointerup' ? [e.button] : Object.keys(myszDol);
      for (const k of b) if (myszDol[k]) {
        const { x, y } = myszDol[k]; delete myszDol[k];
        wyslij({ typ: PRZYCISK[k] + '_gora', x, y }, false, MYSZ);
      }
      return;
    }
    if (!palec || e.pointerId !== palec.id) return;
    clearInterval(trzymaj);
    const { x, y } = palec;
    palec = null;
    wyslij({ x, y, ms: 20 });
    if (wcisniety >= 0) { wcisniety = -1; rysujPasek(); setTimeout(stan, 300); }
  };
  P.addEventListener('pointerup', pusc);
  P.addEventListener('pointercancel', pusc);
  P.addEventListener('pointerleave', e => { if (e.pointerType === 'mouse' && myszNad) { myszNad = false; P.classList.remove('mysz'); } });
  addEventListener('pagehide', () => {
    for (const b of Object.keys(myszDol)) navigator.sendBeacon(MYSZ, new URLSearchParams({ typ: PRZYCISK[b] + '_gora', x: myszDol[b].x, y: myszDol[b].y }));
    myszDol = {};
  });
  P.addEventListener('contextmenu', e => e.preventDefault());
  P.addEventListener('wheel', e => {
    e.preventDefault();
    {
      const [mx, my] = xy(e);
      if (!palec && pulpit(my)) {
        // 710q's own wheel: 120 a notch (Chrome: 100 px a notch; lines x 40)
        const d = Math.round(-e.deltaY * (e.deltaMode === 1 ? 40 : e.deltaMode === 2 ? 1200 : 1.2));
        if (d) wyslij({ typ: 'kolko', x: mx, y: my - 32, d }, false, MYSZ);
        return;
      }
    }
    if (palec || Date.now() < kolkoDo) return;
    kolkoDo = Date.now() + 300;
    const [x, y] = xy(e), d = e.deltaY > 0 ? -140 : 140;
    wyslij({ x, y, x2: x, y2: Math.max(33, Math.min(479, y + d)), ms: 180 });
  }, { passive: false });

  // ---- the picture: the server's (as it goes to the panel); the panel's own screenshot for its scanner page
  async function klatki() {
    for (;;) {
      if (st.skaner) { await zrzut(); await czekaj(1200); continue; }
      try {
        const r = await fetch('/api/panel/klatka?po=' + encodeURIComponent(wersja), { cache: 'no-store' });
        if (r.status === 200) {
          wersja = r.headers.get('X-Wersja') || '-1';
          pokaz(await r.blob(), false);
        } else if (r.status !== 204) await czekaj(1000);
      } catch { await czekaj(1500); }
    }
  }
  async function zrzut() {
    try {
      const r = await fetch('/api/panel/zrzut', { cache: 'no-store' });
      if (r.status === 200) pokaz(await r.blob(), true);
    } catch { await czekaj(1000); }
  }
  function pokaz(blob, cale) {
    const stary = img.src, u = URL.createObjectURL(blob);
    img.onload = () => { if (stary.startsWith('blob:')) URL.revokeObjectURL(stary); };
    img.src = u;
    img.classList.toggle('cale', cale);
    bar.style.visibility = cale ? 'hidden' : 'visible';
  }

  // ---- what the bar and the notes show
  async function stan() {
    try {
      const r = await fetch('/api/panel/stan', { cache: 'no-store' });
      st = await r.json();
    } catch { st = { polaczony: false, bladSerwera: true }; }
    rysujPasek();
    const t = st.bladSerwera ? 'Serwer nie odpowiada.'
            : !st.polaczony ? 'Panel nie jest połączony z serwerem.'
            : st.obrot === 90 ? 'Panel stoi pionowo - ta strona pokazuje go tylko poziomo.'
            : st.wyl ? 'Ekran panelu wygaszony - kliknij, żeby go włączyć.' : '';
    zas.textContent = t;
    zas.style.display = t ? 'flex' : 'none';
    if (!st.skaner && img.classList.contains('cale')) { img.classList.remove('cale'); bar.style.visibility = 'visible'; wersja = '-1'; }
    if (bladDo && Date.now() > bladDo) { blad.textContent = ''; bladDo = 0; }
  }
  rysujPasek();
  stan();
  setInterval(stan, 700);
  klatki();
})();
</script></body></html>
""";
}
