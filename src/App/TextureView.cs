using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BmsSkins.Core;
namespace BmsSkinInstaller;

/// <summary>Zoomable view of a skin's textures. Going to another skin keeps the texture and the zoom, for comparing.</summary>
public sealed class TextureView : DockPanel
{
    private const double Side = 1000; // textures are laid out this wide, whatever their real size
    private readonly Image _img = new() { Stretch = Stretch.Fill };
    private readonly Canvas _view = new() { ClipToBounds = true, Cursor = Cursors.SizeAll, Focusable = true };
    private readonly TextBlock _skin = new() { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
    private readonly TextBlock _hint = new() { Text = "Scroll to zoom, drag to move", IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 12) };
    private readonly ComboBox _which = new() { MinWidth = 120 };
    private readonly Button _fit = new() { Content = "Fit" }, _area = new() { Content = "Thumbnail area" }, _use = new() { Content = "Set as thumbnail" };
    private Workspace? _ws; private ModelFolder? _m; private int _set, _load; private bool _framed, _filling, _whole = true;
    private double _scale = 1, _x, _y; private Point? _drag;

    /// <summary>Raised after the user picked another thumbnail area.</summary>
    public event Action? ThumbnailChanged;

    public TextureView()
    {
        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 6), LastChildFill = true };
        foreach (var b in new[] { _use, _area, _fit }) { b.Margin = new Thickness(4, 0, 0, 0); SetDock(b, Dock.Right); bar.Children.Add(b); }
        SetDock(_skin, Dock.Left); bar.Children.Add(_skin); bar.Children.Add(_which); SetDock(bar, Dock.Top); Children.Add(bar); Children.Add(new Grid { Children = { _view, _hint } });
        System.Windows.Automation.AutomationProperties.SetName(_which, "Texture");
        RenderOptions.SetBitmapScalingMode(_img, BitmapScalingMode.HighQuality);
        _view.SetResourceReference(BackgroundProperty, "Surround"); _view.Children.Add(_img);
        _fit.Click += (_, _) => Look(0, 0, 1, 1); _area.Click += (_, _) => GoToThumbnail(); _use.Click += (_, _) => AskThumbnail();
        _use.ToolTip = "Use the visible area as thumbnail (albedo textures only)"; ToolTipService.SetShowOnDisabled(_use, true);
        _which.SelectionChanged += async (_, _) => { if (!_filling) await ShowTexture(); };
        _view.MouseWheel += (_, e) => Zoom(e.Delta > 0 ? 1.25 : 0.8, e.GetPosition(_view));
        _view.MouseLeftButtonDown += (_, e) => { _view.Focus(); _drag = e.GetPosition(_view); _view.CaptureMouse(); };
        _view.MouseMove += (_, e) => { if (_drag is { } p) { var q = e.GetPosition(_view); _x += q.X - p.X; _y += q.Y - p.Y; _drag = q; _whole = false; Place(); } };
        _view.MouseLeftButtonUp += (_, _) => { _drag = null; _view.ReleaseMouseCapture(); };
        _view.KeyDown += (_, e) => { var mid = new Point(_view.ActualWidth / 2, _view.ActualHeight / 2); if (e.Key is Key.Add or Key.OemPlus) Zoom(1.25, mid); else if (e.Key is Key.Subtract or Key.OemMinus) Zoom(0.8, mid); };
        _view.SizeChanged += (_, e) => { if (_whole) Look(0, 0, 1, 1); else if (e.PreviousSize.Width > 0) { _x += (e.NewSize.Width - e.PreviousSize.Width) / 2; _y += (e.NewSize.Height - e.PreviousSize.Height) / 2; Place(); } };
    }

    public async Task Show(Workspace ws, ModelFolder? m, int set)
    {
        bool sameAircraft = _m != null && m != null && _m.Id == m.Id && _m.ModelsRoot == m.ModelsRoot; int keep = _which.SelectedIndex;
        _ws = ws; _m = m; _set = set; IsEnabled = m != null;
        _skin.Text = m == null ? "" : $"Skin {set + 1}"; _hint.Visibility = m == null || ws.Settings.KnowsZoom ? Visibility.Collapsed : Visibility.Visible;
        if (m == null) { _load++; _img.Source = null; _which.ItemsSource = null; return; }
        if (!sameAircraft) _framed = false;
        _filling = true; _which.ItemsSource = m.TexturesOf(set).Select(t => $"{SkinDialog.Kind(t)}: {SkinTextures.Untagged(Path.GetFileName(t.File))}").ToList();
        _which.SelectedIndex = sameAircraft && keep >= 0 ? Math.Min(keep, _which.Items.Count - 1) : await Task.Run(ThumbnailIndex); _filling = false;
        await ShowTexture();
    }

    private int ThumbnailIndex()
    {
        var file = _ws!.CropOf(_m!, _set) is { } c ? _m!.PaintAt(_set, c.Part) : null;
        return Math.Max(0, _m!.TexturesOf(_set).ToList().FindIndex(t => string.Equals(t.File, file, StringComparison.OrdinalIgnoreCase)));
    }

    private async Task ShowTexture()
    {
        if (_m == null || _which.SelectedIndex < 0) return;
        var tex = _m.TexturesOf(_set)[_which.SelectedIndex]; _use.IsEnabled = tex.Slot == 0 && _m.PartOf(_set, tex.File) != null;
        int mine = ++_load; var path = _m.FullPath(tex.File);
        var quick = await _ws!.Image(path, 512); if (mine != _load) return;
        _img.Source = quick; if (quick == null) return;
        _img.Width = Side; _img.Height = Side * quick.PixelHeight / quick.PixelWidth;
        if (!_framed) { _framed = true; Look(0, 0, 1, 1); }
        var full = await _ws.Image(path, 4096); if (mine == _load && full != null) _img.Source = full;
        _ws.FreeMemorySoon();
    }

    private void Place() => _img.RenderTransform = new MatrixTransform(_scale, 0, 0, _scale, _x, _y);
    private void Zoom(double f, Point at) { double s = Math.Clamp(_scale * f, 0.1, 24); f = s / _scale; _x = at.X - (at.X - _x) * f; _y = at.Y - (at.Y - _y) * f; _scale = s; _whole = false; Place(); if (_ws is { Settings.KnowsZoom: false } w) { w.Settings.KnowsZoom = true; _hint.Visibility = Visibility.Collapsed; } }
    private void Look(double x, double y, double w, double h)
    {
        double W = Side, H = double.IsNaN(_img.Height) ? Side : _img.Height; if (_view.ActualWidth < 1) return;
        _whole = w >= 1 && h >= 1; // a whole texture stays fitted when the window changes size
        _scale = Math.Min(_view.ActualWidth / (w * W), _view.ActualHeight / (h * H));
        _x = _view.ActualWidth / 2 - (x + w / 2) * W * _scale; _y = _view.ActualHeight / 2 - (y + h / 2) * H * _scale; Place();
    }

    private void GoToThumbnail()
    {
        if (_m == null) return;
        int i = ThumbnailIndex(); if (_which.SelectedIndex != i) _which.SelectedIndex = i;
        if (_ws!.CropOf(_m, _set) is { } t) Look(t.X, t.Y, t.W, t.H); else Look(0, 0, 1, 1);
    }

    /// <summary>Asks, in a menu on the button, which skins the visible area is for.</summary>
    private void AskThumbnail()
    {
        if (_m == null || _which.SelectedIndex < 0 || double.IsNaN(_img.Height) || _m.PartOf(_set, _m.TexturesOf(_set)[_which.SelectedIndex].File) is not { } part) return;
        double W = Side * _scale, H = _img.Height * _scale;
        double x0 = Math.Clamp(-_x / W, 0, 1), y0 = Math.Clamp(-_y / H, 0, 1), x1 = Math.Clamp((_view.ActualWidth - _x) / W, 0, 1), y1 = Math.Clamp((_view.ActualHeight - _y) / H, 0, 1);
        var (m, set) = (_m, _set); var menu = new ContextMenu { PlacementTarget = _use, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        void Item(string text, bool enabled, Action act) { var i = new MenuItem { Header = text, IsEnabled = enabled }; i.Click += (_, _) => { act(); ThumbnailChanged?.Invoke(); }; menu.Items.Add(i); }
        bool usable = x1 - x0 >= 0.005 && y1 - y0 >= 0.005; var crop = new TextureCrop(part, x0, y0, x1 - x0, y1 - y0);
        Item($"All {m.Label} skins", usable, () => _ws!.SetCrop(m, set, crop, true));
        Item($"Skin {set + 1} only", usable, () => _ws!.SetCrop(m, set, crop, false));
        menu.Items.Add(new Separator());
        Item("Reset to tail", _ws!.HasOwnCrop(m, set), () => _ws!.ResetCrop(m, set));
        menu.IsOpen = true;
    }
}
