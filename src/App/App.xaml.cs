using System.Windows;
using BmsSkins.Core;
namespace SkinLocker;

public partial class App : Application
{
    private static Mutex? _single, _former;

    /// <summary>Null when another program holds it.</summary>
    private static Mutex? Lock(string name, string parent)
    {
        var m = new Mutex(true, name + "-" + System.IO.Path.Combine(parent, name).ToLowerInvariant().GetHashCodeStable(), out var first);
        if (first) return m; m.Dispose(); return null;
    }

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
        var parent = Arg("--data") ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _single = Lock(DataFolder.Name, parent); if (_single == null) { MessageBox.Show("SkinLocker is already open."); Shutdown(); return; }
        // Versions before 1.0.2 use this lock. Holding it keeps them from working on the same files at the same time.
        _former = Lock(DataFolder.FormerName, parent); if (_former == null) { MessageBox.Show("An older version of SkinLocker is open. Close it, then start this one again."); Shutdown(); return; }
        DispatcherUnhandledException += (_, x) => { MessageBox.Show(x.Exception.Message, "SkinLocker", MessageBoxButton.OK, MessageBoxImage.Warning); x.Handled = true; };
        // Without a window nothing could end the program, and it would keep the next start from opening.
        try { new MainWindow(new Workspace(DataFolder.Open(parent), Arg("--base"))).Show(); }
        catch (Exception x) { MessageBox.Show("SkinLocker could not start.\n\n" + x.Message, "SkinLocker", MessageBoxButton.OK, MessageBoxImage.Error); Shutdown(1); }
    }
}

internal static class Extensions
{
    public static string GetHashCodeStable(this string s) => Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(s)))[..12];
}
