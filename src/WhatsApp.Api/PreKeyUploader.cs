using System.Security.Cryptography;
using WhatsApp.Protocol.Abstractions;
using WhatsApp.Protocol.Binary;
using WhatsApp.Protocol.Binary.Stanzas;
using WhatsApp.Protocol.Signal;

namespace WhatsApp.Api;

public sealed record PreKeyUploadResult(
    bool Uploaded,
    int ServerCount,
    int UploadedCount,
    uint NextPreKeyId);

public sealed record PreKeyDigestResult(
    bool Valid,
    bool Reuploaded,
    int? ErrorCode = null,
    string? FailureReason = null);

/// <summary>
/// Checks server-side pre-key inventory, validates key bundle digests (<c>WAWebDigestKeyJob</c>),
/// and replenishes batches cleanly matching <c>WAWebUploadPreKeysJob</c> (<c>UPLOAD_KEYS_COUNT = 812</c>)
/// and <c>whatsapp-rust/src/prekeys.rs</c>.
/// </summary>
public static class PreKeyUploader
{
    public const int DefaultWantedCount = PreKeyManager.DefaultUploadCountTarget;
    public const int MinPreKeyCount = PreKeyManager.DefaultLowPreKeyThreshold;
    public const uint MaxPreKeyId = PreKeyManager.PreKeyNonInclusiveUpperBorder; // 2^24 - 1 (non-inclusive)

    public static async Task<PreKeyUploadResult> EnsureUploadedAsync(
        IqClient iqClient,
        IWhatsAppBackend backend,
        DeviceCredentials credentials,
        bool force = false,
        int wantedCount = DefaultWantedCount,
        TimeSpan? iqTimeout = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(iqClient);
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(credentials);

        int clampedWanted = Math.Clamp(wantedCount, MinPreKeyCount, DefaultWantedCount);
        int serverCount = 0;

        if (!force)
        {
            string countIqId = iqClient.NextRequestId();
            Node countResp = await iqClient.SendIqAsync(
                PreKeyIq.BuildPreKeyCount(countIqId),
                iqTimeout ?? IqClient.DefaultTimeout,
                ct).ConfigureAwait(false);

            serverCount = PreKeyIq.ParsePreKeyCount(countResp);
            if (!PreKeyManager.NeedsReplenishment(serverCount, MinPreKeyCount))
            {
                return new PreKeyUploadResult(
                    Uploaded: false,
                    ServerCount: serverCount,
                    UploadedCount: 0,
                    NextPreKeyId: credentials.NextPreKeyId);
            }
        }

        uint startId = credentials.NextPreKeyId < 1 || credentials.NextPreKeyId >= MaxPreKeyId
            ? 1U
            : credentials.NextPreKeyId;

        IReadOnlyList<GeneratedPreKey> generated = PreKeyManager.GeneratePreKeys(startId, clampedWanted);
        uint lastId = generated[^1].Id;
        uint cursor = lastId + 1U >= MaxPreKeyId ? 1U : lastId + 1U;

        // Persist pre-keys and monotonic NextPreKeyId BEFORE transmitting on the wire,
        // so peers immediately receive decryptable keys even on abrupt disconnect.
        var toStore = generated
            .Select(pk => (pk.Id, pk.RecordBytes))
            .ToArray();
        await backend.Signal.SavePreKeysAsync(toStore, ct).ConfigureAwait(false);

        credentials.NextPreKeyId = cursor;
        await backend.Device.SaveAsync(credentials, ct).ConfigureAwait(false);

        string uploadIqId = iqClient.NextRequestId();
        Node uploadIq = PreKeyIq.BuildUploadPreKeys(
            uploadIqId,
            credentials.RegistrationId,
            credentials.IdentityKey.PublicKey,
            credentials.SignedPreKeyId,
            credentials.SignedPreKey.PublicKey,
            credentials.SignedPreKeySignature,
            PreKeyManager.ToUploadItems(generated));

        await iqClient.SendIqAsync(
            uploadIq,
            iqTimeout ?? IqClient.DefaultTimeout,
            ct).ConfigureAwait(false);

        return new PreKeyUploadResult(
            Uploaded: true,
            ServerCount: serverCount,
            UploadedCount: generated.Count,
            NextPreKeyId: cursor);
    }

    /// <summary>
    /// Queries the server's pre-key bundle digest (<c>&lt;digest/&gt;</c>), validates registration ID,
    /// signed pre-key, and SHA-1 bundle hash against local Signal storage, and re-uploads pre-keys
    /// on HTTP/IQ <c>404</c> matching <c>WAWebDigestKeyJob</c>.
    /// </summary>
    public static async Task<PreKeyDigestResult> DigestKeyAsync(
        IqClient iqClient,
        IWhatsAppBackend backend,
        DeviceCredentials credentials,
        int wantedCount = DefaultWantedCount,
        TimeSpan? iqTimeout = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(iqClient);
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(credentials);

        string digestIqId = iqClient.NextRequestId();
        Node response;
        try
        {
            response = await iqClient.SendIqAsync(
                PreKeyIq.BuildDigestKeyBundle(digestIqId),
                iqTimeout ?? IqClient.DefaultTimeout,
                ct).ConfigureAwait(false);
        }
        catch (IqException ex) when (ex.ErrorCode == 404)
        {
            await EnsureUploadedAsync(
                iqClient,
                backend,
                credentials,
                force: true,
                wantedCount: wantedCount,
                iqTimeout: iqTimeout,
                ct: ct).ConfigureAwait(false);

            return new PreKeyDigestResult(
                Valid: false,
                Reuploaded: true,
                ErrorCode: 404,
                FailureReason: "digestKey: no record found for current user; re-uploaded pre-keys.");
        }
        catch (IqException ex)
        {
            return new PreKeyDigestResult(
                Valid: false,
                Reuploaded: false,
                ErrorCode: ex.ErrorCode,
                FailureReason: ex.Message);
        }

        DigestKeyBundle bundle;
        try
        {
            bundle = PreKeyIq.ParseDigestKeyBundle(response);
        }
        catch (InvalidDataException ex)
        {
            return new PreKeyDigestResult(
                Valid: false,
                Reuploaded: false,
                FailureReason: ex.Message);
        }

        if (bundle.RegistrationId != credentials.RegistrationId)
        {
            return new PreKeyDigestResult(
                Valid: false,
                Reuploaded: false,
                FailureReason: $"validateLocalKeyBundle: registration id mismatch (remote={bundle.RegistrationId}, local={credentials.RegistrationId}).");
        }

        var preKeyPubs = new List<byte[]>(bundle.PreKeyIds.Count);
        foreach (uint preKeyId in bundle.PreKeyIds)
        {
            byte[]? recordBytes = await backend.Signal.GetPreKeyAsync(preKeyId, ct).ConfigureAwait(false);
            byte[]? pubKey = recordBytes is not null ? PreKeyManager.TryExtractPreKeyPublicKey(recordBytes) : null;
            if (pubKey is null)
            {
                return new PreKeyDigestResult(
                    Valid: false,
                    Reuploaded: false,
                    FailureReason: $"validateLocalKeyBundle: missing prekey record for id {preKeyId}.");
            }
            preKeyPubs.Add(pubKey);
        }

        byte[] localHash = PreKeyManager.ComputeKeyBundleDigest(
            credentials.IdentityKey.PublicKey,
            credentials.SignedPreKey.PublicKey,
            credentials.SignedPreKeySignature,
            preKeyPubs);

        if (!CryptographicOperations.FixedTimeEquals(localHash, bundle.Hash))
        {
            return new PreKeyDigestResult(
                Valid: false,
                Reuploaded: false,
                FailureReason: $"validateLocalKeyBundle: hash mismatch (remote={Convert.ToBase64String(bundle.Hash)}, local={Convert.ToBase64String(localHash)}).");
        }

        return new PreKeyDigestResult(Valid: true, Reuploaded: false);
    }
}
