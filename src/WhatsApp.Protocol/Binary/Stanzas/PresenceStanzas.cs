using System.Globalization;

namespace WhatsApp.Protocol.Binary.Stanzas;

public enum PresenceStatus : byte
{
    Available = 0,
    Unavailable = 1,
}

public enum ChatActivity : byte
{
    Typing = 0,
    RecordingAudio = 1,
    Idle = 2,
}

public sealed record ParsedPresenceStanza(
    Jid From,
    PresenceStatus Status,
    long? LastSeenSeconds,
    bool IsDenied = false,
    int? GroupCount = null);

public sealed record ParsedChatStateStanza(
    Jid ChatJid,
    Jid? Participant,
    ChatActivity Activity);

/// <summary>
/// <c>&lt;presence&gt;</c> and <c>&lt;chatstate&gt;</c> stanza builders &amp; parsers verified against
/// live <c>WASendPresenceStatusProtocol</c>, <c>WASmaxPresenceSubscribeRPC</c>,
/// <c>WASendChatStateProtocol</c>, and <c>WAWap.encodeStanza</c>.
/// </summary>
public static class PresenceStanzas
{
    public static Node BuildAvailability(PresenceStatus status, string? pushName = null)
    {
        var attrs = new Dictionary<string, NodeValue>(StringComparer.Ordinal)
        {
            ["type"] = status == PresenceStatus.Available ? "available" : "unavailable"
        };
        if (!string.IsNullOrEmpty(pushName))
        {
            attrs["name"] = pushName;
        }

        return new Node("presence", attrs);
    }

    public static Node BuildSubscribe(
        Jid targetJid,
        string? name = null,
        Jid? groupContext = null,
        byte[]? tcToken = null)
    {
        var attrs = new Dictionary<string, NodeValue>(StringComparer.Ordinal)
        {
            ["type"] = "subscribe",
            ["to"] = targetJid.ToNonAd()
        };
        if (!string.IsNullOrEmpty(name))
        {
            attrs["name"] = name;
        }
        if (groupContext is Jid ctx)
        {
            attrs["context"] = ctx.ToNonAd();
        }

        return tcToken is { Length: > 0 }
            ? new Node("presence", attrs, new[] { new Node("tctoken", tcToken) })
            : new Node("presence", attrs);
    }

    public static Node BuildChatState(Jid toChatJid, ChatActivity activity, Jid? participant = null)
    {
        var attrs = new Dictionary<string, NodeValue>(StringComparer.Ordinal)
        {
            ["to"] = toChatJid.ToNonAd()
        };
        if (participant is Jid p)
        {
            attrs["participant"] = p;
        }

        Node child = activity switch
        {
            ChatActivity.Typing => new Node("composing"),
            ChatActivity.RecordingAudio => new Node("composing", new Dictionary<string, NodeValue> { ["media"] = "audio" }),
            _ => new Node("paused")
        };

        return new Node("chatstate", attrs, new[] { child });
    }

    public static ParsedPresenceStanza? ParseIncomingPresence(Node stanza, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(stanza);
        if (stanza.Tag != "presence"
            || stanza.GetAttr("from") is not { Length: > 0 } fromStr
            || !Jid.TryParse(fromStr, out Jid from))
        {
            return null;
        }

        string? typeAttr = stanza.GetAttr("type");
        if (from.IsGroup())
        {
            if (stanza.GetAttr("count") is { Length: > 0 } countStr
                && int.TryParse(countStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int count)
                && count is >= 1 and <= 1024)
            {
                return new ParsedPresenceStanza(from, PresenceStatus.Available, null, IsDenied: false, GroupCount: count);
            }

            if (string.Equals(typeAttr, "unavailable", StringComparison.OrdinalIgnoreCase))
            {
                return new ParsedPresenceStanza(from, PresenceStatus.Unavailable, null, IsDenied: false, GroupCount: 0);
            }

            return null;
        }

        PresenceStatus status;
        if (typeAttr is null || string.Equals(typeAttr, "available", StringComparison.OrdinalIgnoreCase))
        {
            status = PresenceStatus.Available;
        }
        else if (string.Equals(typeAttr, "unavailable", StringComparison.OrdinalIgnoreCase))
        {
            status = PresenceStatus.Unavailable;
        }
        else
        {
            return null;
        }

        long? lastSeen = null;
        bool isDenied = false;
        if (status == PresenceStatus.Unavailable)
        {
            string? lastAttr = stanza.GetAttr("last");
            if (lastAttr is null)
            {
                lastSeen = (time ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds();
            }
            else if (string.Equals(lastAttr, "deny", StringComparison.OrdinalIgnoreCase))
            {
                isDenied = true;
            }
            else if (!string.Equals(lastAttr, "none", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(lastAttr, "error", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(lastAttr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedLast))
            {
                lastSeen = parsedLast;
            }
        }

        return new ParsedPresenceStanza(from, status, lastSeen, isDenied);
    }

    public static ParsedChatStateStanza? ParseIncomingChatState(Node stanza)
    {
        ArgumentNullException.ThrowIfNull(stanza);
        if (stanza.Tag != "chatstate"
            || stanza.GetAttr("from") is not { Length: > 0 } fromStr
            || !Jid.TryParse(fromStr, out Jid from))
        {
            return null;
        }

        Jid? participant = null;
        if (stanza.GetAttr("participant") is { Length: > 0 } pStr)
        {
            if (!Jid.TryParse(pStr, out Jid pJid))
            {
                return null;
            }

            participant = pJid;
        }
        else if (from.IsGroup())
        {
            return null;
        }

        ChatActivity activity;
        if (stanza.GetChild("composing") is { } composing)
        {
            string? media = composing.GetAttr("media");
            if (media is { Length: > 0 } && !string.Equals(media, "audio", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            activity = string.Equals(media, "audio", StringComparison.OrdinalIgnoreCase)
                ? ChatActivity.RecordingAudio
                : ChatActivity.Typing;
        }
        else if (stanza.GetChild("paused") is not null)
        {
            activity = ChatActivity.Idle;
        }
        else
        {
            return null;
        }

        return new ParsedChatStateStanza(from, participant, activity);
    }
}
