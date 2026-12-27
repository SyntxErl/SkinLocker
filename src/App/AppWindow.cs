using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
namespace BmsSkinInstaller;

/// <summary>Window with the shared look and a title bar that matches it.</summary>
public class AppWindow : Window
{
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public AppWindow()
    {
        Style = (Style)Application.Current.FindResource("AppWindow");
        SourceInitialized += (_, _) => { int on = 1; _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20 /* dark title bar */, ref on, 4); };
    }
}
