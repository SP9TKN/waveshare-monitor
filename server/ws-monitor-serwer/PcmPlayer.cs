using System.Runtime.InteropServices;

namespace CydMonitor;

/// <summary>
/// 16-bit mono PCM to the sound output Oxide plays on (winmm waveOut), for the I/Q buffer's sound
/// on the panel's buffer page (27.11): the scanner's server streams it only to a listener and
/// mutes Oxide's own playback meanwhile, so the listener has to play it. Blocks of 50 ms, the
/// first four gathered before playing starts; when the device falls behind, blocks are dropped
/// rather than queued up as delay.
/// </summary>
internal sealed class PcmPlayer : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag, nChannels;
        public uint nSamplesPerSec, nAvgBytesPerSec;
        public ushort nBlockAlign, wBitsPerSample, cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr lpData;
        public uint dwBufferLength, dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags, dwLoops;
        public IntPtr lpNext, reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WaveOutCaps
    {
        public ushort wMid, wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname;
        public uint dwFormats;
        public ushort wChannels, wReserved1;
        public uint dwSupport;
    }

    [DllImport("winmm.dll")] private static extern int waveOutGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern int waveOutGetDevCaps(IntPtr id, ref WaveOutCaps caps, int size);
    [DllImport("winmm.dll")] private static extern int waveOutOpen(out IntPtr h, int device, ref WaveFormatEx format, IntPtr callback, IntPtr instance, int flags);

    /// <summary>
    /// The output whose name is `name` (winmm cuts names to 31 characters), or -1. Never the default
    /// device by itself: this PC has sound cards in its radios' transmit paths (27.11: "YAESU 290R2
    /// SPK" next to the speakers), and nothing may play there by accident.
    /// </summary>
    public static int FindDevice(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return -1;
        int n = waveOutGetNumDevs();
        for (int i = 0; i < n; i++)
        {
            var c = new WaveOutCaps();
            if (waveOutGetDevCaps((IntPtr)i, ref c, Marshal.SizeOf<WaveOutCaps>()) != 0 || string.IsNullOrEmpty(c.szPname)) continue;
            if (name.StartsWith(c.szPname, StringComparison.OrdinalIgnoreCase) || c.szPname.StartsWith(name, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }
    [DllImport("winmm.dll")] private static extern int waveOutPrepareHeader(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] private static extern int waveOutUnprepareHeader(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] private static extern int waveOutWrite(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] private static extern int waveOutPause(IntPtr h);
    [DllImport("winmm.dll")] private static extern int waveOutRestart(IntPtr h);
    [DllImport("winmm.dll")] private static extern int waveOutReset(IntPtr h);
    [DllImport("winmm.dll")] private static extern int waveOutClose(IntPtr h);

    private const int Blocks = 16, Prebuffer = 4;
    private const uint WhdrDone = 1;
    private static readonly int HdrSize = Marshal.SizeOf<WaveHdr>();
    private readonly int _blockBytes;
    private readonly IntPtr _h;
    private readonly IntPtr[] _hdr = new IntPtr[Blocks];
    private readonly IntPtr[] _data = new IntPtr[Blocks];
    private readonly bool[] _queued = new bool[Blocks];
    private readonly byte[] _acc;
    private int _accN, _next, _written;
    private bool _started, _disposed;

    /// <param name="device">A waveOut device number from <see cref="FindDevice"/>.</param>
    public PcmPlayer(int rate, int device)
    {
        if (device < 0) throw new IOException("brak karty dzwiekowej do odtwarzania");
        _blockBytes = rate / 20 * 2;   // 50 ms
        _acc = new byte[_blockBytes];
        var f = new WaveFormatEx
        {
            wFormatTag = 1, nChannels = 1, nSamplesPerSec = (uint)rate, wBitsPerSample = 16,
            nBlockAlign = 2, nAvgBytesPerSec = (uint)rate * 2,
        };
        if (waveOutOpen(out _h, device, ref f, IntPtr.Zero, IntPtr.Zero, 0) != 0)
            throw new IOException("nie moge otworzyc wyjscia dzwieku (waveOutOpen)");
        waveOutPause(_h);
        for (int i = 0; i < Blocks; i++)
        {
            _data[i] = Marshal.AllocHGlobal(_blockBytes);
            _hdr[i] = Marshal.AllocHGlobal(HdrSize);
            Marshal.StructureToPtr(new WaveHdr { lpData = _data[i], dwBufferLength = (uint)_blockBytes }, _hdr[i], false);
            waveOutPrepareHeader(_h, _hdr[i], HdrSize);
        }
    }

    public void Write(ReadOnlySpan<byte> pcm)
    {
        if (_disposed) return;
        while (pcm.Length > 0)
        {
            int n = Math.Min(pcm.Length, _blockBytes - _accN);
            pcm[..n].CopyTo(_acc.AsSpan(_accN));
            _accN += n;
            pcm = pcm[n..];
            if (_accN == _blockBytes)
            {
                Submit();
                _accN = 0;
            }
        }
    }

    private void Submit()
    {
        int i = _next;
        var hd = Marshal.PtrToStructure<WaveHdr>(_hdr[i]);
        if (_queued[i] && (hd.dwFlags & WhdrDone) == 0) return;   // the device is behind: this block goes
        Marshal.Copy(_acc, 0, _data[i], _blockBytes);
        hd.dwFlags &= ~WhdrDone;
        hd.dwBufferLength = (uint)_blockBytes;
        Marshal.StructureToPtr(hd, _hdr[i], false);
        waveOutWrite(_h, _hdr[i], HdrSize);
        _queued[i] = true;
        _next = (i + 1) % Blocks;
        if (!_started && ++_written >= Prebuffer)
        {
            _started = true;
            waveOutRestart(_h);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        waveOutReset(_h);
        for (int i = 0; i < Blocks; i++)
        {
            waveOutUnprepareHeader(_h, _hdr[i], HdrSize);
            Marshal.FreeHGlobal(_hdr[i]);
            Marshal.FreeHGlobal(_data[i]);
        }
        waveOutClose(_h);
    }
}
