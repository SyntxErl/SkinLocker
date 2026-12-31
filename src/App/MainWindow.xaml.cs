using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using BmsSkins.Core;
using Microsoft.Win32;
namespace SkinLocker;

public sealed record AircraftRow(string Family, Aircraft Aircraft, int Count);
public sealed record CampaignChoice(string Name, string Kind);
public sealed record HistoryRow(BackupEntry Entry, string When, string Title, string Size, string State);

public sealed class SquadronRow : INotifyPropertyChanged
{
    private ImageSource? _image;
    public required Squadron Source { get; init; }
    public required string Team { get; init; }
    public required int Skin { get; init; }
    public required string SkinText { get; init; }
    public int Number => Source.Number;
    public string Aircraft => Source.Aircraft.Name;
    public required bool Changed { get; init; }
    public string Flights => Source.Flights.Count == 0 ? "" : Source.Flights.Count.ToString();
    /// <summary>The squadron and all its planned flights wear the same skin.</summary>
    public bool Uniform => Changed || Source.FlightsThatDiffer(Source.Skin) == 0;
    public FontWeight Weight => Changed ? FontWeights.Bold : FontWeights.Normal;
    public string Label => $"Squadron {Number}, {Team}, {Aircraft}, Skin {SkinText}";
    public ImageSource? Image { get => _image; set { _image = value; PropertyChanged?.Invoke(this, new(nameof(Image))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class MainWindow : AppWindow
{
    private readonly Workspace _ws;
    private ModelFolder? _model, _pickModel;
    private Aircraft? _shown; // the aircraft on the Skins page, also while a search hides it from the list
    private int _load, _rowLoad; // identify the newest load, so slower older ones drop their results
    private Action? _banner;
    private CampaignFile? _campaign;
    private readonly Dictionary<int, int> _pending = new();
    private readonly Dictionary<string, ModelFolder?> _models = new();
    private bool _updating;
    private GameState _game;
    private bool _running => _game != GameState.Closed;
    private readonly Stack<Dictionary<int, int>> _steps = new(); // squadron choices before each step, for Ctrl+Z
    private (string ModelId, int Slot)? _offer; // the skin the user came with from the Skins page
    private Func<Task>? _statusUndo;
    private (string Column, bool Down) _sort = ("Aircraft", false);

    public MainWindow(Workspace ws)
    {
        InitializeComponent(); _ws = ws;
        SizeSlider.Value = Math.Clamp(_ws.Settings.ThumbnailSize, SkinSheet.Smallest, SkinSheet.Largest);
        Viewer.ThumbnailChanged += async () => { if (_model != null) await Sheet.Show(_ws, _model, Sheet.Current?.Slot, true); _pickModel = null; };
        Sheet.KeyDown += async (_, e) => { if (e.Key == Key.Delete && RemoveButton.IsEnabled) await RemoveCurrent(); };
        var menu = new ContextMenu(); void Item(string text, Func<Task> act) { var i = new MenuItem { Header = text }; i.Click += async (_, _) => await act(); menu.Items.Add(i); }
        Item("Assign to squadron…", () => { GiveToSquadrons(this, new RoutedEventArgs()); return Task.CompletedTask; }); Item("Replace…", () => EditSkin(Sheet.Current?.Slot)); Item("Remove…", RemoveCurrent);
        var look = new MenuItem { Header = "Show in texture viewer" }; look.Click += async (_, _) => { if (_pickModel != null && (_menuTile ?? PickSheet.Current) is { } t) await OpenInViewer(_pickModel.Id, t.Slot); };
        Item("Open texture folder", () => { OpenTextureFolder(this, new RoutedEventArgs()); return Task.CompletedTask; });
        PickSheet.ContextMenu = new ContextMenu { Items = { look } };
        menu.Opened += (_, _) => { ((MenuItem)menu.Items[0]).IsEnabled = GiveButton.IsEnabled; ((MenuItem)menu.Items[1]).IsEnabled = ReplaceButton.IsEnabled; ((MenuItem)menu.Items[2]).IsEnabled = RemoveButton.IsEnabled; }; Sheet.ContextMenu = menu;
        Loaded += async (_, _) => await Run("Loading BMS data…", async () =>
        {
            await Recover(); await LoadGame();
            if (_ws.Settings.CampaignFile is { } last && File.Exists(last) && _ws.Theater != null && last.StartsWith(_ws.Theater.CampaignDir, StringComparison.OrdinalIgnoreCase)) await OpenFile(last);
        });
        Closing += (_, e) => { e.Cancel = !MayLeaveCampaign(); if (!e.Cancel) { _ws.Settings.ThumbnailSize = Math.Round(SizeSlider.Value); _ws.Settings.Aircraft = _model?.Id; _ws.Settings.CampaignFile = _campaign?.Path; _ws.SaveSettings(); } };
        TabSkins.IsChecked = true; ShowActions();
        Activated += async (_, _) => { await WatchGame(); await CatchUp(); }; // coming back from BMS, the state is right at once
        var watch = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) }; watch.Tick += async (_, _) => await WatchGame(); watch.Start(); _ = WatchGame();
    }

    /// <summary>Says up front what can be changed while BMS runs, instead of after the work is done.</summary>
    private async Task WatchGame()
    {
        var now = await Task.Run(GameGuard.State); if (now == _game) return;
        if (now == GameState.In3D) Say(""); // what was said about the next flight is over
        _game = now; if (!_running && Root.IsEnabled) await Recover(); ShowGameNote(); ShowActions(); ShowSaveButtons(); ShowUndoButton();
    }
    private void ShowGameNote()
    {
        // Only what matters on the page in view, in one short line.
        GameNote.Text = _game switch
        {
            GameState.Closed => "",
            _ when TabCampaign.IsChecked == true => "Falcon BMS is running. Close it to save squadrons.",
            _ when TabHistory.IsChecked == true => "Falcon BMS is running. Close it to undo changes.",
            GameState.Menus => "Falcon BMS is in 2D. Skins you change now show on your next flight.",
            GameState.In3D => "Falcon BMS is in 3D. Go back to 2D to change skins.",
            _ => "Falcon BMS is running. Close it to change skins.",
        };
        GameNote.Visibility = _running ? Visibility.Visible : Visibility.Collapsed;
    }
    /// <summary>Tells when a change can be seen, for a BMS that is running.</summary>
    private string NextFlight => _game == GameState.Menus ? " It shows on your next flight." : "";

    /// <summary>Rolls back a change that was cut short. The rest of the program works without it, so a failure is only reported.</summary>
    private async Task Recover()
    {
        // The game may have the files open; WatchGame comes back here once it is closed.
        var (done, failed) = await Task.Run(() => GameGuard.IsRunning() ? (0, new List<string>()) : (_ws.Store.RecoverInterrupted(out var f), f));
        if (done > 0) MessageBox.Show(this, "The last operation was interrupted. All files were restored from backup.", Title);
        if (failed.Count > 0) MessageBox.Show(this, "An interrupted change could not be rolled back. SkinLocker tries again at the next start.\n\n" + string.Join("\n", failed), Title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>After BMS or another program wrote the open file, reads it again and keeps the choices not saved yet.</summary>
    private async Task CatchUp()
    {
        if (_campaign is not { } old || !Root.IsEnabled || !File.Exists(old.Path)) return;
        try { if (await Task.Run(old.IsUnchangedOnDisk) || _campaign != old) return; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        var chosen = _pending.Join(old.Squadrons, p => p.Key, q => q.Offset, (p, q) => (q.CampId, q.Aircraft.ModelId, Skin: p.Value)).ToList();
        try { var db = _ws.Db(_ws.Theater!); _campaign = await Task.Run(() => CampaignFile.Load(old.Path, db)); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { return; } // still being written; the next visit tries again
        _pending.Clear(); _steps.Clear();
        foreach (var c in chosen) if (_campaign.Squadrons.FirstOrDefault(q => q.CampId == c.CampId && q.Aircraft.ModelId == c.ModelId) is { } q && !Wears(q, c.Skin)) _pending[q.Offset] = c.Skin;
        ShowSquadrons(); Say($"{Path.GetFileName(old.Path)} was changed by another program and reloaded." + (_pending.Count > 0 ? " Unsaved assignments are kept." : ""));
    }

    /// <summary>Runs work with the window blocked and turns failures into a message.</summary>
    private async Task<bool> Run(string text, Func<Task> work)
    {
        Root.IsEnabled = false; bool done = false; Cursor = Cursors.Wait;
        // Quick work finishes before anyone could read a message, so the cover waits a moment.
        _ = Task.Delay(300).ContinueWith(_ => Dispatcher.Invoke(() => { if (!done) { BusyText.Text = text; Busy.Visibility = Visibility.Visible; } }));
        try { await work(); return true; }
        catch (Exception e)
        {
            done = true; Busy.Visibility = Visibility.Collapsed; Cursor = null;
            var hint = e is UnauthorizedAccessException ? "\n\nAccess denied. Check folder permissions or run as administrator." : "";
            MessageBox.Show(this, e.Message + hint, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        finally { done = true; Busy.Visibility = Visibility.Collapsed; Root.IsEnabled = true; Cursor = null; }
    }

    /// <summary>Says what just happened, with the way back and the likely next step right beside it.</summary>
    private void Say(string text, Func<Task>? undo = null, bool offerSquadrons = false)
    {
        StatusText.Text = text; _statusUndo = undo;
        StatusUndo.Visibility = undo != null ? Visibility.Visible : Visibility.Collapsed; StatusNext.Visibility = offerSquadrons ? Visibility.Visible : Visibility.Collapsed;
    }
    private async void UndoStatus(object s, RoutedEventArgs e) { if (_statusUndo is { } undo) await undo(); }
    private Task UndoNewest() => _running && _ws.Editor.CanTakeBack ? TakeBack() : _ws.Store.List().FirstOrDefault(h => h.Manifest.Status == "done") is { } last ? Undo(last, false) : Task.CompletedTask;

    /// <summary>Undo while BMS shows its menus.</summary>
    private async Task TakeBack()
    {
        bool ok = await Run("Undoing…", () => Task.Run(_ws.Editor.TakeBack));
        await SkinsChanged(null); if (ok) Say(_game == GameState.Menus ? "Undone. The old skin shows on your next flight." : "Undone.");
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (Keyboard.Modifiers != ModifierKeys.Control || !Root.IsEnabled) return;
        bool typing = Keyboard.FocusedElement is TextBox { CanUndo: true };
        switch (e.Key)
        {
            case Key.F: var box = TabCampaign.IsChecked == true ? SquadronFilter : Search; if (TabHistory.IsChecked == true) TabSkins.IsChecked = true; box.Focus(); box.SelectAll(); break;
            case Key.S when SaveCampaign.IsEnabled: SaveCampaignFile(this, e); break;
            case Key.O when TabCampaign.IsChecked == true: OpenCampaign(this, e); break;
            // Undo the last thing done here: on the Squadrons page that is a choice, elsewhere a change to the game.
            case Key.Z when !typing && TabCampaign.IsChecked == true && _steps.Count > 0: StepBack(); break;
            case Key.Z when !typing: UndoLast(); break;
            default: return;
        }
        e.Handled = true;
    }

    private void SearchKey(object s, KeyEventArgs e) { if (e.Key == Key.Escape && s is TextBox { Text.Length: > 0 } box) { box.Text = ""; e.Handled = true; } }

    // ---- game and theater ----

    private async Task LoadGame()
    {
        if (_ws.Game == null) { ShowBanner("Falcon BMS 4.38 not found.", "Select folder…", () => PickFolder(this, new RoutedEventArgs())); return; }
        FolderText.Text = _ws.Game.BaseDir; FolderButton.ToolTip = $"{_ws.Game.BaseDir}\nClick to change";
        // An add-on that is damaged or half removed must not keep the program from starting.
        string? broken = null; var first = _ws.Game.Theaters[0];
        if (_ws.Theater != first) try { var t = _ws.Theater!; await Task.Run(() => _ws.Db(t)); } catch (Exception e) { broken = $"{_ws.Theater!.Name} could not be loaded: {e.Message}"; _ws.Theater = first; }
        _updating = true; TheaterBox.ItemsSource = _ws.Game.Theaters; TheaterBox.SelectedItem = _ws.Theater; _updating = false;
        await LoadTheater();
        if (broken != null) Say(broken); else if (GameInstall.IsNewer(_ws.Game.BaseDir)) Say($"SkinLocker was made for Falcon BMS {GameInstall.Made}. It has not been tested with {GameInstall.VersionOf(_ws.Game.BaseDir)}.");
    }

    private async Task LoadTheater()
    {
        var t = _ws.Theater!;
        await Task.Run(() => _ws.Db(t));
        _models.Clear(); _offer = null; _pickModel = null; _shown = null; ShowAircraft();
        if (AircraftList.SelectedItem == null && AircraftList.Items.Count > 0) AircraftList.SelectedIndex = 0; else await ShowModel(0);
        _campaign = null; _pending.Clear(); _steps.Clear();
        var files = GameInstall.CampaignFiles(t).Select(f => new CampaignChoice(Path.GetFileName(f), Path.GetExtension(f).ToLowerInvariant() switch { ".cam" => "Campaigns", ".tac" => "Tactical engagements (TE)", _ => "Training" }))
            .OrderBy(f => f.Kind, StringComparer.Ordinal).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var view = new System.Windows.Data.ListCollectionView(files); view.GroupDescriptions!.Add(new System.Windows.Data.PropertyGroupDescription(nameof(CampaignChoice.Kind)));
        _updating = true; FileBox.ItemsSource = view; FileBox.SelectedIndex = -1; _updating = false;
        ShowSquadrons();
        await CheckForReset();
    }

    private async Task CheckForReset()
    {
        var t = _ws.Theater!; var db = _ws.Db(t);
        var reset = await Task.Run(() => db.Aircraft.Where(a => _ws.Editor.NeedsReapply(t.ModelsRoot, a.ModelId)).ToList());
        if (reset.Count == 0) { Banner.Visibility = Visibility.Collapsed; return; }
        ShowBanner($"BMS or another program changed the files of aircraft with added skins: {string.Join(", ", reset.Select(a => a.Name))}.", "Restore skins", async () =>
        {
            var lost = new List<(Aircraft Aircraft, string Why)>(); Say("");
            bool ok = await Run("Restoring skins…", () => Task.Run(() => { foreach (var a in reset) try { _ws.Editor.Reapply(t.ModelsRoot, a.ModelId, a.Name); } catch (CannotReapplyException e) { lost.Add((a, e.Message)); } }));
            // Without this way out the aircraft could never be changed again.
            if (ok && lost.Count > 0 && MessageBox.Show(this, "These skins cannot be restored:\n\n" + string.Join("\n", lost.Select(l => $"{l.Aircraft.Name}: {l.Why}")) + "\n\nDrop them from SkinLocker's list? You can then add skins to these aircraft again. No game files are deleted.", Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
                if (await Run("Saving…", () => Task.Run(() => { foreach (var l in lost) _ws.Editor.Forget(t.ModelsRoot, l.Aircraft.ModelId, l.Aircraft.Name); }))) Say("Dropped the list of added skins.", UndoNewest);
            if (ok && lost.Count == 0) Say("Skins restored to their slots.");
            await SkinsChanged(null); await CheckForReset();
        });
    }

    private void ShowBanner(string text, string button, Action action) { BannerText.Text = text; BannerButton.Content = button; _banner = action; Banner.Visibility = Visibility.Visible; }
    private void BannerAction(object s, RoutedEventArgs e) => _banner?.Invoke();

    private async void PickFolder(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog { Title = "Falcon BMS 4.38 folder", InitialDirectory = _ws.Game?.BaseDir ?? "" };
        if (d.ShowDialog(this) != true || !MayLeaveCampaign()) return;
        await Run("Loading BMS data…", async () => { _ws.OpenGame(d.FolderName); Banner.Visibility = Visibility.Collapsed; await LoadGame(); });
    }

    private async void TheaterChanged(object s, SelectionChangedEventArgs e)
    {
        if (_updating || TheaterBox.SelectedItem is not Theater t || t == _ws.Theater) return;
        if (!MayLeaveCampaign()) { _updating = true; TheaterBox.SelectedItem = _ws.Theater; _updating = false; return; }
        await Run("Loading BMS data…", async () =>
        {
            await Task.Run(() => _ws.Db(t)); // if this fails, the theater before stays open
            _ws.Theater = t; _ws.Settings.Theater = t.Name; _ws.SaveSettings(); await LoadTheater();
        });
        _updating = true; TheaterBox.SelectedItem = _ws.Theater; _updating = false;
    }

    private void ShowTab(object s, RoutedEventArgs e)
    {
        SkinsPage.Visibility = s == TabSkins ? Visibility.Visible : Visibility.Collapsed;
        CampaignPage.Visibility = s == TabCampaign ? Visibility.Visible : Visibility.Collapsed;
        HistoryPage.Visibility = s == TabHistory ? Visibility.Visible : Visibility.Collapsed;
        ShowGameNote();
        if (s == TabHistory) ShowHistory();
        if (s == TabCampaign && _ws.Theater != null) ShowSquadrons();
    }

    // ---- skins ----

    private void ShowAircraft()
    {
        if (_ws.Theater is not { } t) return;
        var keep = (AircraftList.SelectedItem as AircraftRow)?.Aircraft.ModelId ?? _shown?.ModelId ?? _model?.Id ?? _ws.Settings.Aircraft;
        var rows = AircraftFamily.Group(_ws.Db(t).Aircraft).Where(x => BmsSkins.Core.Search.Matches(x.Aircraft.Name, Search.Text)).Select(x => new AircraftRow(x.Family, x.Aircraft, ModelFolder.ReadSetCount(t.ModelsRoot, x.Aircraft.ModelId))).ToList();
        var view = new System.Windows.Data.ListCollectionView(rows); view.GroupDescriptions!.Add(new System.Windows.Data.PropertyGroupDescription(nameof(AircraftRow.Family)));
        _updating = true; AircraftList.ItemsSource = view; AircraftList.SelectedItem = rows.FirstOrDefault(a => a.Aircraft.ModelId == keep); _updating = false;
        AircraftHint.Text = rows.Count > 0 ? "" : "No aircraft found.\nPress Esc to clear.";
        if (AircraftList.SelectedItem != null) AircraftList.ScrollIntoView(AircraftList.SelectedItem);
    }
    private void SearchChanged(object s, TextChangedEventArgs e) => ShowAircraft();
    private async void AircraftChanged(object s, SelectionChangedEventArgs e) { if (!_updating && AircraftList.SelectedItem != null) await ShowModel(0); }

    private async Task ShowModel(int select)
    {
        if (_ws.Theater == null) return;
        if (((AircraftList.SelectedItem as AircraftRow)?.Aircraft ?? _shown) is not { } a)
        {
            _load++; _model = null; AircraftTitle.Text = ""; AircraftNote.Visibility = Visibility.Collapsed; await Sheet.Show(_ws, null, null, true); await Viewer.Show(_ws, null, 0); ShowActions(); ShowUse(); return;
        }
        _shown = a; int mine = ++_load; AircraftTitle.Text = a.Name; string? note; ModelFolder? m = null;
        try { m = await Task.Run(() => ModelFolder.Load(_ws.Theater.ModelsRoot, a.ModelId)); m.Label = a.Name; note = m.CannotEditReason ?? m.CannotAddReason; }
        catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException) { note = e.Message; }
        if (mine != _load) return;
        _model = m; AircraftNote.Text = note; AircraftNote.Visibility = note == null ? Visibility.Collapsed : Visibility.Visible;
        await Sheet.Show(_ws, m, m == null ? null : Math.Clamp(select, 0, m.SetCount - 1), true);
    }

    private async void SkinSelected(object s, SelectionChangedEventArgs e)
    {
        ShowActions(); ShowUse();
        if (Sheet.Current is { } t && _model != null) await Viewer.Show(_ws, _model, t.Slot);
        else if (_model?.CannotEditReason != null || _model == null) await Viewer.Show(_ws, null, 0);
    }

    private void ShowActions()
    {
        var t = Sheet.Current; bool ok = _model != null && _model.CannotEditReason == null; GiveButton.IsEnabled = ok && t is { Empty: false }; FolderOpenButton.IsEnabled = _model != null; ok &= _game is GameState.Closed or GameState.Menus;
        bool hasEmpty = Sheet.Items.OfType<SkinTile>().Any(x => x.Empty);
        AddButton.IsEnabled = ok && (hasEmpty || !_running && _model!.CannotAddReason == null); // BMS reads the number of skins only when it starts
        AddButton.ToolTip = _running && !AddButton.IsEnabled && _model != null ? _game switch { GameState.Menus => "Close Falcon BMS to add a skin. Replace… works now.", GameState.In3D => "Go back to 2D first.", _ => "Close Falcon BMS first." } : "Add a new skin. You can also drop DDS files, a folder or a zip here";
        ReplaceButton.IsEnabled = ok && t != null; RemoveButton.IsEnabled = ok && t is { Empty: false } && Sheet.Items.OfType<SkinTile>().Count(x => !x.Empty) > 1; // one has to take its place
        var rough = _model != null && t is { Empty: false } && t.Slot < _model.SetCount ? _model.GlassRoughness(t.Slot) : null;
        GlassBox.Visibility = rough == null ? Visibility.Collapsed : Visibility.Visible; GlassBox.IsChecked = rough == true; GlassBox.IsEnabled = ok;
    }

    /// <summary>Which squadrons of the open campaign file wear the selected skin, choices not saved included.</summary>
    private void ShowUse()
    {
        if (_campaign == null || _model == null || Sheet.Current is not { } t) { UseNote.Text = ""; return; }
        var who = _campaign.Squadrons.Where(q => q.Aircraft.ModelId == _model.Id && (Skin(q) == t.Slot || !_pending.ContainsKey(q.Offset) && q.Uses(t.Slot))).Select(q => q.Number).Order().ToList(); var file = Path.GetFileName(_campaign.Path);
        UseNote.Text = who.Count == 0 ? $"{file}: not used" : $"{file}: squadron {string.Join(", ", who)}";
    }
    /// <summary>Whether the squadron and every flight already planned for it wear a skin.</summary>
    private static bool Wears(Squadron q, int slot) => q.Skin == slot && q.FlightsThatDiffer(slot) == 0;
    private int Skin(Squadron q) => _pending.TryGetValue(q.Offset, out var p) ? p : q.Skin;

    /// <summary>Opens the aircraft's folder in Explorer with the albedo of the selected skin highlighted.</summary>
    private void OpenTextureFolder(object s, RoutedEventArgs e)
    {
        if (_model is not { } m) return;
        // Some skins use textures of another aircraft's folder; only highlight a file that is really in this one.
        var file = Sheet.Current is { } t && m.CannotEditReason == null ? m.TexturesOf(t.Slot).Select(x => Path.GetFullPath(m.FullPath(x.File))).FirstOrDefault(f => File.Exists(f) && string.Equals(Path.GetDirectoryName(f), Path.GetFullPath(m.Dir), StringComparison.OrdinalIgnoreCase)) : null;
        Process.Start(new ProcessStartInfo("explorer.exe", file != null ? $"/select,\"{file}\"" : $"\"{Path.GetFullPath(m.Dir)}\"") { UseShellExecute = true });
    }

    /// <summary>Takes the selected skin along to the Squadrons page, so nothing has to be remembered on the way.</summary>
    private void GiveToSquadrons(object s, RoutedEventArgs e)
    {
        if (_model is not { } m || Sheet.Current is not { Empty: false } t) return;
        _offer = (m.Id, t.Slot); _pickModel = null; StatusNext.Visibility = Visibility.Collapsed; SquadronFilter.Text = m.Label; TabCampaign.IsChecked = true;
        SelectOnlyCandidate();
    }
    /// <summary>With one squadron to give the skin to there is nothing to choose.</summary>
    private void SelectOnlyCandidate() { if (_offer != null && SquadronList.Items.Count == 1) SquadronList.SelectedIndex = 0; else ShowPicker(); }

    private async Task SkinsChanged(int? select) { _models.Clear(); _pickModel = null; ShowAircraft(); await ShowModel(select ?? Sheet.Current?.Slot ?? 0); }
    private async void AddSkin(object s, RoutedEventArgs e) => await EditSkin(null);
    private async void ReplaceSkin(object s, RoutedEventArgs e) => await EditSkin(Sheet.Current?.Slot);
    private async void RemoveSkin(object s, RoutedEventArgs e) => await RemoveCurrent();

    // Not on Click: screen readers tick a box without clicking it. ShowActions sets the box as well, then it already matches the skin.
    private async void GlassChanged(object s, RoutedEventArgs e)
    {
        bool on = GlassBox.IsChecked == true;
        if (_model is not { } m || Sheet.Current is not { Empty: false } t || t.Slot >= m.SetCount || m.GlassRoughness(t.Slot) is not { } now || now == on) return;
        int at = t.Slot;
        bool done = await Run("Changing the glass…", () => Task.Run(() => _ws.Editor.SetGlassRoughness(m, at, on)));
        await SkinsChanged(at); // also puts the tick right after a failure
        if (done) Say($"Glass roughness is {(on ? "on" : "off")} for skin {at + 1} of {m.Label}." + NextFlight, UndoNewest);
    }

    private void SheetDragOver(object s, DragEventArgs e) { e.Effects = AddButton.IsEnabled && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; }
    private void SheetDrop(object s, DragEventArgs e)
    {
        if (AddButton.IsEnabled && e.Data.GetData(DataFormats.FileDrop) is string[] p) Dispatcher.BeginInvoke(async () => { Activate(); await EditSkin(null, p); }); // lets Explorer finish the drop first
    }

    private async Task EditSkin(int? slot, string[]? dropped = null)
    {
        if (_model is not { } m) return;
        var d = new SkinDialog(_ws, m, slot, dropped) { Owner = this };
        while (d.ShowDialog() == true)
        {
            // Read the controls here; the work below runs on another thread.
            var (name, from, files) = (d.SkinName, d.BaseSet, new Dictionary<string, string>(d.Files, StringComparer.OrdinalIgnoreCase)); int at = slot ?? 0;
            if (await Run("Copying textures…", () => Task.Run(() => { if (slot is { } i) _ws.Editor.Replace(m, i, name, files); else at = _ws.Editor.Add(m, name, from, files); })))
            {
                _ws.ClearScratch(); await SkinsChanged(at);
                Say((slot == null ? $"Added {name} to {m.Label} as skin {at + 1}." : $"Replaced skin {at + 1} of {m.Label} with {name}.") + NextFlight, UndoNewest, slot == null);
                return;
            }
            // It did not work: open the dialog again with everything still in it.
            d = new SkinDialog(_ws, m, slot) { Owner = this }; d.Restore(name, from, files);
        }
        _ws.ClearScratch();
    }

    private async Task RemoveCurrent()
    {
        if (_model is not { } m || Sheet.Current is not { } t) return;
        int set = t.Slot; List<SkinUse> uses = new(); List<string> unread = new();
        if (!await Run("Checking squadrons…", () => Task.Run(() => { uses = _ws.UsesOf(m.Id, out unread); }))) return;
        // Choices not saved yet count as use too, or they would end up pointing at nothing.
        var unsaved = _campaign?.Squadrons.Where(q => q.Aircraft.ModelId == m.Id && _pending.TryGetValue(q.Offset, out var p) && p == set).ToList() ?? new();
        var taken = _pending.Values.ToHashSet();
        var d = new RemoveDialog(_ws, m, set, uses, unread, unsaved.Select(q => q.Number).ToList(), _running) { Owner = this };
        if (d.ShowDialog() != true) return;
        int standIn = d.StandIn;
        // A file that could not be read might use the slot, so then no slot is given up.
        bool ok = await Run("Removing…", () => Task.Run(() => _ws.Editor.Remove(m, set, standIn, i => unread.Count > 0 || taken.Contains(i) || uses.Any(u => u.Squadron.Uses(i)))));
        await SkinsChanged(set);
        if (ok) Say($"Removed skin {set + 1} of {m.Label}." + NextFlight, UndoNewest);
    }

    // ---- squadrons ----

    private bool MayLeaveCampaign() => _pending.Count == 0 || MessageBox.Show(this, $"Discard unsaved changes to {Path.GetFileName(_campaign!.Path)}?", Title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    private async void FileChanged(object s, SelectionChangedEventArgs e)
    {
        if (!_updating && FileBox.SelectedItem is CampaignChoice f) await LoadCampaign(Path.Combine(_ws.Theater!.CampaignDir, f.Name));
    }
    /// <summary>Opens the list on the file in use. The headings are only measured after opening, so this waits for them.</summary>
    private void ShowSelectedFile(object? s, EventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        if (FileBox.SelectedItem != null && FileBox.ItemContainerGenerator.ContainerFromItem(FileBox.SelectedItem) is FrameworkElement row) row.BringIntoView();
    }, System.Windows.Threading.DispatcherPriority.ContextIdle);
    private async void OpenCampaign(object s, RoutedEventArgs e)
    {
        if (_ws.Theater == null) return;
        var d = new OpenFileDialog { Filter = "Campaigns, saves and missions|*.cam;*.tac;*.trn", InitialDirectory = _ws.Theater.CampaignDir };
        if (d.ShowDialog(this) == true) await LoadCampaign(d.FileName);
    }
    private async Task LoadCampaign(string path)
    {
        if (MayLeaveCampaign()) await Run("Loading squadrons…", () => OpenFile(path)); else ShowOpenFile();
    }
    private async Task OpenFile(string path)
    {
        try { var db = _ws.Db(_ws.Theater!); _campaign = await Task.Run(() => CampaignFile.Load(path, db)); _pending.Clear(); _steps.Clear(); }
        finally { ShowOpenFile(); if (_offer != null) SelectOnlyCandidate(); }
    }
    private void ShowOpenFile()
    {
        _updating = true; // show what is really open, also after a failure or when the user stayed
        FileBox.SelectedItem = _campaign != null && string.Equals(Path.GetDirectoryName(_campaign.Path), _ws.Theater!.CampaignDir, StringComparison.OrdinalIgnoreCase) ? FileBox.Items.OfType<CampaignChoice>().FirstOrDefault(c => c.Name.Equals(Path.GetFileName(_campaign.Path), StringComparison.OrdinalIgnoreCase)) : null;
        _updating = false; ShowSquadrons();
    }

    private ModelFolder? Model(string id)
    {
        if (_models.TryGetValue(id, out var m)) return m;
        try { m = ModelFolder.Load(_ws.Theater!.ModelsRoot, id); if (m.CannotEditReason != null) m = null; }
        catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException) { m = null; }
        return _models[id] = m;
    }

    private void FilterChanged(object s, TextChangedEventArgs e) => ShowSquadrons();
    private void SortSquadrons(object s, RoutedEventArgs e)
    {
        if ((e.OriginalSource as GridViewColumnHeader)?.Column?.Header is not string h) return;
        var c = h.TrimEnd(' ', '\u25B4', '\u25BE');
        _sort = (c, _sort.Column == c && !_sort.Down); ShowSquadrons();
    }

    private void ShowSaveButtons() { RevertCampaign.IsEnabled = _pending.Count > 0; SaveCampaign.IsEnabled = _pending.Count > 0 && !_running; }

    private void ShowSquadrons()
    {
        ShowSaveButtons(); ShowUse();
        if (_campaign == null || _ws.Theater == null) { SquadronList.ItemsSource = null; CampaignNote.Text = ""; SquadronHint.Text = "Select a campaign, TE or training file."; ShowUnsaved(); ShowPicker(); return; }
        var keep = SquadronList.SelectedItems.Cast<SquadronRow>().Select(r => r.Source.Offset).ToHashSet();
        var usable = _ws.Db(_ws.Theater).Aircraft.Select(a => a.ModelId).ToHashSet();
        var shown = _campaign.Squadrons.Where(q => usable.Contains(q.Aircraft.ModelId)).ToList();
        static string No(int skin) => skin < 0 ? "not set" : (skin + 1).ToString();
        var rows = shown.Select(q =>
        {
            int skin = _pending.TryGetValue(q.Offset, out var p) ? p : q.Skin;
            var name = Model(q.Aircraft.ModelId) is { } m && skin >= 0 ? _ws.SkinName(_ws.Editor.StateOf(m), skin) : "";
            bool changed = _pending.ContainsKey(q.Offset); int differ = q.FlightsThatDiffer(q.Skin); var flights = $"{differ} flight{(differ == 1 ? "" : "s")}";
            var detail = changed ? (skin != q.Skin ? $" (was {No(q.Skin)})" : $" (+ {flights})") : differ > 0 ? $" ({flights} differ{(differ == 1 ? "s" : "")})" : name.Length > 0 ? "  " + name : "";
            return new SquadronRow { Source = q, Team = _campaign.Team(q.Team), Skin = skin, Changed = changed, SkinText = No(skin) + detail };
        }).Where(r => BmsSkins.Core.Search.Matches($"{r.Number} {r.Team} {r.Aircraft} {r.SkinText}", SquadronFilter.Text));
        Func<SquadronRow, IComparable> key = _sort.Column switch { "Squadron" => r => r.Number, "Team" => r => r.Team, "Skin" => r => r.Skin, "Flights" => r => r.Source.Flights.Count, _ => r => r.Aircraft };
        var list = (_sort.Down ? rows.OrderByDescending(key) : rows.OrderBy(key)).ThenBy(r => r.Aircraft).ThenBy(r => r.Number).ToList();
        _updating = true; SquadronList.ItemsSource = list; foreach (var r in list.Where(r => keep.Contains(r.Source.Offset))) SquadronList.SelectedItems.Add(r); _updating = false;
        int hidden = _campaign.Squadrons.Count - shown.Count;
        CampaignNote.Text = (_pending.Count > 0 ? $"{_pending.Count} unsaved. " : "") + $"{shown.Count} squadron{(shown.Count == 1 ? "" : "s")}" + (hidden > 0 ? $", {hidden} hidden (unsupported aircraft)" : "");
        SquadronHint.Text = list.Count > 0 ? "" : shown.Count == 0 ? "No supported aircraft in this file." : "No squadrons found.\nPress Esc to clear.";
        ShowUnsaved(); ShowSortArrow(); ShowPicker(); _ = FillImages(list);
    }

    /// <summary>Keeps unsaved work in sight from every page.</summary>
    private void ShowUnsaved()
    {
        TabCampaign.Content = _pending.Count > 0 ? $"Squadrons ({_pending.Count} unsaved)" : "Squadrons";
        Title = _campaign != null ? $"{Path.GetFileName(_campaign.Path)}{(_pending.Count > 0 ? "*" : "")} - SkinLocker" : "SkinLocker";
    }

    private void ShowSortArrow()
    {
        foreach (var c in ((GridView)SquadronList.View).Columns)
        {
            var name = ((string)c.Header).TrimEnd(' ', '\u25B4', '\u25BE');
            c.Header = name == _sort.Column ? $"{name} {(_sort.Down ? '\u25BE' : '\u25B4')}" : name;
        }
    }

    private async Task FillImages(List<SquadronRow> rows)
    {
        int mine = ++_rowLoad;
        await Task.WhenAll(rows.Where(r => r.Skin >= 0).GroupBy(r => (r.Source.Aircraft.ModelId, r.Skin)).Select(async g =>
        {
            if (Model(g.Key.ModelId) is not { } m || g.Key.Skin >= m.SetCount) return;
            var b = await _ws.SkinImage(m, g.Key.Skin, 96); if (mine == _rowLoad) foreach (var r in g) r.Image = b;
        }));
    }

    private void SquadronsChanged(object s, SelectionChangedEventArgs e) { if (!_updating) ShowPicker(); }

    private int? _pickMark;
    private async void ShowPicker()
    {
        var sel = SquadronList.SelectedItems.Cast<SquadronRow>().ToList(); var kinds = sel.Select(r => r.Source.Aircraft.ModelId).Distinct().ToList();
        // Coming from the Skins page, the skin is already here and only the squadrons are missing.
        bool offered = sel.Count == 0 && _offer != null && _campaign != null;
        var m = offered ? Model(_offer!.Value.ModelId) : kinds.Count == 1 ? Model(kinds[0]) : null;
        int? mark = m != null && _offer?.ModelId == m.Id ? _offer.Value.Slot : null;
        PickTitle.Text = offered ? (SquadronList.Items.Count > 0 ? $"Select squadrons for skin {_offer!.Value.Slot + 1}" : "No squadron with this aircraft in this file") : sel.Count == 0 ? (_campaign == null ? "" : "Select a squadron")
            : kinds.Count > 1 ? "Selected squadrons must have the same aircraft" : (sel.Count == 1 ? $"Squadron {sel[0].Number}" : $"{sel.Count} squadrons") + $", {sel[0].Aircraft}" + (mark != null ? $": select skin {mark + 1}" : "");
        var skins = sel.Select(r => r.Skin).Distinct().ToList(); // Nothing is framed while flights still differ, so the skin can be picked to bring them in line.
        int? current = m != null && skins.Count == 1 && sel.All(r => r.Uniform) ? skins[0] : null;
        PickSheet.IsHitTestVisible = !offered;
        _updating = true;
        if (m != null && m == _pickModel && mark == _pickMark) { PickSheet.SelectedItem = PickSheet.Items.OfType<SkinTile>().FirstOrDefault(t => t.Slot == current); _updating = false; return; }
        _pickModel = m; _pickMark = mark; var filled = PickSheet.Show(_ws, m, current, false, mark); _updating = false;
        await filled;
    }

    private void SkinPicked(object s, SelectionChangedEventArgs e)
    {
        if (_updating || PickSheet.Current is not { } t || SquadronList.SelectedItems.Count == 0) return;
        _steps.Push(new(_pending));
        if (_offer?.Slot == t.Slot) _offer = null; // delivered
        foreach (var r in SquadronList.SelectedItems.Cast<SquadronRow>()) if (Wears(r.Source, t.Slot)) _pending.Remove(r.Source.Offset); else _pending[r.Source.Offset] = t.Slot;
        ShowSquadrons();
    }

    // The first click of a double-click assigns the skin. Whoever double-clicks only wants to look, so that is taken back.
    private Dictionary<int, int>? _beforeClick;
    private void PickMouseDown(object s, MouseButtonEventArgs e) { if (e.ClickCount == 1) _beforeClick = new(_pending); }
    // A right click opens the menu for the skin under it, without assigning that skin.
    private SkinTile? _menuTile;
    private void PickRightClick(object s, MouseButtonEventArgs e) { _menuTile = TileAt(e.OriginalSource); e.Handled = true; }
    private async void PickDoubleClick(object s, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || TileAt(e.OriginalSource) is not { } t || _pickModel is not { } m) return;
        if (_beforeClick != null && !(_beforeClick.Count == _pending.Count && _beforeClick.All(p => _pending.TryGetValue(p.Key, out var v) && v == p.Value))) StepBack();
        await OpenInViewer(m.Id, t.Slot);
    }
    private async void SquadronDoubleClick(object s, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && (e.OriginalSource as FrameworkElement)?.DataContext is SquadronRow r) await OpenInViewer(r.Source.Aircraft.ModelId, Math.Max(0, r.Skin));
    }
    /// <summary>Takes the last squadron choice back.</summary>
    private void StepBack() { if (_steps.Count == 0) return; var was = _steps.Pop(); _pending.Clear(); foreach (var p in was) _pending[p.Key] = p.Value; ShowSquadrons(); }
    private static SkinTile? TileAt(object source) => (source as FrameworkElement)?.DataContext as SkinTile;

    /// <summary>Shows a skin on the Skins page. Unsaved squadron changes stay as they are.</summary>
    private async Task OpenInViewer(string modelId, int slot)
    {
        if (Search.Text.Length > 0) Search.Text = "";
        if (AircraftList.Items.OfType<AircraftRow>().FirstOrDefault(a => a.Aircraft.ModelId == modelId) is not { } row) return;
        _updating = true; AircraftList.SelectedItem = row; _updating = false; AircraftList.ScrollIntoView(row);
        TabSkins.IsChecked = true; await ShowModel(slot);
        if (Sheet.SelectedItem != null) Sheet.ScrollIntoView(Sheet.SelectedItem);
    }

    private async void SaveCampaignFile(object s, RoutedEventArgs e)
    {
        var c = _campaign!; var changes = new Dictionary<int, int>(_pending); int flights = c.Squadrons.Where(q => changes.ContainsKey(q.Offset)).Sum(q => q.Flights.Count);
        bool ok = await Run("Saving…", async () =>
        {
            await Task.Run(() => Campaigns.Save(c, changes, _ws.Store, GameGuard.ThrowIfRunning));
            _pending.Clear(); _steps.Clear(); var db = _ws.Db(_ws.Theater!); _campaign = await Task.Run(() => CampaignFile.Load(c.Path, db));
        });
        ShowSquadrons(); if (ok) Say($"Saved {Path.GetFileName(c.Path)}, {changes.Count} squadron{(changes.Count == 1 ? "" : "s")}{(flights > 0 ? $" and {flights} flight{(flights == 1 ? "" : "s")}" : "")} changed.", UndoNewest);
    }
    private void DiscardCampaign(object s, RoutedEventArgs e)
    {
        int n = _pending.Count; _steps.Push(new(_pending)); _pending.Clear(); ShowSquadrons();
        Say($"Discarded {n} change{(n == 1 ? "" : "s")}.", () => { StepBack(); Say(""); return Task.CompletedTask; });
    }

    // ---- history ----

    private void ShowHistory()
    {
        var all = _ws.Store.List();
        HistoryList.ItemsSource = all.Select(h => new HistoryRow(h, h.Manifest.When.ToString("g"), h.Manifest.Title, CleanupDialog.Text(BackupStore.SizeOf(h)), h.Manifest.Status switch { "undone" => "undone", _ => _ws.Store.CanUndo(h, all) ? "" : "cannot be undone" })).ToList();
        long size = all.Sum(BackupStore.SizeOf); BackupNote.Text = size > 0 ? $"Backups: {CleanupDialog.Text(size)}" : ""; _ = OfferCleanup(all.Any(h => BackupStore.Cleanable(h) > 0));
        ShowUndoButton();
    }
    private async Task OfferCleanup(bool backups)
    {
        CleanButton.IsEnabled = backups; if (backups) return;
        if (await Task.Run(() => _ws.Leftovers().Count > 0)) CleanButton.IsEnabled = true;
    }
    private void HistorySelected(object s, SelectionChangedEventArgs e) => ShowUndoButton();
    private void ShowUndoButton()
    {
        var h = HistoryList.SelectedItem as HistoryRow; bool can = h != null && !_running && _ws.Store.CanUndo(h.Entry);
        int n = can ? _ws.Store.UndoChain(h!.Entry).Count : 1; UndoButton.IsEnabled = can; UndoButton.Content = n > 1 ? $"Undo {n} changes…" : "Undo…";
    }
    private async void UndoSelected(object s, RoutedEventArgs e) { if (HistoryList.SelectedItem is HistoryRow h) await Undo(h.Entry, true); }
    private async void UndoLast()
    {
        if (_running && _ws.Editor.CanTakeBack) { await TakeBack(); return; }
        if (_ws.Store.List().FirstOrDefault(h => h.Manifest.Status != "undone") is not { } last) return;
        if (_ws.Store.CanUndo(last)) await Undo(last, true); else Say("Undo is not available: the backup was deleted.");
    }

    private async void CleanUp(object s, RoutedEventArgs e)
    {
        var old = new List<Leftover>(); if (!await Run("Checking old textures…", () => Task.Run(() => { old = _ws.Leftovers(); }))) return;
        var d = new CleanupDialog(_ws.Store, old, _running) { Owner = this }; if (d.ShowDialog() != true) return;
        var chosen = d.Chosen; var left = d.ChosenLeftovers; long freed = 0;
        bool ok = await Run("Deleting…", () => Task.Run(() =>
        {
            foreach (var x in chosen) freed += _ws.Store.Clean(x);
            foreach (var x in left) freed += _ws.Editor.DeleteLeftovers(x.ModelsRoot, x.Id, _ws.AircraftName(x.ModelsRoot, x.Id));
        }));
        ShowHistory(); if (ok) Say($"Deleted {CleanupDialog.Text(freed)}.");
    }

    /// <param name="ask">False right after a change, when the button beside its message is question enough.</param>
    private async Task Undo(BackupEntry entry, bool ask)
    {
        IReadOnlyList<BackupEntry> chain = Array.Empty<BackupEntry>(); var stranded = new List<string>(); var lost = new List<LostSlots>();
        if (!await Run("Checking dependencies…", () => Task.Run(() =>
        {
            GameGuard.ThrowIfRunning(); chain = _ws.Store.UndoChain(entry); lost = Campaigns.SlotsLostBy(chain);
            var files = chain.SelectMany(c => c.Manifest.Changes).Select(c => c.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var l in lost.Where(l => string.Equals(l.ModelsRoot, _ws.Theater!.ModelsRoot, StringComparison.OrdinalIgnoreCase)))
                stranded.AddRange(_ws.UsesOf(l.ModelId, out _).Where(u => u.Squadron.HighestSlot >= l.Remaining && !files.Contains(u.File)).GroupBy(u => u.File).Select(g => $"{Path.GetFileName(g.Key)}: squadron {string.Join(", ", g.Select(u => u.Squadron.Number))}"));
        }))) return;
        var text = chain.Count > 1 ? $"Undo {chain.Count} changes? Newer changes depend on the selected one.\n\n" + string.Join("\n", chain.Select(c => c.Manifest.Title)) : $"Undo this change?\n\n{entry.Manifest.Title}";
        if (stranded.Count > 0) text += "\n\nThis removes a skin that is assigned to these squadrons. BMS will use skin 1 for them:\n\n" + string.Join("\n", stranded.Take(10)) + (stranded.Count > 10 ? $"\nand {stranded.Count - 10} more files" : "");
        if ((ask || chain.Count > 1 || stranded.Count > 0) && MessageBox.Show(this, text, "SkinLocker", MessageBoxButton.YesNo, stranded.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Question, stranded.Count > 0 ? MessageBoxResult.No : MessageBoxResult.Yes) != MessageBoxResult.Yes) return;
        // Choices for squadrons only have to go when this rewrites the very file they are for.
        bool reopen = _campaign != null && chain.Any(c => c.Manifest.Changes.Any(x => string.Equals(x.Path, _campaign.Path, StringComparison.OrdinalIgnoreCase)));
        if (reopen && !MayLeaveCampaign()) return;
        bool ok = await Run("Undoing…", async () => { await Task.Run(() => { foreach (var c in chain) _ws.Store.Undo(c); }); if (reopen) await OpenFile(_campaign!.Path); });
        foreach (var l in lost) foreach (var q in _campaign?.Squadrons.Where(q => q.Aircraft.ModelId == l.ModelId && _pending.TryGetValue(q.Offset, out var p) && p >= l.Remaining).ToList() ?? new()) _pending.Remove(q.Offset);
        if (lost.Count > 0) { _steps.Clear(); _offer = null; }
        ShowHistory(); await SkinsChanged(null); ShowSquadrons();
        if (ok) Say(chain.Count > 1 ? $"Undone: {chain.Count} changes." : $"Undone: {entry.Manifest.Title}");
    }
    private void OpenBackups(object s, RoutedEventArgs e) => Process.Start(new ProcessStartInfo(_ws.Store.Root) { UseShellExecute = true });
}
