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
    // The helper, written beside the server's data when first needed. Argument: APRSBox's folder.
    private const string Helper = """
        # Beacon now from the WS panel: APRSBox's own call, as its "Send beacon" button. Prints one JSON line.
        import json, os, sys
        folder = sys.argv[1]
        os.chdir(folder)
        sys.path.insert(0, folder)
        try:
            from app.desktop.bootstrap import configure_environment
            configure_environment()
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
            try { (ok, text) = Run(); }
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

    private static (bool Ok, string Text) Run()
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
            return (ok, ok ? "beacon w kolejce APRSBox" : "beacon: " + msg);
        }
        catch (JsonException)
        {
            string err = errTask.Result.Trim();
            return (false, "beacon: " + (err.Length > 0 ? err.Split('\n').Last().Trim() : "brak odpowiedzi"));
        }
    }
}
