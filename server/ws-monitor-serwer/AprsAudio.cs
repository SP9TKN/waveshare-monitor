using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace CydMonitor;

/// <summary>
/// The APRS screen's spectrum (13.12.2026): the radio's audio as Direwolf hears it - the same input (direwolf.conf
/// ADEVICE, e.g. "290R2"), read alongside it through waveIn (MME shares the device), 12 kHz mono - into a waterfall
/// as the station's Audio PTT draws it: Hann FFT 2048 (about 5.9 Hz a bin), 19.5 lines a second, UZ7HO's scale
/// (22*log2) and "raduga" palette, 0-3000 Hz, the AFSK tones 1200 / 2200 Hz marked. Only while the APRS screen is
/// shown: with it away for 10 s the device is closed again.
/// Two pictures, drawn as the lines come: the Widmo tab's (big) and the map column's (mini); newest line on top.
/// </summary>
internal static class AprsAudio
{
    public const int MaxHz = 3000;
    // A line every 615 samples (51.25 ms, 19.5 a second): exactly two of the panel's refreshes (820 x 500 pixel clocks
    // at 16 MHz = 25.625 ms), so the panel, which shows them at its refreshes, keeps each one on show for two (13.12;
    // at 16 a second some stayed for two, some for three - the waterfall moved unevenly).
    public const int Rate = 12000, Hop = 615;
    private const double GainDb = 2;   // Audio PTT's setting on this station
    // On whole 16 px tiles (13.12): the panel keeps the tiles inside a waterfall it draws itself, a tile judged by its
    // middle - one only partly inside left the strip beside the waterfall unpainted (the tones' mark over a bubble).
    public const int BigW = 800, BigH = 320, MiniW = 208, MiniH = 48;

    private static readonly object Lock = new();
    private static readonly int[] Palette = Raduga();
    private static Bitmap? _big, _mini;
    private static int _bigHead, _miniHead, _lines;
    private static Thread? _thread;
    private static long _wantAt = long.MinValue / 2;

    /// <summary>Lines drawn so far (the screen redraws as they come).</summary>
    public static int Lines => Volatile.Read(ref _lines);
    /// <summary>What the input is doing: null while it runs, else why not.</summary>
    public static string? Status { get; private set; } = "dźwięk: start…";
    /// <summary>The input's name (from Windows), once open.</summary>
    public static string Device { get; private set; } = "";

    public static void Want()
    {
        Volatile.Write(ref _wantAt, Environment.TickCount64);
        if (_thread is not null) return;
        lock (Lock)
        {
            if (_thread is not null) return;
            _thread = new Thread(Run) { IsBackground = true, Name = "aprs-audio", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }
    }

    private static bool Wanted => Environment.TickCount64 - Volatile.Read(ref _wantAt) < 10_000;

    /// <summary>A waterfall into r (r's size: BigW x BigH or MiniW x MiniH), newest line on top.</summary>
    public static void Draw(Graphics g, Rectangle r, bool big)
    {
        lock (Lock)
        {
            var bmp = big ? _big : _mini;
            int head = big ? _bigHead : _miniHead;
            if (bmp is null)
            {
                g.FillRectangle(Brushes.Black, r);
                return;
            }
            int h = bmp.Height;
            var state = g.Save();
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            g.DrawImage(bmp, new Rectangle(r.X, r.Y, r.Width, h - head), new Rectangle(0, head, bmp.Width, h - head), GraphicsUnit.Pixel);
            if (head > 0)
                g.DrawImage(bmp, new Rectangle(r.X, r.Y + h - head, r.Width, head), new Rectangle(0, 0, bmp.Width, head), GraphicsUnit.Pixel);
            g.Restore(state);
        }
    }

    // ---------------------------------------------------------------- capture

    private static void Run()
    {
        while (true)
        {
            if (!Wanted) { Thread.Sleep(500); continue; }
            string? want = DirewolfConf.InputDevice();
            int id = FindDevice(want, out string name);
            if (id < 0)
            {
                SetStatus(want is null ? "dźwięk: nie znam wejścia Direwolfa (direwolf.conf)" : $"dźwięk: brak wejścia „{want}”");
                Sleep(5000);
                continue;
            }
            Device = name;
            Capture(id);   // till the screen goes away or the device fails
            if (Wanted) Sleep(3000);
        }
    }

    private static void Sleep(int ms)
    {
        for (int t = 0; t < ms && Wanted; t += 250) Thread.Sleep(250);
    }

    private static void SetStatus(string? s)
    {
        if (Status == s) return;
        Status = s;
        Interlocked.Increment(ref _lines);
    }

    /// <summary>The waveIn input whose name has want in it (MME names are cut at 31 characters, Direwolf matches so too).</summary>
    private static int FindDevice(string? want, out string name)
    {
        name = "";
        if (want is null) return -1;
        int n = Wave.waveInGetNumDevs();
        for (int i = 0; i < n; i++)
        {
            var caps = new Wave.WAVEINCAPS();
            if (Wave.waveInGetDevCaps(i, ref caps, Marshal.SizeOf<Wave.WAVEINCAPS>()) != 0) continue;
            if (caps.szPname.Contains(want, StringComparison.OrdinalIgnoreCase)) { name = caps.szPname; return i; }
        }
        return -1;
    }

    private static void Capture(int id)
    {
        const int BufSamples = Hop, Buffers = 10;   // a line a buffer (51.25 ms)
        using var done = new AutoResetEvent(false);
        var fmt = new Wave.WAVEFORMATEX { wFormatTag = 1, nChannels = 1, nSamplesPerSec = Rate, wBitsPerSample = 16, nBlockAlign = 2, nAvgBytesPerSec = Rate * 2 };
        int res = Wave.waveInOpen(out IntPtr hwi, id, ref fmt, done.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, Wave.CALLBACK_EVENT);
        if (res != 0) { SetStatus($"dźwięk: nie mogę otworzyć wejścia (błąd {res})"); return; }
        int hdrSize = Marshal.SizeOf<Wave.WAVEHDR>();
        int offRec = (int)Marshal.OffsetOf<Wave.WAVEHDR>(nameof(Wave.WAVEHDR.dwBytesRecorded));
        int offFlags = (int)Marshal.OffsetOf<Wave.WAVEHDR>(nameof(Wave.WAVEHDR.dwFlags));
        var hdr = new IntPtr[Buffers];
        var data = new IntPtr[Buffers];
        var samples = new short[BufSamples];
        var fft = new Analyzer(Rate);
        try
        {
            for (int i = 0; i < Buffers; i++)
            {
                data[i] = Marshal.AllocHGlobal(BufSamples * 2);
                hdr[i] = Marshal.AllocHGlobal(hdrSize);
                Marshal.StructureToPtr(new Wave.WAVEHDR { lpData = data[i], dwBufferLength = BufSamples * 2 }, hdr[i], false);
                Wave.waveInPrepareHeader(hwi, hdr[i], hdrSize);
                Wave.waveInAddBuffer(hwi, hdr[i], hdrSize);
            }
            if (Wave.waveInStart(hwi) != 0) { SetStatus("dźwięk: nie mogę zacząć nagrywania"); return; }
            SetStatus(null);
            int next = 0, idle = 0;
            while (Wanted)
            {
                bool sig = done.WaitOne(250);
                bool any = false;
                while ((Marshal.ReadInt32(hdr[next], offFlags) & Wave.WHDR_DONE) != 0)
                {
                    any = true;
                    int got = Marshal.ReadInt32(hdr[next], offRec) / 2;
                    if (got > 0)
                    {
                        Marshal.Copy(data[next], samples, 0, got);
                        fft.Add(samples, got);
                    }
                    Marshal.WriteInt32(hdr[next], offFlags, Marshal.ReadInt32(hdr[next], offFlags) & ~Wave.WHDR_DONE);
                    Marshal.WriteInt32(hdr[next], offRec, 0);
                    Wave.waveInAddBuffer(hwi, hdr[next], hdrSize);
                    next = (next + 1) % Buffers;
                }
                idle = any ? 0 : idle + (sig ? 0 : 250);
                if (idle >= 3000) { SetStatus("dźwięk: wejście nie daje danych"); return; }
            }
        }
        finally
        {
            Wave.waveInReset(hwi);
            for (int i = 0; i < Buffers; i++)
            {
                if (hdr[i] != IntPtr.Zero) { Wave.waveInUnprepareHeader(hwi, hdr[i], hdrSize); Marshal.FreeHGlobal(hdr[i]); }
                if (data[i] != IntPtr.Zero) Marshal.FreeHGlobal(data[i]);
            }
            Wave.waveInClose(hwi);
            if (!Wanted) SetStatus("dźwięk: wyłączony");
        }
    }

    // ---- the waterfalls as codes (the palette's index, 0-255) for a panel that draws them itself (13.12, user: "wodospad
    // audio przycina, mógłby chodzić płynnie"): a picture of the whole waterfall over Wi-Fi 8 times a second was more than
    // the link carries; the panel scrolls it and gets one row of codes a line (DeviceSession.SendAprsWaterfall). The last
    // BigH / MiniH rows of each kept, a ring: row n (counted from 1) at n % height. ----
    private static readonly byte[] _codesBig = new byte[BigW * BigH], _codesMini = new byte[MiniW * MiniH];
    private static long _rows;

    /// <summary>Rows made so far.</summary>
    public static long RowCount { get { lock (Lock) return _rows; } }

    /// <summary>Called on the capture thread after every row (DeviceSession: the row to the panel at once, not at its next frame).</summary>
    public static volatile Action? LineHook;

    /// <summary>The palette, code -> RGB.</summary>
    public static int Rgb(int code) => Palette[code & 255];

    /// <summary>Row n of a waterfall as codes (a copy); null when it is not kept (any more).</summary>
    public static byte[]? Row(bool big, long n)
    {
        lock (Lock)
        {
            int w = big ? BigW : MiniW, h = big ? BigH : MiniH;
            if (n < 1 || n > _rows || n <= _rows - h) return null;
            var r = new byte[w];
            Buffer.BlockCopy(big ? _codesBig : _codesMini, (int)(n % h) * w, r, 0, w);
            return r;
        }
    }

    /// <summary>A whole waterfall as codes, the newest row on top (h rows of w; none yet: 0 = black), and the rows made by then.</summary>
    public static byte[] Image(bool big, out long upTo)
    {
        lock (Lock)
        {
            int w = big ? BigW : MiniW, h = big ? BigH : MiniH;
            var src = big ? _codesBig : _codesMini;
            var img = new byte[w * h];
            for (int r = 0; r < h && _rows - r >= 1; r++)
                Buffer.BlockCopy(src, (int)((_rows - r) % h) * w, img, r * w, w);
            upTo = _rows;
            return img;
        }
    }

    /// <summary>A line of the spectrum (palette indices, one a bin from 0 Hz): into both pictures and both code rings.</summary>
    private static void AddLine(byte[] line, double binHz)
    {
        var big = Codes(line, binHz, BigW);
        var mini = Codes(line, binHz, MiniW);
        lock (Lock)
        {
            _big ??= NewPicture(BigW, BigH);
            _mini ??= NewPicture(MiniW, MiniH);
            _bigHead = (_bigHead - 1 + BigH) % BigH;
            _miniHead = (_miniHead - 1 + MiniH) % MiniH;
            WriteRow(_big, _bigHead, big);
            WriteRow(_mini, _miniHead, mini);
            _rows++;
            Buffer.BlockCopy(big, 0, _codesBig, (int)(_rows % BigH) * BigW, BigW);
            Buffer.BlockCopy(mini, 0, _codesMini, (int)(_rows % MiniH) * MiniW, MiniW);
        }
        Interlocked.Increment(ref _lines);
        LineHook?.Invoke();
    }

    /// <summary>A line w pixels wide: under each pixel the brightest bin (more bins than pixels on the small one).</summary>
    private static byte[] Codes(byte[] line, double binHz, int w)
    {
        var codes = new byte[w];
        double hzPerPx = (double)MaxHz / w;
        for (int x = 0; x < w; x++)
        {
            int b0 = (int)(x * hzPerPx / binHz), b1 = Math.Max(b0, (int)((x + 1) * hzPerPx / binHz) - 1);
            int v = 0;
            for (int b = b0; b <= b1 && b < line.Length; b++) v = Math.Max(v, line[b]);
            codes[x] = (byte)v;
        }
        return codes;
    }

    private static Bitmap NewPicture(int w, int h)
    {
        var b = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(b);
        g.Clear(Color.Black);
        return b;
    }

    private static void WriteRow(Bitmap bmp, int row, byte[] codes)
    {
        int w = bmp.Width;
        var px = new int[w];
        for (int x = 0; x < w; x++) px[x] = Palette[codes[x]] | unchecked((int)0xFF000000);
        var d = bmp.LockBits(new Rectangle(0, row, w, 1), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try { Marshal.Copy(px, 0, d.Scan0, w); }
        finally { bmp.UnlockBits(d); }
    }

    /// <summary>UZ7HO's "raduga": black, blue, cyan, green, yellow, red, 51 steps each (Audio PTT's Palette).</summary>
    private static int[] Raduga()
    {
        var p = new int[256];
        for (int idx = 0; idx < 256; idx++)
        {
            int seg = Math.Min(idx / 51, 4), i = Math.Min(255, (idx - seg * 51) * 5);
            (int r, int g, int b) = seg switch
            {
                0 => (0, 0, i),
                1 => (0, i, 255),
                2 => (0, 255, 255 - i),
                3 => (i, 255, 0),
                _ => (255, 255 - i, 0),
            };
            p[idx] = (r << 16) | (g << 8) | b;
        }
        return p;
    }

    /// <summary>Audio PTT's SpectrumAnalyzer: a Hann FFT of the last 2048 samples every rate/16 samples.</summary>
    private sealed class Analyzer
    {
        private readonly int _n, _hop;
        private readonly int[] _rev;
        private readonly float[] _cos, _sin, _win, _ring, _re, _im;
        private readonly double _scale, _binHz;
        private int _pos, _since, _filled;

        public Analyzer(int rate)
        {
            int n = 256;
            while (n < rate / 5.86 * 0.75) n <<= 1;
            _n = n;
            _binHz = (double)rate / n;
            int bits = 0;
            while ((1 << bits) < n) bits++;
            _rev = new int[n];
            for (int i = 0; i < n; i++)
            {
                int r = 0;
                for (int b = 0; b < bits; b++) if ((i & (1 << b)) != 0) r |= 1 << (bits - 1 - b);
                _rev[i] = r;
            }
            _cos = new float[n / 2]; _sin = new float[n / 2];
            for (int i = 0; i < n / 2; i++) { _cos[i] = (float)Math.Cos(-2 * Math.PI * i / n); _sin[i] = (float)Math.Sin(-2 * Math.PI * i / n); }
            _win = new float[n];
            double sum = 0;
            for (int i = 0; i < n; i++) { _win[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1))); sum += _win[i]; }
            _ring = new float[n]; _re = new float[n]; _im = new float[n];
            _hop = Hop;
            _scale = 3.78e-4 / (sum / 2) * Math.Pow(10, GainDb / 20.0);
        }

        public void Add(short[] s, int count)
        {
            for (int i = 0; i < count; i++)
            {
                _ring[_pos] = s[i];
                _pos = (_pos + 1) % _n;
                if (_filled < _n) _filled++;
                if (++_since >= _hop && _filled == _n) { _since = 0; Emit(); }
            }
        }

        private void Emit()
        {
            int n = _n;
            float mean = 0;
            for (int i = 0; i < n; i++) mean += _ring[i];
            mean /= n;
            for (int i = 0; i < n; i++) { _re[i] = (_ring[(_pos + i) % n] - mean) * _win[i]; _im[i] = 0; }
            for (int i = 0; i < n; i++)
            {
                int j = _rev[i];
                if (j > i) { (_re[i], _re[j]) = (_re[j], _re[i]); (_im[i], _im[j]) = (_im[j], _im[i]); }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                int half = len >> 1, step = n / len;
                for (int start = 0; start < n; start += len)
                    for (int k = 0, w = 0; k < half; k++, w += step)
                    {
                        int a = start + k, b = a + half;
                        float wr = _cos[w], wi = _sin[w];
                        float xr = _re[b] * wr - _im[b] * wi, xi = _re[b] * wi + _im[b] * wr;
                        _re[b] = _re[a] - xr; _im[b] = _im[a] - xi;
                        _re[a] += xr; _im[a] += xi;
                    }
            }
            int bins = Math.Min(n / 2, (int)(MaxHz / _binHz) + 2);
            var line = new byte[bins];
            for (int i = 0; i < bins; i++)
            {
                double mag = Math.Sqrt(_re[i] * _re[i] + _im[i] * _im[i]) * _scale;
                mag = Math.Clamp(mag, 0.00001, 1.0);
                double v = 22 * Math.Log2(mag) + 255;
                line[i] = (byte)Math.Clamp((int)(v + 0.5), 0, 255);
            }
            AddLine(line, _binHz);
        }
    }

    private static class Wave
    {
        public const int CALLBACK_EVENT = 0x00050000, WHDR_DONE = 1;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WAVEINCAPS
        {
            public ushort wMid, wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname;
            public uint dwFormats;
            public ushort wChannels, wReserved1;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WAVEFORMATEX
        {
            public ushort wFormatTag, nChannels;
            public uint nSamplesPerSec, nAvgBytesPerSec;
            public ushort nBlockAlign, wBitsPerSample, cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WAVEHDR
        {
            public IntPtr lpData;
            public uint dwBufferLength, dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags, dwLoops;
            public IntPtr lpNext, reserved;
        }

        [DllImport("winmm.dll")] public static extern int waveInGetNumDevs();
        [DllImport("winmm.dll", CharSet = CharSet.Unicode, EntryPoint = "waveInGetDevCapsW")] public static extern int waveInGetDevCaps(nint id, ref WAVEINCAPS caps, int size);
        [DllImport("winmm.dll")] public static extern int waveInOpen(out IntPtr hwi, nint id, ref WAVEFORMATEX fmt, IntPtr cb, IntPtr inst, int flags);
        [DllImport("winmm.dll")] public static extern int waveInPrepareHeader(IntPtr hwi, IntPtr hdr, int size);
        [DllImport("winmm.dll")] public static extern int waveInUnprepareHeader(IntPtr hwi, IntPtr hdr, int size);
        [DllImport("winmm.dll")] public static extern int waveInAddBuffer(IntPtr hwi, IntPtr hdr, int size);
        [DllImport("winmm.dll")] public static extern int waveInStart(IntPtr hwi);
        [DllImport("winmm.dll")] public static extern int waveInReset(IntPtr hwi);
        [DllImport("winmm.dll")] public static extern int waveInClose(IntPtr hwi);
    }
}

/// <summary>
/// What the running Direwolf uses (13.12.2026): its direwolf.conf beside its exe (else the first under APRSBox's
/// folder) - the audio input (ADEVICE's first word) and the PTT (PTT COMn DTR / RTS / -DTR ...). Read again a minute on.
/// </summary>
internal static class DirewolfConf
{
    private static string? _input, _port;
    private static string[] _lines = Array.Empty<string>();
    private static long _readAt = long.MinValue / 2;
    private static readonly object Lock = new();

    public static string? InputDevice() { Read(); return _input; }
    public static string? PttPort() { Read(); return _port; }
    /// <summary>PTT lines, "DTR" / "RTS", a leading '-' when inverted.</summary>
    public static string[] PttLines() { Read(); return _lines; }

    private static void Read()
    {
        lock (Lock)
        {
            long now = Environment.TickCount64;
            if (now - _readAt < 60_000) return;
            _readAt = now;
            string? path = null;
            try
            {
                foreach (var p in Process.GetProcessesByName("direwolf"))
                    using (p)
                    {
                        string? exe = p.MainModule?.FileName;
                        if (exe is not null && File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "direwolf.conf")))
                            path = Path.Combine(Path.GetDirectoryName(exe)!, "direwolf.conf");
                    }
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            if (path is null && AprsData.Folder is { } f && Directory.Exists(f))
                path = Directory.EnumerateFiles(f, "direwolf.conf", SearchOption.AllDirectories).FirstOrDefault();
            if (path is null) return;
            try
            {
                foreach (var raw in File.ReadAllLines(path))
                {
                    var t = raw.Trim();
                    if (t.Length == 0 || t[0] == '#') continue;
                    var w = t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (w[0].Equals("ADEVICE", StringComparison.OrdinalIgnoreCase) && w.Length > 1) _input = w[1];
                    else if (w[0].Equals("PTT", StringComparison.OrdinalIgnoreCase) && w.Length > 1 && w[1].StartsWith("COM", StringComparison.OrdinalIgnoreCase))
                    {
                        _port = w[1].ToUpperInvariant();
                        _lines = w.Skip(2).Select(x => x.ToUpperInvariant()).Where(x => x.TrimStart('-') is "DTR" or "RTS").ToArray();
                        if (_lines.Length == 0) _lines = new[] { "RTS" };   // Direwolf's default line
                    }
                }
            }
            catch (IOException) { }
        }
    }
}
