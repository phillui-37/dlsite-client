using System.Text.Json;
using DlsiteClient.Core.Models;
using DlsiteClient.Core.Serialization;

namespace DlsiteClient.Core.Services;

/// <summary>Stages an install beside the library; previous installs are retained for recovery.</summary>
public sealed class InstallStaging : IDisposable
{
    private readonly string _destination;
    private readonly string _recoveryRoot;
    private readonly BackupMetadata? _metadata;
    public string StagePath { get; }
    public string BackupPath { get; }

    public InstallStaging(string destination, string recoveryRoot, BackupMetadata? metadata = null)
    {
        _destination = RecoveryPaths.Normalize(destination);
        _metadata = metadata;
        _recoveryRoot = RecoveryPaths.Normalize(recoveryRoot);
        var id = Guid.NewGuid().ToString("N");
        StagePath = Path.Combine(_recoveryRoot, "staging", id);
        BackupPath = Path.Combine(_recoveryRoot, "backups", id);
        ValidatePaths();
        Directory.CreateDirectory(StagePath);
    }

    private void ValidatePaths()
    {
        RecoveryPaths.RejectLinks(_destination);
        RecoveryPaths.RejectLinks(_recoveryRoot);
        RecoveryPaths.RejectLinks(StagePath);
        RecoveryPaths.RejectLinks(Path.GetDirectoryName(BackupPath)!);
    }

    public void Commit(CancellationToken ct = default)
    {
        ValidatePaths();
        if (Directory.Exists(_destination))
            PreserveLocalFiles(_destination, StagePath, ct);
        ct.ThrowIfCancellationRequested();
        ValidatePaths();
        Directory.CreateDirectory(Path.GetDirectoryName(_destination)!);
        var hadInstall = Directory.Exists(_destination);
        if (hadInstall)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(BackupPath)!);
            // Save the original location beside the backup for manual recovery after power loss.
            try
            {
                File.WriteAllText(BackupPath + ".origin.txt", _destination);
                if (_metadata is not null)
                    File.WriteAllText(BackupPath + ".meta.json",
                        JsonSerializer.Serialize(_metadata, AppJsonContext.Default.BackupMetadata));
                Directory.Move(_destination, BackupPath);
            }
            catch
            {
                DeleteSidecars();
                throw;
            }
        }
        try
        {
            // No cancellation between the two renames. A failed move restores the old install.
            Directory.Move(StagePath, _destination);
        }
        catch
        {
            if (hadInstall && !Directory.Exists(_destination))
            {
                Directory.Move(BackupPath, _destination);
                DeleteSidecars();
            }
            throw;
        }
    }

    private static void PreserveLocalFiles(string source, string target, CancellationToken ct,
        bool saveDirectory = false)
    {
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            var dest = Path.Combine(target, entry.Name);
            if (entry is DirectoryInfo)
            {
                var isSave = saveDirectory || SaveDataRules.IsSaveDirectoryName(entry.Name);
                if (File.Exists(dest))
                {
                    if (!ContainsRecognizedSave(entry.FullName, ct, isSave)) continue;
                    File.Delete(dest);
                }
                Directory.CreateDirectory(dest);
                PreserveLocalFiles(entry.FullName, dest, ct, isSave);
            }
            else
            {
                var isSave = saveDirectory || SaveDataRules.IsSaveFileName(entry.Name);
                if (Directory.Exists(dest))
                {
                    if (!isSave) continue;
                    Directory.Delete(dest, recursive: true);
                }
                if (isSave || !File.Exists(dest)) File.Copy(entry.FullName, dest, overwrite: isSave);
            }
        }
    }

    private static bool ContainsRecognizedSave(string directory, CancellationToken ct, bool inSaveDirectory = false)
    {
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            if (entry is DirectoryInfo)
            {
                if (ContainsRecognizedSave(entry.FullName, ct, inSaveDirectory || SaveDataRules.IsSaveDirectoryName(entry.Name)))
                    return true;
            }
            else if (inSaveDirectory || SaveDataRules.IsSaveFileName(entry.Name))
            {
                return true;
            }
        }
        return false;
    }

    private void DeleteSidecars()
    {
        foreach (var extension in new[] { ".origin.txt", ".meta.json" })
        {
            try { File.Delete(BackupPath + extension); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public void Dispose()
    {
        // Never delete retained backups. A locked staging folder can be removed later.
        try
        {
            RecoveryPaths.RejectLinks(StagePath);
            if (Directory.Exists(StagePath)) Directory.Delete(StagePath, recursive: true);
        }
        catch (BackupOperationException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
