using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CydMonitor;

/// <summary>
/// The panel's settings and its Tuya devices in a browser (27.11, user: "w panelu www uwzglednij
/// konfiguracje ktora jest na ekranie" and "dodawanie nowych urzadzen"):
///  - the rows of the panel's own settings screen (PanelScreens.SettingRows), read and set through
///    the connected panel's session exactly as a finger on the screen would (so the screen, the
///    picture and settings.json follow);
///  - per Tuya plug its place on the power screen (0 = hidden) with where it is read from;
///  - per metering plug what it is plugged into, the wall or another plug (4.12: the sums count it once);
///  - "Szukaj nowych urządzeń": the account's device list fetched from the Tuya cloud again
///    (tuya\urzadzenia.py - devices paired in the Tuya app, with their keys) and tuya\poller.py
///    started anew to read them; it finds them on the home network by itself.
///
/// The panel's own page (http://panel/) loads /panel.js from here and draws all this in a section
/// of its own - hence every answer allows any origin. /  is the same as a page of its own.
/// Port 7804, local network (the firewall rule is the program's, LocalSubnet); no sign-in, as on
/// the panel's page.
/// </summary>
internal static class SettingsWeb
{
    public const int Port = Proto.Port + 6;
    private static readonly object Lock = new();
    private static DeviceSession? _session;
    private static volatile bool _searching;
    private static volatile string _result = "";
    private static readonly HashSet<string> CameraCategories = new() { "cdsxj", "sp", "wf_sp" };

    private static Options? _opt;
    private static volatile string _feedResult = "";

    public static void Start(Options opt)
    {
        _opt = opt;
        new Thread(AcceptLoop) { IsBackground = true, Name = "www-ustawienia" }.Start();
    }

    public static void PanelUp(DeviceSession s) { lock (Lock) _session = s; PanelWeb.Up(s); }

    public static void PanelDown(DeviceSession s) { lock (Lock) if (ReferenceEquals(_session, s)) _session = null; PanelWeb.Down(s); }

    // ---------------------------------------------------------------- HTTP

    private static void AcceptLoop()
    {
        TcpListener? listener = null;
        for (bool told = false; listener is null; )
        {
            var l = new TcpListener(IPAddress.Any, Port);
            try
            {
                l.Start();
                listener = l;
                Console.WriteLine($"[www] ustawienia panelu i urzadzenia Tuya: port {Port}{(told ? " odzyskany" : "")}");
            }
            catch (SocketException e)
            {
                l.Stop();
                // The server being replaced can hold the port for a moment.
                if (!told) Console.WriteLine($"[www] port {Port} niedostepny, ponawiam: {e.Message}");
                told = true;
                Thread.Sleep(2000);
            }
        }
        while (true)
        {
            TcpClient c;
            try { c = listener.AcceptTcpClient(); }
            catch (SocketException) { Thread.Sleep(200); continue; }
            _ = Task.Run(() => Serve(c));
        }
    }

    private static void Serve(TcpClient c)
    {
        using (c)
        {
            try
            {
                c.ReceiveTimeout = 5000;
                c.SendTimeout = 5000;
                var ns = c.GetStream();
                var buf = new byte[16384];
                int got = 0, headEnd = -1;
                while (headEnd < 0 && got < buf.Length)
                {
                    int n = ns.Read(buf, got, buf.Length - got);
                    if (n <= 0) return;
                    got += n;
                    headEnd = buf.AsSpan(0, got).IndexOf("\r\n\r\n"u8);
                }
                if (headEnd < 0) return;
                var lines = Encoding.ASCII.GetString(buf, 0, headEnd).Split("\r\n");
                var first = lines[0].Split(' ');
                if (first.Length < 2) return;
                string method = first[0], path = first[1].Split('?')[0];
                int length = 0;
                foreach (var l in lines.Skip(1))
                    if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) int.TryParse(l[15..].Trim(), out length);
                length = Math.Clamp(length, 0, 8192);
                var body = new byte[length];
                int have = Math.Min(length, got - (headEnd + 4));
                Array.Copy(buf, headEnd + 4, body, 0, have);
                while (have < length)
                {
                    int n = ns.Read(body, have, length - have);
                    if (n <= 0) break;
                    have += n;
                }
                var form = Form(Encoding.UTF8.GetString(body, 0, have));

                switch (method, path)
                {
                    case ("OPTIONS", _):
                        Respond(ns, 204, "text/plain", []);
                        break;
                    // The printer's section of the page (12.12, PrusaWeb): its script and prusa-wifi's answers through here.
                    case (_, _) when PrusaWeb.Handles(path):
                        PrusaWeb.Serve(ns, method, path, first[1], form);
                        break;
                    case ("GET", "/"):
                        Respond(ns, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(Page));
                        break;
                    // The panel in a browser, clickable (12.12, user: "nie bmp a w pełni klikalny panel ale w wersji web").
                    case (_, "/ekran"):
                    case (_, _) when path.StartsWith("/api/panel/", StringComparison.Ordinal):
                        PanelWeb.Serve(ns, method, path, first[1], form);
                        break;
                    case ("GET", "/panel.js"):
                        Respond(ns, 200, "text/javascript; charset=utf-8", Encoding.UTF8.GetBytes(Script));
                        break;
                    case ("GET", "/api/ustawienia"):
                        Respond(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(StateJson()));
                        break;
                    case ("POST", "/api/ustaw"):
                        if (int.TryParse(form.GetValueOrDefault("row"), out int row) && int.TryParse(form.GetValueOrDefault("value"), out int value))
                        {
                            DeviceSession? s;
                            lock (Lock) s = _session;
                            s?.WebSet(row, value);
                        }
                        Respond(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(StateJson()));
                        break;
                    // Measuring only (03.12), while running: the UDP window's ceiling (okno=N), strip packing
                    // (pakuj=0|1) and the spacing between datagrams (odstep=us). Not on the page; a restart
                    // goes back to the defaults in UdpEngine.
                    case ("POST", "/api/diag"):
                        if (int.TryParse(form.GetValueOrDefault("okno"), out int okno))
                        {
                            UdpEngine.MaxCwnd = Math.Clamp(okno, 4, 28);
                            Console.WriteLine($"\n  [udp] okno ustawione na {UdpEngine.MaxCwnd} (pomiar przez 7804)");
                        }
                        if (form.TryGetValue("pakuj", out var pakuj))
                        {
                            UdpEngine.Packing = pakuj == "1";
                            Console.WriteLine($"\n  [udp] pakowanie {(UdpEngine.Packing ? "od najwiekszych" : "po kolei")} (pomiar przez 7804)");
                        }
                        if (int.TryParse(form.GetValueOrDefault("odstep"), out int odstep))
                        {
                            UdpEngine.SpacingUs = Math.Clamp(odstep, 300, 3000);
                            Console.WriteLine($"\n  [udp] odstep miedzy datagramami {UdpEngine.SpacingUs} us (pomiar przez 7804)");
                        }
                        Respond(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(
                            $"{{\"okno\":{UdpEngine.MaxCwnd},\"pakuj\":{(UdpEngine.Packing ? 1 : 0)},\"odstep\":{UdpEngine.SpacingUs}}}"));
                        break;
                    // Measuring only (03.12): the scanner's lupa of radio 0 / 1 as it would look now (PNG).
                    case ("GET", "/api/diag/lupa0"):
                    case ("GET", "/api/diag/lupa1"):
                        Respond(ns, 200, "image/png", ScannerScreen.PreviewPng(path[^1] - '0'));
                        break;
                    // The weather templates for the server's own photos (4.12, WeatherHistory): the Heltec's pages, and its
                    // data with the charts' gaps filled from the server's memory.
                    case ("GET", "/tpldata"):
                        if (WeatherHistory.Tpldata() is { } td) Respond(ns, 200, "application/json; charset=utf-8", td);
                        else Respond(ns, 502, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Heltec nie odpowiada"));
                        break;
                    case ("GET", "/gallery1" or "/gallery2" or "/gallery3" or "/gallery4"):
                        if (WeatherHistory.Page(path[^1] - '0') is { } page) Respond(ns, 200, "text/html; charset=utf-8", page);
                        else Respond(ns, 502, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Heltec nie odpowiada"));
                        break;
                    case ("POST", "/api/zasilanie"):
                        SetFeed(form.GetValueOrDefault("id") ?? "", form.GetValueOrDefault("z") ?? "");
                        Respond(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(StateJson()));
                        break;
                    case ("POST", "/api/szukaj"):
                        if (!_searching)
                        {
                            _searching = true;
                            _result = "pobieram listę urządzeń z chmury Tuya…";
                            _ = Task.Run(Search);
                        }
                        Respond(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(StateJson()));
                        break;
                    default:
                        Respond(ns, 404, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("nie ma"));
                        break;
                }
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
        }
    }

    private static Dictionary<string, string> Form(string s)
    {
        var d = new Dictionary<string, string>();
        foreach (var part in s.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            string k = eq < 0 ? part : part[..eq], v = eq < 0 ? "" : part[(eq + 1)..];
            d[Uri.UnescapeDataString(k.Replace('+', ' '))] = Uri.UnescapeDataString(v.Replace('+', ' '));
        }
        return d;
    }

    private static void Respond(Stream s, int code, string type, byte[] body)
    {
        string reason = code switch { 200 => "OK", 204 => "No Content", 404 => "Not Found", 502 => "Bad Gateway", _ => "OK" };
        string head = $"HTTP/1.1 {code} {reason}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\n" +
                      "Access-Control-Allow-Origin: *\r\nAccess-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
                      "Access-Control-Allow-Headers: Content-Type\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        s.Write(Encoding.ASCII.GetBytes(head));
        s.Write(body);
    }

    // ---------------------------------------------------------------- what the page shows

    private static string StateJson()
    {
        PowerScreen.Load();   // the plugs fresh, whatever screen the panel is on
        DeviceSession? s;
        lock (Lock) s = _session;
        var rowsJson = new JsonArray();
        if (s is not null)
        {
            var rows = PanelScreens.SettingRows;
            var plugs = PowerScreen.AllPlugs;
            var infos = PowerScreen.Infos.ToDictionary(p => p.Id);
            for (int i = 0; i < rows.Length; i++)
            {
                var r = rows[i];
                var o = new JsonObject { ["i"] = i, ["label"] = r.Label, ["value"] = s.WebValue(i) };
                if (r.Options is null)   // a slider or a drop-down list on the panel: a value from Min to Max
                {
                    o["min"] = r.Min;
                    o["max"] = r.Max;
                    var texts = new JsonArray();
                    for (int v = r.Min; v <= r.Max; v++) texts.Add(r.Show(v));
                    o["texts"] = texts;
                }
                else
                {
                    var opts = new JsonArray();
                    foreach (var x in r.Options!) opts.Add(x);
                    o["options"] = opts;
                }
                int k = i - PanelScreens.PlugRow0;
                if (k >= 0 && k < plugs.Count && infos.TryGetValue(plugs[k].Id, out var pi))
                    o["plug"] = new JsonObject { ["name"] = pi.Name, ["src"] = pi.Src, ["online"] = pi.Online, ["w"] = pi.W };
                rowsJson.Add(o);
            }
        }
        // Which plug each metering plug is plugged into (none = the wall): works with the panel off too.
        var feeds = new JsonArray();
        foreach (var (id, name) in PowerScreen.Meters)
            feeds.Add(new JsonObject { ["id"] = id, ["name"] = name, ["z"] = PowerScreen.Parents.GetValueOrDefault(id, "") });
        return new JsonObject
        {
            ["panel"] = s is not null,
            ["szukam"] = _searching,
            ["wynik"] = _result,
            ["rows"] = rowsJson,
            ["zasilanie"] = feeds,
            ["zwynik"] = _feedResult,
        }.ToJsonString();
    }

    /// <summary>
    /// A plug plugged into another (parent) or into the wall (""): kept in the options, the power
    /// screen's sums count it once (4.12). Refused: an unknown plug, itself, a loop.
    /// </summary>
    private static void SetFeed(string id, string parent)
    {
        var opt = _opt;
        if (opt is null) return;
        PowerScreen.Load();   // the plugs known even if nothing has read them since the server started
        var meters = PowerScreen.Meters.ToDictionary(m => m.Id, m => m.Name);
        if (!meters.TryGetValue(id, out var name) || (parent.Length > 0 && !meters.ContainsKey(parent)) || parent == id)
        {
            _feedResult = "nie: nieznane gniazdko";
            return;
        }
        var map = new Dictionary<string, string>(PowerScreen.Parents);
        if (parent.Length == 0) map.Remove(id);
        else
        {
            // A loop (A in B, B in A) would leave both out of the sums.
            var seen = new HashSet<string> { id };
            for (string? up = parent; up is not null; up = map.GetValueOrDefault(up))
                if (!seen.Add(up))
                {
                    _feedResult = $"nie: {meters[parent]} jest już wpięte (pośrednio) w {name} - to byłaby pętla";
                    return;
                }
            map[id] = parent;
        }
        // A new dictionary, not the old one changed: a save on the panel's thread may be writing the old one.
        opt.PlugParents = map;
        opt.Save();
        PowerScreen.Parents = new Dictionary<string, string>(map);
        _feedResult = parent.Length == 0 ? $"{name}: ze ściany" : $"{name}: wpięte w {meters[parent]} - sumy liczą je raz";
        Console.WriteLine($"\n  [www] zasilanie: {name} -> {(parent.Length == 0 ? "sciana" : meters[parent])}");
    }

    // ---------------------------------------------------------------- new devices

    private static List<(string Id, string Name, string Category)> Devices()
    {
        var list = new List<(string, string, string)>();
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            string f = Path.Combine(d.FullName, "tuya", "urzadzenia.json");
            if (!File.Exists(f)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(f));
                foreach (var x in doc.RootElement.GetProperty("devices").EnumerateArray())
                    list.Add((x.GetProperty("id").GetString() ?? "", x.TryGetProperty("name", out var n) ? n.GetString() ?? "?" : "?",
                              x.TryGetProperty("category", out var c) ? c.GetString() ?? "" : ""));
            }
            catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException) { }
            break;
        }
        return list;
    }

    private static void Search()
    {
        try
        {
            var before = Devices();
            var (ok, output) = PowerScreen.FetchDeviceList();
            if (!ok)
            {
                string why = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "";
                _result = "nie udało się pobrać listy z chmury Tuya" + (why.Length > 0 ? ": " + why : "");
                Console.WriteLine($"\n  [www] szukanie urzadzen: {_result}");
                return;
            }
            var after = Devices();
            var known = before.Select(x => x.Id).ToHashSet();
            var now = after.Select(x => x.Id).ToHashSet();
            var added = after.Where(x => !known.Contains(x.Id)).ToList();
            var gone = before.Where(x => !now.Contains(x.Id)).ToList();
            _result = "uruchamiam odczyt od nowa…";
            PowerScreen.RestartPoller();
            var parts = new List<string> { $"na koncie: {after.Count} urządzeń" };
            if (added.Count > 0)
                parts.Add("nowe: " + string.Join(", ", added.Select(x => CameraCategories.Contains(x.Category) ? x.Name + " (kamera)" : x.Name)) +
                          " - na ekranie Prąd za kilka sekund");
            if (gone.Count > 0) parts.Add("usunięte z konta: " + string.Join(", ", gone.Select(x => x.Name)));
            if (added.Count == 0 && gone.Count == 0) parts.Add("nic nowego (zmienione nazwy już są)");
            _result = string.Join(" · ", parts);
            Console.WriteLine($"\n  [www] szukanie urzadzen: {_result}");
        }
        catch (Exception e)
        {
            _result = "błąd: " + e.Message;
            Console.WriteLine($"\n  [www] szukanie urzadzen: {e}");
        }
        finally { _searching = false; }
    }

    // ---------------------------------------------------------------- the page

    private const string Page = """
<!doctype html><html lang=pl><head><meta charset=utf-8>
<meta name=viewport content="width=device-width, initial-scale=1">
<title>Panel: ustawienia i urządzenia</title>
<style>
body{font:15px system-ui,sans-serif;background:#111;color:#eee;margin:0 auto;padding:20px;max-width:520px}
h1{font-size:18px;margin:0 0 4px} h2{font-size:15px;margin-top:28px}
.row{margin:16px 0} .row label{display:flex;justify-content:space-between;margin-bottom:6px}
.row .val{color:#f5c518;font-variant-numeric:tabular-nums} input[type=range]{width:100%}
select,button{width:100%;padding:10px;border-radius:8px;border:1px solid #444;background:#1c1c1c;color:#eee;font-size:15px;box-sizing:border-box}
button{background:#f5c518;color:#111;font-weight:600;border:0;margin-top:4px} button:disabled{opacity:.6}
.note{color:#888;font-size:12px;margin-top:6px;line-height:1.5}
.link{display:block;padding:12px;border-radius:8px;background:#f5c518;color:#111;font-weight:600;text-align:center;text-decoration:none;margin-bottom:10px}
.link2{background:#2a2a2a;color:#eee}
</style></head><body>
<!-- The same link as on the panel's own page (12.12, user: "czemu ekran nie jest pod buttonem jak na .234"):
     panel.js turns it into "Panel w przeglądarce (klikalny)", and the UPS's and the printer's sections go under it. -->
<a href="/api/screen.bmp" target=_blank class="link link2">Podgląd ekranu panelu</a>
<h1>Waveshare Monitor: serwer</h1>
<div id=serwer></div>
<script src="/panel.js"></script>
</body></html>
""";

    private const string Script = """
(() => {
  const me = document.currentScript;
  const base = me && me.src ? new URL(me.src).origin : '';
  // The panel's screen (12.12): its link opens the panel in a browser, clickable, from this server. The link's
  // href stays /api/screen.bmp (the UPS's and the printer's sections find their place by it).
  const ekran = document.querySelector('a[href="/api/screen.bmp"]');
  if (ekran && base && !ekran.dataset.lustro) {
    ekran.dataset.lustro = '1';
    ekran.textContent = 'Panel w przeglądarce (klikalny)';
    ekran.addEventListener('click', e => { e.preventDefault(); window.open(base + '/ekran', '_blank'); });
  }
  let root = document.getElementById('serwer');
  if (!root) { root = document.createElement('div'); root.id = 'serwer'; document.body.appendChild(root); }
  root.innerHTML =
    '<h2>Ustawienia z ekranu panelu</h2><div class=note id=srv-note></div><div id=srv-rows></div>' +
    '<h2>Urządzenia Tuya (ekran Prąd)</h2>' +
    '<div class=note>Miejsce kafelka: 1 = lewy górny róg, 4 = prawy górny, 5 = lewy dolny, dalsze niżej (ekran się przewija). „ukryte” = nie ma go na ekranie.</div>' +
    '<div id=srv-plugs></div>' +
    '<h2>Zasilanie (sumy na ekranie Prąd)</h2>' +
    '<div class=note>Gniazdko wpięte w inne gniazdko pomiarowe jest już w jego odczycie: sumy W, A, kWh i zł liczą je tylko raz (osobno tylko wtedy, gdy tamto jest offline). Kafelki dalej pokazują każde gniazdko osobno.</div>' +
    '<div id=srv-zas></div><div class=note id=srv-zwynik></div>' +
    '<div class=row><button id=srv-szukaj>Szukaj nowych urządzeń</button><div class=note id=srv-wynik></div>' +
    '<div class=note>Nowe gniazdko najpierw dodaj w aplikacji Tuya (tam łączy się z WiFi), potem kliknij tutaj: serwer pobierze jego klucz z chmury, a program sam znajdzie je w sieci domowej.</div></div>';
  const $ = id => document.getElementById(id);
  const esc = s => String(s).replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
  let shape = '', zshape = '', byI = {};
  function feeds(j) {
    const z = j.zasilanie || [];
    const s = z.map(p => p.id + '/' + p.name).join('|');
    if (s !== zshape) {
      zshape = s;
      $('srv-zas').innerHTML = z.map(p =>
        `<div class=row><label>${esc(p.name)}</label><select data-z="${esc(p.id)}"><option value="">ze ściany</option>` +
        z.filter(q => q.id !== p.id).map(q => `<option value="${esc(q.id)}">wpięte w: ${esc(q.name)}</option>`).join('') +
        '</select></div>').join('');
      root.querySelectorAll('[data-z]').forEach(el =>
        el.addEventListener('change', () => call('/api/zasilanie', { id: el.dataset.z, z: el.value })));
    }
    root.querySelectorAll('[data-z]').forEach(el => {
      const p = z.find(q => q.id === el.dataset.z);
      if (p && document.activeElement !== el) el.value = p.z || '';
    });
    $('srv-zwynik').textContent = j.zwynik || '';
  }
  function where(p) {
    if (!p) return '';
    const from = p.online === false ? 'offline' : p.src === 'lan' ? 'sieć domowa, co 5 s' : p.src === 'chmura' ? 'chmura, co 3 min' : p.src === 'ups' ? 'UPS przez NUT (ups.py)' : p.src === 'prusa' ? 'drukarka przez prusa-wifi (router)' : '…';
    return from + (p.w == null || p.online === false ? '' : ' · ' + p.w.toFixed(p.w < 100 ? 1 : 0).replace('.', ',') + ' W');
  }
  function build(j) {
    const sets = j.rows.filter(r => !r.plug), plugs = j.rows.filter(r => r.plug);
    $('srv-rows').innerHTML = sets.map(r => r.options
      ? `<div class=row><label>${esc(r.label)}</label><select data-i=${r.i}>${r.options.map((o, k) => `<option value=${k}>${esc(o)}</option>`).join('')}</select></div>`
      : `<div class=row><label>${esc(r.label)} <span class=val id=srv-v${r.i}></span></label><input type=range data-i=${r.i} min=${r.min} max=${r.max} step=1></div>`).join('');
    $('srv-plugs').innerHTML = plugs.map(r =>
      `<div class=row><label>${esc(r.plug.name)} <span class=val style="color:#999" id=srv-s${r.i}></span></label>` +
      `<select data-i=${r.i}>${r.texts.map((t, k) => `<option value=${r.min + k}>${esc(t)}</option>`).join('')}</select></div>`).join('');
    root.querySelectorAll('[data-i]').forEach(el => {
      const i = +el.dataset.i;
      if (el.type === 'range')
        el.addEventListener('input', () => { const r = byI[i]; if (r) $('srv-v' + i).textContent = r.texts[el.value - r.min]; });
      el.addEventListener('change', () => send(i, el.value));
    });
  }
  function show(j) {
    byI = {};
    j.rows.forEach(r => byI[r.i] = r);
    const s = j.rows.map(r => r.label + '/' + (r.options ? r.options.length : r.max)).join('|');
    if (s !== shape) { shape = s; build(j); }
    j.rows.forEach(r => {
      const el = root.querySelector(`[data-i="${r.i}"]`);
      if (el && document.activeElement !== el) el.value = r.value;
      const v = $('srv-v' + r.i);
      if (v && r.texts && document.activeElement !== el) v.textContent = r.texts[r.value - r.min];
      const w = $('srv-s' + r.i);
      if (w) w.textContent = where(r.plug);
    });
    $('srv-note').textContent = j.panel
      ? 'To samo co ekran Ustawienia na panelu; zmiana działa od razu.'
      : 'Panel nie jest teraz połączony z serwerem - ustawienia pokażą się, gdy się połączy.';
    const b = $('srv-szukaj');
    b.disabled = !!j.szukam;
    b.textContent = j.szukam ? 'Szukam…' : 'Szukaj nowych urządzeń';
    $('srv-wynik').textContent = j.wynik || '';
    feeds(j);
  }
  async function call(path, body) {
    try {
      const r = await fetch(base + path, body ? { method: 'POST', body: new URLSearchParams(body) } : {});
      show(await r.json());
    } catch { $('srv-note').textContent = 'Serwer nie odpowiada (port 7804).'; }
  }
  const send = (i, v) => call('/api/ustaw', { row: i, value: v });
  $('srv-szukaj').addEventListener('click', () => call('/api/szukaj', { teraz: 1 }));
  call('/api/ustawienia');
  setInterval(() => call('/api/ustawienia'), 3000);
  // The UPS's section (12.12, user: "pod podglad ekranu panelu daj podglad ups"): ups\ups.py serves it on port 7807
  // of this computer; it puts itself under the panel's screen preview.
  if (base && !window.upsWczytany) {
    window.upsWczytany = true;
    const u = new URL(base); u.port = '7807'; u.pathname = '/ups.js';
    const s = document.createElement('script'); s.src = u.href; s.async = true;
    s.onerror = () => {
      const a = document.querySelector('a[href="/api/screen.bmp"]');
      if (!a) return;
      const n = document.createElement('div'); n.className = 'note'; n.style.margin = '0 0 12px';
      n.textContent = 'UPS panel sterowania: skrypt ups.py nie odpowiada (port 7807 na serwerze).';
      a.insertAdjacentElement('afterend', n);
    };
    document.head.appendChild(s);
  }
  // The printer's section (12.12, user: the printer's control panel under the UPS's): from this
  // server (PrusaWeb), under the UPS's section.
  if (base && !window.prusaWczytany) {
    window.prusaWczytany = true;
    const s2 = document.createElement('script'); s2.src = base + '/prusa.js'; s2.async = true;
    document.head.appendChild(s2);
  }
})();
""";
}
