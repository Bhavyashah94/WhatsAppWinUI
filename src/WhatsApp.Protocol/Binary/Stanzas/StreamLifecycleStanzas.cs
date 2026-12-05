using System.Globalization;
using System.Text;

namespace WhatsApp.Protocol.Binary.Stanzas;

public enum ConnectFailureReason
{
    Unknown = 0,
    Generic = 400,
    LoggedOut = 401,
    TempBanned = 402,
    AccountLocked = 403,
    ClientOutdated = 405,
    UnknownLogout = 406,
    BadUserAgent = 409,
    CatExpired = 413,
    CatInvalid = 414,
    NotFound = 415,
    ClientUnknown = 418,
    InternalServerError = 500,
    Experimental = 501,
    ServiceUnavailable = 503,
}

public sealed record ConnectFailureInfo(
    int RawReasonCode,
    ConnectFailureReason Reason,
    int? Code,
    ulong? ExpireSeconds,
    string? Message,
    string? Url,
    string? Location,
    string? LogoutMessageHeader,
    string? LogoutMessageSubtext,
    string? LogoutMessageLocale)
{
    public bool IsLoggedOut =>
        Reason is ConnectFailureReason.LoggedOut
            or ConnectFailureReason.AccountLocked
            or ConnectFailureReason.UnknownLogout;

    public bool ShouldReconnect =>
        Reason is ConnectFailureReason.ServiceUnavailable
            or ConnectFailureReason.InternalServerError;
}

/// <summary>
/// Parses <c>&lt;failure&gt;</c> connect-rejection stanzas matching <c>wacore/src/stanza/connect_failure.rs</c>.
/// </summary>
public static class ConnectFailureStanza
{
    public static ConnectFailureInfo Parse(Node node)
    {
        ArgumentNullException.ThrowIfNull(node);

        int rawReason = TryParseInt(node.GetAttr("reason")) ?? 0;
        var reason = Enum.IsDefined(typeof(ConnectFailureReason), rawReason)
            ? (ConnectFailureReason)rawReason
            : ConnectFailureReason.Unknown;

        return new ConnectFailureInfo(
            RawReasonCode: rawReason,
            Reason: reason,
            Code: TryParseInt(node.GetAttr("code")),
            ExpireSeconds: TryParseUlong(node.GetAttr("expire")),
            Message: node.GetAttr("message"),
            Url: node.GetAttr("url"),
            Location: node.GetAttr("location"),
            LogoutMessageHeader: node.GetAttr("logout_message_header"),
            LogoutMessageSubtext: node.GetAttr("logout_message_subtext"),
            LogoutMessageLocale: node.GetAttr("logout_message_locale"));
    }

    private static int? TryParseInt(string? raw) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int val) ? val : null;

    private static ulong? TryParseUlong(string? raw) =>
        ulong.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong val) ? val : null;
}

public enum StreamErrorKind
{
    Other = 0,
    Code = 1,
    ConflictReplaced = 2,
    ConflictDeviceRemoved = 3,
    Ack = 4,
    XmlNotWellFormed = 5,
}

public sealed record StreamErrorInfo(
    StreamErrorKind Kind,
    string? Code,
    string? ConflictType,
    string? AckId);

/// <summary>
/// Parses <c>&lt;stream:error&gt;</c> stanzas matching <c>WAWebHandleStreamError</c> and <c>whatsapp-rust</c>.
/// </summary>
public static class StreamErrorStanza
{
    public static StreamErrorInfo Parse(Node node)
    {
        ArgumentNullException.ThrowIfNull(node);

        if (node.GetChild("conflict") is { } conflictNode)
        {
            string? ctype = conflictNode.GetAttr("type");
            var kind = string.Equals(ctype, "replaced", StringComparison.Ordinal)
                ? StreamErrorKind.ConflictReplaced
                : StreamErrorKind.ConflictDeviceRemoved;
            return new StreamErrorInfo(kind, Code: null, ConflictType: ctype, AckId: null);
        }

        if (node.GetAttr("code") is { Length: > 0 } code)
        {
            return new StreamErrorInfo(StreamErrorKind.Code, Code: code, ConflictType: null, AckId: null);
        }

        if (node.GetChild("ack") is { } ackNode)
        {
            return new StreamErrorInfo(StreamErrorKind.Ack, Code: null, ConflictType: null, AckId: ackNode.GetAttr("id"));
        }

        if (node.GetChild("xml-not-well-formed") is not null)
        {
            return new StreamErrorInfo(StreamErrorKind.XmlNotWellFormed, Code: null, ConflictType: null, AckId: null);
        }

        return new StreamErrorInfo(StreamErrorKind.Other, Code: null, ConflictType: null, AckId: null);
    }
}

public sealed record OfflinePreviewInfo(
    int Total,
    int AppDataChanges,
    int Messages,
    int Notifications,
    int Receipts,
    int Calls,
    int Statuses);

public sealed record RecoveryNonceInfo(string Code, int UseCase);

public sealed record InfoBulletinPayload(
    IReadOnlyList<DirtyBit> DirtyBits,
    byte[]? EdgeRoutingInfo,
    OfflinePreviewInfo? OfflinePreview,
    int? OfflineCompletedCount,
    string? EdgeRoutingDomain = null,
    bool PriorityOfflineComplete = false,
    IReadOnlyList<string>? TosNoticeIds = null,
    IReadOnlyDictionary<string, long>? ThreadMetadataChatTimestamps = null,
    long? ClientExpirationTime = null,
    RecoveryNonceInfo? RecoveryNonce = null);

/// <summary>
/// Parses inbound <c>&lt;ib&gt;</c> bulletin children (<c>dirty</c>, <c>edge_routing</c>,
/// <c>offline_preview</c>, <c>offline</c>, <c>priority_offline_complete</c>, <c>tos</c>,
/// <c>thread_metadata</c>, <c>client_expiration</c>, and <c>recovery_nonce</c>).
/// </summary>
public static class InfoBulletinStanza
{
    public static InfoBulletinPayload Parse(Node ibNode)
    {
        ArgumentNullException.ThrowIfNull(ibNode);

        var dirtyBits = new List<DirtyBit>();
        byte[]? edgeRouting = null;
        string? edgeRoutingDomain = null;
        OfflinePreviewInfo? preview = null;
        int? offlineCount = null;
        bool priorityOfflineComplete = false;
        List<string>? tosNoticeIds = null;
        Dictionary<string, long>? threadMetadata = null;
        long? clientExpirationTime = null;
        RecoveryNonceInfo? recoveryNonce = null;

        if (ibNode.Content is NodeContent.NodesContent children)
        {
            foreach (Node child in children.Nodes)
            {
                switch (child.Tag)
                {
                    case "dirty":
                        if (child.GetAttr("type") is { Length: > 0 } dirtyType)
                        {
                            ulong? ts = ulong.TryParse(
                                child.GetAttr("timestamp"),
                                NumberStyles.Integer,
                                CultureInfo.InvariantCulture,
                                out ulong parsedTs)
                                ? parsedTs
                                : null;
                            dirtyBits.Add(new DirtyBit(dirtyType, ts));
                        }
                        break;

                    case "edge_routing":
                        if (child.GetChild("routing_info")?.Content is NodeContent.BytesContent routingBytes
                            && routingBytes.Bytes.Length > 0)
                        {
                            edgeRouting = routingBytes.Bytes;
                        }
                        edgeRoutingDomain = ReadTextContent(child.GetChild("dns_domain"));
                        break;

                    case "offline_preview":
                        preview = new OfflinePreviewInfo(
                            Total: ParseIntAttr(child, "count"),
                            AppDataChanges: ParseIntAttr(child, "appdata"),
                            Messages: ParseIntAttr(child, "message"),
                            Notifications: ParseIntAttr(child, "notification"),
                            Receipts: ParseIntAttr(child, "receipt"),
                            Calls: ParseIntAttr(child, "call"),
                            Statuses: ParseIntAttr(child, "status"));
                        break;

                    case "offline":
                        offlineCount = ParseIntAttr(child, "count");
                        break;

                    case "priority_offline_complete":
                        priorityOfflineComplete = true;
                        break;

                    case "tos":
                        if (child.Content is NodeContent.NodesContent tosChildren)
                        {
                            foreach (Node notice in tosChildren.Nodes)
                            {
                                if (notice.Tag == "notice" && notice.GetAttr("id") is { Length: > 0 } noticeId)
                                {
                                    tosNoticeIds ??= new List<string>();
                                    tosNoticeIds.Add(noticeId);
                                }
                            }
                        }
                        break;

                    case "thread_metadata":
                        if (child.Content is NodeContent.NodesContent metaChildren)
                        {
                            foreach (Node item in metaChildren.Nodes)
                            {
                                if (item.Tag == "item"
                                    && item.GetAttr("from") is { Length: > 0 } chatJid
                                    && long.TryParse(item.GetAttr("t"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long chatTs))
                                {
                                    threadMetadata ??= new Dictionary<string, long>(StringComparer.Ordinal);
                                    threadMetadata[chatJid] = chatTs;
                                }
                            }
                        }
                        break;

                    case "client_expiration":
                        if (long.TryParse(child.GetAttr("t"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long expT)
                            && expT >= 0)
                        {
                            clientExpirationTime = expT;
                        }
                        break;

                    case "recovery_nonce":
                        if (child.GetAttr("code") is { Length: > 0 } nonceCode
                            && int.TryParse(child.GetAttr("use_case"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int useCase))
                        {
                            recoveryNonce = new RecoveryNonceInfo(nonceCode, useCase);
                        }
                        break;
                }
            }
        }

        return new InfoBulletinPayload(
            dirtyBits,
            edgeRouting,
            preview,
            offlineCount,
            edgeRoutingDomain,
            priorityOfflineComplete,
            tosNoticeIds,
            threadMetadata,
            clientExpirationTime,
            recoveryNonce);
    }

    private static string? ReadTextContent(Node? node) => node?.Content switch
    {
        NodeContent.StringContent s when s.Text.Length > 0 => s.Text,
        NodeContent.BytesContent b when b.Bytes.Length > 0 => Encoding.UTF8.GetString(b.Bytes),
        _ => null,
    };

    private static int ParseIntAttr(Node node, string attr) =>
        int.TryParse(node.GetAttr(attr), NumberStyles.Integer, CultureInfo.InvariantCulture, out int val)
            ? val
            : 0;
}
