using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;

namespace CydMonitor;

/// <summary>
/// Motion recordings of the mini camera (9.12, user: "nagrania tylko jak pojawi sie ruch"). The camera
/// cannot do it itself (probed 9.12): its card records all the time it is awake, its record plan and
/// event-record settings are ignored, and its own motion alarm goes only to the vendor's cloud. So the
/// server watches its live picture:
///  - ~2.5 times a second the newest frame, shrunk to 80 x 60 grey, is compared with a background that
///    follows the picture slowly. The overall brightness change is taken out first (the exposure, a lamp
///    dimming); a grey change of more than 16 levels on at least 1.2 % of the picture, twice in a row,
///    is motion.
///  - A recording then starts with the last 5 s before it (kept in memory) and goes on until 30 s after
///    the last motion (at most 10 min a file), with the camera's sound. ffmpeg makes
///    "ruch yyyy-MM-dd HH.mm.ss.mp4" in Documents\Nagrania mini kamery\ruch (the panel's microphone gain).
///  - The times go to mini-ruch.txt: the playback timeline's orange marks, the panel's "ruch: dziś" line.
///  - Recordings older than 30 days are deleted (user 9.12), the marks kept as long.
/// The numbers above are the defaults: the user's own file "ustawienia kamery.txt" beside the recordings
/// (user 9.12: "osobny plik konfiguracji kamery w nagraniach, z wyjasnieniami") sets them and the camera's
/// address; made with explanations when missing, read again within 5 s of a change.
/// The mini camera's connection runs all the time it is switched on (MiniRun), the screen shares it.
/// </summary>
internal static partial class CameraScreen
{
    private const int MotW = 80, MotH = 60;
    private const int MotionSampleMs = 400;
    private const long MotionStatMs = 3_600_000;   // a line in the log this often: what the watcher saw
    // From "ustawienia kamery.txt" (the defaults here; 9.12 test: calm noise <= 0.08 %, a wave 15-29 %).
    private static volatile bool _motionEnabled = true;
    private static double _motionPct = 1.2;        // % of the picture changed
    private static volatile int _motionDiff = 16;  // grey levels a pixel must change
    private static volatile int _preMs = 5000, _postMs = 30_000, _maxClipMs = 600_000, _keepDays = 30;
    private static volatile string? _camIp;        // the camera's address, when the file gives one
    private static DateTime _camCfgTime = DateTime.MinValue;
    private static long _camCfgCheckAt;
    private static bool MotionEnabled => _motionEnabled;
    // Properties, not fields: the other file's fields (SaveDir, Dir) may not be set yet when this file's are.
    private static string MotionDir => Path.Combine(SaveDir, "ruch");
    private static string MotionMarksFile => Path.Combine(Dir, "mini-ruch.txt");
    private static string CamCfgFile => Path.Combine(SaveDir, "ustawienia kamery.txt");
    private static readonly object MotionLock = new();
    private static readonly object CamCfgLock = new();
    private static readonly Queue<(long Ms, byte[] Jpeg)> _motPreFrames = new();
    private static readonly Queue<(long Ms, byte[] Pcm)> _motPreAudio = new();
    private static byte[]? _motLatest;
    private static long _motLatestMs;
    private static MiniSaver? _motSaver;
    private static long _motClipStart, _motLastMotion;
    private static List<(long StartMs, long EndMs)>? _motMarks;   // loaded on first use
    private static Thread? _motThread;

    // The file as it is made when missing: every setting explained (Polish, for the user).
    private const string CamCfgTemplate = """
# USTAWIENIA MINI KAMERY
# Serwer panelu WS czyta ten plik sam - po zapisaniu zmiany działają w ciągu kilku sekund,
# niczego nie trzeba restartować.
#
# Jak wpisywać:
#  - jedna linia = jedno ustawienie, w postaci:   nazwa = wartość
#  - wszystko po znaku # to komentarz (serwer go pomija)
#  - liczby z kropką albo przecinkiem (1.2 albo 1,2)
#  - gdy wpiszesz coś złego, serwer zostawi poprzednią wartość i zapisze to w swoim logu
#  - gdy usuniesz ten plik, serwer zrobi nowy z wartościami domyślnymi
#
# Filmy z ruchem: folder "ruch" obok tego pliku (ruch RRRR-MM-DD GG.MM.SS.mp4).

# ---------------------------------------------------------------- WYKRYWANIE RUCHU

# Czy serwer ma pilnować ruchu i nagrywać filmy:  tak / nie
# "nie" = serwer łączy się z kamerą tylko wtedy, gdy na panelu otworzysz ekran kamery.
wykrywanie_ruchu = tak

# CZUŁOŚĆ 1: jaka część obrazu musi się zmienić, żeby był to ruch - w procentach.
# Mniej = czulej (łapie też małe rzeczy daleko), więcej = mniej czule.
# Rozsądnie 0.5 - 5. Domyślnie 1.2. (Dla porównania: machanie ręką przed kamerą = 15-29 %,
# spokojny pokój = najwyżej 0.1 %.)
czulosc_procent = 1.2

# CZUŁOŚĆ 2: o ile musi się zmienić jasność punktu obrazu (skala 0-255).
# Mniej = czulej (łapie słaby ruch w ciemnym pokoju), ale za mało = fałszywe nagrania od szumu.
# Rozsądnie 10 - 40. Domyślnie 16.
czulosc_jasnosc = 16

# ---------------------------------------------------------------- NAGRANIA

# Ile sekund PRZED ruchem ma być w filmie (0 - 15). Domyślnie 5.
sekundy_przed = 5

# Ile sekund PO ostatnim ruchu nagrywać dalej (5 - 300). Domyślnie 30.
sekundy_po = 30

# Najdłuższy jeden plik w minutach (1 - 60). Przy dłuższym ruchu powstaje następny plik. Domyślnie 10.
najdluzszy_plik_minut = 10

# Po ilu dniach kasować stare filmy z ruchem (1 - 3650), albo 0 = nigdy nie kasuj. Domyślnie 30.
trzymaj_dni = 30

# ---------------------------------------------------------------- POŁĄCZENIE

# Adres IP mini kamery w sieci domowej. Zmień, gdy router da kamerze inny adres.
adres_kamery = {IP}
""";

    /// <summary>Reads "ustawienia kamery.txt" when it changed (at most every 5 s; makes it when missing).
    /// Called by the watcher and before every connection.</summary>
    private static void CamConfigCheck(bool force = false)
    {
        lock (CamCfgLock)
        {
            long now = Environment.TickCount64;
            if (!force && now < _camCfgCheckAt) return;
            _camCfgCheckAt = now + 5000;
            try
            {
                if (!File.Exists(CamCfgFile))
                {
                    var cfg = Config();
                    string ip = cfg.TryGetValue("mini_kamera_ip", out var t) && IPAddressOk(t) ? t : "192.168.0.200";
                    Directory.CreateDirectory(SaveDir);
                    File.WriteAllText(CamCfgFile, CamCfgTemplate.Replace("{IP}", ip).Replace("\n", "\r\n").Replace("\r\r\n", "\r\n"), new System.Text.UTF8Encoding(true));
                    Log($"mini: zrobiłem plik ustawień kamery: {CamCfgFile}");
                }
                var time = File.GetLastWriteTimeUtc(CamCfgFile);
                if (time == _camCfgTime) return;
                _camCfgTime = time;
                CamConfigRead(File.ReadAllLines(CamCfgFile));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool IPAddressOk(string s) => System.Net.IPAddress.TryParse(s.Trim(), out var a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;

    private static void CamConfigRead(string[] lines)
    {
        var bad = new List<string>();
        foreach (var raw in lines)
        {
            string line = raw;
            int hash = line.IndexOf('#');
            if (hash >= 0) line = line[..hash];
            int eq = line.IndexOf('=');
            if (eq < 0) { if (line.Trim().Length > 0) bad.Add(line.Trim()); continue; }
            string key = line[..eq].Trim().ToLowerInvariant(), val = line[(eq + 1)..].Trim();
            bool Num(double lo, double hi, out double v) =>
                double.TryParse(val.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && v >= lo && v <= hi;
            double d;
            switch (key)
            {
                case "wykrywanie_ruchu":
                    string b = val.ToLowerInvariant();
                    if (b is "tak" or "wl" or "wł" or "1") _motionEnabled = true;
                    else if (b is "nie" or "wyl" or "wył" or "0") _motionEnabled = false;
                    else bad.Add(raw.Trim());
                    break;
                case "czulosc_procent": case "czułość_procent":
                    if (Num(0.05, 100, out d)) _motionPct = d; else bad.Add(raw.Trim());
                    break;
                case "czulosc_jasnosc": case "czułość_jasność":
                    if (Num(1, 255, out d)) _motionDiff = (int)Math.Round(d); else bad.Add(raw.Trim());
                    break;
                case "sekundy_przed":
                    if (Num(0, 15, out d)) _preMs = (int)(d * 1000); else bad.Add(raw.Trim());
                    break;
                case "sekundy_po":
                    if (Num(5, 300, out d)) _postMs = (int)(d * 1000); else bad.Add(raw.Trim());
                    break;
                case "najdluzszy_plik_minut": case "najdłuższy_plik_minut":
                    if (Num(1, 60, out d)) _maxClipMs = (int)(d * 60_000); else bad.Add(raw.Trim());
                    break;
                case "trzymaj_dni":
                    if (Num(0, 3650, out d)) _keepDays = (int)Math.Round(d); else bad.Add(raw.Trim());
                    break;
                case "adres_kamery":
                    if (IPAddressOk(val)) _camIp = val; else bad.Add(raw.Trim());
                    break;
                default:
                    bad.Add(raw.Trim());
                    break;
            }
        }
        Log($"mini: ustawienia kamery: ruch {(_motionEnabled ? "tak" : "nie")}, czułość {_motionPct.ToString("0.##", CultureInfo.InvariantCulture)}% / {_motionDiff}, "
            + $"przed {_preMs / 1000.0:0.#} s, po {_postMs / 1000} s, plik do {_maxClipMs / 60_000} min, trzymaj {(_keepDays == 0 ? "zawsze" : _keepDays + " dni")}, adres {_camIp ?? "domyślny"}");
        foreach (var x in bad) Log($"mini: ustawienia kamery – nie rozumiem linii \"{x}\", zostaje poprzednia wartość");
        _version++;
    }

    private static void StartMotion()
    {
        if (_motThread is not null) return;
        _motThread = new Thread(RunMotion) { IsBackground = true, Name = "mini-motion", Priority = ThreadPriority.BelowNormal };
        _motThread.Start();
    }

    /// <summary>A live frame (the camera's thread): kept for the 5 s before motion, written while recording,
    /// and the newest one handed to the watcher.</summary>
    private static void MotionFrame(byte[] jpeg)
    {
        if (!_motionEnabled) return;
        long ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (MotionLock)
        {
            _motLatest = jpeg;
            _motLatestMs = ms;
            _motSaver?.Frame(jpeg, ms);
            _motPreFrames.Enqueue((ms, jpeg));
            while (_motPreFrames.Count > 0 && ms - _motPreFrames.Peek().Ms > _preMs) _motPreFrames.Dequeue();
        }
    }

    /// <summary>The live sound (8000 Hz PCM), as the frames.</summary>
    private static void MotionAudio(byte[] pcm)
    {
        if (!_motionEnabled) return;
        long ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (MotionLock)
        {
            _motSaver?.Audio(pcm);
            _motPreAudio.Enqueue((ms, pcm));
            while (_motPreAudio.Count > 0 && ms - _motPreAudio.Peek().Ms > _preMs + 1000) _motPreAudio.Dequeue();
        }
    }

    /// <summary>The connection ended: a recording running is finished, the memory emptied.</summary>
    private static void MotionLost()
    {
        MotionClipCheck(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), lost: true);
        lock (MotionLock)
        {
            _motPreFrames.Clear();
            _motPreAudio.Clear();
            _motLatest = null;
        }
    }

    private static void RunMotion()
    {
        float[]? bg = null;
        long lastMs = 0;
        int hits = 0, samples = 0, moving = 0, clips = 0;
        double maxScore = 0;
        long statAt = Environment.TickCount64 + MotionStatMs;
        long cleanAt = Environment.TickCount64 + 120_000;
        while (true)
        {
            Thread.Sleep(MotionSampleMs);
            try
            {
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                CamConfigCheck();
                if (MotionClipCheck(nowMs)) clips++;
                if (Environment.TickCount64 >= cleanAt) { cleanAt = Environment.TickCount64 + 6 * 3_600_000L; MotionCleanup(); }
                if (Environment.TickCount64 >= statAt)
                {
                    statAt = Environment.TickCount64 + MotionStatMs;
                    if (samples > 0)
                        Log($"mini: ruch – godzina: {samples} porównań, z ruchem {moving}, nagrań {clips}, największa zmiana {maxScore * 100:0.0}% obrazu (próg {_motionPct:0.0}%)");
                    samples = moving = clips = 0;
                    maxScore = 0;
                }
                byte[]? jpeg;
                long ms;
                lock (MotionLock) { jpeg = _motLatest; ms = _motLatestMs; _motLatest = null; }
                if (jpeg is null || !_motionEnabled) continue;
                var cur = Shrink(jpeg);
                if (cur is null) continue;
                if (bg is null || ms - lastMs > 3000)
                {
                    // A fresh start (the first picture, or after playback or a reconnect): it is the background.
                    bg = new float[cur.Length];
                    for (int i = 0; i < cur.Length; i++) bg[i] = cur[i];
                    lastMs = ms;
                    hits = 0;
                    continue;
                }
                lastMs = ms;
                double score = Score(bg, cur);
                samples++;
                maxScore = Math.Max(maxScore, score);
                bool now = score * 100 >= _motionPct;
                if (now) moving++;
                hits = now ? hits + 1 : 0;
                // The background follows the picture: quickly when still, slowly while something moves
                // (a thing left standing becomes background in ~10 s).
                float k = now ? 0.05f : 0.3f;
                for (int i = 0; i < cur.Length; i++) bg[i] += k * (cur[i] - bg[i]);
                if (hits >= 2) MotionSeen(nowMs, score);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or ExternalException)
            {
                Log("mini: ruch – " + e.Message);
            }
        }
    }

    /// <summary>Motion recordings older than trzymaj_dni (30; user 9.12 "kasuj po 30 dniach") deleted; only the
    /// "ruch *.mp4" files in the ruch folder. Two minutes after the start, then every 6 hours.</summary>
    private static void MotionCleanup()
    {
        int keep = _keepDays;
        if (keep <= 0 || !Directory.Exists(MotionDir)) return;   // 0 = never
        var limit = DateTime.Now.AddDays(-keep);
        int n = 0;
        long bytes = 0;
        foreach (var f in new DirectoryInfo(MotionDir).GetFiles("ruch *.mp4"))
        {
            if (f.LastWriteTime >= limit) continue;
            try { long len = f.Length; f.Delete(); n++; bytes += len; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        if (n > 0) Log($"mini: ruch – skasowane nagrania starsze niż {keep} dni: {n} ({bytes / 1048576} MB)");
    }

    /// <summary>The share of the picture that changed, the overall brightness change taken out.</summary>
    private static double Score(float[] bg, byte[] cur)
    {
        double sb = 0, sc = 0;
        for (int i = 0; i < cur.Length; i++) { sb += bg[i]; sc += cur[i]; }
        float shift = (float)((sc - sb) / cur.Length);
        int changed = 0;
        for (int i = 0; i < cur.Length; i++)
            if (Math.Abs(cur[i] - bg[i] - shift) > _motionDiff) changed++;
        return changed / (double)cur.Length;
    }

    /// <summary>A JPEG as 80 x 60 grey (the shrinking averages the camera's noise away).</summary>
    private static byte[]? Shrink(byte[] jpeg)
    {
        try
        {
            using var ms = new MemoryStream(jpeg);
            using var img = Image.FromStream(ms, false, false);
            using var bmp = new Bitmap(MotW, MotH, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(img, 0, 0, MotW, MotH);
            }
            var data = bmp.LockBits(new Rectangle(0, 0, MotW, MotH), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                var raw = new byte[data.Stride * MotH];
                Marshal.Copy(data.Scan0, raw, 0, raw.Length);
                var o = new byte[MotW * MotH];
                for (int y = 0; y < MotH; y++)
                    for (int x = 0; x < MotW; x++)
                    {
                        int p = y * data.Stride + x * 3;   // B G R
                        o[y * MotW + x] = (byte)((raw[p + 2] * 77 + raw[p + 1] * 150 + raw[p] * 29) >> 8);
                    }
                return o;
            }
            finally { bmp.UnlockBits(data); }
        }
        catch (Exception e) when (e is ArgumentException or ExternalException or OutOfMemoryException) { return null; }   // a broken frame
    }

    /// <summary>Motion now: a recording starts (with the 5 s before) or goes on.</summary>
    private static void MotionSeen(long nowMs, double score)
    {
        lock (MotionLock)
        {
            _motLastMotion = nowMs;
            if (_motSaver is not null) return;
            try
            {
                var s = new MiniSaver(Path.Combine(Dir, "zapis-ruchu", DateTime.Now.ToString("yyyyMMdd-HHmmss")));
                long first = _motPreFrames.Count > 0 ? _motPreFrames.Peek().Ms : nowMs;
                foreach (var (fm, j) in _motPreFrames) s.Frame(j, fm);
                foreach (var (am, pcm) in _motPreAudio) if (am > first) s.Audio(pcm);
                _motSaver = s;
                _motClipStart = first;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log("mini: ruch – nie da się zacząć nagrania: " + e.Message);
                return;
            }
        }
        Log($"mini: ruch – początek nagrania (zmiana {score * 100:0.0}% obrazu)");
        _version++;
    }

    /// <summary>Ends the recording 30 s after the last motion, at 10 min, or when the camera is gone.
    /// True when one was ended.</summary>
    private static bool MotionClipCheck(long nowMs, bool lost = false)
    {
        MiniSaver done;
        long st, en;
        lock (MotionLock)
        {
            if (_motSaver is null) return false;
            bool quiet = nowMs - _motLastMotion > _postMs;
            bool tooLong = nowMs - _motClipStart > _maxClipMs;
            if (!lost && !quiet && !tooLong) return false;
            done = _motSaver;
            _motSaver = null;
            st = _motClipStart;
            en = Math.Min(nowMs, _motLastMotion + _postMs);
        }
        var cfg = Config();
        cfg.TryGetValue("__root", out var root);
        done.Finish(Path.Combine(root ?? "", "tools", "ffmpeg", "ffmpeg.exe"), MotionDir, _micDb, motion: true);
        AddMark(st, en);
        Log($"mini: ruch – koniec nagrania ({(en - st) / 1000} s{(lost ? ", kamera się rozłączyła" : "")})");
        _version++;
        return true;
    }

    // ---------------------------------------------------------------- the marks (mini-ruch.txt)

    /// <summary>The motion times, oldest first ("start end" in Unix ms a line; 30 days kept).</summary>
    private static List<(long StartMs, long EndMs)> MotionMarks()
    {
        lock (MotionLock)
        {
            if (_motMarks is null)
            {
                var list = new List<(long, long)>();
                long keep = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 30 * DayMs;
                int all = 0;
                try
                {
                    if (File.Exists(MotionMarksFile))
                        foreach (var line in File.ReadAllLines(MotionMarksFile))
                        {
                            var t = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                            if (t.Length < 2 || !long.TryParse(t[0], out long a) || !long.TryParse(t[1], out long b)) continue;
                            all++;
                            if (b >= keep) list.Add((a, b));
                        }
                    if (list.Count < all) File.WriteAllLines(MotionMarksFile, list.Select(m => $"{m.Item1} {m.Item2}"));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                _motMarks = list;
            }
            return new List<(long, long)>(_motMarks);
        }
    }

    private static void AddMark(long st, long en)
    {
        MotionMarks();   // loaded
        lock (MotionLock)
        {
            _motMarks!.Add((st, en));
            try
            {
                Directory.CreateDirectory(Dir);
                File.AppendAllText(MotionMarksFile, $"{st} {en}{Environment.NewLine}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The recordings panel's line: recording now, or today's count and the last one.</summary>
    private static string MotionInfo()
    {
        lock (MotionLock) if (_motSaver is not null) return "ruch – nagrywam";
        long today = DayStart(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        int n = 0;
        long last = 0;
        foreach (var (st, en) in MotionMarks())
            if (st >= today) { n++; last = en; }
        return n == 0 ? "ruch: dziś jeszcze nie było" : $"ruch: dziś {n}×, ost. {DateTimeOffset.FromUnixTimeMilliseconds(last).ToLocalTime():HH:mm}";
    }
}
