using System.Windows;
using BmsSkins.Core;
namespace SkinLocker;

public partial class App : Application
{
    private static Mutex? _single;

    /// <summary>
    /// Pointing at a row focuses it, and focus scrolls a half-visible row into view. That puts the next half-visible row
    /// under the mouse, and the list runs away. The mouse only points; the wheel, the scroll bar and the keys scroll.
    /// </summary>
    private void KeepListStill(object sender, RequestBringIntoViewEventArgs e)
    {
bool keys = System.Windows.Input.InputManager.Current.MostRecentInputDevice is System.Windows.Input.KeyboardDevice;
        bool opening = sender is System.Windows.Controls.ComboBoxItem { IsSelected: true, IsMouseOver: false };
        if (!keys && !opening) e.Handled = true;
    }

    private void OnStartup(object sender, StartupEventArgs e)
    {
        string? Arg(string n) { int i = Array.IndexOf(e.Args, n); return i >= 0 && i + 1 < e.Args.Length ? e.Args[i + 1] : null; }
        // The folder and the lock keep the name of version 1.0.0, so existing backups stay in use and both versions never run together.
        var data = Arg("--data") ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BmsSkinInstaller");
        _single = new Mutex(true, "BmsSkinInstaller-" + data.ToLowerInvariant().GetHashCodeStable(), out var first);
        if (!first) { MessageBox.Show("SkinLocker is already open."); Shutdown(); return; }
        DispatcherUnhandledException += (_, x) => { MessageBox.Show(x.Exception.Message, "SkinLocker", MessageBoxButton.OK, MessageBoxImage.Warning); x.Handled = true; };
        new MainWindow(new Workspace(data, Arg("--base"))).Show();
    }
}

internal static class Extensions
{
    public static string GetHashCodeStable(this string s) => Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(s)))[..12];
}
