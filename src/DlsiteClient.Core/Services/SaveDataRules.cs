namespace DlsiteClient.Core.Services;

public static class SaveDataRules
{
    public static bool IsSaveDirectoryName(string name) =>
        name.Equals("save", StringComparison.OrdinalIgnoreCase)
        || name.Equals("saves", StringComparison.OrdinalIgnoreCase)
        || name.Equals("savedata", StringComparison.OrdinalIgnoreCase);

    public static bool IsSaveFileName(string name)
    {
        var extension = Path.GetExtension(name).ToLowerInvariant();
        return extension is ".sav" or ".save" or ".rpgsave" or ".rmmzsave"
            || (name.StartsWith("Save", StringComparison.OrdinalIgnoreCase)
                && extension is ".rvdata" or ".rvdata2" or ".rxdata");
    }

    public static IReadOnlyList<string> EnumerateSaveFiles(string installPath) => Enumerate(installPath, false);

    public static IReadOnlyList<string> EnumerateSaveTargets(string installPath) => Enumerate(installPath, true);

    private static IReadOnlyList<string> Enumerate(string installPath, bool groupDirectories)
    {
        RecoveryPaths.RejectLinks(installPath);
        var results = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<(string Directory, string? SaveDirectory)>();
        pending.Push((installPath, null));
        while (pending.TryPop(out var item))
        {
            foreach (var entry in new DirectoryInfo(item.Directory).EnumerateFileSystemInfos())
            {
                if (RecoveryPaths.IsLink(entry.Attributes)) continue;
                if (entry is DirectoryInfo)
                {
                    if (entry.Name.Equals(RecoveryPaths.DirectoryName, StringComparison.OrdinalIgnoreCase)) continue;
                    var saveDirectory = item.SaveDirectory
                        ?? (IsSaveDirectoryName(entry.Name) ? entry.FullName : null);
                    pending.Push((entry.FullName, saveDirectory));
                }
                else if (item.SaveDirectory is not null || IsSaveFileName(entry.Name))
                {
                    var path = groupDirectories ? item.SaveDirectory ?? entry.FullName : entry.FullName;
                    results.Add(Path.GetRelativePath(installPath, path));
                }
            }
        }
        return results.Order(StringComparer.Ordinal).ToArray();
    }
}
