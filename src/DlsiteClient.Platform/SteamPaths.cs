namespace DlsiteClient.Platform;

public static class SteamPaths
{
    public static bool IsSteamRunning()
    {
        var processes = System.Diagnostics.Process.GetProcesses();
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    var name = process.ProcessName;
                    if (name.Equals("steam", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("steam.exe", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("steam_osx", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("steamwebhelper.exe", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
                catch (UnauthorizedAccessException) { }
            }
            return false;
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }

    public static string CanonicalDirectory(string path)
    {
        var remainingLinks = 64;
        return ResolveDirectory(Path.GetFullPath(path), ref remainingLinks);
    }

    private static string ResolveDirectory(string fullPath, ref int remainingLinks)
    {
        var root = Path.GetPathRoot(fullPath)!;
        var current = root;
        foreach (var segment in fullPath[root.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = new DirectoryInfo(Path.Combine(current, segment));
            current = directory.FullName;
            // Traverse-only ancestors can be invisible even when the account is accessible.
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0 &&
                directory.ResolveLinkTarget(returnFinalTarget: false) is { } target)
            {
                if (--remainingLinks < 0)
                    throw new IOException("Too many links in the Steam directory path.");
                current = ResolveDirectory(target.FullName, ref remainingLinks);
            }
        }
        return current;
    }

    public static IReadOnlyList<string> ExistingRoots(IEnumerable<string> paths, StringComparer comparer) =>
        paths.Where(Directory.Exists).Select(CanonicalDirectory).Distinct(comparer).ToArray();

    public static string? PersistentExecutable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        var fullPath = Path.GetFullPath(path);
        var name = Path.GetFileName(fullPath);
        return name.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            || name.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)
            || fullPath.StartsWith("/tmp/.mount_", StringComparison.Ordinal)
            ? null : fullPath;
    }
}
