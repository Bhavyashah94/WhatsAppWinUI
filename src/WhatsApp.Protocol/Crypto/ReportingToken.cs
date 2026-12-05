using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Whatsapp;

namespace WhatsApp.Protocol.Crypto;

public sealed record ReportingTokenResult(
    byte[] MessageSecret32,
    byte[] ReportingToken16,
    int Version);

/// <summary>
/// Privacy-preserving reporting token derivation &amp; whitelisted protobuf field extractor.
/// Matches live <c>WAWebReportingTokenUtils</c> and <c>wacore/src/reporting_token.rs</c>.
/// </summary>
public static class ReportingTokenGenerator
{
    public const int MessageSecretSize = 32;
    public const int ReportingTokenSize = 16;
    public const int ReportingTokenKeySize = 32;
    public const int DefaultReportingTokenVersion = 2;
    public const int ReportingTokenVersionV3 = 3;
    private const string UseCaseReportToken = "Report Token";

    private sealed record ReportingField(
        uint FieldNumber,
        ReportingField[]? Subfields = null,
        bool IsMessage = false,
        int MinVersion = 1,
        int MaxVersion = int.MaxValue);

    private static readonly ReportingField[] ContextInfoSubfields =
    [
        new(21), // forwardingScore
        new(22), // isForwarded
    ];

    private static readonly ReportingField[] ImageSubfields =
    [
        new(2), new(3), new(8), new(11), new(17, ContextInfoSubfields), new(25),
    ];

    private static readonly ReportingField[] ContactSubfields =
    [
        new(1, MinVersion: 2), new(16, MinVersion: 2), new(17, ContextInfoSubfields, MinVersion: 2),
    ];

    private static readonly ReportingField[] LocationSubfields =
    [
        new(3, MinVersion: 2), new(4, MinVersion: 2), new(5, MinVersion: 2), new(16, MinVersion: 2), new(17, ContextInfoSubfields, MinVersion: 2),
    ];

    private static readonly ReportingField[] ExtendedTextSubfields =
    [
        new(1), new(17, ContextInfoSubfields), new(30),
    ];

    private static readonly ReportingField[] DocumentSubfields =
    [
        new(2), new(7), new(10), new(17, ContextInfoSubfields), new(20),
    ];

    private static readonly ReportingField[] AudioSubfields =
    [
        new(2), new(7), new(9), new(17, ContextInfoSubfields), new(21),
    ];

    private static readonly ReportingField[] VideoSubfields =
    [
        new(2), new(6), new(7), new(13), new(17, ContextInfoSubfields), new(20),
    ];

    private static readonly ReportingField[] ProtocolSubfields =
    [
        new(1, MinVersion: 2), new(2, MinVersion: 2), new(14, IsMessage: true, MinVersion: 2), new(15, MinVersion: 2),
    ];

    private static readonly ReportingField[] LiveLocationSubfields =
    [
        new(6, MinVersion: 2), new(16, MinVersion: 2), new(17, ContextInfoSubfields, MinVersion: 2),
    ];

    private static readonly ReportingField[] StickerSubfields =
    [
        new(4), new(5), new(8), new(13), new(17, ContextInfoSubfields), new(26, AudioSubfields, MinVersion: 2),
    ];

    private static readonly ReportingField[] GroupInviteSubfields =
    [
        new(1, MinVersion: 2), new(2, MinVersion: 2), new(4, MinVersion: 2), new(5, MinVersion: 2), new(6, MinVersion: 2), new(7, ContextInfoSubfields, MinVersion: 2),
    ];

    private static readonly ReportingField[] FutureProofSubfields = [new(1, IsMessage: true)];

    private static readonly ReportingField[] PollOptionSubfields =
    [
        new(1, MinVersion: 2), new(2, MinVersion: 2),
    ];

    private static readonly ReportingField[] PollCreationSubfields =
    [
        new(2, MinVersion: 2),
        new(3, PollOptionSubfields, MinVersion: 2),
        new(5, ContextInfoSubfields, MinVersion: 2),
        new(8, PollOptionSubfields, MinVersion: 2),
    ];

    private static readonly ReportingField[] EventLocationSubfields = [new(1, MinVersion: 2)];

    private static readonly ReportingField[] EventSubfields =
    [
        new(1, ContextInfoSubfields, MinVersion: 2),
        new(2, MinVersion: 2),
        new(3, EventLocationSubfields, MinVersion: 2),
        new(4, MinVersion: 2),
        new(7, MinVersion: 2),
    ];

    private static readonly ReportingField[] PollResultSnapshotSubfields =
    [
        new(1, MinVersion: 2),
        new(2, [new(1, MinVersion: 2)], MinVersion: 2),
        new(3, ContextInfoSubfields, MinVersion: 2),
    ];

    private static readonly ReportingField[] PollAddOptionSubfields =
    [
        new(2, PollOptionSubfields, MinVersion: 2),
    ];

    private static readonly ReportingField[] MusicSubfields =
    [
        new(5, ContextInfoSubfields),
    ];

    // Canonical WAWebReportingTokenConfig (REPORTING_TOKEN_CONFIG_BASE64).
    private static readonly ReportingField[] TopLevelFields =
    [
        new(1),                                                             // conversation
        new(3, ImageSubfields),                                             // imageMessage
        new(4, ContactSubfields, MinVersion: 2),                            // contactMessage
        new(5, LocationSubfields, MinVersion: 2),                           // locationMessage
        new(6, ExtendedTextSubfields),                                      // extendedTextMessage
        new(7, DocumentSubfields),                                          // documentMessage
        new(8, AudioSubfields),                                             // audioMessage
        new(9, VideoSubfields),                                             // videoMessage
        new(12, ProtocolSubfields, MinVersion: 2),                          // protocolMessage
        new(18, LiveLocationSubfields, MinVersion: 2),                      // liveLocationMessage
        new(26, StickerSubfields),                                          // stickerMessage
        new(28, GroupInviteSubfields, MinVersion: 2),                       // groupInviteMessage
        new(37, FutureProofSubfields),                                      // viewOnceMessage
        new(49, PollCreationSubfields, MinVersion: 2),                      // pollCreationMessage
        new(53, FutureProofSubfields),                                      // documentWithCaptionMessage
        new(55, FutureProofSubfields, MinVersion: 2),                       // viewOnceMessageV2
        new(58, FutureProofSubfields, MinVersion: 2),                       // editedMessage
        new(59, FutureProofSubfields, MinVersion: 2),                       // viewOnceMessageV2Extension
        new(60, PollCreationSubfields, MinVersion: 2),                      // pollCreationMessageV2
        new(64, PollCreationSubfields, MinVersion: 2),                      // pollCreationMessageV3
        new(66, VideoSubfields, MinVersion: 2),                             // ptvMessage
        new(74, FutureProofSubfields, MinVersion: 2),                       // lottieStickerMessage
        new(75, EventSubfields, MinVersion: 2),                             // eventMessage
        new(87, FutureProofSubfields, MinVersion: 2),                       // statusMentionMessage
        new(88, PollResultSnapshotSubfields, MinVersion: 2),                // pollResultSnapshotMessage
        new(92, FutureProofSubfields, MinVersion: 2),                       // groupStatusMentionMessage
        new(93, FutureProofSubfields, MinVersion: 2),                       // pollCreationMessageV4
        new(103, FutureProofSubfields, MinVersion: 2),                      // groupStatusMessageV2
        new(111, PollCreationSubfields, MinVersion: 2),                     // pollCreationMessageV5
        new(115, PollResultSnapshotSubfields, MinVersion: 2),               // pollResultSnapshotMessageV3
        new(119, PollCreationSubfields, MinVersion: 2),                     // pollCreationMessageV6
        new(121, PollAddOptionSubfields, MinVersion: 2),                    // pollAddOptionMessage
        new(122, MinVersion: 2),                                            // eventInviteMessage
        new(129, MusicSubfields),                                           // musicMessage
        new(134, FutureProofSubfields, MinVersion: 2),                      // audioStickerMessage
    ];

    private static readonly HashSet<uint> V3ExcludedMessageContextSubfields =
    [
        1, 2, 3, 4, 5, 6, 7, 8, 9, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22,
    ];

    public static bool ShouldIncludeReportingToken(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.ReactionMessage is not null
            || message.EncReactionMessage is not null
            || message.PollUpdateMessage is not null
            || message.KeepInChatMessage is not null
            || message.PinInChatMessage is not null
            || message.EncEventResponseMessage is not null
            || message.CommentMessage is not null
            || message.EncCommentMessage is not null)
        {
            return false;
        }

        if (message.ProtocolMessage is { HasType: true } proto
            && proto.Type is Message.Types.ProtocolMessage.Types.Type.Revoke
                or Message.Types.ProtocolMessage.Types.Type.GroupMemberLabelChange
                or Message.Types.ProtocolMessage.Types.Type.MessageUnschedule)
        {
            return false;
        }

        return true;
    }

    public static byte[] DeriveReportingTokenKey(
        ReadOnlySpan<byte> messageSecret32,
        string stanzaId,
        string senderJid,
        string remoteJid)
    {
        if (messageSecret32.Length != MessageSecretSize)
        {
            throw new ArgumentException($"Message secret must be {MessageSecretSize} bytes.", nameof(messageSecret32));
        }
        ArgumentException.ThrowIfNullOrEmpty(stanzaId);
        ArgumentNullException.ThrowIfNull(senderJid);
        ArgumentNullException.ThrowIfNull(remoteJid);

        byte[] info = Encoding.UTF8.GetBytes(string.Concat(stanzaId, senderJid, remoteJid, UseCaseReportToken));
        byte[] key = new byte[ReportingTokenKeySize];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, messageSecret32, key, salt: default, info: info);
        return key;
    }

    public static ReportingTokenResult? Generate(
        Message message,
        string stanzaId,
        string senderJid,
        string remoteJid,
        byte[]? existingSecret32 = null,
        int version = DefaultReportingTokenVersion)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (version <= 0 || !ShouldIncludeReportingToken(message))
        {
            return null;
        }

        byte[] encoded = message.ToByteArray();
        byte[]? content = CalculateReportingTokenContent(encoded, version);
        if (content is not { Length: > 0 })
        {
            return null;
        }

        byte[] secret = existingSecret32 is { Length: MessageSecretSize }
            ? existingSecret32.ToArray()
            : RandomNumberGenerator.GetBytes(MessageSecretSize);

        byte[] rtKey = DeriveReportingTokenKey(secret, stanzaId, senderJid, remoteJid);
        byte[] mac = HMACSHA256.HashData(rtKey, content);
        return new ReportingTokenResult(secret, mac[..ReportingTokenSize], version);
    }

    public static byte[]? CalculateReportingTokenContent(ReadOnlySpan<byte> encodedMessage, int version)
    {
        if (version <= 0)
        {
            return null;
        }

        return version >= ReportingTokenVersionV3
            ? ExtractExclusionContent(encodedMessage)
            : ExtractWhitelistedContent(encodedMessage, TopLevelFields, version);
    }

    public static Message AttachMessageContext(Message original, byte[] messageSecret32, int version = DefaultReportingTokenVersion)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(messageSecret32);
        Message clone = original.Clone();
        clone.MessageContextInfo ??= new MessageContextInfo();
        clone.MessageContextInfo.MessageSecret = ByteString.CopyFrom(messageSecret32);
        clone.MessageContextInfo.ReportingTokenVersion = version;
        return clone;
    }

    private static bool TryReadRawField(
        ReadOnlySpan<byte> data,
        ref int pos,
        out ulong tag,
        out uint fieldNumber,
        out uint wireType,
        out int fieldStart,
        out int valStart,
        out int valEnd)
    {
        tag = 0;
        fieldNumber = 0;
        wireType = 0;
        fieldStart = pos;
        valStart = 0;
        valEnd = 0;

        if (!TryDecodeVarint(data[pos..], out tag, out int tagLen) || tag > uint.MaxValue)
        {
            return false;
        }

        pos += tagLen;
        fieldNumber = (uint)(tag >> 3);
        wireType = (uint)(tag & 0x7);

        switch (wireType)
        {
            case 0: // Varint
                if (!TryDecodeVarint(data[pos..], out _, out int vLen)) return false;
                valStart = pos;
                pos += vLen;
                valEnd = pos;
                return true;
            case 1: // Fixed64
                if (pos + 8 > data.Length) return false;
                valStart = pos;
                pos += 8;
                valEnd = pos;
                return true;
            case 5: // Fixed32
                if (pos + 4 > data.Length) return false;
                valStart = pos;
                pos += 4;
                valEnd = pos;
                return true;
            case 2: // Length-delimited
                if (!TryDecodeVarint(data[pos..], out ulong lenVal, out int lenSize)) return false;
                valStart = pos + lenSize;
                if (lenVal > (ulong)(data.Length - valStart)) return false;
                valEnd = valStart + (int)lenVal;
                pos = valEnd;
                return true;
            default:
                return false;
        }
    }

    private static byte[]? ExtractWhitelistedContent(ReadOnlySpan<byte> data, ReportingField[] whitelist, int version)
    {
        var pieces = new List<(uint FieldNumber, byte[] Bytes)>();
        int pos = 0;

        while (pos < data.Length)
        {
            if (!TryReadRawField(data, ref pos, out ulong tag, out uint fieldNumber, out uint wireType, out int fieldStart, out int valStart, out int valEnd))
            {
                return null;
            }

            ReportingField? match = null;
            for (int i = 0; i < whitelist.Length; i++)
            {
                ReportingField candidate = whitelist[i];
                if (candidate.FieldNumber == fieldNumber
                    && version >= candidate.MinVersion
                    && version <= candidate.MaxVersion)
                {
                    match = candidate;
                    break;
                }
            }

            if (match is null)
            {
                continue;
            }

            if (match.IsMessage || match.Subfields is not null)
            {
                if (wireType == 2)
                {
                    ReportingField[] innerList = match.IsMessage ? TopLevelFields : match.Subfields!;
                    byte[]? nested = ExtractWhitelistedContent(data[valStart..valEnd], innerList, version);
                    if (nested is { Length: > 0 })
                    {
                        pieces.Add((fieldNumber, FrameLengthDelimited(tag, nested)));
                    }
                }
            }
            else
            {
                pieces.Add((fieldNumber, data[fieldStart..valEnd].ToArray()));
            }
        }

        if (pieces.Count == 0)
        {
            return null;
        }

        // Order pieces stably by ascending protobuf field number.
        var sorted = pieces.OrderBy(p => p.FieldNumber).ToList();
        using var ms = new MemoryStream();
        foreach (var (_, bytes) in sorted)
        {
            ms.Write(bytes, 0, bytes.Length);
        }
        return ms.ToArray();
    }

    private static byte[]? ExtractExclusionContent(ReadOnlySpan<byte> data)
    {
        using var ms = new MemoryStream();
        int pos = 0;

        while (pos < data.Length)
        {
            if (!TryReadRawField(data, ref pos, out ulong tag, out uint fieldNumber, out uint wireType, out int fieldStart, out int valStart, out int valEnd))
            {
                return null;
            }

            // V3 exclusion: skip field 2 (senderKeyDistributionMessage) and field 15 (fastRatchetKeySenderKeyDistributionMessage).
            if (fieldNumber is 2 or 15)
            {
                continue;
            }

            // V3 exclusion: strip excluded subfields from field 35 (messageContextInfo).
            if (fieldNumber == 35 && wireType == 2)
            {
                ReadOnlySpan<byte> subSpan = data[valStart..valEnd];
                using var subMs = new MemoryStream();
                bool anyExcluded = false;
                int subPos = 0;

                while (subPos < subSpan.Length)
                {
                    if (!TryReadRawField(subSpan, ref subPos, out _, out uint subFieldNumber, out _, out int subStart, out _, out int subEnd))
                    {
                        return null;
                    }

                    if (V3ExcludedMessageContextSubfields.Contains(subFieldNumber))
                    {
                        anyExcluded = true;
                    }
                    else
                    {
                        subMs.Write(subSpan[subStart..subEnd]);
                    }
                }

                if (!anyExcluded)
                {
                    ms.Write(data[fieldStart..valEnd]);
                }
                else
                {
                    byte[] framed = FrameLengthDelimited(tag, subMs.ToArray());
                    ms.Write(framed, 0, framed.Length);
                }

                continue;
            }

            ms.Write(data[fieldStart..valEnd]);
        }

        return ms.Length == 0 ? null : ms.ToArray();
    }

    private static byte[] FrameLengthDelimited(ulong tag, ReadOnlySpan<byte> payload)
    {
        Span<byte> tagBuf = stackalloc byte[10];
        Span<byte> lenBuf = stackalloc byte[10];
        int tl = EncodeVarint(tag, tagBuf);
        int ll = EncodeVarint((ulong)payload.Length, lenBuf);
        byte[] result = new byte[tl + ll + payload.Length];
        tagBuf[..tl].CopyTo(result);
        lenBuf[..ll].CopyTo(result.AsSpan(tl));
        payload.CopyTo(result.AsSpan(tl + ll));
        return result;
    }

    private static bool TryDecodeVarint(ReadOnlySpan<byte> buf, out ulong value, out int bytesRead)
    {
        value = 0;
        int shift = 0;
        for (int i = 0; i < buf.Length && i < 10; i++)
        {
            byte b = buf[i];
            if (i == 9 && b > 1)
            {
                bytesRead = 0;
                return false;
            }
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                bytesRead = i + 1;
                return true;
            }
            shift += 7;
        }
        bytesRead = 0;
        return false;
    }

    private static int EncodeVarint(ulong value, Span<byte> dest)
    {
        int i = 0;
        do
        {
            byte b = (byte)(value & 0x7F);
            value >>= 7;
            if (value != 0) b |= 0x80;
            dest[i++] = b;
        }
        while (value != 0);
        return i;
    }
}
