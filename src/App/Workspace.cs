using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BmsSkins.Core;
namespace SkinLocker;

/// <param name="File">The texture it was made for. If the skin no longer uses it, the choice no longer applies.</param>
public sealed record SkinThumbnail(TextureCrop Crop, string File);
public sealed class Settings { public string? BaseDir { get; set; } public string? Theater { get; set; } public double ThumbnailSize { get; set; } = SkinSheet.Usual;
    public string? Aircraft { get; set; } public string? CampaignFile { get; set; }
    /// <summary>The user has zoomed a texture before, so the hint about it can go.</summary>
    public bool KnowsZoom { get; set; } 
    /// <summary>Thumbnail area for all skins of an aircraft, by aircraft.</summary>
    public Dictionary<string, TextureCrop> Thumbnails { get; set; } = new();
    /// <summary>Thumbnail area for one skin, by aircraft and slot.</summary>
    public Dictionary<string, SkinThumbnail> SkinThumbnails { get; set; } = new();
}

/// <summary>Everything the screens share: the open game, backups, settings and the thumbnail cache.</summary>
public sealed class Workspace
{
    private readonly string _settingsPath;
    private readonly ConcurrentDictionary<Theater, GameDatabase> _dbs = new();
    private readonly ConcurrentDictionary<string, BitmapSource> _images = new();
    private readonly ConcurrentDictionary<string, Lazy<Tail?>> _tails = new();
    private readonly SemaphoreSlim _decode = new(4);
    public string Scratch { get; }
    public Settings Settings { get; }
    public BackupStore Store { get; }
    public SkinEditor Editor { get; }
    public GameInstall? Game { get; private set; }
    public Theater? Theater { get; set; }

    public Workspace(DataFolder data, string? baseDir)
    {
        var dataDir = data.Path;
        Directory.CreateDirectory(dataDir);
        _settingsPath = Path.Combine(dataDir, "settings.json");
        try { Settings = File.Exists(_settingsPath) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(_settingsPath)) ?? new() : new(); }
        catch (JsonException) { Settings = new(); }
        Scratch = Path.Combine(dataDir, "unpacked"); ClearScratch();
        Store = new BackupStore(Path.Combine(dataDir, "backups"), data.Former);
        Editor = new SkinEditor(Store, Path.Combine(dataDir, "skins.json"), GameGuard.ThrowIfSkinsLocked, GameGuard.IsRunning);
        // The user may have moved or reinstalled BMS since the last time; Windows then knows the new place.
        var dir = new[] { baseDir, Settings.BaseDir }.FirstOrDefault(d => d != null && GameInstall.IsSupported(d)) ?? GameInstall.FindBaseDir();
        if (dir != null) OpenGame(dir);
    }

    public void OpenGame(string dir)
    {
        Game = GameInstall.Open(dir); _dbs.Clear();
        Theater = Game.Theaters.FirstOrDefault(t => t.Name == Settings.Theater) ?? Game.Theaters[0];
        Settings.BaseDir = dir; SaveSettings();
    }

    public void ClearScratch() { try { if (Directory.Exists(Scratch)) Directory.Delete(Scratch, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    public void SaveSettings() => File.WriteAllText(_settingsPath, JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true }));
    public GameDatabase Db(Theater t) => _dbs.GetOrAdd(t, _ => new GameDatabase(t));

    public List<SkinUse> UsesOf(string modelId, out List<string> unreadable) => Campaigns.UsesOf(modelId,
        Game!.Theaters.Where(t => string.Equals(t.ModelsRoot, Theater!.ModelsRoot, StringComparison.OrdinalIgnoreCase)).Select(t => (t, Db(t))), out unreadable);

    /// <summary>Textures left in the BMS folder by changes made while BMS ran.</summary>
    public List<Leftover> Leftovers() => Game == null ? new() : Editor.Leftovers(Game.Theaters.Select(t => t.ModelsRoot));
    public string AircraftName(string modelsRoot, string id) =>
        Game!.Theaters.Where(t => string.Equals(t.ModelsRoot, modelsRoot, StringComparison.OrdinalIgnoreCase)).Take(1).SelectMany(t => Db(t).Aircraft).FirstOrDefault(a => a.ModelId == id)?.Name ?? id;

    /// <summary>The name given when the skin was added; nothing for skins that were already there.</summary>
    public string SkinName(ModelState? st, int set) => st?.Slot(set) switch
    {
        { StandIn: { } other } => $"empty (uses skin {other + 1})",
        { } s => s.Name,
        _ => "",
    };

    /// <summary>A picture of a texture, or null when it cannot be shown.</summary>
    public async Task<BitmapSource?> Image(string path, int size, TextureCrop? crop = null)
    {
        if (!File.Exists(path)) return null;
        var info = new FileInfo(path);
        var key = $"{path}|{info.LastWriteTimeUtc.Ticks}|{info.Length}|{size}|{crop}";
        if (_images.TryGetValue(key, out var hit)) return hit;
        await _decode.WaitAsync();
        try
        {
            var made = await Task.Run(() =>
            {
                try
                {
                    // Decode enough detail that the cropped part still fills the thumbnail.
                    int want = crop == null ? size : (int)Math.Min(4096, size / Math.Max(0.02, Math.Max(crop.W, crop.H)));
                    var d = Dds.Load(path, want);
                    BitmapSource b = BitmapSource.Create(d.Width, d.Height, 96, 96, PixelFormats.Bgr32, null, d.Bgra, d.Width * 4);
                    if (crop != null)
                    {
                        int x = (int)Math.Clamp(crop.X * d.Width, 0, d.Width - 1), y = (int)Math.Clamp(crop.Y * d.Height, 0, d.Height - 1);
                        var part = new CroppedBitmap(b, new Int32Rect(x, y, (int)Math.Clamp(crop.W * d.Width, 1, d.Width - x), (int)Math.Clamp(crop.H * d.Height, 1, d.Height - y)));
                        b = new WriteableBitmap(crop.Turns == 0 ? part : new TransformedBitmap(part, new RotateTransform(90 * crop.Turns))); // drops the reference to the full picture
                    }
                    b.Freeze(); return b;
                }
                catch (Exception e) when (e is InvalidDataException or NotSupportedException or IOException) { return null; }
            });
            if (made != null && size <= 512) _images[key] = made;
            return made;
        }
        finally { _decode.Release(); }
    }

    private static string Key(ModelFolder m) => AppState.Key(m.ModelsRoot, m.Id);
    private static string Key(ModelFolder m, int set) => $"{Key(m)}|{set}";

    /// <summary>What the thumbnail of a skin shows: its own choice, else the aircraft's, else the tail.</summary>
    /// <returns>Null when there is neither a choice nor a recognisable tail; the whole texture is shown then.</returns>
    public TextureCrop? CropOf(ModelFolder m, int set) => ChosenCrop(m, set) ?? TailOf(m)?.Crop;

    private TextureCrop? ChosenCrop(ModelFolder m, int set) =>
        Settings.SkinThumbnails.TryGetValue(Key(m, set), out var own) && string.Equals(m.PaintAt(set, own.Crop.Part), own.File, StringComparison.OrdinalIgnoreCase) ? own.Crop
        : Settings.Thumbnails.GetValueOrDefault(Key(m));

    private Tail? TailOf(ModelFolder m) => _tails.GetOrAdd(Key(m), _ => new Lazy<Tail?>(() =>
    {
        try { return TailFinder.FindTail(m); }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or IndexOutOfRangeException) { return null; }
    })).Value;

    public bool HasOwnCrop(ModelFolder m, int set) => Settings.SkinThumbnails.ContainsKey(Key(m, set)) || Settings.Thumbnails.ContainsKey(Key(m));

    public void SetCrop(ModelFolder m, int set, TextureCrop crop, bool allSkins)
    {
        if (allSkins)
        {
            // "All" means all: earlier choices for single skins give way.
            foreach (var k in Settings.SkinThumbnails.Keys.Where(k => k.StartsWith(Key(m) + "|", StringComparison.Ordinal)).ToList()) Settings.SkinThumbnails.Remove(k);
            Settings.Thumbnails[Key(m)] = crop;
        }
        else Settings.SkinThumbnails[Key(m, set)] = new SkinThumbnail(crop, m.PaintAt(set, crop.Part)!);
        SaveSettings();
    }

    /// <summary>Drops the choice for this skin or, when it has none, for the aircraft.</summary>
    public void ResetCrop(ModelFolder m, int set)
    {
        if (!Settings.SkinThumbnails.Remove(Key(m, set))) Settings.Thumbnails.Remove(Key(m));
        SaveSettings();
    }

    /// <summary>The thumbnail of a skin: the area the user chose, else its tail drawn from the side.</summary>
    public async Task<BitmapSource?> SkinImage(ModelFolder m, int set, int size)
    {
        if (ChosenCrop(m, set) is { } crop && m.PaintAt(set, crop.Part) is { } file) return await Image(m.FullPath(file), size, crop);
        if (await Task.Run(() => TailOf(m)) is { } tail && await TailImage(m, tail, set, size) is { } drawn) return drawn;
        return m.TexturesOf(set).FirstOrDefault() is { } any ? await Image(m.FullPath(any.File), size) : null;
    }

    /// <summary>What the tail would look like with textures that are not installed yet.</summary>
    public Task<BitmapSource?> Preview(ModelFolder m, int set, IReadOnlyDictionary<string, string> files, int size)
    {
        var with = new Dictionary<string, string>(files, StringComparer.OrdinalIgnoreCase);
        return Task.Run(() =>
        {
            try { return TailOf(m)?.Draw(m, set, size, with) is { } d ? Picture(d) : null; }
            catch (Exception e) when (e is IOException or InvalidDataException) { return null; }
        });
    }
    private static BitmapSource Picture(DecodedImage d) { var b = BitmapSource.Create(d.Width, d.Height, 96, 96, PixelFormats.Pbgra32, null, d.Bgra, d.Width * 4); b.Freeze(); return b; }

    /// <summary>Full-size textures take 64 MB each. Gives back what is no longer shown once the user pauses.</summary>
    public void FreeMemorySoon()
    {
        int mine = ++_free;
        _ = Task.Delay(1500).ContinueWith(_ => { if (mine == _free) { System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce; GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); } });
    }
    private int _free;

    private async Task<BitmapSource?> TailImage(ModelFolder m, Tail tail, int set, int size)
    {
        var key = $"tail|{Key(m)}|{size}|" + string.Join("|", tail.FilesOf(m, set).Select(f => new FileInfo(f)).Select(f => f.Exists ? $"{f.FullName}*{f.LastWriteTimeUtc.Ticks}*{f.Length}" : f.FullName));
        if (_images.TryGetValue(key, out var hit)) return hit;
        await _decode.WaitAsync();
        try
        {
            return await Task.Run(() =>
            {
                if (tail.Draw(m, set, size) is not { } d) return null;
                var b = Picture(d);
                _images[key] = b; return b;
            });
        }
        finally { _decode.Release(); }
    }
}
