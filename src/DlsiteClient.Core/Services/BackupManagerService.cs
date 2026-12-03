using System.Text.Json;
using DlsiteClient.Core.Models;
using DlsiteClient.Core.Serialization;
using DlsiteClient.Core.Storage;
using DlsiteClient.Platform;
using Microsoft.Extensions.Logging;

namespace DlsiteClient.Core.Services;

public sealed class BackupOperationException(string errorKey, string? message = null, Exception? inner = null)
    : Exception(message ?? errorKey, inner)
{
    public string ErrorKey { get; } = errorKey;
}

public sealed record BackupEntry(string BackupId, string Workno, string BackupPath, string RecoveryRoot,
    string? OriginPath, DateTimeOffset CreatedAtUtc, bool IsApproximateDate, long SizeBytes,
    string? RecordedLocalUpdateDate, bool IsVerified);
public sealed record BackupStorageSummary(int VerifiedCount, long VerifiedTotalBytes,
    int UnverifiedCount, long UnverifiedTotalBytes);
public sealed record PrunePreview(int KeepLatestPerWork, IReadOnlyList<BackupEntry> Targets, long TotalBytes);
public sealed record PruneResult(int DeletedCount, long ReclaimedBytes, int FailedCount);
public sealed record RestoreBackupResult(string Workno, string RestoredBackupId, string SafetyBackupPath,
    string? RestoredLocalUpdateDate);

public sealed class BackupManagerService(
    LibraryDatabase db, LibraryService library, SettingsService settings, IPathConfig paths,
    LauncherService launcher, DownloadQueueService downloads, ILogger<BackupManagerService> logger)
{
    internal Action<string>? BeforeRestoreEntryOpen { get; set; }
    internal Action<string>? BeforePruneDestinationLock { get; set; }

    public IReadOnlyList<BackupEntry> ListBackupsForWork(string workno)
    {
        var works = db.GetAllWorks();
        var work = works.FirstOrDefault(w => w.Workno == workno);
        if (work is null) return [];
        var root = GetRecoveryRoot(work);
        return Discover(works).Where(entry => entry.Workno == workno
            || (!entry.IsVerified && RecoveryPaths.Comparer.Equals(entry.RecoveryRoot, root))).ToArray();
    }

    public IReadOnlyList<BackupEntry> ListAllBackups() => Discover(db.GetAllWorks());

    public BackupStorageSummary GetStorageSummary()
    {
        var entries = ListAllBackups().ToLookup(entry => entry.IsVerified);
        return new(entries[true].Count(), entries[true].Sum(entry => entry.SizeBytes),
            entries[false].Count(), entries[false].Sum(entry => entry.SizeBytes));
    }

    public RestoreBackupResult RestoreBackup(string workno, string backupId, CancellationToken ct = default)
    {
        var destination = GetDestination(workno);
        using var lease = LockDestination(destination);
        var entry = Revalidate(workno, backupId, destination, ct);
        var work = db.GetWork(workno)!;
        if (!Directory.Exists(destination)) throw new BackupOperationException("backup.installMissing");

        using var staging = new InstallStaging(destination, entry.RecoveryRoot,
            new BackupMetadata(workno, DateTimeOffset.UtcNow, work.LocalUpdateDate));
        RecoveryTreeCopy.Copy(entry.BackupPath, staging.StagePath, BeforeRestoreEntryOpen, ct);
        CheckBusy(workno);
        staging.Commit(ct);
        try
        {
            db.SetDownloaded(workno, true, destination, entry.RecordedLocalUpdateDate);
            library.Reload();
        }
        catch (Exception ex)
        {
            throw new BackupOperationException("backup.restoreDbFailed", inner: ex);
        }
        return new(workno, entry.BackupId, staging.BackupPath, entry.RecordedLocalUpdateDate);
    }

    public void DeleteBackup(string workno, string backupId, CancellationToken ct = default) =>
        Delete(workno, backupId, ct);

    public PrunePreview PreviewPrune(int keepLatestPerWork)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(keepLatestPerWork);
        var targets = ListAllBackups().Where(entry => entry.IsVerified)
            .GroupBy(entry => entry.Workno).SelectMany(group => group.Skip(keepLatestPerWork)).ToArray();
        return new(keepLatestPerWork, targets, targets.Sum(entry => entry.SizeBytes));
    }

    public PruneResult PruneLibraryBackups(int keepLatestPerWork, IReadOnlySet<string>? allowedBackupIds = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var preview = PreviewPrune(keepLatestPerWork);
        var deleted = 0;
        var failed = 0;
        long reclaimed = 0;
        foreach (var group in preview.Targets
            .Where(entry => allowedBackupIds is null || allowedBackupIds.Contains(entry.BackupId))
            .GroupBy(entry => entry.Workno))
        {
            ct.ThrowIfCancellationRequested();
            var destination = NormalizeInstall(db.GetWork(group.Key)?.InstallPath);
            var destinationKey = destination ?? UninstalledWorkKey(group.Key);
            BeforePruneDestinationLock?.Invoke(group.Key);
            try
            {
                using var lease = LockDestination(destinationKey);
                CheckBusy(group.Key);
                var current = ListBackupsForWork(group.Key).Where(entry => entry.IsVerified);
                foreach (var entry in current.Skip(keepLatestPerWork))
                {
                    if (allowedBackupIds is not null && !allowedBackupIds.Contains(entry.BackupId)) continue;
                    // Serialize retention decisions across all former destinations of an uninstalled work.
                    try
                    {
                        using var entryLease = destination is null ? LockDestination(entry.OriginPath ?? entry.BackupPath) : null;
                        var verified = Revalidate(entry.Workno, entry.BackupId, destination, ct);
                        if (verified != entry) throw new BackupOperationException("backup.unverified");
                        reclaimed += DeleteVerified(verified, ct);
                        deleted++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BackupOperationException)
                    {
                        failed++;
                        logger.LogWarning(ex, "Could not delete backup {BackupId}", entry.BackupId);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BackupOperationException)
            {
                failed += group.Count();
                logger.LogWarning(ex, "Could not prune backups for {Workno}", group.Key);
            }
        }
        foreach (var root in GetRecoveryRoots(db.GetAllWorks()))
        {
            ct.ThrowIfCancellationRequested();
            var trash = Path.Combine(root, "trash");
            if (!IsSafeDirectory(trash)) continue;
            try
            {
                using var lease = LockDestination(trash);
                CleanTrash(root, trash, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BackupOperationException)
            {
                logger.LogWarning(ex, "Could not clean backup trash in {TrashPath}", trash);
            }
        }
        return new(deleted, reclaimed, failed);
    }

    private void Delete(string workno, string backupId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var destination = NormalizeInstall(db.GetWork(workno)?.InstallPath);
        using var workLease = destination is null ? LockDestination(UninstalledWorkKey(workno)) : null;
        var initial = destination is null ? FindVerifiedBackup(workno, backupId) : null;
        using var lease = LockDestination(destination ?? initial!.OriginPath ?? initial.BackupPath);
        var entry = Revalidate(workno, backupId, destination, ct);
        if (initial is not null && initial != entry) throw new BackupOperationException("backup.unverified");
        DeleteVerified(entry, ct);
    }

    private long DeleteVerified(BackupEntry entry, CancellationToken ct)
    {
        var trash = Path.Combine(entry.RecoveryRoot, "trash");
        using var trashLease = LockDestination(trash);
        RecoveryPaths.RejectLinks(trash);
        Directory.CreateDirectory(trash);
        CleanTrash(entry.RecoveryRoot, trash, ct);
        ct.ThrowIfCancellationRequested();
        CheckBusy(entry.Workno);
        var target = Path.Combine(trash, entry.BackupId);
        Directory.Move(entry.BackupPath, target);
        DeleteTrash(entry.RecoveryRoot, target, CancellationToken.None);
        return entry.SizeBytes;
    }

    private void CleanTrash(string recoveryRoot, string trash, CancellationToken ct)
    {
        RecoveryPaths.RejectLinks(trash);
        RecoveryPaths.RejectLinks(Path.Combine(recoveryRoot, "backups"));
        foreach (var stale in new DirectoryInfo(trash).EnumerateDirectories())
        {
            ct.ThrowIfCancellationRequested();
            if (!IsBackupId(stale.Name)) continue;
            // Keep sidecars if an active backup with the same ID still exists.
            if (Directory.Exists(Path.Combine(recoveryRoot, "backups", stale.Name))) continue;
            try { DeleteTrash(recoveryRoot, stale.FullName, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BackupOperationException)
            {
                logger.LogWarning(ex, "Could not clean backup trash {TrashPath}", stale.FullName);
            }
        }
    }

    private static void DeleteTrash(string recoveryRoot, string trashPath, CancellationToken ct)
    {
        EnsureSafeTree(trashPath, ct);
        var sidecarBase = Path.Combine(recoveryRoot, "backups", Path.GetFileName(trashPath));
        File.Delete(sidecarBase + ".origin.txt");
        File.Delete(sidecarBase + ".meta.json");
        Directory.Delete(trashPath, recursive: true);
    }

    private BackupEntry Revalidate(string workno, string backupId, string? destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CheckBusy(workno);
        if (!IsBackupId(backupId)) throw new BackupOperationException("backup.unverified");
        if (!RecoveryPaths.Comparer.Equals(NormalizeInstall(db.GetWork(workno)?.InstallPath), destination))
            throw new BackupOperationException("backup.unverified");
        if (destination is not null)
        {
            RecoveryPaths.RejectLinks(destination);
            if (Path.GetDirectoryName(destination) is not { } parent)
                throw new BackupOperationException("backup.unsafePath");
            RecoveryPaths.RejectLinks(Path.Combine(parent, RecoveryPaths.DirectoryName, "backups", backupId));
        }
        var entry = FindVerifiedBackup(workno, backupId);
        EnsureSafeTree(entry.BackupPath, ct);
        return entry;
    }

    private BackupEntry FindVerifiedBackup(string workno, string backupId)
    {
        if (!IsBackupId(backupId)) throw new BackupOperationException("backup.unverified");
        var entries = Discover(db.GetAllWorks(), backupId);
        if (entries.Count != 1 || entries[0] is not { IsVerified: true } entry || entry.Workno != workno)
            throw new BackupOperationException("backup.unverified");
        return entry;
    }

    private static void EnsureSafeTree(string path, CancellationToken ct)
    {
        foreach (var _ in RecoveryPaths.WalkTree(path, rejectLinks: true, ct)) { }
    }

    private string GetDestination(string workno) =>
        NormalizeInstall(db.GetWork(workno)?.InstallPath) ?? throw new BackupOperationException("backup.installMissing");

    private string UninstalledWorkKey(string workno) =>
        Path.Combine(paths.AppDataRoot, "uninstalled-works", RecoveryPaths.Hash(workno));

    private FileStream LockDestination(string destination) =>
        WorkDestinationLease.Acquire(WorkDestinationLease.DirectoryFor(paths), destination);

    private void CheckBusy(string workno)
    {
        if (launcher.GetLaunchState(workno) is GameLaunchState.Preparing or GameLaunchState.Starting or GameLaunchState.Running || downloads.IsWorkActive(workno))
            throw new BackupOperationException("backup.workBusy");
    }

    private IReadOnlyList<BackupEntry> Discover(IReadOnlyList<WorkItem> works, string? backupId = null)
    {
        var knownWorks = works.ToDictionary(work => work.Workno, StringComparer.Ordinal);
        var installs = works.Select(work => (work.Workno, Path: NormalizeInstall(work.InstallPath)))
            .ToLookup(work => work.Path, RecoveryPaths.Comparer);
        var result = new List<BackupEntry>();
        foreach (var root in GetRecoveryRoots(works))
        {
            var backups = Path.Combine(root, "backups");
            if (!IsSafeDirectory(backups)) continue;
            try
            {
                foreach (var dir in new DirectoryInfo(backups).EnumerateDirectories())
                {
                    if (!IsBackupId(dir.Name) || RecoveryPaths.IsLink(dir.Attributes)
                        || (backupId is not null && !string.Equals(dir.Name, backupId, StringComparison.Ordinal))) continue;
                    result.Add(ReadEntry(dir, root, knownWorks, installs));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not read backups in {BackupRoot}", backups);
            }
        }
        return result.OrderByDescending(entry => entry.CreatedAtUtc)
            .ThenBy(entry => entry.BackupId, StringComparer.Ordinal)
            .ThenBy(entry => entry.BackupPath, StringComparer.Ordinal).ToArray();
    }

    private HashSet<string> GetRecoveryRoots(IReadOnlyList<WorkItem> works)
    {
        var roots = new HashSet<string>(RecoveryPaths.Comparer);
        foreach (var work in works)
            if (GetRecoveryRoot(work) is { } root) roots.Add(root);
        if (NormalizeInstall(settings.Current.LibraryDirectory) is { } libraryRoot)
        {
            Scan(libraryRoot, 2, roots);
            Scan(Path.Combine(libraryRoot, "Game"), 2, roots);
        }
        return roots;
    }

    private BackupEntry ReadEntry(DirectoryInfo dir, string root, Dictionary<string, WorkItem> knownWorks,
        ILookup<string?, (string Workno, string? Path)> installs)
    {
        var originFile = dir.FullName + ".origin.txt";
        var metadataFile = dir.FullName + ".meta.json";
        var approximate = true;
        DateTimeOffset date = dir.LastWriteTimeUtc;
        string? origin = null;
        string? revision = null;
        var workno = "";
        var verified = false;
        try
        {
            var hasOrigin = TryGetSidecar(originFile);
            if (hasOrigin)
            {
                date = File.GetLastWriteTimeUtc(originFile);
                origin = NormalizeInstall(File.ReadAllText(originFile));
            }
            var owners = origin is null ? [] : installs[origin].ToArray();
            if (owners.Length == 1) workno = owners[0].Workno;
            if (TryGetSidecar(metadataFile))
            {
                using var json = File.OpenRead(metadataFile);
                var metadata = JsonSerializer.Deserialize(json, AppJsonContext.Default.BackupMetadata);
                if (metadata is not null && !string.IsNullOrWhiteSpace(metadata.Workno))
                {
                    workno = metadata.Workno;
                    date = metadata.CreatedAtUtc.ToUniversalTime();
                    approximate = false;
                    revision = metadata.LocalUpdateDate;
                    verified = knownWorks.TryGetValue(workno, out var work)
                        && (!hasOrigin || (origin is not null
                            && owners.All(owner => owner.Workno == workno)
                            && (string.IsNullOrWhiteSpace(work.InstallPath)
                                || RecoveryPaths.Comparer.Equals(NormalizeInstall(work.InstallPath), origin))));
                }
            }
            else verified = owners.Length == 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or BackupOperationException)
        {
            logger.LogDebug(ex, "Invalid backup sidecars for {BackupPath}", dir.FullName);
        }

        long size = 0;
        try
        {
            foreach (var file in RecoveryPaths.WalkTree(dir.FullName, rejectLinks: false).OfType<FileInfo>())
                size += file.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BackupOperationException)
        {
            verified = false;
            logger.LogWarning(ex, "Could not read backup contents in {BackupPath}", dir.FullName);
        }
        return new(dir.Name, workno, dir.FullName, root, origin, date, approximate, size, revision, verified);
    }

    private static bool TryGetSidecar(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new BackupOperationException("backup.unsafePath");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private void Scan(string directory, int depth, HashSet<string> roots)
    {
        if (!IsSafeDirectory(directory)) return;
        roots.Add(Path.Combine(directory, RecoveryPaths.DirectoryName));
        if (depth == 0) return;
        try
        {
            foreach (var child in new DirectoryInfo(directory).EnumerateDirectories())
            {
                if (RecoveryPaths.IsLink(child.Attributes)
                    || child.Name.Equals(RecoveryPaths.DirectoryName, StringComparison.OrdinalIgnoreCase)) continue;
                Scan(child.FullName, depth - 1, roots);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not scan {LibraryPath}", directory);
        }
    }

    private static bool IsSafeDirectory(string path)
    {
        if (!Directory.Exists(path)) return false;
        try { RecoveryPaths.RejectLinks(path); return true; }
        catch (BackupOperationException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return false; }
    }

    private static string? GetRecoveryRoot(WorkItem work) =>
        NormalizeInstall(work.InstallPath) is { } destination && Path.GetDirectoryName(destination) is { } parent
            ? Path.Combine(parent, RecoveryPaths.DirectoryName) : null;

    private static string? NormalizeInstall(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        try { return RecoveryPaths.Normalize(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    private static bool IsBackupId(string id) => id.Length == 32 && Guid.TryParseExact(id, "N", out _);
}
