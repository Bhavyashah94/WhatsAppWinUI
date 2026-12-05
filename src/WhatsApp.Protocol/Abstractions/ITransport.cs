using System.Net.WebSockets;

namespace WhatsApp.Protocol.Abstractions;

public enum TransportDisconnectKind
{
    None = 0,
    LocalDisconnect = 1,
    ServerClose = 2,
    StreamEnded = 3,
    ReadError = 4,
    NetworkOffline = 5
}

public sealed record TransportDisconnectReason(
    TransportDisconnectKind Kind,
    WebSocketCloseStatus? CloseStatus = null,
    string? Description = null,
    string? ErrorMessage = null);

/// <summary>
/// Raw binary duplex transport abstraction (WebSocket or in-memory test pipe).
/// Knows nothing about Noise, Protobuf, or SQLite.
/// </summary>
public interface ITransport : IAsyncDisposable
{
    bool IsConnected { get; }
    TransportDisconnectReason? DisconnectReason => null;
    Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default);
    ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken ct = default);
    Task DisconnectAsync(CancellationToken ct = default);
}

/// <summary>
/// Creates and races connections (supports Happy Eyeballs multi-endpoint dial).
/// </summary>
public interface ITransportFactory
{
    Task<ITransport> ConnectAsync(IReadOnlyList<Uri> endpoints, CancellationToken ct = default);
}

/// <summary>
/// Pure HTTP client abstraction for encrypted MMS CDN downloads/uploads and MEX GraphQL calls.
/// </summary>
public sealed record HttpTransferOptions(
    IReadOnlyDictionary<string, string>? Headers = null,
    TimeSpan? Timeout = null,
    IProgress<(long BytesTransferred, long? TotalBytes)>? Progress = null,
    bool TruncateAtMaxBytes = false);

/// <summary>
/// HTTP client abstraction for MMS CDN media upload/download and MEX queries.
/// </summary>
public interface IHttpClient
{
    public const long DefaultMaxGetBytes = 64L * 1024 * 1024;
    public const long DefaultMaxStreamDownloadBytes = 2L * 1024 * 1024 * 1024 + 64L * 1024 * 1024;

    Task<byte[]> GetBytesAsync(Uri url, long maxBytes = DefaultMaxGetBytes, CancellationToken ct = default);

    Task<byte[]> GetBytesAsync(
        Uri url,
        IReadOnlyDictionary<string, string>? headers,
        long maxBytes = DefaultMaxGetBytes,
        bool truncateAtMaxBytes = false,
        CancellationToken ct = default)
        => GetBytesAsync(url, maxBytes, ct);

    Task<byte[]> GetBytesAsync(
        Uri url,
        HttpTransferOptions options,
        long maxBytes = DefaultMaxGetBytes,
        CancellationToken ct = default)
        => GetBytesAsync(url, options?.Headers, maxBytes, options?.TruncateAtMaxBytes ?? false, ct);

    Task<byte[]> PostBytesAsync(Uri url, ReadOnlyMemory<byte> body, string contentType = "application/octet-stream", CancellationToken ct = default);

    Task<byte[]> PostBytesAsync(
        Uri url,
        ReadOnlyMemory<byte> body,
        HttpTransferOptions options,
        string contentType = "application/octet-stream",
        CancellationToken ct = default)
        => PostBytesAsync(url, body, contentType, ct);

    async Task GetToStreamAsync(Uri url, Stream destination, long maxBytes = DefaultMaxStreamDownloadBytes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        byte[] bytes = await GetBytesAsync(url, maxBytes, ct).ConfigureAwait(false);
        await destination.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    Task GetToStreamAsync(
        Uri url,
        Stream destination,
        HttpTransferOptions options,
        long maxBytes = DefaultMaxStreamDownloadBytes,
        CancellationToken ct = default)
        => GetToStreamAsync(url, destination, maxBytes, ct);

    async Task<byte[]> PostStreamAsync(
        Uri url,
        Stream body,
        long? contentLength = null,
        string contentType = "application/octet-stream",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var ms = contentLength is > 0 and <= int.MaxValue ? new MemoryStream((int)contentLength) : new MemoryStream();
        await body.CopyToAsync(ms, ct).ConfigureAwait(false);
        return await PostBytesAsync(url, ms.ToArray(), contentType, ct).ConfigureAwait(false);
    }

    Task<byte[]> PostStreamAsync(
        Uri url,
        Stream body,
        HttpTransferOptions options,
        long? contentLength = null,
        string contentType = "application/octet-stream",
        CancellationToken ct = default)
        => PostStreamAsync(url, body, contentLength, contentType, ct);
}
