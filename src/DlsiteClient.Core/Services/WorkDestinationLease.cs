using DlsiteClient.Platform;

namespace DlsiteClient.Core.Services;

internal static class WorkDestinationLease
{
    internal static string DirectoryFor(IPathConfig? paths) => Path.Combine(paths?.AppDataRoot ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify), "dlsite-client"), "work-locks");

    internal static FileStream Acquire(string directory, string destination)
    {
        var canonical = RecoveryPaths.Normalize(destination);
        if (OperatingSystem.IsWindows()) canonical = canonical.ToUpperInvariant();
        else if (OperatingSystem.IsMacOS()) canonical = RecoveryTreeCopy.ResolveMacOsLeasePath(canonical);
        try
        {
            Directory.CreateDirectory(directory);
            return new FileStream(Path.Combine(directory, RecoveryPaths.Hash(canonical) + ".lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new BackupOperationException("backup.busy", inner: ex);
        }
    }
}
