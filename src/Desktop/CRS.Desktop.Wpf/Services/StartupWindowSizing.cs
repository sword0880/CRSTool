using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace CRS.DesktopClient.Services;

/// <summary>首次显示前按所在显示器的工作区和 DPI 收缩窗口，给任务栏和屏幕边缘留出空间。</summary>
internal static class StartupWindowSizing
{
    private static readonly DependencyProperty LoginMonitorProperty =
        DependencyProperty.RegisterAttached("LoginMonitor", typeof(IntPtr), typeof(StartupWindowSizing), new PropertyMetadata(IntPtr.Zero));

    internal static nint MonitorOf(Window window) => MonitorFromWindow(new WindowInteropHelper(window).Handle, 2);

    internal static void CenterOnLoginMonitor(Window window, nint monitor)
    {
        if (monitor == 0) return;
        window.SetValue(LoginMonitorProperty, monitor);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
    }

    internal static (int X, int Y, int Width, int Height) Fit(
        int left, int top, int right, int bottom, double scale, double width, double height)
    {
        var margin = (int)Math.Ceiling(32 * scale);
        var w = Math.Clamp((int)Math.Round(width * scale), 1, Math.Max(1, right - left - margin));
        var h = Math.Clamp((int)Math.Round(height * scale), 1, Math.Max(1, bottom - top - margin));
        return (left + (right - left - w) / 2, top + (bottom - top - h) / 2, w, h);
    }

    internal static void Attach(Window window) => window.SourceInitialized += (_, _) =>
    {
        var handle = new WindowInteropHelper(window).Handle;
        var monitor = MonitorFromWindow(handle, 2); // MONITOR_DEFAULTTONEAREST
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return;
        var login = (nint)window.GetValue(LoginMonitorProperty);
        if (login != 0)
        {
            // 登录窗口关闭后屏幕可能已断开。首次可见之前先进入目标屏幕，再读取窗口的实际 DPI。
            var desiredWidth = window.Width;
            var desiredHeight = window.Height;
            var target = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (login != monitor && GetMonitorInfo(login, ref target) &&
                SetWindowPos(handle, 0, target.Work.Left, target.Work.Top, 1, 1, 0x14))
                info = target;
            var dpi = GetDpiForWindow(handle) / 96d;
            if (dpi <= 0) return;
            var work = info.Work;
            var bounds = Fit(work.Left, work.Top, work.Right, work.Bottom, dpi, desiredWidth, desiredHeight);
            window.MinWidth = Math.Min(window.MinWidth, bounds.Width / dpi);
            window.MinHeight = Math.Min(window.MinHeight, bounds.Height / dpi);
            window.Width = bounds.Width / dpi;
            window.Height = bounds.Height / dpi;
            SetWindowPos(handle, 0, bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x14);
            return;
        }
        var scale = GetDpiForWindow(handle) / 96d;
        if (scale <= 0) return;
        var width = Math.Max(1, (info.Work.Right - info.Work.Left) / scale - 32);
        var height = Math.Max(1, (info.Work.Bottom - info.Work.Top) / scale - 32);
        // 小屏幕时也必须降低最小尺寸，否则 WPF 会把窗口重新撑出工作区。
        window.MinWidth = Math.Min(window.MinWidth, width);
        window.MinHeight = Math.Min(window.MinHeight, height);
        window.Width = Math.Min(window.Width, width);
        window.Height = Math.Min(window.Height, height);
    };

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint handle, nint after, int x, int y, int width, int height, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);
}
