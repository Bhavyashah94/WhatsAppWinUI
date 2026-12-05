using System.Net;
using Google.Protobuf;
using Whatsapp;
using WhatsApp.Protocol.Abstractions;
using WhatsApp.Protocol.Binary;
using WhatsApp.Protocol.Binary.Stanzas;
using WhatsApp.Protocol.Crypto;
using WhatsApp.Protocol.HistorySync;
using WhatsApp.Protocol.Noise;

namespace WhatsApp.Api;

/// <summary>
/// Downloads (or unwraps inline bootstrap), decompresses, decodes, and persists
/// <see cref="Message.Types.HistorySyncNotification"/> payloads into <see cref="IMessageHistoryStore"/>,
/// <see cref="ILidPnCache"/>, and <see cref="IMsgSecretStore"/>, emitting <see cref="HistorySyncReceivedEvent"/>.
/// Also handles expired/unreachable CDN chunks via <c>server-error</c> peer re-upload receipts.
/// </summary>
public sealed class HistorySyncCoordinator
{
    private readonly IWhatsAppBackend _backend;
    private readonly ILidPnCache _lidPnCache;
    private readonly MediaTransferClient? _mediaClient;
    private readonly Func<WhatsAppEvent, ValueTask> _emitEvent;
    private readonly NoiseSessionSocket? _socket;
    private readonly DeviceCredentials? _credentials;

    public HistorySyncCoordinator(
        IWhatsAppBackend backend,
        ILidPnCache lidPnCache,
        MediaTransferClient? mediaClient,
        Func<WhatsAppEvent, ValueTask> emitEvent,
        NoiseSessionSocket? socket = null,
        DeviceCredentials? credentials = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _lidPnCache = lidPnCache ?? throw new ArgumentNullException(nameof(lidPnCache));
        _mediaClient = mediaClient;
        _emitEvent = emitEvent ?? throw new ArgumentNullException(nameof(emitEvent));
        _socket = socket;
        _credentials = credentials;
    }

    private const int MaxConcurrentPendingDownloads = 3;

    /// <summary>
    /// Processes a critical initial bootstrap notification inline (with transient HTTP retries)
    /// without persisting it into <c>pending_history_syncs</c> so stale bootstrap snapshots cannot
    /// replay long after live updates.
    /// </summary>
    public async Task<HistorySyncBatch> ProcessCriticalBootstrapNotificationAsync(
        string notificationId,
        Message.Types.HistorySyncNotification notification,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(notificationId);
        ArgumentNullException.ThrowIfNull(notification);

        const int maxAttempts = 3;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await ProcessNotificationAsync(notification, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (IsExpiredOrMissingCdnBlob(ex))
                {
                    await TryRequestReuploadAsync(notificationId, notification, markPendingRow: false, ct).ConfigureAwait(false);
                    throw;
                }

                if (attempt >= maxAttempts)
                {
                    throw;
                }

                await Task.Delay(TimeSpan.FromSeconds(attempt), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Processes a durably queued <see cref="Message.Types.HistorySyncNotification"/> and removes
    /// its pending record once batch persistence and event emission complete. When CDN returns
    /// an expired/missing HTTP error (404/410), requests a peer re-upload from the primary phone
    /// and marks the queued row <c>reupload_pending</c> so normal drains wait for the replacement.
    /// </summary>
    public async Task<HistorySyncBatch> ProcessPendingNotificationAsync(
        string notificationId,
        Message.Types.HistorySyncNotification notification,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(notificationId);
        ArgumentNullException.ThrowIfNull(notification);

        try
        {
            HistorySyncBatch batch = await ProcessNotificationAsync(notification, ct).ConfigureAwait(false);
            await _backend.History.CompletePendingHistorySyncAsync(notificationId, ct).ConfigureAwait(false);
            return batch;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (IsExpiredOrMissingCdnBlob(ex))
            {
                await TryRequestReuploadAsync(notificationId, notification, markPendingRow: true, ct).ConfigureAwait(false);
            }
            throw;
        }
    }

    private async Task TryRequestReuploadAsync(
        string notificationId,
        Message.Types.HistorySyncNotification notification,
        bool markPendingRow,
        CancellationToken ct)
    {
        if (_socket is null
            || _credentials is null
            || notification.MediaKey.Length != MediaCipher.MediaKeyLength)
        {
            return;
        }

        Jid? primaryUser = _credentials.Lid?.ToNonAd() ?? _credentials.Pn?.ToNonAd();
        if (primaryUser is not Jid targetJid)
        {
            return;
        }

        (byte[] encPayload, byte[] iv12) = MediaRetryCrypto.EncryptServerErrorReceipt(
            notification.MediaKey.Span,
            notificationId);

        Node receipt = RetryAndMediaRetryStanzas.BuildHistorySyncServerErrorReceipt(
            notificationId,
            targetJid,
            encPayload,
            iv12);

        await _socket.SendNodeAsync(receipt, ct).ConfigureAwait(false);
        if (markPendingRow)
        {
            await _backend.History.MarkPendingHistorySyncReuploadAsync(notificationId, ct).ConfigureAwait(false);
        }
    }

    private static bool IsExpiredOrMissingCdnBlob(Exception ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone })
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Retries any incomplete <see cref="Message.Types.HistorySyncNotification"/> payloads persisted
    /// across disconnects or app restarts, pre-downloading up to 3 CDN chunks concurrently while
    /// committing SQLite batches sequentially and deleting each row once applied.
    /// </summary>
    public async Task<int> DrainPendingAsync(CancellationToken ct = default)
    {
        IReadOnlyList<(string Id, byte[] NotificationProtoBytes)> pending =
            await _backend.History.GetPendingHistorySyncsAsync(ct).ConfigureAwait(false);
        if (pending.Count == 0)
        {
            return 0;
        }

        var items = new List<(string Id, Message.Types.HistorySyncNotification Notification, Task<byte[]> DownloadTask)>(pending.Count);
        using var downloadGate = new SemaphoreSlim(MaxConcurrentPendingDownloads, MaxConcurrentPendingDownloads);

        try
        {
            foreach ((string id, byte[] protoBytes) in pending)
            {
                ct.ThrowIfCancellationRequested();

                Message.Types.HistorySyncNotification notification;
                try
                {
                    notification = Message.Types.HistorySyncNotification.Parser.ParseFrom(protoBytes);
                }
                catch (InvalidProtocolBufferException)
                {
                    // Drop permanently malformed payloads so they cannot block subsequent drains.
                    await _backend.History.CompletePendingHistorySyncAsync(id, ct).ConfigureAwait(false);
                    continue;
                }

                if ((notification.InitialHistBootstrapInlinePayload is not { Length: > 0 })
                    && (!notification.HasDirectPath || string.IsNullOrWhiteSpace(notification.DirectPath)))
                {
                    // Purge non-downloadable metadata notifications so they cannot block drain completion.
                    await _backend.History.CompletePendingHistorySyncAsync(id, ct).ConfigureAwait(false);
                    continue;
                }

                Task<byte[]> downloadTask = DownloadWithGateAsync(notification, downloadGate, ct);
                items.Add((id, notification, downloadTask));
            }

            int recovered = 0;
            foreach ((string id, Message.Types.HistorySyncNotification notification, Task<byte[]> downloadTask) in items)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    byte[] compressedZlib = await downloadTask.ConfigureAwait(false);
                    await ApplyDownloadedPayloadAsync(notification, compressedZlib, ct).ConfigureAwait(false);
                    await _backend.History.CompletePendingHistorySyncAsync(id, ct).ConfigureAwait(false);
                    recovered++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (IsExpiredOrMissingCdnBlob(ex))
                    {
                        await TryRequestReuploadAsync(id, notification, markPendingRow: true, ct).ConfigureAwait(false);
                    }

                    // Transient CDN or network failures remain queued for retry on the next reconnect.
                    await _emitEvent(new DecryptionFailureEvent(
                        id,
                        string.Empty,
                        string.Empty,
                        "HistorySyncDownloadError",
                        RetryCount: 0,
                        SentRetryReceipt: false,
                        Detail: $"{ex.GetType().Name}: {ex.Message}")).ConfigureAwait(false);
                }
            }

            return recovered;
        }
        finally
        {
            if (items.Count > 0)
            {
                try { await Task.WhenAll(items.Select(i => i.DownloadTask)).ConfigureAwait(false); }
                catch { /* Per-item errors and cancellations are handled in the loop or surfaced by caller. */ }
            }
        }
    }

    private async Task<byte[]> DownloadWithGateAsync(
        Message.Types.HistorySyncNotification notification,
        SemaphoreSlim gate,
        CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await DownloadPayloadAsync(notification, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<HistorySyncBatch> ProcessNotificationAsync(
        Message.Types.HistorySyncNotification notification,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(notification);

        if (notification.HasSyncType && notification.SyncType == Message.Types.HistorySyncType.InitialBootstrap)
        {
            HistorySyncProgressState? progressState = await _backend.History
                .GetHistorySyncProgressStateAsync(ct)
                .ConfigureAwait(false);
            if (progressState?.InitialCompleted == true)
            {
                return new HistorySyncBatch(
                    HistorySync.Types.HistorySyncType.InitialBootstrap,
                    notification.HasChunkOrder ? notification.ChunkOrder : null,
                    notification.HasProgress ? notification.Progress : null,
                    [],
                    [],
                    [],
                    []);
            }
        }

        byte[] compressedZlib = await DownloadPayloadAsync(notification, ct).ConfigureAwait(false);
        return await ApplyDownloadedPayloadAsync(notification, compressedZlib, ct).ConfigureAwait(false);
    }

    private async Task<byte[]> DownloadPayloadAsync(
        Message.Types.HistorySyncNotification notification,
        CancellationToken ct)
    {
        if (notification.HasInitialHistBootstrapInlinePayload && notification.InitialHistBootstrapInlinePayload.Length > 0)
        {
            return notification.InitialHistBootstrapInlinePayload.ToByteArray();
        }

        if (_mediaClient is null)
        {
            throw new InvalidOperationException("HistorySync CDN chunk requires MediaTransferClient (IHttpClient).");
        }
        if (!notification.HasDirectPath || notification.MediaKey.Length != MediaCipher.MediaKeyLength)
        {
            throw new InvalidDataException("HistorySyncNotification missing DirectPath or valid 32-byte MediaKey.");
        }

        return await _mediaClient.DownloadAsync(
            notification.DirectPath,
            WaMediaType.History,
            notification.MediaKey.ToByteArray(),
            notification.HasFileSha256 ? notification.FileSha256.ToByteArray() : ReadOnlyMemory<byte>.Empty,
            notification.HasFileEncSha256 ? notification.FileEncSha256.ToByteArray() : ReadOnlyMemory<byte>.Empty,
            ct).ConfigureAwait(false);
    }

    private async Task<HistorySyncBatch> ApplyDownloadedPayloadAsync(
        Message.Types.HistorySyncNotification notification,
        byte[] compressedZlib,
        CancellationToken ct)
    {

        byte[] protoBytes = HistorySyncInflater.Decompress(compressedZlib);
        uint? chunkOrder = notification.HasChunkOrder ? notification.ChunkOrder : null;
        uint? progress = notification.HasProgress ? notification.Progress : null;

        HistorySync proto = HistorySync.Parser.ParseFrom(protoBytes);
        HistorySyncBatch batch = HistorySyncDecoder.Decode(protoBytes, chunkOrder, progress);

        HistorySync.Types.HistorySyncType effectiveSyncType = notification.HasSyncType
            ? (HistorySync.Types.HistorySyncType)(int)notification.SyncType
            : batch.SyncType;

        if (effectiveSyncType == HistorySync.Types.HistorySyncType.OnDemand && proto.Conversations.Count != 1)
        {
            return new HistorySyncBatch(
                effectiveSyncType,
                batch.ChunkOrder,
                batch.Progress,
                [],
                [],
                [],
                []);
        }

        foreach (LidPnMappingRecord map in batch.LidMappings)
        {
            _lidPnCache.Learn(map.PnJid, map.LidJid, LidPnLearningSource.HistorySync);
        }
        foreach (InlineContactRecord contact in batch.InlineContacts)
        {
            if (!string.IsNullOrEmpty(contact.PnJid) && !string.IsNullOrEmpty(contact.LidJid))
            {
                _lidPnCache.Learn(contact.PnJid, contact.LidJid, LidPnLearningSource.HistorySync);
            }
        }

        await _backend.History.UpsertBatchAsync(batch, ct).ConfigureAwait(false);

        // Seed non-forwarded parent message secrets so later reactions/edits/polls can decrypt.
        var secretEntries = new List<(string MessageId, byte[] Secret, long? Timestamp)>();
        foreach (Conversation conv in proto.Conversations)
        {
            foreach (HistorySyncMsg hsMsg in conv.Messages)
            {
                WebMessageInfo? wmi = hsMsg.Message;
                if (wmi?.Key?.HasId != true || wmi.Message is null)
                {
                    continue;
                }

                byte[]? secret = wmi.Message.MessageContextInfo?.MessageSecret is { Length: 32 } ms
                    ? ms.ToByteArray()
                    : (wmi.Message.PollCreationMessage ?? wmi.Message.PollCreationMessageV2 ?? wmi.Message.PollCreationMessageV3 ?? wmi.Message.PollCreationMessageV5 ?? wmi.Message.PollCreationMessageV6)?.EncKey is { Length: 32 } ek
                        ? ek.ToByteArray()
                        : null;

                if (secret is not null)
                {
                    long? ts = wmi.HasMessageTimestamp ? unchecked((long)wmi.MessageTimestamp) : null;
                    secretEntries.Add((wmi.Key.Id, secret, ts));
                }
            }
        }

        if (secretEntries.Count > 0)
        {
            await _backend.MsgSecrets.PutMsgSecretsAsync(secretEntries, ct).ConfigureAwait(false);
        }

        await UpdateProgressStateAsync(effectiveSyncType, batch.ChunkOrder, batch.Progress, ct).ConfigureAwait(false);

        string? peerSessionId = notification.HasPeerDataRequestSessionId ? notification.PeerDataRequestSessionId : null;
        await _emitEvent(new HistorySyncReceivedEvent(batch, peerSessionId)).ConfigureAwait(false);
        return batch;
    }

    private async Task UpdateProgressStateAsync(
        HistorySync.Types.HistorySyncType syncType,
        uint? rawChunkOrder,
        uint? rawProgress,
        CancellationToken ct)
    {
        HistorySyncProgressState? existing = await _backend.History
            .GetHistorySyncProgressStateAsync(ct)
            .ConfigureAwait(false);

        int chunkOrder = rawChunkOrder is { } co ? unchecked((int)co) : 0;
        int totalChunks = existing?.TotalChunks ?? 0;

        if (syncType == HistorySync.Types.HistorySyncType.Recent)
        {
            if (rawProgress == 100)
            {
                totalChunks = chunkOrder > 0 ? chunkOrder : 1;
            }
            else if (chunkOrder > 0 && rawProgress is > 0 && existing?.RecentCompleted != true)
            {
                int estimatedTotal = (int)Math.Ceiling(chunkOrder / (rawProgress.Value / 100.0));
                if (estimatedTotal > totalChunks)
                {
                    totalChunks = estimatedTotal;
                }
            }
        }

        int effectiveProgress = rawProgress is { } p ? unchecked((int)p) : 0;
        if (syncType == HistorySync.Types.HistorySyncType.Full
            || (syncType == HistorySync.Types.HistorySyncType.Recent && totalChunks > 0 && chunkOrder == totalChunks))
        {
            effectiveProgress = 100;
        }

        bool initialCompleted = (existing?.InitialCompleted ?? false)
            || syncType == HistorySync.Types.HistorySyncType.InitialBootstrap;
        bool recentCompleted = (existing?.RecentCompleted ?? false)
            || (syncType == HistorySync.Types.HistorySyncType.Recent && effectiveProgress == 100);

        await _backend.History.UpsertHistorySyncProgressStateAsync(
            new HistorySyncProgressState(
                InitialCompleted: initialCompleted,
                RecentCompleted: recentCompleted,
                LastChunkOrder: Math.Max(existing?.LastChunkOrder ?? 0, chunkOrder),
                TotalChunks: totalChunks,
                LatestProgress: Math.Max(existing?.LatestProgress ?? 0, effectiveProgress),
                PausedUntilUtcMs: existing?.PausedUntilUtcMs),
            ct).ConfigureAwait(false);
    }
}
