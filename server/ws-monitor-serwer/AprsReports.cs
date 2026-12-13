namespace CydMonitor;

/// <summary>
/// The Dziennik APRS reports for the APRS screen (13.12.2026): the text files APRSBox's report bot writes into
/// data\dziennik - dzien-YYYY-MM-DD.txt (the day 21:00 - 21:00 ending that date), miesiac-YYYY-MM.txt. Read only;
/// the list again a minute on, a file again when it changes.
/// </summary>
internal static class AprsReports
{
    private static string[] _days = Array.Empty<string>(), _months = Array.Empty<string>();
    private static long _listAt = long.MinValue / 2;
    private static readonly Dictionary<string, (DateTime Stamp, string[] Lines)> Cache = new();

    /// <summary>The reports, oldest first: the days' or the months'.</summary>
    public static string[] Files(bool month)
    {
        long now = Environment.TickCount64;
        if (now - _listAt >= 60_000)
        {
            _listAt = now;
            if (AprsData.Folder is { } f && Directory.Exists(Path.Combine(f, "data", "dziennik")))
            {
                string dir = Path.Combine(f, "data", "dziennik");
                _days = Directory.GetFiles(dir, "dzien-*.txt").Order(StringComparer.Ordinal).ToArray();
                _months = Directory.GetFiles(dir, "miesiac-*.txt").Order(StringComparer.Ordinal).ToArray();
            }
        }
        return month ? _months : _days;
    }

    /// <summary>"12.12.2026" for dzien-2026-12-12.txt, "11.2026" for miesiac-2026-11.txt.</summary>
    public static string Label(string path)
    {
        var p = Path.GetFileNameWithoutExtension(path).Split('-');
        return p.Length == 4 ? $"{p[3]}.{p[2]}.{p[1]}" : p.Length == 3 ? $"{p[2]}.{p[1]}" : Path.GetFileName(path);
    }

    public static string[] Lines(string path)
    {
        try
        {
            var stamp = File.GetLastWriteTimeUtc(path);
            if (Cache.TryGetValue(path, out var c) && c.Stamp == stamp) return c.Lines;
            var lines = File.ReadAllLines(path);
            if (Cache.Count > 20) Cache.Clear();
            Cache[path] = (stamp, lines);
            return lines;
        }
        catch (IOException) { return new[] { "nie mogę odczytać raportu" }; }
    }
}
