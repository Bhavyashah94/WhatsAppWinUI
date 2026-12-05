using System.Globalization;

namespace WhatsApp.Protocol.Binary.Stanzas;

internal static class StanzaListHelper
{
    public static Node BuildItemList(IReadOnlyList<string> messageIds, int startIndex = 0)
    {
        int count = messageIds.Count - startIndex;
        var items = new Node[count];
        for (int i = 0; i < count; i++)
        {
            string id = messageIds[startIndex + i];
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            items[i] = new Node("item", new Dictionary<string, NodeValue>(StringComparer.Ordinal)
            {
                ["id"] = id
            });
        }

        return new Node("list", items);
    }
}

/// <summary>
/// Protocol acknowledgment (<c>&lt;ack&gt;</c>) stanza builder.
/// </summary>
public static class AckStanza
{
    public static Node Build(
        string stanzaId,
        string classType,
        Jid to,
        string? type = null,
        Jid? participant = null,
        string? errorCode = null,
        Jid? recipient = null,
        IReadOnlyList<string>? additionalMessageIds = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stanzaId);
        ArgumentException.ThrowIfNullOrWhiteSpace(classType);

        var attrs = new Dictionary<string, NodeValue>(StringComparer.Ordinal)
        {
            ["id"] = stanzaId,
            ["class"] = classType,
            ["to"] = to
        };

        if (!string.IsNullOrWhiteSpace(type))
        {
            attrs["type"] = type;
        }
        if (participant is Jid p && p != to)
        {
            attrs["participant"] = p;
        }
        if (recipient is Jid r)
        {
            attrs["recipient"] = r.ToNonAd();
        }
        if (!string.IsNullOrWhiteSpace(errorCode))
        {
            attrs["error"] = errorCode;
        }

        if (additionalMessageIds is { Count: > 0 })
        {
            return new Node("ack", attrs, new Node[] { StanzaListHelper.BuildItemList(additionalMessageIds) });
        }

        return new Node("ack", attrs);
    }
}

/// <summary>
/// Receipt meta mode bit positions (canonical <c>ReceiptModeBitPosition</c>).
/// </summary>
[Flags]
public enum ReceiptMetaMode
{
    None = 0,
    Orphan = 1 << 0,
    NoCheckmarkUx = 1 << 1,
    HidFailedDecrypt = 1 << 2
}

/// <summary>
/// Delivery / read / played / retry <c>&lt;receipt&gt;</c> stanza builder.
/// </summary>
public static class ReceiptStanza
{
    public const string TypeInactive = "inactive";
    public const string TypeSender = "sender";
    public const string TypeDelivery = "delivery";
    public const string TypeRead = "read";
    public const string TypeReadSelf = "read-self";
    public const string TypePlayed = "played";
    public const string TypePlayedSelf = "played-self";
    public const string TypeRetry = "retry";
    public const string TypeHistSync = "hist_sync";
    public const string TypeServerError = "server-error";
    public const string TypePeerMsg = "peer_msg";

    /// <summary>
    /// Canonical maximum number of message IDs per <c>&lt;receipt&gt;</c> stanza (1 primary + 255 in <c>&lt;list&gt;</c>).
    /// </summary>
    public const int MaxBatchSize = 256;

    /// <summary>
    /// Builds a single or aggregated <c>&lt;receipt&gt;</c> stanza. Pass <paramref name="type"/> = <c>null</c>
    /// or <see cref="TypeDelivery"/> for a standard delivery receipt (omits wire <c>type</c> attribute).
    /// </summary>
    public static Node Build(
        string messageId,
        Jid to,
        string? type = null,
        Jid? participant = null,
        Jid? recipient = null,
        IReadOnlyList<string>? additionalMessageIds = null,
        string? receiptClass = null,
        string? timestamp = null,
        Jid? peerParticipantPn = null,
        string? subtype = null,
        long? sts = null,
        string? botClientThreadId = null,
        int metaMode = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        if (additionalMessageIds is { Count: >= MaxBatchSize })
        {
            throw new ArgumentOutOfRangeException(
                nameof(additionalMessageIds),
                additionalMessageIds.Count,
                $"A single <receipt> stanza supports at most {MaxBatchSize} message IDs (1 primary + {MaxBatchSize - 1} additional). Use {nameof(BuildBatches)} for larger lists.");
        }

        var attrs = new Dictionary<string, NodeValue>(StringComparer.Ordinal)
        {
            ["id"] = messageId,
            ["to"] = to
        };

        if (!string.IsNullOrWhiteSpace(type) && !string.Equals(type, TypeDelivery, StringComparison.Ordinal))
        {
            attrs["type"] = type;
        }

        string? resolvedClass = !string.IsNullOrWhiteSpace(receiptClass)
            ? receiptClass
            : (to.Server == Server.Broadcast && string.Equals(to.User, "status", StringComparison.Ordinal) ? "status" : null);
        if (resolvedClass is not null)
        {
            attrs["class"] = resolvedClass;
        }

        if (!string.IsNullOrWhiteSpace(timestamp))
        {
            attrs["t"] = timestamp;
        }
        if (participant is Jid p)
        {
            attrs["participant"] = p;
        }
        if (peerParticipantPn is Jid pn)
        {
            attrs["peer_participant_pn"] = pn.ToNonAd();
        }
        if (recipient is Jid r)
        {
            attrs["recipient"] = r.ToNonAd();
        }
        if (!string.IsNullOrWhiteSpace(subtype)
            && (string.Equals(type, TypeRead, StringComparison.Ordinal) || string.Equals(type, TypeReadSelf, StringComparison.Ordinal)))
        {
            attrs["subtype"] = subtype;
        }
        if (sts is long s)
        {
            attrs["sts"] = s.ToString(CultureInfo.InvariantCulture);
        }

        List<Node>? children = null;

        if (additionalMessageIds is { Count: > 0 })
        {
            children ??= [];
            children.Add(StanzaListHelper.BuildItemList(additionalMessageIds));
        }

        if (!string.IsNullOrWhiteSpace(botClientThreadId))
        {
            children ??= [];
            children.Add(new Node("bot", new Dictionary<string, NodeValue>(StringComparer.Ordinal)
            {
                ["client_thread_id"] = botClientThreadId
            }));
        }

        if (metaMode > 0
            && !string.Equals(type, TypeSender, StringComparison.Ordinal)
            && !string.Equals(type, TypePeerMsg, StringComparison.Ordinal))
        {
            children ??= [];
            children.Add(new Node("meta", new Dictionary<string, NodeValue>(StringComparer.Ordinal)
            {
                ["mode"] = metaMode.ToString(CultureInfo.InvariantCulture)
            }));
        }

        return children is null ? new Node("receipt", attrs) : new Node("receipt", attrs, children);
    }

    /// <summary>
    /// Splits <paramref name="messageIds"/> into canonical <see cref="MaxBatchSize"/> (256-ID) <c>&lt;receipt&gt;</c> stanzas.
    /// </summary>
    public static IReadOnlyList<Node> BuildBatches(
        IReadOnlyList<string> messageIds,
        Jid to,
        string? type = null,
        Jid? participant = null,
        Jid? recipient = null,
        string? receiptClass = null,
        string? timestamp = null,
        Jid? peerParticipantPn = null,
        string? subtype = null,
        long? sts = null,
        string? botClientThreadId = null,
        int metaMode = 0)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        if (messageIds.Count == 0)
        {
            return Array.Empty<Node>();
        }

        var result = new List<Node>((messageIds.Count + MaxBatchSize - 1) / MaxBatchSize);
        for (int offset = 0; offset < messageIds.Count; offset += MaxBatchSize)
        {
            int count = Math.Min(MaxBatchSize, messageIds.Count - offset);
            string primaryId = messageIds[offset];
            string[]? additional = null;
            if (count > 1)
            {
                additional = new string[count - 1];
                for (int i = 1; i < count; i++)
                {
                    additional[i - 1] = messageIds[offset + i];
                }
            }

            result.Add(Build(
                primaryId,
                to,
                type,
                participant,
                recipient,
                additional,
                receiptClass,
                timestamp,
                peerParticipantPn,
                subtype,
                sts,
                botClientThreadId,
                metaMode));
        }

        return result;
    }
}
