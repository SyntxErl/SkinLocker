using System.Security.Cryptography;
using System.Text.Json;

namespace BmsSkins.Core;

public enum ChangeKind { Write, Create, Remove }

public sealed class FileChange
{
    public required string Path { get; set; }
    public ChangeKind Kind { get; set; }
    /// <summary>File name inside the backup folder that holds the original, when there was one.</summary>
    public string? Backup { get; set; }
    /// <summary>Fingerprint of the file after the change; null when the change removed it.</summary>
    public string? After { get; set; }
}

public sealed class BackupManifest
{
    public string Title { get; set; } = "";
    public DateTime When { get; set; }
    /// <summary>pending while files are being touched, done afterwards, undone once restored, cleaned when its backup is gone.</summary>
    public string Status { get; set; } = "pending";
    public List<FileChange> Changes { get; set; } = new();
}

public sealed record BackupEntry(string Folder, BackupManifest Manifest);

/// <summary>Keeps the original of every file the app changes and can put it back.</summary>
public sealed class BackupStore
{
    private const string ManifestName = "manifest.json";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public string Root { get; }

    /// <summary>The data folder's earlier path, when it has moved. Records made before the move name files there.</summary>
    private readonly string? _former;

    public BackupStore(string root, string? formerDataFolder = null)
    {
        Root = root; _former = formerDataFolder?.TrimEnd('\\') + '\\';
        Directory.CreateDirectory(root);
    }

    public FileTransaction Begin(string title)
    {
        var name = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..4];
        return new FileTransaction(this, Path.Combine(Root, name), title);
    }

    /// <summary>All recorded changes, newest first.</summary>
    public IReadOnlyList<BackupEntry> List()
    {
        var found = new List<BackupEntry>();
        foreach (var dir in Directory.GetDirectories(Root))
        {
            var file = Path.Combine(dir, ManifestName);
            if (!File.Exists(file)) continue;
            try
            {
                var m = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(file));
                if (m == null) continue;
                foreach (var c in m.Changes) c.Path = Current(c.Path);
                found.Add(new BackupEntry(dir, m));
            }
            catch (JsonException) { /* unreadable record: leave its folder alone */ }
        }
        // By the recorded moment, not by folder name: the clock and the region can change between two changes.
        return found.OrderByDescending(e => e.Manifest.When.ToUniversalTime()).ThenByDescending(e => e.Folder, StringComparer.Ordinal).ToList();
    }

    private string Current(string path) => _former is { Length: > 1 } f && path.StartsWith(f, StringComparison.OrdinalIgnoreCase)
        ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(Root))!, path[f.Length..]) : path;

    /// <summary>The entry and every newer one that touches the same files, newest first: what has to be undone together.</summary>
    /// <param name="all">The result of <see cref="List"/>, when already at hand.</param>
    public IReadOnlyList<BackupEntry> UndoChain(BackupEntry entry, IReadOnlyList<BackupEntry>? all = null)
    {
        var chain = new List<BackupEntry>(); var files = entry.Manifest.Changes.Select(c => c.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Oldest to newest: a later change joins when it touches a file of the chain, and brings its own files along.
        foreach (var e in (all ?? List()).Where(e => e.Manifest.Status == "done").Reverse().SkipWhile(e => e.Folder != entry.Folder))
            if (e.Folder == entry.Folder || e.Manifest.Changes.Any(c => files.Contains(c.Path))) { chain.Add(e); files.UnionWith(e.Manifest.Changes.Select(c => c.Path)); }
        chain.Reverse(); return chain;
    }

    /// <summary>Whether an entry can still be undone: neither it nor a newer change to the same files was cleaned up.</summary>
    public bool CanUndo(BackupEntry entry, IReadOnlyList<BackupEntry>? all = null)
    {
        if (entry.Manifest.Status != "done") return false;
        all ??= List(); var files = UndoChain(entry, all).SelectMany(e => e.Manifest.Changes).Select(c => c.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return !all.TakeWhile(e => e.Folder != entry.Folder).Any(e => e.Manifest.Status == "cleaned" && e.Manifest.Changes.Any(c => files.Contains(c.Path)));
    }

    /// <summary>Size of the backup files of an entry, without its small record.</summary>
    public static long SizeOf(BackupEntry entry) => Files(entry).Sum(f => f.Length);

    private static IEnumerable<FileInfo> Files(BackupEntry entry) =>
        new DirectoryInfo(entry.Folder).EnumerateFiles().Where(f => !f.Name.StartsWith(ManifestName, StringComparison.OrdinalIgnoreCase));
    private static bool IsTexture(FileInfo f) => f.Extension.Equals(".dds", StringComparison.OrdinalIgnoreCase);

    /// <summary>What <see cref="Clean"/> would free. Changes without backed-up textures are not worth cleaning.</summary>
    public static long Cleanable(BackupEntry entry) => entry.Manifest.Status switch
    {
        "undone" => SizeOf(entry),
        "done" => Files(entry).Where(IsTexture).Sum(f => f.Length),
        "cleaned" => Files(entry).Where(IsTexture).Sum(f => f.Length), // left over when cleaning was interrupted
        _ => 0,
    };

    /// <summary>
    /// Deletes backup files for good. An undone change no longer needs them. Any other change loses its textures and with
    /// them the way back; its small files stay. The record always stays, so the history remains complete.
    /// </summary>
    /// <returns>Bytes freed.</returns>
    public long Clean(BackupEntry entry)
    {
        bool undone = entry.Manifest.Status == "undone"; if (Cleanable(entry) == 0) return 0;
        var gone = Files(entry).Where(f => undone || IsTexture(f)).ToList();
        // The record first: if this is interrupted, an incomplete backup must never look like a usable one.
        if (!undone) { entry.Manifest.Status = "cleaned"; SaveManifest(entry.Folder, entry.Manifest); }
        long freed = 0; foreach (var f in gone) { long n = f.Length; Unlock(f.FullName); f.Delete(); freed += n; }
        return freed;
    }

    /// <summary>Ends undo for an entry and for older ones that touch the same files, because files they need are about to be deleted.</summary>
    internal void EndUndo(string folder)
    {
        var e = List().First(e => string.Equals(e.Folder, folder, StringComparison.OrdinalIgnoreCase));
        e.Manifest.Status = "cleaned"; SaveManifest(e.Folder, e.Manifest);
    }

    /// <summary>What a file looked like before the entry, or null when the entry does not change an existing file there.</summary>
    public static string? Before(BackupEntry entry, FileChange change) => change.Backup == null ? null : Path.Combine(entry.Folder, change.Backup);

    /// <summary>Puts everything back the way it was before the entry. Refuses if a file was changed since.</summary>
    public void Undo(BackupEntry entry)
    {
        if (entry.Manifest.Status != "done")
            throw new InvalidOperationException(entry.Manifest.Status == "cleaned" ? "Undo is not available: the backup was deleted." : "This change has already been undone.");
        // Never start a restore that cannot finish.
        if (entry.Manifest.Changes.FirstOrDefault(c => c.Backup != null && !File.Exists(Path.Combine(entry.Folder, c.Backup))) is { } lost)
            throw new InvalidOperationException($"Undo is not available: the backup of {Path.GetFileName(lost.Path)} is missing.");
        foreach (var c in entry.Manifest.Changes)
        {
            var now = File.Exists(c.Path) ? Fingerprint(c.Path) : null;
            if (now != c.After)
                throw new InvalidOperationException(
                    $"{c.Path} was changed later. Undo newer changes first. Backup: {entry.Folder}");
        }
        RequireRecovered(entry.Manifest.Changes);
        // Marked pending first, so an interruption is finished by RecoverInterrupted.
        entry.Manifest.Status = "pending";
        SaveManifest(entry.Folder, entry.Manifest);
        Restore(entry.Folder, entry.Manifest);
        entry.Manifest.Status = "undone";
        SaveManifest(entry.Folder, entry.Manifest);
    }

    /// <summary>Rolls back anything left half done by a crash. Returns how many changes were rolled back.</summary>
    public int RecoverInterrupted() => RecoverInterrupted(out _);

    /// <param name="failed">Changes that could not be rolled back, with the reason. They are tried again the next time.</param>
    public int RecoverInterrupted(out List<string> failed)
    {
        int n = 0; failed = new();
        foreach (var e in List().Where(e => e.Manifest.Status == "pending"))
            try
            {
                Restore(e.Folder, e.Manifest);
                e.Manifest.Status = "undone";
                SaveManifest(e.Folder, e.Manifest);
                n++;
            }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { failed.Add($"{e.Manifest.Title}: {x.Message}"); }
        return n;
    }

    /// <summary>A half-done change must be rolled back before its files change again, or the rollback would destroy the newer change.</summary>
    internal void RequireRecovered(IEnumerable<FileChange> changes)
    {
        var files = changes.Select(c => c.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (List().Any(e => e.Manifest.Status == "pending" && e.Manifest.Changes.Any(c => files.Contains(c.Path))))
            throw new InvalidOperationException("An interrupted change to these files has not been rolled back yet. Restart SkinLocker.");
    }

    /// <summary>Windows neither replaces nor deletes read-only files, not even for an administrator.</summary>
    internal static void Unlock(string path)
    {
        if (File.Exists(path) && File.GetAttributes(path) is var a && (a & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, a & ~FileAttributes.ReadOnly);
    }

    internal static void Restore(string folder, BackupManifest m)
    {
        foreach (var c in Enumerable.Reverse(m.Changes))
        {
            Unlock(c.Path + FileTransaction.TempSuffix); File.Delete(c.Path + FileTransaction.TempSuffix);
            if (c.Backup != null)
            {
                var saved = Path.Combine(folder, c.Backup);
                // No backup means the interruption came before this file was touched.
                if (!File.Exists(saved)) continue;
                // Already the original, for example a file that was locked when the change failed.
                if (File.Exists(c.Path) && Fingerprint(c.Path) == Fingerprint(saved)) continue;
                var temp = c.Path + FileTransaction.TempSuffix;
                File.Copy(saved, temp, true);
                Unlock(c.Path); File.Move(temp, c.Path, true);
            }
            else if (c.Kind == ChangeKind.Create)
            {
                Unlock(c.Path); File.Delete(c.Path);
            }
        }
    }

    internal static void SaveManifest(string folder, BackupManifest m)
    {
        var path = Path.Combine(folder, ManifestName);
        using (var s = new FileStream(path + ".new", FileMode.Create, FileAccess.Write))
        {
            JsonSerializer.Serialize(s, m, Json);
            s.Flush(true);
        }
        File.Move(path + ".new", path, true);
    }

    internal static string Fingerprint(string path)
    {
        using var s = File.OpenRead(path);
        // Hashing every byte of a 90 MB texture is slow; its ends plus its length identify it well enough.
        const int part = 1 << 20;
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        h.AppendData(BitConverter.GetBytes(s.Length));
        var buf = new byte[part];
        h.AppendData(buf, 0, s.ReadAtLeast(buf, part, false));
        if (s.Length > part)
        {
            s.Position = Math.Max(part, s.Length - part);
            h.AppendData(buf, 0, s.ReadAtLeast(buf, part, false));
        }
        return Convert.ToHexString(h.GetHashAndReset());
    }
}

/// <summary>A group of file changes that either all happen or none do.</summary>
public sealed class FileTransaction
{
    internal const string TempSuffix = ".bsi-tmp";
    private readonly string _folder;
    private readonly BackupStore _store;
    private int _next;
    private readonly BackupManifest _manifest;
    private readonly List<(FileChange Change, byte[]? Data, string? Source)> _steps = new();

    internal FileTransaction(BackupStore store, string folder, string title)
    {
        _folder = folder; _store = store;
        _manifest = new BackupManifest { Title = title, When = DateTime.Now };
    }

    public string BackupFolder => _folder;

    public void Write(string path, byte[] data) => Queue(path, data, null);

    /// <summary>Copies a file in under a new name.</summary>
    public void CopyIn(string source, string path)
    {
        if (!File.Exists(source)) throw new FileNotFoundException("Texture not found: " + source, source);
        if (File.Exists(path)) throw new IOException(path + " already exists.");
        Queue(path, null, source);
    }

    /// <summary>Takes a file out of the game. It is kept in the backup folder.</summary>
    public void MoveOut(string path) =>
        _steps.Add((new FileChange { Path = path, Kind = ChangeKind.Remove, Backup = NextBackup(path) }, null, null));

    private void Queue(string path, byte[]? data, string? source)
    {
        _steps.RemoveAll(s => string.Equals(s.Change.Path, path, StringComparison.OrdinalIgnoreCase));
        var exists = File.Exists(path);
        _steps.Add((new FileChange
        {
            Path = path,
            Kind = exists ? ChangeKind.Write : ChangeKind.Create,
            Backup = exists ? NextBackup(path) : null,
        }, data, source));
    }

    private string NextBackup(string path) => $"{_next++:000}-{Path.GetFileName(path)}";

    public void Commit() => Commit(null);

    /// <param name="beforeSwap">Last chance to stop: throws when the game files must stay as they are.</param>
    public void Commit(Action? beforeSwap)
    {
        if (_steps.Count == 0) return;
        _store.RequireRecovered(_steps.Select(s => s.Change));
        Directory.CreateDirectory(_folder);
        _manifest.Changes = _steps.Select(s => s.Change).ToList();
        BackupStore.SaveManifest(_folder, _manifest);
        try
        {
            // Slow or failure-prone work first, while the game files are still untouched.
            foreach (var (c, data, source) in _steps)
            {
                if (c.Kind == ChangeKind.Remove) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(c.Path)!);
                if (source != null) File.Copy(source, c.Path + TempSuffix, true);
                else File.WriteAllBytes(c.Path + TempSuffix, data!);
                File.SetAttributes(c.Path + TempSuffix, FileAttributes.Normal);
                c.After = BackupStore.Fingerprint(c.Path + TempSuffix);
            }
            foreach (var (c, _, _) in _steps)
            {
                if (c.Backup == null) continue;
                var saved = Path.Combine(_folder, c.Backup);
                File.Copy(c.Path, saved + ".part", true);
                File.Move(saved + ".part", saved);
            }
            beforeSwap?.Invoke();
            foreach (var (c, _, _) in _steps)
            {
                BackupStore.Unlock(c.Path);
                if (c.Kind == ChangeKind.Remove) WhenFree(() => File.Delete(c.Path));
                else WhenFree(() => File.Move(c.Path + TempSuffix, c.Path, true));
            }
            _manifest.Status = "done";
            BackupStore.SaveManifest(_folder, _manifest);
        }
        catch
        {
            BackupStore.Restore(_folder, _manifest);
            _manifest.Status = "undone";
            BackupStore.SaveManifest(_folder, _manifest);
            throw;
        }
    }

    /// <summary>BMS or a virus scanner may be reading a file just now; that takes a moment, not a minute.</summary>
    private static void WhenFree(Action act)
    {
        for (int tries = 0; ; tries++)
            try { act(); return; }
            catch (Exception e) when (tries < 20 && (e is IOException or UnauthorizedAccessException)) { Thread.Sleep(100); }
    }
}
