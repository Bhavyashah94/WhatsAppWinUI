using System.Globalization;
using System.Text.Json;
using WhatsApp.Protocol.Abstractions;
using WhatsApp.Protocol.HistorySync;

namespace WhatsApp.Desktop.Services;

public enum MessageBubblePosition
{
    Single = 0,
    Front = 1,
    Mid = 2,
    End = 3
}

public sealed record ReactionSummary(string Emoji, int Count, bool IncludesMe);

public abstract record ConversationTimelineEntry;

public sealed record DateDividerEntry(DateOnly Date, string Label) : ConversationTimelineEntry;

public sealed record UnreadDividerEntry(uint UnreadCount, string Label) : ConversationTimelineEntry;

public sealed record SystemMessageEntry(string MessageId, string Text, ulong Timestamp) : ConversationTimelineEntry;

public sealed record MessageBubblePresentation(
    string MessageId,
    string ChatJid,
    string? SenderJid,
    bool FromMe,
    ulong Timestamp,
    string TimestampText,
    MessageType Type,
    string DisplayText,
    bool IsRevoked,
    bool IsStarred,
    bool IsEdited,
    OutboundTickState TickState,
    MessageBubblePosition Position,
    bool ShowTail,
    bool ShowAuthor,
    string? AuthorName,
    int AuthorColorIndex,
    string? QuotedMessageId,
    string? QuotedSenderName,
    string? QuotedPreviewText,
    IReadOnlyList<ReactionSummary> Reactions,
    MessageRecord Source);

public sealed record MessageBubbleEntry(MessageBubblePresentation Presentation) : ConversationTimelineEntry;

/// <summary>
/// Pure timeline generation, grouping, tick/status formatting, reaction parsing, and header
/// status formatting for the main chat window, matching canonical WhatsApp Web
/// (<c>WAWebMessageListGenerateMsgListRows</c>, <c>WAWebMessageListAlbums</c>,
/// <c>WAWebMessageRow</c>, <c>WAWebWrapperShouldHaveTail</c>, <c>WAWebWrapperShouldDisplayAuthor</c>).
/// </summary>
public static class ConversationCoordinator
{
    public static IReadOnlyList<ConversationTimelineEntry> BuildTimelineEntries(
        IReadOnlyList<MessageRecord> messagesNewestFirst,
        bool isGroup,
        uint initialUnreadCount,
        DateTimeOffset now,
        Func<string?, string?>? resolveSenderName = null,
        string? ownJid = null,
        IReadOnlySet<string>? ownAliases = null)
    {
        ArgumentNullException.ThrowIfNull(messagesNewestFirst);

        if (messagesNewestFirst.Count == 0)
        {
            return [];
        }

        // Order oldest -> newest for chronological timeline layout.
        var chronological = new List<MessageRecord>(messagesNewestFirst.Count);
        for (int i = messagesNewestFirst.Count - 1; i >= 0; i--)
        {
            chronological.Add(messagesNewestFirst[i]);
        }

        int unreadDividerIndex = FindUnreadDividerIndex(chronological, initialUnreadCount);
        var entries = new List<ConversationTimelineEntry>(chronological.Count + 8);
        DateOnly? currentDay = null;
        bool prevWasGrouped = false;

        for (int i = 0; i < chronological.Count; i++)
        {
            MessageRecord msg = chronological[i];
            DateTimeOffset localTime = DateTimeOffset.FromUnixTimeSeconds(unchecked((long)msg.Timestamp)).ToLocalTime();
            DateOnly msgDay = DateOnly.FromDateTime(localTime.Date);

            if (currentDay != msgDay)
            {
                currentDay = msgDay;
                entries.Add(new DateDividerEntry(msgDay, FormatDateDivider(msgDay, now)));
                prevWasGrouped = false;
            }

            if (i == unreadDividerIndex && initialUnreadCount > 0)
            {
                string unreadLabel = initialUnreadCount == 1
                    ? "1 unread message"
                    : $"{initialUnreadCount} unread messages";
                entries.Add(new UnreadDividerEntry(initialUnreadCount, unreadLabel));
                prevWasGrouped = false;
            }

            if (IsSystemNotification(msg))
            {
                string sysText = FormatSystemNotificationText(msg);
                entries.Add(new SystemMessageEntry(msg.Id, sysText, msg.Timestamp));
                prevWasGrouped = false;
                continue;
            }

            MessageRecord? next = i + 1 < chronological.Count ? chronological[i + 1] : null;
            bool nextBreaksForUnread = i + 1 == unreadDividerIndex && initialUnreadCount > 0;
            bool groupedWithNext = false;
            if (next is not null && !nextBreaksForUnread && !IsSystemNotification(next))
            {
                DateTimeOffset nextLocal = DateTimeOffset.FromUnixTimeSeconds(unchecked((long)next.Timestamp)).ToLocalTime();
                DateOnly nextDay = DateOnly.FromDateTime(nextLocal.Date);
                groupedWithNext = nextDay == msgDay && CanGroupConsecutive(msg, next, isGroup);
            }

            MessageBubblePosition position = (prevWasGrouped, groupedWithNext) switch
            {
                (false, true) => MessageBubblePosition.Front,
                (true, true) => MessageBubblePosition.Mid,
                (true, false) => MessageBubblePosition.End,
                _ => MessageBubblePosition.Single
            };

            bool showTail = position is MessageBubblePosition.Single or MessageBubblePosition.Front;
            bool hasQuote = !string.IsNullOrWhiteSpace(msg.QuotedMessageId);
            bool showAuthor = !msg.FromMe && isGroup && (showTail || hasQuote || msg.Type != MessageType.Text);

            string? authorName = showAuthor
                ? ResolveDisplayName(msg.SenderJid, resolveSenderName)
                : null;
            int authorColorIdx = !string.IsNullOrWhiteSpace(msg.SenderJid)
                ? ChatListCoordinator.ComputeAvatarColorIndex(msg.SenderJid)
                : 0;

            string? quotedSenderName = hasQuote
                ? (string.IsNullOrWhiteSpace(msg.QuotedSenderJid)
                    ? null
                    : (IsOwnIdentifier(msg.QuotedSenderJid, ownJid, ownAliases)
                        ? "You"
                        : ResolveDisplayName(msg.QuotedSenderJid, resolveSenderName)))
                : null;

            string timestampText = FormatBubbleTime(localTime);
            OutboundTickState tickState = msg.FromMe && !msg.IsRevoked
                ? MapMessageStatusToTick(msg.Status)
                : OutboundTickState.None;
            string displayText = FormatBubbleBodyText(msg);
            IReadOnlyList<ReactionSummary> reactions = ParseReactions(msg.ReactionsJson, ownJid, ownAliases);

            entries.Add(new MessageBubbleEntry(new MessageBubblePresentation(
                MessageId: msg.Id,
                ChatJid: msg.RemoteJid,
                SenderJid: msg.SenderJid,
                FromMe: msg.FromMe,
                Timestamp: msg.Timestamp,
                TimestampText: timestampText,
                Type: msg.Type,
                DisplayText: displayText,
                IsRevoked: msg.IsRevoked,
                IsStarred: msg.IsStarred,
                IsEdited: msg.EditedTimestamp is > 0 && !msg.IsRevoked,
                TickState: tickState,
                Position: position,
                ShowTail: showTail,
                ShowAuthor: showAuthor,
                AuthorName: authorName,
                AuthorColorIndex: authorColorIdx,
                QuotedMessageId: msg.QuotedMessageId,
                QuotedSenderName: quotedSenderName,
                QuotedPreviewText: msg.QuotedText,
                Reactions: reactions,
                Source: msg)));

            prevWasGrouped = groupedWithNext;
        }

        return entries;
    }

    public static bool CanGroupConsecutive(MessageRecord current, MessageRecord next, bool isGroup)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(next);

        if (current.FromMe != next.FromMe)
        {
            return false;
        }

        if (!isGroup)
        {
            return true;
        }

        return string.Equals(current.SenderJid, next.SenderJid, StringComparison.Ordinal);
    }

    public static int FindUnreadDividerIndex(IReadOnlyList<MessageRecord> chronological, uint initialUnreadCount)
    {
        if (initialUnreadCount == 0 || chronological.Count == 0)
        {
            return -1;
        }

        int remaining = checked((int)Math.Min(initialUnreadCount, (uint)chronological.Count));
        int firstUnreadIndex = -1;
        for (int i = chronological.Count - 1; i >= 0 && remaining > 0; i--)
        {
            if (!chronological[i].FromMe && !IsSystemNotification(chronological[i]))
            {
                firstUnreadIndex = i;
                remaining--;
            }
        }

        return firstUnreadIndex;
    }

    public static bool IsSystemNotification(MessageRecord msg)
    {
        ArgumentNullException.ThrowIfNull(msg);
        if (msg.IsRevoked)
        {
            return false;
        }

        return msg.Type == MessageType.Protocol
            && (string.IsNullOrEmpty(msg.Text)
                || (!msg.Text.StartsWith("[Voice call", StringComparison.Ordinal)
                    && !msg.Text.StartsWith("[Video call", StringComparison.Ordinal)));
    }

    public static string FormatSystemNotificationText(MessageRecord msg)
    {
        ArgumentNullException.ThrowIfNull(msg);
        if (string.IsNullOrWhiteSpace(msg.Text))
        {
            return "Notification";
        }

        return msg.Text.Trim();
    }

    public static string FormatBubbleBodyText(MessageRecord msg)
    {
        ArgumentNullException.ThrowIfNull(msg);
        if (msg.IsRevoked)
        {
            return msg.FromMe ? "You deleted this message" : "This message was deleted";
        }

        if (!string.IsNullOrWhiteSpace(msg.Text))
        {
            return msg.Text;
        }

        return msg.Type switch
        {
            MessageType.Image => "Photo",
            MessageType.Video => "Video",
            MessageType.Audio => "Voice message",
            MessageType.Sticker => "Sticker",
            MessageType.Document => "Document",
            _ => string.Empty
        };
    }

    public static OutboundTickState MapMessageStatusToTick(MessageStatus status) => status switch
    {
        MessageStatus.Read or MessageStatus.Played => OutboundTickState.DoubleBlue,
        MessageStatus.DeliveryAck => OutboundTickState.DoubleGrey,
        MessageStatus.ServerAck => OutboundTickState.SingleGrey,
        _ => OutboundTickState.None
    };

    public static string FormatDateDivider(DateOnly date, DateTimeOffset now)
    {
        DateOnly today = DateOnly.FromDateTime(now.ToLocalTime().Date);
        if (date == today)
        {
            return "Today";
        }

        if (date == today.AddDays(-1))
        {
            return "Yesterday";
        }

        int daysDiff = today.DayNumber - date.DayNumber;
        if (daysDiff is > 1 and < 7)
        {
            return date.ToDateTime(TimeOnly.MinValue).ToString("dddd", CultureInfo.InvariantCulture);
        }

        return date.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);
    }

    public static string FormatBubbleTime(DateTimeOffset localTime) =>
        localTime.ToString("h:mm tt", CultureInfo.InvariantCulture).ToLowerInvariant();

    public static IReadOnlyList<ReactionSummary> ParseReactions(
        string? reactionsJson,
        string? ownJid = null,
        IReadOnlySet<string>? ownAliases = null)
    {
        if (string.IsNullOrWhiteSpace(reactionsJson))
        {
            return [];
        }

        try
        {
            Dictionary<string, string>? map = JsonSerializer.Deserialize<Dictionary<string, string>>(reactionsJson);
            if (map is null || map.Count == 0)
            {
                return [];
            }

            var counts = new Dictionary<string, (int Count, bool IncludesMe)>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> kv in map)
            {
                if (string.IsNullOrWhiteSpace(kv.Value))
                {
                    continue;
                }

                bool isMe = IsOwnIdentifier(kv.Key, ownJid, ownAliases);
                if (counts.TryGetValue(kv.Value, out (int Count, bool IncludesMe) existing))
                {
                    counts[kv.Value] = (existing.Count + 1, existing.IncludesMe || isMe);
                }
                else
                {
                    counts[kv.Value] = (1, isMe);
                }
            }

            return counts
                .Select(kv => new ReactionSummary(kv.Key, kv.Value.Count, kv.Value.IncludesMe))
                .OrderByDescending(r => r.Count)
                .ThenBy(r => r.Emoji, StringComparer.Ordinal)
                .ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string FormatHeaderSubtitle(
        bool isGroup,
        string? chatActivity,
        string? typingParticipantName,
        bool? isOnline,
        long? lastSeenSeconds,
        IReadOnlyList<string>? groupParticipantNames,
        DateTimeOffset now)
    {
        if (!string.IsNullOrEmpty(chatActivity)
            && !string.Equals(chatActivity, "idle", StringComparison.Ordinal)
            && !string.Equals(chatActivity, "paused", StringComparison.Ordinal))
        {
            string verb = string.Equals(chatActivity, "recording_audio", StringComparison.Ordinal)
                ? "recording audio..."
                : "typing...";
            return isGroup && !string.IsNullOrWhiteSpace(typingParticipantName)
                ? $"{typingParticipantName} is {verb}"
                : verb;
        }

        if (isGroup)
        {
            if (groupParticipantNames is { Count: > 0 })
            {
                if (groupParticipantNames.Count <= 4)
                {
                    return string.Join(", ", groupParticipantNames);
                }

                return $"{string.Join(", ", groupParticipantNames.Take(3))} +{groupParticipantNames.Count - 3}";
            }

            return "Group";
        }

        if (isOnline == true)
        {
            return "online";
        }

        if (lastSeenSeconds is > 0)
        {
            DateTimeOffset seenLocal = DateTimeOffset.FromUnixTimeSeconds(lastSeenSeconds.Value).ToLocalTime();
            DateOnly seenDay = DateOnly.FromDateTime(seenLocal.Date);
            DateOnly today = DateOnly.FromDateTime(now.ToLocalTime().Date);
            string time = FormatBubbleTime(seenLocal);
            if (seenDay == today)
            {
                return $"last seen today at {time}";
            }

            if (seenDay == today.AddDays(-1))
            {
                return $"last seen yesterday at {time}";
            }

            return $"last seen {seenDay.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture)} at {time}";
        }

        return string.Empty;
    }

    internal static bool IsOwnIdentifier(string? identifier, string? ownJid, IReadOnlySet<string>? ownAliases) =>
        !string.IsNullOrEmpty(identifier)
        && (string.Equals(identifier, "me", StringComparison.Ordinal)
            || (!string.IsNullOrEmpty(ownJid) && string.Equals(identifier, ownJid, StringComparison.Ordinal))
            || (ownAliases is not null && ownAliases.Contains(identifier)));

    private static string ResolveDisplayName(string? jid, Func<string?, string?>? resolveSenderName)
    {
        string? resolved = resolveSenderName?.Invoke(jid);
        if (!string.IsNullOrWhiteSpace(resolved))
        {
            return resolved;
        }

        return string.IsNullOrWhiteSpace(jid) ? "Unknown" : ChatListCoordinator.FormatDisplayName(jid, null);
    }

    public static void ReconcileTimelineRows<TRow>(
        IList<TRow> target,
        IReadOnlyList<TRow> desired,
        Func<TRow, string> getKey,
        Func<TRow, TRow, bool> contentEquals)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(desired);
        ArgumentNullException.ThrowIfNull(getKey);
        ArgumentNullException.ThrowIfNull(contentEquals);

        var desiredKeys = new HashSet<string>(desired.Count, StringComparer.Ordinal);
        foreach (TRow item in desired)
        {
            desiredKeys.Add(getKey(item));
        }

        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!desiredKeys.Contains(getKey(target[i])))
            {
                target.RemoveAt(i);
            }
        }

        var move = target as System.Collections.ObjectModel.ObservableCollection<TRow>;
        for (int i = 0; i < desired.Count; i++)
        {
            TRow next = desired[i];
            string key = getKey(next);

            int existingIdx = -1;
            for (int j = i; j < target.Count; j++)
            {
                if (string.Equals(getKey(target[j]), key, StringComparison.Ordinal))
                {
                    existingIdx = j;
                    break;
                }
            }

            if (existingIdx < 0)
            {
                target.Insert(i, next);
                continue;
            }

            if (existingIdx != i)
            {
                if (move is not null)
                {
                    move.Move(existingIdx, i);
                }
                else
                {
                    TRow moved = target[existingIdx];
                    target.RemoveAt(existingIdx);
                    target.Insert(i, moved);
                }
            }

            if (!contentEquals(target[i], next))
            {
                target[i] = next;
            }
        }
    }
}
