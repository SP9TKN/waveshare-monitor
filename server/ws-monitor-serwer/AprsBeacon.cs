using System.Diagnostics;
using System.Text.Json;

namespace CydMonitor;

/// <summary>
/// "Beacon teraz" from the panel (13.12.2026): exactly what APRSBox's own sidebar button does - its
/// enqueue_beacon_job on its station settings, run by its own Python (.venv) - so the beacon goes into APRSBox's
/// queue (outbound_jobs) and APRSBox sends it, on its interfaces, with its path and comment. This server never
/// transmits anything itself. The panel asks twice first; then 10 s before the next one (as APRSBox's button).
/// </summary>
internal static class AprsBeacon
{
    // The helper, written beside the server's data when first needed. Arguments: APRSBox's folder, then what to do.
    // 13.12 also what is read on the panel (user: read here or anywhere - read everywhere): a conversation (APRSBox's
    // mark_conversation_read, as its messages page when one is opened) and the journal's newest reports (its desktop.ini
    // [journal], as its journal window when opened; through Qt's QSettings - it locks the file as APRSBox's own does).
    private const string Helper = """
        # APRSBox's own calls from the WS panel. Prints one JSON line.
        #   beacon                         - as its "Send beacon" button
        #   read <conversation id>         - a conversation read on the panel
        #   journal <ini> <daily> <month>  - the journal's newest reports read on the panel
        import json, os, sys
        folder = sys.argv[1]
        action = sys.argv[2] if len(sys.argv) > 2 else "beacon"
        os.chdir(folder)
        sys.path.insert(0, folder)
        try:
            if action == "journal":
                from PySide6.QtCore import QSettings
                settings = QSettings(sys.argv[3], QSettings.Format.IniFormat)
                if sys.argv[4]:
                    settings.setValue("journal/read_daily", sys.argv[4])
                if sys.argv[5]:
                    settings.setValue("journal/read_monthly", sys.argv[5])
                settings.sync()
                ok, message = settings.status() == QSettings.Status.NoError, ""
            else:
                from app.desktop.bootstrap import configure_environment
                configure_environment()
                if action == "read":
                    from app.services.messages import mark_conversation_read
                    mark_conversation_read(int(sys.argv[3]))
                    ok, message = True, ""
                else:
                    from app.services.content import get_station_settings
                    from app.services.outbound import enqueue_beacon_job
                    ok, message = enqueue_beacon_job(get_station_settings())
            print(json.dumps({"ok": bool(ok), "message": str(message or "")}))
        except Exception as exc:
            print(json.dumps({"ok": False, "message": str(exc)}))
        """;

    private static long _busyUntil = long.MinValue / 2;
    private static int _running;

    /// <summary>Not before then (the 10 s after a beacon, or one still being queued).</summary>
    public static bool Ready => _running == 0 && Environment.TickCount64 >= _busyUntil;

    /// <summary>Queue a beacon in APRSBox; done gets the answer for the panel (ok, a line to show).</summary>
    public static void Send(Action<bool, string> done)
    {
        if (!Ready || Interlocked.Exchange(ref _running, 1) == 1) return;
        _ = Task.Run(() =>
        {
            bool ok = false;
            string text;
            try { (ok, text) = Run("beacon"); text = ok ? "beacon w kolejce APRSBox" : "beacon: " + text; }
            catch (Exception e) { text = "beacon: " + e.Message; }
            finally
            {
                _busyUntil = Environment.TickCount64 + 10_000;
                Interlocked.Exchange(ref _running, 0);
            }
            Console.WriteLine($"[aprs] beacon z panelu: {(ok ? "w kolejce APRSBox" : "nie wyszedł")} - {text}");
            done(ok, text);
        });
    }

    /// <summary>The offline check (--aprstest) draws the screens: nothing is written to APRSBox then.</summary>
    public static bool Offline;
    private static readonly HashSet<string> Busy = new();

    /// <summary>A conversation read on the panel: read in APRSBox too (in the background, once at a time).</summary>
    public static void MarkRead(long conversationId) =>
        Background("przeczytana rozmowa " + conversationId, "read", conversationId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>The journal's newest reports read on the panel: read in APRSBox too.</summary>
    public static void JournalRead(string ini, string daily, string monthly) =>
        Background("dziennik przeczytany", "journal", ini, daily, monthly);

    private static void Background(string what, params string[] args)
    {
        if (Offline) return;
        lock (Busy) if (!Busy.Add(what)) return;
        _ = Task.Run(() =>
        {
            try
            {
                var (ok, text) = Run(args);
                Console.WriteLine($"[aprs] {what}: {(ok ? "zapisane w APRSBox" : "nie wyszlo - " + text)}");
                if (ok) AprsData.ReadSoon();   // its data again at once (the panel already shows it read)
            }
            catch (Exception e) { Console.WriteLine($"[aprs] {what}: {e.Message}"); }
            finally { lock (Busy) Busy.Remove(what); }
        });
    }

    private static (bool Ok, string Text) Run(params string[] args)
    {
        if (AprsData.Folder is not { } folder) return (false, "brak aprsbox_folder w tuya.txt");
        string py = Path.Combine(folder, ".venv", "Scripts", "python.exe");
        if (!File.Exists(py)) return (false, "brak Pythona APRSBox (.venv)");
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ws-monitor-serwer");
        Directory.CreateDirectory(dir);
        string script = Path.Combine(dir, "aprs-beacon.py");
        if (!File.Exists(script) || File.ReadAllText(script) != Helper) File.WriteAllText(script, Helper);
        var psi = new ProcessStartInfo(py)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = folder,
        };
        psi.ArgumentList.Add("-I");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add(folder);
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Python się nie uruchomił");
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(30_000)) { try { p.Kill(); } catch (InvalidOperationException) { } return (false, "APRSBox nie odpowiedział w 30 s"); }
        string line = outTask.Result.Trim().Split('\n').LastOrDefault()?.Trim() ?? "";
        try
        {
            using var d = JsonDocument.Parse(line);
            bool ok = d.RootElement.GetProperty("ok").GetBoolean();
            string msg = d.RootElement.GetProperty("message").GetString() ?? "";
            return (ok, msg);
        }
        catch (JsonException)
        {
            string err = errTask.Result.Trim();
            return (false, err.Length > 0 ? err.Split('\n').Last().Trim() : "brak odpowiedzi");
        }
    }
}
