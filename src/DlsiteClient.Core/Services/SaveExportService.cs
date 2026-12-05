using System.Globalization;
using System.Text;
using DlsiteClient.Core.Models;
using Microsoft.Extensions.Logging;

namespace DlsiteClient.Core.Services;

public sealed record SaveExportResult(string ExportPath, int FileCount, long TotalBytes, string? LinuxPrefixHintPath);
public sealed record LudusaviExportResult(string FilePath, int EntryCount, string YamlContent, string? LinuxPrefixHintPath);

public sealed class SaveExportService(LibraryService library, ILogger<SaveExportService> logger,
    string? linuxDataHomeOverride = null)
{
    public string? GetLinuxPrefixHintPath(string installPath)
    {
        if (linuxDataHomeOverride is null && !OperatingSystem.IsLinux()) return null;
        var dataHome = linuxDataHomeOverride ?? Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrWhiteSpace(dataHome) || !Path.IsPathRooted(dataHome))
            dataHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        var compatRoot = Path.Combine(dataHome, "dlsite-client", "compatdata");
        var full = Path.GetFullPath(installPath);
        var primary = Path.Combine(compatRoot, RecoveryPaths.Hash(full));
        if (Directory.Exists(primary)) return primary;
        var normalized = RecoveryPaths.Normalize(installPath);
        if (!string.Equals(normalized, full, StringComparison.Ordinal))
        {
            var secondary = Path.Combine(compatRoot, RecoveryPaths.Hash(normalized));
            if (Directory.Exists(secondary)) return secondary;
        }
        return null;
    }

    public SaveExportResult ExportSaveSnapshot(string workno, string destinationParentDir, CancellationToken ct = default)
    {
        var (work, install) = GetInstall(workno);
        var parent = ValidateDestination(destinationParentDir, install);
        ct.ThrowIfCancellationRequested();
        var files = SaveDataRules.EnumerateSaveFiles(install);
        if (files.Count == 0) throw new BackupOperationException("saves.noSavesFound");

        var stem = Path.Combine(parent, work.Workno + "-saves-" +
            DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        var temp = Path.Combine(parent, ".tmp-dlsite-saves-" + Guid.NewGuid().ToString("N"));
        var prefixHint = GetLinuxPrefixHintPath(work.InstallPath ?? install);
        Directory.CreateDirectory(temp);
        try
        {
            long totalBytes = 0;
            foreach (var relative in files)
            {
                ct.ThrowIfCancellationRequested();
                var source = Path.Combine(install, relative);
                RecoveryPaths.RejectLinks(source);
                var target = Path.Combine(temp, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target);
                totalBytes += new FileInfo(target).Length;
            }

            for (var attempt = 1; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var target = attempt == 1 ? stem : stem + "-" + attempt.ToString(CultureInfo.InvariantCulture);
                try { Directory.Move(temp, target); }
                catch (IOException) when (Directory.Exists(target) || File.Exists(target)) { continue; }
                return new(target, files.Count, totalBytes, prefixHint);
            }
        }
        finally { CleanupTemp(temp, isDirectory: true); }
    }

    public string BuildLudusaviYaml(WorkItem work, string installPath, out int entryCount)
    {
        var install = ValidateInstall(work, installPath);
        var targets = SaveDataRules.EnumerateSaveTargets(install);
        entryCount = targets.Count;
        if (entryCount == 0) throw new BackupOperationException("saves.noSavesFound");
        var workName = ValidateScalar(work.WorkName ?? "", sanitize: true).Trim();
        var displayName = "DLsite " + ValidateScalar(work.Workno, sanitize: false);
        if (workName.Length > 0) displayName += " - " + workName;
        var yaml = new StringBuilder("customGames:\n  - name: ").Append(Quote(displayName)).Append("\n    files:\n");
        foreach (var relative in targets)
        {
            var path = Path.Combine(install, relative).Replace(Path.DirectorySeparatorChar, '/');
            ValidateScalar(path, sanitize: false);
            var escaped = new StringBuilder();
            foreach (var c in path)
                escaped.Append(c switch
                {
                    '*' => "[*]", '?' => "[?]", '[' => "[[]", ']' => "[]]", '{' => "[{]", '}' => "[}]",
                    _ => c.ToString(),
                });
            yaml.Append("      - ").Append(Quote(escaped.ToString())).Append('\n');
        }
        return yaml.ToString();
    }

    public LudusaviExportResult ExportLudusaviYaml(string workno, string destinationFolder,
        bool overwrite = false, CancellationToken ct = default)
    {
        var (work, install) = GetInstall(workno);
        var folder = ValidateDestination(destinationFolder, install);
        ct.ThrowIfCancellationRequested();
        var target = Path.Combine(folder, work.Workno + "-ludusavi.yaml");
        if (!overwrite && Path.Exists(target)) throw new BackupOperationException("saves.fileExists", target);
        var yaml = BuildLudusaviYaml(work, install, out var count);
        var prefixHint = GetLinuxPrefixHintPath(work.InstallPath ?? install);
        var temp = Path.Combine(folder, ".tmp-dlsite-saves-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(temp, yaml);
            ct.ThrowIfCancellationRequested();
            try { File.Move(temp, target, overwrite); }
            catch (IOException) when (!overwrite && Path.Exists(target))
            {
                throw new BackupOperationException("saves.fileExists", target);
            }
            return new(target, count, yaml, prefixHint);
        }
        finally { CleanupTemp(temp, isDirectory: false); }
    }

    private (WorkItem Work, string Install) GetInstall(string workno)
    {
        var work = library.GetWork(workno) ?? throw new BackupOperationException("saves.installMissing");
        if (string.IsNullOrWhiteSpace(work.Workno) || work.Workno is "." or ".."
            || work.Workno.Contains('/') || work.Workno.Contains('\\')
            || work.Workno.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new BackupOperationException("saves.invalidPath");
        return (work, ValidateInstall(work, work.InstallPath));
    }

    private static string ValidateInstall(WorkItem work, string? installPath)
    {
        if (!work.IsDownloaded) throw new BackupOperationException("saves.installMissing");
        return ValidateDirectory(installPath, "saves.installMissing");
    }

    internal static bool IsOrdinalSameOrChild(string parent, string child) =>
        string.Equals(child, parent, StringComparison.Ordinal)
        || (parent == "/"
            ? child.StartsWith("/", StringComparison.Ordinal)
            : child.StartsWith(parent + "/", StringComparison.Ordinal));

    private static string ValidateDestination(string path, string installPath)
    {
        var normalized = ValidateDirectory(path, "saves.invalidDestination");
        bool isInside;
        if (OperatingSystem.IsMacOS())
        {
            isInside = IsOrdinalSameOrChild(
                RecoveryTreeCopy.ResolveMacOsLeasePath(installPath, uppercaseWhenCaseInsensitive: false),
                RecoveryTreeCopy.ResolveMacOsLeasePath(normalized, uppercaseWhenCaseInsensitive: false));
        }
        else
        {
            var relative = Path.GetRelativePath(installPath, normalized);
            isInside = !Path.IsPathRooted(relative) && relative != ".."
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
        if (isInside
            || normalized.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Contains(RecoveryPaths.DirectoryName, StringComparer.OrdinalIgnoreCase))
            throw new BackupOperationException("saves.invalidDestination");
        return normalized;
    }

    private static string ValidateDirectory(string? path, string errorKey)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !Directory.Exists(path))
            throw new BackupOperationException(errorKey);
        try
        {
            var normalized = RecoveryPaths.Normalize(path);
            RecoveryPaths.RejectLinks(normalized);
            return normalized;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or BackupOperationException)
        {
            throw new BackupOperationException(errorKey, inner: ex);
        }
    }

    private static bool IsUnsupportedScalar(Rune rune) =>
        rune.Value is < 0x20 or (>= 0x7f and <= 0x9f) or 0x2028 or 0x2029 or (>= 0xfdd0 and <= 0xfdef)
        || (rune.Value & 0xfffe) == 0xfffe;

    private static string ValidateScalar(string value, bool sanitize)
    {
        var cleaned = sanitize ? new StringBuilder(value.Length) : null;
        for (var i = 0; i < value.Length;)
        {
            if (!Rune.TryGetRuneAt(value, i, out var rune))
            {
                if (!sanitize) throw new BackupOperationException("saves.invalidPath");
                cleaned!.Append(' ');
                i++;
            }
            else if (IsUnsupportedScalar(rune))
            {
                if (!sanitize) throw new BackupOperationException("saves.invalidPath");
                cleaned!.Append(' ');
                i += rune.Utf16SequenceLength;
            }
            else
            {
                cleaned?.Append(value, i, rune.Utf16SequenceLength);
                i += rune.Utf16SequenceLength;
            }
        }
        return cleaned?.ToString() ?? value;
    }
    private static string Quote(string value) => "'" + value.Replace("'", "''") + "'";

    private void CleanupTemp(string path, bool isDirectory)
    {
        try
        {
            if (!isDirectory) File.Delete(path);
            else if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not remove temporary save export {Path}", path);
        }
    }
}
