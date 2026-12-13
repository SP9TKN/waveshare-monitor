using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace CydMonitor;

/// <summary>
/// The APRS screen's lamps (13.12.2026): is Direwolf transmitting? As the station's Audio PTT does it - the PTT port
/// (direwolf.conf, e.g. COM4 DTR) belongs to Direwolf and is never opened here: Direwolf's own handle of it is found
/// once (the system's handle list, its file handles that are the port's device), then every 50 ms duplicated, asked
/// for DTR / RTS (IOCTL_SERIAL_GET_DTRRTS, read-only) and closed again. Nothing is ever written to the port.
/// A probe of a foreign handle can hang (a synchronous pipe with a read pending): while searching each one gets
/// 200 ms on a worker, a hung one is skipped from then on.
/// Only while the APRS screen is shown.
/// </summary>
internal static class AprsPtt
{
    public enum State { Unknown, Rx, Tx }

    private static Thread? _thread;
    private static long _wantAt = long.MinValue / 2;
    private static readonly HashSet<(int Pid, long Handle)> Hung = new();
    private static int _version;

    public static State Now { get; private set; } = State.Unknown;
    /// <summary>Why it is Unknown, or what is watched ("direwolf, COM4 DTR").</summary>
    public static string Info { get; private set; } = "";
    public static int Version => Volatile.Read(ref _version);

    public static void Want()
    {
        Volatile.Write(ref _wantAt, Environment.TickCount64);
        if (_thread is not null) return;
        lock (Hung)
        {
            if (_thread is not null) return;
            _thread = new Thread(Run) { IsBackground = true, Name = "aprs-ptt", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }
    }

    private static bool Wanted => Environment.TickCount64 - Volatile.Read(ref _wantAt) < 10_000;

    private static void Set(State s, string info)
    {
        if (s == Now && info == Info) return;
        Now = s; Info = info;
        Interlocked.Increment(ref _version);
    }

    private sealed class Tracked : IDisposable
    {
        public int Pid;
        public long Handle;
        public IntPtr Process;
        public string Device = "";
        public void Dispose() { if (Process != IntPtr.Zero) Native.CloseHandle(Process); Process = IntPtr.Zero; }
    }

    private static void Run()
    {
        Tracked? t = null;
        while (true)
        {
            try
            {
                if (!Wanted)
                {
                    t?.Dispose(); t = null;
                    if (Now != State.Unknown) Set(State.Unknown, "");
                    Thread.Sleep(500);
                    continue;
                }
                string? port = DirewolfConf.PttPort();
                if (port is null) { Set(State.Unknown, "PTT: brak w direwolf.conf"); Thread.Sleep(5000); continue; }
                string[] lines = DirewolfConf.PttLines();
                if (t is null)
                {
                    t = Find(port, out string why);
                    if (t is null) { Set(State.Unknown, why); Thread.Sleep(3000); continue; }
                }
                if (!Query(t, out uint bits)) { t.Dispose(); t = null; continue; }
                bool dtr = (bits & 1) != 0, rts = (bits & 2) != 0, tx = false;
                foreach (var l in lines)
                {
                    bool inv = l.StartsWith('-'), on = l.TrimStart('-') == "DTR" ? dtr : rts;
                    tx |= inv ? !on : on;
                }
                Set(tx ? State.Tx : State.Rx, $"direwolf, {port} {string.Join(' ', lines)}");
                Thread.Sleep(50);
            }
            catch (Exception e)
            {
                t?.Dispose(); t = null;
                Set(State.Unknown, "PTT: " + e.Message);
                Thread.Sleep(3000);
            }
        }
    }

    /// <summary>Direwolf's handle of the port's device (\Device\SerialN behind COMn).</summary>
    private static Tracked? Find(string port, out string why)
    {
        var sb = new StringBuilder(1024);
        if (Native.QueryDosDevice(port, sb, sb.Capacity) == 0) { why = $"PTT: {port} nie istnieje"; return null; }
        string device = sb.ToString();
        var procs = Process.GetProcessesByName("direwolf");
        if (procs.Length == 0) { why = "PTT: Direwolf nie działa"; return null; }
        var pids = procs.Select(p => { using (p) return p.Id; }).ToHashSet();
        var handles = Native.FileHandles(pids);
        if (handles is null) { why = "PTT: nie mogę odczytać uchwytów"; return null; }
        foreach (int pid in pids)
        {
            IntPtr proc = Native.OpenProcess(Native.PROCESS_DUP_HANDLE | Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (proc == IntPtr.Zero)
            {
                why = Marshal.GetLastWin32Error() == 5 ? "PTT: Direwolf działa jako administrator" : "PTT: brak dostępu do Direwolfa";
                return null;
            }
            bool keep = false;
            try
            {
                foreach (var h in handles.Where(h => h.Pid == pid))
                {
                    lock (Hung) if (Hung.Contains((pid, h.Handle))) continue;
                    var probe = Task.Run(() => Inspect(proc, h.Handle));
                    if (!probe.Wait(200))
                    {
                        lock (Hung) Hung.Add((pid, h.Handle));   // its worker stays stuck till the handle's I/O ends
                        continue;
                    }
                    if (string.Equals(probe.Result, device, StringComparison.OrdinalIgnoreCase))
                    {
                        keep = true;
                        why = "";
                        return new Tracked { Pid = pid, Handle = h.Handle, Process = proc, Device = device };
                    }
                }
            }
            finally { if (!keep) Native.CloseHandle(proc); }
        }
        why = $"PTT: Direwolf nie trzyma {port}";
        return null;
    }

    /// <summary>The device behind a foreign handle when it is a character device (serial ports are), else "".</summary>
    private static string Inspect(IntPtr proc, long handle)
    {
        if (!Native.DuplicateHandle(proc, new IntPtr(handle), Native.GetCurrentProcess(), out IntPtr dup, 0, false, Native.DUPLICATE_SAME_ACCESS))
            return "";
        try { return Native.GetFileType(dup) == Native.FILE_TYPE_CHAR ? Native.ObjectName(dup) ?? "" : ""; }
        finally { Native.CloseHandle(dup); }
    }

    private static bool Query(Tracked t, out uint bits)
    {
        bits = 0;
        if (!Native.DuplicateHandle(t.Process, new IntPtr(t.Handle), Native.GetCurrentProcess(), out IntPtr dup, 0, false, Native.DUPLICATE_SAME_ACCESS))
            return false;
        try
        {
            if (!string.Equals(Native.ObjectName(dup), t.Device, StringComparison.OrdinalIgnoreCase)) return false;
            return Native.DeviceIoControl(dup, Native.IOCTL_SERIAL_GET_DTRRTS, IntPtr.Zero, 0, out bits, 4, out uint got, IntPtr.Zero) && got >= 4;
        }
        finally { Native.CloseHandle(dup); }
    }

    private static class Native
    {
        public const uint PROCESS_DUP_HANDLE = 0x0040, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, DUPLICATE_SAME_ACCESS = 2,
                          FILE_TYPE_CHAR = 2, IOCTL_SERIAL_GET_DTRRTS = 0x001B0078;
        private const int SystemExtendedHandleInformation = 64, ObjectNameInformation = 1;
        private const uint STATUS_INFO_LENGTH_MISMATCH = 0xC0000004;
        private static int _fileType = -1;

        [DllImport("ntdll.dll")] private static extern uint NtQuerySystemInformation(int cls, IntPtr buf, int len, out int ret);
        [DllImport("ntdll.dll")] private static extern uint NtQueryObject(IntPtr h, int cls, IntPtr buf, int len, out int ret);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DuplicateHandle(IntPtr srcProc, IntPtr src, IntPtr dstProc, out IntPtr dst, uint access, bool inherit, uint options);
        [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] public static extern uint GetFileType(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DeviceIoControl(IntPtr dev, uint code, IntPtr inBuf, uint inSize, out uint outBuf, uint outSize, out uint ret, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] public static extern uint QueryDosDevice(string name, StringBuilder target, int max);

        public static string? ObjectName(IntPtr h)
        {
            const int size = 2048;
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                if (NtQueryObject(h, ObjectNameInformation, buf, size, out _) != 0) return null;
                int len = Marshal.ReadInt16(buf);
                IntPtr str = Marshal.ReadIntPtr(buf, IntPtr.Size);
                return len <= 0 || str == IntPtr.Zero ? "" : Marshal.PtrToStringUni(str, len / 2);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        /// <summary>The File handles of these processes (SystemExtendedHandleInformation, x64 entries of 40 bytes).</summary>
        public static List<(int Pid, long Handle)>? FileHandles(HashSet<int> pids)
        {
            IntPtr buf = Snapshot(out long count);
            if (buf == IntPtr.Zero) return null;
            try
            {
                IntPtr first = IntPtr.Add(buf, 2 * IntPtr.Size);
                if (_fileType < 0) _fileType = FileTypeIndex();
                if (_fileType < 0) return null;
                var list = new List<(int, long)>();
                for (long i = 0; i < count; i++)
                {
                    IntPtr p = new(first.ToInt64() + i * 40);
                    int pid = (int)Marshal.ReadIntPtr(p, 8).ToInt64();
                    if (!pids.Contains(pid) || (ushort)Marshal.ReadInt16(p, 30) != _fileType) continue;
                    list.Add((pid, Marshal.ReadIntPtr(p, 16).ToInt64()));
                }
                return list;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        private static IntPtr Snapshot(out long count)
        {
            count = 0;
            int size = 4 << 20;
            IntPtr buf = Marshal.AllocHGlobal(size);
            for (int attempt = 0; ; attempt++)
            {
                uint st = NtQuerySystemInformation(SystemExtendedHandleInformation, buf, size, out int ret);
                if (st == 0) break;
                if (st != STATUS_INFO_LENGTH_MISMATCH || attempt > 8) { Marshal.FreeHGlobal(buf); return IntPtr.Zero; }
                size = Math.Max(size * 2, ret + (1 << 20));
                buf = Marshal.ReAllocHGlobal(buf, new IntPtr(size));
            }
            count = Marshal.ReadIntPtr(buf).ToInt64();
            return buf;
        }

        /// <summary>The object type number of "File" (not fixed across Windows versions): from a file this process opens.</summary>
        private static int FileTypeIndex()
        {
            int self = Environment.ProcessId;
            try
            {
                using var fs = new FileStream(Environment.ProcessPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long own = fs.SafeFileHandle.DangerousGetHandle().ToInt64();
                IntPtr buf = Snapshot(out long n);
                if (buf == IntPtr.Zero) return -1;
                try
                {
                    IntPtr start = IntPtr.Add(buf, 2 * IntPtr.Size);
                    for (long i = 0; i < n; i++)
                    {
                        IntPtr p = new(start.ToInt64() + i * 40);
                        if (Marshal.ReadIntPtr(p, 8).ToInt64() == self && Marshal.ReadIntPtr(p, 16).ToInt64() == own)
                            return (ushort)Marshal.ReadInt16(p, 30);
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            catch (IOException) { }
            return -1;
        }
    }
}
