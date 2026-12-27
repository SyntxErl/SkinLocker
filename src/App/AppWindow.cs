using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using BmsSkins.Core;
namespace SkinLocker;

/// <summary>Window with the shared look and a title bar that matches it.</summary>
public class AppWindow : Window
{
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref Monitor info);
    [StructLayout(LayoutKind.Sequential)] private struct Monitor { public int Size, L, T, R, B, WorkL, WorkT, WorkR, WorkB, Flags; }

    /// <summary>Small or scaled screens can be lower than the size a window asks for; its buttons must never end up outside.</summary>
    private void Fit()
    {
        var hwnd = new WindowInteropHelper(this).Handle; var info = new Monitor { Size = Marshal.SizeOf<Monitor>() };
        if (WindowState != WindowState.Normal || PresentationSource.FromVisual(this)?.CompositionTarget is not { } to || !GetMonitorInfo(MonitorFromWindow(hwnd, 2 /* nearest */), ref info)) return;
        Point a = to.TransformFromDevice.Transform(new Point(info.WorkL, info.WorkT)), b = to.TransformFromDevice.Transform(new Point(info.WorkR, info.WorkB));
        var (left, top, width, height) = ScreenFit.Into(Left, Top, ActualWidth, ActualHeight, a.X, a.Y, b.X - a.X, b.Y - a.Y);
        if (width < ActualWidth) { MinWidth = Math.Min(MinWidth, width); Width = width; }
        if (height < ActualHeight) { MinHeight = Math.Min(MinHeight, height); SizeToContent = SizeToContent.Manual; Height = height; }
        if (left != Left) Left = left; if (top != Top) Top = top;
    }

    public AppWindow()
    {
        Loaded += (_, _) => Fit();
        Style = (Style)Application.Current.FindResource("AppWindow");
        SourceInitialized += (_, _) => { int on = 1; _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20 /* dark title bar */, ref on, 4); };
    }
}
