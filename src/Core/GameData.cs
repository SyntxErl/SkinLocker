using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace BmsSkins.Core;

public sealed record Theater(string Name, string ObjectDir, string ModelsRoot, string CampaignDir);

/// <summary>A Falcon BMS installation and its theaters.</summary>
public sealed class GameInstall
{
    public required string BaseDir { get; init; }
    public IReadOnlyList<Theater> Theaters { get; private init; } = Array.Empty<Theater>();

    public static string? FindBaseDir()
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Benchmark Sims");
        return root?.GetSubKeyNames().OrderByDescending(n => n, StringComparer.OrdinalIgnoreCase)
            .Select(n => { using var k = root.OpenSubKey(n); return k?.GetValue("baseDir") as string; })
            .Where(d => d != null && IsSupported(d)).OrderBy(d => IsNewer(d!) ? 1 : 0).FirstOrDefault();
    }

    /// <summary>The version this program was made for and tested with.</summary>
    public static readonly Version Made = new(4, 38);

    /// <summary>Version of the game in a folder, such as 4.38, or null when it cannot be told.</summary>
    public static Version? VersionOf(string dir)
    {
        var exe = Path.Combine(dir, "Bin", "x64", "Falcon BMS.exe"); if (!File.Exists(exe)) return null;
        var v = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe); return v.FileMajorPart > 0 ? new Version(v.FileMajorPart, v.FileMinorPart) : null;
    }
    public static bool IsSupported(string dir) => IsBaseDir(dir) && (VersionOf(dir) is not { } v || v >= Made);
    public static bool IsNewer(string dir) => VersionOf(dir) > Made;

    public static bool IsBaseDir(string dir) => Directory.Exists(Path.Combine(dir, "Data", "TerrData", "Objects", "Models"));

    public static GameInstall Open(string baseDir)
    {
        if (!IsBaseDir(baseDir)) throw new DirectoryNotFoundException($"{baseDir} is not a Falcon BMS 4.38 folder.");
        if (!IsSupported(baseDir)) throw new NotSupportedException($"{baseDir} holds Falcon BMS {VersionOf(baseDir)}. SkinLocker needs {Made} or newer.");
        var data = Path.Combine(baseDir, "Data");
        var list = new List<Theater>();
        var lst = Path.Combine(data, "TerrData", "TheaterDefinition", "theater.lst");
        foreach (var line in File.Exists(lst) ? File.ReadAllLines(lst) : Array.Empty<string>())
        {
            var tdf = Path.Combine(data, line.Trim());
            if (line.Trim().Length == 0 || line.TrimStart().StartsWith('#') || !File.Exists(tdf)) continue;
            var v = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in File.ReadAllLines(tdf, Encoding.Latin1))
            {
                var p = l.Trim().Split(new[] { ' ', '\t' }, 2, StringSplitOptions.TrimEntries);
                if (p.Length == 2 && !p[0].StartsWith('#')) v[p[0]] = p[1];
            }
            string Dir(string key, string fallback) => Path.GetFullPath(Path.Combine(data, v.GetValueOrDefault(key) is { Length: > 0 } d ? d : fallback));
            // Add-ons may carry only the data they change; the class tables then come from the main game.
            var objects = Dir("objectdir", @"TerrData\Objects");
            if (Directory.Exists(objects) && !File.Exists(Path.Combine(objects, "Falcon4_CT.xml"))) objects = Path.Combine(data, "TerrData", "Objects");
            var t = new Theater(v.GetValueOrDefault("name") ?? Path.GetFileNameWithoutExtension(tdf), objects,
                Path.Combine(Dir("3ddatadir", @"TerrData\Objects"), "Models"), Dir("campaigndir", "Campaign"));
            if (File.Exists(Path.Combine(t.ObjectDir, "Falcon4_CT.xml")) && Directory.Exists(t.ModelsRoot)) list.Add(t);
        }
        if (list.Count == 0)
            list.Add(new Theater("Korea KTO", Path.Combine(data, "TerrData", "Objects"), Path.Combine(data, "TerrData", "Objects", "Models"), Path.Combine(data, "Campaign")));
        return new GameInstall { BaseDir = baseDir, Theaters = list };
    }

    /// <summary>Campaign, save and mission files of a theater.</summary>
    public static IEnumerable<string> CampaignFiles(Theater t) => !Directory.Exists(t.CampaignDir) ? Array.Empty<string>()
        : Directory.EnumerateFiles(t.CampaignDir).Where(f => Path.GetExtension(f).ToLowerInvariant() is ".cam" or ".tac" or ".trn");
}

public sealed record Aircraft(string ModelId, string Name);

/// <summary>Which class-table entries are squadrons, and which aircraft model each one flies.</summary>
public sealed class GameDatabase
{
    private readonly Dictionary<int, Aircraft> _squadrons = new();
    private readonly HashSet<int> _flights = new();
    /// <summary>Aircraft whose model uses Materials.mtl, by name.</summary>
    public IReadOnlyList<Aircraft> Aircraft { get; }

    public GameDatabase(Theater theater)
    {
        var ct = Read(theater, "CT", "Domain", "Class", "Type", "EntityType", "EntityIdx", "GraphicsNormal");
        var vcd = Read(theater, "VCD", "CtIdx", "Name");
        var ucd = Read(theater, "UCD", Enumerable.Range(0, 16).Select(i => "VehicleCtIdx_" + i).ToArray());

        var names = new Dictionary<string, List<string>>();
        foreach (var v in vcd.Values)
            if (ct.TryGetValue(Int(v, "CtIdx"), out var c) && Int(c, "Domain") == 2 && Int(c, "Class") == 7 && v.GetValueOrDefault("Name") is { Length: > 0 } n && n != "aircraft")
            {
                if (!names.TryGetValue(c["GraphicsNormal"], out var l)) names[c["GraphicsNormal"]] = l = new();
                if (!l.Contains(n)) l.Add(n);
            }
        Aircraft = names.Where(n => ModelFolder.IsSupported(theater.ModelsRoot, n.Key))
            .Select(n => new Aircraft(n.Key, string.Join(" / ", n.Value))).OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();

        foreach (var (index, c) in ct)
        {
            if (Int(c, "EntityType") == 4 && Int(c, "Domain") == 2 && Int(c, "Class") == 6 && Int(c, "Type") == 1) _flights.Add(index);
            if (Int(c, "EntityType") != 4 || Int(c, "Domain") != 2 || Int(c, "Class") != 6 || Int(c, "Type") != 3) continue;
            Aircraft? found = null;
            if (ucd.TryGetValue(Int(c, "EntityIdx"), out var u))
                foreach (var i in Enumerable.Range(0, 16).Select(i => Int(u, "VehicleCtIdx_" + i)).Where(i => i > 0))
                    if (ct.TryGetValue(i, out var vc) && vcd.TryGetValue(Int(vc, "EntityIdx"), out var veh))
                    {
                        found = new Aircraft(vc.GetValueOrDefault("GraphicsNormal", "0"), veh.GetValueOrDefault("Name", "?"));
                        break;
                    }
            _squadrons[index] = found ?? new Aircraft("0", "Unknown aircraft");
        }
    }

    public bool IsSquadron(int classIndex, out Aircraft aircraft) => _squadrons.TryGetValue(classIndex, out aircraft!);

    public bool IsFlight(int classIndex) => _flights.Contains(classIndex);

    private static int Int(Dictionary<string, string> d, string k) =>
        d.TryGetValue(k, out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

    private static Dictionary<int, Dictionary<string, string>> Read(Theater t, string tag, params string[] fields)
    {
        // The files are 1-8 MB of flat, regular XML; scanning lines is several times faster than a parser.
        var want = fields.ToHashSet();
        var all = new Dictionary<int, Dictionary<string, string>>();
        Dictionary<string, string>? cur = null;
        var open = $"<{tag} Num=\"";
        foreach (var raw in File.ReadLines(Path.Combine(t.ObjectDir, $"Falcon4_{tag}.xml")))
        {
            var line = raw.AsSpan().Trim();
            if (line.StartsWith(open))
            {
                var num = line[open.Length..];
                all[int.Parse(num[..num.IndexOf('"')], CultureInfo.InvariantCulture)] = cur = new();
            }
            else if (cur != null && line.Length > 2 && line[0] == '<' && line[1] != '/')
            {
                int e = line.IndexOf('>'), z = line.LastIndexOf("</");
                if (e < 0 || z < e) continue;
                var name = line[1..e].ToString();
                if (want.Contains(name)) cur[name] = System.Net.WebUtility.HtmlDecode(line[(e + 1)..z].ToString()).Trim();
            }
        }
        return all;
    }
}
