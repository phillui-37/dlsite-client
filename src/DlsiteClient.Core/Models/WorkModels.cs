namespace DlsiteClient.Core.Models;

public sealed record BackupMetadata(string Workno, DateTimeOffset CreatedAtUtc, string? LocalUpdateDate);

public enum LibraryViewMode
{
    List,
    Grid,
    Hybrid
}

public enum MediaFilter
{
    All,
    Games,
    Images,
    Videos,
    Audio,
    Other
}

public enum PlayStatus
{
    None,
    Playing,
    Completed,
    OnHold
}

public sealed record CollectionItem(long Id, string Name);

public enum WorkSourceKind { Nest, Local }

public sealed record AccountInfo(string AccountId, string DisplayName, string? LoginId, bool IsActive, bool NeedsRelogin, DateTimeOffset AddedAtUtc, DateTimeOffset? LastSyncedAtUtc);
public sealed record AccountSessionSnapshot(string AccountId, string SessionId, long Generation);
public sealed record LocalImportResult(int ImportedCount, int LinkedExistingCount, int MetadataFallbackCount, int SkippedAlreadyInstalledCount, int DuplicateSkippedCount, int ActiveDownloadSkippedCount, IReadOnlyList<string> ImportedWorknos);
public sealed record MultiAccountSyncResult(int AccountsSynced, int AccountsFailed, IReadOnlyList<string> ExpiredAccountIds, IReadOnlyList<string> FailedAccountErrors);

public sealed class CollectionNotFoundException(long collectionId) : InvalidOperationException("The collection no longer exists.")
{
    public long CollectionId { get; } = collectionId;
}

public sealed class WorkMetadataException(string errorKey) : ArgumentException(errorKey)
{
    public string ErrorKey { get; } = errorKey;
}

public sealed class WorkItem
{
    public required string Workno { get; init; }
    public WorkSourceKind SourceKind { get; set; } = WorkSourceKind.Nest;
    public IReadOnlyList<string> AccountIds { get; set; } = [];
    public bool IsUnmanagedLocal => SourceKind == WorkSourceKind.Local && AccountIds.Count == 0;
    public string WorkName { get; set; } = "";
    public string MakerName { get; set; } = "";
    public string WorkType { get; set; } = "";
    public string SiteId { get; set; } = "";
    public long ContentsFileSize { get; set; }
    public int Point { get; set; }
    public string? RegistDate { get; set; }
    public string? SalesDate { get; set; }
    public string? UpdateDate { get; set; }
    public string? ThumbUrl { get; set; }
    public string? MainImageUrl { get; set; }
    public string TagsJson { get; set; } = "[]";
    public bool IsFavorite { get; set; }
    public bool IsHidden { get; set; }
    public bool IsDownloaded { get; set; }
    public string? InstallPath { get; set; }
    public string? SelectedExe { get; set; }
    public string? ProtonPath { get; set; }
    public string? LaunchArgs { get; set; }
    public string? LaunchEnv { get; set; }
    public bool UseLocaleEmulator { get; set; }
    public bool UseJapanLocale { get; set; }
    public string? LocalUpdateDate { get; set; }
    public string? ParentWorkno { get; set; }
    public bool IsDlc { get; set; }
    public long PlaySeconds { get; set; }
    public DateTimeOffset? LastPlayedAt { get; set; }
    public PlayStatus PlayStatus { get; set; }
    public string? Notes { get; set; }
    public IReadOnlyList<long> CollectionIds { get; set; } = [];

    /// <summary>Store rating as x/5 text; Nest `point` probed as 0–50 → /10, else clamp.</summary>
    public string RatingText
    {
        get
        {
            if (Point <= 0) return "0/5";
            var stars = Point > 5 ? Point / 10.0 : Point;
            if (stars > 5) stars = 5;
            return $"{stars:0.#}/5";
        }
    }

    /// <summary>
    /// True when installed and purchase <c>update_date</c> is newer than the local revision stamp.
    /// Missing local stamp ⇒ treat as outdated (Nest import / unknown).
    /// </summary>
    public bool HasUpdate
    {
        get
        {
            if (IsUnmanagedLocal)
                return false;
            if (!IsDownloaded || string.IsNullOrWhiteSpace(UpdateDate))
                return false;
            if (string.IsNullOrWhiteSpace(LocalUpdateDate))
                return true;
            if (TryParseNestDate(UpdateDate, out var remote)
                && TryParseNestDate(LocalUpdateDate, out var local))
                return remote > local;
            return !string.Equals(UpdateDate, LocalUpdateDate, StringComparison.Ordinal);
        }
    }

    internal static bool TryParseNestDate(string value, out DateTime dt) =>
        DateTime.TryParseExact(
            value.Trim(),
            ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd"],
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeLocal,
            out dt)
        || DateTime.TryParse(
            value,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeLocal,
            out dt);
}

public sealed class AppSettings
{
    public string LibraryDirectory { get; set; } = "";
    public string CacheDirectory { get; set; } = "";
    public string LogDirectory { get; set; } = "";
    public string UiLocale { get; set; } = "ja";
    public string ApiLocale { get; set; } = "ja_JP";
    public bool StartOnLogin { get; set; }
    public int MaxConcurrentDownloads { get; set; } = 2;
    public int MaxConcurrentExtracts { get; set; } = 1;
    public double RateLimitMBps { get; set; } // 0 = unlimited
    public string ProxyMode { get; set; } = "off"; // off | system | custom
    public string? ProxyUrl { get; set; }
    public string LogLevel { get; set; } = "Information";
    public LibraryViewMode ViewMode { get; set; } = LibraryViewMode.List;
    public string VisibleColumns { get; set; } =
        "purchaseDate,title,maker,workType,rating,salesDate,downloaded,extractSize,update";
    /// <summary>Library page size: 20 (default), 50, or 100.</summary>
    public int LibraryPageSize { get; set; } = 20;
    public bool NestImportAsked { get; set; }
    public string? LocaleEmulatorPath { get; set; }
    public string? AudioPlayerPath { get; set; }
    public string? ImageViewerPath { get; set; }
    public string? VideoPlayerPath { get; set; }
    public bool CheckAppUpdates { get; set; } = true;
    public bool EnableDirectGamepad { get; set; }

    /// <summary>Optional absolute path to a Proton build (Linux). Empty = auto-detect.</summary>
    public string? ProtonPath { get; set; }

    /// <summary>Prefer discrete GPU offload on Linux hybrid-GPU systems when driver support is active.</summary>
    public bool UseDiscreteGpu { get; set; } = true;
}

public enum WorkRevisionStatus { Found, Empty, Unavailable }
public sealed record WorkRevisionEntry(string Date, string? Version, string Summary);
public sealed record WorkRevisionResult(WorkRevisionStatus Status, IReadOnlyList<WorkRevisionEntry> Entries);
public enum ModArtifactConfidence { KnownModTool, PossibleConflict }
public sealed record ModArtifactMatch(string RelativePath, string MarkerName, ModArtifactConfidence Confidence);
public sealed record ModScanResult(IReadOnlyList<ModArtifactMatch> Matches, bool ScanIncomplete)
{
    public bool HasWarnings => Matches.Count > 0 || ScanIncomplete;
}
public enum AppUpdateStatus { UpToDate, UpdateAvailable, Unavailable, RateLimited }
public sealed record AppUpdateInfo(AppUpdateStatus Status, string CurrentVersion, string? LatestVersion, string? ReleaseUrl, string? ReleaseName, string? ErrorMessage);

public enum DownloadJobState
{
    Queued,
    Downloading,
    Paused,
    Extracting,
    Completed,
    Failed,
    CorruptArchive
}

public sealed class DownloadJob
{
    public required string Workno { get; init; }
    public string WorkName { get; set; } = "";
    public string? ThumbUrl { get; set; }
    public DownloadJobState State { get; set; } = DownloadJobState.Queued;
    public double ProgressPercent { get; set; }
    public long BytesDownloaded { get; set; }
    public long BytesTotal { get; set; }
    public string? CurrentFileName { get; set; }
    public string? ErrorMessage { get; set; }
    public int QueueOrder { get; set; }
    public bool IsUpdate { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}
