using System.Security.Cryptography;
using System.Text;

namespace DlsiteClient.Core.Services;

internal static class RecoveryPaths
{
    internal const string DirectoryName = ".dlsite-client";
    internal static StringComparer Comparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static string Normalize(string path) =>
        CanonicalizeMacOsSystemPrefix(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
    internal static string Hash(string path) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
    internal static bool IsLink(FileAttributes attributes) => (attributes & FileAttributes.ReparsePoint) != 0;

    internal static bool IsMacOsSystemRootLink(string path)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        if (path is not ("/var" or "/tmp" or "/etc")) return false;
        try
        {
            var target = new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: false)?.FullName;
            return string.Equals(target, "/private" + path, StringComparison.Ordinal);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static string CanonicalizeMacOsSystemPrefix(string path)
    {
        if (!OperatingSystem.IsMacOS()) return path;
        foreach (var root in new[] { "/var", "/tmp", "/etc" })
        {
            if ((path.Equals(root, StringComparison.Ordinal) || path.StartsWith(root + "/", StringComparison.Ordinal))
                && IsMacOsSystemRootLink(root))
                return "/private" + path;
        }
        return path;
    }

    internal static void RejectLinks(string path)
    {
        for (string? current = Normalize(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if (IsLink(File.GetAttributes(current)) && !IsMacOsSystemRootLink(current))
                    throw new BackupOperationException("backup.unsafePath");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    internal static IEnumerable<FileSystemInfo> WalkTree(string root, bool rejectLinks,
        CancellationToken ct = default)
    {
        RejectLinks(root);
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (IsLink(entry.Attributes))
                {
                    if (rejectLinks) throw new BackupOperationException("backup.unsafePath");
                    continue;
                }
                yield return entry;
                if (entry is DirectoryInfo child) pending.Push(child);
            }
        }
    }
}
