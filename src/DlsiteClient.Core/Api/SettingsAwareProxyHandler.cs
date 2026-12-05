using System.Net;
using DlsiteClient.Core.Services;

namespace DlsiteClient.Core.Api;

/// <summary>
/// Swaps the underlying <see cref="HttpMessageInvoker"/> cleanly when proxy settings change
/// without mutating a live <see cref="DelegatingHandler.InnerHandler"/> after first send.
/// </summary>
internal sealed class SettingsAwareProxyHandler : HttpMessageHandler
{
    private sealed class TransportSlot(HttpMessageInvoker invoker)
    {
        private int _inFlight;
        private int _retired;

        public HttpMessageInvoker Invoker { get; } = invoker;

        public bool TryAcquire()
        {
            while (true)
            {
                if (Volatile.Read(ref _retired) != 0) return false;
                var current = Volatile.Read(ref _inFlight);
                if (Interlocked.CompareExchange(ref _inFlight, current + 1, current) == current)
                {
                    if (Volatile.Read(ref _retired) == 0) return true;
                    Release();
                    return false;
                }
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _inFlight) == 0 && Volatile.Read(ref _retired) != 0)
                DisposeOnce();
        }

        public void Retire()
        {
            if (Interlocked.Exchange(ref _retired, 1) == 0 && Volatile.Read(ref _inFlight) == 0)
                DisposeOnce();
        }

        private int _disposed;
        private void DisposeOnce()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Invoker.Dispose();
        }
    }

    private readonly SettingsService _settings;
    private readonly bool _allowRedirects;
    private readonly object _gate = new();
    private string _key;
    private TransportSlot _slot;
    private bool _disposed;

    public SettingsAwareProxyHandler(SettingsService settings, bool allowRedirects = true)
    {
        _settings = settings;
        _allowRedirects = allowRedirects;
        _key = KeyOf(settings.Current);
        _slot = new TransportSlot(new HttpMessageInvoker(BuildHandler(settings.Current), disposeHandler: true));
        _settings.Changed += OnSettingsChanged;
    }

    internal HttpClientHandler? CurrentHandlerForTest { get; private set; }

    private void OnSettingsChanged()
    {
        var s = _settings.Current;
        var key = KeyOf(s);
        TransportSlot? retired = null;
        lock (_gate)
        {
            if (_disposed || key == _key) return;
            retired = _slot;
            _slot = new TransportSlot(new HttpMessageInvoker(BuildHandler(s), disposeHandler: true));
            _key = key;
        }
        retired.Retire();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var currentUri = request.RequestUri;
        if (currentUri is null || !currentUri.IsAbsoluteUri
            || (currentUri.Scheme != Uri.UriSchemeHttp && currentUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("Unsupported request URL scheme");
        }
        var hasAuthHeaders = request.Headers.Contains("Cookie") || request.Headers.Contains("Authorization");
        if (hasAuthHeaders && !DlsiteApiClient.IsApprovedSessionOrigin(currentUri))
        {
            request.Headers.Remove("Cookie");
            request.Headers.Remove("Authorization");
        }

        const int maxRedirects = 10;
        var currentRequest = request;
        var ownedCurrentRequest = false;
        var method = request.Method;
        try
        {
            for (var hop = 0; ; hop++)
            {
                var response = await SendSingleHopAsync(currentRequest, cancellationToken).ConfigureAwait(false);
                var isRedirect = response.StatusCode is HttpStatusCode.MovedPermanently
                    or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect
                    or HttpStatusCode.PermanentRedirect;
                if (!_allowRedirects)
                {
                    ownedCurrentRequest = false;
                    return response;
                }
                if (!isRedirect || response.Headers.Location is null || hop >= maxRedirects)
                {
                    ownedCurrentRequest = false;
                    return response;
                }
                if (currentRequest.Content is not null && response.StatusCode != HttpStatusCode.SeeOther)
                {
                    ownedCurrentRequest = false;
                    return response;
                }

                var location = response.Headers.Location;
                var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                if (nextUri.Scheme != Uri.UriSchemeHttp && nextUri.Scheme != Uri.UriSchemeHttps)
                {
                    response.Dispose();
                    throw new InvalidOperationException("Unsupported redirect URL scheme");
                }
                if (response.StatusCode == HttpStatusCode.SeeOther)
                    method = HttpMethod.Get;
                var nextRequest = new HttpRequestMessage(method, nextUri);
                var allowAuth = DlsiteApiClient.IsApprovedSessionOrigin(nextUri);
                foreach (var header in request.Headers)
                {
                    if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!allowAuth && (header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                        || header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    nextRequest.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
                response.Dispose();
                if (ownedCurrentRequest)
                    currentRequest.Dispose();
                currentRequest = nextRequest;
                ownedCurrentRequest = true;
                currentUri = nextUri;
            }
        }
        finally
        {
            if (ownedCurrentRequest)
                currentRequest.Dispose();
        }
    }

    private async Task<HttpResponseMessage> SendSingleHopAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        TransportSlot slot;
        while (true)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                slot = _slot;
            }
            if (slot.TryAcquire()) break;
        }
        try
        {
            return await slot.Invoker.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            slot.Release();
        }
    }

    private static string KeyOf(Models.AppSettings s) =>
        $"{s.ProxyMode}|{s.ProxyUrl ?? ""}";

    private HttpClientHandler BuildHandler(Models.AppSettings s)
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            UseCookies = false
        };
        switch (s.ProxyMode)
        {
            case "system":
                handler.UseProxy = true;
                handler.Proxy = WebRequest.DefaultWebProxy;
                break;
            case "custom" when !string.IsNullOrWhiteSpace(s.ProxyUrl):
                handler.UseProxy = true;
                handler.Proxy = new WebProxy(s.ProxyUrl);
                break;
            default:
                handler.UseProxy = false;
                break;
        }

        CurrentHandlerForTest = handler;
        return handler;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            TransportSlot? toRetire = null;
            lock (_gate)
            {
                if (!_disposed)
                {
                    _disposed = true;
                    toRetire = _slot;
                }
            }
            _settings.Changed -= OnSettingsChanged;
            toRetire?.Retire();
        }
        base.Dispose(disposing);
    }
}
