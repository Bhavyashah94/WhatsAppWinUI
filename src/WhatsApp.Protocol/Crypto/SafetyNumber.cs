using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Google.Protobuf;
using WhatsApp.Protocol.Binary;
using Whatsapp;

namespace WhatsApp.Protocol.Crypto;

public sealed record SafetyNumberFingerprint(
    string DisplayableDigits,
    byte[] ScannableQrBytes)
{
    public bool Matches(ReadOnlySpan<byte> otherQrBytes) =>
        ScannableQrBytes.AsSpan().SequenceEqual(otherQrBytes);
}

public enum FingerprintValidationResult
{
    Success,
    MalformedCode,
    UnexpectedVersionOld,
    UnexpectedVersionNew,
    RemoteWrongChatPeer,
    RemoteWrongChat,
    LocalWrongChat,
    LocalKeysMismatch,
    RemoteKeysMismatch,
    LocalPnMismatchPeer,
    LocalPnMismatch,
    RemotePnMismatchPeer,
    RemotePnMismatch,
    RemotePnMissingPeer,
    RemotePnMissing,
    LocalUsernameMismatchPeer,
    LocalUsernameMismatch,
    LocalUsernameMissingPeer,
    LocalUsernameMissing,
    LocalUsernameUnexpected,
    RemoteUsernameMismatchPeer,
    RemoteUsernameMismatch,
    RemoteUsernameMissingPeer,
    RemoteUsernameMissing,
    RemoteUsernameUnexpected,
    LocalDisplayNameMissing,
    LocalDisplayNameMissingPeer,
    RemoteDisplayNameMissing,
    RemoteDisplayNameMissingPeer,
    RemoteHostedDeviceMismatch,
    LocalHostedDeviceMismatch
}

public sealed record CombinedFingerprintRequest(
    byte[] LocalKeysBinary,
    byte[] RemoteKeysBinary,
    byte[]? LocalPnIdentifier = null,
    byte[]? LocalLidIdentifier = null,
    byte[]? LocalUsernameIdentifier = null,
    byte[]? RemotePnIdentifier = null,
    byte[]? RemoteLidIdentifier = null,
    byte[]? RemoteUsernameIdentifier = null,
    bool IsMeHosted = false,
    bool IsRemoteHosted = false,
    bool IncludeHashedKeys = false,
    bool IncludeUnhashedKeys = true,
    int Iterations = SafetyNumber.DefaultIterations);

public sealed record IdentityVerificationRequest(
    IReadOnlyList<byte[]> LocalIdentityKeys,
    IReadOnlyList<byte[]> RemoteIdentityKeys,
    Jid? LocalPnJid = null,
    Jid? LocalLidJid = null,
    string? LocalSerializedUsername = null,
    Jid? RemotePnJid = null,
    Jid? RemoteLidJid = null,
    string? RemoteSerializedUsername = null,
    bool IsMeHosted = false,
    bool IsRemoteHosted = false,
    bool IsRemoteGuest = false,
    bool IsLocalGuest = false,
    bool ShareOwnPn = true,
    bool HashIdentityKeysForQr = true,
    bool EnableV3NumericCode = true,
    bool EnableV4NumericCode = false,
    int Iterations = SafetyNumber.DefaultIterations);

public sealed record IdentityVerificationData(
    byte[] QrCodeDisplay,
    byte[] QrCodeVerify,
    string? NumericCodeV3,
    string? NumericCodeV4);

/// <summary>
/// Signal Protocol and WhatsApp V3/V4 safety number (numeric 60-digit + CombinedFingerprint QR)
/// using 5,200 iterated SHA-512 rounds per party over Curve25519 identity key lists.
/// </summary>
public static partial class SafetyNumber
{
    public const int DefaultIterations = 5200;
    public const uint V3QrVersion0 = 0;
    public const uint V3QrVersion1 = 1;
    private const byte CurveDjbType = 0x05;

    [GeneratedRegex(@"^([17]|2[07]|3[0123469]|4[013456789]|5[12345678]|6[0123456]|8[1246]|9[0123458]|\d{3})\d*?(\d{4,6})$", RegexOptions.CultureInvariant)]
    private static partial Regex PnIdentifierRegex();

    public static SafetyNumberFingerprint Compute(
        string localStableId,
        ReadOnlySpan<byte> localIdentityPublic32,
        string remoteStableId,
        ReadOnlySpan<byte> remoteIdentityPublic32,
        int iterations = DefaultIterations)
    {
        ArgumentException.ThrowIfNullOrEmpty(localStableId);
        ArgumentException.ThrowIfNullOrEmpty(remoteStableId);
        if (localIdentityPublic32.Length != 32)
        {
            throw new ArgumentException("Local identity public key must be 32 bytes.", nameof(localIdentityPublic32));
        }
        if (remoteIdentityPublic32.Length != 32)
        {
            throw new ArgumentException("Remote identity public key must be 32 bytes.", nameof(remoteIdentityPublic32));
        }
        if (iterations <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(iterations), "Iterations must be positive.");
        }

        byte[] localPrefixed = PrefixCurve25519Key(localIdentityPublic32);
        byte[] remotePrefixed = PrefixCurve25519Key(remoteIdentityPublic32);
        byte[] localIdBytes = Encoding.UTF8.GetBytes(localStableId);
        byte[] remoteIdBytes = Encoding.UTF8.GetBytes(remoteStableId);

        byte[] localDigest = ComputePartyDigest(localIdBytes, localPrefixed, iterations);
        byte[] remoteDigest = ComputePartyDigest(remoteIdBytes, remotePrefixed, iterations);

        string localDigits = Encode30Digits(localDigest);
        string remoteDigits = Encode30Digits(remoteDigest);

        bool localFirst = string.CompareOrdinal(localDigits, remoteDigits) <= 0;
        string displayable = localFirst ? localDigits + remoteDigits : remoteDigits + localDigits;

        byte[] qr = new byte[52];
        qr[0] = 0x00;
        qr[1] = 0x00;
        Buffer.BlockCopy(localFirst ? localDigest : remoteDigest, 0, qr, 2, 25);
        Buffer.BlockCopy(localFirst ? remoteDigest : localDigest, 0, qr, 27, 25);

        return new SafetyNumberFingerprint(displayable, qr);
    }

    public static byte[] BuildPnIdentifier(Jid pnJid) =>
        BuildPnIdentifier(pnJid.User, pnJid.ToNonAd().ToString());

    public static byte[] BuildPnIdentifier(string pnUser, string fullJid)
    {
        ArgumentException.ThrowIfNullOrEmpty(pnUser);
        ArgumentException.ThrowIfNullOrEmpty(fullJid);
        Match match = PnIdentifierRegex().Match(pnUser);
        string value = match.Success ? match.Groups[1].Value + match.Groups[2].Value : fullJid;
        return Encoding.UTF8.GetBytes(value);
    }

    public static byte[] BuildLidNumericIdentifier(Jid lidJid)
    {
        ArgumentException.ThrowIfNullOrEmpty(lidJid.User);
        return Encoding.UTF8.GetBytes(lidJid.User);
    }

    public static byte[] BuildLidQrIdentifier(Jid lidJid)
    {
        ArgumentException.ThrowIfNullOrEmpty(lidJid.User);
        return Encoding.UTF8.GetBytes(lidJid.User + "@lid");
    }

    public static byte[] PrefixCurve25519Key(ReadOnlySpan<byte> key)
    {
        if (key.Length == 33 && key[0] == CurveDjbType)
        {
            return key.ToArray();
        }
        if (key.Length != 32)
        {
            throw new ArgumentException("Identity public key must be 32 raw bytes or 33 0x05-prefixed bytes.", nameof(key));
        }
        byte[] prefixed = new byte[33];
        prefixed[0] = CurveDjbType;
        key.CopyTo(prefixed.AsSpan(1));
        return prefixed;
    }

    public static byte[] SerializeIdentityKeys(IEnumerable<byte[]> identityKeys)
    {
        ArgumentNullException.ThrowIfNull(identityKeys);
        List<byte[]> sorted = [.. identityKeys];
        sorted.Sort(CompareBytesLexicographically);

        int totalLength = 0;
        foreach (byte[] key in sorted)
        {
            ArgumentNullException.ThrowIfNull(key);
            totalLength += key.Length;
        }

        byte[] result = new byte[totalLength];
        int offset = 0;
        foreach (byte[] key in sorted)
        {
            Buffer.BlockCopy(key, 0, result, offset, key.Length);
            offset += key.Length;
        }
        return result;
    }

    public static string ComputeNumericCode(
        ReadOnlySpan<byte> localIdentifier,
        ReadOnlySpan<byte> localIdentityKeyList,
        ReadOnlySpan<byte> remoteIdentifier,
        ReadOnlySpan<byte> remoteIdentityKeyList,
        int iterations = DefaultIterations)
    {
        if (iterations <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(iterations), "Iterations must be positive.");
        }

        string localDigits = Encode30Digits(ComputePartyDigest(localIdentifier, localIdentityKeyList, iterations));
        string remoteDigits = Encode30Digits(ComputePartyDigest(remoteIdentifier, remoteIdentityKeyList, iterations));
        return string.CompareOrdinal(localDigits, remoteDigits) <= 0
            ? localDigits + remoteDigits
            : remoteDigits + localDigits;
    }

    public static byte[] ComputeHashedPublicKey(ReadOnlySpan<byte> identityKeyList, int iterations = DefaultIterations)
    {
        if (iterations <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(iterations), "Iterations must be positive.");
        }

        return IterateSha512WithSuffix(identityKeyList, identityKeyList, iterations);
    }

    public static byte[] BuildCombinedFingerprintQr(CombinedFingerprintRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.LocalKeysBinary);
        ArgumentNullException.ThrowIfNull(request.RemoteKeysBinary);
        if (request.LocalPnIdentifier is null && request.LocalLidIdentifier is null)
        {
            throw new ArgumentException("Local PN or LID identifier must be provided.", nameof(request));
        }
        if (request.RemotePnIdentifier is null && request.RemoteLidIdentifier is null)
        {
            throw new ArgumentException("Remote PN or LID identifier must be provided.", nameof(request));
        }

        var local = new FingerprintData
        {
            HostedState = request.IsMeHosted
                ? FingerprintData.Types.HostedState.Hosted
                : FingerprintData.Types.HostedState.E2Ee
        };
        var remote = new FingerprintData
        {
            HostedState = request.IsRemoteHosted
                ? FingerprintData.Types.HostedState.Hosted
                : FingerprintData.Types.HostedState.E2Ee
        };

        if (request.IncludeHashedKeys)
        {
            local.HashedPublicKey = ByteString.CopyFrom(ComputeHashedPublicKey(request.LocalKeysBinary, request.Iterations));
            remote.HashedPublicKey = ByteString.CopyFrom(ComputeHashedPublicKey(request.RemoteKeysBinary, request.Iterations));
        }
        if (request.IncludeUnhashedKeys)
        {
            local.PublicKey = ByteString.CopyFrom(request.LocalKeysBinary);
            remote.PublicKey = ByteString.CopyFrom(request.RemoteKeysBinary);
        }

        if (request.RemotePnIdentifier is not null)
        {
            remote.PnIdentifier = ByteString.CopyFrom(request.RemotePnIdentifier);
        }
        if (request.LocalPnIdentifier is not null)
        {
            local.PnIdentifier = ByteString.CopyFrom(request.LocalPnIdentifier);
        }
        if (request.LocalLidIdentifier is not null && request.RemoteLidIdentifier is not null)
        {
            local.LidIdentifier = ByteString.CopyFrom(request.LocalLidIdentifier);
            remote.LidIdentifier = ByteString.CopyFrom(request.RemoteLidIdentifier);
        }
        if (request.LocalUsernameIdentifier is not null)
        {
            local.UsernameIdentifier = ByteString.CopyFrom(request.LocalUsernameIdentifier);
        }
        if (request.RemoteUsernameIdentifier is not null)
        {
            remote.UsernameIdentifier = ByteString.CopyFrom(request.RemoteUsernameIdentifier);
        }

        var combined = new CombinedFingerprint
        {
            Version = request.IncludeHashedKeys ? V3QrVersion1 : V3QrVersion0,
            LocalFingerprint = local,
            RemoteFingerprint = remote
        };
        return combined.ToByteArray();
    }

    public static IdentityVerificationData ComputeVerificationData(IdentityVerificationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        byte[] localKeysBinary = SerializeIdentityKeys(request.LocalIdentityKeys);
        byte[] remoteKeysBinary = SerializeIdentityKeys(request.RemoteIdentityKeys);

        byte[]? localPnId = request.LocalPnJid is { } lpn ? BuildPnIdentifier(lpn) : null;
        byte[]? remotePnId = request.RemotePnJid is { } rpn ? BuildPnIdentifier(rpn) : null;
        byte[]? localLidQrId = request.LocalLidJid is { } llid ? BuildLidQrIdentifier(llid) : null;
        byte[]? remoteLidQrId = request.RemoteLidJid is { } rlid ? BuildLidQrIdentifier(rlid) : null;

        byte[]? localUsernameId = request.LocalSerializedUsername is not null
            ? Encoding.UTF8.GetBytes(request.LocalSerializedUsername)
            : (request.IsLocalGuest ? localLidQrId : null);

        byte[]? remoteUsernameId = request.RemoteSerializedUsername is not null
            ? Encoding.UTF8.GetBytes(request.RemoteSerializedUsername)
            : (request.IsRemoteGuest ? remoteLidQrId : null);

        string? numericV3 = request.EnableV3NumericCode && localPnId is not null && remotePnId is not null
            ? ComputeNumericCode(localPnId, localKeysBinary, remotePnId, remoteKeysBinary, request.Iterations)
            : null;

        string? numericV4 = request.EnableV4NumericCode && request.LocalLidJid is { } v4LocalLid && request.RemoteLidJid is { } v4RemoteLid
            ? ComputeNumericCode(
                BuildLidNumericIdentifier(v4LocalLid),
                localKeysBinary,
                BuildLidNumericIdentifier(v4RemoteLid),
                remoteKeysBinary,
                request.Iterations)
            : null;

        byte[]? sharedLocalPnId = request.ShareOwnPn ? localPnId : null;
        bool useHashedForDisplay = !request.IsLocalGuest && request.HashIdentityKeysForQr;

        byte[] qrDisplay = BuildCombinedFingerprintQr(new CombinedFingerprintRequest(
            LocalKeysBinary: localKeysBinary,
            RemoteKeysBinary: remoteKeysBinary,
            LocalPnIdentifier: sharedLocalPnId,
            LocalLidIdentifier: localLidQrId,
            LocalUsernameIdentifier: localUsernameId,
            RemotePnIdentifier: remotePnId,
            RemoteLidIdentifier: remoteLidQrId,
            RemoteUsernameIdentifier: remoteUsernameId,
            IsMeHosted: request.IsMeHosted,
            IsRemoteHosted: request.IsRemoteHosted,
            IncludeHashedKeys: useHashedForDisplay,
            IncludeUnhashedKeys: !useHashedForDisplay,
            Iterations: request.Iterations));

        byte[] qrVerify = BuildCombinedFingerprintQr(new CombinedFingerprintRequest(
            LocalKeysBinary: localKeysBinary,
            RemoteKeysBinary: remoteKeysBinary,
            LocalPnIdentifier: sharedLocalPnId,
            LocalLidIdentifier: localLidQrId,
            LocalUsernameIdentifier: localUsernameId,
            RemotePnIdentifier: remotePnId,
            RemoteLidIdentifier: remoteLidQrId,
            RemoteUsernameIdentifier: remoteUsernameId,
            IsMeHosted: request.IsMeHosted,
            IsRemoteHosted: request.IsRemoteHosted,
            IncludeHashedKeys: true,
            IncludeUnhashedKeys: true,
            Iterations: request.Iterations));

        return new IdentityVerificationData(qrDisplay, qrVerify, numericV3, numericV4);
    }

    public static FingerprintValidationResult ValidateFingerprint(
        ReadOnlySpan<byte> scannedQrBytes,
        ReadOnlySpan<byte> expectedVerifyQrBytes,
        bool isUsernameValidation = false)
    {
        CombinedFingerprint scanned;
        try
        {
            scanned = CombinedFingerprint.Parser.ParseFrom(scannedQrBytes);
        }
        catch (InvalidProtocolBufferException)
        {
            return FingerprintValidationResult.MalformedCode;
        }

        CombinedFingerprint expected = CombinedFingerprint.Parser.ParseFrom(expectedVerifyQrBytes);
        if (!scanned.HasVersion)
        {
            return FingerprintValidationResult.MalformedCode;
        }
        if (scanned.Version < V3QrVersion0)
        {
            return FingerprintValidationResult.UnexpectedVersionOld;
        }
        if (scanned.Version > V3QrVersion1)
        {
            return FingerprintValidationResult.UnexpectedVersionNew;
        }

        FingerprintData expectedLocal = expected.LocalFingerprint
            ?? throw new ArgumentException("Expected fingerprint is missing localFingerprint.", nameof(expectedVerifyQrBytes));
        FingerprintData expectedRemote = expected.RemoteFingerprint
            ?? throw new ArgumentException("Expected fingerprint is missing remoteFingerprint.", nameof(expectedVerifyQrBytes));

        FingerprintData? scannedLocal = scanned.LocalFingerprint;
        FingerprintData? scannedRemote = scanned.RemoteFingerprint;
        if (scannedLocal is null || scannedRemote is null)
        {
            return FingerprintValidationResult.MalformedCode;
        }

        return isUsernameValidation
            ? ValidateUsernameFingerprint(scanned.Version, scannedLocal, scannedRemote, expectedLocal, expectedRemote)
            : ValidateStandardFingerprint(scanned.Version, scannedLocal, scannedRemote, expectedLocal, expectedRemote);
    }

    private static FingerprintValidationResult ValidateStandardFingerprint(
        uint version,
        FingerprintData scannedLocal,
        FingerprintData scannedRemote,
        FingerprintData expectedLocal,
        FingerprintData expectedRemote)
    {
        bool sameOrientation;
        FingerprintData matchedLocal;
        FingerprintData matchedRemote;

        bool localMatchesPn = HasBytesEqual(scannedLocal.HasPnIdentifier, scannedLocal.PnIdentifier, expectedLocal.HasPnIdentifier, expectedLocal.PnIdentifier);
        bool localMatchesLid = HasBytesEqual(scannedLocal.HasLidIdentifier, scannedLocal.LidIdentifier, expectedLocal.HasLidIdentifier, expectedLocal.LidIdentifier);
        bool remoteMatchesLocalPn = HasBytesEqual(scannedRemote.HasPnIdentifier, scannedRemote.PnIdentifier, expectedLocal.HasPnIdentifier, expectedLocal.PnIdentifier);
        bool remoteMatchesLocalLid = HasBytesEqual(scannedRemote.HasLidIdentifier, scannedRemote.LidIdentifier, expectedLocal.HasLidIdentifier, expectedLocal.LidIdentifier);

        if (localMatchesPn || localMatchesLid)
        {
            sameOrientation = true;
            matchedLocal = scannedLocal;
            bool rPn = HasBytesEqual(scannedRemote.HasPnIdentifier, scannedRemote.PnIdentifier, expectedRemote.HasPnIdentifier, expectedRemote.PnIdentifier);
            bool rLid = HasBytesEqual(scannedRemote.HasLidIdentifier, scannedRemote.LidIdentifier, expectedRemote.HasLidIdentifier, expectedRemote.LidIdentifier);
            if (!rPn && !rLid)
            {
                return FingerprintValidationResult.RemoteWrongChatPeer;
            }
            matchedRemote = scannedRemote;
        }
        else if (remoteMatchesLocalPn || remoteMatchesLocalLid)
        {
            sameOrientation = false;
            matchedLocal = scannedRemote;
            bool rPn = HasBytesEqual(scannedLocal.HasPnIdentifier, scannedLocal.PnIdentifier, expectedRemote.HasPnIdentifier, expectedRemote.PnIdentifier);
            bool rLid = HasBytesEqual(scannedLocal.HasLidIdentifier, scannedLocal.LidIdentifier, expectedRemote.HasLidIdentifier, expectedRemote.LidIdentifier);
            if (!rPn && !rLid)
            {
                return FingerprintValidationResult.RemoteWrongChat;
            }
            matchedRemote = scannedLocal;
        }
        else
        {
            return FingerprintValidationResult.LocalWrongChat;
        }

        FingerprintValidationResult? keyError = ValidateKeys(version, matchedLocal, matchedRemote, expectedLocal, expectedRemote);
        if (keyError is not null)
        {
            return keyError.Value;
        }

        bool localPnEqual = HasBytesEqual(matchedLocal.HasPnIdentifier, matchedLocal.PnIdentifier, expectedLocal.HasPnIdentifier, expectedLocal.PnIdentifier);
        if (matchedLocal.HasPnIdentifier && !localPnEqual)
        {
            return sameOrientation ? FingerprintValidationResult.LocalPnMismatchPeer : FingerprintValidationResult.LocalPnMismatch;
        }

        if (expectedRemote.HasPnIdentifier)
        {
            if (matchedRemote.HasPnIdentifier)
            {
                if (!matchedRemote.PnIdentifier.Span.SequenceEqual(expectedRemote.PnIdentifier.Span))
                {
                    return sameOrientation ? FingerprintValidationResult.RemotePnMismatchPeer : FingerprintValidationResult.RemotePnMismatch;
                }
            }
            else
            {
                return sameOrientation ? FingerprintValidationResult.RemotePnMissingPeer : FingerprintValidationResult.RemotePnMissing;
            }
        }
        else if (matchedRemote.HasPnIdentifier)
        {
            return FingerprintValidationResult.RemotePnMissing;
        }

        FingerprintValidationResult? usernameError = ValidateUsernames(sameOrientation, caseInsensitive: false, matchedLocal, matchedRemote, expectedLocal, expectedRemote);
        if (usernameError is not null)
        {
            return usernameError.Value;
        }

        return ValidateHostedState(matchedLocal, matchedRemote, expectedLocal, expectedRemote);
    }

    private static FingerprintValidationResult ValidateUsernameFingerprint(
        uint version,
        FingerprintData scannedLocal,
        FingerprintData scannedRemote,
        FingerprintData expectedLocal,
        FingerprintData expectedRemote)
    {
        if (!scannedLocal.HasLidIdentifier || !scannedRemote.HasLidIdentifier)
        {
            return FingerprintValidationResult.MalformedCode;
        }

        bool sameOrientation;
        FingerprintData matchedLocal;
        FingerprintData matchedRemote;

        if (HasBytesEqual(true, scannedLocal.LidIdentifier, expectedLocal.HasLidIdentifier, expectedLocal.LidIdentifier))
        {
            sameOrientation = true;
            matchedLocal = scannedLocal;
            if (!HasBytesEqual(true, scannedRemote.LidIdentifier, expectedRemote.HasLidIdentifier, expectedRemote.LidIdentifier))
            {
                return FingerprintValidationResult.RemoteWrongChatPeer;
            }
            matchedRemote = scannedRemote;
        }
        else if (HasBytesEqual(true, scannedRemote.LidIdentifier, expectedLocal.HasLidIdentifier, expectedLocal.LidIdentifier))
        {
            sameOrientation = false;
            matchedLocal = scannedRemote;
            if (!HasBytesEqual(true, scannedLocal.LidIdentifier, expectedRemote.HasLidIdentifier, expectedRemote.LidIdentifier))
            {
                return FingerprintValidationResult.RemoteWrongChat;
            }
            matchedRemote = scannedLocal;
        }
        else
        {
            return FingerprintValidationResult.LocalWrongChat;
        }

        FingerprintValidationResult? keyError = ValidateKeys(version, matchedLocal, matchedRemote, expectedLocal, expectedRemote);
        if (keyError is not null)
        {
            return keyError.Value;
        }

        bool expLocalHasDisplay = expectedLocal.HasUsernameIdentifier || expectedLocal.HasPnIdentifier;
        bool matchedLocalHasDisplay = matchedLocal.HasUsernameIdentifier || matchedLocal.HasPnIdentifier;
        if (!expLocalHasDisplay || !matchedLocalHasDisplay)
        {
            return sameOrientation ? FingerprintValidationResult.LocalDisplayNameMissingPeer : FingerprintValidationResult.LocalDisplayNameMissing;
        }

        bool expRemoteHasDisplay = expectedRemote.HasUsernameIdentifier || expectedRemote.HasPnIdentifier;
        bool matchedRemoteHasDisplay = matchedRemote.HasUsernameIdentifier || matchedRemote.HasPnIdentifier;
        if (!expRemoteHasDisplay || !matchedRemoteHasDisplay)
        {
            return sameOrientation ? FingerprintValidationResult.RemoteDisplayNameMissingPeer : FingerprintValidationResult.RemoteDisplayNameMissing;
        }

        FingerprintValidationResult? usernameError = ValidateUsernames(sameOrientation, caseInsensitive: true, matchedLocal, matchedRemote, expectedLocal, expectedRemote);
        if (usernameError is not null)
        {
            return usernameError.Value;
        }

        if (matchedLocal.HasPnIdentifier && expectedLocal.HasPnIdentifier &&
            !matchedLocal.PnIdentifier.Span.SequenceEqual(expectedLocal.PnIdentifier.Span))
        {
            return sameOrientation ? FingerprintValidationResult.LocalPnMismatchPeer : FingerprintValidationResult.LocalPnMismatch;
        }

        if (matchedRemote.HasPnIdentifier && expectedRemote.HasPnIdentifier &&
            !matchedRemote.PnIdentifier.Span.SequenceEqual(expectedRemote.PnIdentifier.Span))
        {
            return sameOrientation ? FingerprintValidationResult.RemotePnMismatchPeer : FingerprintValidationResult.RemotePnMismatch;
        }

        return ValidateHostedState(matchedLocal, matchedRemote, expectedLocal, expectedRemote);
    }

    private static FingerprintValidationResult? ValidateKeys(
        uint version,
        FingerprintData matchedLocal,
        FingerprintData matchedRemote,
        FingerprintData expectedLocal,
        FingerprintData expectedRemote)
    {
        if (version == V3QrVersion0)
        {
            if (!HasBytesEqual(matchedLocal.HasPublicKey, matchedLocal.PublicKey, expectedLocal.HasPublicKey, expectedLocal.PublicKey))
            {
                return FingerprintValidationResult.LocalKeysMismatch;
            }
            if (!HasBytesEqual(matchedRemote.HasPublicKey, matchedRemote.PublicKey, expectedRemote.HasPublicKey, expectedRemote.PublicKey))
            {
                return FingerprintValidationResult.RemoteKeysMismatch;
            }
        }
        else
        {
            if (!HasBytesEqual(matchedLocal.HasHashedPublicKey, matchedLocal.HashedPublicKey, expectedLocal.HasHashedPublicKey, expectedLocal.HashedPublicKey))
            {
                return FingerprintValidationResult.LocalKeysMismatch;
            }
            if (!HasBytesEqual(matchedRemote.HasHashedPublicKey, matchedRemote.HashedPublicKey, expectedRemote.HasHashedPublicKey, expectedRemote.HashedPublicKey))
            {
                return FingerprintValidationResult.RemoteKeysMismatch;
            }
        }
        return null;
    }

    private static FingerprintValidationResult? ValidateUsernames(
        bool sameOrientation,
        bool caseInsensitive,
        FingerprintData matchedLocal,
        FingerprintData matchedRemote,
        FingerprintData expectedLocal,
        FingerprintData expectedRemote)
    {
        if (expectedLocal.HasUsernameIdentifier)
        {
            if (matchedLocal.HasUsernameIdentifier)
            {
                bool eq = caseInsensitive
                    ? BytesEqualCaseInsensitive(matchedLocal.UsernameIdentifier.Span, expectedLocal.UsernameIdentifier.Span)
                    : matchedLocal.UsernameIdentifier.Span.SequenceEqual(expectedLocal.UsernameIdentifier.Span);
                if (!eq)
                {
                    return sameOrientation ? FingerprintValidationResult.LocalUsernameMismatchPeer : FingerprintValidationResult.LocalUsernameMismatch;
                }
            }
            else
            {
                return sameOrientation ? FingerprintValidationResult.LocalUsernameMissingPeer : FingerprintValidationResult.LocalUsernameMissing;
            }
        }
        else if (matchedLocal.HasUsernameIdentifier)
        {
            return FingerprintValidationResult.LocalUsernameUnexpected;
        }

        if (expectedRemote.HasUsernameIdentifier)
        {
            if (matchedRemote.HasUsernameIdentifier)
            {
                bool eq = caseInsensitive
                    ? BytesEqualCaseInsensitive(matchedRemote.UsernameIdentifier.Span, expectedRemote.UsernameIdentifier.Span)
                    : matchedRemote.UsernameIdentifier.Span.SequenceEqual(expectedRemote.UsernameIdentifier.Span);
                if (!eq)
                {
                    return sameOrientation ? FingerprintValidationResult.RemoteUsernameMismatchPeer : FingerprintValidationResult.RemoteUsernameMismatch;
                }
            }
            else
            {
                return sameOrientation ? FingerprintValidationResult.RemoteUsernameMissingPeer : FingerprintValidationResult.RemoteUsernameMissing;
            }
        }
        else if (matchedRemote.HasUsernameIdentifier)
        {
            return FingerprintValidationResult.RemoteUsernameUnexpected;
        }

        return null;
    }

    private static FingerprintValidationResult ValidateHostedState(
        FingerprintData matchedLocal,
        FingerprintData matchedRemote,
        FingerprintData expectedLocal,
        FingerprintData expectedRemote)
    {
        if (expectedLocal.HostedState != matchedLocal.HostedState)
        {
            return FingerprintValidationResult.LocalHostedDeviceMismatch;
        }
        if (expectedRemote.HostedState != matchedRemote.HostedState)
        {
            return FingerprintValidationResult.RemoteHostedDeviceMismatch;
        }
        return FingerprintValidationResult.Success;
    }

    private static bool HasBytesEqual(bool hasA, ByteString a, bool hasB, ByteString b) =>
        hasA && hasB && a.Span.SequenceEqual(b.Span);

    private static bool BytesEqualCaseInsensitive(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) =>
        string.Equals(Encoding.UTF8.GetString(a), Encoding.UTF8.GetString(b), StringComparison.OrdinalIgnoreCase);

    private static int CompareBytesLexicographically(byte[] a, byte[] b)
    {
        int len = Math.Min(a.Length, b.Length);
        for (int i = 0; i < len; i++)
        {
            if (a[i] != b[i])
            {
                return a[i] - b[i];
            }
        }
        return a.Length - b.Length;
    }

    private static byte[] ComputePartyDigest(ReadOnlySpan<byte> identifier, ReadOnlySpan<byte> keyList, int iterations)
    {
        byte[] initial = new byte[2 + keyList.Length + identifier.Length];
        initial[0] = 0x00;
        initial[1] = 0x00;
        keyList.CopyTo(initial.AsSpan(2));
        identifier.CopyTo(initial.AsSpan(2 + keyList.Length));

        return IterateSha512WithSuffix(initial, keyList, iterations);
    }

    private static byte[] IterateSha512WithSuffix(ReadOnlySpan<byte> initial, ReadOnlySpan<byte> suffix, int iterations)
    {
        byte[] input = new byte[Math.Max(initial.Length, 64) + suffix.Length];
        initial.CopyTo(input);
        suffix.CopyTo(input.AsSpan(initial.Length));
        int currentLen = initial.Length + suffix.Length;

        Span<byte> hash = stackalloc byte[64];
        for (int i = 0; i < iterations; i++)
        {
            SHA512.HashData(input.AsSpan(0, currentLen), hash);
            if (i + 1 < iterations)
            {
                hash.CopyTo(input);
                if (currentLen != 64 + suffix.Length)
                {
                    suffix.CopyTo(input.AsSpan(64));
                    currentLen = 64 + suffix.Length;
                }
            }
        }

        return hash.ToArray();
    }

    private static string Encode30Digits(ReadOnlySpan<byte> hash)
    {
        var sb = new StringBuilder(30);
        for (int offset = 0; offset <= 25; offset += 5)
        {
            ulong chunk = ((ulong)hash[offset] << 32)
                | ((ulong)hash[offset + 1] << 24)
                | ((ulong)hash[offset + 2] << 16)
                | ((ulong)hash[offset + 3] << 8)
                | hash[offset + 4];
            sb.Append((chunk % 100000UL).ToString("D5", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }
}