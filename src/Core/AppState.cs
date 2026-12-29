using System.Text.Json;
using System.Text.Json.Nodes;

namespace BmsSkins.Core;

/// <summary>A slot of the rotary that the app has changed.</summary>
public sealed class SlotState
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    /// <summary>Set when the skin here was removed: the slot shows this other slot's skin until it is reused.</summary>
    public int? StandIn { get; set; }
    /// <summary>Material names per detail level, keyed by .bml file name.</summary>
    public Dictionary<string, string[]> Groups { get; set; } = new();
    /// <summary>Definitions of the materials the app created for this slot.</summary>
    public List<JsonNode> Materials { get; set; } = new();
}

public sealed class ModelState
{
    /// <summary>Skins the aircraft had before the app touched it. The count never goes below this.</summary>
    public int StockCount { get; set; }
    public List<SlotState> Slots { get; set; } = new();
    public SlotState? Slot(int index) => Slots.FirstOrDefault(s => s.Index == index);
    public int Total => Math.Max(StockCount, Slots.Count == 0 ? 0 : Slots.Max(s => s.Index) + 1);
}

/// <summary>What the app has installed, so it can name slots, reuse empty ones and re-add skins after an update.</summary>
public sealed class AppState
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public Dictionary<string, ModelState> Models { get; set; } = new();

    public static string Key(string modelsRoot, string id) =>
        Path.GetFullPath(modelsRoot).TrimEnd('\\', '/').ToLowerInvariant() + "|" + id;

    public static AppState Load(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<AppState>(File.ReadAllText(path)) ?? new() : new(); }
        catch (JsonException e) { throw new InvalidDataException($"{path} is damaged.", e); }
    }

    internal static AppState From(byte[] saved) => JsonSerializer.Deserialize<AppState>(saved)!;
    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, Json);
}
