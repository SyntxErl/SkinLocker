using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BmsSkins.Core;

/// <summary>One detail level: Sets[s][m] is the material name used by skin s for material position m.</summary>
public sealed class Lod
{
    public required string BmlPath { get; init; }
    public string MtiPath => Path.ChangeExtension(BmlPath, ".mti");
    public List<string[]> Sets { get; init; } = new();
}

/// <param name="File">Path as written in Materials.mtl.</param>
/// <param name="Materials">Materials of the skin that use the file.</param>
public sealed record SkinTexture(string File, int Slot, IReadOnlyList<string> Materials);

public static class SkinTextures
{
    /// <summary>False for pilots, glass, lights and other parts a skin rarely changes.</summary>
    public static bool IsPaint(string material) => ModelFolder.IsPaint(material);
    /// <summary>A material name fit to show: "F-16CM 50 1".</summary>
    public static string Nice(string material) => Untagged(material).Replace('_', ' ');
    /// <summary>A name without the tag the app adds to keep its own files apart.</summary>
    public static string Untagged(string name) => Regex.Replace(name, @"_bsi[0-9a-f]{8}(_[0-9]+)?(?=\.|$)", "");
}

/// <summary>One folder under Objects\Models that uses Materials.mtl.</summary>
public sealed class ModelFolder
{
    private static readonly Regex SetsLine = new(@"^(\s*TextureSets\s*=\s*)(\d+)", RegexOptions.Multiline);
    private static readonly JsonSerializerOptions JsonOut = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private JsonNode _root = null!;
    private string _parentText = "";

    public required string ModelsRoot { get; init; }
    public required string Id { get; init; }
    public string Dir => Path.Combine(ModelsRoot, Id);
    public string ParentPath => Path.Combine(Dir, "Parent.dat");
    public string MaterialsPath => Path.Combine(Dir, "Materials.mtl");
    /// <summary>Name to show in the history; the folder number when nothing better is known.</summary>
    public string Label { get => _label ?? Id; set => _label = value; }
    private string? _label;
    public int SetCount { get; private set; }
    public List<Lod> Lods { get; } = new();
    /// <summary>Why skins cannot be edited at all, or null.</summary>
    public string? CannotEditReason { get; private set; }
    /// <summary>Why the number of skins cannot change, or null.</summary>
    public string? CannotAddReason { get; private set; }

    public static bool IsSupported(string modelsRoot, string id) =>
        File.Exists(Path.Combine(modelsRoot, id, "Materials.mtl")) && File.Exists(Path.Combine(modelsRoot, id, "Parent.dat"));

    /// <summary>Number of skins, without reading the rest of the model. 0 when it cannot be read.</summary>
    public static int ReadSetCount(string modelsRoot, string id)
    {
        try { return SetCountIn(Path.Combine(modelsRoot, id, "Parent.dat")); }
        catch (IOException) { return 0; }
    }
    internal static int SetCountIn(string parentDat) => SetsLine.Match(File.ReadAllText(parentDat, Encoding.Latin1)) is { Success: true } m ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0;

    /// <param name="groupSizes">Materials per skin for each .bml, when already known. Lets a model be read whose
    /// lists and skin count disagree because a game update replaced only some of the files.</param>
    public static ModelFolder Load(string modelsRoot, string id, IReadOnlyDictionary<string, int>? groupSizes = null)
    {
        var m = new ModelFolder { ModelsRoot = modelsRoot, Id = id };
        m._parentText = File.ReadAllText(m.ParentPath, Encoding.Latin1);
        var sets = SetsLine.Match(m._parentText);
        if (!sets.Success) throw new InvalidDataException($"{m.ParentPath} has no TextureSets line.");
        m.SetCount = int.Parse(sets.Groups[2].Value, CultureInfo.InvariantCulture);
        if (m.SetCount < 1) throw new InvalidDataException($"{m.ParentPath} has no skins.");
        try
        {
            m._root = JsonNode.Parse(File.ReadAllText(m.MaterialsPath),
                documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip })
                ?? throw new InvalidDataException(m.MaterialsPath + " is empty.");
            if (m._root["Materials"] is not JsonArray) throw new InvalidDataException(m.MaterialsPath + " has no material list.");
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { throw new InvalidDataException($"{m.MaterialsPath} is damaged. {e.Message}", e); }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match l in Regex.Matches(m._parentText, @"^\s*AddLOD\s*=\s*(.+?\.bml)\s", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            if (!seen.Add(Path.GetFileName(l.Groups[1].Value))) continue; // the MiG-21F-13 names one file for two distances
            var bml = Path.Combine(m.Dir, l.Groups[1].Value);
            if (!File.Exists(bml)) { m.CannotEditReason ??= "Not supported: a model file (.bml) is missing."; continue; }
            var lod = new Lod { BmlPath = bml };
            int version = BmlVersion(bml);
            if (version != 2)
            {
                // Old-format far LODs list texture numbers instead of materials. BMS starts reading at
                // (textures / skins) * skin, so with none or one it is always the first, however many skins there are.
                // A longer list is split between the skins and would shift if their number changed.
                if (version != 1 || BmlTextureCount(bml) > 1)
                    m.CannotAddReason ??= "Adding skins is not supported: a far LOD uses the old model format with per-skin textures. Replacing skins works.";
                continue;
            }
            if (File.Exists(lod.MtiPath))
            {
                var names = ReadLines(lod.MtiPath);
                if (groupSizes != null && groupSizes.TryGetValue(l.Groups[1].Value, out var size) && size > 0 && names.Length > 0 && names.Length % size == 0)
                {
                    lod.Sets.AddRange(names.Chunk(size));
                    m.Lods.Add(lod);
                    continue;
                }
                if (names.Length == 0 || names.Length % m.SetCount != 0)
                {
                    m.CannotEditReason ??= $"{Path.GetFileName(lod.MtiPath)} does not match TextureSets in Parent.dat.";
                    continue;
                }
                lod.Sets.AddRange(names.Chunk(names.Length / m.SetCount));
            }
            else if (m.SetCount == 1 || groupSizes != null) lod.Sets.Add(BmlMaterialNames(bml));
            else { m.CannotEditReason ??= "Not supported: a material list (.mti) is missing."; continue; }
            m.Lods.Add(lod);
        }
        if (m.Lods.Count == 0) m.CannotEditReason ??= "Not supported: no model files in the new format.";
        m.CannotAddReason ??= m.CannotEditReason;
        return m;
    }

    /// <summary>Counts lines as BMS does: only the nothing after a final line break is ignored.</summary>
    private static string[] ReadLines(string path)
    {
        var lines = File.ReadAllText(path, Encoding.Latin1).Split('\n').Select(x => x.TrimEnd('\r')).ToList();
        if (lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines.ToArray();
    }

    /// <summary>Unpacked size of a model file.</summary>
    internal static int BmlSize(string path)
    {
        var h = new byte[16];
        using var s = File.OpenRead(path);
        s.ReadExactly(h);
        return BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(12));
    }

    private static int BmlVersion(string path)
    {
        Span<byte> h = stackalloc byte[8];
        using var s = File.OpenRead(path);
        s.ReadExactly(h);
        return h[..4].SequenceEqual("BML\0"u8) ? BinaryPrimitives.ReadInt32LittleEndian(h[4..]) : 0;
    }

    /// <summary>The first part of a model file's content, unpacked.</summary>
    internal static byte[] BmlHead(string path, int length)
    {
        using var s = File.OpenRead(path);
        // The lists sit at the very start, so for those a slice of the packed file is enough.
        var buf = new byte[length <= 8192 ? Math.Min(s.Length, 256 * 1024) : s.Length];
        s.ReadExactly(buf);
        if (buf.Length < 34) throw new InvalidDataException(path + " is damaged.");
        int want = Math.Min(BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(12)), length);
        if (want < 8) throw new InvalidDataException(path + " is damaged.");
        return BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(8)) switch
        {
            0 => buf.AsSpan(28, Math.Min(want, buf.Length - 28)).ToArray(),
            1 => Lz4(buf, 28, want),
            2 => Lzma.Decode(buf.AsSpan(28, 5), buf, 33, want),
            _ => throw new InvalidDataException(path + " uses an unknown compression."),
        };
    }

    /// <summary>How many texture numbers a version 1 model file lists.</summary>
    internal static int BmlTextureCount(string path) => BinaryPrimitives.ReadInt32LittleEndian(BmlHead(path, 8).AsSpan(4));

    /// <summary>Material names built into a version 2 model file, used when there is no .mti beside it.</summary>
    internal static string[] BmlMaterialNames(string path)
    {
        var body = BmlHead(path, 8192);
        int count = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4)), p = 8;
        if (count is < 1 or > 100) throw new InvalidDataException(path + " has an unexpected material list.");
        var names = new string[count];
        for (int i = 0; i < count; i++)
        {
            int n = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(p));
            if (n is < 1 or > 200 || p + 4 + n > body.Length) throw new InvalidDataException(path + " has an unexpected material list.");
            names[i] = Encoding.Latin1.GetString(body, p + 4, n).TrimEnd('\0');
            p += 4 + n;
        }
        return names;
    }

    private static byte[] Lz4(byte[] b, int p, int size)
    {
        var o = new byte[size]; int n = 0;
        while (n < size)
        {
            int token = b[p++], lit = token >> 4;
            if (lit == 15) { int x; do { x = b[p++]; lit += x; } while (x == 255); }
            for (; lit > 0 && n < size; lit--) o[n++] = b[p++];
            if (n >= size) break;
            int dist = b[p] | b[p + 1] << 8, len = (token & 15) + 4; p += 2;
            if (len == 19) { int x; do { x = b[p++]; len += x; } while (x == 255); }
            if (dist == 0 || dist > n) throw new InvalidDataException("Damaged model file.");
            for (; len > 0 && n < size; len--, n++) o[n] = o[n - dist];
        }
        return o;
    }

    internal JsonArray Materials => (JsonArray)_root["Materials"]!;
    internal static string NameOf(JsonNode? mat) => (string?)mat?["Name"] ?? "";
    /// <remarks>Some stock lists and definitions differ in case only (MiG21 and Mig21).</remarks>
    internal JsonNode? FindMaterial(string name) => Materials.FirstOrDefault(x => NameOf(x) == name)
        ?? Materials.FirstOrDefault(x => string.Equals(NameOf(x), name, StringComparison.OrdinalIgnoreCase));
    internal static IEnumerable<(JsonNode Node, string File, int Slot)> TexturesIn(JsonNode? mat)
    {
        if (mat?["Textures"] is not JsonArray list) yield break;
        foreach (var t in list)
            if ((string?)t?["File"] is { Length: > 0 } f) yield return (t!, f, (int?)t!["Slot"] ?? -1);
    }

    public IEnumerable<string> MaterialsOf(int set) => Lods.SelectMany(l => l.Sets[set]).Distinct();

    // BMS has two glass types with the same textures. The older one ignores the roughness.
    private const string PlainGlass = "PBR-Glass", RoughGlass = "PBR-Glass-ARMW";
    private static string? GlassType(JsonNode? mat) => mat?["Template"] is JsonObject t && (string?)t["File"] == "PBR" && (string?)t["Material"] is PlainGlass or RoughGlass
        && TexturesIn(mat).Any(x => x.Slot == 1) ? (string?)mat["Template"]!["Material"] : null;
    internal static bool IsGlass(JsonNode? mat) => GlassType(mat) != null;
    internal static bool IsRough(JsonNode? mat) => GlassType(mat) == RoughGlass;
    internal static void SetRough(JsonNode mat, bool on) => mat["Template"]!["Material"] = on ? RoughGlass : PlainGlass;

    /// <summary>Whether BMS uses the roughness on the glass of a skin; null when the aircraft has no glass that can.</summary>
    public bool? GlassRoughness(int set) => MaterialsOf(set).Select(FindMaterial).Where(IsGlass).ToList() is { Count: > 0 } g ? g.All(IsRough) : null;

    /// <summary>
    /// Before 1.1.1, one file used for two places was stored once, and the two places could not be told apart again: the
    /// fin of the F-16 kept the normal map of its body. Such a place goes back to its stock texture, unless it gets a
    /// new one. Only in memory; it is written with the next change to the skin.
    /// </summary>
    public void Separate(int set)
    {
        // Every texture of an added skin with the one its stock material has in the same place.
        var all = MaterialsOf(set).Where(n => SkinTextures.Untagged(n) != n && FindMaterial(SkinTextures.Untagged(n)) != null)
            .SelectMany(n => TexturesIn(FindMaterial(n)).Zip(TexturesIn(FindMaterial(SkinTextures.Untagged(n)))))
            .Where(p => p.First.Slot == p.Second.Slot).ToList();
        foreach (var g in all.GroupBy(p => p.First.File, StringComparer.OrdinalIgnoreCase).ToList())
        {
            // The app names a file after the place it was made for.
            bool Own((JsonNode Node, string File, int Slot) stock) => string.Equals(SkinTextures.Untagged(g.Key), stock.File, StringComparison.OrdinalIgnoreCase);
            if (SkinTextures.Untagged(g.Key) == g.Key || !g.Any(p => Own(p.Second))) continue;
            foreach (var p in g.Where(p => !Own(p.Second))) p.First.Node["File"] = p.Second.File;
        }
    }

    /// <summary>Every texture file a skin uses, body textures first.</summary>
    public IReadOnlyList<SkinTexture> TexturesOf(int set) =>
        MaterialsOf(set).SelectMany(n => TexturesIn(FindMaterial(n)).Select(t => (Mat: n, t.File, t.Slot)))
            .GroupBy(x => x.File, StringComparer.OrdinalIgnoreCase)
            .Select(g => new SkinTexture(g.First().File, g.First().Slot, g.Select(x => x.Mat).Distinct().ToList()))
            .OrderBy(t => Rank(t)).ToList();

    private static readonly string[] Minor = { "pilot", "glass", "light", "serial", "burner", "canopy", "emis", "cockpit" };
    // Not "serial": on the F-16 that texture holds the whole fin.
    private static readonly string[] NotPaint = { "pilot", "glass", "light", "burner", "canopy", "cockpit", "emis" };
    internal static bool IsPaint(string material) => !NotPaint.Any(w => material.Contains(w, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The paint texture a skin has at a material position of the nearest detail level. Positions mean the same
    /// thing in every skin; the order of <see cref="TexturesOf"/> does not, because skins share some textures.
    /// </summary>
    public string? PaintAt(int set, int part) => Lods.Count == 0 || part < 0 || part >= Lods[0].Sets[set].Length ? null
        : TexturesIn(FindMaterial(Lods[0].Sets[set][part])).FirstOrDefault(t => t.Slot == 0).File;

    /// <summary>Whether the paint at a position is laid over other paint, such as markings.</summary>
    internal bool IsSeeThrough(int set, int part) => ((string?)FindMaterial(Lods[0].Sets[set][part])?["Template"]?["Material"])?.Contains("Alpha", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The texture another skin has in the place where this skin has a given one, or null.</summary>
    public string? Counterpart(int set, string file, int other) => Lods.SelectMany(l => l.Sets[set].Select((n, i) => (Name: n, Other: l.Sets[other][i])))
        .OrderBy(p => IsPaint(p.Name) ? 0 : 1)
        .SelectMany(p => TexturesIn(FindMaterial(p.Name)).Where(t => string.Equals(t.File, file, StringComparison.OrdinalIgnoreCase))
            .SelectMany(t => TexturesIn(FindMaterial(p.Other)).Where(o => o.Slot == t.Slot).Select(o => o.File))).FirstOrDefault();

    /// <summary>The position at which a skin uses a paint texture, or null.</summary>
    public int? PartOf(int set, string file)
    {
        if (Lods.Count == 0) return null;
        var hits = Enumerable.Range(0, Lods[0].Sets[set].Length).Where(i => string.Equals(PaintAt(set, i), file, StringComparison.OrdinalIgnoreCase)).ToList();
        return hits.Count == 0 ? null : hits.OrderBy(i => IsPaint(Lods[0].Sets[set][i]) ? 0 : 1).First();
    }

    internal static bool IsMinor(string material) => Minor.Any(w => material.Contains(w, StringComparison.OrdinalIgnoreCase));
    private static int Rank(SkinTexture t)
    {
        bool minor = t.Materials.All(IsMinor);
        return (minor ? 10 : 0) + (t.Slot is >= 0 and < 9 ? t.Slot : 9);
    }

    public string FullPath(string file) => file.Contains('/') || file.Contains('\\')
        ? Path.GetFullPath(Path.Combine(ModelsRoot, file)) : Path.Combine(Dir, file);

    internal byte[] MaterialsBytes() => new UTF8Encoding(false).GetBytes(_root.ToJsonString(JsonOut));
    internal byte[] ParentBytes() => Encoding.Latin1.GetBytes(SetsLine.Replace(_parentText, m => m.Groups[1].Value + SetCount.ToString(CultureInfo.InvariantCulture), 1));
    internal static byte[] MtiBytes(Lod l) => Encoding.Latin1.GetBytes(string.Join("\r\n", l.Sets.SelectMany(s => s)));
    internal void ChangeCount(int count) => SetCount = count;
}
