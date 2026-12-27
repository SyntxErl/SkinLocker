using System.Buffers.Binary;
using System.Text;

namespace BmsSkins.Core;

public static class Lzss
{
    private const int Window = 4096, MaxLength = 17;

    public static byte[] Expand(ReadOnlySpan<byte> d, int size)
    {
        if (size < 0 || size > 64 << 20) throw new InvalidDataException("Damaged campaign file.");
        var o = new byte[size]; var w = new byte[Window];
        int p = 1, n = 0, i = 0, flags = 0, bit = 8;
        while (n < size)
        {
            if (bit == 8) { if (i >= d.Length) End(); flags = d[i++]; bit = 0; }
            if ((flags >> bit++ & 1) != 0)
            {
                if (i >= d.Length) End();
                o[n++] = w[p] = d[i++]; p = p + 1 & Window - 1;
            }
            else
            {
                if (i + 1 >= d.Length) End();
                int len = (d[i] >> 4) + 2, from = (d[i] & 15) << 8 | d[i + 1]; i += 2;
                if (len > size - n) throw new InvalidDataException("Damaged campaign file.");
                for (int k = 0; k < len; k++) { o[n++] = w[p] = w[from + k & Window - 1]; p = p + 1 & Window - 1; }
            }
        }
        return o;
    }

    private static void End() => throw new InvalidDataException("Damaged campaign file.");

    public static byte[] Compress(ReadOnlySpan<byte> s)
    {
        var o = new List<byte>(s.Length / 2 + 16);
        var head = new int[65536]; Array.Fill(head, -1);
        var prev = new int[s.Length];
        int flagAt = 0, bit = 8, i = 0;
        while (i < s.Length)
        {
            if (bit == 8) { flagAt = o.Count; o.Add(0); bit = 0; }
            int best = 0, at = 0, max = Math.Min(MaxLength, s.Length - i);
            if (max >= 2)
                for (int c = head[s[i] | s[i + 1] << 8]; c >= 0 && i - c < Window; c = prev[c])
                {
                    int l = 2;
                    while (l < max && s[c + l] == s[i + l]) l++;
                    if (l > best) { best = l; at = c; if (l == max) break; }
                }
            int step = 1;
            if (best >= 2)
            {
                int from = at + 1 & Window - 1;
                o.Add((byte)(best - 2 << 4 | from >> 8)); o.Add((byte)from);
                step = best;
            }
            else { o[flagAt] |= (byte)(1 << bit); o.Add(s[i]); }
            bit++;
            for (; step > 0; step--, i++)
                if (i + 1 < s.Length) { int h = s[i] | s[i + 1] << 8; prev[i] = head[h]; head[h] = i; }
        }
        return o.ToArray();
    }
}

/// <summary>A flight already planned in the file. It has its own copy of the skin for each of its four aircraft.</summary>
public sealed record Flight(int Offset, IReadOnlyList<int> Skins);

/// <param name="Skin">0-based skin slot, or -1 when the file leaves it unassigned.</param>
/// <param name="Id">The game's own id, which flights use to point at their squadron.</param>
public sealed record Squadron(int Offset, int Number, int Team, int CampId, Aircraft Aircraft, int Skin, ulong Id, IReadOnlyList<Flight> Flights)
{
    /// <summary>Planned flights with at least one aircraft that does not wear the squadron's skin.</summary>
    public int FlightsThatDiffer(int skin) => Flights.Count(f => f.Skins.Any(s => s != skin));
    public bool Uses(int slot) => Skin == slot || Flights.Any(f => f.Skins.Contains(slot));
    public int HighestSlot => Flights.SelectMany(f => f.Skins).Append(Skin).Max();
}

/// <summary>A .cam, .tac or .trn file. Only the skin numbers of squadrons and their flights can be changed; everything else is kept as is.</summary>
public sealed class CampaignFile
{
    // Record: type, 29 bytes common, 43 bytes unit, 1622 bytes squadron, ending with the skin number.
    private const int RecordSize = 2 + 29 + 43 + 1622;
    private readonly byte[] _file, _units;
    private readonly Entry? _uni;
    private readonly GameDatabase _db;
    private sealed record Entry(string Name, int Offset, int Size, int DirectoryAt);

    public string Path { get; }
    public IReadOnlyList<Squadron> Squadrons { get; }
    private readonly string?[] _teams = new string?[8];
    /// <summary>What the file itself calls a team. Every theater, and many a mission, has its own names.</summary>
    public string Team(int team) => team >= 0 && team < _teams.Length && _teams[team] is { } n && n.Any(char.IsLetterOrDigit) ? n : $"Team {team}";

    public static CampaignFile Load(string path, GameDatabase db) => new(path, File.ReadAllBytes(path), db);

    private CampaignFile(string path, byte[] file, GameDatabase db)
    {
        Path = path; _file = file; _db = db; _units = Array.Empty<byte>(); Squadrons = Array.Empty<Squadron>();
        try
        {
            var entries = Directory(file);
            _uni = entries.FirstOrDefault(e => e.Name.EndsWith(".uni", StringComparison.OrdinalIgnoreCase));
            var ver = entries.FirstOrDefault(e => e.Name.EndsWith(".ver", StringComparison.OrdinalIgnoreCase));
            if (_uni == null || _uni.Size < 10) return;
            if (entries.FirstOrDefault(e => e.Name.EndsWith(".tea", StringComparison.OrdinalIgnoreCase)) is { } tea) ReadTeams(file.AsSpan(tea.Offset, tea.Size));
            int size = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(_uni.Offset + 6));
            if (size == 0) return;
            if (ver == null || !int.TryParse(Encoding.ASCII.GetString(file, ver.Offset, ver.Size).Trim('\0', ' ', '\r', '\n'), out var v) || v < 105)
                throw new InvalidDataException("Unsupported file version: it does not store squadron skins.");
            _units = Lzss.Expand(file.AsSpan(_uni.Offset + 10, _uni.Size - 10), size);
            var squadrons = Find(_units, db);
            var flights = FindFlights(_units, db, v, squadrons.Select(s => s.Id).ToHashSet()).ToLookup(f => f.Squadron, f => f.Flight);
            Squadrons = squadrons.Select(s => s with { Flights = flights[s.Id].ToList() }).ToList();
        }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException)
        {
            throw new InvalidDataException($"{System.IO.Path.GetFileName(path)} is not a valid campaign file.", e);
        }
    }

    /// <summary>
    /// Team records: id (8 bytes), type (2), number (1), ... name at 453 (20 bytes), at least 802 bytes in all. Some carry a
    /// list of missions behind that, so the next record is looked for by its type and number.
    /// </summary>
    private void ReadTeams(ReadOnlySpan<byte> r)
    {
        const int Size = 802, Name = 453;
        for (int team = 0, p = 2; team < _teams.Length; team++)
            for (int q = p; q + Size <= r.Length; q++)
            {
                if (r[q + 10] != team || !r.Slice(q + 8, 2).SequenceEqual(r.Slice(10, 2))) continue;
                var name = r.Slice(q + Name, 20); int n = name.IndexOf((byte)0); if (n < 0 || name[..n].IndexOfAnyInRange((byte)0, (byte)31) >= 0) continue;
                _teams[team] = Encoding.Latin1.GetString(name[..n]).Trim(); p = q + Size; break;
            }
    }

    private static List<Entry> Directory(byte[] b)
    {
        int o = BinaryPrimitives.ReadInt32LittleEndian(b), n = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(o)); o += 4;
        if (n is < 1 or > 200) throw new ArgumentException("directory");
        var list = new List<Entry>();
        for (int i = 0; i < n; i++)
        {
            int l = b[o]; var name = Encoding.Latin1.GetString(b, o + 1, l); o += 1 + l;
            var e = new Entry(name, BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(o)), BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(o + 4)), o);
            _ = b.AsSpan(e.Offset, e.Size);
            list.Add(e); o += 8;
        }
        return list;
    }

    private static short I16(byte[] r, int p) => BinaryPrimitives.ReadInt16LittleEndian(r.AsSpan(p));

    private static List<Squadron> Find(byte[] r, GameDatabase db)
    {
        // Other unit kinds have layouts we do not need. A squadron is accepted only if its type is repeated inside
        // the record, it has no waypoints, its values make sense and another record (or the end) follows directly.
        var list = new List<Squadron>();
        for (int p = 0; p + RecordSize <= r.Length;)
        {
            int next = p + RecordSize;
            if (db.IsSquadron(I16(r, p) - 100, out var craft) && I16(r, p + 10) == I16(r, p) && I16(r, p + 72) == 0 && r[p + 28] < 8
                && (next == r.Length || next + 12 <= r.Length && I16(r, next) > 100 && I16(r, next) == I16(r, next + 10))
                && BinaryPrimitives.ReadInt32LittleEndian(r.AsSpan(next - 4)) is >= -1 and < 1000 and var skin)
            {
                list.Add(new Squadron(next - 4, I16(r, p + 68), r[p + 28], I16(r, p + 29), craft, skin, BinaryPrimitives.ReadUInt64LittleEndian(r.AsSpan(p + 2)), Array.Empty<Flight>()));
                p = next;
            }
            else p++;
        }
        return list;
    }

    /// <summary>Follows a flight record through its waypoints and loadouts to the skins of its four aircraft.</summary>
    private static IEnumerable<(ulong Squadron, Flight Flight)> FindFlights(byte[] r, GameDatabase db, int version, HashSet<ulong> squadrons)
    {
        for (int p = 0; p + 72 + 2 + 105 + 16 <= r.Length;)
        {
            if (!db.IsFlight(I16(r, p) - 100) || I16(r, p + 10) != I16(r, p) || r[p + 28] >= 8 || Flight(p) is not { } f) { p++; continue; }
            yield return (f.Squadron, f.Flight); p = f.Next;
        }

        (ulong Squadron, Flight Flight, int Next)? Flight(int start)
        {
            int count = I16(r, start + 72), q = start + 74; if (count is < 0 or > 100) return null;
            for (int i = 0; i < count; i++)
            {
                if (q + 18 > r.Length || r[q] > 3) return null;
                q += 18 + ((r[q] & 2) != 0 ? 45 : 0) + ((r[q] & 1) != 0 ? 4 : 0); // a target, a separate departure time
            }
            if (q + 105 > r.Length) return null;
            int loadouts = r[q + 50], skins = q + 105 + loadouts * 48, end = skins + 16 + (version >= 108 ? 8 : 0);
            if (loadouts > 4 || end > r.Length) return null;
            ulong squadron = BinaryPrimitives.ReadUInt64LittleEndian(r.AsSpan(q + 66 + loadouts * 48));
            if (!squadrons.Contains(squadron)) return null;
            var each = Enumerable.Range(0, 4).Select(i => BinaryPrimitives.ReadInt32LittleEndian(r.AsSpan(skins + i * 4))).ToList();
            if (each.Any(s => s is < -1 or >= 1000)) return null;
            // From version 109 some builds add one byte for each aircraft. The next record shows which kind this is.
            int next = Starts(end) ? end : version >= 109 && Starts(end + 4) ? end + 4 : -1;
            return next < 0 ? null : (squadron, new Flight(skins, each), next);
        }
        bool Starts(int at) => at == r.Length || at + 12 <= r.Length && I16(r, at) > 100 && I16(r, at) == I16(r, at + 10);
    }

    /// <summary>The whole file with new skin numbers. A squadron's planned flights get the same skin.</summary>
    /// <param name="skins">Squadron offset to 0-based skin slot.</param>
    public byte[] BuildWith(IReadOnlyDictionary<int, int> skins)
    {
        if (_uni == null) throw new InvalidOperationException("This file has no squadrons.");
        var units = (byte[])_units.Clone();
        foreach (var (offset, skin) in skins)
        {
            var squadron = Squadrons.FirstOrDefault(s => s.Offset == offset) ?? throw new ArgumentException("Unknown squadron.");
            foreach (var f in squadron.Flights) for (int i = 0; i < 4; i++) BinaryPrimitives.WriteInt32LittleEndian(units.AsSpan(f.Offset + i * 4), skin);
            BinaryPrimitives.WriteInt32LittleEndian(units.AsSpan(offset), skin);
        }
        var packed = Lzss.Compress(units);
        // Same layout BMS writes: the parts back to back, then the directory. Later parts just shift.
        int size = packed.Length + 10, at = _uni.Offset, end = at + _uni.Size, shift = size - _uni.Size;
        var o = new byte[_file.Length + shift];
        _file.AsSpan(0, at).CopyTo(o);
        BinaryPrimitives.WriteInt32LittleEndian(o.AsSpan(at), packed.Length + 6);
        _file.AsSpan(at + 4, 6).CopyTo(o.AsSpan(at + 4));
        packed.CopyTo(o, at + 10);
        _file.AsSpan(end).CopyTo(o.AsSpan(at + size));
        int Moved(int offset) => offset >= end ? offset + shift : offset;
        BinaryPrimitives.WriteInt32LittleEndian(o, Moved(BinaryPrimitives.ReadInt32LittleEndian(_file)));
        foreach (var e in Directory(_file))
        {
            int slot = Moved(e.DirectoryAt);
            BinaryPrimitives.WriteInt32LittleEndian(o.AsSpan(slot), Moved(e.Offset));
            BinaryPrimitives.WriteInt32LittleEndian(o.AsSpan(slot + 4), e == _uni ? size : e.Size);
        }

        // Read it back the way the game will before anyone relies on it.
        var check = new CampaignFile(Path, o, _db);
        if (!check._units.AsSpan().SequenceEqual(units)) throw new InvalidOperationException("Internal check failed. The file was not saved.");
        return o;
    }

    /// <summary>Content of every other part of the file, for checking that nothing else moved or changed.</summary>
    internal static Dictionary<string, byte[]> Parts(byte[] file) => Directory(file).ToDictionary(e => e.Name, e => file.AsSpan(e.Offset, e.Size).ToArray());
    internal byte[] Units => _units;
    /// <summary>False when another program, such as BMS, wrote the file after it was read.</summary>
    public bool IsUnchangedOnDisk() => File.Exists(Path) && File.ReadAllBytes(Path).AsSpan().SequenceEqual(_file);
}
