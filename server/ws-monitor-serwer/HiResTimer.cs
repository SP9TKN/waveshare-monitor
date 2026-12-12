using System.Runtime.InteropServices;

namespace CydMonitor;

/// <summary>
/// Sleeps a fraction of a millisecond without spinning: a high-resolution waitable timer (Windows 10
/// 1803 and later). Thread.Sleep only goes in whole timer ticks (1 ms here, with timeBeginPeriod), so
/// the frame loop and the datagram pump spun through the rest of each wait to hit their times - most
/// of the processor time the server took (6.12, measured: a third of the frame loop's time and a
/// third of a core in the pump). One per thread: a timer has one waiter.
/// </summary>
internal sealed class HiResTimer : IDisposable
{
    private const uint CreateWaitableTimerHighResolution = 0x2;
    private const uint TimerAllAccess = 0x1F0003;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint access);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period, IntPtr completion, IntPtr arg, bool resume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private IntPtr _h;

    public HiResTimer()
    {
        // Older Windows has no such timer: then every Sleep says so and the caller waits its old way.
        try { _h = CreateWaitableTimerExW(IntPtr.Zero, null, CreateWaitableTimerHighResolution, TimerAllAccess); }
        catch (EntryPointNotFoundException) { _h = IntPtr.Zero; }
    }

    /// <summary>Sleeps about <paramref name="us"/> microseconds. False, without sleeping, when there is no timer.</summary>
    public bool Sleep(long us)
    {
        if (_h == IntPtr.Zero) return false;
        if (us <= 0) return true;
        long due = -us * 10;   // relative, in 100 ns units
        if (!SetWaitableTimer(_h, ref due, 0, IntPtr.Zero, IntPtr.Zero, false)) return false;
        WaitForSingleObject(_h, (uint)(us / 1000) + 100);
        return true;
    }

    public void Dispose()
    {
        if (_h == IntPtr.Zero) return;
        CloseHandle(_h);
        _h = IntPtr.Zero;
    }
}
