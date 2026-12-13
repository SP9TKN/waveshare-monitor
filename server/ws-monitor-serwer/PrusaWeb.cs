using System.Text;
using System.Text.Json;

namespace CydMonitor;

/// <summary>
/// The printer's section on the panel's web page (12.12.2026, user: "dodaj do panelu www ws serwer tą samą logikę", and
/// the printer's control panel under the UPS's): what the power screen's card "Prusa — wydruk" shows
/// and does, in a browser. Served on the settings' port (SettingsWeb, 7804), whose panel.js loads /prusa.js next to the
/// UPS's ups.js; the script (prusa\prusa_web.js beside the server's folder) puts itself under the UPS's section.
///  - GET /prusa.js                      the section's script ("%GNIAZDKO%" in it becomes the printer plug's name)
///  - GET /api/prusa/stan?konsola=0|1   prusa-wifi's /api/stan as it is (the router is not reachable from every network)
///  - GET /api/prusa/historia?od=T      prusa-wifi's temperature samples after T (prusa-wifi 1.1; 404 from 1.0)
///  - GET /api/prusa/moc                the printer's plug (tuya.txt: prusa_gniazdko): its power now and its minutes of the last 24 h
///  - POST /api/prusa/polecenie k=…&amp;plik=…  a button by name (PowerScreen.PrusaRequest) - the same as the panel's
/// </summary>
internal static class PrusaWeb
{
    public static bool Handles(string path) => path == "/prusa.js" || path.StartsWith("/api/prusa/");

    public static void Serve(Stream ns, string method, string path, string target, Dictionary<string, string> form)
    {
        const string Json = "application/json; charset=utf-8";
        switch (method, path)
        {
            case ("GET", "/prusa.js"):
                PowerScreen.Load();   // the plugs known (the plug's name below) even if nothing has read them since the start
                if (ScriptPath() is { } p)
                    Respond(ns, 200, "text/javascript; charset=utf-8", Encoding.UTF8.GetBytes(File.ReadAllText(p, Encoding.UTF8)
                        .Replace("\"%GNIAZDKO%\"", JsonSerializer.Serialize(PowerScreen.PrusaPlugLabel))));
                else Respond(ns, 404, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("brak prusa\\prusa_web.js"));
                break;
            case ("GET", "/api/prusa/stan"):
            {
                var (code, body) = PowerScreen.PrusaGet("/api/stan?konsola=" + (Query(target, "konsola") == "1" ? 1 : 0)).GetAwaiter().GetResult();
                Respond(ns, code, Json, body);
                break;
            }
            case ("GET", "/api/prusa/historia"):
            {
                long od = long.TryParse(Query(target, "od"), out long o) ? Math.Max(0, o) : 0;
                var (code, body) = PowerScreen.PrusaGet("/api/historia?od=" + od).GetAwaiter().GetResult();
                Respond(ns, code, Json, body);
                break;
            }
            case ("GET", "/api/prusa/moc"):
                PowerScreen.Load();   // likewise: the plug and its 24 h, whatever screen the panel is on
                Respond(ns, 200, Json, Encoding.UTF8.GetBytes(PowerScreen.PrusaPowerJson()));
                break;
            case ("POST", "/api/prusa/polecenie"):
            {
                var (ok, text) = PowerScreen.PrusaRun(form.GetValueOrDefault("k") ?? "", form.GetValueOrDefault("plik"), "z WWW").GetAwaiter().GetResult();
                Respond(ns, 200, Json, JsonSerializer.SerializeToUtf8Bytes(new { ok, tekst = text }));
                break;
            }
            default:
                Respond(ns, 404, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("nie ma"));
                break;
        }
    }

    /// <summary>prusa\prusa_web.js in the server's folder or one above it (as ups\ups.py is found).</summary>
    private static string? ScriptPath()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            string p = Path.Combine(d.FullName, "prusa", "prusa_web.js");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    private static string? Query(string target, string key)
    {
        int q = target.IndexOf('?');
        if (q < 0) return null;
        foreach (var part in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && Uri.UnescapeDataString(part[..eq]) == key) return Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
        }
        return null;
    }

    private static void Respond(Stream s, int code, string type, byte[] body)
    {
        string reason = code switch { 200 => "OK", 400 => "Bad Request", 404 => "Not Found", 502 => "Bad Gateway", _ => "Status" };
        string head = $"HTTP/1.1 {code} {reason}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\n" +
                      "Access-Control-Allow-Origin: *\r\nAccess-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
                      "Access-Control-Allow-Headers: Content-Type\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        s.Write(Encoding.ASCII.GetBytes(head));
        s.Write(body);
    }
}
