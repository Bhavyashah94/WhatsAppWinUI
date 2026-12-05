using System.Net.Http.Headers;
using WhatsApp.Protocol.Abstractions;

namespace WhatsApp.Transport;

/// <summary>
/// Pure pooled HTTP transport for MMS CDN blobs and MEX calls (zero crypto/proto dependencies).
/// </summary>
public sealed class WhatsAppHttpClient : IHttpClient, IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public WhatsAppHttpClient(HttpClient? httpClient = null)
    {
        if (httpClient != null)
        {
            _http = httpClient;
            _ownsClient = false;
        }
        else
        {
            _http = new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                AutomaticDecompression = System.Net.DecompressionMethods.All
            })
            {
                Timeout = TimeSpan.FromMinutes(60)
            };
            _ownsClient = true;
        }
    }

    public Task<byte[]> GetBytesAsync(Uri url, long maxBytes = IHttpClient.DefaultMaxGetBytes, CancellationToken ct = default)
        => GetBytesAsync(url, new HttpTransferOptions(), maxBytes, ct);

    public Task<byte[]> GetBytesAsync(
        Uri url,
        IReadOnlyDictionary<string, string>? headers,
        long maxBytes = IHttpClient.DefaultMaxGetBytes,
        bool truncateAtMaxBytes = false,
        CancellationToken ct = default)
        => GetBytesAsync(url, new HttpTransferOptions(Headers: headers, TruncateAtMaxBytes: truncateAtMaxBytes), maxBytes, ct);

    public async Task<byte[]> GetBytesAsync(
        Uri url,
        HttpTransferOptions options,
        long maxBytes = IHttpClient.DefaultMaxGetBytes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        using var ms = new MemoryStream();
        await GetToStreamCoreAsync(url, ms, options, maxBytes, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    public Task GetToStreamAsync(
        Uri url,
        Stream destination,
        long maxBytes = IHttpClient.DefaultMaxStreamDownloadBytes,
        CancellationToken ct = default)
        => GetToStreamCoreAsync(url, destination, new HttpTransferOptions(), maxBytes, ct);

    public Task GetToStreamAsync(
        Uri url,
        Stream destination,
        HttpTransferOptions options,
        long maxBytes = IHttpClient.DefaultMaxStreamDownloadBytes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return GetToStreamCoreAsync(url, destination, options, maxBytes, ct);
    }

    private async Task GetToStreamCoreAsync(
        Uri url,
        Stream destination,
        HttpTransferOptions options,
        long maxBytes,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(destination);
        using CancellationTokenSource? timeoutCts = CreateTimeoutCts(options.Timeout, ct, out CancellationToken effectiveCt);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyHeaders(req, options.Headers);

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, effectiveCt).ConfigureAwait(false);
            await EnsureSuccessOrThrowAsync(resp, effectiveCt).ConfigureAwait(false);

            long? contentLength = resp.Content.Headers.ContentLength;
            if (!options.TruncateAtMaxBytes && contentLength > maxBytes)
            {
                throw new InvalidOperationException($"HTTP response Content-Length ({contentLength}) exceeds maxBytes ({maxBytes}).");
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(effectiveCt).ConfigureAwait(false);
            byte[] buffer = new byte[65536];
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, effectiveCt).ConfigureAwait(false)) > 0)
            {
                if (total + read > maxBytes)
                {
                    if (options.TruncateAtMaxBytes)
                    {
                        int remaining = (int)(maxBytes - total);
                        if (remaining > 0)
                        {
                            await destination.WriteAsync(buffer.AsMemory(0, remaining), effectiveCt).ConfigureAwait(false);
                            total += remaining;
                            options.Progress?.Report((total, contentLength));
                        }
                        break;
                    }
                    throw new InvalidOperationException($"HTTP response stream exceeded maxBytes ({maxBytes}).");
                }
                total += read;
                await destination.WriteAsync(buffer.AsMemory(0, read), effectiveCt).ConfigureAwait(false);
                options.Progress?.Report((total, contentLength));
            }
        }
        catch (OperationCanceledException ex) when (timeoutCts is not null && timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"HTTP GET to {url.Host} timed out after {options.Timeout!.Value.TotalSeconds:F1}s.", ex);
        }
    }

    public Task<byte[]> PostBytesAsync(
        Uri url,
        ReadOnlyMemory<byte> body,
        string contentType = "application/octet-stream",
        CancellationToken ct = default)
        => PostBytesAsync(url, body, new HttpTransferOptions(), contentType, ct);

    public async Task<byte[]> PostBytesAsync(
        Uri url,
        ReadOnlyMemory<byte> body,
        HttpTransferOptions options,
        string contentType = "application/octet-stream",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        using CancellationTokenSource? timeoutCts = CreateTimeoutCts(options.Timeout, ct, out CancellationToken effectiveCt);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.TryAddWithoutValidation("Origin", "https://web.whatsapp.com");
            ApplyHeaders(req, options.Headers);
            using var content = new ReadOnlyMemoryContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            req.Content = content;
            using var resp = await _http.SendAsync(req, effectiveCt).ConfigureAwait(false);
            await EnsureSuccessOrThrowAsync(resp, effectiveCt).ConfigureAwait(false);
            options.Progress?.Report((body.Length, body.Length));
            return await resp.Content.ReadAsByteArrayAsync(effectiveCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (timeoutCts is not null && timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"HTTP POST to {url.Host} timed out after {options.Timeout!.Value.TotalSeconds:F1}s.", ex);
        }
    }

    public Task<byte[]> PostStreamAsync(
        Uri url,
        Stream body,
        long? contentLength = null,
        string contentType = "application/octet-stream",
        CancellationToken ct = default)
        => PostStreamAsync(url, body, new HttpTransferOptions(), contentLength, contentType, ct);

    public async Task<byte[]> PostStreamAsync(
        Uri url,
        Stream body,
        HttpTransferOptions options,
        long? contentLength = null,
        string contentType = "application/octet-stream",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(options);
        using CancellationTokenSource? timeoutCts = CreateTimeoutCts(options.Timeout, ct, out CancellationToken effectiveCt);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.TryAddWithoutValidation("Origin", "https://web.whatsapp.com");
            ApplyHeaders(req, options.Headers);
            long? totalLength = contentLength is >= 0
                ? contentLength
                : (body.CanSeek ? body.Length - body.Position : null);
            using var content = new NonDisposingStreamContent(body, 65536, totalLength, options.Progress);
            content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            if (contentLength is long len and >= 0)
            {
                content.Headers.ContentLength = len;
            }
            req.Content = content;
            using var resp = await _http.SendAsync(req, effectiveCt).ConfigureAwait(false);
            await EnsureSuccessOrThrowAsync(resp, effectiveCt).ConfigureAwait(false);
            return await resp.Content.ReadAsByteArrayAsync(effectiveCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (timeoutCts is not null && timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"HTTP POST to {url.Host} timed out after {options.Timeout!.Value.TotalSeconds:F1}s.", ex);
        }
    }

    private static void ApplyHeaders(HttpRequestMessage req, IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null)
        {
            return;
        }
        foreach (KeyValuePair<string, string> kvp in headers)
        {
            req.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
        }
    }

    private static CancellationTokenSource? CreateTimeoutCts(TimeSpan? timeout, CancellationToken ct, out CancellationToken effectiveCt)
    {
        if (timeout is not TimeSpan t || t <= TimeSpan.Zero || t == Timeout.InfiniteTimeSpan)
        {
            effectiveCt = ct;
            return null;
        }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(t);
        effectiveCt = cts.Token;
        return cts;
    }

    private static async Task EnsureSuccessOrThrowAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode)
        {
            return;
        }

        string bodySnippet = string.Empty;
        try
        {
            string raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                bodySnippet = raw.Length > 2048 ? raw[..2048] : raw;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Ignore secondary failures reading error payload.
        }

        string message = string.IsNullOrEmpty(bodySnippet)
            ? $"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})"
            : $"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}) body={bodySnippet}";
        throw new HttpRequestException(message, null, resp.StatusCode);
    }

    private sealed class NonDisposingStreamContent(
        Stream inner,
        int bufferSize,
        long? totalLength,
        IProgress<(long BytesTransferred, long? TotalBytes)>? progress) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context, CancellationToken cancellationToken)
        {
            if (progress is null)
            {
                await inner.CopyToAsync(stream, bufferSize, cancellationToken).ConfigureAwait(false);
                return;
            }

            byte[] buffer = new byte[bufferSize];
            long total = 0;
            int read;
            while ((read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                total += read;
                progress.Report((total, totalLength));
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            if (Headers.ContentLength is long explicitLen)
            {
                length = explicitLen;
                return true;
            }
            if (inner.CanSeek)
            {
                length = inner.Length - inner.Position;
                return true;
            }
            length = 0;
            return false;
        }
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _http.Dispose();
        }
    }
}
