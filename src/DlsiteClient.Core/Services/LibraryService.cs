using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using DlsiteClient.Core.Api;
using DlsiteClient.Core.Models;
using DlsiteClient.Core.Serialization;
using DlsiteClient.Core.Storage;
using Microsoft.Extensions.Logging;

namespace DlsiteClient.Core.Services;

public sealed class LibraryService
{
    public const string LocalOnlyAccountFilter = "__local__";
    private readonly LibraryDatabase _db;
    private readonly DlsiteApiClient _api;
    private readonly AuthSession _auth;
    private readonly SettingsService _settings;
    private readonly ILogger<LibraryService> _logger;
    private sealed record Snapshot(List<WorkItem> Works, IReadOnlyList<CollectionItem> Collections);
    private volatile Snapshot _snapshot = new([], []);
    private List<WorkItem> _cache => _snapshot.Works;
    private volatile Dictionary<string, string> _workTypeNames = new(StringComparer.OrdinalIgnoreCase);
    private bool _dlcFeatureEnabled;
    private bool _tagsFromProductJson;
    private readonly SemaphoreSlim _tagGate = new(4, 4);
    private readonly HashSet<string> _tagAttempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (string? Json, HashSet<string> Tags)> _parsedTags = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _accountSyncLocks = new(StringComparer.Ordinal);
    private readonly object _cacheGate = new();

    public LibraryService(
        LibraryDatabase db,
        DlsiteApiClient api,
        AuthSession auth,
        SettingsService settings,
        ILogger<LibraryService> logger)
    {
        _db = db;
        _api = api;
        _auth = auth;
        _settings = settings;
        _logger = logger;
        Reload();
    }

    public IReadOnlyList<WorkItem> Works => _cache;
    public IReadOnlyList<CollectionItem> Collections => _snapshot.Collections;
    public WorkItem? GetWork(string workno) => _cache.Find(w => w.Workno == workno);
    public bool DlcFeatureEnabled => _dlcFeatureEnabled;
    public event Action? Changed;

    public void Reload()
    {
        lock (_cacheGate)
        {
            var (works, collections) = _db.ReadLibrarySnapshot();
            _snapshot = new(works, collections);
            _parsedTags.Clear();
        }
        Changed?.Invoke();
    }

    public async Task SyncPurchasesAsync(CancellationToken ct = default)
    {
        if (_auth.ActiveAccountId is { } activeId)
        {
            var committed = await SyncAccountPurchasesAsync(activeId, ct).ConfigureAwait(false);
            if (!committed) throw new InvalidOperationException("accounts.syncAllFailed");
            return;
        }
        try
        {
            var locale = _settings.Current.ApiLocale;
            var products = await _api.FetchAllPurchasesAsync(locale, ct).ConfigureAwait(false);
            _logger.LogInformation("Fetched {Count} purchases", products.Count);

            var existing = _db.GetAllWorks().ToDictionary(w => w.Workno);
            var mapped = new List<WorkItem>();
            var tagShapeLogged = false;

            foreach (var p in products)
            {
                if (string.IsNullOrWhiteSpace(p.Workno)) continue;
                existing.TryGetValue(p.Workno, out var prev);
                var tagsJson = NormalizeTags(p.Tags, ref tagShapeLogged);
                mapped.Add(new WorkItem
                {
                    Workno = p.Workno,
                    WorkName = p.WorkName ?? "",
                    MakerName = p.MakerName ?? "",
                    WorkType = p.WorkType ?? "",
                    SiteId = p.SiteId ?? "",
                    ContentsFileSize = p.ContentsFileSize,
                    Point = p.Point,
                    RegistDate = p.RegistDate,
                    SalesDate = p.SalesDate,
                    UpdateDate = p.UpdateDate,
                    ThumbUrl = p.ImageUrls?.Thum ?? p.ImageUrls?.Main,
                    MainImageUrl = p.ImageUrls?.Main,
                    TagsJson = ParseTags(tagsJson).Count > 0 ? tagsJson : prev?.TagsJson ?? "[]",
                    IsFavorite = prev?.IsFavorite ?? false,
                    IsHidden = prev?.IsHidden ?? false,
                    IsDownloaded = prev?.IsDownloaded ?? false,
                    InstallPath = prev?.InstallPath,
                    SelectedExe = prev?.SelectedExe,
                    UseJapanLocale = prev?.UseJapanLocale ?? false,
                    LocalUpdateDate = prev?.LocalUpdateDate,
                    ParentWorkno = prev?.ParentWorkno,
                    IsDlc = prev?.IsDlc ?? false
                });
            }

            _db.UpsertWorks(mapped);
            await EnsureWorkTypeNamesAsync(ct).ConfigureAwait(false);
            await EnrichSampleMetadataAsync(mapped.Take(5).ToList(), ct).ConfigureAwait(false);
            await ReconcileLocalInstallsAsync(ct).ConfigureAwait(false);
        }
        catch (NestSessionExpiredException)
        {
            await _auth.InvalidateLocalSessionAsync(ct).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<bool> SyncAccountPurchasesAsync(string accountId, CancellationToken ct = default)
    {
        var syncLock = _accountSyncLocks.GetOrAdd(accountId, static _ => new SemaphoreSlim(1, 1));
        await syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_auth.TryGetAccountSession(accountId, out var snapshot) || snapshot is null)
                throw new InvalidOperationException("Not logged in");
            IReadOnlyList<ProductDto> products;
            try { products = await _api.FetchAllPurchasesAsync(_settings.Current.ApiLocale, ct, snapshot.SessionId).ConfigureAwait(false); }
            catch (NestSessionExpiredException)
            {
                await _auth.InvalidateAccountSessionAsync(snapshot.AccountId, snapshot.Generation, ct).ConfigureAwait(false);
                throw;
            }
            var existing = _db.GetAllWorks().ToDictionary(w => w.Workno, StringComparer.Ordinal);
            var mapped = new List<WorkItem>();
            var registDates = new Dictionary<string, string?>(StringComparer.Ordinal);
            var tagShapeLogged = false;
            foreach (var p in products)
            {
                if (string.IsNullOrWhiteSpace(p.Workno))
                    throw new InvalidOperationException("Nest purchases API returned an entry without workno");
                existing.TryGetValue(p.Workno, out var prev);
                var tags = NormalizeTags(p.Tags, ref tagShapeLogged);
                mapped.Add(new WorkItem
                {
                    Workno = p.Workno, SourceKind = WorkSourceKind.Nest,
                    WorkName = p.WorkName ?? "", MakerName = p.MakerName ?? "", WorkType = p.WorkType ?? "",
                    SiteId = p.SiteId ?? "", ContentsFileSize = p.ContentsFileSize, Point = p.Point,
                    RegistDate = p.RegistDate, SalesDate = p.SalesDate, UpdateDate = p.UpdateDate,
                    ThumbUrl = p.ImageUrls?.Thum ?? p.ImageUrls?.Main, MainImageUrl = p.ImageUrls?.Main,
                    TagsJson = ParseTags(tags).Count > 0 ? tags : prev?.TagsJson ?? "[]",
                    IsFavorite = prev?.IsFavorite ?? false, IsHidden = prev?.IsHidden ?? false,
                    IsDownloaded = prev?.IsDownloaded ?? false, InstallPath = prev?.InstallPath,
                    SelectedExe = prev?.SelectedExe, UseJapanLocale = prev?.UseJapanLocale ?? false,
                    LocalUpdateDate = prev?.LocalUpdateDate, ParentWorkno = prev?.ParentWorkno,
                    IsDlc = prev?.IsDlc ?? false
                });
                registDates[p.Workno] = p.RegistDate;
            }
            if (!_auth.IsSessionGenerationCurrent(snapshot.AccountId, snapshot.Generation)) return false;
            if (!await _auth.RunWithSessionFenceAsync(snapshot.AccountId, snapshot.Generation,
                    () => _db.CommitAccountPurchases(snapshot.AccountId, mapped, registDates, DateTimeOffset.UtcNow), ct)
                .ConfigureAwait(false)) return false;
            await EnsureWorkTypeNamesAsync(ct).ConfigureAwait(false);
            await EnrichSampleMetadataAsync(mapped.Take(5).ToList(), ct).ConfigureAwait(false);
            await ReconcileLocalInstallsAsync(ct).ConfigureAwait(false);
            return true;
        }
        finally { syncLock.Release(); }
    }

    public async Task<MultiAccountSyncResult> SyncAllAccountsAsync(CancellationToken ct = default)
    {
        var accounts = _auth.Accounts;
        if (accounts.Count == 0 && _auth.IsLoggedIn)
        {
            await SyncPurchasesAsync(ct).ConfigureAwait(false);
            return new(1, 0, [], []);
        }
        var synced = 0;
        var failed = 0;
        var expired = new List<string>();
        var errors = new List<string>();
        foreach (var account in accounts)
        {
            if (!_auth.TryGetAccountSession(account.AccountId, out _))
            {
                failed++;
                expired.Add(account.AccountId);
                continue;
            }
            try
            {
                if (await SyncAccountPurchasesAsync(account.AccountId, ct).ConfigureAwait(false)) synced++;
                else failed++;
            }
            catch (NestSessionExpiredException) { failed++; expired.Add(account.AccountId); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { failed++; errors.Add($"{account.DisplayName}: {ex.Message}"); }
        }
        Reload();
        return new(synced, failed, expired, errors);
    }

    /// <summary>
    /// Match Nest layout Game/{maker}/{workName} (and root {maker}/{workName}, {workno}).
    /// </summary>
    public async Task ReconcileLocalInstallsAsync(CancellationToken ct = default)
    {
        var libRoot = _settings.Current.LibraryDirectory;
        var hasManagedRoot = !string.IsNullOrWhiteSpace(libRoot) && Directory.Exists(libRoot);
        var works = _db.GetAllWorks().ToList();
        var changed = 0;
        await Task.Run(() =>
        {
            foreach (var w in works)
            {
                ct.ThrowIfCancellationRequested();
                string? found;
                if (w.IsUnmanagedLocal && !string.IsNullOrWhiteSpace(w.InstallPath))
                {
                    found = Directory.Exists(w.InstallPath) ? w.InstallPath : null;
                }
                else if (!hasManagedRoot)
                {
                    continue;
                }
                else
                {
                    found = ResolveInstallPath(libRoot, w);
                }

                if (found is not null)
                {
                    var localDate = ResolveLocalUpdateDate(w, found);
                    if (!w.IsDownloaded
                        || !string.Equals(w.InstallPath, found, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(w.LocalUpdateDate, localDate, StringComparison.Ordinal))
                    {
                        if (_db.SetDownloadedIfUnchanged(w.Workno, w.SourceKind, w.IsDownloaded, w.InstallPath, w.LocalUpdateDate, true, found, localDate))
                            changed++;
                    }
                }
                else if (w.IsDownloaded)
                {
                    var nextPath = w.IsUnmanagedLocal && !string.IsNullOrWhiteSpace(w.InstallPath) ? w.InstallPath : null;
                    var nextLocalDate = nextPath is not null ? w.LocalUpdateDate : null;
                    if (_db.SetDownloadedIfUnchanged(w.Workno, w.SourceKind, w.IsDownloaded, w.InstallPath, w.LocalUpdateDate, false, nextPath, nextLocalDate))
                        changed++;
                }
            }
        }, ct).ConfigureAwait(false);

        if (changed > 0)
            _logger.LogInformation("Reconciled {Count} local install flags under {Root}", changed, libRoot);
        Reload();
    }

    /// <summary>
    /// Nest stores works under {libraryDirectory}/Game. Fall back to library root when Game is absent.
    /// </summary>
    public static string ResolveContentRoot(string libRoot)
    {
        var game = Path.Combine(libRoot, "Game");
        return Directory.Exists(game) ? game : libRoot;
    }

    public static IEnumerable<string> EnumerateContentRoots(string libRoot)
    {
        yield return libRoot;
        var game = Path.Combine(libRoot, "Game");
        if (Directory.Exists(game)
            && !string.Equals(
                Path.GetFullPath(game).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(libRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            yield return game;
        }
    }

    public static string? ResolveInstallPath(string libRoot, WorkItem w)
    {
        if (w.IsUnmanagedLocal && !string.IsNullOrWhiteSpace(w.InstallPath))
            return Directory.Exists(w.InstallPath) ? w.InstallPath : null;

        if (!string.IsNullOrWhiteSpace(w.InstallPath) && Directory.Exists(w.InstallPath))
            return w.InstallPath;

        var maker = SanitizePathSegment(w.MakerName);
        var title = SanitizePathSegment(w.WorkName);

        foreach (var root in EnumerateContentRoots(libRoot))
        {
            var found = ResolveInstallPathUnderRoot(root, w.Workno, maker, title);
            if (found is not null)
                return found;
        }

        return null;
    }

    private static string? ResolveInstallPathUnderRoot(string root, string workno, string maker, string title)
    {
        if (!string.IsNullOrWhiteSpace(workno))
        {
            var byWorkno = Path.Combine(root, workno);
            if (Directory.Exists(byWorkno))
                return byWorkno;
        }

        if (maker.Length == 0 || title.Length == 0)
            return null;

        var nestPath = Path.Combine(root, maker, title);
        if (Directory.Exists(nestPath))
            return nestPath;

        // Case-insensitive walk when exact combine misses (rare path normalization).
        try
        {
            foreach (var makerDir in Directory.EnumerateDirectories(root))
            {
                if (!string.Equals(Path.GetFileName(makerDir), maker, StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (var workDir in Directory.EnumerateDirectories(makerDir))
                {
                    if (string.Equals(Path.GetFileName(workDir), title, StringComparison.OrdinalIgnoreCase))
                        return workDir;
                }
            }
        }
        catch (Exception)
        {
            // IO errors → treat as not found
        }

        return null;
    }

    public static string SanitizePathSegment(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0)
                chars[i] = '_';
        }
        return new string(chars).TrimEnd('.', ' ');
    }

    /// <summary>
    /// Local revision for HasUpdate. Keep a real stamp; never assume Nest imports equal remote update_date.
    /// </summary>
    public static string? ResolveLocalUpdateDate(WorkItem w, string installPath)
    {
        var inferred = InferDirectoryStamp(installPath);
        if (string.IsNullOrWhiteSpace(w.LocalUpdateDate))
            return inferred;

        // Prior detect bug stamped LocalUpdateDate = UpdateDate. If folder is older, trust folder.
        if (string.Equals(w.LocalUpdateDate, w.UpdateDate, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(w.UpdateDate)
            && !string.IsNullOrWhiteSpace(inferred)
            && WorkItem.TryParseNestDate(w.UpdateDate, out var remote)
            && WorkItem.TryParseNestDate(inferred, out var folder)
            && folder < remote)
        {
            return inferred;
        }

        return w.LocalUpdateDate;
    }

    /// <summary>Max LastWriteTime among install root entries, Nest-shaped local timestamp.</summary>
    public static string? InferDirectoryStamp(string path)
    {
        try
        {
            var dir = new DirectoryInfo(path);
            if (!dir.Exists) return null;
            var max = dir.LastWriteTime;
            foreach (var entry in dir.EnumerateFileSystemInfos())
            {
                if (entry.LastWriteTime > max)
                    max = entry.LastWriteTime;
            }
            return max.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task EnsureWorkTypeNamesAsync(CancellationToken ct = default)
    {
        if (_workTypeNames.Count > 0) return;
        try
        {
            var types = await _api.GetWorkTypesAsync(_settings.Current.ApiLocale, ct).ConfigureAwait(false);
            var next = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var wt in types)
            {
                if (string.IsNullOrWhiteSpace(wt.Value)) continue;
                var name = !string.IsNullOrWhiteSpace(wt.Name) ? wt.Name! : wt.Value!;
                next[wt.Value!] = name;
            }
            if (next.Count > 0) _workTypeNames = next;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load Nest work-type names");
        }
    }

    /// <summary>Localized Nest name when available; otherwise the raw code.</summary>
    public string WorkTypeDisplay(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "-";
        return _workTypeNames.TryGetValue(code, out var name) && !string.IsNullOrWhiteSpace(name)
            ? name
            : code;
    }

    private async Task EnrichSampleMetadataAsync(List<WorkItem> sample, CancellationToken ct)
    {
        foreach (var w in sample)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var doc = await _api.GetProductJsonAsync(w.Workno, ct, w.SiteId, sessionIdOverride: "").ConfigureAwait(false);
                if (doc is null) continue;
                var root = doc.RootElement;
                // product.json is often an array
                var item = root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0
                    ? root[0]
                    : root;

                if (w.TagsJson is "[]" or null)
                {
                    if (TryExtractGenres(item, out var genres))
                    {
                        w.TagsJson = JsonSerializer.Serialize(genres, AppJsonContext.Default.ListString);
                        _tagsFromProductJson = true;
                        _db.SetTags(w.Workno, w.TagsJson);
                    }
                }

                if (TryExtractDlc(item, out var isDlc, out var parent))
                {
                    _dlcFeatureEnabled = true;
                    _db.SetDlc(w.Workno, isDlc, parent);
                    _logger.LogInformation(
                        "DLC probe OK for {Workno}: isDlc={IsDlc} parent={Parent}",
                        w.Workno, isDlc, parent);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Enrich failed for {Workno}", w.Workno);
            }
        }
    }

    internal static bool TryExtractGenres(JsonElement item, out List<string> genres)
    {
        genres = [];
        if (item.ValueKind != JsonValueKind.Object) return false;
        if (item.TryGetProperty("genres", out var g) && g.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in g.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                    genres.Add(n.GetString() ?? "");
                else if (el.ValueKind == JsonValueKind.String)
                    genres.Add(el.GetString() ?? "");
            }
            return genres.Count > 0;
        }
        if (item.TryGetProperty("genre", out var g2) && g2.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in g2.EnumerateArray())
                if (el.ValueKind == JsonValueKind.String) genres.Add(el.GetString() ?? "");
            return genres.Count > 0;
        }
        return false;
    }

    private static bool TryExtractDlc(JsonElement item, out bool isDlc, out string? parent)
    {
        isDlc = false;
        parent = null;
        var packChild = item.TryGetProperty("is_pack_child", out var pc) && pc.ValueKind == JsonValueKind.True;
        var bonus = item.TryGetProperty("is_bonus_work", out var bw) && bw.ValueKind == JsonValueKind.True;
        if (!packChild && !bonus) return false;
        isDlc = true;
        if (item.TryGetProperty("work_pack_parent", out var pp))
        {
            if (pp.ValueKind == JsonValueKind.String)
                parent = pp.GetString();
            else if (pp.ValueKind == JsonValueKind.Array && pp.GetArrayLength() > 0)
                parent = pp[0].GetString();
        }
        return true;
    }

    private string NormalizeTags(JsonElement tags, ref bool logged)
    {
        try
        {
            if (tags.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                return "[]";
            if (!logged)
            {
                _logger.LogInformation("Nest Product.tags shape: {Kind} sample={Sample}",
                    tags.ValueKind, tags.ToString()[..Math.Min(200, tags.ToString().Length)]);
                logged = true;
            }
            if (tags.ValueKind == JsonValueKind.Array)
            {
                var names = new List<string>();
                foreach (var el in tags.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String) names.Add(el.GetString()!);
                    else if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("name", out var n))
                        names.Add(n.GetString() ?? "");
                }
                return JsonSerializer.Serialize(names, AppJsonContext.Default.ListString);
            }
            return tags.GetRawText();
        }
        catch
        {
            return "[]";
        }
    }

    public IReadOnlyList<string> DistinctWorkTypes() =>
        _cache.Select(w => w.WorkType)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private HashSet<string> CachedTags(WorkItem work)
    {
        var json = work.TagsJson;
        if (_parsedTags.TryGetValue(work.Workno, out var cached) && cached.Json == json)
            return cached.Tags;
        var tags = new HashSet<string>(ParseTags(json), StringComparer.OrdinalIgnoreCase);
        _parsedTags[work.Workno] = (json, tags);
        return tags;
    }

    public IReadOnlyList<string> DistinctTags()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in _cache)
        {
            foreach (var tag in CachedTags(w))
                if (!string.IsNullOrWhiteSpace(tag))
                    set.Add(tag);
        }
        return set.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task EnsureLibraryTagsAsync(CancellationToken ct = default)
    {
        await Parallel.ForEachAsync(_cache.ToArray(),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (work, token) => await EnsureTagsAsync(work.Workno, token).ConfigureAwait(false))
            .ConfigureAwait(false);
    }

    public async Task EnsureTagsAsync(string workno, CancellationToken ct = default)
    {
        await _tagGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            WorkItem? work;
            lock (_cacheGate)
            {
                work = _cache.FirstOrDefault(w => w.Workno == workno);
                if (work is null || ParseTags(work.TagsJson).Count > 0 || !_tagAttempts.Add(workno)) return;
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            List<string> tags = [];
            try
            {
                using var doc = await _api.GetProductJsonAsync(workno, deadline.Token, work.SiteId, sessionIdOverride: "").ConfigureAwait(false);
                if (doc is not null)
                {
                    var item = doc.RootElement;
                    if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() > 0) item = item[0];
                    TryExtractGenres(item, out tags);
                }
            }
            catch (HttpRequestException) { /* Public HTML can still supply genres. */ }
            if (tags.Count == 0)
            {
                var html = await _api.GetProductPageAsync(workno, work.SiteId, deadline.Token).ConfigureAwait(false);
                tags = ProductPageTags.Parse(html).ToList();
            }
            tags = tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (tags.Count == 0) return;
            var json = JsonSerializer.Serialize(tags, AppJsonContext.Default.ListString);
            lock (_cacheGate)
            {
                // A sync can provide API tags while the fallback is in flight.
                var current = _cache.FirstOrDefault(w => w.Workno == workno);
                if (current is null || ParseTags(current.TagsJson).Count > 0) return;
                _db.SetTags(workno, json);
                current.TagsJson = json;
            }
            Changed?.Invoke();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            lock (_cacheGate) _tagAttempts.Remove(workno);
            throw;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Tags unavailable for {Workno}", workno);
        }
        finally { _tagGate.Release(); }
    }

    public static IReadOnlyList<string> ParseTags(string? tagsJson)
    {
        if (string.IsNullOrWhiteSpace(tagsJson) || tagsJson == "[]")
            return [];
        try
        {
            var arr = JsonSerializer.Deserialize(tagsJson, AppJsonContext.Default.StringArray);
            return arr ?? [];
        }
        catch
        {
            return [];
        }
    }

    public IReadOnlyList<WorkItem> Query(
        MediaFilter media,
        string? search,
        bool favoritesOnly,
        bool showHidden,
        bool downloadedOnly,
        string? tagFilter,
        IReadOnlyCollection<string>? workTypeFilter = null,
        bool updatesOnly = false,
        IReadOnlyCollection<string>? tagFilters = null,
        bool matchAllTags = true,
        PlayStatus? playStatus = null,
        long? collectionId = null,
        string? accountFilter = null)
    {
        IEnumerable<WorkItem> q = _cache;
        if (string.Equals(accountFilter, LocalOnlyAccountFilter, StringComparison.Ordinal))
            q = q.Where(w => w.IsUnmanagedLocal);
        else if (!string.IsNullOrWhiteSpace(accountFilter))
            q = q.Where(w => w.AccountIds.Contains(accountFilter, StringComparer.Ordinal));
        if (!showHidden) q = q.Where(w => !w.IsHidden);
        if (favoritesOnly) q = q.Where(w => w.IsFavorite);
        if (downloadedOnly) q = q.Where(w => w.IsDownloaded);
        if (playStatus is { } status) q = q.Where(w => w.PlayStatus == status);
        if (collectionId is { } shelf) q = q.Where(w => w.CollectionIds.Contains(shelf));
        if (updatesOnly) q = q.Where(w => w.HasUpdate);
        q = q.Where(w => MatchMedia(w.WorkType, media));
        if (workTypeFilter is { Count: > 0 })
        {
            var allow = new HashSet<string>(workTypeFilter, StringComparer.OrdinalIgnoreCase);
            q = q.Where(w => allow.Contains(w.WorkType));
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            q = q.Where(w => Fuzzy(w.WorkName, s) || Fuzzy(w.MakerName, s) || Fuzzy(w.Workno, s));
        }
        if (!string.IsNullOrWhiteSpace(tagFilter))
        {
            q = q.Where(w => CachedTags(w).Contains(tagFilter));
        }
        if (tagFilters is { Count: > 0 })
        {
            var selected = new HashSet<string>(tagFilters, StringComparer.OrdinalIgnoreCase);
            q = q.Where(w =>
            {
                var tags = CachedTags(w);
                return matchAllTags ? selected.IsSubsetOf(tags) : selected.Overlaps(tags);
            });
        }
        return q.ToList();
    }

    /// <summary>Japanese (ja-JP) case-insensitive comparer for kana-aware title and maker sorting.</summary>
    public static readonly StringComparer JapaneseComparer =
        StringComparer.Create(CultureInfo.GetCultureInfo("ja-JP"), ignoreCase: true);

    public static bool Fuzzy(string? haystack, string needle)
    {
        if (string.IsNullOrEmpty(needle)) return true;
        if (string.IsNullOrEmpty(haystack)) return false;
        if (haystack.Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
        // simple subsequence fuzzy
        var hi = 0;
        foreach (var c in needle)
        {
            hi = haystack.IndexOf(c.ToString(), hi, StringComparison.OrdinalIgnoreCase);
            if (hi < 0) return false;
            hi++;
        }
        return true;
    }

    public static bool MatchMedia(string workType, MediaFilter filter)
    {
        if (filter == MediaFilter.All) return true;
        return ClassifyMedia(workType) == filter;
    }

    public static MediaFilter ClassifyMedia(string? workType)
    {
        var type = workType?.ToUpperInvariant();
        return type switch
        {
            "GAME" or "ACN" or "ADV" or "RPG" or "SLN" or "STG" or "TBL" or "TYP" or "PZL" or "ETC" => MediaFilter.Games,
            "CG" or "ICG" or "ILL" or "MNG" or "IME" or "NR2" => MediaFilter.Images,
            "MOV" or "VDO" => MediaFilter.Videos,
            "SOU" or "MUS" or "VOICE" => MediaFilter.Audio,
            _ => MediaFilter.Other
        };
    }

    public static bool IsExternalMedia(MediaFilter category) =>
        category is MediaFilter.Audio or MediaFilter.Images or MediaFilter.Videos;

    public static bool IsExternalMedia(string? workType) => IsExternalMedia(ClassifyMedia(workType));

    public void SetFavorite(string workno, bool v) { _db.SetFavorite(workno, v); Reload(); }
    public bool RemoveUnmanagedWork(string workno)
    {
        var removed = _db.DeleteUnmanagedWork(workno);
        if (removed) Reload();
        return removed;
    }
    public void SetHidden(string workno, bool v) { _db.SetHidden(workno, v); Reload(); }

    public void SetPlayStatus(string workno, PlayStatus status) { _db.SetPlayStatus(workno, status); Reload(); }
    public void SetNotes(string workno, string? notes) { _db.SetNotes(workno, notes); Reload(); }
    public long CreateCollection(string name)
    {
        var id = _db.CreateCollection(name);
        Reload();
        return id;
    }

    public long CreateCollectionAndAssign(string name, string workno)
    {
        var id = _db.CreateCollectionAndAssign(name, workno);
        Reload();
        return id;
    }

    public void RenameCollection(long id, string newName) { _db.RenameCollection(id, newName); Reload(); }
    public void DeleteCollection(long id) { _db.DeleteCollection(id); Reload(); }
    public void SetWorkCollection(string workno, long collectionId, bool assigned)
    {
        _db.SetWorkCollection(workno, collectionId, assigned);
        Reload();
    }

    public void RefreshPlaytimeSnapshot() => Reload();

    public void SetProtonPath(string workno, string? value) =>
        UpdateLaunchProfile(workno, () => _db.SetProtonPath(workno, value), work => work.ProtonPath = value);

    public void SetLaunchArgs(string workno, string? value) =>
        UpdateLaunchProfile(workno, () => _db.SetLaunchArgs(workno, value), work => work.LaunchArgs = value);

    public void SetLaunchEnv(string workno, string? value) =>
        UpdateLaunchProfile(workno, () => _db.SetLaunchEnv(workno, value), work => work.LaunchEnv = value);

    public void SetUseLocaleEmulator(string workno, bool value) =>
        UpdateLaunchProfile(workno, () => _db.SetUseLocaleEmulator(workno, value), work => work.UseLocaleEmulator = value);

    private void UpdateLaunchProfile(string workno, Action persist, Action<WorkItem> update)
    {
        lock (_cacheGate)
        {
            persist();
            var work = _cache.Find(w => w.Workno == workno);
            if (work is not null) update(work);
        }
        Changed?.Invoke();
    }

    public void SetJapanLocale(string workno, bool useJapanLocale)
    {
        var w = _db.GetWork(workno);
        _db.SetSelectedExe(workno, w?.SelectedExe, useJapanLocale);
        Reload();
    }

    /// <summary>Remove the installed copy. Returns false when the folder could not be deleted;
    /// the installed state is then kept because the work is still on disk.</summary>
    public async Task<bool> MarkUninstalledAsync(string workno, CancellationToken ct = default)
    {
        var w = _db.GetWork(workno);
        if (w?.InstallPath is { } path && Directory.Exists(path))
        {
            try
            {
                await Task.Run(() => Directory.Delete(path, true), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Uninstall delete failed for {Path}", path);
                // Keep the installed state: the work is still on disk.
                Reload();
                return false;
            }
        }
        _db.SetDownloaded(workno, false, null, null);
        _db.SetSelectedExe(workno, null, w?.UseJapanLocale ?? false);
        Reload();
        return true;
    }
}
