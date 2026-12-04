using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CydMonitor;

/// <summary>
/// The memory of the weather templates' charts (4.12, user: "daj jakąś pamięć wykresów gdyby połączenie
/// się utraciło"). The Heltec V3 keeps the Bresser's last 12 h - /tpldata's ourHist: temp, hum, press,
/// rain, a value a minute, the last one now - only in its RAM: a restart starts the charts empty (4.12:
/// 3 h of 12). The server reads /tpldata every 5 minutes and keeps every minute's values for 13 h in
/// pogoda-historia.json (a restart of either keeps them). The templates are photographed through the
/// server (SettingsWeb, port 7804: /gallery1..4 = the Heltec's own pages, /tpldata = its data with the
/// charts' gaps filled from here); the Heltec's own page in a browser is as it was.
/// </summary>
internal static class WeatherHistory
{
    public const string Heltec = "http://192.168.0.25";   // DHCP reservation on the router (since 2026-12-03)
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Options.DataFolder, "pogoda-historia.json");
    private static readonly string[] Keys = { "temp", "hum", "press", "rain" };
    private const int KeepMin = 13 * 60, ReadMs = 300_000;
    private static readonly object Lock = new();
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static SortedDictionary<long, double?[]>? _byMin;   // unix minute -> the four values
    private static Thread? _thread;

    /// <summary>From the server's start: the Heltec's charts read every 5 minutes into the memory.</summary>
    public static void Start()
    {
        lock (Lock)
        {
            if (_thread is not null) return;
            _thread = new Thread(() =>
            {
                while (true)
                {
                    Read();
                    Thread.Sleep(ReadMs);
                }
            }) { IsBackground = true, Name = "weather-history", Priority = ThreadPriority.BelowNormal };
            _thread.Start();
        }
    }

    /// <summary>The Heltec's data read now, its charts taken into the memory; false when it does not answer.</summary>
    public static bool Read() => Data() is not null;

    /// <summary>
    /// /tpldata for the photographed pages: the Heltec's own, with every minute its charts have no value
    /// for filled from the memory. Null when the Heltec does not answer.
    /// </summary>
    public static byte[]? Tpldata()
    {
        var data = Data();
        if (data is null) return null;
        long now = NowMin();
        lock (Lock)
        {
            var store = Store();
            if (data["ourHist"] is JsonObject hist)
                for (int k = 0; k < Keys.Length; k++)
                    if (hist[Keys[k]] is JsonArray a)
                        for (int i = 0; i < a.Count; i++)
                            if (a[i] is null && store.TryGetValue(now - (a.Count - 1 - i), out var v) && v[k] is double d)
                                a[i] = d;
        }
        return Encoding.UTF8.GetBytes(data.ToJsonString());
    }

    /// <summary>A template's page (the Heltec's /galleryN as it is), or null when it does not answer.</summary>
    public static byte[]? Page(int n)
    {
        try { return Http.GetByteArrayAsync($"{Heltec}/gallery{n}").GetAwaiter().GetResult(); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return null; }
    }

    private static long NowMin() => DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;

    /// <summary>The Heltec's /tpldata, its chart values kept (the last one = this minute); null when it does not answer.</summary>
    private static JsonObject? Data()
    {
        string json;
        try { json = Http.GetStringAsync($"{Heltec}/tpldata").GetAwaiter().GetResult(); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return null; }
        JsonObject? data;
        try { data = JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
        if (data is null) return null;
        long now = NowMin();
        lock (Lock)
        {
            var store = Store();
            if (data["ourHist"] is JsonObject hist)
                for (int k = 0; k < Keys.Length; k++)
                    if (hist[Keys[k]] is JsonArray a)
                        for (int i = 0; i < a.Count; i++)
                        {
                            if (a[i] is not JsonValue jv || !jv.TryGetValue(out double d)) continue;
                            long m = now - (a.Count - 1 - i);
                            if (!store.TryGetValue(m, out var row)) store[m] = row = new double?[Keys.Length];
                            row[k] = d;
                        }
            foreach (var old in store.Keys.Where(m => m < now - KeepMin).ToList()) store.Remove(old);
            Save(store);
        }
        return data;
    }

    // The memory, from its file the first time.
    private static SortedDictionary<long, double?[]> Store()
    {
        if (_byMin is not null) return _byMin;
        _byMin = new();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (!long.TryParse(p.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out long m)) continue;
                var row = new double?[Keys.Length];
                int k = 0;
                foreach (var v in p.Value.EnumerateArray())
                {
                    if (k >= row.Length) break;
                    row[k++] = v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
                }
                _byMin[m] = row;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        return _byMin;
    }

    private static void Save(SortedDictionary<long, double?[]> store)
    {
        try
        {
            var o = new JsonObject();
            foreach (var (m, row) in store)
                o[m.ToString(CultureInfo.InvariantCulture)] = new JsonArray(row.Select(v => v is double d ? JsonValue.Create(d) : null).ToArray<JsonNode?>());
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, o.ToJsonString());
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
