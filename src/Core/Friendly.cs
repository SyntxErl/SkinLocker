using System.IO.Compression;
using System.Text.RegularExpressions;

namespace BmsSkins.Core;

/// <summary>Search that does not care about case, dashes or word order: "f16 50" finds "F-16CM-50". A slash means "or".</summary>
public static class Search
{
    private static string Plain(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    public static bool Matches(string text, string query)
    {
        var plain = Plain(text);
        return query.Split('/').Where((q, i) => i == 0 || q.Trim().Length > 0).Any(q => q.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Plain).All(plain.Contains));
    }
}

public static class AircraftFamily
{
    public const string Others = "Others";
    private static readonly Regex Type = new(@"^([A-Za-z]+-?\d+)|^([A-Za-z]+)");

    /// <summary>"F-16" for F-16CM-50, "Tornado" for Tornado GR.4.</summary>
    public static string Of(string name) => Type.Match(name) is { Success: true } m ? m.Value : name;

    /// <summary>Puts aircraft in families, by name. A type on its own goes under <see cref="Others"/>, at the end.</summary>
    public static IReadOnlyList<(string Family, Aircraft Aircraft)> Group(IEnumerable<Aircraft> all) =>
        all.GroupBy(a => Of(a.Name), StringComparer.OrdinalIgnoreCase)
            .SelectMany(g => g.Select(a => (Family: g.Count() > 1 ? g.Key : Others, Aircraft: a)))
            .OrderBy(x => x.Family == Others).ThenBy(x => x.Family, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Aircraft.Name, StringComparer.OrdinalIgnoreCase).ToList();
}

/// <summary>Finds DDS files in whatever the user hands over: files, folders or zip archives.</summary>
public static class SkinSource
{
    private const long Limit = 6L << 30;

    /// <param name="scratch">Folder for unpacked textures. The caller deletes it when done.</param>
    public static List<string> Collect(IEnumerable<string> paths, string scratch)
    {
        var found = new List<string>();
        foreach (var p in paths)
        {
            if (Directory.Exists(p))
                found.AddRange(Directory.EnumerateFiles(p, "*.dds", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 6 }).Take(200));
            else if (p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) found.AddRange(Unpack(p, scratch));
            else if (Path.GetExtension(p).ToLowerInvariant() is ".rar" or ".7z")
                throw new InvalidDataException($"{Path.GetFileName(p)} is not supported. Extract it first, or use a zip.");
            else found.Add(p);
        }
        return found;
    }

    private static List<string> Unpack(string zip, string scratch)
    {
        var made = new List<string>(); long total = 0;
        using var z = ZipFile.OpenRead(zip);
        foreach (var e in z.Entries.Where(e => e.Name.EndsWith(".dds", StringComparison.OrdinalIgnoreCase)).Take(200))
        {
            if ((total += e.Length) > Limit) throw new InvalidDataException($"{Path.GetFileName(zip)} is too large.");
            // Only the plain file name is used, so an archive cannot place files anywhere else.
            var name = string.Join("_", e.Name.Split(Path.GetInvalidFileNameChars()));
            var dir = scratch; for (int i = 2; File.Exists(Path.Combine(dir, name)); i++) dir = Path.Combine(scratch, i.ToString());
            Directory.CreateDirectory(dir); var to = Path.Combine(dir, name);
            using (var from = e.Open()) using (var into = File.Create(to))
            {
                var buf = new byte[1 << 20]; long left = e.Length; int n;
                while ((n = from.Read(buf)) > 0) { if ((left -= n) < 0) throw new InvalidDataException($"{Path.GetFileName(zip)} is damaged."); into.Write(buf, 0, n); }
            }
            made.Add(to);
        }
        return made;
    }
}
