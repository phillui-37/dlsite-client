using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DlsiteClient.Core.Serialization;
using Microsoft.Extensions.Logging;

namespace DlsiteClient.Core.Api;

public sealed class DlsiteApiClient
{
    public const string UserAgent = "DLsiteNest/2.0.28";
    public const string UserAgentWorkTypes = "DLSiteNest/2.0.28";
    public const string ApiBase = "https://www.dlsite.com";
    public const string LoginBase = "https://login.dlsite.com";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<DlsiteApiClient> _logger;
    private string? _sessionId;
    private string? _proxyUrl;
    private string _proxyMode = "off";

    public DlsiteApiClient(IHttpClientFactory httpClientFactory, ILogger<DlsiteApiClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public string? SessionId => _sessionId;
    public bool IsLoggedIn => !string.IsNullOrEmpty(_sessionId);
    internal bool AllowLoopbackSessionOriginsForTest { get; set; }
    internal string? RevisionApiBaseOverrideForTest { get; set; }

    public void SetSession(string? sessionId) => _sessionId = sessionId;

    public void ConfigureProxy(string mode, string? proxyUrl)
    {
        _proxyMode = mode;
        _proxyUrl = proxyUrl;
    }

    public async Task<LoginDataDto?> LoginWithIdTokenAsync(
        string idToken,
        string state,
        string sessionState,
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{ApiBase}/home/api/native-app/nest/login");
        req.Headers.TryAddWithoutValidation("Authorization", idToken);
        req.Headers.UserAgent.ParseAdd(UserAgent);
        req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["state"] = state,
            ["session_state"] = sessionState
        });
        using var res = await SendAsync(req, ct).ConfigureAwait(false);
        res.EnsureSuccessStatusCode();
        await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var dto = await JsonSerializer.DeserializeAsync(stream, AppJsonContext.Default.LoginResponseDto, ct)
            .ConfigureAwait(false);
        if (dto?.Meta?.Code is not (0 or 200) && dto?.Data?.SessionId is null)
            _logger.LogWarning("Login meta code unexpected: {Code}", dto?.Meta?.Code);
        return dto?.Data;
    }

    /// <summary>Dev/test: set SID directly (e.g. after manual OAuth capture).</summary>
    public void LoginWithSessionId(string sessionId) => _sessionId = sessionId;

    public async Task LogoutAsync(CancellationToken ct = default, string? sessionIdOverride = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete, $"{ApiBase}/home/api/native-app/nest/login");
        req.Headers.UserAgent.ParseAdd(UserAgent);
        var effectiveSid = sessionIdOverride ?? _sessionId;
        if (!string.IsNullOrEmpty(effectiveSid))
            req.Headers.TryAddWithoutValidation("Cookie", $"__DLsite_SID={effectiveSid};");
        try
        {
            using var res = await SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Logout request failed");
        }
        if (sessionIdOverride is null)
            _sessionId = null;
    }

    public async Task<IReadOnlyList<ProductDto>> FetchAllPurchasesAsync(string locale, CancellationToken ct = default, string? sessionIdOverride = null)
    {
        var all = new List<ProductDto>();
        var page = 1;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var batch = await FetchPurchasesPageAsync(locale, page, ct, sessionIdOverride).ConfigureAwait(false);
            if (batch.Count == 0) break;
            all.AddRange(batch);
            page++;
            if (page > 500)
                throw new InvalidOperationException("Nest purchases pagination exceeded safety page limit");
        }
        return all;
    }

    public async Task<IReadOnlyList<ProductDto>> FetchPurchasesPageAsync(
        string locale, int page, CancellationToken ct = default, string? sessionIdOverride = null)
    {
        var sid = ResolveAuthedSession(sessionIdOverride);
        var url = $"{ApiBase}/home/api/native-app/nest/purchases?locale={Uri.EscapeDataString(locale)}&page={page}";
        using var req = CreateAuthedGet(url, sid);
        using var res = await SendAsync(req, ct).ConfigureAwait(false);
        var respondingUri = res.RequestMessage?.RequestUri ?? req.RequestUri;
        var approvedOrigin = IsApprovedSessionOrigin(respondingUri, AllowLoopbackSessionOriginsForTest);
        if (approvedOrigin)
            EnsureAuthedStatus(res);
        res.EnsureSuccessStatusCode();
        await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        return ReadPurchasesPage(doc.RootElement, page, approvedOrigin);
    }

    private IReadOnlyList<ProductDto> ReadPurchasesPage(JsonElement root, int page, bool approvedOrigin)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Nest purchases API returned an empty response");

        MetaDto? meta = null;
        if (TryGetPropertyCaseInsensitive(root, "meta", out var metaElem) && metaElem.ValueKind == JsonValueKind.Object)
            meta = metaElem.Deserialize(AppJsonContext.Default.MetaDto);

        if (approvedOrigin)
            ThrowIfAuthMeta(meta);
        if (meta is not null && meta.Code is not (0 or 200))
            throw new InvalidOperationException($"Nest purchases API returned error code {meta.Code}");

        var hasData = TryGetPropertyCaseInsensitive(root, "data", out var dataElem);
        if (hasData && dataElem.ValueKind == JsonValueKind.Object)
        {
            int? dataCount = null;
            if (TryGetPropertyCaseInsensitive(dataElem, "count", out var countElem)
                && countElem.ValueKind == JsonValueKind.Number
                && countElem.TryGetInt32(out var parsedCount))
            {
                dataCount = parsedCount;
            }

            if (TryGetPropertyCaseInsensitive(dataElem, "purchases", out var purchasesElem))
            {
                if (purchasesElem.ValueKind == JsonValueKind.Array)
                    return purchasesElem.Deserialize(AppJsonContext.Default.ListProductDto) ?? [];
                if (purchasesElem.ValueKind == JsonValueKind.Null && (page > 1 || dataCount == 0))
                {
                    _logger.LogDebug("Nest purchases page {Page} returned null purchases array (count={Count}); ending pagination", page, dataCount);
                    return [];
                }
            }
            else if (page > 1)
            {
                _logger.LogDebug("Nest purchases page {Page} omitted purchases array (count={Count}); ending pagination", page, dataCount);
                return [];
            }
        }
        else if (page > 1 && (!hasData || dataElem.ValueKind == JsonValueKind.Null
            || (dataElem.ValueKind == JsonValueKind.Array && dataElem.GetArrayLength() == 0)))
        {
            _logger.LogDebug("Nest purchases page {Page} returned empty data ({Kind}); ending pagination", page, hasData ? dataElem.ValueKind.ToString() : "missing");
            return [];
        }

        _logger.LogWarning(
            "Nest purchases API missing purchases array on page {Page} (metaCode={MetaCode}, dataKind={DataKind})",
            page,
            meta?.Code,
            hasData ? dataElem.ValueKind.ToString() : "missing");
        throw new InvalidOperationException("Nest purchases API returned missing purchases array");
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    public async Task<ProductDetailDto?> GetProductDetailAsync(
        string workno, string locale, CancellationToken ct = default, string? sessionIdOverride = null)
    {
        var sid = ResolveAuthedSession(sessionIdOverride);
        const string fields =
            "age_category,dl_format,file_type,intro_s,machine,options,regist_date,work_name,work_name_kana,work_type,maker_id,maker_name,site_id,image_main,image_thum,contents_file_size,is_reserve_work,workno,contents_with_url,os_types,sales_date,inservice,on_sale";
        var url =
            $"{ApiBase}/home/api/native-app/nest/product/detail?workno={Uri.EscapeDataString(workno)}&locale={Uri.EscapeDataString(locale)}&is_ana=0&fields={Uri.EscapeDataString(fields)}";
        using var req = CreateAuthedGet(url, sid);
        using var res = await SendAsync(req, ct).ConfigureAwait(false);
        var respondingUri = res.RequestMessage?.RequestUri ?? req.RequestUri;
        var approvedOrigin = IsApprovedSessionOrigin(respondingUri, AllowLoopbackSessionOriginsForTest);
        if (approvedOrigin)
            EnsureAuthedStatus(res);
        res.EnsureSuccessStatusCode();
        await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        var detail = ReadProductDetail(doc.RootElement, approvedOrigin);
        NormalizeContentsUrls(detail);
        return detail;
    }

    /// <summary>
    /// Nest now returns a product array. Older builds returned <c>{ meta, data }</c>.
    /// </summary>
    private static ProductDetailDto? ReadProductDetail(JsonElement root, bool approvedOrigin)
    {
        switch (root.ValueKind)
        {
            case JsonValueKind.Array:
                return root.Deserialize(AppJsonContext.Default.ListProductDetailDto)?.FirstOrDefault();
            case JsonValueKind.Object:
            {
                var dto = root.Deserialize(AppJsonContext.Default.ProductDetailEnvelopeDto);
                if (approvedOrigin)
                    ThrowIfAuthMeta(dto?.Meta);
                else if (dto?.Meta?.Code is 401 or 403)
                    throw new InvalidOperationException($"Unexpected auth meta code {dto.Meta.Code} from unapproved origin");
                return dto?.Data?.FirstOrDefault();
            }
            default:
                throw new JsonException("product detail root is not an object or array");
        }
    }

    private static void NormalizeContentsUrls(ProductDetailDto? detail)
    {
        if (detail?.ContentsWithUrl is null) return;
        foreach (var file in detail.ContentsWithUrl)
        {
            if (file.Url is not null && file.Url.StartsWith("//", StringComparison.Ordinal))
                file.Url = "https:" + file.Url;
        }
    }

    public async Task<IReadOnlyList<WorkTypeDto>> GetWorkTypesAsync(string locale, CancellationToken ct = default)
    {
        var url = $"{ApiBase}/home/api/native-app/nest/all/work/types?locale={Uri.EscapeDataString(locale)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(UserAgentWorkTypes);
        using var res = await SendAsync(req, ct).ConfigureAwait(false);
        res.EnsureSuccessStatusCode();
        await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var dto = await JsonSerializer.DeserializeAsync(stream, AppJsonContext.Default.WorkTypeResponseDto, ct)
            .ConfigureAwait(false);
        return dto?.Data?.AllWorkTypes ?? [];
    }

    /// <summary>Public product.json — tags/genres + pack/DLC probe.</summary>
    public async Task<JsonDocument?> GetProductJsonAsync(string workno, CancellationToken ct = default, string? siteId = null, string? sessionIdOverride = null)
    {
        var url = $"{ApiBase}/{StoreSection(siteId)}/api/=/product.json?workno={Uri.EscapeDataString(workno)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(UserAgent);
        var sid = sessionIdOverride is null ? _sessionId : sessionIdOverride;
        if (!string.IsNullOrEmpty(sid))
            req.Headers.TryAddWithoutValidation("Cookie", $"__DLsite_SID={sid};");
        using var res = await SendAsync(req, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            _logger.LogDebug("product.json {Workno} status {Status}", workno, res.StatusCode);
            return null;
        }
        var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (text.Contains("SORRY", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("購入できません", StringComparison.Ordinal))
        {
            _logger.LogInformation("Geo-block or soft-fail for product.json {Workno}", workno);
            return null;
        }
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "product.json parse failed for {Workno}", workno);
            return null;
        }
    }

    private static string StoreSection(string? siteId) =>
        !string.IsNullOrWhiteSpace(siteId) && siteId.All(char.IsAsciiLetter) ? siteId : "maniax";

    public async Task<string?> GetProductPageAsync(string workno, string? siteId, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get,
            $"{ApiBase}/{StoreSection(siteId)}/work/=/product_id/{Uri.EscapeDataString(workno)}.html");
        req.Headers.UserAgent.ParseAdd(UserAgent);
        using var res = await SendAsync(req, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode) return null;
        return await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, string Body)> GetWorkRevisionsRawAsync(
        string workno, string? siteId, string? locale, CancellationToken ct = default, string? sessionIdOverride = null)
    {
        var baseUrl = RevisionApiBaseOverrideForTest ?? ApiBase;
        var uri = new Uri($"{baseUrl.TrimEnd('/')}/{StoreSection(siteId)}/product/revision/ajax");
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        var fields = new Dictionary<string, string> { ["workno"] = workno };
        if (!string.IsNullOrWhiteSpace(locale)) fields["locale"] = locale;
        request.Content = new FormUrlEncodedContent(fields);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        var sid = sessionIdOverride is null ? _sessionId : sessionIdOverride;
        if (!string.IsNullOrEmpty(sid) && IsApprovedSessionOrigin(uri, AllowLoopbackSessionOriginsForTest))
            request.Headers.TryAddWithoutValidation("Cookie", $"__DLsite_SID={sid};");
        try
        {
            using var response = await SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return (false, "");
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read == 0) break;
                if (output.Length + read > MaxRevisionResponseBytes) return (false, "");
                output.Write(buffer, 0, read);
            }
            return (true, System.Text.Encoding.UTF8.GetString(output.GetBuffer(), 0, checked((int)output.Length)));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException
            || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Revision request failed for {Workno}", workno);
            return (false, "");
        }
    }

    private const int MaxRevisionResponseBytes = 512 * 1024;

    public HttpClient CreateDownloadClient(string? sessionIdOverride = null) =>
        CreateDownloadClient(sessionIdOverride, CreateHandler(allowAutoRedirect: false));

    internal HttpClient CreateDownloadClient(string? sessionIdOverride, HttpMessageHandler innerHandler)
    {
        var sid = ResolveAuthedSession(sessionIdOverride);
        var handler = new ScopedSessionDownloadHandler(innerHandler, sid, _logger, AllowLoopbackSessionOriginsForTest);
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromHours(6)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return client;
    }

    internal static bool IsApprovedSessionOrigin(Uri? uri, bool allowLoopback = false)
    {
        if (uri is null || !uri.IsAbsoluteUri) return false;
        if (allowLoopback && uri.IsLoopback && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            return true;
        if (uri.Scheme != Uri.UriSchemeHttps) return false;
        var host = uri.Host;
        return host.Equals("dlsite.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".dlsite.com", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class ScopedSessionDownloadHandler(
        HttpMessageHandler innerHandler,
        string sessionId,
        ILogger logger,
        bool allowLoopback = false,
        int maxRedirects = 10)
        : DelegatingHandler(innerHandler)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var currentUri = request.RequestUri;
            if (currentUri is null || !currentUri.IsAbsoluteUri
                || (currentUri.Scheme != Uri.UriSchemeHttp && currentUri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException("Unsupported download URL scheme");
            }
            var method = request.Method;
            var cookies = new CookieContainer
            {
                PerDomainCapacity = 50,
                MaxCookieSize = 8192
            };
            for (var hop = 0; ; hop++)
            {
                var hopReq = new HttpRequestMessage(method, currentUri);
                var approvedHop = IsApprovedSessionOrigin(currentUri, allowLoopback);
                foreach (var header in request.Headers)
                {
                    if (header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                        || header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!approvedHop && header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                        continue;
                    hopReq.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                var sentCookieNames = new List<string>();
                var cookieParts = new List<string>();
                if (approvedHop)
                {
                    cookieParts.Add($"__DLsite_SID={sessionId}");
                    sentCookieNames.Add("__DLsite_SID");
                }
                var jarHeader = cookies.GetCookieHeader(currentUri);
                if (!string.IsNullOrWhiteSpace(jarHeader))
                {
                    foreach (var pair in jarHeader.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var eq = pair.IndexOf('=');
                        var name = eq > 0 ? pair[..eq].Trim() : pair;
                        if (name.Equals("__DLsite_SID", StringComparison.OrdinalIgnoreCase))
                            continue;
                        cookieParts.Add(pair);
                        sentCookieNames.Add(name);
                    }
                }
                if (cookieParts.Count > 0)
                    hopReq.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookieParts));

                HttpResponseMessage response;
                try
                {
                    response = await base.SendAsync(hopReq, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    hopReq.Dispose();
                    throw;
                }
                response.RequestMessage ??= hopReq;

                var setCookieCount = 0;
                if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
                {
                    foreach (var setCookie in setCookies)
                    {
                        setCookieCount++;
                        var eq = setCookie.IndexOf('=');
                        var semi = setCookie.IndexOf(';');
                        if (eq > 0 && (semi < 0 || eq < semi))
                        {
                            var name = setCookie[..eq].Trim();
                            if (name.Equals("__DLsite_SID", StringComparison.OrdinalIgnoreCase))
                                continue;
                        }
                        try
                        {
                            cookies.SetCookies(currentUri, setCookie);
                        }
                        catch (CookieException ex)
                        {
                            logger.LogDebug(ex, "Download hop {Hop} ignored invalid Set-Cookie from {Host}", hop, currentUri.Host);
                        }
                    }
                }

                var isRedirect = response.StatusCode is HttpStatusCode.MovedPermanently
                    or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect
                    or HttpStatusCode.PermanentRedirect;
                if (!isRedirect || response.Headers.Location is null || hop >= maxRedirects)
                {
                    if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    {
                        logger.LogWarning(
                            "Download hop {Hop} rejected ({Status}) at {Host}{Path} (approvedOrigin={Approved}, sentCookies={CookieNames}, setCookies={SetCookieCount})",
                            hop,
                            (int)response.StatusCode,
                            currentUri.Host,
                            currentUri.AbsolutePath,
                            approvedHop,
                            string.Join(",", sentCookieNames),
                            setCookieCount);
                    }
                    else
                    {
                        logger.LogDebug(
                            "Download hop {Hop} completed ({Status}) at {Host}{Path} (sentCookies={CookieNames}, setCookies={SetCookieCount})",
                            hop,
                            (int)response.StatusCode,
                            currentUri.Host,
                            currentUri.AbsolutePath,
                            string.Join(",", sentCookieNames),
                            setCookieCount);
                    }
                    return response;
                }

                var location = response.Headers.Location;
                var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                if (nextUri.Scheme != Uri.UriSchemeHttp && nextUri.Scheme != Uri.UriSchemeHttps)
                {
                    response.Dispose();
                    hopReq.Dispose();
                    throw new InvalidOperationException("Unsupported redirect URL scheme");
                }
                logger.LogDebug(
                    "Download hop {Hop} redirect ({Status}) {Host}{Path} -> {NextHost}{NextPath} (setCookies={SetCookieCount})",
                    hop,
                    (int)response.StatusCode,
                    currentUri.Host,
                    currentUri.AbsolutePath,
                    nextUri.Host,
                    nextUri.AbsolutePath,
                    setCookieCount);
                if (response.StatusCode == HttpStatusCode.SeeOther)
                    method = HttpMethod.Get;
                response.Dispose();
                hopReq.Dispose();
                currentUri = nextUri;
            }
        }
    }

    private HttpRequestMessage CreateAuthedGet(string url, string sid)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(UserAgent);
        req.Headers.TryAddWithoutValidation("Cookie", $"__DLsite_SID={sid};");
        return req;
    }

    private string ResolveAuthedSession(string? sessionIdOverride)
    {
        if (sessionIdOverride is not null)
        {
            if (string.IsNullOrWhiteSpace(sessionIdOverride))
                throw new InvalidOperationException("Not logged in");
            return sessionIdOverride;
        }
        if (string.IsNullOrWhiteSpace(_sessionId))
            throw new InvalidOperationException("Not logged in");
        return _sessionId;
    }

    /// <summary>Throw when Nest rejects the session cookie.</summary>
    public static void EnsureAuthedStatus(HttpResponseMessage res)
    {
        if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new NestSessionExpiredException(
                String.Format("Nest session rejected (HTTP {0})", (int)res.StatusCode));
        }
    }

    private static void ThrowIfAuthMeta(MetaDto? meta)
    {
        if (meta is null) return;
        if (meta.Code is 401 or 403)
        {
            throw new NestSessionExpiredException(
                String.Format("Nest session rejected (meta.code {0})", meta.Code));
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("dlsite");
        return await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    private HttpMessageHandler CreateHandler(bool allowAutoRedirect = true)
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = allowAutoRedirect,
            UseCookies = false
        };
        ApplyProxy(handler);
        return handler;
    }

    private void ApplyProxy(HttpClientHandler handler)
    {
        switch (_proxyMode)
        {
            case "system":
                handler.UseProxy = true;
                handler.Proxy = WebRequest.DefaultWebProxy;
                break;
            case "custom" when !string.IsNullOrWhiteSpace(_proxyUrl):
                handler.UseProxy = true;
                handler.Proxy = new WebProxy(_proxyUrl);
                break;
            default:
                handler.UseProxy = false;
                break;
        }
    }
}
