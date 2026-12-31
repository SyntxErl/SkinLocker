using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BmsSkins.Core;
using Microsoft.Win32;
namespace SkinLocker;

/// <summary>Chooses the textures for a new or replaced skin.</summary>
public sealed class SkinDialog : AppWindow
{
    private readonly Workspace _ws; private readonly ModelFolder _m; private readonly int? _slot;
    private readonly TextBox _name = new() { MaxLength = 60 }; private readonly SkinCombo _base; private readonly StackPanel _rows = new(); private readonly TextBlock _note = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _ok = new() { MinWidth = 80 }; private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase); private readonly List<string> _picked = new(); private readonly List<string> _lost = new();
    private readonly HashSet<string> _byHand = new(StringComparer.OrdinalIgnoreCase); private int _from; // places the user filled, and the skin they belong to
    private readonly Image _preview = new() { Stretch = Stretch.Uniform, Margin = new Thickness(6) }; private int _drawn;
    public string SkinName => _name.Text.Trim();
    public int BaseSet => _slot ?? _base.Slot;
    public IReadOnlyDictionary<string, string> Files => _files;

    /// <summary>Fills the dialog in again after a failure, so nothing has to be typed or chosen twice.</summary>
    public void Restore(string name, int from, IReadOnlyDictionary<string, string> files)
    {
        _name.Text = name; if (_slot == null) _base.SelectedItem = _base.Items.OfType<SkinTile>().FirstOrDefault(t => t.Slot == from);
        foreach (var f in files) { _files[f.Key] = f.Value; _byHand.Add(f.Key); } Draw();
    }

    internal static string Kind(SkinTexture t) => t.Slot switch { 0 => "Albedo", 1 => "ARMW", 2 => "Normal", 3 => "Emissive", _ => "Other" };

    public SkinDialog(Workspace ws, ModelFolder m, int? slot, string[]? dropped = null)
    {
        _ws = ws; _m = m; _slot = slot; Title = slot == null ? $"Add skin to {m.Label}" : $"Replace skin {slot + 1} of {m.Label}"; Width = 780; Height = 680; MinWidth = 640; MinHeight = 480; WindowStartupLocation = WindowStartupLocation.CenterOwner; AllowDrop = true;
        _base = new SkinCombo(ws, m, null);
        System.Windows.Automation.AutomationProperties.SetName(_name, "Skin name"); System.Windows.Automation.AutomationProperties.SetName(_base, "Base skin");
        var form = new Grid { Margin = new Thickness(12, 12, 12, 8) };
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); form.ColumnDefinitions.Add(new ColumnDefinition());
        void Row(string label, UIElement field)
        {
            int n = form.RowDefinitions.Count; form.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var t = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 6) }; Grid.SetRow(t, n); form.Children.Add(t);
            if (field is FrameworkElement f) f.Margin = new Thickness(0, 0, 0, 6); Grid.SetRow(field, n); Grid.SetColumn(field, 1); form.Children.Add(field);
        }
        Row("Name", _name);
        if (slot == null)
        {
            Row("Base skin", _base); _base.ToolTip = "Missing textures are taken from this skin";
            _from = _base.Slot; _base.SelectionChanged += (_, _) => { ChangeBase(); Draw(); };
        }
        var pick = new Button { Content = "Select files…", Margin = new Thickness(0, 0, 4, 0) }; pick.Click += async (_, _) => { var d = new OpenFileDialog { Filter = "DDS textures and zip files|*.dds;*.zip", Multiselect = true }; if (d.ShowDialog(this) == true) await Take(d.FileNames); };
        var folder = new Button { Content = "Select folder…" }; folder.Click += async (_, _) => { var d = new OpenFolderDialog(); if (d.ShowDialog(this) == true) await Take(new[] { d.FolderName }); };
        Row("Textures", new StackPanel { Orientation = Orientation.Horizontal, Children = { pick, folder, new TextBlock { Text = "or drop DDS files, a folder or a zip", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), Foreground = (Brush)FindResource("Dim") } } });
        var shown = new Border { Background = (Brush)FindResource("Backdrop"), Width = 190, Height = 142, Child = _preview, Margin = new Thickness(0, 12, 12, 8), VerticalAlignment = VerticalAlignment.Top }; DockPanel.SetDock(shown, Dock.Right);
        System.Windows.Automation.AutomationProperties.SetName(_preview, "Preview of the tail");
        var head = new DockPanel { Children = { shown, form } }; DockPanel.SetDock(head, Dock.Top);
        _ok.Content = slot == null ? "Add" : "Replace"; _ok.Style = (Style)FindResource("Default"); _ok.IsDefault = true; _ok.Click += (_, _) => DialogResult = true;
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 4, 0), MinWidth = 80 };
        var right = new StackPanel { Orientation = Orientation.Horizontal, Children = { cancel, _ok } }; DockPanel.SetDock(right, Dock.Right);
        _note.VerticalAlignment = VerticalAlignment.Center; _note.Margin = new Thickness(0, 0, 12, 0);
        var foot = new DockPanel { Margin = new Thickness(12, 8, 12, 12), Children = { right, _note } }; DockPanel.SetDock(foot, Dock.Bottom);
        Content = new DockPanel { Children = { head, foot, new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _rows, Background = (Brush)FindResource("Well"), Margin = new Thickness(12, 0, 12, 0) } } };
        _name.TextChanged += (_, _) => Check();
        Drop += (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] p) Dispatcher.BeginInvoke(async () => await Take(p)); };
        Loaded += async (_, _) => { if (dropped != null) await Take(dropped); };
        Draw();
    }

    /// <summary>Takes files, folders and zip archives alike.</summary>
    private async Task Take(IReadOnlyList<string> given)
    {
        List<string> list; IsEnabled = false; Cursor = Cursors.Wait;
        try { list = await Task.Run(() => SkinSource.Collect(given, Path.Combine(_ws.Scratch, Guid.NewGuid().ToString("N")))); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { MessageBox.Show(this, e.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        finally { IsEnabled = true; Cursor = null; }
        if (list.Count == 0) { MessageBox.Show(this, "No DDS textures found.", Title); return; }
        if (_name.Text.Length == 0) _name.Text = given[0].EndsWith(".dds", StringComparison.OrdinalIgnoreCase) ? Path.GetFileName(Path.GetDirectoryName(given[0])) ?? "" : Path.GetFileNameWithoutExtension(given[0].TrimEnd('\\'));
        _picked.AddRange(list);
        Match(list); Draw();
    }

    /// <summary>Finds the places again on another base skin. What the user placed by hand stays in the same place of the aircraft.</summary>
    private void ChangeBase()
    {
        var hand = _files.Where(f => _byHand.Contains(f.Key)).Select(f => (File: _m.Counterpart(_from, f.Key, BaseSet), Source: f.Value)).ToList();
        _files.Clear(); _byHand.Clear(); _from = BaseSet; Match(_picked);
        foreach (var (file, source) in hand)
            if (file != null) { _files[file] = source; _byHand.Add(file); _lost.Remove(source); } else if (!_lost.Contains(source)) _lost.Add(source);
    }

    /// <summary>Puts files where they belong and remembers the ones that found no place.</summary>
    private void Match(List<string> list)
    {
        var hits = TextureMatcher.Match(_m, BaseSet, list); foreach (var h in hits) { _files[h.Key] = h.Value; _byHand.Remove(h.Key); }
        // A second copy of a file that did find its place is nothing to ask about.
        var placed = _files.Values.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _lost.RemoveAll(l => list.Contains(l)); _lost.AddRange(list.Where(p => !placed.Contains(Path.GetFileName(p))));
    }

    private void Draw()
    {
        _rows.Children.Clear(); _m.Separate(BaseSet);
        if (_lost.Count > 0)
        {
            _rows.Children.Add(new TextBlock { Text = "Unassigned files", FontWeight = FontWeights.SemiBold, Margin = new Thickness(6, 8, 0, 2) });
            foreach (var f in _lost.ToList()) _rows.Children.Add(LostRow(f));
        }
        // One group per painted part. Pilots, glass and lights are rarely part of a skin, so they stay folded.
        var all = _m.TexturesOf(BaseSet); string? Part(SkinTexture t) => t.Materials.FirstOrDefault(SkinTextures.IsPaint);
        foreach (var g in all.Where(t => Part(t) != null).GroupBy(t => Part(t)!))
        {
            _rows.Children.Add(new TextBlock { Text = SkinTextures.Nice(g.Key), FontWeight = FontWeights.SemiBold, Margin = new Thickness(6, 8, 0, 2) });
            foreach (var t in g.OrderBy(t => t.Slot)) _rows.Children.Add(Row(t));
        }
        var rest = all.Where(t => Part(t) == null).ToList();
        if (rest.Count > 0)
        {
            var list = new StackPanel(); foreach (var t in rest) list.Children.Add(Row(t));
            var fold = new Expander { Header = $"Pilot, glass and lights ({rest.Count})", Content = list, IsExpanded = _open || rest.Any(t => _files.ContainsKey(t.File)), Margin = new Thickness(0, 8, 0, 4) };
            fold.Expanded += (_, _) => _open = true; fold.Collapsed += (_, _) => _open = false; _rows.Children.Add(fold);
        }
        Check(); _ = ShowPreview();
    }
    private bool _open;

    private async Task ShowPreview() { int mine = ++_drawn; var b = await _ws.Preview(_m, BaseSet, _files, 360); if (mine == _drawn) _preview.Source = b; }

    /// <summary>A file whose name says nothing: shown with its picture and a list of places to put it.</summary>
    private UIElement LostRow(string file)
    {
        var img = new Image { Width = 40, Height = 40 }; _ = Load(img, file); DockPanel.SetDock(img, Dock.Left);
        var use = new ComboBox { Width = 230, VerticalAlignment = VerticalAlignment.Center }; DockPanel.SetDock(use, Dock.Right); use.Items.Add(new ComboBoxItem { Content = "Not used" });
        foreach (var t in _m.TexturesOf(BaseSet)) use.Items.Add(new ComboBoxItem { Content = $"{Kind(t)}, {SkinTextures.Nice(t.Materials[0])}", Tag = t.File });
        use.SelectedIndex = 0; System.Windows.Automation.AutomationProperties.SetName(use, "Use " + Path.GetFileName(file) + " as");
        use.SelectionChanged += (_, _) => { if ((use.SelectedItem as ComboBoxItem)?.Tag is string to) { _files[to] = file; _byHand.Add(to); _lost.Remove(file); Dispatcher.BeginInvoke(Draw); } };
        return new DockPanel { Margin = new Thickness(6, 3, 6, 3), Children = { img, use, new TextBlock { Text = Path.GetFileName(file), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 12, 0), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = file } } };
    }


    private UIElement Row(SkinTexture t)
    {
            _files.TryGetValue(t.File, out var chosen);
            var img = new Image { Width = 40, Height = 40 }; _ = Load(img, chosen ?? _m.FullPath(t.File));
            var choose = new Button { Content = "Select…" }; choose.Click += (_, _) => { var d = new OpenFileDialog { Filter = "DDS textures|*.dds" }; if (d.ShowDialog(this) == true) { _files[t.File] = d.FileName; _byHand.Add(t.File); Draw(); } };
            var clear = new Button { Content = "Clear", Margin = new Thickness(4, 0, 0, 0), Visibility = chosen == null ? Visibility.Hidden : Visibility.Visible }; clear.Click += (_, _) => { _files.Remove(t.File); _byHand.Remove(t.File); Draw(); };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { choose, clear } }; DockPanel.SetDock(buttons, Dock.Right); DockPanel.SetDock(img, Dock.Left);
            var kind = new TextBlock { Text = Kind(t), Width = 76, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), ToolTip = string.Join("\n", t.Materials) }; DockPanel.SetDock(kind, Dock.Left);
            // What is new stands out by weight; what stays is quieter.
            var file = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 12, 0), TextWrapping = TextWrapping.Wrap, Text = chosen == null ? SkinTextures.Untagged(Path.GetFileName(t.File)) : Path.GetFileName(chosen) + Warning(chosen),
                FontWeight = chosen == null ? FontWeights.Normal : FontWeights.Bold, Foreground = (Brush)FindResource(chosen == null ? "Dim" : "Ink"), ToolTip = chosen ?? "Unchanged, from the base skin" };
            return new DockPanel { Margin = new Thickness(6, 3, 6, 3), Children = { img, kind, buttons, file } };
    }
    private async Task Load(Image img, string path) => img.Source = await _ws.Image(path, 128);

    private static string? Problem(string path)
    {
        try { var i = Dds.ReadInfo(path); return i.Format == DdsFormat.Unknown ? $"{Path.GetFileName(path)} has an unsupported format ({i.FormatName}). Use BC7 or DXT5." : i.Width % 4 != 0 || i.Height % 4 != 0 ? $"{Path.GetFileName(path)} is {i.Width} x {i.Height}. Width and height must be multiples of 4." : null; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { return e.Message; }
    }
    private static string Warning(string path) { try { return Dds.ReadInfo(path).Mips == 1 ? " (no mipmaps)" : ""; } catch (Exception e) when (e is IOException or InvalidDataException) { return ""; } }
    /// <summary>Names the painted parts that keep the look of the skin this one is based on; easy to miss otherwise.</summary>
    private string Inherited()
    {
        var kept = _m.TexturesOf(BaseSet).Where(t => t.Slot == 0 && !_files.ContainsKey(t.File)).Select(t => t.Materials.FirstOrDefault(SkinTextures.IsPaint)).Where(p => p != null).Select(p => SkinTextures.Nice(p!)).Distinct().ToList();
        return kept.Count == 0 ? "" : $"Albedo from skin {BaseSet + 1} is used for: {string.Join(", ", kept)}.";
    }
    private void Check()
    {
        var problem = _files.Values.Select(Problem).FirstOrDefault(p => p != null);
        _note.Text = problem ?? (_files.Count == 0 ? "Select at least one texture." : SkinName.Length == 0 ? "Enter a name." : Inherited());
        _ok.IsEnabled = problem == null && _files.Count > 0 && SkinName.Length > 0;
    }
}

public sealed class RemoveDialog : AppWindow
{
    private readonly SkinCombo _stand;
    public int StandIn => _stand.Slot;

    public RemoveDialog(Workspace ws, ModelFolder m, int set, List<SkinUse> uses, List<string> unread, IReadOnlyList<int> unsaved, bool running)
    {
        Title = $"Remove skin {set + 1} of {m.Label}"; Width = 460; SizeToContent = SizeToContent.Height; MaxHeight = 720; ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var st = ws.Editor.StateOf(m); var mine = uses.Where(u => u.Squadron.Uses(set)).ToList();
        _stand = new SkinCombo(ws, m, set); System.Windows.Automation.AutomationProperties.SetName(_stand, "Replacement skin");
        bool goes = !running && m.CannotAddReason == null && set == m.SetCount - 1 && set >= (st?.StockCount ?? m.SetCount) && mine.Count == 0 && unread.Count == 0 && unsaved.Count == 0;
        TextBlock T(string s, double top = 12) => new() { Text = s, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };
        var p = new StackPanel { Margin = new Thickness(14) };
        p.Children.Add(T(goes ? "This is the last slot and no squadron uses it. The slot will be deleted."
            : $"Slot {set + 1} is kept, so other skin numbers do not change. The next added skin uses this slot.", 0));
        if (!goes) { p.Children.Add(T("Replacement skin until then")); _stand.Margin = new Thickness(0, 4, 0, 0); p.Children.Add(_stand); }
        if (mine.Count > 0)
        {
            p.Children.Add(T($"Used by {mine.Count} squadron{(mine.Count == 1 ? "" : "s")}:"));
            p.Children.Add(new ScrollViewer { MaxHeight = 200, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 4, 0, 0), Content = new TextBlock { Foreground = (Brush)FindResource("Dim"),
                Text = string.Join("\n", mine.GroupBy(u => u.File).Select(g => $"{Path.GetFileName(g.Key)}: {string.Join(", ", g.Select(u => u.Squadron.Number))}")) } });
        }
        if (unsaved.Count > 0) p.Children.Add(T($"Unsaved assignment: squadron {string.Join(", ", unsaved)}."));
        if (unread.Count > 0) p.Children.Add(T($"{unread.Count} campaign file{(unread.Count == 1 ? "" : "s")} could not be read. The slot is kept."));
        var ok = new Button { Content = "Remove", MinWidth = 80, IsDefault = true, Style = (Style)FindResource("Default"), Margin = new Thickness(4, 0, 0, 0) }; ok.Click += (_, _) => DialogResult = true;
        p.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0), Children = { new Button { Content = "Cancel", MinWidth = 80, IsCancel = true }, ok } });
        Content = p;
    }
}

/// <summary>Chooses which backups to delete. What nobody needs any more is ticked; what costs an undo is not.</summary>
public sealed class CleanupDialog : AppWindow
{
    private readonly List<BackupEntry> _all; private readonly IReadOnlyList<Leftover> _old; private readonly bool _running;
    private readonly CheckBox _undone = new() { IsChecked = true }, _textures = new(), _left = new(); private readonly ComboBox _age = new() { Width = 150 };
    private readonly TextBlock _total = new() { VerticalAlignment = VerticalAlignment.Center }; private readonly Button _delete = new() { Content = "Delete", MinWidth = 80, Margin = new Thickness(4, 0, 0, 0) };
    public IReadOnlyList<BackupEntry> Chosen { get; private set; } = Array.Empty<BackupEntry>();
    public IReadOnlyList<Leftover> ChosenLeftovers { get; private set; } = Array.Empty<Leftover>();

    public static string Text(long bytes) => bytes >= 1_000_000_000 ? $"{bytes / 1e9:0.0} GB" : bytes >= 1_000_000 ? $"{bytes / 1e6:0} MB" : bytes > 0 ? "< 1 MB" : "";

    /// <param name="old">Textures no skin uses that are still in the BMS folder.</param>
    public CleanupDialog(BackupStore store, IReadOnlyList<Leftover> old, bool running)
    {
        _old = old; _running = running;
        _all = store.List().Where(e => BackupStore.Cleanable(e) > 0).ToList();
        Title = "Clean up backups"; Width = 470; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        foreach (var (text, days) in new[] { ("Any age", 0), ("Older than 7 days", 7), ("Older than 30 days", 30), ("Older than 90 days", 90) }) _age.Items.Add(new ComboBoxItem { Content = text, Tag = days });
        _age.SelectedIndex = 0; System.Windows.Automation.AutomationProperties.SetName(_age, "Age");
        System.Windows.Automation.AutomationProperties.SetName(_undone, "Undone changes"); System.Windows.Automation.AutomationProperties.SetName(_textures, "Textures of removed and replaced skins"); System.Windows.Automation.AutomationProperties.SetName(_left, "Old textures in the BMS folder");
        _age.SelectionChanged += (_, _) => Count(); foreach (var box in new[] { _undone, _textures, _left }) { box.Checked += (_, _) => Count(); box.Unchecked += (_, _) => Count(); }
        _delete.Click += (_, _) => { Chosen = Pick(); ChosenLeftovers = PickOld(); DialogResult = true; };
        // Deleting is final, so Enter does not do it.
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { new Button { Content = "Cancel", MinWidth = 80, IsCancel = true, IsDefault = true }, _delete } }; DockPanel.SetDock(buttons, Dock.Right);
        Content = new StackPanel { Margin = new Thickness(14), Children = { _undone, _textures, _left,
            new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(26, 8, 0, 0), Children = { new TextBlock { Text = "Age", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) }, _age } },
            new DockPanel { Margin = new Thickness(0, 18, 0, 0), Children = { buttons, _total } } } };
        Count();
    }

    private bool IsOfAge(DateTime when) { int days = (int)((ComboBoxItem)_age.SelectedItem).Tag; return days == 0 || when < DateTime.Now.AddDays(-days); }
    private IEnumerable<BackupEntry> OfAge() => _all.Where(e => IsOfAge(e.Manifest.When));
    private List<Leftover> OldOfAge() => _old.Where(o => IsOfAge(o.LastChange)).ToList();
    private List<Leftover> PickOld() => _left is { IsEnabled: true, IsChecked: true } ? OldOfAge() : new();
    private List<BackupEntry> Pick() => OfAge().Where(e => (e.Manifest.Status == "undone" ? _undone : _textures) is { IsEnabled: true, IsChecked: true }).ToList();

    private void Count()
    {
        void Show(CheckBox box, bool undone, string title, string effect)
        {
            var some = OfAge().Where(e => e.Manifest.Status == "undone" == undone).ToList();
            Fill(box, some.Count, some.Count.ToString(), some.Sum(BackupStore.Cleanable), title, effect);
        }
        void Fill(CheckBox box, int count, string counted, long size, string title, string effect)
        {
            box.IsEnabled = count > 0;
            box.Content = new StackPanel { Children = { new TextBlock { Text = count == 0 ? $"{title}: none" : $"{title}: {counted}, {Text(size)}" }, new TextBlock { Text = effect, Foreground = (Brush)FindResource("Dim"), TextWrapping = TextWrapping.Wrap } } };
        }
        Show(_undone, true, "Undone changes", "Not needed any more.");
        Show(_textures, false, "Textures of removed and replaced skins", "These changes, and older ones to the same aircraft, can no longer be undone. Installed skins are not affected.");
        // Only there when a skin was changed in 2D; everybody else has nothing to read about it.
        var old = OldOfAge(); int files = old.Sum(o => o.Files.Count); _left.Visibility = _old.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Fill(_left, files, $"{files} file{(files == 1 ? "" : "s")}", old.Sum(o => o.Size), "Old textures in the BMS folder", _running ? "BMS may still use them. Close it to delete them."
            : "Left from skins changed while BMS was running. All changes so far to the same aircraft can no longer be undone. Installed skins are not affected.");
        if (_running) _left.IsEnabled = false;
        long total = Pick().Sum(BackupStore.Cleanable) + PickOld().Sum(o => o.Size); _total.Text = total > 0 ? $"Frees {Text(total)}" : "Nothing selected"; _delete.IsEnabled = total > 0;
    }
}
