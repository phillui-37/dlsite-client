using DlsiteClient.Core.Models;

namespace DlsiteClient.Core.Services;

public static class ModArtifactDetector
{
    public const int MaxDepth = 16;
    public const int MaxEntries = 20_000;
    private static readonly HashSet<string> KnownDirectories = new(StringComparer.OrdinalIgnoreCase)
        { "BepInEx", "MelonLoader", "XUnity.AutoTranslator", "AutoTranslator", "Translator++", "ReiPatcher", "IPA", "Sybaris" };
    private static readonly HashSet<string> ConflictFiles = new(StringComparer.OrdinalIgnoreCase)
        { "winhttp.dll", "version.dll", "dinput8.dll", "dsound.dll", "dxgi.dll", "opengl32.dll" };
    private static readonly HashSet<string> KnownFiles = new(StringComparer.OrdinalIgnoreCase)
        { "doorstop_config.ini", "AutoTranslatorConfig.ini", "BepInEx.cfg", "MelonPreferences.cfg", "patch.rpa", "translation.rpa" };

    public static ModScanResult ScanInstallDirectory(string? installPath)
    {
        if (string.IsNullOrWhiteSpace(installPath)) return new([], false);
        try
        {
            var attrs = File.GetAttributes(installPath);
            if (RecoveryPaths.IsLink(attrs)) return new([], true);
            if ((attrs & FileAttributes.Directory) == 0) return new([], false);
        }
        catch (FileNotFoundException) { return new([], false); }
        catch (DirectoryNotFoundException) { return new([], false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { return new([], true); }
        try
        {
            for (string? ancestor = RecoveryPaths.Normalize(installPath); ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
            {
                try
                {
                    if (RecoveryPaths.IsLink(File.GetAttributes(ancestor))
                        && !RecoveryPaths.IsMacOsSystemRootLink(ancestor))
                        return new([], true);
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { return new([], true); }
        try { RecoveryPaths.RejectLinks(installPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BackupOperationException or ArgumentException)
        { return new([], true); }
        var root = RecoveryPaths.Normalize(installPath);
        var pending = new Queue<(string Dir, int Depth)>();
        pending.Enqueue((root, 0));
        var matches = new Dictionary<string, ModArtifactMatch>(StringComparer.OrdinalIgnoreCase);
        var scanned = 0;
        var incomplete = false;
        var stop = false;
        while (pending.Count > 0 && !stop)
        {
            var (directory, depth) = pending.Dequeue();
            try
            {
                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                {
                    if (++scanned > MaxEntries) { incomplete = true; stop = true; break; }
                    FileAttributes attributes;
                    try { attributes = entry.Attributes; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { incomplete = true; continue; }
                    if (RecoveryPaths.IsLink(attributes)) continue;
                    var relative = Path.GetRelativePath(root, entry.FullName).Replace('\\', '/');
                    if (entry is DirectoryInfo)
                    {
                        if (entry.Name.Equals(RecoveryPaths.DirectoryName, StringComparison.OrdinalIgnoreCase)) continue;
                        if (KnownDirectories.Contains(entry.Name))
                        {
                            Add(relative, entry.Name, ModArtifactConfidence.KnownModTool);
                            continue;
                        }
                        if (entry.Name.Equals("Mods", StringComparison.OrdinalIgnoreCase) || entry.Name.Equals("Mod", StringComparison.OrdinalIgnoreCase))
                            Add(relative, entry.Name, ModArtifactConfidence.PossibleConflict);
                        if (entry.Name.Equals("tl", StringComparison.OrdinalIgnoreCase)
                            && (relative.Equals("tl", StringComparison.OrdinalIgnoreCase)
                                || relative.Equals("game/tl", StringComparison.OrdinalIgnoreCase)))
                        {
                            try { if (Directory.EnumerateFileSystemEntries(entry.FullName).Any()) Add(relative, entry.Name, ModArtifactConfidence.PossibleConflict); }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { incomplete = true; }
                            continue;
                        }
                        if (depth < MaxDepth) pending.Enqueue((entry.FullName, depth + 1));
                        else incomplete = true;
                        continue;
                    }
                    if (KnownFiles.Contains(entry.Name)
                        || entry.Name.StartsWith("patch", StringComparison.OrdinalIgnoreCase) && entry.Name.EndsWith(".xp3", StringComparison.OrdinalIgnoreCase)
                        || entry.Name.EndsWith(".trans", StringComparison.OrdinalIgnoreCase))
                        Add(relative, entry.Name, ModArtifactConfidence.KnownModTool);
                    else if (ConflictFiles.Contains(entry.Name))
                        Add(relative, entry.Name, ModArtifactConfidence.PossibleConflict);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { incomplete = true; }
        }
        return new(matches.Values.OrderBy(m => m.RelativePath, StringComparer.Ordinal).ToArray(), incomplete);

        void Add(string relative, string name, ModArtifactConfidence confidence) =>
            matches.TryAdd(relative.Replace('\\', '/'), new(relative.Replace('\\', '/'), name, confidence));
    }
}
