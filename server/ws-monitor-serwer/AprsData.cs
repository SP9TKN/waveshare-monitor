using System.Globalization;
using System.Text.Json;

namespace CydMonitor;

/// <summary>
/// What the APRS screen shows, read from APRSBox (13.12.2026, user: "uproszczony aprs system", as the simplified
/// scanner). APRSBox stays the station's program: this only reads its database (AprsDb, read-only) - the stations
/// it keeps for its map (map_station_state), the frames it logged (traffic_frames: what Direwolf heard and sent on
/// 2 m, LoRa, APRS-IS), its links' state, its station settings, the digi flows' log. Its folder: tuya.txt
/// "aprsbox_folder" (LocalSettings; a private path, kept out of the code).
/// Read every second while the screen is shown (AprsScreen.Want), the settings and links every 20 s; with the
/// screen away for a minute the database is closed.
/// </summary>
internal static class AprsData
{
    public enum Src { Rf2m, Lora, Is }

    /// <summary>A station on APRSBox's map: its latest position and what it sent (times in UTC).</summary>
    public sealed class Station
    {
        public string Key = "", Call = "", Callsign = "";
        public double Lat, Lon;
        public char Table = '/', Code = '-';
        public string Comment = "", Path = "", Device = "", Status = "", Raw = "", FrameType = "", Dest = "", Source = "";
        public bool Direct, Object;
        public double? DistKm;
        public DateTime Heard;                    // last heard anyhow
        public DateTime Seen;                     // the later of last heard / last seen anyhow: APRSBox's map hour goes by it
        public DateTime? Rf2mAt, LoraAt, IsAt;    // last heard on 2 m (Direwolf), LoRa, APRS-IS
        public double RfLat, RfLon;               // where RF last put it (0, 0: not on RF)
        public string RfPath = "";                // the path it came by on RF
        public bool RfDirect;
        // From APRSBox's decoding (data_raw), metric: altitude, speed, course, weather, a QSY frequency.
        public double? AltM, SpeedKmh, Course, TempC, Hum, PressHpa, WindDir, WindKmh, GustKmh, Rain1hMm, Rain24hMm, QsyMhz;
        public bool Wx => TempC is not null || WindKmh is not null || PressHpa is not null || Hum is not null;
        public Station Copy() => (Station)MemberwiseClone();
    }

    /// <summary>A frame of APRSBox's traffic log: TNC2 text, which interface (null: its own APRS-IS uplink).</summary>
    public sealed record Frame(long Id, DateTime At, bool Tx, int? Iface, string Line)
    {
        public string From { get; } = Line.IndexOf('>') is > 0 and var g ? Line[..g] : "";
    }

    public sealed record Own(string Call, double Lat, double Lon, char Table, char Code);
    public sealed record Echo(DateTime BeaconAt, string? Via, bool Waiting);

    private static readonly object Lock = new();
    private static readonly Dictionary<string, Station> _stations = new();
    private static Station[] _stationsView = Array.Empty<Station>();
    private static readonly List<Frame> _rf = new(), _is = new();
    private static Frame[] _framesView = Array.Empty<Frame>();
    private static long _lastFrameId = -1;
    private static string _lastUpdated = "";
    private static int _version;
    private static long _wantAt = long.MinValue / 2, _slowAt = long.MinValue / 2;
    private static Thread? _thread;
    private static AprsDb? _db;
    private static long _dbUsedAt;

    public static int Version => Volatile.Read(ref _version);
    public static string? Error { get; private set; }
    public static Own? MyStation { get; private set; }
    public static int Iface2m { get; private set; } = 3;
    public static int IfaceLora { get; private set; } = 2;
    /// <summary>Links: 2 m (Direwolf), LoRa, APRS-IS - true up, false down, null not known.</summary>
    public static (bool? D2m, bool? Lora, bool? Is) Links { get; private set; }
    public static Echo? LastEcho { get; private set; }
    /// <summary>Stations heard on RF in 1 h / 24 h, RF frames in the last hour, our digipeats today.</summary>
    public static (int H1, int H24, int FramesH, int DigiToday) Stats { get; private set; }
    /// <summary>Since when DigiToday counts when APRSBox's log does not reach back to midnight (null: it does).</summary>
    public static DateTime? DigiFrom { get; private set; }
    public static Station[] Stations => _stationsView;
    /// <summary>The map layers APRSBox has switched on (read on this thread: one connection, one thread).</summary>
    public static AprsMap.Layer[] MapLayers { get; private set; } = Array.Empty<AprsMap.Layer>();
    public static Frame[] Frames => _framesView;
    public static string? Folder => FolderOverride ?? LocalSettings.Get("aprsbox_folder");
    /// <summary>--aprstest's folder (a build away from tuya.txt).</summary>
    public static string? FolderOverride;

    /// <summary>The screen is shown: read on (and start reading).</summary>
    public static void Want()
    {
        Volatile.Write(ref _wantAt, Environment.TickCount64);
        Start();
    }

    /// <summary>The reading thread runs (not shown it only looks for messages to the own station, every 10 s).</summary>
    public static void Start()
    {
        if (_thread is not null) return;
        lock (Lock)
        {
            if (_thread is not null) return;
            _thread = new Thread(Run) { IsBackground = true, Name = "aprs-dane", Priority = ThreadPriority.BelowNormal };
            _thread.Start();
        }
    }

    private static void Run()
    {
        while (true)
        {
            long now = Environment.TickCount64;
            bool wanted = now - Volatile.Read(ref _wantAt) < 5000;
            try
            {
                if (wanted)
                {
                    bool slow = now - _slowAt >= 20_000;
                    if (slow) _slowAt = now;
                    Poll(slow);
                }
                WatchMessages();
            }
            catch (Exception e)
            {
                SetError("baza APRSBox: " + e.Message);
                _db?.Dispose(); _db = null;
                _slowAt = long.MinValue / 2;   // everything again with the next connection
            }
            Thread.Sleep(wanted ? 1000 : 500);
        }
    }

    private static AprsDb? Db()
    {
        _dbUsedAt = Environment.TickCount64;
        if (_db is not null) return _db;
        if (Folder is not { } f) { SetError("brak aprsbox_folder w tuya.txt"); return null; }
        _db = AprsDb.Open(Path.Combine(f, "data", "aprsbox.db"), out var err);
        if (_db is null) SetError(err ?? "nie mogę otworzyć bazy APRSBox");
        return _db;
    }

    private static void SetError(string? e)
    {
        if (Error == e) return;
        Error = e;
        Interlocked.Increment(ref _version);
    }

    private static void Poll(bool slow)
    {
        if (Db() is not { } db) return;
        bool changed = false;
        if (slow) changed |= ReadSettings(db);
        changed |= ReadStations(db);
        changed |= ReadFrames(db);
        changed |= KeepRoutes(db);
        changed |= ReadMapCfg();   // only its file's time, unless it changed (the journal read in APRSBox: at once here)
        // Once a minute anyway: the map's hour and the tracks' window move on with no new frame too.
        long minute = Environment.TickCount64 / 60_000;
        if (minute != _minute) { _minute = minute; changed = true; }
        if (slow || changed) changed |= Derive(db, slow);
        changed |= ReadMessages(db);
        if (Error is not null) { Error = null; changed = true; }
        if (changed) Interlocked.Increment(ref _version);
    }

    // ---------------------------------------------------------------- settings, links

    private static bool ReadSettings(AprsDb db)
    {
        bool changed = false;
        var s = db.Rows("SELECT callsign, ssid, latitude, longitude, symbol_table, symbol_code FROM station_settings ORDER BY id LIMIT 1");
        if (s.Count > 0 && Dbl(s[0][2]) is double lat && Dbl(s[0][3]) is double lon)
        {
            string call = Str(s[0][0]).Trim().ToUpperInvariant(), ssid = Str(s[0][1]).Trim();
            if (ssid.Length > 0 && ssid != "0") call += "-" + ssid;
            var own = new Own(call, lat, lon, Ch(s[0][4], '/'), Ch(s[0][5], '-'));
            if (own != MyStation) { MyStation = own; changed = true; }
        }
        bool? d2m = null, lora = null, isUp = null;
        foreach (var r in db.Rows("SELECT modem_id, band, status FROM traffic_runtime_interfaces"))
        {
            int id = (int)(Lng(r[0]) ?? 0);
            string band = Str(r[1]).ToLowerInvariant();
            bool up = Str(r[2]) == "connected";
            if (band == "2m") { Iface2m = id; d2m = up; }
            else if (band.Length > 0) { IfaceLora = id; lora = up; }
        }
        var a = db.Rows("SELECT status FROM aprsis_runtime_state ORDER BY id LIMIT 1");
        if (a.Count > 0) isUp = Str(a[0][0]) == "connected";
        if (Links != (d2m, lora, isUp)) { Links = (d2m, lora, isUp); changed = true; }
        var layers = AprsMap.Layers(db);
        if (!ReferenceEquals(layers, MapLayers)) { MapLayers = layers; changed = true; }
        changed |= ReadJournal(db);
        return changed;
    }

    // ---- the journal (Dziennik APRS, 13.12, user: a new report lights its button, read anywhere - dark everywhere):
    // its newest daily report and monthly summary (APRSBox's journal_reports), and the newest ones read (its desktop.ini
    // [journal] read_daily / read_monthly - its journal window sets them when opened, the panel when its tab is). ----

    /// <summary>The journal's newest daily report and monthly summary ("2026-12-12", "2026-11"; "" none).</summary>
    public static (string Daily, string Monthly) JournalNewest { get; private set; } = ("", "");
    /// <summary>The newest ones read.</summary>
    public static (string Daily, string Monthly) JournalRead { get; private set; } = ("", "");
    /// <summary>A report not read yet - APRSBox's own rule (its main window's _refresh_journal_badge).</summary>
    public static bool JournalNew =>
        JournalNewest.Daily.Length > 0 && string.CompareOrdinal(JournalNewest.Daily, JournalRead.Daily) > 0 ||
        JournalNewest.Monthly.Length > 0 && string.CompareOrdinal(JournalNewest.Monthly, JournalRead.Monthly) > 0;

    /// <summary>The panel has just marked them read (APRSBox's file follows in a moment).</summary>
    public static void JournalMarked(string daily, string monthly)
    {
        JournalRead = (daily.Length > 0 ? daily : JournalRead.Daily, monthly.Length > 0 ? monthly : JournalRead.Monthly);
        Interlocked.Increment(ref _version);
    }

    private static bool ReadJournal(AprsDb db)
    {
        string daily = "", monthly = "";
        try
        {
            foreach (var r in db.Rows("SELECT kind, MAX(period_key) FROM journal_reports GROUP BY kind"))
                if (Str(r[0]) == "daily") daily = Str(r[1]); else if (Str(r[0]) == "monthly") monthly = Str(r[1]);
        }
        catch (Exception) { return false; }   // an APRSBox without its journal: no button lit
        if (JournalNewest == (daily, monthly)) return false;
        JournalNewest = (daily, monthly);
        return true;
    }

    /// <summary>
    /// APRSBox's map settings, the user's choices on its map's bar (its config\desktop.ini, [map]; 13.12.2026, user: the
    /// tracks and the RF paths as in APRSBox): tracks on and their window ("Historia ruchu"), the stations' hour
    /// ("Historia obiektów"), RF paths on, their window, RF / APRS-IS. Defaults and allowed values as APRSBox's map_page.
    /// </summary>
    public sealed record MapCfg(bool Tracks, int TrackS, int ObjectS, bool Paths, int PathS, bool PathsRf, bool PathsIs);
    public static MapCfg Cfg { get; private set; } = new(true, 21600, 3600, false, 3600, true, true);
    private static readonly int[] WindowOpts = { 1, 5, 10, 15, 30, 60, 300, 900, 1800, 3600, 7200, 21600 };
    private static readonly int[] ObjectOpts = { 300, 900, 1800, 3600, 7200, 10800, 21600, 43200, 86400, 172800, 259200, 345600 };
    private static DateTime _cfgTime;
    private static long _minute;

    private static bool ReadMapCfg()
    {
        if (Folder is not { } f) return false;
        string file = Path.Combine(f, "config", "desktop.ini");
        var t = File.GetLastWriteTimeUtc(file);   // no file: a fixed 1601 date, the defaults
        if (t == _cfgTime) return false;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var journal = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(file))
            {
                Dictionary<string, string>? into = null;
                foreach (var raw in File.ReadLines(file))
                {
                    string l = raw.Trim();
                    if (l.StartsWith('['))
                    {
                        into = l.Equals("[map]", StringComparison.OrdinalIgnoreCase) ? map
                             : l.Equals("[journal]", StringComparison.OrdinalIgnoreCase) ? journal : null;
                        continue;
                    }
                    if (into is not null && l.IndexOf('=') is > 0 and var eq) into[l[..eq].Trim()] = l[(eq + 1)..].Trim();
                }
            }
        }
        catch (IOException) { return false; }      // APRSBox writing it just now: the next time
        catch (UnauthorizedAccessException) { return false; }
        _cfgTime = t;
        var read = (journal.GetValueOrDefault("read_daily") ?? "", journal.GetValueOrDefault("read_monthly") ?? "");
        bool journalChanged = read != JournalRead;
        JournalRead = read;
        bool B(string k, bool def) => map.TryGetValue(k, out var v) ? v.ToLowerInvariant() switch { "true" or "1" => true, "false" or "0" => false, _ => def } : def;
        int I(string k) => map.TryGetValue(k, out var v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : 0;
        int track = I("track_window_seconds"), obj = I("object_window_seconds"), path = I("rf_paths_window_seconds");
        if (path == 0) path = I("rf_paths_window_minutes") * 60;   // its older versions kept minutes
        var cfg = new MapCfg(
            B("tracks_visible", true),
            WindowOpts.Contains(track) ? track : 21600,
            ObjectOpts.Contains(obj) ? obj : 3600,
            B("rf_paths_visible", false),
            path > 0 ? WindowOpts.MinBy(o => Math.Abs(o - path)) : 3600,
            B("rf_paths_rf", true),
            B("rf_paths_aprsis", true));
        if (cfg == Cfg) return journalChanged;
        Cfg = cfg;
        return true;
    }

    // ---------------------------------------------------------------- stations

    private static bool ReadStations(AprsDb db)
    {
        // The first time the last 24 h; then what changed since (the same second again: rows written in it after
        // the last read are not lost, the ones read twice are just read again).
        var rows = _lastUpdated.Length == 0
            ? db.Rows("SELECT station_key, snapshot_json, rf_snapshot_json, is_deleted, updated_at FROM map_station_state " +
                      "WHERE last_seen_any_at >= ?1", IsoUtc(DateTime.UtcNow.AddHours(-24)))
            : db.Rows("SELECT station_key, snapshot_json, rf_snapshot_json, is_deleted, updated_at FROM map_station_state " +
                      "WHERE updated_at >= ?1", _lastUpdated);
        if (rows.Count == 0) return false;
        bool changed = false;
        lock (Lock)
        {
            foreach (var r in rows)
            {
                string key = Str(r[0]), upd = Str(r[4]);
                if (string.CompareOrdinal(upd, _lastUpdated) > 0) _lastUpdated = upd;
                if (Lng(r[3]) == 1) { changed |= _stations.Remove(key); continue; }
                if (ParseStation(key, Str(r[1]), r[2] as string) is { } st)
                {
                    if (_stations.TryGetValue(key, out var old) && Same(old, st)) continue;
                    _stations[key] = st;
                    changed = true;
                }
            }
            if (changed)
            {
                var cut = DateTime.UtcNow.AddHours(-25);
                foreach (var k in _stations.Where(kv => kv.Value.Heard < cut).Select(kv => kv.Key).ToList()) _stations.Remove(k);
                _stationsView = _stations.Values.ToArray();
            }
        }
        return changed;
    }

    private static bool Same(Station a, Station b) =>
        a.Heard == b.Heard && a.Seen == b.Seen && a.Lat == b.Lat && a.Lon == b.Lon && a.Comment == b.Comment && a.Path == b.Path && a.Rf2mAt == b.Rf2mAt
        && a.LoraAt == b.LoraAt && a.IsAt == b.IsAt && a.Raw == b.Raw;

    private static Station? ParseStation(string key, string json, string? rfJson)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            var j = d.RootElement;
            if (J(j, "latitude") is not double lat || J(j, "longitude") is not double lon) return null;
            if (lat is 0 && lon is 0) return null;
            var s = new Station
            {
                Key = key,
                Call = JS(j, "display_callsign") ?? JS(j, "callsign") ?? key,
                Callsign = JS(j, "callsign") ?? "",
                Lat = lat, Lon = lon,
                Table = (JS(j, "symbol_table") ?? "/") is { Length: > 0 } t ? t[0] : '/',
                Code = (JS(j, "symbol_code") ?? "-") is { Length: > 0 } c ? c[0] : '-',
                Comment = JS(j, "comment") ?? "",
                Path = JS(j, "path") ?? "",
                Device = JS(j, "aprs_device_short") is { Length: > 0 } dev && dev != "Unknown" ? dev : "",
                Status = JS(j, "status_text") ?? "",
                Raw = JS(j, "raw_text") ?? "",
                FrameType = JS(j, "frame_type_label") ?? "",
                Dest = JS(j, "destination") ?? "",
                Source = JS(j, "source") ?? "",
                Direct = j.TryGetProperty("direct_heard", out var dh) && dh.ValueKind == JsonValueKind.True,
                Object = (JS(j, "entity_class") ?? "") is "object" or "item",
                DistKm = J(j, "distance_km"),
                Heard = Time(JS(j, "last_heard_at")) ?? Time(JS(j, "last_seen_any_at")) ?? DateTime.MinValue,
                IsAt = Time(JS(j, "last_seen_aprsis_at")),
            };
            if (j.TryGetProperty("data_raw", out var dr) && dr.ValueKind == JsonValueKind.Object)
            {
                s.AltM = J(dr, "altitude_ft") * 0.3048;
                s.SpeedKmh = J(dr, "speed_knots") * 1.852;
                s.Course = J(dr, "course_deg");
                s.TempC = J(dr, "temperature_f") is double tf ? (tf - 32) * 5 / 9 : null;
                s.Hum = J(dr, "humidity_percent");
                s.PressHpa = J(dr, "pressure_hpa");
                s.WindDir = J(dr, "wind_dir");
                s.WindKmh = J(dr, "wind_speed_mph") * 1.609344;
                s.GustKmh = J(dr, "wind_gust_mph") * 1.609344;
                s.Rain1hMm = J(dr, "rain_1h_in") * 25.4;
                s.Rain24hMm = J(dr, "rain_24h_in") * 25.4;
                s.QsyMhz = J(dr, "qsy_frequency_mhz");
            }
            DateTime? rfAt = Time(JS(j, "last_heard_rf_at"));
            int? rfIf = J(j, "last_heard_rf_interface_id") is double ri ? (int)ri : null;
            if (j.TryGetProperty("is_rf", out var isRf) && isRf.ValueKind == JsonValueKind.True) { s.RfPath = s.Path; s.RfDirect = s.Direct; }
            if (rfJson is { Length: > 2 })
            {
                using var rd = JsonDocument.Parse(rfJson);
                var rj = rd.RootElement;
                rfAt = Time(JS(rj, "last_heard_rf_at")) ?? rfAt;
                rfIf = J(rj, "last_heard_rf_interface_id") is double rri ? (int)rri : rfIf;
                if (J(rj, "latitude") is double rla && J(rj, "longitude") is double rlo) { s.RfLat = rla; s.RfLon = rlo; }
                s.RfPath = JS(rj, "path") ?? s.RfPath;
                s.RfDirect = rj.TryGetProperty("direct_heard", out var rdh) ? rdh.ValueKind == JsonValueKind.True : s.RfDirect;
            }
            if (rfAt is not null)
            {
                if (rfIf == Iface2m) s.Rf2mAt = rfAt;
                else if (rfIf == IfaceLora) s.LoraAt = rfAt;
                else s.Rf2mAt = rfAt;
            }
            if (s.Heard == DateTime.MinValue) s.Heard = rfAt ?? s.IsAt ?? DateTime.MinValue;
            s.Seen = Max(Time(JS(j, "last_seen_any_at")), Time(JS(j, "last_heard_at"))) ?? DateTime.MinValue;
            return s;
        }
        catch (JsonException) { return null; }
    }

    // ---------------------------------------------------------------- frames

    private const string FrameCols = "SELECT id, created_at, direction, interface_id, line, source_kind, format FROM traffic_frames ";

    private static bool ReadFrames(AprsDb db)
    {
        List<object?[]> rows;
        bool first = _lastFrameId < 0;
        if (first)
        {
            // The first time, up to the newest frame now: RF (and our uplink) of the last 70 min, APRS-IS's last 300 ...
            var mx = db.Rows("SELECT MAX(id) FROM traffic_frames");
            long max = mx.Count > 0 ? Lng(mx[0][0]) ?? 0 : 0;
            rows = db.Rows(FrameCols + "WHERE id <= ?4 AND created_at >= ?1 AND (interface_id IS NULL OR interface_id IN (?2, ?3)) ORDER BY id",
                           IsoUtc(DateTime.UtcNow.AddMinutes(-70)), Iface2m, IfaceLora, max);
            var isRows = db.Rows(FrameCols + "WHERE id <= ?3 AND interface_id IS NOT NULL AND interface_id NOT IN (?1, ?2) ORDER BY id DESC LIMIT 300",
                                 Iface2m, IfaceLora, max);
            isRows.Reverse();
            rows.AddRange(isRows);
            rows.Sort((a, b) => (Lng(a[0]) ?? 0).CompareTo(Lng(b[0]) ?? 0));
            // ... and the positions of the last TrackScan frames, as APRSBox's map scans them for its tracks.
            var tr = db.Rows("SELECT id, created_at, interface_id, line FROM traffic_frames WHERE id <= ?1 ORDER BY id DESC LIMIT ?2", max, TrackScan);
            tr.Reverse();
            lock (Lock)
            {
                _trk.Clear();
                _trkDirty.Clear();
                _trkView = new Dictionary<string, TrackPt[]>(StringComparer.OrdinalIgnoreCase);
                _trkFloor = max - TrackScan;
                foreach (var r in tr) AddTrack(Lng(r[0]) ?? 0, Time(Str(r[1])) ?? DateTime.UtcNow, Lng(r[2]) is long ti ? (int)ti : null, Tnc2(Str(r[3])));
                PublishTracks(max);
            }
            _lastFrameId = max;
            _routesFrom = DateTime.MaxValue;   // the RF paths read anew too (KeepRoutes)
        }
        else
        {
            rows = db.Rows(FrameCols + "WHERE id > ?1 ORDER BY id LIMIT 3000", _lastFrameId);
        }
        if (rows.Count == 0) return first;
        lock (Lock)
        {
            bool routes = Cfg.Paths && _routesFrom != DateTime.MaxValue;
            foreach (var r in rows)
            {
                long id = Lng(r[0]) ?? 0;
                if (id > _lastFrameId) _lastFrameId = id;
                var f = new Frame(id, Time(Str(r[1])) ?? DateTime.UtcNow, Str(r[2]) == "tx", Lng(r[3]) is long i ? (int)i : null, Tnc2(Str(r[4])));
                if (f.Line.Length == 0) continue;
                if (f.Iface is null || f.Iface == Iface2m || f.Iface == IfaceLora) _rf.Add(f); else _is.Add(f);
                if (!first) AddTrack(f.Id, f.At, f.Iface, f.Line);
                if (routes && Str(r[6]) == "TNC2" && Str(r[2]).ToUpperInvariant() is "" or "RX" && RouteOf(f, Str(r[5])) is { } rt)
                {
                    _routes.Add(rt);
                    _routesNew = true;
                }
            }
            var cut = DateTime.UtcNow.AddMinutes(-90);
            _rf.RemoveAll(f => f.At < cut);
            if (_rf.Count > 4000) _rf.RemoveRange(0, _rf.Count - 4000);
            if (_is.Count > 400) _is.RemoveRange(0, _is.Count - 400);
            _framesView = _rf.Concat(_is).OrderBy(f => f.Id).ToArray();
            if (!first) PublishTracks(_lastFrameId);
        }
        return true;
    }

    // ---------------------------------------------------------------- tracks (as APRSBox's map: map_service, map_page)

    /// <summary>A place a station was heard at: the frame (its id), when, which interface (null: APRS-IS / our uplink).</summary>
    public sealed record TrackPt(long Id, DateTime At, double Lat, double Lon, int? Iface);

    // APRSBox scans its last 8000 frames for the tracks and keeps a station's last 60 places per interface.
    private const int TrackScan = 8000, TrackPerIface = 60;
    private static readonly Dictionary<string, List<TrackPt>> _trk = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> _trkDirty = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, TrackPt[]> _trkView = new(StringComparer.OrdinalIgnoreCase);
    private static long _trkFloor;

    /// <summary>The places of the last 8000 frames by whose they are (a station's call, an object's name), oldest first.</summary>
    public static IReadOnlyDictionary<string, TrackPt[]> TrackPoints => _trkView;

    private static void AddTrack(long id, DateTime at, int? iface, string line)
    {
        if (Located(line) is not { } lp) return;
        var p = (lp.Key, Lat: R5(lp.Lat), Lon: R5(lp.Lon));   // APRSBox's decoder gives 5 decimals ("{x:.5f}")
        if (!_trk.TryGetValue(p.Key, out var list)) _trk[p.Key] = list = new List<TrackPt>();
        // The same place again on the same interface: no new point (map_service._is_same_track_position).
        for (int k = list.Count - 1; k >= 0; k--)
            if (list[k].Iface == iface)
            {
                if (Math.Abs(list[k].Lat - p.Lat) < 1e-6 && Math.Abs(list[k].Lon - p.Lon) < 1e-6) return;
                break;
            }
        list.Add(new TrackPt(id, at, p.Lat, p.Lon, iface));
        int n = 0, oldest = -1;
        for (int k = list.Count - 1; k >= 0; k--)
            if (list[k].Iface == iface) { n++; oldest = k; }
        if (n > TrackPerIface) list.RemoveAt(oldest);
        _trkDirty.Add(p.Key);
    }

    /// <summary>The tracks for the screen: the changed ones copied; the points older than the last 8000 frames dropped now and then.</summary>
    private static void PublishTracks(long maxId)
    {
        long floor = maxId - TrackScan;
        if (floor > _trkFloor + 200)
        {
            _trkFloor = floor;
            foreach (var (k, list) in _trk)
                if (list.Count > 0 && list[0].Id <= floor) { list.RemoveAll(t => t.Id <= floor); _trkDirty.Add(k); }
        }
        if (_trkDirty.Count == 0) return;
        var view = new Dictionary<string, TrackPt[]>(_trkView, StringComparer.OrdinalIgnoreCase);
        foreach (var k in _trkDirty)
        {
            if (_trk.TryGetValue(k, out var list) && list.Count > 0) view[k] = list.ToArray();
            else { view.Remove(k); _trk.Remove(k); }
        }
        _trkDirty.Clear();
        _trkView = view;
    }

    /// <summary>
    /// Whose position a frame carries and where (APRSBox's tracks: map_service._track_position): an object's or an
    /// item's name, a third-party frame's inner sender, else the sender.
    /// </summary>
    public static (string Key, double Lat, double Lon)? Located(string line, int depth = 0)
    {
        int gt = line.IndexOf('>');
        if (gt <= 0) return null;
        string info = InfoOf(line);
        if (info.Length < 2) return null;
        try
        {
            switch (info[0])
            {
                case '}':
                    return depth == 0 ? Located(Tnc2(info[1..]), 1) : null;
                case ';':   // object: ;NAME_____*DDHHMMz + position
                    if (info.Length < 19 || info[10] is not ('*' or '_')) return null;
                    return Plain(info, 18) is { } op ? (info.Substring(1, 9).Trim(), op.Item1, op.Item2) : null;
                case ')':   // item: )NAME!position
                    int e = info.IndexOfAny(ItemEnd, 1);
                    if (e is < 4 or > 10) return null;
                    return Plain(info, e + 1) is { } ip ? (info[1..e].Trim(), ip.Item1, ip.Item2) : null;
                default:
                    return Position(line) is { } pp ? (line[..gt], pp.Lat, pp.Lon) : null;
            }
        }
        catch (Exception x) when (x is FormatException or ArgumentException or IndexOutOfRangeException) { return null; }
    }

    private static readonly char[] ItemEnd = { '!', '_' };

    private static double R5(double v) => double.Parse(v.ToString("F5", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- RF paths (as APRSBox's map: rf_paths.py)

    /// <summary>
    /// A received frame's way, as APRSBox's RF paths read it (route_from_frame): who sent it, the digis that repeated it
    /// (null: an alias some digi used without its call), who received it - our station on RF, after qAR/qAO from
    /// APRS-IS the iGate that heard it on RF.
    /// </summary>
    public sealed record Route(long Id, DateTime At, string Station, string?[] Hops, string Receiver, bool Is, int? Iface);

    /// <summary>A line of the RF paths: one hop of the frames' ways (PathSegment), the same hop of many stations once.</summary>
    public sealed record Seg(string A, string B, (double Lat, double Lon) PA, (double Lat, double Lon) PB, int Kind, bool Uncertain, DateTime At);
    public const int KindIs = 0, KindDigi = 1, KindDirect = 2;

    private const int RouteScan = 20000;
    private static readonly List<Route> _routes = new();
    private static Route[] _routesView = Array.Empty<Route>();
    private static DateTime _routesFrom = DateTime.MaxValue;   // the routes are all there since then (MaxValue: not read)
    private static bool _routesNew;

    public static Route[] Routes => _routesView;

    /// <summary>The RF paths' frames of APRSBox's window: read when the window grows (or the first time), the old ones out every second.</summary>
    private static bool KeepRoutes(AprsDb db)
    {
        var cfg = Cfg;
        if (!cfg.Paths || MyStation is null)
        {
            if (_routesFrom == DateTime.MaxValue && _routesView.Length == 0) return false;
            lock (Lock) { _routes.Clear(); _routesView = Array.Empty<Route>(); }
            _routesFrom = DateTime.MaxValue;
            return true;
        }
        var cut = DateTime.UtcNow.AddSeconds(-cfg.PathS);
        bool changed = false;
        if (cut < _routesFrom)
        {
            var rows = db.Rows("SELECT id, created_at, interface_id, line, source_kind FROM traffic_frames WHERE format = 'TNC2' " +
                               "AND UPPER(COALESCE(direction, 'RX')) = 'RX' AND created_at >= ?1 AND id <= ?2 ORDER BY created_at DESC, id DESC LIMIT ?3",
                               IsoUtc(cut), _lastFrameId, RouteScan);
            rows.Reverse();
            var list = new List<Route>();
            foreach (var r in rows)
            {
                var f = new Frame(Lng(r[0]) ?? 0, Time(Str(r[1])) ?? DateTime.UtcNow, false, Lng(r[2]) is long i ? (int)i : null, Tnc2(Str(r[3])));
                if (RouteOf(f, Str(r[4])) is { } rt) list.Add(rt);
            }
            lock (Lock) { _routes.Clear(); _routes.AddRange(list); }
            _routesNew = true;
        }
        _routesFrom = cut;
        lock (Lock)
        {
            if (_routes.RemoveAll(r => r.At < cut) > 0) _routesNew = true;
            if (_routesNew) { _routesView = _routes.ToArray(); _routesNew = false; changed = true; }
        }
        return changed;
    }

    private static Route? RouteOf(Frame f, string sourceKind)
    {
        string line = f.Line;
        int gt = line.IndexOf('>'), colon = line.IndexOf(':');
        if (gt <= 0 || colon < gt) return null;
        if (colon + 1 < line.Length && line[colon + 1] == '}') return null;   // third-party: re-sent from the Internet
        string station = StripZero(line[..gt]);
        if (station.Length == 0) return null;
        var tokens = line[(gt + 1)..colon].Split(',', StringSplitOptions.TrimEntries).Skip(1).Where(t => t.Length > 0).ToArray();
        bool isIs = sourceKind.Trim().Equals("aprsis", StringComparison.OrdinalIgnoreCase);
        string receiver;
        var rf = tokens;
        if (isIs)
        {
            int q = Array.FindIndex(tokens, IsQ);
            if (q < 0 || q + 1 >= tokens.Length) return null;
            if (tokens[q].ToUpperInvariant() is not ("QAR" or "QAO")) return null;   // not heard on RF by an iGate (qAC, qAS, qAX ...)
            receiver = StripZero(tokens[q + 1].TrimEnd('*'));
            rf = tokens[..q];
            if (receiver.Length == 0 || receiver.StartsWith("T2", StringComparison.Ordinal) || receiver is "TCPIP" or "TCPXX") return null;
        }
        else if (MyStation is { } me) receiver = StripZero(me.Call);
        else return null;
        var hops = Hops(rf, station);
        if (hops.Count > 0 && hops[^1] == receiver) hops.RemoveAt(hops.Count - 1);
        if (receiver == station) return null;
        return new Route(f.Id, f.At, station, hops.ToArray(), receiver, isIs, f.Iface);
    }

    /// <summary>
    /// rf_paths.path_hops: the digis that repeated a frame, in order - with one starred element all up to it were used,
    /// else the starred ones; a generic alias (WIDEn-N, SPn-N...) is a hop of an unknown digi (null) unless it follows the
    /// call that digi put in ("DIGI*,WIDE1*" is one hop); q-codes, TCPIP, NOGATE... are no hop; the sender itself left out.
    /// </summary>
    public static List<string?> Hops(IReadOnlyList<string> tokens, string station)
    {
        var starred = new List<int>();
        for (int k = 0; k < tokens.Count; k++) if (tokens[k].EndsWith('*')) starred.Add(k);
        var used = new List<string>();
        if (starred.Count == 1) for (int k = 0; k <= starred[0]; k++) used.Add(tokens[k].TrimEnd('*').Trim());
        else foreach (int k in starred) used.Add(tokens[k].TrimEnd('*').Trim());
        var hops = new List<string?>();
        bool prevCall = false;
        foreach (var tok in used)
        {
            if (tok.Length == 0 || IsQ(tok)) continue;
            if (Special.Contains(tok.ToUpperInvariant())) continue;
            if (GenericAlias(tok)) { if (!prevCall) hops.Add(null); prevCall = false; continue; }
            hops.Add(StripZero(tok));
            prevCall = true;
        }
        hops.RemoveAll(h => h is not null && h == station);
        return hops;
    }

    private static readonly HashSet<string> Special = new() { "TCPIP", "TCPXX", "RFONLY", "NOGATE", "NORF" };
    private static readonly System.Text.RegularExpressions.Regex QRx = new(@"^q[A-Z]{2}$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly System.Text.RegularExpressions.Regex GenericRx = new(@"^(?:WIDE|TRACE|RELAY|GATE)(?:\d+)?(?:-\d+)?$");
    private static readonly System.Text.RegularExpressions.Regex RegionRx = new(@"^[A-Z]{1,5}\d(?:-\d+)?$");

    private static bool IsQ(string t) => QRx.IsMatch(t.Trim());

    private static bool GenericAlias(string t)
    {
        string n = t.Trim().ToUpperInvariant().TrimEnd('*');
        return n.Length > 0 && (IsQ(n) || GenericRx.IsMatch(n) || RegionRx.IsMatch(n) || Special.Contains(n));
    }

    public static string StripZero(string v)
    {
        string n = v.Trim().ToUpperInvariant();
        return n.EndsWith("-0", StringComparison.Ordinal) ? n[..^2] : n;
    }

    private static readonly object _posLock = new();
    private static Dictionary<string, (double Lat, double Lon)> _pos = new();
    private static object? _posStations, _posOwn;

    /// <summary>The stations' places for the RF paths (APRSBox's _known_positions): by display call and call ("-0" left off), ours from its settings.</summary>
    public static Dictionary<string, (double Lat, double Lon)> KnownPositions()
    {
        var st = _stationsView;
        var me = MyStation;
        lock (_posLock)
        {
            if (ReferenceEquals(_posStations, st) && ReferenceEquals(_posOwn, me)) return _pos;
            var pos = new Dictionary<string, (double Lat, double Lon)>();
            foreach (var s in st)
                foreach (var k in new[] { s.Call, s.Callsign })
                {
                    string t = k.Trim().ToUpperInvariant();
                    if (t.Length == 0) continue;
                    pos.TryAdd(t, (s.Lat, s.Lon));
                    if (t.EndsWith("-0", StringComparison.Ordinal)) pos.TryAdd(t[..^2], (s.Lat, s.Lon));
                }
            if (me is not null && me.Call.Length > 0) pos[me.Call.ToUpperInvariant()] = (me.Lat, me.Lon);
            _pos = pos;
            _posStations = st;
            _posOwn = me;
            return pos;
        }
    }

    /// <summary>
    /// rf_paths.build_segments: each station's latest way of the window (on RF; through APRS-IS), of the shown interfaces,
    /// cut into hops between stations whose place is known (over an unknown one: uncertain, dashed); APRS-IS ones first,
    /// the direct ones last (on top).
    /// </summary>
    public static List<Seg> Segments(Func<int?, bool> shown, bool rf, bool isOn)
    {
        var pos = KnownPositions();
        var routes = _routesView;
        var latest = new Dictionary<(string, bool), Route>();
        var order = new List<(string, bool)>();
        for (int i = routes.Length - 1; i >= 0; i--)   // the newest first, as APRSBox reads them
        {
            var r = routes[i];
            if (r.Is ? !isOn : !rf) continue;
            if (r.Iface is not null && !shown(r.Iface)) continue;
            var key = (r.Station, r.Is);
            if (!latest.TryGetValue(key, out var cur)) { latest[key] = r; order.Add(key); }
            else if (r.At >= cur.At) latest[key] = r;
        }
        var segs = new List<Seg>();
        var index = new Dictionary<(string, string, int), int>();
        foreach (var key in order)
        {
            var r = latest[key];
            if (!pos.ContainsKey(r.Station) || !pos.ContainsKey(r.Receiver)) continue;
            var resolved = new List<(string Node, (double Lat, double Lon) P, bool GapBefore)>();
            bool gap = false;
            foreach (var n in r.Hops.Prepend(r.Station).Append(r.Receiver))
            {
                if (n is null || !pos.TryGetValue(n, out var p)) { gap = true; continue; }
                resolved.Add((n, p, gap));
                gap = false;
            }
            for (int k = 1; k < resolved.Count; k++)
            {
                var (a, pa, _) = resolved[k - 1];
                var (b, pb, unc) = resolved[k];
                if (a == b) continue;
                int kind = r.Is ? KindIs : b == r.Receiver ? KindDirect : KindDigi;
                if (!index.TryGetValue((a, b, kind), out int at)) { index[(a, b, kind)] = segs.Count; segs.Add(new Seg(a, b, pa, pb, kind, unc, r.At)); }
                else { var s = segs[at]; segs[at] = s with { Uncertain = s.Uncertain && unc, At = r.At > s.At ? r.At : s.At }; }
            }
        }
        return segs.OrderBy(s => s.Kind).ThenBy(s => s.At).ToList();
    }

    /// <summary>
    /// The position a TNC2 frame gives: uncompressed (!=/@ "4903.50N/07201.75W"), compressed (base 91) or Mic-E
    /// (the latitude in the destination); null for objects, items, third-party and anything else.
    /// </summary>
    public static (double Lat, double Lon)? Position(string line)
    {
        string info = InfoOf(line);
        if (info.Length < 2) return null;
        try
        {
            switch (info[0])
            {
                case '!' or '=': return Plain(info, 1);
                case '/' or '@': return info.Length > 8 ? Plain(info, 8) : null;
                case '`' or '\'':
                    int gt = line.IndexOf('>');
                    string dest = line[(gt + 1)..].Split(',', ':')[0].Split('-')[0];
                    return MicE(dest, info);
                default: return null;
            }
        }
        catch (Exception e) when (e is FormatException or ArgumentException or IndexOutOfRangeException) { return null; }
    }

    private static (double, double)? Plain(string s, int i)
    {
        if (s.Length < i + 13) return null;
        char c = s[i];
        if (char.IsDigit(c) || c == ' ')
        {
            if (s.Length < i + 19) return null;
            string la = s.Substring(i, 8).Replace(' ', '0'), lo = s.Substring(i + 9, 9).Replace(' ', '0');
            if (!double.TryParse(la[2..7], NumberStyles.Float, CultureInfo.InvariantCulture, out double lam) ||
                !double.TryParse(lo[3..8], NumberStyles.Float, CultureInfo.InvariantCulture, out double lom)) return null;
            double lat = int.Parse(la[..2], CultureInfo.InvariantCulture) + lam / 60, lon = int.Parse(lo[..3], CultureInfo.InvariantCulture) + lom / 60;
            if (la[7] == 'S') lat = -lat;
            if (lo[8] == 'W') lon = -lon;
            return Ok(lat, lon);
        }
        // Compressed: table, 4 x latitude, 4 x longitude (base 91), code...
        double B91(int at) { double v = 0; for (int k = 0; k < 4; k++) { int d = s[at + k] - 33; if (d is < 0 or > 90) throw new FormatException(); v = v * 91 + d; } return v; }
        return Ok(90 - B91(i + 1) / 380926.0, -180 + B91(i + 5) / 190463.0);
    }

    private static (double, double)? MicE(string dest, string info)
    {
        if (dest.Length < 6 || info.Length < 9) return null;
        var d = new int[6];
        int amb = -1;   // the first ambiguity space (K, L, Z: a digit left out)
        for (int k = 0; k < 6; k++)
        {
            char c = dest[k];
            bool space = c is 'K' or 'L' or 'Z';
            if (space) { if (amb < 0) amb = k; }
            else if (amb >= 0) return null;   // ambiguity only at the end (as APRSBox decodes it)
            d[k] = c is >= '0' and <= '9' ? c - '0' : c is >= 'A' and <= 'J' ? c - 'A' : c is >= 'P' and <= 'Y' ? c - 'P' : space ? 0 : throw new FormatException();
        }
        if (amb >= 0) d[amb] = 5;   // APRSBox: the middle of what was left out (the first such digit 5, the rest 0)
        double lat = d[0] * 10 + d[1] + (d[2] * 10 + d[3] + (d[4] * 10 + d[5]) / 100.0) / 60;
        if (!MicFlag(dest[3])) lat = -lat;
        int deg = info[1] - 28;
        if (MicFlag(dest[4])) deg += 100;
        if (deg is >= 180 and <= 189) deg -= 80; else if (deg is >= 190 and <= 199) deg -= 190;
        int min = info[2] - 28;
        if (min >= 60) min -= 60;
        double lon = deg + (min + (info[3] - 28) / 100.0) / 60;
        if (MicFlag(dest[5])) lon = -lon;
        return Ok(lat, lon);
    }

    /// <summary>A Mic-E destination flag (N, +100°, W) as APRSBox reads it: A-J or P-Z.</summary>
    private static bool MicFlag(char c) => c is >= 'A' and <= 'J' or >= 'P' and <= 'Z';

    private static (double, double)? Ok(double lat, double lon) =>
        lat is >= -90 and <= 90 && lon is >= -180 and <= 180 && !(lat == 0 && lon == 0) ? (lat, lon) : null;

    /// <summary>
    /// The digipeaters a path went through, in order: the stations before its last used element ("*") - a digi that
    /// puts its call in starred ("DIGI*,WIDE2*") or not ("DIGI-2,WIDE1*", LoRa's), aliases and q-codes left out.
    /// </summary>
    public static List<string> Digis(string path)
    {
        var p = path.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int last = Array.FindLastIndex(p, x => x.EndsWith('*'));
        var list = new List<string>();
        for (int k = 0; k <= last; k++)
        {
            string c = p[k].TrimEnd('*');
            if (!IsAlias(c) && !c.StartsWith("qA", StringComparison.Ordinal)) list.Add(c);
        }
        return list;
    }

    // ---------------------------------------------------------------- stats, echo

    private static int _digiToday;

    private static bool Derive(AprsDb db, bool slow)
    {
        var now = DateTime.UtcNow;
        var st = _stationsView;
        int h1 = 0, h24 = 0;
        foreach (var s in st)
        {
            var rf = Max(s.Rf2mAt, s.LoraAt);
            if (rf is null) continue;
            if (rf >= now.AddHours(-1)) h1++;
            if (rf >= now.AddHours(-24)) h24++;
        }
        var frames = _framesView;
        int fh = frames.Count(f => !f.Tx && f.Iface is int i && (i == Iface2m || i == IfaceLora) && f.At >= now.AddHours(-1));
        if (slow && MyStation is { } me)
        {
            // Our digipeats today: what went out on 2 m with our call used in its path, since local midnight - or since
            // the oldest frame APRSBox still keeps (about 6 h; its digi flows' log keeps only their last 200 events).
            var midnight = DateTime.Today.ToUniversalTime();
            var r = db.Rows("SELECT COUNT(*) FROM traffic_frames WHERE direction = 'tx' AND interface_id = ?1 AND created_at >= ?2 AND line LIKE ?3",
                            Iface2m, IsoUtc(midnight), "%," + me.Call + "*%");
            _digiToday = r.Count > 0 ? (int)(Lng(r[0][0]) ?? 0) : 0;
            var first = db.Rows("SELECT MIN(created_at) FROM traffic_frames");
            DateTime? from = first.Count > 0 ? Time(Str(first[0][0])) : null;
            DigiFrom = from > midnight ? from : null;
        }
        var stats = (h1, h24, fh, _digiToday);
        bool changed = stats != Stats;
        Stats = stats;
        var echo = FindEcho(frames, now);
        if (echo != LastEcho) { LastEcho = echo; changed = true; }
        return changed;
    }

    /// <summary>Our last beacon on 2 m and who repeated it: our own position heard back with a used digi in its path.</summary>
    private static Echo? FindEcho(Frame[] frames, DateTime now)
    {
        if (MyStation is not { } me) return LastEcho;
        Frame? beacon = null;
        for (int i = frames.Length - 1; i >= 0; i--)
        {
            var f = frames[i];
            if (f.Tx && f.Iface == Iface2m && f.From == me.Call && IsPosition(f.Line)) { beacon = f; break; }
        }
        if (beacon is null) return LastEcho is { } le && le.BeaconAt > now.AddMinutes(-90) ? le : null;
        string? via = null;
        foreach (var f in frames)
        {
            if (f.Tx || f.Iface != Iface2m || f.From != me.Call || f.At < beacon.At || f.At > beacon.At.AddSeconds(120)) continue;
            var path = PathOf(f.Line);
            var used = path.LastOrDefault(p => p.EndsWith('*'));
            if (used is null) continue;
            // The digi we heard it from: the last station of its path (Digis), else the alias it used.
            via = Digis(string.Join(',', path)).LastOrDefault() ?? used.TrimEnd('*');
            break;
        }
        return new Echo(beacon.At, via, via is null && now - beacon.At < TimeSpan.FromSeconds(120));
    }

    // ---------------------------------------------------------------- messages (read only: APRSBox marks them read)

    /// <summary>A conversation of APRSBox's messages: a station's (direct) or a group's (CQ, QST, ALL...).</summary>
    public sealed record Conv(long Id, string Call, bool Group, int Count, int Unread, DateTime Last, string LastText, bool LastRx);
    public sealed record Msg(long Id, bool Rx, string From, string To, string Text, string Status, bool Unread, DateTime At);

    public static Conv[] Convs { get; private set; } = Array.Empty<Conv>();
    /// <summary>Unread as APRSBox counts them (its inbox badge): not the own station's, the alarm groups', the muted senders'.</summary>
    public static int Unread { get; private set; }
    public static long ThreadId { get; private set; } = -1;
    public static Msg[] ThreadMsgs { get; private set; } = Array.Empty<Msg>();
    private static long _threadWant = -1;
    private static string _msgStamp = "";
    private static long _msgAt = long.MinValue / 2;

    /// <summary>The screen shows this conversation: its messages read on (within a second).</summary>
    public static void WantThread(long id) => Volatile.Write(ref _threadWant, id);

    // ---- read on the panel, at once (13.12, user: "przeczytało się, ale po czasie. zrób normalnie"): a conversation
    // marked read here shows read straight away, before APRSBox's own write (its Python, ~0.75 s) and this server's next
    // read of its data; held so for 30 s or until APRSBox's data agrees. ----
    private static readonly Dictionary<long, long> _readLocal = new();
    private static Dictionary<long, int> _convCounted = new();   // per conversation: its unread in the inbox badge

    public static void MarkReadLocal(long id)
    {
        lock (_readLocal) _readLocal[id] = Environment.TickCount64;
        Convs = Convs.Select(c => c.Id == id && c.Unread > 0 ? c with { Unread = 0 } : c).ToArray();
        var counted = _convCounted;
        if (counted.TryGetValue(id, out int n) && n > 0) Unread = Math.Max(0, Unread - n);
        if (ThreadId == id) ThreadMsgs = ThreadMsgs.Select(m => m.Unread ? m with { Unread = false } : m).ToArray();
        Interlocked.Increment(ref _version);
    }

    /// <summary>APRSBox's messages read again at the next poll (its data has just changed).</summary>
    public static void ReadSoon() => _msgAt = long.MinValue / 2;

    private static HashSet<long> ReadLocally()
    {
        long now = Environment.TickCount64;
        lock (_readLocal)
        {
            foreach (var k in _readLocal.Where(kv => now - kv.Value > 30_000).Select(kv => kv.Key).ToList()) _readLocal.Remove(k);
            return _readLocal.Keys.ToHashSet();
        }
    }

    private static bool ReadMessages(AprsDb db)
    {
        long now = Environment.TickCount64, want = Volatile.Read(ref _threadWant);
        bool thread = want != ThreadId;
        if (now - _msgAt < 5000 && !thread) return false;
        _msgAt = now;
        bool changed = false;
        var st = db.Rows("SELECT MAX(id), MAX(updated_at), SUM(is_unread) FROM aprs_messages");
        string stamp = st.Count > 0 ? $"{Str(st[0][0])}|{Str(st[0][1])}|{Str(st[0][2])}" : "";
        if (stamp != _msgStamp)
        {
            _msgStamp = stamp;
            ReadConvs(db);
            changed = thread = true;
        }
        if (thread && want >= 0)
        {
            var list = new List<Msg>();
            bool readHere = ReadLocally().Contains(want);
            foreach (var r in db.Rows("SELECT id, direction, sender, addressee, message_text, status, is_unread, created_at FROM aprs_messages " +
                                      "WHERE conversation_id = ?1 ORDER BY id DESC LIMIT 150", want))
                list.Add(new Msg(Lng(r[0]) ?? 0, Str(r[1]) == "rx", Str(r[2]), Str(r[3]), Str(r[4]), Str(r[5]), Lng(r[6]) == 1 && !readHere, Time(Str(r[7])) ?? DateTime.MinValue));
            list.Reverse();
            ThreadMsgs = list.ToArray();
            ThreadId = want;
            changed = true;
        }
        return changed;
    }

    private static void ReadConvs(AprsDb db)
    {
        var rows = db.Rows("SELECT c.id, c.remote_callsign, c.remote_ssid, c.conversation_kind, COUNT(m.id), " +
                           "SUM(CASE WHEN m.direction = 'rx' AND m.is_unread = 1 THEN 1 ELSE 0 END), MAX(m.created_at), MAX(m.id) " +
                           "FROM aprs_message_conversations c JOIN aprs_messages m ON m.conversation_id = c.id " +
                           "GROUP BY c.id ORDER BY MAX(m.created_at) DESC LIMIT 80");
        var last = new Dictionary<long, (string Text, bool Rx)>();
        var ids = rows.Select(r => Lng(r[7]) ?? 0).Where(i => i > 0).ToList();
        if (ids.Count > 0)
            foreach (var r in db.Rows($"SELECT id, message_text, direction FROM aprs_messages WHERE id IN ({string.Join(',', ids)})"))
                last[Lng(r[0]) ?? 0] = (Str(r[1]), Str(r[2]) == "rx");
        var local = ReadLocally();
        Convs = rows.Select(r =>
        {
            var l = last.TryGetValue(Lng(r[7]) ?? 0, out var v) ? v : ("", true);
            long id = Lng(r[0]) ?? 0;
            int dbUnread = (int)(Lng(r[5]) ?? 0);
            if (dbUnread == 0 && local.Contains(id)) lock (_readLocal) _readLocal.Remove(id);   // APRSBox agrees now
            return new Conv(id, DisplayCall(Str(r[1]), Str(r[2])), Str(r[3]) == "group", (int)(Lng(r[4]) ?? 0), local.Contains(id) ? 0 : dbUnread,
                            Time(Str(r[6])) ?? DateTime.MinValue, l.Item1, l.Item2);
        }).ToArray();

        // The inbox badge as APRSBox's get_unread_inbox_count has it.
        string own = Canonical(MyStation?.Call ?? "");
        var alarm = SettingList(db, "aprs.alarm_groups").ToHashSet();
        var muted = SettingList(db, "messages.muted_senders");
        int unread = 0;
        var counted = new Dictionary<long, int>();
        foreach (var r in db.Rows("SELECT c.remote_callsign, c.remote_ssid, m.addressee, m.sender, COUNT(m.id), c.id FROM aprs_message_conversations c " +
                                  "JOIN aprs_messages m ON m.conversation_id = c.id WHERE m.direction = 'rx' AND m.is_unread = 1 " +
                                  "GROUP BY c.id, m.addressee, m.sender"))
        {
            long cid = Lng(r[5]) ?? 0;
            if (local.Contains(cid)) continue;   // read here a moment ago
            string conv = DisplayCall(Str(r[0]), Str(r[1]));
            if (own.Length > 0 && Canonical(conv) == own) continue;
            if (alarm.Contains(conv.Trim().ToUpperInvariant()) || alarm.Contains(Str(r[2]).Trim().ToUpperInvariant())) continue;
            string sender = Canonical(Str(r[3]));
            if (muted.Any(m => m == sender || !m.Contains('-') && sender.Split('-')[0] == m)) continue;
            int n = (int)(Lng(r[4]) ?? 0);
            unread += n;
            counted[cid] = counted.GetValueOrDefault(cid) + n;
        }
        _convCounted = counted;
        Unread = unread;
    }

    private static List<string> SettingList(AprsDb db, string key)
    {
        var r = db.Rows("SELECT value FROM app_settings WHERE key = ?1", key);
        string v = r.Count > 0 ? Str(r[0][0]) : "";
        return v.Replace('\n', ',').Replace(' ', ',').Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(Canonical).Where(s => s.Length > 0).ToList();
    }

    public static string DisplayCall(string call, string ssid) =>
        call.Trim().ToUpperInvariant() + (ssid.Trim() is { Length: > 0 } s && s != "0" ? "-" + s : "");

    /// <summary>A call as APRSBox compares them: upper case, "-0" dropped.</summary>
    public static string Canonical(string call)
    {
        string c = call.Trim().ToUpperInvariant();
        return c.EndsWith("-0") ? c[..^2] : c;
    }

    // ---------------------------------------------------------------- a message to the own station: a bubble everywhere

    private static long _watchAt = long.MinValue / 2, _lastMsgId = -1;
    private static readonly List<ScannerScreen.PopInfo> _msgPops = new();

    /// <summary>The bubble of the newest message to the own station, maxAgeMs long (DeviceSession, every screen).</summary>
    public static List<ScannerScreen.PopInfo> MessagePops(long maxAgeMs)
    {
        Start();
        long now = Environment.TickCount64;
        lock (Lock)
            return _msgPops.Count > 0 && now - _msgPops[^1].AtMs < maxAgeMs ? new List<ScannerScreen.PopInfo> { _msgPops[^1] } : new();
    }

    /// <summary>Every 10 s: messages APRSBox got since the last look, to the own station (as it is set in APRSBox).</summary>
    private static void WatchMessages()
    {
        long now = Environment.TickCount64;
        if (now - _watchAt < 10_000) return;
        _watchAt = now;
        if (Db() is not { } db) return;
        if (MyStation is null) ReadSettings(db);
        if (MyStation is not { } me) return;
        if (_lastMsgId < 0)
        {
            var m = db.Rows("SELECT MAX(id) FROM aprs_messages");
            _lastMsgId = m.Count > 0 ? Lng(m[0][0]) ?? 0 : 0;   // from now on: the old ones are no news
            return;
        }
        string own = Canonical(me.Call);
        foreach (var r in db.Rows("SELECT id, sender, addressee, message_text FROM aprs_messages WHERE id > ?1 AND direction = 'rx' ORDER BY id", _lastMsgId))
        {
            long id = Lng(r[0]) ?? 0;
            if (id > _lastMsgId) _lastMsgId = id;
            if (Canonical(Str(r[2])) != own) continue;
            var pop = new ScannerScreen.PopInfo(-1000 - (int)(id % 1_000_000), "APRS · WIADOMOŚĆ", Str(r[1]), 0, "", Environment.TickCount64, Str(r[3]));
            lock (Lock)
            {
                _msgPops.Add(pop);
                if (_msgPops.Count > 4) _msgPops.RemoveAt(0);
            }
            Console.WriteLine($"[aprs] nowa wiadomość do {own} od {Str(r[1])}");
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>The path of a TNC2 line: SRC>DST,P1,P2:info -> [P1, P2].</summary>
    public static string[] PathOf(string line)
    {
        int gt = line.IndexOf('>'), colon = line.IndexOf(':');
        if (gt < 0 || colon < gt) return Array.Empty<string>();
        var head = line[(gt + 1)..colon].Split(',');
        return head.Length > 1 ? head[1..] : Array.Empty<string>();
    }

    /// <summary>APRSBox logs what it hears as "SRC > DST , P1,P2:info": the header without its spaces, as Direwolf shows it.</summary>
    private static string Tnc2(string line)
    {
        int c = line.IndexOf(':');
        if (c < 0) return line.Trim();
        string head = line[..c];
        return head.Contains(' ') ? head.Replace(" ", "") + line[c..] : line;
    }

    public static string InfoOf(string line) => line.IndexOf(':') is >= 0 and var c ? line[(c + 1)..] : "";

    /// <summary>A path alias, not a station: WIDEn-N, TRACEn-N, RELAY, SPn-N (Polish regional), qA.., TCPIP...</summary>
    public static bool IsAlias(string p) => AliasRx.IsMatch(p.TrimEnd('*'));
    private static readonly System.Text.RegularExpressions.Regex AliasRx = new(
        @"^(WIDE\d?(-\d)?|TRACE\d?(-\d)?|RELAY|ECHO|GATE|SP\d(-\d)?|TCPIP|TCPXX|RFONLY|NOGATE|qA[A-Z])$",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    private static bool IsPosition(string line)
    {
        string info = InfoOf(line);
        return info.Length > 0 && info[0] is '=' or '!' or '@' or '/' or '`' or '\'';
    }

    private static DateTime? Max(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a > b ? a : b;
    public static DateTime? Time(string? s) =>
        s is { Length: > 0 } && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t.UtcDateTime : null;
    private static string IsoUtc(DateTime t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'+00:00'", CultureInfo.InvariantCulture);
    private static string Str(object? o) => o switch { null => "", string s => s, _ => Convert.ToString(o, CultureInfo.InvariantCulture) ?? "" };
    private static long? Lng(object? o) => o switch { long l => l, double d => (long)d, string s when long.TryParse(s, out var v) => v, _ => null };
    private static double? Dbl(object? o) => o switch
    {
        double d => d, long l => l,
        string s when double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) => v,
        _ => null,
    };
    private static char Ch(object? o, char def) => Str(o) is { Length: > 0 } s ? s[0] : def;
    private static string? JS(JsonElement j, string k) =>
        j.TryGetProperty(k, out var v) ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), _ => null } : null;
    private static double? J(JsonElement j, string k) =>
        j.TryGetProperty(k, out var v) ? v.ValueKind switch
        {
            JsonValueKind.Number => v.GetDouble(),
            JsonValueKind.String when double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
            _ => null,
        } : null;
}
