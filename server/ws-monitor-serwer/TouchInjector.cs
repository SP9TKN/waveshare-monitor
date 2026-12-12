using System.Runtime.InteropServices;

namespace CydMonitor;

/// <summary>
/// Puts the panel's fingers into Windows as real touch input (InjectTouchInput), so the mirror
/// is operated the way a touch monitor is: tap = click, press and hold = right click, drag,
/// and - when the panel sends several fingers - Windows' own multi-touch gestures.
///
/// The panel sends the complete set of contacts every time (MSG_TOUCHES); this class turns the
/// difference between two sets into DOWN / UPDATE / UP for each contact, all of them in one
/// injected frame, which is how InjectTouchInput wants concurrent contacts. Two safety nets:
/// a contact held still is refreshed every <see cref="RefreshMs"/> (Windows expects a held
/// contact to keep reporting), and contacts the panel has not mentioned for
/// <see cref="StaleMs"/> are cancelled - the panel's link died mid-touch, or its release was
/// lost on the way.
///
/// Windows creates the touch device on the first InitializeTouchInjection and plays its
/// "device connected" sound then, which is why that happens on the first touch rather than at
/// start-up or per session (the CYD server once did it per session, and the sounds were the
/// reason that version was dropped). Without touch injection (it can be refused) the first
/// contact drives the mouse instead.
/// </summary>
internal static class TouchInjector
{
    private const int  RefreshMs = 100;
    private const long StaleMs   = 1000;

    private static readonly object Lock = new();
    private static bool _initTried, _touchOk;
    private static readonly bool[] _on = new bool[Proto.TouchMax];
    private static readonly int[]  _x  = new int[Proto.TouchMax];
    private static readonly int[]  _y  = new int[Proto.TouchMax];
    private static long _lastInject, _lastSet;
    private static int  _failures;
    private static int  _mouseId = -1;   // the contact driving the mouse in fallback mode
    private static bool _mouseMode;      // the panel asked for the mouse instead of touch
    private static Thread? _refresher;

    /// <summary>
    /// The panel's "symulator myszki" setting: the glass is a touchpad (see <see cref="Pad"/>),
    /// for programs that ignore touch. Whatever is down is cancelled first, so no contact or
    /// button is left hanging across the switch.
    /// </summary>
    public static void SetMouseMode(bool on)
    {
        lock (Lock)
        {
            if (on == _mouseMode) return;
            for (int id = 0; id < Proto.TouchMax; id++)
            {
                if (!_on[id]) continue;
                var lift = new List<Native.POINTER_TOUCH_INFO> { Make(id, _x[id], _y[id], Lift(cancel: true)) };
                Inject(lift);
                _on[id] = false;
            }
            if (_padDragging) SendMouseAt(_padCx, _padCy, Native.MOUSEEVENTF_LEFTUP);
            _padDragging = false;
            _padId = -1;
            _padPendingClickAt = 0;
            _mouseMode = on;
            _mouseId = -1;
            Console.WriteLine(on
                ? "\n  [dotyk] tryb: gladzik (palec przesuwa kursor, stukniecie = klik, dwa palce = prawy klik)"
                : "\n  [dotyk] tryb: dotyk Windows");
        }
    }

    /// <summary>True while the panel asked for the touchpad instead of Windows touch.</summary>
    public static bool MouseMode
    {
        get { lock (Lock) return _mouseMode; }
    }

    // ---------------------------------------------------------------- touchpad
    // As on a laptop: a finger moving moves the pointer by as much as the finger moves on the
    // panel (a quick stroke up to twice that), a tap clicks where the pointer is, a tap followed at
    // once by a finger that moves drags with the left button held, two taps are a double click,
    // and a two-finger tap (DeviceSession.HandleView) is a right click. A tap's click waits
    // TapWindowMs for a second touch, as a laptop touchpad's does: sent at once, a tap-and-drag
    // reaches Windows as click + press, which is a double click (a title bar maximises the window
    // instead of moving it). The pointer stays inside what the panel shows.

    /// <summary>
    /// Set by the session: for a desktop point, the part of the desktop the panel shows around it
    /// (the whole view, or the window copy it is in) and desktop pixels per panel pixel. Null:
    /// the whole virtual screen at 1.
    /// </summary>
    public static Func<double, double, (Native.RECT View, double Scale)>? PadView;
    private static Native.RECT _padView;    // where this touch's pointer stays (set at DOWN)
    private static double _padScale = 1;

    private const long   TapMaxMs    = 250;   // DOWN to UP as seen here (the panel sends a quick tap as DOWN + UP 40 ms later)
    private const long   TapWindowMs = 300;   // for the second touch of a double tap or a tap-and-drag
    private const double TapSlopPx   = 8;     // panel pixels a tap may wander
    private const double DragSlopPx  = 3;     // panel pixels that turn an armed touch into a drag

    private static int    _padId = -1;          // the contact driving the pointer
    private static double _padFx, _padFy;       // that finger, desktop pixels, as last reported
    private static double _padCx, _padCy;       // the pointer, desktop pixels with their fractions
    private static double _padTravel;           // finger travel since DOWN, panel pixels
    private static long   _padDownTick;
    // Finger speed for the acceleration, panel px/s, measured over windows of at least 60 ms:
    // the panel's reports arrive in bursts over WiFi, so their arrival times say little.
    private static long   _padWinTick;
    private static double _padWinDist, _padSpeed;
    private static bool   _padArmed;            // this touch began while a tap's click was held back
    private static bool   _padDragging;         // the left button is held for a drag
    private static long   _padPendingClickAt;   // when a held-back tap click is due; 0 = none
    private static Timer? _padTimer;

    private static (Native.RECT View, double Scale) View(double x, double y)
    {
        if (PadView is { } f)
        {
            var v = f(x, y);
            if (v.View.Width > 0 && v.View.Height > 0 && v.Scale > 0) return v;
        }
        int vx = Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN), vy = Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN);
        return (new Native.RECT
        {
            Left = vx, Top = vy,
            Right = vx + Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN),
            Bottom = vy + Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN),
        }, 1.0);
    }

    private static void Pad(List<Native.POINTER_TOUCH_INFO> frame)
    {
        long now = Environment.TickCount64;
        foreach (var t in frame)
        {
            int id = (int)t.pointerInfo.pointerId;
            uint f = t.pointerInfo.pointerFlags;
            double x = t.pointerInfo.ptPixelLocation.X, y = t.pointerInfo.ptPixelLocation.Y;

            if ((f & Native.POINTER_FLAG_DOWN) != 0)
            {
                if (_padId >= 0) continue;   // more fingers are the panel's view gesture, not the pointer's
                _padId = id;
                _padFx = x; _padFy = y;
                _padTravel = 0;
                _padDownTick = _padWinTick = now;
                _padWinDist = _padSpeed = 0;
                _padArmed = _padPendingClickAt != 0;
                var (view, scale0) = View(x, y);
                _padView = view;
                _padScale = scale0;
                if (Native.GetCursorPos(out var p) &&
                    p.X >= view.Left && p.X < view.Right && p.Y >= view.Top && p.Y < view.Bottom)
                {
                    _padCx = p.X; _padCy = p.Y;
                }
                else
                {
                    // The pointer is somewhere the panel does not show (the other monitor, outside
                    // the zoomed view): it comes to the finger, and moves from there.
                    _padCx = x; _padCy = y;
                    SendMouseAt(_padCx, _padCy, 0);
                }
                continue;
            }
            if (id != _padId) continue;

            if ((f & Native.POINTER_FLAG_UP) != 0)
            {
                bool cancel = (f & Native.POINTER_FLAG_CANCELED) != 0;
                long held = now - _padDownTick;
                bool tap = !cancel && held <= TapMaxMs && _padTravel <= TapSlopPx;
                if (_padDragging)
                {
                    SendMouseAt(_padCx, _padCy, Native.MOUSEEVENTF_LEFTUP);
                    _padDragging = false;
                }
                else if (_padArmed && _padPendingClickAt != 0)
                {
                    // The second touch of a double tap: both clicks now. Anything else (a held
                    // finger, a cancelled one) still owes the first tap its click.
                    Click(Native.MOUSEEVENTF_LEFTDOWN, Native.MOUSEEVENTF_LEFTUP);
                    if (tap) Click(Native.MOUSEEVENTF_LEFTDOWN, Native.MOUSEEVENTF_LEFTUP);
                    _padPendingClickAt = 0;
                }
                else if (tap)
                {
                    _padPendingClickAt = now + TapWindowMs;
                    _padTimer ??= new Timer(_ => PadTimer(), null, Timeout.Infinite, Timeout.Infinite);
                    _padTimer.Change(TapWindowMs + 5, Timeout.Infinite);
                }
                _padId = -1;
                _padArmed = false;
                continue;
            }

            // A move (or the refresh of a finger held still, which moves nothing).
            double dx = x - _padFx, dy = y - _padFy;
            _padFx = x; _padFy = y;
            if (dx == 0 && dy == 0) continue;
            var v = _padView;
            double step = Math.Sqrt(dx * dx + dy * dy) / _padScale;   // panel pixels
            _padTravel += step;
            _padWinDist += step;
            long win = now - _padWinTick;
            if (win >= 60)
            {
                _padSpeed = _padWinDist * 1000.0 / win;
                _padWinDist = 0;
                _padWinTick = now;
            }
            // As fast as the finger up to 200 px/s on the panel, then gradually more, at most
            // twice as fast from 1000 px/s, so a flick crosses the screen without crawling.
            double gain = Math.Clamp(1.0 + (_padSpeed - 200.0) / 800.0, 1.0, 2.0);
            if (_padArmed && !_padDragging && _padTravel > DragSlopPx)
            {
                // Tap, then a finger that moves: a drag, from where the pointer is.
                _padPendingClickAt = 0;
                _padDragging = true;
                SendMouseAt(_padCx, _padCy, Native.MOUSEEVENTF_LEFTDOWN);
            }
            _padCx = Math.Clamp(_padCx + dx * gain, v.Left, v.Right - 1);
            _padCy = Math.Clamp(_padCy + dy * gain, v.Top, v.Bottom - 1);
            SendMouseAt(_padCx, _padCy, 0);
        }
    }

    /// <summary>A held-back tap click whose window passed without a second touch.</summary>
    private static void PadTimer()
    {
        lock (Lock)
        {
            if (_padPendingClickAt == 0) return;
            if (_padId >= 0) return;   // a second touch is down: its lift decides
            long now = Environment.TickCount64;
            if (now < _padPendingClickAt)
            {
                _padTimer?.Change(_padPendingClickAt - now + 5, Timeout.Infinite);
                return;
            }
            _padPendingClickAt = 0;
            Click(Native.MOUSEEVENTF_LEFTDOWN, Native.MOUSEEVENTF_LEFTUP);
        }
    }

    /// <summary>
    /// A two-finger tap on the panel: a right click where the pointer is - or, when the pointer
    /// is not on what the panel shows, where the fingers were (<paramref name="x"/>, <paramref name="y"/>, desktop pixels).
    /// </summary>
    public static void RightClick(double x, double y)
    {
        lock (Lock)
        {
            if (!_mouseMode) return;
            if (_padPendingClickAt != 0)
            {
                _padPendingClickAt = 0;
                Click(Native.MOUSEEVENTF_LEFTDOWN, Native.MOUSEEVENTF_LEFTUP);
            }
            var (view, _) = View(x, y);
            if (!Native.GetCursorPos(out var p) ||
                p.X < view.Left || p.X >= view.Right || p.Y < view.Top || p.Y >= view.Bottom)
            {
                _padCx = x; _padCy = y;
                SendMouseAt(_padCx, _padCy, 0);
            }
            Click(Native.MOUSEEVENTF_RIGHTDOWN, Native.MOUSEEVENTF_RIGHTUP);
            Frames++;
            Console.WriteLine("\n  [dotyk] prawy klik (dwa palce)");
        }
    }

    /// <summary>
    /// The web mirror's own mouse (12.12, PanelWeb): a computer's browser on the monitor screen moves the desktop's cursor,
    /// presses and releases its buttons and turns its wheel - one cursor, the one the picture draws. x, y: desktop pixels;
    /// wheel: WHEEL_DELTA units (120 a notch, up positive).
    /// </summary>
    public static void WebMouse(string kind, double x, double y, int wheel)
    {
        uint buttons = kind switch
        {
            "lewy_dol" => Native.MOUSEEVENTF_LEFTDOWN, "lewy_gora" => Native.MOUSEEVENTF_LEFTUP,
            "prawy_dol" => Native.MOUSEEVENTF_RIGHTDOWN, "prawy_gora" => Native.MOUSEEVENTF_RIGHTUP,
            _ => 0,
        };
        lock (Lock)
        {
            SendMouseAt(x, y, buttons);
            if (kind == "kolko" && wheel != 0)
            {
                const uint MOUSEEVENTF_WHEEL = 0x0800;
                var input = new Native.INPUT
                {
                    type = Native.INPUT_MOUSE,
                    mi = new Native.MOUSEINPUT { dwFlags = MOUSEEVENTF_WHEEL, mouseData = unchecked((uint)wheel) },
                };
                Native.SendInput(1, [input], Marshal.SizeOf<Native.INPUT>());
            }
        }
    }

    /// <summary>A press and release where the pointer is now.</summary>
    private static void Click(uint down, uint up)
    {
        var input = new Native.INPUT { type = Native.INPUT_MOUSE, mi = new Native.MOUSEINPUT { dwFlags = down } };
        Native.SendInput(1, [input], Marshal.SizeOf<Native.INPUT>());
        input.mi.dwFlags = up;
        Native.SendInput(1, [input], Marshal.SizeOf<Native.INPUT>());
    }

    private static void SendMouseAt(double x, double y, uint buttons) =>
        SendMouse((int)Math.Round(x), (int)Math.Round(y),
                  Native.MOUSEEVENTF_MOVE | Native.MOUSEEVENTF_ABSOLUTE | Native.MOUSEEVENTF_VIRTUALDESK | buttons);

    /// <summary>Injected contacts and frames, for the log.</summary>
    public static long Frames, Contacts;

    /// <summary>
    /// The panel's latest set of contacts, in desktop pixels. Contacts down before and missing
    /// now are lifted, or cancelled with <paramref name="cancel"/> (no click).
    /// </summary>
    public static void Apply(ReadOnlySpan<(int Id, int X, int Y)> set, bool cancel)
    {
        lock (Lock)
        {
            EnsureInit();
            _lastSet = Environment.TickCount64;
            Span<bool> present = stackalloc bool[Proto.TouchMax];
            var frame = new List<Native.POINTER_TOUCH_INFO>(Proto.TouchMax);
            foreach (var (id, x, y) in set)
            {
                if ((uint)id >= Proto.TouchMax || present[id]) continue;
                present[id] = true;
                uint flags = _on[id]
                    ? Native.POINTER_FLAG_UPDATE | Native.POINTER_FLAG_INRANGE | Native.POINTER_FLAG_INCONTACT
                    : Native.POINTER_FLAG_DOWN | Native.POINTER_FLAG_INRANGE | Native.POINTER_FLAG_INCONTACT;
                frame.Add(Make(id, x, y, flags));
                _on[id] = true; _x[id] = x; _y[id] = y;
            }
            for (int id = 0; id < Proto.TouchMax; id++)
            {
                if (!_on[id] || present[id]) continue;
                frame.Add(Make(id, _x[id], _y[id], Lift(cancel)));
                _on[id] = false;
            }
            if (frame.Count > 0) Inject(frame);
        }
    }

    /// <summary>Lifts (or cancels) everything still down - the session is ending.</summary>
    public static void ReleaseAll(bool cancel)
    {
        lock (Lock)
        {
            var frame = new List<Native.POINTER_TOUCH_INFO>(Proto.TouchMax);
            for (int id = 0; id < Proto.TouchMax; id++)
            {
                if (!_on[id]) continue;
                frame.Add(Make(id, _x[id], _y[id], Lift(cancel)));
                _on[id] = false;
            }
            if (frame.Count > 0) Inject(frame);
        }
    }

    public static bool AnyDown
    {
        get { lock (Lock) return _on.Any(b => b); }
    }

    private static uint Lift(bool cancel) =>
        cancel ? Native.POINTER_FLAG_UP | Native.POINTER_FLAG_CANCELED : Native.POINTER_FLAG_UP;

    private static Native.POINTER_TOUCH_INFO Make(int id, int x, int y, uint flags)
    {
        var t = new Native.POINTER_TOUCH_INFO();
        t.pointerInfo.pointerType = Native.PT_TOUCH;
        t.pointerInfo.pointerId = (uint)id;
        t.pointerInfo.pointerFlags = flags;
        t.pointerInfo.ptPixelLocation = new Native.POINT { X = x, Y = y };
        t.touchMask = Native.TOUCH_MASK_CONTACTAREA | Native.TOUCH_MASK_ORIENTATION | Native.TOUCH_MASK_PRESSURE;
        t.rcContact = new Native.RECT { Left = x - 2, Top = y - 2, Right = x + 2, Bottom = y + 2 };
        t.orientation = 90;
        t.pressure = 32000;
        return t;
    }

    private static void EnsureInit()
    {
        if (_initTried) return;
        _initTried = true;
        _touchOk = Native.InitializeTouchInjection((uint)Proto.TouchMax, Native.TOUCH_FEEDBACK_DEFAULT);
        Console.WriteLine(_touchOk
            ? $"\n  [dotyk] wstrzykiwanie dotyku Windows gotowe ({Proto.TouchMax} punktow)"
            : $"\n  [dotyk] Windows odmowil wstrzykiwania dotyku (kod {Marshal.GetLastWin32Error()}) - pierwszy palec steruje mysza");
        _refresher = new Thread(RefreshLoop) { IsBackground = true, Name = "touch-refresh" };
        _refresher.Start();
    }

    private static void Inject(List<Native.POINTER_TOUCH_INFO> frame)
    {
        _lastInject = Environment.TickCount64;
        Frames++;
        Contacts += frame.Count;
        if (_mouseMode)
        {
            Pad(frame);
            return;
        }
        if (!_touchOk)
        {
            Mouse(frame);
            return;
        }
        if (Native.InjectTouchInput((uint)frame.Count, frame.ToArray())) return;

        int err = Marshal.GetLastWin32Error();
        if (_failures++ < 20)
            Console.WriteLine($"\n  [dotyk] InjectTouchInput odrzucil ramke ({frame.Count} punktow, kod {err})");
        // Windows' idea of which contacts are down no longer matches ours (it may have timed one
        // out). Forget them: the next set from the panel starts them afresh with DOWN.
        Array.Clear(_on);
    }

    /// <summary>Fallback: the first contact as the left mouse button.</summary>
    private static void Mouse(List<Native.POINTER_TOUCH_INFO> frame)
    {
        foreach (var t in frame)
        {
            int id = (int)t.pointerInfo.pointerId;
            uint f = t.pointerInfo.pointerFlags;
            if (_mouseId < 0 && (f & Native.POINTER_FLAG_DOWN) != 0) _mouseId = id;
            if (id != _mouseId) continue;
            uint move = Native.MOUSEEVENTF_MOVE | Native.MOUSEEVENTF_ABSOLUTE | Native.MOUSEEVENTF_VIRTUALDESK;
            uint flags = move;
            if ((f & Native.POINTER_FLAG_DOWN) != 0) flags |= Native.MOUSEEVENTF_LEFTDOWN;
            if ((f & Native.POINTER_FLAG_UP) != 0) { flags |= Native.MOUSEEVENTF_LEFTUP; _mouseId = -1; }
            SendMouse(t.pointerInfo.ptPixelLocation.X, t.pointerInfo.ptPixelLocation.Y, flags);
        }
    }

    private static void SendMouse(int x, int y, uint flags)
    {
        int vx = Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN);
        int vy = Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN);
        int vw = Math.Max(2, Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN));
        int vh = Math.Max(2, Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN));
        var input = new Native.INPUT
        {
            type = Native.INPUT_MOUSE,
            mi = new Native.MOUSEINPUT
            {
                dx = (int)((x - vx) * 65535L / (vw - 1)),
                dy = (int)((y - vy) * 65535L / (vh - 1)),
                dwFlags = flags,
            },
        };
        Native.SendInput(1, [input], Marshal.SizeOf<Native.INPUT>());
    }

    private static void RefreshLoop()
    {
        while (true)
        {
            Thread.Sleep(RefreshMs / 2);
            lock (Lock)
            {
                if (!_on.Any(b => b)) continue;
                long now = Environment.TickCount64;
                if (now - _lastSet >= StaleMs)
                {
                    Console.WriteLine($"\n  [dotyk] panel nie odzywa sie od {now - _lastSet} ms przy wcisnietym dotyku - anuluje");
                    var frame = new List<Native.POINTER_TOUCH_INFO>(Proto.TouchMax);
                    for (int id = 0; id < Proto.TouchMax; id++)
                    {
                        if (!_on[id]) continue;
                        frame.Add(Make(id, _x[id], _y[id], Lift(cancel: true)));
                        _on[id] = false;
                    }
                    Inject(frame);
                    continue;
                }
                if (now - _lastInject < RefreshMs) continue;
                var keep = new List<Native.POINTER_TOUCH_INFO>(Proto.TouchMax);
                for (int id = 0; id < Proto.TouchMax; id++)
                    if (_on[id])
                        keep.Add(Make(id, _x[id], _y[id],
                            Native.POINTER_FLAG_UPDATE | Native.POINTER_FLAG_INRANGE | Native.POINTER_FLAG_INCONTACT));
                Inject(keep);
            }
        }
    }
}
