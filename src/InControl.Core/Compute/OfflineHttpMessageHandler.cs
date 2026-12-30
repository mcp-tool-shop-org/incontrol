using System.Net;

namespace InControl.Core.Compute;

/// <summary>
/// Exception thrown when an outbound non-loopback HTTP request is blocked by offline mode.
/// Inherits from <see cref="HttpRequestException"/> so standard HTTP failure paths handle it cleanly.
/// </summary>
public sealed class OfflineModeException : HttpRequestException
{
    public Uri? BlockedUri { get; }

    public OfflineModeException(Uri? blockedUri)
        : base(blockedUri is null
            ? "Offline mode is enabled; outbound network requests are blocked."
            : $"Offline mode is enabled; outbound request to '{blockedUri.Host}' was blocked.")
    {
        BlockedUri = blockedUri;
    }
}

/// <summary>
/// Delegating HTTP handler that blocks all non-loopback outbound HTTP/HTTPS traffic whenever
/// offline mode is active, before any DNS lookup or socket connection occurs.
/// Loopback hosts (<c>127.0.0.1</c>, <c>::1</c>, <c>localhost</c>) remain allowed so local Ollama works offline.
/// </summary>
public sealed class OfflineHttpMessageHandler : DelegatingHandler
{
    private readonly Func<bool> _isOffline;

    public OfflineHttpMessageHandler(Func<bool> isOffline, HttpMessageHandler? innerHandler = null)
        : base(innerHandler ?? new HttpClientHandler { AllowAutoRedirect = false })
    {
        _isOffline = isOffline ?? throw new ArgumentNullException(nameof(isOffline));
    }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (_isOffline() && !IsLoopbackRequest(request.RequestUri))
        {
            throw new OfflineModeException(request.RequestUri);
        }

        return base.SendAsync(request, cancellationToken);
    }

    public static bool IsLoopbackRequest(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
            return false;

        if (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;

        var host = uri.Host.Trim('[', ']');
        return IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
    }
}
