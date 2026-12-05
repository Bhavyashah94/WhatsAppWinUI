using System.Net;
using WhatsApp.Protocol.Abstractions;

namespace WhatsApp.Cli;

public enum HistoryCdnFaultMode
{
    None = 0,
    Transient = 1,
    Expired = 2
}

/// <summary>
/// Wraps <see cref="IHttpClient"/> so live CLI verification sessions can inject either transient
/// network failures or HTTP 404 expiry errors on encrypted history-sync CDN downloads.
/// </summary>
public sealed class CliFaultInjectingHttpClient : IHttpClient, IDisposable
{
    private readonly IHttpClient _inner;
    private readonly object _gate = new();
    private readonly HashSet<string> _faultedPaths = new(StringComparer.Ordinal);
    private HistoryCdnFaultMode _mode;
    private int _maxPaths;

    public CliFaultInjectingHttpClient(
        IHttpClient inner,
        HistoryCdnFaultMode initialMode = HistoryCdnFaultMode.None,
        int maxPaths = 1)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        Configure(initialMode, maxPaths);
    }

    public HistoryCdnFaultMode Mode
    {
        get { lock (_gate) return _mode; }
    }

    public int MaxPaths
    {
        get { lock (_gate) return _maxPaths; }
    }

    public IReadOnlyCollection<string> FaultedPaths
    {
        get { lock (_gate) return _faultedPaths.ToArray(); }
    }

    public void Configure(HistoryCdnFaultMode mode, int maxPaths = 1)
    {
        if (maxPaths < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPaths));
        }

        lock (_gate)
        {
            _mode = mode;
            _maxPaths = maxPaths;
            _faultedPaths.Clear();
        }
    }

    public Task<byte[]> GetBytesAsync(Uri url, long maxBytes = IHttpClient.DefaultMaxGetBytes, CancellationToken ct = default)
    {
        MaybeThrowHistoryFault(url);
        return _inner.GetBytesAsync(url, maxBytes, ct);
    }

    public Task<byte[]> GetBytesAsync(
        Uri url,
        IReadOnlyDictionary<string, string>? headers,
        long maxBytes = IHttpClient.DefaultMaxGetBytes,
        bool truncateAtMaxBytes = false,
        CancellationToken ct = default)
    {
        MaybeThrowHistoryFault(url);
        return _inner.GetBytesAsync(url, headers, maxBytes, truncateAtMaxBytes, ct);
    }

    public Task<byte[]> PostBytesAsync(Uri url, ReadOnlyMemory<byte> body, string contentType = "application/octet-stream", CancellationToken ct = default) =>
        _inner.PostBytesAsync(url, body, contentType, ct);

    public Task GetToStreamAsync(Uri url, Stream destination, long maxBytes = IHttpClient.DefaultMaxStreamDownloadBytes, CancellationToken ct = default)
    {
        MaybeThrowHistoryFault(url);
        return _inner.GetToStreamAsync(url, destination, maxBytes, ct);
    }

    public Task<byte[]> PostStreamAsync(
        Uri url,
        Stream body,
        long? contentLength = null,
        string contentType = "application/octet-stream",
        CancellationToken ct = default) =>
        _inner.PostStreamAsync(url, body, contentLength, contentType, ct);

    private void MaybeThrowHistoryFault(Uri url)
    {
        if (!url.Query.Contains("mms-type=md-msg-hist", StringComparison.OrdinalIgnoreCase)
            && !url.AbsolutePath.Contains("md-msg-hist", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        HistoryCdnFaultMode activeMode;
        lock (_gate)
        {
            if (_mode == HistoryCdnFaultMode.None || _maxPaths <= 0)
            {
                return;
            }

            // Fail every host retry for the first _maxPaths distinct directPaths.
            if (!_faultedPaths.Contains(url.AbsolutePath))
            {
                if (_faultedPaths.Count >= _maxPaths)
                {
                    return;
                }
                _faultedPaths.Add(url.AbsolutePath);
            }

            activeMode = _mode;
        }

        if (activeMode == HistoryCdnFaultMode.Expired)
        {
            throw new HttpRequestException($"Simulated history CDN 404 expiry for {url.AbsolutePath}", null, HttpStatusCode.NotFound);
        }

        throw new HttpRequestException($"Simulated transient history CDN drop for {url.AbsolutePath}");
    }

    public void Dispose()
    {
        if (_inner is IDisposable disp)
        {
            disp.Dispose();
        }
    }
}
