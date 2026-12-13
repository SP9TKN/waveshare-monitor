namespace CydMonitor;

/// <summary>
/// The local, private settings of this house in tuya.txt (beside the server or in a folder above it, the same file the
/// Tuya keys are in - never in git, a sample in tuya.txt.przyklad): which Tuya plug is the UPS's, which the printer's,
/// where the printer's bridge answers. Kept out of the code (12.12.2026: the repository is public). Read again when the
/// file changes, checked at most every 5 s. A missing key = null: the part that needs it just finds nothing.
/// </summary>
internal static class LocalSettings
{
    private static readonly object Lock = new();
    private static Dictionary<string, string> _values = new();
    private static string? _path;
    private static DateTime _stamp;
    private static long _checkedAt = long.MinValue / 2;   // not MinValue: now - MinValue overflows to below 5000 forever

    /// <summary>The value of "key = value", trimmed; null when the key is missing or empty.</summary>
    public static string? Get(string key)
    {
        lock (Lock)
        {
            Refresh();
            return _values.TryGetValue(key, out var v) && v.Length > 0 ? v : null;
        }
    }

    private static void Refresh()
    {
        long now = Environment.TickCount64;
        if (now - _checkedAt < 5000) return;
        _checkedAt = now;
        _path ??= Find();
        if (_path is null) return;
        try
        {
            var stamp = File.GetLastWriteTimeUtc(_path);
            if (stamp == _stamp) return;
            var values = new Dictionary<string, string>();
            foreach (var line in File.ReadAllLines(_path))
            {
                var t = line.Trim();
                int eq = t.IndexOf('=');
                if (t.Length == 0 || t.StartsWith('#') || eq < 0) continue;
                values[t[..eq].Trim()] = t[(eq + 1)..].Trim();
            }
            _values = values;
            _stamp = stamp;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // kept as it was
    }

    private static string? Find()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            string f = Path.Combine(d.FullName, "tuya.txt");
            if (File.Exists(f)) return f;
        }
        return null;
    }
}
