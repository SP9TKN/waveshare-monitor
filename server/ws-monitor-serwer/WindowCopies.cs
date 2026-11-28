using System.Runtime.InteropServices;

namespace CydMonitor;

/// <summary>
/// Live copies of the main monitor's windows on the panel's own screen (27.11, the user's
/// request: "a lower resolution, the taskbar at the bottom and copies of the windows on the WS
/// screen"). The panel is a virtual monitor of low resolution (--virtual, 640x360) with the
/// Windows taskbar of its own; on it, one borderless window at the bottom of the z-order shows
/// DWM thumbnails - the live previews Windows itself uses for the taskbar - of the main monitor's
/// top windows, side by side. A thumbnail is the whole window as the program draws it, covered
/// on the main monitor or not. The windows stay where they are; a touch on a copy is sent to the
/// window on the main monitor (DeviceSession maps it through <see cref="Layout"/>).
/// </summary>
internal sealed class WindowCopies : IDisposable
{
    /// <summary>Each copy: the window's rectangle on the main monitor, and where its copy is on the panel's screen (both desktop pixels).</summary>
    public static volatile (IntPtr H, Native.RECT Main, Native.RECT Host)[] Layout = Array.Empty<(IntPtr, Native.RECT, Native.RECT)>();

    private const int MaxCopies = 4;
    private const double MaxMagnify = 2.0;

    private readonly Native.RECT _main;
    private readonly Native.RECT _panel;
    private readonly Thread _thread;
    private IntPtr _hwnd;
    private uint _threadId;
    private readonly Dictionary<IntPtr, IntPtr> _thumbs = new();
    private readonly System.Text.StringBuilder _cls = new(64);
    private static WndProcDelegate? _proc;   // kept alive for the window class

    public WindowCopies(Native.RECT mainMonitor, Native.RECT panelMonitor)
    {
        _main = mainMonitor;
        _panel = panelMonitor;
        _thread = new Thread(Run) { IsBackground = true, Name = "window-copies" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public void Dispose()
    {
        if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        Layout = Array.Empty<(IntPtr, Native.RECT, Native.RECT)>();
    }

    private void Run()
    {
        _threadId = GetCurrentThreadId();
        _proc = WndProc;
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
            hInstance = GetModuleHandle(null),
            hbrBackground = GetStockObject(BLACK_BRUSH),
            lpszClassName = "WsKopieOkien",
        };
        RegisterClassEx(ref wc);
        var work = WorkArea(_panel);
        _hwnd = CreateWindowEx(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, "WsKopieOkien", "WS kopie okien",
                               WS_POPUP | WS_VISIBLE, work.Left, work.Top, work.Width, work.Height,
                               IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
        {
            Console.WriteLine($"\n  [kopie] nie moge utworzyc okna (kod {Marshal.GetLastWin32Error()})");
            return;
        }
        SetWindowPos(_hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        SetTimer(_hwnd, (IntPtr)1, 200, IntPtr.Zero);
        Console.WriteLine($"\n  [kopie] okno kopii na ekranie panelu {work.Width}x{work.Height}");
        Refresh();
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
        foreach (var t in _thumbs.Values) DwmUnregisterThumbnail(t);
        _thumbs.Clear();
        DestroyWindow(_hwnd);
    }

    private IntPtr WndProc(IntPtr h, uint msg, IntPtr w, IntPtr l)
    {
        switch (msg)
        {
            case WM_TIMER:
                Refresh();
                return IntPtr.Zero;
            case WM_MOUSEACTIVATE:
                return (IntPtr)MA_NOACTIVATE;
        }
        return DefWindowProc(h, msg, w, l);
    }

    private static Native.RECT WorkArea(Native.RECT monitor)
    {
        var r = monitor;
        IntPtr hm = MonitorFromRect(ref r, MONITOR_DEFAULTTONEAREST);
        var mi = new Native.MONITORINFOEX { cbSize = Marshal.SizeOf<Native.MONITORINFOEX>(), szDevice = "" };
        return hm != IntPtr.Zero && Native.GetMonitorInfo(hm, ref mi) ? mi.rcWork : monitor;
    }

    private static readonly HashSet<string> ShellClasses = new(StringComparer.Ordinal)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW", "Windows.UI.Core.CoreWindow",
        "MultitaskingViewFrame", "XamlExplorerHostIslandWindow", "ForegroundStaging", "TaskListThumbnailWnd",
        "NotifyIconOverflowWindow", "#32768", "tooltips_class32", "TopLevelWindowForOverflowXamlIsland", "WsKopieOkien",
    };

    /// <summary>The main monitor's top windows worth a copy, most recently used first: (hwnd, frame, window rect).</summary>
    private List<(IntPtr H, Native.RECT Frame, Native.RECT Win)> MainWindows()
    {
        var list = new List<(IntPtr, Native.RECT, Native.RECT)>();
        Native.EnumWindows((h, _) =>
        {
            if (list.Count >= MaxCopies) return false;
            if (h == _hwnd || !Native.IsWindowVisible(h) || Native.IsIconic(h)) return true;
            if (Native.DwmGetWindowAttribute(h, Native.DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0) return true;
            if ((Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64() & Native.WS_EX_TOOLWINDOW) != 0) return true;
            if (Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero || Native.GetWindowTextLength(h) == 0) return true;
            _cls.Clear();
            Native.GetClassName(h, _cls, _cls.Capacity);
            if (ShellClasses.Contains(_cls.ToString())) return true;
            if (Native.DwmGetWindowAttribute(h, Native.DWMWA_EXTENDED_FRAME_BOUNDS, out Native.RECT f, Marshal.SizeOf<Native.RECT>()) != 0) return true;
            if (!Native.GetWindowRect(h, out var wr)) return true;
            // On the main monitor (its middle), and big enough to be a window someone works in.
            int cx = (f.Left + f.Right) / 2, cy = (f.Top + f.Bottom) / 2;
            if (cx < _main.Left || cx >= _main.Right || cy < _main.Top || cy >= _main.Bottom) return true;
            if (f.Width < 160 || f.Height < 100) return true;
            list.Add((h, f, wr));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private static Native.RECT Cell(int l, int t, int r, int b) => new() { Left = l, Top = t, Right = r, Bottom = b };

    /// <summary>The parts of the area (w x h) for the windows; of the layouts possible, the one showing the smallest copy largest.</summary>
    private static Native.RECT[] Cells(IReadOnlyList<(IntPtr H, Native.RECT Frame, Native.RECT Win)> wins, int w, int h)
    {
        int n = wins.Count, g = 2, hw = w / 2, hh = h / 2;
        var options = n switch
        {
            1 => new[] { new[] { Cell(0, 0, w, h) } },
            2 => new[]
            {
                new[] { Cell(0, 0, hw - g, h), Cell(hw + g, 0, w, h) },
                new[] { Cell(0, 0, w, hh - g), Cell(0, hh + g, w, h) },
            },
            3 => new[]
            {
                new[] { Cell(0, 0, hw - g, h), Cell(hw + g, 0, w, hh - g), Cell(hw + g, hh + g, w, h) },
                new[] { Cell(0, 0, w, hh - g), Cell(0, hh + g, hw - g, h), Cell(hw + g, hh + g, w, h) },
            },
            _ => new[]
            {
                new[] { Cell(0, 0, hw - g, hh - g), Cell(hw + g, 0, w, hh - g), Cell(0, hh + g, hw - g, h), Cell(hw + g, hh + g, w, h) },
            },
        };
        Native.RECT[] best = options[0];
        double bestScore = -1;
        foreach (var o in options)
        {
            double score = double.MaxValue;
            for (int i = 0; i < n; i++)
                score = Math.Min(score, Math.Min(o[i].Width / (double)wins[i].Frame.Width, o[i].Height / (double)wins[i].Frame.Height));
            if (score > bestScore) { bestScore = score; best = o; }
        }
        return best;
    }

    private static Native.RECT FitInto(Native.RECT src, Native.RECT cell)
    {
        double s = Math.Min(MaxMagnify, Math.Min(cell.Width / (double)src.Width, cell.Height / (double)src.Height));
        int w = Math.Max(1, (int)(src.Width * s)), h = Math.Max(1, (int)(src.Height * s));
        int x = cell.Left + (cell.Width - w) / 2, y = cell.Top + (cell.Height - h) / 2;
        return new Native.RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
    }

    private void Refresh()
    {
        var work = WorkArea(_panel);
        SetWindowPos(_hwnd, HWND_BOTTOM, work.Left, work.Top, work.Width, work.Height, SWP_NOACTIVATE);
        var wins = MainWindows();
        var layout = new (IntPtr, Native.RECT, Native.RECT)[wins.Count];
        var seen = new HashSet<IntPtr>();
        if (wins.Count > 0)
        {
            var cells = Cells(wins, work.Width, work.Height);
            for (int i = 0; i < wins.Count; i++)
            {
                var (h, f, wr) = wins[i];
                seen.Add(h);
                if (!_thumbs.TryGetValue(h, out var thumb))
                {
                    if (DwmRegisterThumbnail(_hwnd, h, out thumb) != 0) continue;
                    _thumbs[h] = thumb;
                }
                var dst = FitInto(f, cells[i]);
                var p = new DWM_THUMBNAIL_PROPERTIES
                {
                    dwFlags = DWM_TNP_RECTDESTINATION | DWM_TNP_RECTSOURCE | DWM_TNP_OPACITY | DWM_TNP_VISIBLE,
                    rcDestination = dst,
                    // The visible frame only: the window rectangle also holds the invisible resize borders.
                    rcSource = new Native.RECT { Left = f.Left - wr.Left, Top = f.Top - wr.Top, Right = f.Right - wr.Left, Bottom = f.Bottom - wr.Top },
                    opacity = 255,
                    fVisible = true,
                };
                DwmUpdateThumbnailProperties(thumb, ref p);
                layout[i] = (h, f, new Native.RECT { Left = work.Left + dst.Left, Top = work.Top + dst.Top, Right = work.Left + dst.Right, Bottom = work.Top + dst.Bottom });
            }
        }
        foreach (var gone in _thumbs.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            DwmUnregisterThumbnail(_thumbs[gone]);
            _thumbs.Remove(gone);
        }
        Layout = layout;
    }

    // ---------------------------------------------------------------- native

    private delegate IntPtr WndProcDelegate(IntPtr h, uint msg, IntPtr w, IntPtr l);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize, style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam, lParam;
        public uint time;
        public Native.POINT pt;
        public uint lPrivate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DWM_THUMBNAIL_PROPERTIES
    {
        public uint dwFlags;
        public Native.RECT rcDestination;
        public Native.RECT rcSource;
        public byte opacity;
        [MarshalAs(UnmanagedType.Bool)] public bool fVisible;
        [MarshalAs(UnmanagedType.Bool)] public bool fSourceClientAreaOnly;
    }

    private const uint DWM_TNP_RECTDESTINATION = 0x1, DWM_TNP_RECTSOURCE = 0x2, DWM_TNP_OPACITY = 0x4, DWM_TNP_VISIBLE = 0x8;
    private const uint WS_POPUP = 0x80000000, WS_VISIBLE = 0x10000000;
    private const uint WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    private const uint WM_TIMER = 0x0113, WM_MOUSEACTIVATE = 0x0021, WM_QUIT = 0x0012;
    private const int MA_NOACTIVATE = 3, BLACK_BRUSH = 4;
    private static readonly IntPtr HWND_BOTTOM = new(1);
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [DllImport("dwmapi.dll")] private static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);
    [DllImport("dwmapi.dll")] private static extern int DwmUnregisterThumbnail(IntPtr thumb);
    [DllImport("dwmapi.dll")] private static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref DWM_THUMBNAIL_PROPERTIES props);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h,
                                                IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG m, IntPtr h, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG m);
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr h, IntPtr id, uint ms, IntPtr proc);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint tid, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref Native.RECT r, uint flags);
    [DllImport("gdi32.dll")] private static extern IntPtr GetStockObject(int i);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
