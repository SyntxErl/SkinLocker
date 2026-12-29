using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace BmsSkins.Core;

/// <summary>Blocked: the BMS editor runs, or the game does and does not say what it is doing.</summary>
public enum GameState { Closed, Menus, In3D, Blocked }

public static class GameGuard
{
    public static bool IsRunning() => State() != GameState.Closed;

    public static GameState State()
    {
        bool game = false, editor = false;
        foreach (var name in new[] { "Falcon BMS", "Editor" })
            foreach (var p in Process.GetProcessesByName(name))
                using (p)
                    // "Editor" is a common name; only the BMS one matters.
                    if (name != "Editor") game = true; else if (IsBmsEditor(PathOf(p.Id))) editor = true;
        return Decide(game, editor, game ? ReadIn3D() : null);
    }

    internal static GameState Decide(bool game, bool editor, bool? in3D) =>
        editor ? GameState.Blocked : !game ? GameState.Closed : in3D switch { true => GameState.In3D, false => GameState.Menus, null => GameState.Blocked };

    /// <summary>
    /// The flag BMS shares with other programs (IntellivibeData in Tools/SharedMem/IVibeData.h). Null when it cannot be read or BMS is closing.
    /// BMS sets it when loading is over and clears it before 3D is taken down, so "not in 3D" includes both loading screens.
    /// Changes made then have to be harmless, see <see cref="SkinEditor"/>.
    /// </summary>
    internal static bool? ReadIn3D(string area = "FalconIntellivibeSharedMemoryArea")
    {
        const int in3D = 15, exiting = 20;
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            // Opened anew each time: a handle kept open would keep the area alive after BMS is gone.
            using var map = MemoryMappedFile.OpenExisting(area, MemoryMappedFileRights.Read); using var v = map.CreateViewAccessor(0, exiting + 1, MemoryMappedFileAccess.Read);
            return v.ReadByte(exiting) != 0 ? null : v.ReadByte(in3D) != 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The BMS editor sits beside the game, whatever the user called the folder.</summary>
    public static bool IsBmsEditor(string? path) => Path.GetDirectoryName(path) is { Length: > 0 } dir && File.Exists(Path.Combine(dir, "Falcon BMS.exe"));

    // Unlike Process.MainModule this also works for programs run as administrator.
    private static string? PathOf(int id)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var h = OpenProcess(0x1000 /* query limited information */, false, id); if (h == IntPtr.Zero) return null;
        try { var s = new StringBuilder(32768); int n = s.Capacity; return QueryFullProcessImageName(h, 0, s, ref n) ? s.ToString() : null; }
        finally { CloseHandle(h); }
    }
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(int access, bool inherit, int id);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    public static void ThrowIfRunning()
    {
        if (IsRunning()) throw new InvalidOperationException("Falcon BMS or its editor is running. Close it and try again.");
    }

    /// <summary>Skins may also change while BMS shows its 2D menus: it loads their textures anew for every flight.</summary>
    public static void ThrowIfSkinsLocked()
    {
        var s = State();
        if (s == GameState.In3D) throw new InvalidOperationException("Falcon BMS is in 3D. Go back to 2D and try again.");
        if (s == GameState.Blocked) ThrowIfRunning();
    }
}

/// <summary>Works out which texture of a skin each downloaded file is meant to replace.</summary>
public static class TextureMatcher
{
    private static readonly (int Slot, Regex Words)[] Kinds =
    {
        // Normal first: "normal" contains "orm".
        (2, Word("nrm|norm|_n$")), (3, Word("emm|emis|glow|_e$")),
        (1, Word("armw|_arm|orm|rough|metal|rma")), (0, Word("alb|diff|colou?r|_d$|_a$")),
    };
    // Invariant: in Turkish, "I" is not the capital of "i".
    internal static Regex Word(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <returns>Texture of the base skin to source file. Files that fit nowhere, and second copies, are left out.</returns>
    public static Dictionary<string, string> Match(ModelFolder model, int baseSet, IEnumerable<string> paths)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < model.SetCount; i++) model.Separate(i); // the other skins tell what the names mean
        var targets = model.TexturesOf(baseSet);
        var named = new List<(string Path, List<(string File, bool Paint)> Places)>(); var rest = new List<string>();
        var dds = paths.Where(p => p.EndsWith(".dds", StringComparison.OrdinalIgnoreCase)).ToList();
        var homes = Homes(model, baseSet, dds.Select(p => Path.GetFileName(p)!).ToHashSet(StringComparer.OrdinalIgnoreCase));
        foreach (var path in dds)
        {
            var places = ByName(model, baseSet, homes, Path.GetFileName(path));
            // The name says where it belongs. If that place is taken this is a second copy, not a file for somewhere else.
            if (places.Count > 0) named.Add((path, places)); else rest.Add(path);
        }
        // The aircraft's paint first: glass and lights often share a texture with it and must not decide where it goes.
        foreach (bool paint in new[] { true, false })
            foreach (var (path, places) in named) foreach (var p in places.Where(p => p.Paint == paint)) result.TryAdd(p.File, path);
        foreach (var path in rest.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var stem = Path.GetFileNameWithoutExtension(path);
            var kind = Kinds.FirstOrDefault(k => k.Words.IsMatch(stem));
            if (kind.Words == null) continue;
            // Guess only among the aircraft's own paint; pilots, glass and lights must be named or chosen by hand.
            var free = targets.FirstOrDefault(t => t.Slot == kind.Slot && t.Materials.Any(ModelFolder.IsPaint) && !result.ContainsKey(t.File));
            if (free != null) result[free.File] = path;
        }
        return result;
    }

    // Skins added or replaced by the app keep the stock name with a tag; downloads only know the stock name.
    private static bool Same(string file, string name) => string.Equals(SkinTextures.Untagged(Path.GetFileName(file)), name, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<(Lod Lod, int At, int Slot, string File, bool Paint)> Places(ModelFolder m, int set) =>
        m.Lods.SelectMany(l => l.Sets[set].SelectMany((n, i) => ModelFolder.TexturesIn(m.FindMaterial(n)).Select(t => (l, i, t.Slot, t.File, ModelFolder.IsPaint(n)))));

    /// <summary>
    /// Most downloads are made to overwrite some stock skin, so together their names tell which one: the skin that is
    /// painted with most of them. One name alone can mislead, because skins share textures. On the F-16, skin 1's fin
    /// texture is also on the glass of all the others, which says nothing about where their fins are.
    /// </summary>
    private static List<int> Homes(ModelFolder m, int baseSet, HashSet<string> names) =>
        Enumerable.Range(0, m.SetCount).Select(s => (Set: s, Files: Places(m, s).Where(p => p.Paint).Select(p => SkinTextures.Untagged(Path.GetFileName(p.File))).Distinct(StringComparer.OrdinalIgnoreCase).ToList()))
            .Select(s => (s.Set, Hits: s.Files.Count(names.Contains), Missing: s.Files.Count(f => !names.Contains(f))))
            // Several skins may use all of the names; the one they cover completely is the one they were made for.
            .OrderByDescending(s => s.Hits).ThenBy(s => s.Missing).ThenBy(s => s.Set == baseSet ? -1 : s.Set).Select(s => s.Set).ToList();

    /// <returns>Textures the base skin has in all the places the file has in its own skin, and whether each place is paint.</returns>
    private static List<(string File, bool Paint)> ByName(ModelFolder m, int baseSet, List<int> homes, string name)
    {
        foreach (bool paint in new[] { true, false })
            foreach (var set in homes)
            {
                var own = Places(m, set).Where(p => Same(p.File, name)).ToList();
                if (own.Count == 0 || paint && !own.Any(p => p.Paint)) continue;
                var found = own.Select(p => (File: ModelFolder.TexturesIn(m.FindMaterial(p.Lod.Sets[baseSet][p.At])).FirstOrDefault(h => h.Slot == p.Slot).File, p.Paint)).Where(p => p.File != null).Distinct().ToList();
                if (found.Count > 0) return found;
            }
        return new();
    }
}

public sealed record SkinUse(string File, Squadron Squadron);

/// <summary>Skin slots an undo would take away.</summary>
public sealed record LostSlots(string ModelsRoot, string ModelId, int Remaining);

public static class Campaigns
{
    /// <summary>Aircraft that would have fewer skins after undoing these entries.</summary>
    public static List<LostSlots> SlotsLostBy(IEnumerable<BackupEntry> chain)
    {
        var after = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        // Newest first, so the oldest entry has the last word on what remains.
        foreach (var e in chain)
            foreach (var c in e.Manifest.Changes.Where(c => Path.GetFileName(c.Path).Equals("Parent.dat", StringComparison.OrdinalIgnoreCase)))
                if (BackupStore.Before(e, c) is { } old && File.Exists(old)) after[c.Path] = ModelFolder.SetCountIn(old);
        return after.Select(a => (Dir: Path.GetDirectoryName(a.Key)!, Left: a.Value, Now: File.Exists(a.Key) ? ModelFolder.SetCountIn(a.Key) : 0))
            .Where(a => a.Left > 0 && a.Left < a.Now).Select(a => new LostSlots(Path.GetDirectoryName(a.Dir)!, Path.GetFileName(a.Dir), a.Left)).ToList();
    }

    /// <summary>Squadrons that fly an aircraft, in every campaign file of the theaters that share its models.</summary>
    /// <param name="unreadable">Files that could not be checked.</param>
    public static List<SkinUse> UsesOf(string modelId, IEnumerable<(Theater Theater, GameDatabase Db)> theaters, out List<string> unreadable)
    {
        var found = new System.Collections.Concurrent.ConcurrentBag<SkinUse>();
        var bad = new System.Collections.Concurrent.ConcurrentBag<string>();
        foreach (var (t, db) in theaters)
            Parallel.ForEach(GameInstall.CampaignFiles(t), new ParallelOptions { MaxDegreeOfParallelism = 4 }, f =>
            {
                try { foreach (var s in CampaignFile.Load(f, db).Squadrons) if (s.Aircraft.ModelId == modelId) found.Add(new SkinUse(f, s)); }
                catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { bad.Add(f); }
            });
        unreadable = bad.Order().ToList();
        return found.OrderBy(u => u.File).ThenBy(u => u.Squadron.Number).ToList();
    }

    /// <summary>Saves new skin numbers, keeping a backup. Refuses if the file changed after it was opened.</summary>
    public static void Save(CampaignFile file, IReadOnlyDictionary<int, int> skins, BackupStore store, Action guard)
    {
        guard();
        if (!file.IsUnchangedOnDisk()) throw new InvalidOperationException("The file was changed by another program. Reopen it.");
        var tx = store.Begin($"Assign skins to {skins.Count} squadron{(skins.Count == 1 ? "" : "s")} in {Path.GetFileName(file.Path)}");
        tx.Write(file.Path, file.BuildWith(skins));
        tx.Commit();
    }
}
