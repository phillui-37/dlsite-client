using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Threading.Channels;
using DlsiteClient.Core.Api;
using DlsiteClient.Core.Models;
using DlsiteClient.Core.Storage;
using Microsoft.Extensions.Logging;

namespace DlsiteClient.Core.Services;

public sealed class DownloadQueueService : IAsyncDisposable
{
    private sealed record ActiveJobClaim(CancellationTokenSource Cts, AccountSessionSnapshot Session);

    internal IDisposable EnterActiveClaimForTest(string workno)
    {
        var claim = new ActiveJobClaim(new CancellationTokenSource(), new AccountSessionSnapshot("test", "test-sid", 0));
        _activeClaims[workno] = claim;
        return new ActionDisposable(() =>
        {
            _activeClaims.TryRemove(new KeyValuePair<string, ActiveJobClaim>(workno, claim));
            claim.Cts.Dispose();
            _wake.Writer.TryWrite("next");
        });
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    public bool IsWorkActive(string workno)
    {
        lock (_gate)
            return _activeClaims.ContainsKey(workno) || _jobs.Any(job => job.Workno == workno
                && job.State is DownloadJobState.Downloading or DownloadJobState.Extracting);
    }

    private object WorkReservationLock(string workno) =>
        _workReservationLocks.GetOrAdd(workno, static _ => new object());

    public bool TryExecuteIfNotDownloading(string workno, Action action)
    {
        lock (WorkReservationLock(workno))
        {
            lock (_gate)
            {
                if (_activeClaims.ContainsKey(workno) || _jobs.Any(job => job.Workno == workno
                    && job.State is DownloadJobState.Queued or DownloadJobState.Downloading or DownloadJobState.Extracting))
                    return false;
            }
            action();
            return true;
        }
    }

    private readonly DlsiteApiClient _api;
    private readonly AuthSession _auth;
    private readonly SettingsService _settings;
    private readonly LibraryDatabase _db;
    private readonly LibraryService _library;
    private readonly ArchiveExtractor _extractor;
    private readonly string _workLockDirectory;
    internal Action? BeforeInstallCommit { get; set; }
    private readonly ILogger<DownloadQueueService> _logger;
    private readonly List<DownloadJob> _jobs = [];
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, object> _workReservationLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ActiveJobClaim> _activeClaims = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _extractOnly = new();
    private readonly ConcurrencyGate _downloadSlots;
    private readonly ConcurrencyGate _extractSlots;
    private readonly Channel<string> _wake = Channel.CreateUnbounded<string>();
    private readonly Task _loop;
    private readonly CancellationTokenSource _runCts = new();
    private long _lastProgressPersistTicks;
    private volatile bool _pausedForAuth;
    private int _pendingOrphanCleanup;

    public DownloadQueueService(
        DlsiteApiClient api,
        AuthSession auth,
        SettingsService settings,
        LibraryDatabase db,
        LibraryService library,
        ArchiveExtractor extractor,
        ILogger<DownloadQueueService> logger)
    {
        _api = api;
        _auth = auth;
        _settings = settings;
        _db = db;
        _library = library;
        _extractor = extractor;
        _logger = logger;
        _workLockDirectory = WorkDestinationLease.DirectoryFor(settings.Paths);
        _downloadSlots = new ConcurrencyGate(settings.Current.MaxConcurrentDownloads);
        _extractSlots = new ConcurrencyGate(settings.Current.MaxConcurrentExtracts);
        ApplyProxyFromSettings();
        _settings.Changed += OnSettingsChanged;
        _auth.SessionExpired += OnSessionExpired;
        _auth.AccountRemoved += OnAccountRemoved;
        _auth.Changed += OnAuthChanged;
        foreach (var j in db.LoadDownloadJobs())
        {
            if (j.State is DownloadJobState.Downloading or DownloadJobState.Extracting)
                j.State = DownloadJobState.Queued; // resume after restart
            _jobs.Add(j);
        }
        _loop = Task.Run(() => WorkerLoopAsync(_runCts.Token));
        _ = _wake.Writer.TryWrite("start");
    }

    public event Action? Changed;
    public double CurrentSpeedBps { get; private set; }
    public double MaxSpeedBps { get; private set; }
    public long SessionBytes { get; private set; }

    /// <summary>True while Nest session is expired; pump will not start new downloads.</summary>
    public bool IsPausedForAuth => _pausedForAuth;

    public IReadOnlyList<DownloadJob> Active =>
        Snapshot(j => j.State is DownloadJobState.Downloading or DownloadJobState.Extracting);

    public IReadOnlyList<DownloadJob> UpNext =>
        Snapshot(j => j.State is DownloadJobState.Queued or DownloadJobState.Paused)
            .OrderBy(j => j.QueueOrder).ToList();

    public IReadOnlyList<DownloadJob> Completed =>
        Snapshot(j => j.State is DownloadJobState.Completed or DownloadJobState.Failed
            or DownloadJobState.CorruptArchive);

    public bool HasCachedArchive(string workno)
    {
        var cacheDir = Path.Combine(_settings.Current.CacheDirectory, workno);
        return ArchiveExtractor.FindPrimaryArchive(cacheDir) is not null;
    }

    private List<DownloadJob> Snapshot(Func<DownloadJob, bool> pred)
    {
        lock (_gate) return _jobs.Where(pred).Select(Clone).ToList();
    }

    private static DownloadJob Clone(DownloadJob j) => new()
    {
        Workno = j.Workno,
        WorkName = j.WorkName,
        ThumbUrl = j.ThumbUrl,
        State = j.State,
        ProgressPercent = j.ProgressPercent,
        BytesDownloaded = j.BytesDownloaded,
        BytesTotal = j.BytesTotal,
        CurrentFileName = j.CurrentFileName,
        ErrorMessage = j.ErrorMessage,
        QueueOrder = j.QueueOrder,
        IsUpdate = j.IsUpdate,
        CompletedAt = j.CompletedAt
    };

    public void Enqueue(IEnumerable<WorkItem> works, bool isUpdate)
    {
        var list = works.Where(w => !w.IsUnmanagedLocal).ToList();
        var addedAny = false;
        foreach (var w in list)
        {
            lock (WorkReservationLock(w.Workno))
            {
                lock (_gate)
                {
                    var existing = _jobs.FirstOrDefault(j => j.Workno == w.Workno
                        && j.State is not DownloadJobState.Completed);
                    if (existing is not null) continue;
                    var order = _jobs.Count == 0 ? 0 : _jobs.Max(j => j.QueueOrder) + 1;
                    _jobs.RemoveAll(j => j.Workno == w.Workno && j.State == DownloadJobState.Completed);
                    _jobs.Add(new DownloadJob
                    {
                        Workno = w.Workno,
                        WorkName = w.WorkName,
                        ThumbUrl = w.ThumbUrl,
                        State = DownloadJobState.Queued,
                        QueueOrder = order,
                        IsUpdate = isUpdate,
                        BytesTotal = w.ContentsFileSize
                    });
                    addedAny = true;
                }
            }
        }
        if (addedAny)
            lock (_gate) Persist(force: true);
        Notify();
        _wake.Writer.TryWrite("enqueue");
    }

    public void ReorderUpNext(IReadOnlyList<string> worknosInOrder)
    {
        lock (_gate)
        {
            var i = 0;
            foreach (var w in worknosInOrder)
            {
                var job = _jobs.FirstOrDefault(j => j.Workno == w);
                if (job is not null) job.QueueOrder = i++;
            }
            Persist(force: true);
        }
        Notify();
    }

    public void MoveUpNext(string workno, int delta)
    {
        if (delta == 0) return;
        lock (_gate)
        {
            var up = _jobs
                .Where(j => j.State is DownloadJobState.Queued or DownloadJobState.Paused)
                .OrderBy(j => j.QueueOrder)
                .ToList();
            var idx = up.FindIndex(j => j.Workno == workno);
            if (idx < 0) return;
            var nidx = Math.Clamp(idx + delta, 0, up.Count - 1);
            if (nidx == idx) return;
            (up[idx].QueueOrder, up[nidx].QueueOrder) = (up[nidx].QueueOrder, up[idx].QueueOrder);
            Persist(force: true);
        }
        Notify();
    }

    public void Pause(string workno)
    {
        if (_activeClaims.TryGetValue(workno, out var claim))
            try { claim.Cts.Cancel(); } catch { /* ignore */ }
        lock (_gate)
        {
            var j = _jobs.FirstOrDefault(x => x.Workno == workno);
            if (j is not null && j.State == DownloadJobState.Downloading)
                j.State = DownloadJobState.Paused;
            Persist(force: true);
        }
        Notify();
    }

    public void ResumeJob(string workno)
    {
        _extractOnly.TryRemove(workno, out _);
        lock (WorkReservationLock(workno))
        {
            lock (_gate)
            {
                var j = _jobs.FirstOrDefault(x => x.Workno == workno);
                if (j is null) return;
                if (j.State is DownloadJobState.Paused or DownloadJobState.Failed)
                {
                    j.State = DownloadJobState.Queued;
                    j.ErrorMessage = null;
                }
                Persist(force: true);
            }
        }
        Notify();
        _wake.Writer.TryWrite("resume");
    }

    /// <summary>Resume interrupted jobs without discarding partial downloads or queue order.</summary>
    public void ResumeAll()
    {
        List<string> candidates;
        lock (_gate)
            candidates = _jobs
                .Where(job => job.State is DownloadJobState.Paused or DownloadJobState.Failed)
                .Select(job => job.Workno)
                .ToList();
        var changed = false;
        foreach (var workno in candidates)
        {
            lock (WorkReservationLock(workno))
            {
                lock (_gate)
                {
                    var job = _jobs.FirstOrDefault(x => x.Workno == workno);
                    if (job is null || job.State is not (DownloadJobState.Paused or DownloadJobState.Failed))
                        continue;
                    _extractOnly.TryRemove(job.Workno, out _);
                    job.State = DownloadJobState.Queued;
                    job.ErrorMessage = null;
                    changed = true;
                }
            }
        }
        if (changed)
            lock (_gate) Persist(force: true);
        Notify();
        _wake.Writer.TryWrite("resume-all");
    }

    public void ClearCompleted()
    {
        List<string> removed;
        lock (_gate)
        {
            removed = _jobs
                .Where(j => j.State is DownloadJobState.Completed
                    or DownloadJobState.Failed
                    or DownloadJobState.CorruptArchive)
                .Select(j => j.Workno)
                .ToList();
            if (removed.Count == 0) return;
            _jobs.RemoveAll(j => removed.Contains(j.Workno));
            Persist(force: true);
        }
        foreach (var workno in removed)
        {
            _extractOnly.TryRemove(workno, out _);
            if (_activeClaims.TryRemove(workno, out var claim))
            {
                try { claim.Cts.Cancel(); } catch { /* already done */ }
                claim.Cts.Dispose();
            }
            TryDeleteWorkCache(workno);
        }
        Notify();
    }

    private bool TryGetSafeWorkCacheDir(string workno, out string cacheDir) =>
        TryGetSafeWorkCacheDir(_settings.Current.CacheDirectory, workno, out cacheDir);

    private static bool TryGetSafeWorkCacheDir(string? cacheDirectory, string workno, out string cacheDir)
    {
        cacheDir = "";
        var safeWorkno = SanitizeDownloadFileName(workno);
        if (safeWorkno is null || string.IsNullOrWhiteSpace(cacheDirectory))
            return false;
        var cacheBase = Path.GetFullPath(cacheDirectory);
        if (IsReparsePointPath(cacheBase))
            return false;
        var candidate = Path.GetFullPath(Path.Combine(cacheBase, safeWorkno));
        var prefix = cacheBase.EndsWith(Path.DirectorySeparatorChar)
            ? cacheBase
            : cacheBase + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || IsReparsePointPath(candidate))
            return false;
        cacheDir = candidate;
        return true;
    }

    private void TryDeleteWorkCache(string workno) =>
        TryDeleteWorkCache(_settings.Current.CacheDirectory, workno);

    private void TryDeleteWorkCache(string? cacheDirectory, string workno)
    {
        if (!TryGetSafeWorkCacheDir(cacheDirectory, workno, out var cacheDir))
            return;
        try
        {
            if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to wipe cache for {Workno}", workno);
        }
    }

    public void RequestRedownload(string workno)
    {
        _extractOnly.TryRemove(workno, out _);
        TryDeleteWorkCache(workno);
        lock (WorkReservationLock(workno))
        {
            lock (_gate)
            {
                var j = _jobs.FirstOrDefault(x => x.Workno == workno);
                if (j is not null)
                {
                    j.State = DownloadJobState.Queued;
                    j.BytesDownloaded = 0;
                    j.ProgressPercent = 0;
                    j.ErrorMessage = null;
                }
                Persist(force: true);
            }
        }
        Notify();
        _wake.Writer.TryWrite("redownload");
    }

    public void RequestRetryExtract(string workno)
    {
        _extractOnly[workno] = 0;
        lock (WorkReservationLock(workno))
        {
            lock (_gate)
            {
                var j = _jobs.FirstOrDefault(x => x.Workno == workno);
                if (j is null) return;
                j.State = DownloadJobState.Queued;
                j.ErrorMessage = null;
                if (j.ProgressPercent < 99) j.ProgressPercent = 99;
                Persist(force: true);
            }
        }
        Notify();
        _wake.Writer.TryWrite("retry-extract");
    }

    private void OnSettingsChanged()
    {
        _downloadSlots.SetMax(_settings.Current.MaxConcurrentDownloads);
        _extractSlots.SetMax(_settings.Current.MaxConcurrentExtracts);
        ApplyProxyFromSettings();
        _wake.Writer.TryWrite("settings");
    }

    private void OnSessionExpired()
    {
        if (!_auth.HasAnyAuthenticatedAccount) PauseForAuth();
        else
        {
            foreach (var entry in _activeClaims)
                if (!_auth.IsSessionGenerationCurrent(entry.Value.Session.AccountId, entry.Value.Session.Generation))
                    try { entry.Value.Cts.Cancel(); } catch { /* ignore */ }
            Notify();
            _wake.Writer.TryWrite("account-expired");
        }
    }

    private void OnAccountRemoved()
    {
        var hadActiveClaims = !_activeClaims.IsEmpty;
        Volatile.Write(ref _pendingOrphanCleanup, 1);
        foreach (var entry in _activeClaims)
            if (!_auth.IsSessionGenerationCurrent(entry.Value.Session.AccountId, entry.Value.Session.Generation))
                try { entry.Value.Cts.Cancel(); } catch { /* ignore */ }
        TerminateIneligibleQueuedJobs(includeMissingWorks: true);
        if (!hadActiveClaims && _activeClaims.IsEmpty)
            Interlocked.CompareExchange(ref _pendingOrphanCleanup, 0, 1);
        else
            _wake.Writer.TryWrite("account-removed");
    }

    private void TerminateIneligibleQueuedJobs(bool includeMissingWorks, CancellationToken ct = default)
    {
        List<DownloadJob> queued;
        lock (_gate)
            queued = _jobs.Where(j => j.State == DownloadJobState.Queued).OrderBy(j => j.QueueOrder).ToList();

        var terminatedAny = false;
        foreach (var job in queued)
        {
            if (ct.IsCancellationRequested) break;
            lock (WorkReservationLock(job.Workno))
            {
                lock (_gate)
                {
                    var current = _jobs.FirstOrDefault(j => j.Workno == job.Workno);
                    if (current is null || current.State != DownloadJobState.Queued || _activeClaims.ContainsKey(job.Workno))
                        continue;
                    var work = _db.GetWork(job.Workno);
                    if ((includeMissingWorks && work is null) || work is { IsUnmanagedLocal: true })
                    {
                        current.State = DownloadJobState.Failed;
                        current.ErrorMessage = "downloads.unmanagedLocal";
                        terminatedAny = true;
                    }
                }
            }
        }
        if (terminatedAny)
        {
            lock (_gate) Persist(force: true);
            Notify();
        }
    }

    private void OnAuthChanged()
    {
        foreach (var entry in _activeClaims)
            if (!_auth.IsSessionGenerationCurrent(entry.Value.Session.AccountId, entry.Value.Session.Generation))
                try { entry.Value.Cts.Cancel(); } catch { /* ignore */ }

        if (_auth.HasAnyAuthenticatedAccount)
        {
            if (_pausedForAuth)
            {
                _pausedForAuth = false;
                _logger.LogInformation("Auth restored; resuming download queue");
            }
            Notify();
            _wake.Writer.TryWrite("auth-resumed");
        }
        else
        {
            if (_auth.NeedsRelogin) _pausedForAuth = true;
            Notify();
            _wake.Writer.TryWrite("auth-changed");
        }
    }

    /// <summary>Cancel active downloads and stop the pump until re-login.</summary>
    public void PauseForAuth()
    {
        _pausedForAuth = true;
        foreach (var claim in _activeClaims.Values)
        {
            try { claim.Cts.Cancel(); }
            catch { /* ignore */ }
        }
        Notify();
    }

    private void ApplyProxyFromSettings() =>
        _api.ConfigureProxy(_settings.Current.ProxyMode, _settings.Current.ProxyUrl);

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var _ in _wake.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await PumpAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task PumpAsync(CancellationToken ct)
    {
        // Terminate ineligible queued jobs even when logged out; preserve synthetic paused fixtures while auth-paused
        // (account removal sets _pendingOrphanCleanup until all unwinding claims have drained).
        var hadActiveClaims = !_activeClaims.IsEmpty;
        var pendingOrphan = Volatile.Read(ref _pendingOrphanCleanup) != 0;
        TerminateIneligibleQueuedJobs(includeMissingWorks: !_pausedForAuth || pendingOrphan, ct);
        if (pendingOrphan && !hadActiveClaims && _activeClaims.IsEmpty)
            Interlocked.CompareExchange(ref _pendingOrphanCleanup, 0, 1);

        if (_pausedForAuth || !_auth.HasAnyAuthenticatedAccount)
            return;

        List<DownloadJob> queued;
        lock (_gate)
            queued = _jobs.Where(j => j.State == DownloadJobState.Queued).OrderBy(j => j.QueueOrder).ToList();

        foreach (var job in queued)
        {
            if (ct.IsCancellationRequested || _pausedForAuth) break;
            ActiveJobClaim? claimed = null;
            var terminalFailure = false;
            lock (WorkReservationLock(job.Workno))
            {
                lock (_gate)
                {
                    var current = _jobs.FirstOrDefault(j => j.Workno == job.Workno);
                    if (current is null || current.State != DownloadJobState.Queued || _activeClaims.ContainsKey(job.Workno))
                        continue;
                    var work = _db.GetWork(job.Workno);
                    if (work is null || work.IsUnmanagedLocal)
                    {
                        current.State = DownloadJobState.Failed;
                        current.ErrorMessage = "downloads.unmanagedLocal";
                        Persist(force: true);
                        terminalFailure = true;
                    }
                    else if (_auth.TryResolveSessionForWork(work, out var session) && session is not null)
                    {
                        var candidate = new ActiveJobClaim(CancellationTokenSource.CreateLinkedTokenSource(ct), session);
                        if (_activeClaims.TryAdd(job.Workno, candidate))
                        {
                            // Recheck generation after publishing claim so concurrent logout/removal cannot miss us.
                            if (_auth.IsSessionGenerationCurrent(session.AccountId, session.Generation))
                            {
                                claimed = candidate;
                            }
                            else
                            {
                                _activeClaims.TryRemove(new KeyValuePair<string, ActiveJobClaim>(job.Workno, candidate));
                                candidate.Cts.Dispose();
                            }
                        }
                        else
                        {
                            candidate.Cts.Dispose();
                        }
                    }
                }
            }
            if (terminalFailure) { Notify(); continue; }
            if (claimed is not null)
                _ = Task.Run(() => RunJobAsync(job.Workno, claimed, ct), ct);
        }
    }

    private async Task RunJobAsync(string workno, ActiveJobClaim claim, CancellationToken ct)
    {
        var linked = claim.Cts;
        var session = claim.Session;
        var extractOnly = _extractOnly.TryRemove(workno, out _);
        try
        {
            var skipDownload = extractOnly && HasCachedArchive(workno);
            if (!skipDownload)
            {
                await _downloadSlots.WaitAsync(linked.Token).ConfigureAwait(false);
                try
                {
                    // Persist Downloading first so orphan reconciliation retains the work row, then re-verify eligibility.
                    SetState(workno, DownloadJobState.Downloading);
                    var work = _db.GetWork(workno);
                    if (work is null || work.IsUnmanagedLocal)
                    {
                        Fail(workno, "downloads.unmanagedLocal", DownloadJobState.Failed);
                        return;
                    }
                    var ok = await DownloadWorkAsync(workno, session, linked.Token).ConfigureAwait(false);
                    if (!ok) return;
                }
                finally
                {
                    _downloadSlots.Release();
                }
            }

            await _extractSlots.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                SetState(workno, DownloadJobState.Extracting);
                var extractWork = _db.GetWork(workno);
                if (extractWork is null || extractWork.IsUnmanagedLocal)
                {
                    Fail(workno, "downloads.unmanagedLocal", DownloadJobState.Failed);
                    return;
                }
                await ExtractWorkAsync(workno, linked.Token).ConfigureAwait(false);
            }
            finally
            {
                _extractSlots.Release();
            }
        }
        catch (NestSessionExpiredException ex)
        {
            _logger.LogWarning(ex, "Session expired during job {Workno}", workno);
            await _auth.InvalidateAccountSessionAsync(session.AccountId, session.Generation).ConfigureAwait(false);
            lock (_gate)
            {
                var j = _jobs.FirstOrDefault(x => x.Workno == workno);
                if (j is not null && j.State != DownloadJobState.Paused)
                    j.State = DownloadJobState.Queued;
                Persist(force: true);
            }
            Notify();
        }
        catch (OperationCanceledException)
        {
            var work = _db.GetWork(workno);
            lock (_gate)
            {
                var j = _jobs.FirstOrDefault(x => x.Workno == workno);
                if (j is not null)
                {
                    if (work is null || work.IsUnmanagedLocal)
                    {
                        j.State = DownloadJobState.Failed;
                        j.ErrorMessage = "downloads.unmanagedLocal";
                    }
                    else if (j.State != DownloadJobState.Paused)
                    {
                        j.State = DownloadJobState.Queued;
                    }
                }
                Persist(force: true);
            }
            Notify();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Job failed {Workno}", workno);
            Fail(workno, ex.Message, DownloadJobState.Failed);
        }
        finally
        {
            _activeClaims.TryRemove(new KeyValuePair<string, ActiveJobClaim>(workno, claim));
            claim.Cts.Dispose();
            _wake.Writer.TryWrite("next");
        }
    }

    private async Task<bool> DownloadWorkAsync(string workno, AccountSessionSnapshot session, CancellationToken ct)
    {
        var detail = await _api.GetProductDetailAsync(workno, _settings.Current.ApiLocale, ct, session.SessionId)
            .ConfigureAwait(false);
        var files = detail?.ContentsWithUrl?.Where(f => !string.IsNullOrEmpty(f.Url)).ToList() ?? [];
        if (files.Count == 0)
        {
            Fail(workno, "No download URLs in product detail", DownloadJobState.Failed);
            return false;
        }

        if (!TryGetSafeWorkCacheDir(workno, out var cacheDir))
        {
            Fail(workno, "Unsafe download cache directory", DownloadJobState.Failed);
            return false;
        }
        Directory.CreateDirectory(cacheDir);
        if (!TryGetSafeWorkCacheDir(workno, out var cacheRoot))
        {
            Fail(workno, "Unsafe download cache directory", DownloadJobState.Failed);
            return false;
        }
        long total = 0, done = 0;
        foreach (var f in files)
        {
            if (long.TryParse(f.FileSize, out var sz)) total += sz;
        }
        UpdateJob(workno, j => j.BytesTotal = total > 0 ? total : j.BytesTotal, persist: true);

        ApplyProxyFromSettings();
        using var client = _api.CreateDownloadClient(session.SessionId);
        var limit = _settings.Current.RateLimitMBps;

        var cachePrefix = cacheRoot.EndsWith(Path.DirectorySeparatorChar)
            ? cacheRoot
            : cacheRoot + Path.DirectorySeparatorChar;
        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            var rawName = string.IsNullOrWhiteSpace(f.FileName)
                ? Path.GetFileName(new Uri(f.Url!).AbsolutePath)
                : f.FileName;
            var name = SanitizeDownloadFileName(rawName);
            if (name is null)
            {
                Fail(workno, "Invalid download filename", DownloadJobState.Failed);
                return false;
            }
            var dest = Path.GetFullPath(Path.Combine(cacheRoot, name));
            if (!dest.StartsWith(cachePrefix, StringComparison.OrdinalIgnoreCase) || IsReparsePointPath(dest))
            {
                Fail(workno, "Invalid download filename", DownloadJobState.Failed);
                return false;
            }
            UpdateJob(workno, j => j.CurrentFileName = name, persist: false);
            var existing = File.Exists(dest) ? new FileInfo(dest).Length : 0L;
            using var req = new HttpRequestMessage(HttpMethod.Get, f.Url);
            if (existing > 0)
                req.Headers.Range = new RangeHeaderValue(existing, null);

            using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (res.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                done += existing;
                continue;
            }
            var respondingUri = res.RequestMessage?.RequestUri ?? new Uri(f.Url!);
            if (DlsiteApiClient.IsApprovedSessionOrigin(respondingUri, _api.AllowLoopbackSessionOriginsForTest))
                DlsiteApiClient.EnsureAuthedStatus(res);
            res.EnsureSuccessStatusCode();
            if (IsReparsePointPath(cacheRoot) || IsReparsePointPath(dest))
            {
                Fail(workno, "Unsafe download cache destination", DownloadJobState.Failed);
                return false;
            }
            var append = res.StatusCode == System.Net.HttpStatusCode.PartialContent;
            await using var input = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var output = new FileStream(
                dest, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

            var buffer = new byte[81920];
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long window = 0;
            while (true)
            {
                var read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read <= 0) break;
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                done += read;
                window += read;
                SessionBytes += read;
                if (sw.ElapsedMilliseconds >= 200)
                {
                    CurrentSpeedBps = window / (sw.Elapsed.TotalSeconds + 0.001);
                    if (CurrentSpeedBps > MaxSpeedBps) MaxSpeedBps = CurrentSpeedBps;
                    window = 0;
                    sw.Restart();
                    var pct = total > 0 ? done * 100.0 / total : 0;
                    UpdateJob(workno, j =>
                    {
                        j.BytesDownloaded = done;
                        j.ProgressPercent = Math.Min(99, pct);
                    }, persist: false);
                }
                if (limit > 0)
                {
                    var maxBps = limit * 1024 * 1024;
                    var elapsed = sw.Elapsed.TotalSeconds + 0.001;
                    var allowed = maxBps * elapsed;
                    if (window > allowed)
                    {
                        var sleep = TimeSpan.FromSeconds((window - allowed) / maxBps);
                        if (sleep > TimeSpan.Zero)
                            await Task.Delay(sleep, ct).ConfigureAwait(false);
                    }
                }
            }
        }
        UpdateJob(workno, j => { j.BytesDownloaded = done; j.ProgressPercent = 99; }, persist: true);
        return true;
    }

    private async Task ExtractWorkAsync(string workno, CancellationToken ct)
    {
        var extractCacheBase = _settings.Current.CacheDirectory;
        if (!TryGetSafeWorkCacheDir(extractCacheBase, workno, out var cacheDir))
        {
            Fail(workno, "Unsafe download cache directory", DownloadJobState.Failed);
            return;
        }
        var archive = ArchiveExtractor.FindPrimaryArchive(cacheDir);
        if (archive is null)
        {
            Fail(workno, "No archive in cache", DownloadJobState.Failed);
            return;
        }

        var libRoot = _settings.Current.LibraryDirectory;
        var contentRoot = LibraryService.ResolveContentRoot(libRoot);
        var work = _db.GetWork(workno);
        var maker = LibraryService.SanitizePathSegment(work?.MakerName);
        var title = LibraryService.SanitizePathSegment(work?.WorkName);
        // Nest layout Game/{maker}/{workName} (or {maker}/{work} at root); fall back to workno.
        var dest = maker.Length > 0 && title.Length > 0
            ? Path.Combine(contentRoot, maker, title)
            : Path.Combine(contentRoot, workno);
        // Imported works can use a different layout. Update the actual installed path.
        if (!string.IsNullOrWhiteSpace(work?.InstallPath))
            dest = RecoveryPaths.Normalize(work.InstallPath);
        var recoveryRoot = Path.Combine(Path.GetDirectoryName(dest)!, ".dlsite-client");
        FileStream lease;
        try { lease = WorkDestinationLease.Acquire(_workLockDirectory, dest); }
        catch (BackupOperationException)
        {
            Fail(workno, "backup.workBusy", DownloadJobState.Failed);
            return;
        }
        using var destinationLease = lease;
        using var install = new InstallStaging(dest, recoveryRoot,
            new BackupMetadata(workno, DateTimeOffset.UtcNow, work?.LocalUpdateDate));
        var (ok, message) = await _extractor.ExtractAsync(archive, install.StagePath, ct).ConfigureAwait(false);
        if (!ok)
        {
            var test = await _extractor.TestAsync(archive, ct).ConfigureAwait(false);
            if (test is ArchiveTestResult.Corrupt or ArchiveTestResult.IncompleteSplit)
            {
                Fail(workno, message, DownloadJobState.CorruptArchive);
                return;
            }
            // test OK / tool missing / unknown → keep cache; UI offers retry extract
            Fail(workno, message, DownloadJobState.Failed);
            return;
        }

        BeforeInstallCommit?.Invoke();
        install.Commit(ct);
        _logger.LogInformation("Installed {Workno}; previous install backup: {Backup}", workno, install.BackupPath);
        _db.SetDownloaded(workno, true, dest, work?.UpdateDate);
        TryDeleteWorkCache(extractCacheBase, workno);

        lock (_gate)
        {
            var j = _jobs.FirstOrDefault(x => x.Workno == workno);
            if (j is not null)
            {
                j.State = DownloadJobState.Completed;
                j.ProgressPercent = 100;
                j.CompletedAt = DateTimeOffset.Now;
                j.ErrorMessage = null;
            }
            Persist(force: true);
        }
        _library.Reload();
        Notify();
    }

    private static bool IsReparsePointPath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return false;
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return true;
            if (Directory.Exists(path)) return new DirectoryInfo(path).LinkTarget is not null;
            return new FileInfo(path).LinkTarget is not null;
        }
        catch { return true; }
    }

    internal static string? SanitizeDownloadFileName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return null;
        var trimmed = rawName.Trim();
        if (trimmed is "." or "..") return null;
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains('\0')) return null;
        if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        return Path.GetFileName(trimmed) == trimmed ? trimmed : null;
    }

    private void Fail(string workno, string message, DownloadJobState state)
    {
        lock (_gate)
        {
            var j = _jobs.FirstOrDefault(x => x.Workno == workno);
            if (j is not null)
            {
                j.State = state;
                j.ErrorMessage = message;
            }
            Persist(force: true);
        }
        Notify();
    }

    private void SetState(string workno, DownloadJobState state)
    {
        UpdateJob(workno, j => j.State = state, persist: true);
    }

    private void UpdateJob(string workno, Action<DownloadJob> mutate, bool persist)
    {
        lock (_gate)
        {
            var j = _jobs.FirstOrDefault(x => x.Workno == workno);
            if (j is null) return;
            mutate(j);
            if (persist)
                Persist(force: true);
            else
                Persist(force: false);
        }
        Notify();
    }

    private void Persist(bool force)
    {
        if (!force)
        {
            var now = Environment.TickCount64;
            if (now - _lastProgressPersistTicks < 2000)
                return;
            _lastProgressPersistTicks = now;
        }
        else
        {
            _lastProgressPersistTicks = Environment.TickCount64;
        }

        _db.SaveDownloadJobs(_jobs);
    }

    private void Notify() => Changed?.Invoke();

    public async ValueTask DisposeAsync()
    {
        _settings.Changed -= OnSettingsChanged;
        _auth.SessionExpired -= OnSessionExpired;
        _auth.AccountRemoved -= OnAccountRemoved;
        _auth.Changed -= OnAuthChanged;
        _runCts.Cancel();
        _wake.Writer.TryComplete();
        try { await _loop.ConfigureAwait(false); } catch { /* ignore */ }
        _runCts.Dispose();
    }
}
