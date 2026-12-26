using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace CodexHistory;

public partial class MainWindow
{
    private readonly record struct PageSize(double Width, double Height, bool Maximized);
    private PageSize homeSize;
    private PageSize advancedSize = new(1120, 750, false);
    private (double Top, double Height)? compactBounds;

    private void ExpandForReview()
    {
        if (WindowState != WindowState.Normal) return;
        var area = CurrentWorkArea();
        double height = Math.Min(520, area.Height);
        if (ActualHeight >= height) return;
        compactBounds = (Top, ActualHeight);
        Top = Math.Clamp(Top - (height - ActualHeight) / 2, area.Top, Math.Max(area.Top, area.Bottom - height));
        Height = height;
    }

    private void RestoreAfterReview()
    {
        if (compactBounds is not { } previous) return;
        compactBounds = null;
        Height = previous.Height;
        Top = previous.Top;
    }

    private void ResizeForPage(bool home)
    {
        bool maximized = WindowState == WindowState.Maximized;
        var bounds = maximized ? RestoreBounds : new Rect(Left, Top, ActualWidth, ActualHeight);
        var current = new PageSize(bounds.Width, bounds.Height, maximized);
        if (home) advancedSize = current;
        else homeSize = current;

        var target = home ? homeSize : advancedSize;
        var area = CurrentWorkArea();
        double cx = maximized ? area.Left + area.Width / 2 : bounds.Left + bounds.Width / 2;
        double cy = maximized ? area.Top + area.Height / 2 : bounds.Top + bounds.Height / 2;
        if (maximized) WindowState = WindowState.Normal;
        MinWidth = home ? 480 : 855;
        MinHeight = home ? 320 : 540;
        Width = Math.Max(MinWidth, Math.Min(target.Width, area.Width));
        Height = Math.Max(MinHeight, Math.Min(target.Height, area.Height));
        Left = Math.Clamp(cx - Width / 2, area.Left, Math.Max(area.Left, area.Right - Width));
        Top = Math.Clamp(cy - Height / 2, area.Top, Math.Max(area.Top, area.Bottom - Height));
        if (target.Maximized) WindowState = WindowState.Maximized;
    }

    // SystemParameters.WorkArea describes only the primary monitor.
    private Rect CurrentWorkArea()
    {
        var handle = new WindowInteropHelper(this).Handle;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(handle, 2), ref info) ||
            HwndSource.FromHwnd(handle)?.CompositionTarget is not { } source)
            return SystemParameters.WorkArea;
        var transform = source.TransformFromDevice;
        return new Rect(transform.Transform(new Point(info.Work.Left, info.Work.Top)),
            transform.Transform(new Point(info.Work.Right, info.Work.Bottom)));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
