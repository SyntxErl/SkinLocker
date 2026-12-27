namespace BmsSkins.Core;

/// <summary>Where backups, settings and the list of added skins are kept.</summary>
/// <param name="Path">The folder in use.</param>
/// <param name="Former">Where versions before 1.0.2 kept it. Their backup records still name files there.</param>
public sealed record DataFolder(string Path, string? Former)
{
    public const string Name = "SkinLocker", FormerName = "BmsSkinInstaller";

    /// <summary>
    /// Finds the folder below <paramref name="parent"/>. The folder of an older version is renamed the first time. When that
    /// is not possible, for example because one of its files is open, it stays in use under its old name until the next start.
    /// </summary>
    public static DataFolder Open(string parent)
    {
        string now = System.IO.Path.Combine(parent, Name), former = System.IO.Path.Combine(parent, FormerName);
        if (!Directory.Exists(now) && Directory.Exists(former))
            try { Directory.Move(former, now); }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return new(former, null); }
        return new(now, former);
    }
}
