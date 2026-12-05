using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using DlsiteClient.Core.Api;
using DlsiteClient.Core.Models;
using DlsiteClient.Core.Serialization;
using Microsoft.Extensions.Logging;

namespace DlsiteClient.Core.Services;

public readonly record struct AppSemVer(string Major, string Minor, string Patch, string? Prerelease) : IComparable<AppSemVer>
{
    public static bool TryParse(string? raw, out AppSemVer version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var value = raw.Trim();
        if (value.StartsWith('v') || value.StartsWith('V')) value = value[1..];
        var plus = value.IndexOf('+');
        if (plus >= 0)
        {
            var build = value[(plus + 1)..];
            if (build.Length == 0 || build.Split('.').Any(p => p.Length == 0
                || p.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-'))))
                return false;
            value = value[..plus];
        }
        var dash = value.IndexOf('-');
        var prerelease = dash >= 0 ? value[(dash + 1)..] : null;
        var core = dash >= 0 ? value[..dash] : value;
        var parts = core.Split('.');
        if (parts.Length != 3 || !IsNumericCore(parts[0]) || !IsNumericCore(parts[1]) || !IsNumericCore(parts[2]))
            return false;
        if (prerelease is not null && (prerelease.Length == 0 || prerelease.Split('.').Any(p => p.Length == 0
            || p.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-'))
            || p.Length > 1 && p.All(char.IsAsciiDigit) && p[0] == '0'))) return false;
        version = new(parts[0], parts[1], parts[2], prerelease);
        return true;
    }

    private static bool IsNumericCore(string value) =>
        value.Length > 0
        && !(value.Length > 1 && value[0] == '0')
        && value.All(char.IsAsciiDigit);

    public int CompareTo(AppSemVer other)
    {
        var compare = CompareNumericIdentifier(Major, other.Major);
        if (compare != 0) return compare;
        compare = CompareNumericIdentifier(Minor, other.Minor);
        if (compare != 0) return compare;
        compare = CompareNumericIdentifier(Patch, other.Patch);
        if (compare != 0) return compare;
        if (Prerelease is null) return other.Prerelease is null ? 0 : 1;
        if (other.Prerelease is null) return -1;
        var left = Prerelease.Split('.');
        var right = other.Prerelease.Split('.');
        for (var i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            var leftNumeric = left[i].All(char.IsAsciiDigit);
            var rightNumeric = right[i].All(char.IsAsciiDigit);
            if (leftNumeric && rightNumeric)
            {
                compare = CompareNumericIdentifier(left[i], right[i]);
            }
            else if (leftNumeric != rightNumeric)
                compare = leftNumeric ? -1 : 1;
            else
                compare = string.Compare(left[i], right[i], StringComparison.Ordinal);
            if (compare != 0) return compare;
        }
        return left.Length.CompareTo(right.Length);
    }

    private static int CompareNumericIdentifier(string left, string right)
    {
        var l = left.TrimStart('0');
        var r = right.TrimStart('0');
        var compare = l.Length.CompareTo(r.Length);
        return compare != 0 ? compare : string.Compare(l, r, StringComparison.Ordinal);
    }
}

public sealed class AppUpdateService
{
    public const string DefaultLatestReleaseUrl = "https://api.github.com/repos/phillui-37/dlsite-client/releases/latest";
    public const string CanonicalReleasesUrl = "https://github.com/phillui-37/dlsite-client/releases/latest";
    public const int MaxResponseBytes = 256 * 1024;
    public const int MaxRedirects = 3;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SettingsService _settings;
    private readonly ILogger<AppUpdateService> _logger;
    private readonly object _gate = new();
    private Task<AppUpdateInfo>? _inFlight;
    private long _checkSeq;
    private long _activeCheckId;
    private bool _inFlightManual;
    private bool _inFlightPassive;
    private bool _passiveCompleted;
    private string? _dismissedVersion;
    private AppUpdateInfo? _latestResult;

    public AppUpdateService(IHttpClientFactory httpClientFactory, SettingsService settings, ILogger<AppUpdateService> logger, string? currentVersionOverride = null)
    {
        _httpClientFactory = httpClientFactory;
        _settings = settings;
        _logger = logger;
        CurrentVersion = ResolveVersion(currentVersionOverride);
    }

    internal string LatestReleaseEndpointForTest { get; set; } = DefaultLatestReleaseUrl;
    internal bool AllowLoopbackEndpointForTest { get; set; }
    internal TimeSpan FetchTimeoutForTest { get; set; } = TimeSpan.FromSeconds(10);
    public string CurrentVersion { get; }
    public AppUpdateInfo? LatestResult { get { lock (_gate) return _latestResult; } }
    public string? DismissedVersion { get { lock (_gate) return _dismissedVersion; } }
    public bool ShouldShowBanner => LatestResult is { Status: AppUpdateStatus.UpdateAvailable, LatestVersion: { } version }
        && !string.Equals(version, DismissedVersion, StringComparison.OrdinalIgnoreCase);
    public event Action? Changed;

    public void DismissBanner(string? version = null)
    {
        lock (_gate) _dismissedVersion = version ?? _latestResult?.LatestVersion;
        Changed?.Invoke();
    }

    public async Task<AppUpdateInfo> CheckForUpdatesAsync(bool manual = false, CancellationToken ct = default)
    {
        if (!manual && !_settings.Current.CheckAppUpdates)
            return new(AppUpdateStatus.UpToDate, CurrentVersion, null, null, null, null);
        Task<AppUpdateInfo> shared;
        lock (_gate)
        {
            if (!manual && _passiveCompleted)
                return _latestResult ?? new(AppUpdateStatus.UpToDate, CurrentVersion, null, null, null, null);
            if (_inFlight is null)
            {
                var checkId = ++_checkSeq;
                _activeCheckId = checkId;
                _inFlightManual = manual;
                _inFlightPassive = !manual;
                _inFlight = Task.Run(() => StartCheckAsync(checkId, manual));
            }
            else
            {
                if (manual) _inFlightManual = true;
                else _inFlightPassive = true;
            }
            shared = _inFlight;
        }
        return await shared.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<AppUpdateInfo> StartCheckAsync(long checkId, bool manual)
    {
        AppUpdateInfo result;
        try
        {
            using var timeoutCts = new CancellationTokenSource(FetchTimeoutForTest);
            try { result = await FetchAsync(timeoutCts.Token).ConfigureAwait(false); }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "GitHub release check failed");
                result = new(AppUpdateStatus.Unavailable, CurrentVersion, null, null, null, null);
            }
            var enabled = _settings.Current.CheckAppUpdates;
            var notify = false;
            lock (_gate)
            {
                var ownsSlot = _activeCheckId == checkId;
                var shouldPublish = manual || (ownsSlot && _inFlightManual);
                var hadPassive = !manual || (ownsSlot && _inFlightPassive);
                if (ownsSlot)
                {
                    _inFlight = null;
                    _activeCheckId = 0;
                    _inFlightManual = false;
                    _inFlightPassive = false;
                }
                if (hadPassive && enabled) _passiveCompleted = true;
                if (!shouldPublish && !enabled)
                    return new(AppUpdateStatus.UpToDate, CurrentVersion, null, null, null, null);
                if (shouldPublish || result.Status == AppUpdateStatus.UpdateAvailable)
                {
                    _latestResult = result;
                    notify = true;
                }
            }
            if (notify) Changed?.Invoke();
            return result;
        }
        finally
        {
            lock (_gate)
            {
                if (_activeCheckId == checkId)
                {
                    _inFlight = null;
                    _activeCheckId = 0;
                    _inFlightManual = false;
                    _inFlightPassive = false;
                }
            }
        }
    }

    private async Task<AppUpdateInfo> FetchAsync(CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("github-updates");
        var uri = ValidateEndpoint(LatestReleaseEndpointForTest);
        for (var redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.UserAgent.ParseAdd($"DlsiteClient/{CurrentVersion}");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                return new(AppUpdateStatus.RateLimited, CurrentVersion, null, null, null, null);
            if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location)
            {
                if (redirects >= MaxRedirects) return Unavailable(CurrentVersion, "redirect_limit");
                var next = location.IsAbsoluteUri ? location : new Uri(uri, location);
                if (!AllowedRedirect(next)) return Unavailable(CurrentVersion, "redirect_rejected");
                uri = next;
                continue;
            }
            if (!response.IsSuccessStatusCode) return Unavailable(CurrentVersion, $"http_{(int)response.StatusCode}");
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var memory = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                var count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (count == 0) break;
                if (memory.Length + count > MaxResponseBytes) return Unavailable(CurrentVersion, "response_too_large");
                memory.Write(buffer, 0, count);
            }
            var dto = JsonSerializer.Deserialize(memory.GetBuffer().AsSpan(0, checked((int)memory.Length)), AppJsonContext.Default.GitHubReleaseDto);
            if (dto is null) return Unavailable(CurrentVersion, "invalid_response");
            if (dto.Draft || dto.Prerelease || !AppSemVer.TryParse(dto.TagName, out var remote)
                || remote.Prerelease is not null
                || !AppSemVer.TryParse(CurrentVersion, out var current))
                return new(AppUpdateStatus.UpToDate, CurrentVersion, null, null, null, null);
            var releaseUrl = ValidateReleaseUrl(dto.HtmlUrl);
            return new(remote.CompareTo(current) > 0
                ? AppUpdateStatus.UpdateAvailable : AppUpdateStatus.UpToDate,
                CurrentVersion, dto.TagName, releaseUrl, dto.Name, null);
        }
    }

    public static string ValidateReleaseUrl(string? rawUrl)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort || uri.UserInfo.Length != 0
            || !uri.AbsolutePath.StartsWith("/phillui-37/dlsite-client/releases/", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.Split('/').Any(segment => segment == ".."))
            return CanonicalReleasesUrl;
        return uri.AbsoluteUri;
    }

    private Uri ValidateEndpoint(string raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) return new(DefaultLatestReleaseUrl);
        if (AllowLoopbackEndpointForTest && uri.IsLoopback && uri.Scheme is "http" or "https") return uri;
        return uri.Scheme == Uri.UriSchemeHttps && uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort && uri.UserInfo.Length == 0 ? uri : new(DefaultLatestReleaseUrl);
    }

    private bool AllowedRedirect(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort && uri.UserInfo.Length == 0
        || AllowLoopbackEndpointForTest && uri.IsLoopback && uri.Scheme is "http" or "https";

    private static bool IsRedirect(HttpStatusCode code) => code is HttpStatusCode.MovedPermanently
        or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect
        or HttpStatusCode.PermanentRedirect;

    private static AppUpdateInfo Unavailable(string currentVersion, string error) =>
        new(AppUpdateStatus.Unavailable, currentVersion, null, null, null, error);

    private static string ResolveVersion(string? overrideVersion)
    {
        if (AppSemVer.TryParse(overrideVersion, out var parsedOverride)) return Format(parsedOverride);
        var assembly = Assembly.GetEntryAssembly();
        var info = assembly?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (AppSemVer.TryParse(info, out var parsedInfo)) return Format(parsedInfo);
        if (assembly?.GetName().Version is { } asmVer && asmVer.Major >= 0 && asmVer.Minor >= 0)
            return $"{asmVer.Major}.{asmVer.Minor}.{Math.Max(0, asmVer.Build)}";
        return "0.1.2";
    }

    private static string Format(AppSemVer version) =>
        $"{version.Major}.{version.Minor}.{version.Patch}{(version.Prerelease is null ? "" : "-" + version.Prerelease)}";
}
