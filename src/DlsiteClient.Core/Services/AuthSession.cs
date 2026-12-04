using DlsiteClient.Core.Api;
using DlsiteClient.Core.Models;
using DlsiteClient.Core.Storage;
using DlsiteClient.Platform;
using Microsoft.Extensions.Logging;

namespace DlsiteClient.Core.Services;

public sealed class AuthSession
{
    public const string CredKeySid = "session_id";
    public const string CredKeyLoginId = "login_id";
    public const string LegacyMigrationMarkerKey = "r8_legacy_account_migrated";
    public static string CredentialKeyFor(string accountId) => $"session_id:{accountId}";

    private readonly DlsiteApiClient _api;
    private readonly ICredentialStore _creds;
    private readonly ILogger<AuthSession> _logger;
    private readonly LibraryDatabase? _db;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _mutationGate = new(1, 1);
    private readonly Dictionary<string, (string SessionId, long Generation)> _sessions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _transientMissingCreds = new(StringComparer.Ordinal);
    private long _nextGeneration;
    private long _legacyGeneration;
    private List<AccountInfo> _accounts = [];
    private bool _legacyNeedsRelogin;

    public AuthSession(DlsiteApiClient api, ICredentialStore creds, ILogger<AuthSession> logger, LibraryDatabase? db = null)
    {
        _api = api; _creds = creds; _logger = logger; _db = db;
    }

    public IReadOnlyList<AccountInfo> Accounts { get { lock (_gate) return _accounts.ToArray(); } }
    public AccountInfo? ActiveAccount { get { lock (_gate) return _accounts.FirstOrDefault(a => a.IsActive); } }
    public string? ActiveAccountId => ActiveAccount?.AccountId;
    public string? LoginId { get; private set; }
    public bool IsLoggedIn => _api.IsLoggedIn;
    public bool HasAnyAuthenticatedAccount => _db is null ? _api.IsLoggedIn : HasSessions();
    public bool NeedsRelogin => _db is null ? _legacyNeedsRelogin : Accounts.Any(a => a.NeedsRelogin);
    public event Action? Changed;
    public event Action? SessionExpired;
    public event Action? AccountRemoved;

    private bool HasSessions() { lock (_gate) return _sessions.Count > 0; }

    public async Task RestoreAsync(CancellationToken ct = default)
    {
        bool shouldNotify;
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_db is null)
            {
                var legacySid = await _creds.GetAsync(CredKeySid, ct).ConfigureAwait(false);
                LoginId = await _creds.GetAsync(CredKeyLoginId, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(legacySid))
                {
                    lock (_gate)
                    {
                        _legacyGeneration++;
                        _api.SetSession(legacySid);
                        _legacyNeedsRelogin = false;
                    }
                    _logger.LogInformation("Restored session from credential store");
                    shouldNotify = true;
                }
                else shouldNotify = false;
            }
            else
            {
                var accounts = _db.GetAllAccounts();
                if (accounts.Count == 0 && _db.GetSetting(LegacyMigrationMarkerKey) is null)
                {
                    var legacySid = await _creds.GetAsync(CredKeySid, ct).ConfigureAwait(false);
                    var legacyLoginId = await _creds.GetAsync(CredKeyLoginId, ct).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(legacySid))
                    {
                        var accountId = !string.IsNullOrWhiteSpace(legacyLoginId) ? legacyLoginId.Trim() : "legacy";
                        await _creds.SaveAsync(CredentialKeyFor(accountId), legacySid, ct).ConfigureAwait(false);
                        _db.UpsertAccount(new AccountInfo(accountId,
                            !string.IsNullOrWhiteSpace(legacyLoginId) ? legacyLoginId.Trim() : accountId,
                            legacyLoginId, true, false, DateTimeOffset.UtcNow, null), LegacyMigrationMarkerKey, adoptOwnerlessNestWorks: true);
                        try { await _creds.DeleteAsync(CredKeySid, ct).ConfigureAwait(false); await _creds.DeleteAsync(CredKeyLoginId, ct).ConfigureAwait(false); }
                        catch (Exception ex) { _logger.LogWarning(ex, "Could not delete migrated legacy credentials"); }
                        accounts = _db.GetAllAccounts();
                    }
                }
                lock (_gate)
                {
                    _sessions.Clear();
                    _transientMissingCreds.Clear();
                }
                foreach (var account in accounts)
                {
                    if (account.NeedsRelogin) continue;
                    string? sid = null;
                    try { sid = await _creds.GetAsync(CredentialKeyFor(account.AccountId), ct).ConfigureAwait(false); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Credential store lookup failed for {AccountId}", account.AccountId); }
                    if (!string.IsNullOrEmpty(sid))
                    {
                        lock (_gate) _sessions[account.AccountId] = (sid, ++_nextGeneration);
                    }
                    else
                    {
                        // Keep transient restore misses in-memory so temporary Secret Service outages do not permanently mark SQLite expired.
                        lock (_gate) _transientMissingCreds.Add(account.AccountId);
                    }
                }
                SyncActiveStateLocked();
                shouldNotify = HasAnyAuthenticatedAccount || NeedsRelogin;
            }
        }
        finally { _mutationGate.Release(); }
        if (shouldNotify) Changed?.Invoke();
    }

    public async Task ApplyLoginAsync(string sessionId, string? loginId, CancellationToken ct = default) =>
        _ = await ApplyAccountLoginAsync(sessionId, loginId, null, null, ct).ConfigureAwait(false);

    public async Task<AccountInfo?> ApplyAccountLoginAsync(string sessionId, string? loginId,
        string? displayName = null, string? targetAccountId = null, CancellationToken ct = default)
    {
        AccountInfo? saved;
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_db is null)
            {
                await _creds.SaveAsync(CredKeySid, sessionId, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(loginId)) await _creds.SaveAsync(CredKeyLoginId, loginId, ct).ConfigureAwait(false);
                lock (_gate)
                {
                    _legacyGeneration++;
                    _api.LoginWithSessionId(sessionId);
                    LoginId = loginId;
                    _legacyNeedsRelogin = false;
                }
                saved = null;
            }
            else
            {
                var normalizedLoginId = string.IsNullOrWhiteSpace(loginId) ? null : loginId.Trim();
                var existing = !string.IsNullOrWhiteSpace(targetAccountId) ? _db.GetAccount(targetAccountId)
                    : normalizedLoginId is not null ? _db.GetAccountByLoginId(normalizedLoginId) : null;
                if (!string.IsNullOrWhiteSpace(targetAccountId) && existing is null)
                    throw new InvalidOperationException("accounts.targetNotFound");
                if (!string.IsNullOrWhiteSpace(targetAccountId) && existing is not null)
                {
                    if (!string.IsNullOrWhiteSpace(existing.LoginId))
                    {
                        if (normalizedLoginId is null
                            || !string.Equals(existing.LoginId, normalizedLoginId, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("accounts.identityMismatch");
                    }
                    if (normalizedLoginId is not null)
                    {
                        var owner = _db.GetAccountByLoginId(normalizedLoginId);
                        if (owner is not null && !string.Equals(owner.AccountId, existing.AccountId, StringComparison.Ordinal))
                            throw new InvalidOperationException("accounts.identityMismatch");
                    }
                }
                var accountId = existing?.AccountId ?? (normalizedLoginId ?? $"acct-{Guid.NewGuid():N}");
                var resolvedDisplay = !string.IsNullOrWhiteSpace(displayName) ? displayName.Trim()
                    : normalizedLoginId ?? existing?.DisplayName ?? accountId;
                var previousCred = await _creds.GetAsync(CredentialKeyFor(accountId), ct).ConfigureAwait(false);
                await _creds.SaveAsync(CredentialKeyFor(accountId), sessionId, ct).ConfigureAwait(false);
                var account = new AccountInfo(accountId, resolvedDisplay, normalizedLoginId ?? existing?.LoginId, true, false,
                    existing?.AddedAtUtc ?? DateTimeOffset.UtcNow, existing?.LastSyncedAtUtc);
                try { _db.UpsertAccount(account, LegacyMigrationMarkerKey); }
                catch
                {
                    try
                    {
                        if (previousCred is null) await _creds.DeleteAsync(CredentialKeyFor(accountId), CancellationToken.None).ConfigureAwait(false);
                        else await _creds.SaveAsync(CredentialKeyFor(accountId), previousCred, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception rollbackEx) { _logger.LogWarning(rollbackEx, "Failed to roll back credential for {AccountId}", accountId); }
                    throw;
                }
                lock (_gate)
                {
                    _transientMissingCreds.Remove(accountId);
                    _sessions[accountId] = (sessionId, ++_nextGeneration);
                }
                SyncActiveStateLocked();
                saved = _db.GetAccount(accountId);
            }
        }
        finally { _mutationGate.Release(); }
        Changed?.Invoke();
        return saved;
    }

    public async Task LoginWithOidcAsync(string idToken, string state, string sessionState, CancellationToken ct = default) =>
        await LoginAccountWithOidcAsync(idToken, state, sessionState, null, null, ct).ConfigureAwait(false);

    public async Task<AccountInfo?> LoginAccountWithOidcAsync(string idToken, string state, string sessionState,
        string? displayName = null, string? targetAccountId = null, CancellationToken ct = default)
    {
        var data = await _api.LoginWithIdTokenAsync(idToken, state, sessionState, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(data?.SessionId)) throw new InvalidOperationException("Nest login returned no session_id");
        return await ApplyAccountLoginAsync(data.SessionId, data.LoginId, displayName, targetAccountId, ct).ConfigureAwait(false);
    }

    public bool SetActiveAccount(string accountId)
    {
        bool changed;
        _mutationGate.Wait();
        try
        {
            if (_db is null || !_db.SetActiveAccount(accountId)) return false;
            SyncActiveStateLocked();
            changed = true;
        }
        finally { _mutationGate.Release(); }
        if (changed) Changed?.Invoke();
        return true;
    }

    public void RenameAccount(string accountId, string displayName)
    {
        _mutationGate.Wait();
        try
        {
            if (_db is null) throw new InvalidOperationException("Account database unavailable");
            _db.RenameAccount(accountId, displayName);
            SyncActiveStateLocked();
        }
        finally { _mutationGate.Release(); }
        Changed?.Invoke();
    }

    public bool TryGetAccountSession(string accountId, out AccountSessionSnapshot? snapshot)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(accountId, out var session))
            { snapshot = new(accountId, session.SessionId, session.Generation); return true; }
        }
        snapshot = null; return false;
    }

    public bool IsSessionGenerationCurrent(string accountId, long generation)
    {
        lock (_gate)
        {
            if (_db is null) return _api.IsLoggedIn && _legacyGeneration == generation;
            return _sessions.TryGetValue(accountId, out var session) && session.Generation == generation;
        }
    }

    public bool TryResolveSessionForWork(WorkItem? work, out AccountSessionSnapshot? snapshot)
    {
        if (work is null) { snapshot = null; return false; }
        if (work is { IsUnmanagedLocal: true }) { snapshot = null; return false; }
        if (_db is null)
        {
            lock (_gate)
            {
                if (_api.IsLoggedIn) { snapshot = new("legacy", _api.SessionId!, _legacyGeneration); return true; }
            }
            snapshot = null; return false;
        }
        lock (_gate)
        {
            var activeId = _accounts.FirstOrDefault(a => a.IsActive)?.AccountId;
            if (work is { AccountIds.Count: > 0 })
            {
                if (activeId is not null && work.AccountIds.Contains(activeId, StringComparer.Ordinal)
                    && _sessions.TryGetValue(activeId, out var active))
                { snapshot = new(activeId, active.SessionId, active.Generation); return true; }
                foreach (var id in work.AccountIds)
                    if (_sessions.TryGetValue(id, out var owner))
                    { snapshot = new(id, owner.SessionId, owner.Generation); return true; }
                snapshot = null; return false;
            }
            if (activeId is not null && _sessions.TryGetValue(activeId, out var current))
            { snapshot = new(activeId, current.SessionId, current.Generation); return true; }
        }
        snapshot = null; return false;
    }

    public async Task<bool> RunWithSessionFenceAsync(string accountId, long expectedGeneration,
        Func<bool> action, CancellationToken ct = default)
    {
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        bool committed;
        try
        {
            if (!IsSessionGenerationCurrent(accountId, expectedGeneration)
                || _db?.GetAccount(accountId) is null) return false;
            committed = action();
            if (committed && _db is not null)
                SyncActiveStateLocked();
        }
        finally { _mutationGate.Release(); }
        if (committed) Changed?.Invoke();
        return committed;
    }

    public async Task InvalidateAccountSessionAsync(string accountId, long expectedGeneration, CancellationToken ct = default)
    {
        bool invalidated;
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_db is null)
            {
                lock (_gate)
                {
                    if (!_api.IsLoggedIn || _legacyGeneration != expectedGeneration) return;
                    _legacyGeneration++;
                    _api.SetSession(null); LoginId = null; _legacyNeedsRelogin = true;
                }
                try { await _creds.DeleteAsync(CredKeySid, ct).ConfigureAwait(false); await _creds.DeleteAsync(CredKeyLoginId, ct).ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed clearing legacy credentials"); }
                invalidated = true;
            }
            else
            {
                bool active;
                lock (_gate)
                {
                    if (!_sessions.TryGetValue(accountId, out var current) || current.Generation != expectedGeneration) return;
                    active = _accounts.Any(a => a.AccountId == accountId && a.IsActive);
                }
                if (_db.GetAccount(accountId) is not null) _db.SetAccountNeedsRelogin(accountId, true);
                lock (_gate)
                {
                    _sessions.Remove(accountId);
                    _transientMissingCreds.Remove(accountId);
                }
                SyncActiveStateLocked();
                try
                {
                    await _creds.DeleteAsync(CredentialKeyFor(accountId), ct).ConfigureAwait(false);
                    if (active) { await _creds.DeleteAsync(CredKeySid, ct).ConfigureAwait(false); await _creds.DeleteAsync(CredKeyLoginId, ct).ConfigureAwait(false); }
                }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed clearing expired account credentials"); }
                invalidated = true;
            }
        }
        finally { _mutationGate.Release(); }
        if (invalidated) { SessionExpired?.Invoke(); Changed?.Invoke(); }
    }

    public async Task InvalidateLocalSessionAsync(CancellationToken ct = default)
    {
        bool invalidated;
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_db is not null)
            {
                string? activeId;
                lock (_gate)
                {
                    activeId = _accounts.FirstOrDefault(a => a.IsActive)?.AccountId;
                    if (activeId is null || !_sessions.ContainsKey(activeId)) return;
                }
                if (_db.GetAccount(activeId) is not null) _db.SetAccountNeedsRelogin(activeId, true);
                lock (_gate)
                {
                    _sessions.Remove(activeId);
                    _transientMissingCreds.Remove(activeId);
                }
                SyncActiveStateLocked();
                try
                {
                    await _creds.DeleteAsync(CredentialKeyFor(activeId), ct).ConfigureAwait(false);
                    await _creds.DeleteAsync(CredKeySid, ct).ConfigureAwait(false);
                    await _creds.DeleteAsync(CredKeyLoginId, ct).ConfigureAwait(false);
                }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed clearing expired active account credentials"); }
                invalidated = true;
            }
            else
            {
                lock (_gate)
                {
                    if (!_api.IsLoggedIn && _legacyNeedsRelogin) return;
                    _legacyGeneration++;
                    _api.SetSession(null); LoginId = null; _legacyNeedsRelogin = true;
                }
                try { await _creds.DeleteAsync(CredKeySid, ct).ConfigureAwait(false); await _creds.DeleteAsync(CredKeyLoginId, ct).ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to clear credential store after session expiry"); }
                invalidated = true;
            }
        }
        finally { _mutationGate.Release(); }
        if (invalidated) { SessionExpired?.Invoke(); Changed?.Invoke(); }
    }

    public async Task RemoveAccountAsync(string accountId, CancellationToken ct = default)
    {
        if (_db is null) { await LogoutAsync(ct).ConfigureAwait(false); return; }
        string? sid;
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool active;
            lock (_gate)
            {
                active = _accounts.Any(a => a.AccountId == accountId && a.IsActive);
                sid = _sessions.TryGetValue(accountId, out var value) ? value.SessionId : null;
            }
            _db.RemoveAccountAndReconcileWorks(accountId);
            lock (_gate)
            {
                _sessions.Remove(accountId);
                _transientMissingCreds.Remove(accountId);
                ++_nextGeneration;
            }
            SyncActiveStateLocked();
            try
            {
                await _creds.DeleteAsync(CredentialKeyFor(accountId), ct).ConfigureAwait(false);
                if (active) { await _creds.DeleteAsync(CredKeySid, ct).ConfigureAwait(false); await _creds.DeleteAsync(CredKeyLoginId, ct).ConfigureAwait(false); }
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed deleting credentials for removed account {AccountId}", accountId); }
        }
        finally { _mutationGate.Release(); }
        // Notify local listeners immediately so in-flight download claims cancel before waiting on best-effort remote logout.
        AccountRemoved?.Invoke();
        Changed?.Invoke();
        if (!string.IsNullOrEmpty(sid))
        {
            try { await _api.LogoutAsync(ct, sid).ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogWarning(ex, "Remote logout failed during account removal"); }
        }
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        if (_db is null)
        {
            string? capturedSid;
            await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                lock (_gate)
                {
                    capturedSid = _api.SessionId;
                    _legacyGeneration++;
                    _api.SetSession(null);
                    LoginId = null;
                    _legacyNeedsRelogin = false;
                }
                await _creds.DeleteAsync(CredKeySid, ct).ConfigureAwait(false);
                await _creds.DeleteAsync(CredKeyLoginId, ct).ConfigureAwait(false);
            }
            finally { _mutationGate.Release(); }
            Changed?.Invoke();
            if (!string.IsNullOrEmpty(capturedSid))
            {
                try { await _api.LogoutAsync(ct, capturedSid).ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogWarning(ex, "Remote logout failed"); }
            }
            return;
        }
        string? sid = null;
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var activeId = _accounts.FirstOrDefault(a => a.IsActive)?.AccountId;
            if (activeId is null)
            {
                lock (_gate) { _api.SetSession(null); LoginId = null; _legacyNeedsRelogin = false; }
                try { await _creds.DeleteAsync(CredKeySid, ct).ConfigureAwait(false); await _creds.DeleteAsync(CredKeyLoginId, ct).ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed deleting legacy credentials on logout"); }
            }
            else
            {
                if (_db.GetAccount(activeId) is not null) _db.SetAccountNeedsRelogin(activeId, true);
                lock (_gate)
                {
                    sid = _sessions.TryGetValue(activeId, out var value) ? value.SessionId : null;
                    _sessions.Remove(activeId);
                    _transientMissingCreds.Remove(activeId);
                    ++_nextGeneration;
                }
                SyncActiveStateLocked();
                try
                {
                    await _creds.DeleteAsync(CredentialKeyFor(activeId), ct).ConfigureAwait(false);
                    await _creds.DeleteAsync(CredKeySid, ct).ConfigureAwait(false);
                    await _creds.DeleteAsync(CredKeyLoginId, ct).ConfigureAwait(false);
                }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed deleting credentials on logout for {AccountId}", activeId); }
            }
        }
        finally { _mutationGate.Release(); }
        Changed?.Invoke();
        if (!string.IsNullOrEmpty(sid))
        {
            try { await _api.LogoutAsync(ct, sid).ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogWarning(ex, "Remote logout failed"); }
        }
    }

    private void SyncActiveStateLocked()
    {
        if (_db is null) return;
        var persisted = _db.GetAllAccounts();
        lock (_gate)
        {
            _accounts = persisted
                .Select(a => !a.NeedsRelogin && _transientMissingCreds.Contains(a.AccountId)
                    ? a with { NeedsRelogin = true }
                    : a)
                .ToList();
            var selected = _accounts.FirstOrDefault(a => a.IsActive);
            var activeSid = selected is not null && !selected.NeedsRelogin && _sessions.TryGetValue(selected.AccountId, out var session)
                ? session.SessionId : null;
            _api.SetSession(activeSid);
            LoginId = selected?.LoginId ?? selected?.DisplayName;
        }
    }
}
