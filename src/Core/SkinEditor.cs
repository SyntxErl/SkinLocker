using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BmsSkins.Core;

/// <summary>Added skins can never be put back, because the game files they belonged to are different now.</summary>
public sealed class CannotReapplyException(string message) : InvalidOperationException(message);

/// <summary>Textures of one aircraft that no skin uses any more. They had to stay because BMS was running when their skin was replaced.</summary>
/// <param name="LastChange">The newest change to the aircraft; deleting the textures ends undo up to there.</param>
public sealed record Leftover(string ModelsRoot, string Id, IReadOnlyList<string> Files, long Size, DateTime LastChange);

/// <summary>Adds, replaces and removes skins. Slots are never renumbered, so squadrons keep the skin they had.</summary>
/// <remarks>
/// While BMS runs it knows the number of skins from its start, but reads the lists, the materials and the textures again
/// whenever a model is needed. So the number must not change then (BMS stops if it does not match the lists), and what a
/// loaded model may still point to has to stay: old materials and textures go with the first change after BMS is closed.
/// </remarks>
public sealed class SkinEditor
{
    // Everything the app creates carries this mark; nothing without it is ever deleted or overwritten.
    private static readonly Regex Mark = new("_bsi[0-9a-f]{8}(_[0-9]+)?$");
    private readonly BackupStore _store;
    private readonly string _statePath;
    private readonly Action _guard;
    private readonly Func<bool> _isRunning;
    private bool _live; // BMS was running when the current change began
    private sealed record Before(string Root, string Id, string Label, List<List<string[]>> Sets, byte[] State, string Entry = "");
    private Before? _opened, _before; // how things were before the current change, and before the newest one made while BMS ran

    /// <param name="guard">Throws when it is not safe to write, for example while BMS is in 3D.</param>
    /// <param name="isRunning">Whether BMS runs at all.</param>
    public SkinEditor(BackupStore store, string statePath, Action? guard = null, Func<bool>? isRunning = null)
    {
        _store = store; _statePath = statePath; _guard = guard ?? (() => { }); _isRunning = isRunning ?? (() => false);
    }

    public ModelState? StateOf(ModelFolder m)
    {
        try { return Load(m.ModelsRoot, m.Id).Models.GetValueOrDefault(AppState.Key(m.ModelsRoot, m.Id)); }
        catch (InvalidDataException) { return null; } // NeedsReapply reports it
    }

    // Each aircraft has its own file, so undoing a change to one never depends on changes to another.
    private string FileFor(string modelsRoot, string id) =>
        Path.Combine(Path.ChangeExtension(_statePath, null), id + "-" + Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(AppState.Key(modelsRoot, id))))[..8] + ".json");

    private AppState Load(string modelsRoot, string id)
    {
        var own = FileFor(modelsRoot, id); if (File.Exists(own)) return AppState.Load(own);
        // Earlier versions kept every aircraft in one file.
        var key = AppState.Key(modelsRoot, id); var one = new AppState();
        if (AppState.Load(_statePath).Models.TryGetValue(key, out var ms)) one.Models[key] = ms;
        else if (Moved(modelsRoot, id) is { } moved) one.Models[key] = moved;
        return one;
    }

    /// <summary>The record of an aircraft from a BMS folder that is gone, when the lists here are the ones it describes: the user moved BMS.</summary>
    private ModelState? Moved(string modelsRoot, string id)
    {
        var dir = Path.ChangeExtension(_statePath, null); if (!Directory.Exists(dir)) return null;
        foreach (var f in Directory.GetFiles(dir, id + "-*.json"))
            try
            {
                foreach (var (key, ms) in AppState.Load(f).Models)
                    if (key.EndsWith("|" + id, StringComparison.Ordinal) && ms.Slots.Count > 0 && !Directory.Exists(key[..^(id.Length + 1)]) && !Differs(modelsRoot, id, ms)) return ms;
            }
            catch (InvalidDataException) { }
        return null;
    }

    /// <summary>Adds a skin after the last one, or in the first emptied slot. Returns its 0-based slot.</summary>
    /// <param name="files">Texture of the base skin (as named in Materials.mtl) to the DDS file that takes its place.</param>
    public int Add(ModelFolder model, string name, int baseSet, IReadOnlyDictionary<string, string> files)
    {
        var (m, state, ms) = Open(model);
        RequireFiles(files);
        var empty = ms.Slots.Where(s => s.StandIn != null).OrderBy(s => s.Index).FirstOrDefault();
        int target = empty?.Index ?? m.SetCount;
        if (_live && empty == null) throw new InvalidOperationException(CountIsFixed);
        if (empty == null && m.CannotAddReason != null) throw new InvalidOperationException(m.CannotAddReason);
        var tx = _store.Begin($"Add \"{name}\" to {m.Label} as skin {target + 1}");
        Put(m, ms, target, name, null, Build(m, baseSet, files, tx, true));
        Finish(m, state, ms, tx);
        return target;
    }

    /// <summary>Gives a slot new textures. Textures not supplied stay as they are; the old files are not overwritten.</summary>
    public void Replace(ModelFolder model, int set, string name, IReadOnlyDictionary<string, string> files)
    {
        var (m, state, ms) = Open(model);
        RequireFiles(files);
        CheckSlot(m, set);
        var tx = _store.Begin($"Replace skin {set + 1} of {m.Label} with \"{name}\"");
        Put(m, ms, set, name, null, Build(m, set, files, tx));
        Finish(m, state, ms, tx);
    }

    /// <summary>Gives parts of an added skin, such as the pilot, their original materials back. The rest of the skin stays.</summary>
    /// <param name="materials">Original material names, for example "PilotUS".</param>
    public void Restore(ModelFolder model, int set, IReadOnlySet<string> materials)
    {
        var (m, state, ms) = Open(model);
        CheckSlot(m, set);
        var slot = ms.Slot(set) ?? throw new InvalidOperationException("Only skins added with this app can be restored.");
        string Back(string n) => IsOurs(n) && materials.Contains(Mark.Replace(n, "")) && m.FindMaterial(Mark.Replace(n, "")) != null ? Mark.Replace(n, "") : n;
        var groups = GroupsOf(m, set).ToDictionary(g => g.Key, g => g.Value.Select(Back).ToArray());
        if (groups.All(g => g.Value.SequenceEqual(slot.Groups[g.Key]))) throw new InvalidOperationException("Nothing to restore.");
        var tx = _store.Begin($"Restore {string.Join(", ", materials)} in skin {set + 1} of {m.Label}");
        Put(m, ms, set, slot.Name, slot.StandIn, groups);
        Finish(m, state, ms, tx);
    }

    /// <summary>Lets BMS use the roughness on the glass of one skin, or not. The skin gets a glass material of its own; its textures stay.</summary>
    public void SetGlassRoughness(ModelFolder model, int set, bool on)
    {
        var (m, state, ms) = Open(model);
        CheckSlot(m, set);
        if (ms.Slot(set)?.StandIn != null) throw new InvalidOperationException("The slot is empty.");
        var id = "_bsi" + Guid.NewGuid().ToString("N")[..8];
        var renamed = new Dictionary<string, string>();
        foreach (var old in m.MaterialsOf(set).ToList())
        {
            var mat = m.FindMaterial(old);
            if (!ModelFolder.IsGlass(mat) || ModelFolder.IsRough(mat) == on) continue;
            var copy = mat!.DeepClone(); ModelFolder.SetRough(copy, on);
            // Back to exactly what the game has: then the skin can share the stock material again.
            var stock = Mark.Replace(old, ""); copy["Name"] = stock;
            if (JsonNode.DeepEquals(copy, m.FindMaterial(stock))) { renamed[old] = stock; continue; }
            var name = stock + id;
            for (int i = 2; renamed.ContainsValue(name); i++) name = $"{stock}{id}_{i}";
            copy["Name"] = name; renamed[old] = name; m.Materials.Add(copy);
        }
        if (renamed.Count == 0) throw new InvalidOperationException(m.GlassRoughness(set) == null ? "This aircraft has no glass that can use roughness." : "Nothing to change.");
        var tx = _store.Begin($"Turn {(on ? "on" : "off")} glass roughness for skin {set + 1} of {m.Label}");
        Put(m, ms, set, ms.Slot(set)?.Name ?? "", null, GroupsOf(m, set).ToDictionary(g => g.Key, g => g.Value.Select(n => renamed.GetValueOrDefault(n, n)).ToArray()));
        // A stock skin that is all stock again is none of ours, so an update of the game has nothing to restore here.
        if (set < ms.StockCount && ms.Slot(set) is { Name: "" } s && !s.Groups.Values.SelectMany(g => g).Any(IsOurs)) ms.Slots.Remove(s);
        Finish(m, state, ms, tx);
    }

    /// <summary>
    /// Takes a skin out without moving any other. The slot shows <paramref name="standIn"/> until reused, or goes
    /// away when it is an added slot at the end that nothing uses.
    /// </summary>
    /// <param name="isUsed">Whether any known campaign file refers to a slot.</param>
    /// <returns>True when the rotary got shorter, false when the slot stays as a stand-in.</returns>
    public bool Remove(ModelFolder model, int set, int standIn, Func<int, bool> isUsed)
    {
        var (m, state, ms) = Open(model);
        CheckSlot(m, set); CheckSlot(m, standIn);
        if (m.SetCount == 1) throw new InvalidOperationException("An aircraft needs at least one skin.");
        if (set == standIn) throw new InvalidOperationException("Select a different replacement skin.");
        if (ms.Slot(set)?.StandIn != null) throw new InvalidOperationException("The slot is already empty.");
        if (ms.Slot(standIn)?.StandIn != null) throw new InvalidOperationException("The replacement slot is empty.");
        var tx = _store.Begin($"Remove skin {set + 1} of {m.Label}");
        foreach (var e in ms.Slots.Where(s => s.StandIn == set).ToList())
            Put(m, ms, e.Index, e.Name, standIn, GroupsOf(m, standIn));
        Put(m, ms, set, "", standIn, GroupsOf(m, standIn));

        int before = m.SetCount;
        while (!_live && m.CannotAddReason == null && m.SetCount > ms.StockCount && ms.Slot(m.SetCount - 1)?.StandIn != null && !isUsed(m.SetCount - 1))
        {
            int last = m.SetCount - 1;
            foreach (var l in m.Lods) l.Sets.RemoveAt(last);
            ms.Slots.RemoveAll(s => s.Index == last);
            m.ChangeCount(last);
        }
        Finish(m, state, ms, tx);
        return m.SetCount < before;
    }

    /// <summary>True when the game files no longer contain what the app installed.</summary>
    public bool NeedsReapply(string modelsRoot, string id)
    {
        ModelState? ms;
        try { if (!Load(modelsRoot, id).Models.TryGetValue(AppState.Key(modelsRoot, id), out ms) || ms.Slots.Count == 0) return false; }
        catch (InvalidDataException) { return true; }
        return Differs(modelsRoot, id, ms);
    }

    private static bool Differs(string modelsRoot, string id, ModelState ms)
    {
        try
        {
            var m = ModelFolder.Load(modelsRoot, id, Sizes(ms));
            return m.SetCount != ms.Total || m.Lods.Any(l => l.Sets.Count != ms.Total)
                || ms.Slots.Any(s => m.Lods.Any(l => !s.Groups.TryGetValue(Path.GetFileName(l.BmlPath), out var g) || !l.Sets[s.Index].SequenceEqual(g)))
                || ms.Slots.SelectMany(s => s.Materials).Any(x => m.FindMaterial(ModelFolder.NameOf(x)) == null);
        }
        catch (Exception e) when (e is InvalidDataException or IOException) { return true; }
    }

    /// <summary>Puts the app's skins back in their old slots after a game update reset the files.</summary>
    public void Reapply(string modelsRoot, string id, string? label = null)
    {
        Begin();
        AppState state;
        try { state = Load(modelsRoot, id); } catch (InvalidDataException) { throw new CannotReapplyException("The list of added skins is damaged."); }
        if (!state.Models.TryGetValue(AppState.Key(modelsRoot, id), out var ms) || ms.Slots.Count == 0) return;
        var m = ModelFolder.Load(modelsRoot, id, Sizes(ms));
        if (m.CannotEditReason != null) throw new InvalidOperationException(m.CannotEditReason);
        int total = ms.Total;
        bool counts = (m.SetCount == ms.StockCount || m.SetCount == total) && m.Lods.All(l => l.Sets.Count == ms.StockCount || l.Sets.Count == total);
        if (!counts || m.Lods.Any(l => ms.Slots.Any(s => !s.Groups.ContainsKey(Path.GetFileName(l.BmlPath)))))
            throw new CannotReapplyException("The stock skins of this aircraft have changed.");
        if (m.Lods.Any(l => ms.Slots.Any(s => s.Groups[Path.GetFileName(l.BmlPath)].Length != l.Sets[0].Length)))
            throw new CannotReapplyException("The materials of this aircraft have changed.");
        var missing = ms.Slots.SelectMany(s => s.Materials).SelectMany(ModelFolder.TexturesIn).Select(t => t.File)
            .FirstOrDefault(f => IsOurs(f) && !File.Exists(m.FullPath(f)));
        if (missing != null) throw new CannotReapplyException($"{missing} is missing.");
        if (total > ms.StockCount && m.CannotAddReason != null) throw new CannotReapplyException(m.CannotAddReason);

        // The update may have renamed stock materials. A skin then takes what the game has in the same place now.
        foreach (var l in m.Lods)
        {
            var file = Path.GetFileName(l.BmlPath); var stock = l.Sets.Take(ms.StockCount).ToList();
            foreach (var s in ms.Slots)
                s.Groups[file] = s.Groups[file].Select((n, i) => IsOurs(n) || m.FindMaterial(n) != null ? n
                    : stock.Skip(s.Index).Take(1).Concat(stock).Select(g => g[i]).FirstOrDefault(x => !IsOurs(x) && m.FindMaterial(x) != null)
                        ?? throw new CannotReapplyException($"The game no longer has the material {n}.")).ToArray();
        }

        var tx = _store.Begin($"Restore skins of {label ?? id} after an update");
        foreach (var l in m.Lods)
        {
            l.Sets.RemoveRange(ms.StockCount, l.Sets.Count - ms.StockCount);
            foreach (var s in ms.Slots.OrderBy(s => s.Index)) SetGroup(l, s.Index, s.Groups[Path.GetFileName(l.BmlPath)]);
        }
        foreach (var mat in ms.Slots.SelectMany(s => s.Materials))
            if (m.FindMaterial(ModelFolder.NameOf(mat)) == null) m.Materials.Add(mat.DeepClone());
        // The same for stock textures that our materials share with the game.
        foreach (var mat in m.Materials.Where(x => IsOurs(ModelFolder.NameOf(x))))
            foreach (var t in ModelFolder.TexturesIn(mat).Where(t => !IsOurs(t.File) && !File.Exists(m.FullPath(t.File))).ToList())
                if (ModelFolder.TexturesIn(m.FindMaterial(Mark.Replace(ModelFolder.NameOf(mat), ""))).FirstOrDefault(x => x.Slot == t.Slot).File is { } now && File.Exists(m.FullPath(now))) t.Node["File"] = now;
        m.ChangeCount(total);
        Finish(m, state, ms, tx);
    }

    /// <summary>Drops the record of the added skins, so the aircraft can be used again as it is now. No game file changes.</summary>
    public void Forget(string modelsRoot, string id, string? label = null)
    {
        var tx = _store.Begin($"Drop the list of added skins of {label ?? id}");
        tx.Write(FileFor(modelsRoot, id), new AppState().ToBytes());
        tx.Commit();
    }

    /// <summary>Old textures in the BMS folder, for every aircraft the app has a record of.</summary>
    public List<Leftover> Leftovers(IEnumerable<string> modelsRoots)
    {
        var found = new List<Leftover>(); var dir = Path.ChangeExtension(_statePath, null); if (!Directory.Exists(dir)) return found;
        var roots = modelsRoots.Distinct(StringComparer.OrdinalIgnoreCase).ToList(); IReadOnlyList<BackupEntry>? changes = null;
        foreach (var record in Directory.GetFiles(dir, "*-*.json"))
        {
            var id = Path.GetFileName(record); id = id[..id.LastIndexOf('-')];
            foreach (var root in roots.Where(r => string.Equals(FileFor(r, id), record, StringComparison.OrdinalIgnoreCase)))
            {
                var files = Unused(root, id); if (files.Count == 0) continue;
                var list = Path.Combine(root, id, "Materials.mtl"); changes ??= _store.List();
                var last = changes.FirstOrDefault(e => e.Manifest.Changes.Any(c => string.Equals(c.Path, list, StringComparison.OrdinalIgnoreCase)))?.Manifest.When ?? DateTime.MinValue;
                found.Add(new Leftover(root, id, files, files.Sum(f => new FileInfo(f).Length), last));
            }
        }
        return found;
    }

    private List<string> Unused(string modelsRoot, string id)
    {
        try
        {
            // After an update the lists may not name our skins, although they can still be restored.
            if (!ModelFolder.IsSupported(modelsRoot, id) || NeedsReapply(modelsRoot, id)) return new();
            var m = ModelFolder.Load(modelsRoot, id); if (m.CannotEditReason != null) return new();
            var used = m.Lods.SelectMany(l => l.Sets).SelectMany(s => s).Distinct().Select(m.FindMaterial)
                .Concat(StateOf(m)?.Slots.SelectMany(s => s.Materials) ?? Array.Empty<JsonNode>())
                .SelectMany(ModelFolder.TexturesIn).Select(t => Path.GetFullPath(m.FullPath(t.File))).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Directory.GetFiles(m.Dir, "*.dds").Where(f => IsOurs(f) && !used.Contains(Path.GetFullPath(f))).ToList();
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { return new(); }
    }

    /// <summary>
    /// Deletes the old textures of an aircraft for good. Undoing a change made while BMS ran needs them, so undo ends for
    /// every change to this aircraft up to now.
    /// </summary>
    /// <returns>Bytes freed.</returns>
    public long DeleteLeftovers(string modelsRoot, string id, string? label = null)
    {
        const string busy = "Falcon BMS may still use the old textures. Close it first.";
        Begin(); if (_live) throw new InvalidOperationException(busy);
        var files = Unused(modelsRoot, id); if (files.Count == 0) return 0;
        var m = ModelFolder.Load(modelsRoot, id); var inUse = m.Lods.SelectMany(l => l.Sets).SelectMany(s => s).ToHashSet();
        foreach (var d in m.Materials.Where(x => IsOurs(ModelFolder.NameOf(x)) && !inUse.Contains(ModelFolder.NameOf(x))).ToList()) m.Materials.Remove(d);
        var tx = _store.Begin($"Delete old textures of {label ?? id}");
        tx.Write(m.MaterialsPath, m.MaterialsBytes());
        tx.Commit(() => { _guard(); if (_isRunning()) throw new InvalidOperationException(busy); });
        // Undo ends before the first file goes: a change must never look undoable when its textures are gone.
        _store.EndUndo(tx.BackupFolder); _before = null;
        long freed = 0; Exception? failed = null;
        foreach (var f in files)
            try { long n = new FileInfo(f).Length; BackupStore.Unlock(f); File.Delete(f); freed += n; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed = e; } // still unused, so it is offered again
        return failed == null ? freed : throw new IOException($"Some old textures could not be deleted. {failed.Message}", failed);
    }

    /// <summary>Whether the newest change was made while BMS ran and can be taken back with BMS still running.</summary>
    public bool CanTakeBack => _before is { } b && _store.List().FirstOrDefault(e => e.Manifest.Status == "done")?.Folder == b.Entry;

    /// <summary>
    /// The undo for a running BMS. A normal undo deletes the new textures, and a loaded model may still need them. This
    /// only points the lists back to the old skin, whose files are all still there.
    /// </summary>
    public void TakeBack()
    {
        if (!CanTakeBack || _before is not { } b) throw new InvalidOperationException("There is nothing to take back.");
        var now = ModelFolder.Load(b.Root, b.Id); now.Label = b.Label; var (m, _, _) = Open(now);
        for (int i = 0; i < m.Lods.Count; i++) { m.Lods[i].Sets.Clear(); m.Lods[i].Sets.AddRange(b.Sets[i]); }
        var state = AppState.From(b.State); var key = AppState.Key(b.Root, b.Id); if (!state.Models.TryGetValue(key, out var ms)) state.Models[key] = ms = new ModelState { StockCount = m.SetCount };
        Finish(m, state, ms, _store.Begin($"Take back the last change to {m.Label}")); _before = null;
    }

    // ---- internals ----

    private void Begin() { _live = _isRunning(); _opened = null; _guard(); }

    private (ModelFolder, AppState, ModelState) Open(ModelFolder model)
    {
        Begin();
        // Always start from what is on disk now, not from what the screen was showing.
        if (NeedsReapply(model.ModelsRoot, model.Id))
            throw new InvalidOperationException("The added skins of this aircraft no longer match the game files. Use Restore skins first.");
        var m = ModelFolder.Load(model.ModelsRoot, model.Id);
        m.Label = model.Label;
        if (m.CannotEditReason != null) throw new InvalidOperationException(m.CannotEditReason);
        var state = Load(m.ModelsRoot, m.Id);
        _opened = new(m.ModelsRoot, m.Id, m.Label, m.Lods.Select(l => l.Sets.ToList()).ToList(), state.ToBytes());
        var key = AppState.Key(m.ModelsRoot, m.Id);
        if (!state.Models.TryGetValue(key, out var ms)) state.Models[key] = ms = new ModelState();
        if (ms.Slots.Count == 0) ms.StockCount = m.SetCount;
        return (m, state, ms);
    }

    private static void RequireFiles(IReadOnlyDictionary<string, string> files)
    {
        if (files.Count == 0) throw new InvalidOperationException("Select at least one texture.");
    }

    private static void CheckSlot(ModelFolder m, int set)
    {
        if (set < 0 || set >= m.SetCount) throw new ArgumentOutOfRangeException(nameof(set), "Invalid skin number.");
    }

    private static Dictionary<string, int> Sizes(ModelState ms) => ms.Slots.SelectMany(s => s.Groups)
        .GroupBy(g => g.Key).ToDictionary(g => g.Key, g => g.First().Value.Length, StringComparer.OrdinalIgnoreCase);

    private static bool IsOurs(string nameOrFile) => Mark.IsMatch(Path.GetFileNameWithoutExtension(nameOrFile));

    private static Dictionary<string, string[]> GroupsOf(ModelFolder m, int set) =>
        m.Lods.ToDictionary(l => Path.GetFileName(l.BmlPath), l => l.Sets[set]);

    /// <summary>Clones the materials of a skin that use a supplied texture; all others are shared with the base.</summary>
    private static Dictionary<string, string[]> Build(ModelFolder m, int baseSet, IReadOnlyDictionary<string, string> files, FileTransaction tx, bool isNew = false)
    {
        CheckSlot(m, baseSet); m.Separate(baseSet);
        var id = "_bsi" + Guid.NewGuid().ToString("N")[..8];
        var newFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (file, source) in files)
        {
            // Always a copy of its own, also when one file is used for two places: a texture they share would make them one place for good.
            var stem = Mark.Replace(Path.GetFileNameWithoutExtension(file), "") + id;
            var name = stem + ".dds";
            for (int i = 2; newFiles.ContainsValue(name); i++) name = $"{stem}_{i}.dds";
            newFiles[file] = name;
            tx.CopyIn(source, Path.Combine(m.Dir, name));
        }
        var renamed = new Dictionary<string, string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var old in m.MaterialsOf(baseSet).ToList())
        {
            var mat = m.FindMaterial(old);
            if (!ModelFolder.TexturesIn(mat).Any(t => newFiles.ContainsKey(t.File))) continue;
            var copy = mat!.DeepClone();
            foreach (var t in ModelFolder.TexturesIn(copy).ToList())
                if (newFiles.TryGetValue(t.File, out var f)) { used.Add(t.File); t.Node["File"] = f; }
            // Whether glass uses its roughness was chosen for the roughness of the base skin. A new skin that brings its own starts like stock.
            if (isNew && ModelFolder.IsGlass(copy) && ModelFolder.TexturesIn(mat).Any(t => t.Slot == 1 && newFiles.ContainsKey(t.File)))
                ModelFolder.SetRough(copy, ModelFolder.IsRough(m.FindMaterial(Mark.Replace(old, ""))));
            var stem = Mark.Replace(old, "") + id;
            var name = stem;
            for (int i = 2; renamed.ContainsValue(name); i++) name = $"{stem}_{i}";
            copy["Name"] = name;
            renamed[old] = name;
            m.Materials.Add(copy);
        }
        var unknown = newFiles.Keys.FirstOrDefault(f => !used.Contains(f));
        if (unknown != null) throw new InvalidOperationException($"{unknown} is not a texture of the base skin.");
        return m.Lods.ToDictionary(l => Path.GetFileName(l.BmlPath), l => l.Sets[baseSet].Select(n => renamed.GetValueOrDefault(n, n)).ToArray());
    }

    private static void SetGroup(Lod l, int index, string[] group)
    {
        if (index == l.Sets.Count) l.Sets.Add(group);
        else l.Sets[index] = group;
    }

    private static void Put(ModelFolder m, ModelState ms, int index, string name, int? standIn, Dictionary<string, string[]> groups)
    {
        foreach (var l in m.Lods) SetGroup(l, index, groups[Path.GetFileName(l.BmlPath)]);
        if (index == m.SetCount) m.ChangeCount(index + 1);
        ms.Slots.RemoveAll(s => s.Index == index);
        ms.Slots.Add(new SlotState { Index = index, Name = name, StandIn = standIn, Groups = groups });
        // Empty slots that show this one must show its new textures too.
        if (standIn == null)
            foreach (var e in ms.Slots.Where(s => s.StandIn == index))
            {
                e.Groups = groups;
                foreach (var l in m.Lods) SetGroup(l, e.Index, groups[Path.GetFileName(l.BmlPath)]);
            }
    }

    private const string CountIsFixed = "Falcon BMS only reads the number of skins when it starts. Close it to add a skin, or replace one instead.";

    private void Finish(ModelFolder m, AppState state, ModelState ms, FileTransaction tx)
    {
        if (_live && ModelFolder.SetCountIn(m.ParentPath) != m.SetCount) throw new InvalidOperationException(CountIsFixed);
        // Drop our own materials and textures that no skin uses any more.
        var inUse = m.Lods.SelectMany(l => l.Sets).SelectMany(s => s).ToHashSet();
        var dead = m.Materials.Where(x => !_live && IsOurs(ModelFolder.NameOf(x)) && !inUse.Contains(ModelFolder.NameOf(x))).ToList();
        foreach (var d in dead) m.Materials.Remove(d);
        var live = m.Materials.SelectMany(ModelFolder.TexturesIn).Select(t => t.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var f in dead.SelectMany(ModelFolder.TexturesIn).Select(t => t.File).Distinct(StringComparer.OrdinalIgnoreCase))
            if (IsOurs(f) && !live.Contains(f) && File.Exists(m.FullPath(f))) tx.MoveOut(m.FullPath(f));

        foreach (var s in ms.Slots)
            s.Materials = s.Groups.Values.SelectMany(g => g).Distinct().Where(IsOurs).Select(n => m.FindMaterial(n)!.DeepClone()).ToList();
        ms.Slots.Sort((a, b) => a.Index.CompareTo(b.Index));

        // BMS stops on purpose if these disagree, so check before anything is written.
        foreach (var l in m.Lods)
            if (l.Sets.Count != m.SetCount || l.Sets.Any(s => s.Length != l.Sets[0].Length))
                throw new InvalidOperationException("Internal check failed: material lists do not match. No files were changed.");

        // Materials before the lists that name them, so a model loaded in between finds all it needs.
        tx.Write(m.MaterialsPath, m.MaterialsBytes());
        foreach (var l in m.Lods) tx.Write(l.MtiPath, ModelFolder.MtiBytes(l));
        if (!_live) tx.Write(m.ParentPath, m.ParentBytes());
        tx.Write(FileFor(m.ModelsRoot, m.Id), state.ToBytes());
        // Copying textures takes a while; the user may have started BMS or a flight since.
        tx.Commit(() => { _guard(); if (!_live && _isRunning()) throw new InvalidOperationException("Falcon BMS was started in the meantime. No files were changed."); });
        _before = _live && _opened != null ? _opened with { Entry = tx.BackupFolder } : null;
    }
}
