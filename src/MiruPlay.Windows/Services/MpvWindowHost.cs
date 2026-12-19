using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace MiruPlay.Windows.Services;

public sealed class MpvPointerMovedEventArgs(double x, double y, bool leftButtonDown) : EventArgs
{
    public double X { get; } = x;
    public double Y { get; } = y;
    public bool LeftButtonDown { get; } = leftButtonDown;
}
public sealed class MpvPointerButtonChangedEventArgs(double x, double y, bool isPressed, bool isDoubleClick) : EventArgs
{
    public double X { get; } = x;
    public double Y { get; } = y;
    public bool IsPressed { get; } = isPressed;
    public bool IsDoubleClick { get; } = isDoubleClick;
}
public sealed class MpvWheelChangedEventArgs(int delta) : EventArgs
{
    public int Delta { get; } = delta;
}

/// <summary>Provides a native child HWND for mpv's --wid embedding mode and forwards pointer input.</summary>
public sealed class MpvWindowHost : HwndHost
{
    private const int SsNotify = 0x0100;
    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int SwpNoActivate = 0x0010;
    private const int SwpNoZOrder = 0x0004;
    private const int WmSetCursor = 0x0020;
    private const int WmMouseMove = 0x0200;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmMouseWheel = 0x020A;
    private const int WmMouseLeave = 0x02A3;
    private const int MkLButton = 0x0001;
    private const int TmeLeave = 0x00000002;
    private const int HtClient = 1;
    private const int IdiArrow = 32512;

    private bool _trackingMouseLeave;
    private bool _pointerInside;
    private bool _cursorHidden;

    public new IntPtr Handle { get; private set; }
    public event EventHandler? PointerActivity;
    public event EventHandler? VideoDoubleClicked;
    public static int DoubleClickTimeMs => checked((int)NativeMethods.GetDoubleClickTime());

    public event EventHandler<MpvPointerMovedEventArgs>? PointerMoved;
    public event EventHandler<MpvPointerButtonChangedEventArgs>? PointerButtonChanged;
    public event EventHandler? PointerLeft;
    public event EventHandler<MpvWheelChangedEventArgs>? PointerWheel;

    /// <summary>Hides the cursor only while the native pointer is over the video surface.</summary>
    public bool IsCursorHiddenByChrome
    {
        get => _cursorHidden;
        set
        {
            if (_cursorHidden == value) return;
            _cursorHidden = value;
            if (_pointerInside && Handle != IntPtr.Zero)
                NativeMethods.SetCursor(value ? IntPtr.Zero : NativeMethods.LoadCursor(IntPtr.Zero, (IntPtr)IdiArrow));
        }
    }

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WmSetCursor when _pointerInside && ((lParam.ToInt64() & 0xffff) == HtClient):
                NativeMethods.SetCursor(_cursorHidden ? IntPtr.Zero : NativeMethods.LoadCursor(IntPtr.Zero, (IntPtr)IdiArrow));
                handled = true;
                return IntPtr.Zero;
            case WmMouseMove:
                EnsureMouseLeaveTracking(hwnd);
                _pointerInside = true;
                var move = ToDip(lParam);
                var down = (wParam.ToInt32() & MkLButton) != 0;
                PointerActivity?.Invoke(this, EventArgs.Empty);
                PointerMoved?.Invoke(this, new(move.X, move.Y, down));
                handled = true;
                break;
            case WmMouseLeave:
                _trackingMouseLeave = false;
                _pointerInside = false;
                PointerLeft?.Invoke(this, EventArgs.Empty);
                handled = true;
                break;
            case WmLButtonDown:
            case WmLButtonDblClk:
                var press = ToDip(lParam);
                var isDouble = msg == WmLButtonDblClk;
                NativeMethods.SetCapture(hwnd);
                PointerButtonChanged?.Invoke(this, new(press.X, press.Y, true, isDouble));
                if (isDouble) VideoDoubleClicked?.Invoke(this, EventArgs.Empty);
                handled = true;
                break;
            case WmLButtonUp:
                var release = ToDip(lParam);
                PointerButtonChanged?.Invoke(this, new(release.X, release.Y, false, false));
                NativeMethods.ReleaseCapture();
                handled = true;
                break;
            case WmMouseWheel:
                var delta = unchecked((short)((wParam.ToInt64() >> 16) & 0xffff));
                PointerWheel?.Invoke(this, new(delta));
                handled = true;
                break;
        }
        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    private void EnsureMouseLeaveTracking(IntPtr hwnd)
    {
        if (_trackingMouseLeave) return;
        var data = new TrackMouseEventData
        {
            Size = Marshal.SizeOf<TrackMouseEventData>(),
            Flags = TmeLeave,
            TrackHandle = hwnd,
        };
        _trackingMouseLeave = NativeMethods.TrackMouseEvent(ref data);
    }

    private (double X, double Y) ToDip(IntPtr lParam)
    {
        var raw = lParam.ToInt64();
        double x = unchecked((short)(raw & 0xffff));
        double y = unchecked((short)((raw >> 16) & 0xffff));
        if (PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
        {
            var transform = target.TransformFromDevice;
            x *= transform.M11;
            y *= transform.M22;
        }
        return (x, y);
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _pointerInside = false;
        _trackingMouseLeave = false;
        Handle = NativeMethods.CreateWindowEx(
            0,
            "STATIC",
            string.Empty,
            WsChild | WsVisible | SsNotify,
            0,
            0,
            Math.Max(1, (int)ActualWidth),
            Math.Max(1, (int)ActualHeight),
            hwndParent.Handle,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);
        if (Handle == IntPtr.Zero)
            throw new InvalidOperationException(AppStrings.Get("mpv.hwndFailed", Marshal.GetLastWin32Error()));
        return new HandleRef(this, Handle);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (hwnd.Handle != IntPtr.Zero) NativeMethods.DestroyWindow(hwnd.Handle);
        Handle = IntPtr.Zero;
        _pointerInside = false;
        _trackingMouseLeave = false;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (Handle == IntPtr.Zero) return;
        NativeMethods.SetWindowPos(
            Handle,
            IntPtr.Zero,
            0,
            0,
            Math.Max(1, (int)ActualWidth),
            Math.Max(1, (int)ActualHeight),
            SwpNoActivate | SwpNoZOrder);
    }

    public void ValidateForMpv()
    {
        if (Handle == IntPtr.Zero || !NativeMethods.IsWindow(Handle))
            throw new InvalidOperationException(AppStrings.Get("mpv.noHwnd"));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrackMouseEventData
    {
        public int Size;
        public int Flags;
        public IntPtr TrackHandle;
        public int HoverTime;
    }

    private static class NativeMethods
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateWindowEx(
            int exStyle, string className, string windowName, int style,
            int x, int y, int width, int height,
            IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DestroyWindow(IntPtr handle);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindow(IntPtr handle);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(
            IntPtr handle, IntPtr insertAfter, int x, int y, int width, int height, int flags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursorName);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetCursor(IntPtr cursor);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TrackMouseEvent(ref TrackMouseEventData data);

        [DllImport("user32.dll")]
        public static extern uint GetDoubleClickTime();

        [DllImport("user32.dll")]
        public static extern IntPtr SetCapture(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ReleaseCapture();
    }
}
