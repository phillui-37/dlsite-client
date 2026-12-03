using System.Security.Cryptography;
using System.Text;

namespace DlsiteClient.Core.Services;

internal static class RecoveryPaths
{
    internal const string DirectoryName = ".dlsite-client";
    internal static StringComparer Comparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    internal static string Hash(string path) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
    internal static bool IsLink(FileAttributes attributes) => (attributes & FileAttributes.ReparsePoint) != 0;

    internal static void RejectLinks(string path)
    {
        for (string? current = Normalize(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if (IsLink(File.GetAttributes(current))) throw new BackupOperationException("backup.unsafePath");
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
