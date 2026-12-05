using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using WhatsApp.Protocol.HistorySync;

namespace WhatsApp.Desktop.Services;

public enum ChatListFilter
{
    All = 0,
    Unread = 1,
    Favorites = 2,
    Groups = 3,
    Archived = 4,
    Label = 5,
    Communities = 6
}

public sealed record ChatSidebarCounts(
    int UnreadChats,
    int UnreadGroupsCount,
    int ArchivedCount,
    int UnreadArchivedCount = 0,
    int UnreadCommunitiesCount = 0,
    int UnreadFavoritesCount = 0,
    IReadOnlyDictionary<string, int>? UnreadByLabelId = null);

public enum PreviewMediaKind
{
    None = 0,
    Photo = 1,
    Video = 2,
    Audio = 3,
    VoiceNote = 4,
    Document = 5,
    Sticker = 6,
    Revoked = 7,
    VoiceCall = 8,
    VideoCall = 9
}

public enum OutboundTickState
{
    None = 0,
    SingleGrey = 1,
    DoubleGrey = 2,
    DoubleBlue = 3
}

public sealed record ChatRowPresentation(
    string ChatJid,
    string DisplayName,
    string Initials,
    int AvatarColorIndex,
    bool IsGroup,
    string TimestampText,
    string? DraftPrefix,
    string? SenderPrefix,
    PreviewMediaKind MediaKind,
    string PreviewText,
    OutboundTickState TickState,
    uint UnreadCount,
    bool Pinned,
    bool Archived,
    bool IsMuted,
    bool IsFavorite,
    ulong SortTimestamp,
    uint UnreadMentionCount = 0,
    string? ParentGroupJid = null,
    string? ParentGroupName = null,
    bool IsParentGroup = false);

/// <summary>
/// Pure presentation, filtering, sorting, and formatting logic for the Chats sidebar,
/// matching live WhatsApp Web (<c>WAWebChatListFilters</c>, <c>WAWebChatTimestamp</c>,
/// <c>WAWebMutedChatDimming</c>, <c>WAWebChatLastMsg</c>).
/// </summary>
public static class ChatListCoordinator
{
    public const int MaxPinnedChats = 3;
    public const int RealtimeRefreshDebounceMs = 100;
    public const int BackgroundSyncRefreshIntervalMs = 1000;

    /// <summary>
    /// Computes the trailing-edge delay (in ms) for coalescing bursty sidebar refresh requests.
    /// Returns 0 when an immediate flush is required (explicit user action, sync completion,
    /// or when the continuous burst has reached its max-wait cap).
    /// </summary>
    public static int ComputeTrailingRefreshDelayMs(
        bool immediate,
        bool isBackgroundOrOfflineSyncing,
        long nowMs,
        ref long pendingBurstStartTickMs)
    {
        if (immediate)
        {
            pendingBurstStartTickMs = 0;
            return 0;
        }

        int windowMs = isBackgroundOrOfflineSyncing
            ? BackgroundSyncRefreshIntervalMs
            : RealtimeRefreshDebounceMs;

        if (pendingBurstStartTickMs <= 0)
        {
            pendingBurstStartTickMs = nowMs;
            return windowMs;
        }

        long elapsedBurstMs = Math.Max(0, nowMs - pendingBurstStartTickMs);
        long remainingMaxWaitMs = windowMs - elapsedBurstMs;
        if (remainingMaxWaitMs <= 0)
        {
            pendingBurstStartTickMs = 0;
            return 0;
        }

        return (int)Math.Min(windowMs, remainingMaxWaitMs);
    }

    public static bool CanPinChat(IReadOnlyList<ChatSummary> allChats, string chatJid, out int currentPinnedCount)
    {
        ArgumentNullException.ThrowIfNull(allChats);
        ArgumentException.ThrowIfNullOrEmpty(chatJid);

        currentPinnedCount = 0;
        bool alreadyPinned = false;
        foreach (ChatSummary chat in allChats)
        {
            if (!chat.Archived && chat.Pinned)
            {
                currentPinnedCount++;
                if (string.Equals(chat.ChatJid, chatJid, StringComparison.Ordinal))
                {
                    alreadyPinned = true;
                }
            }
        }

        return alreadyPinned || currentPinnedCount < MaxPinnedChats;
    }

    public static ChatSidebarCounts ComputeCounts(
        IReadOnlyList<ChatSummary> allChats,
        IReadOnlyDictionary<string, IReadOnlySet<string>>? labelChatJids = null)
    {
        ArgumentNullException.ThrowIfNull(allChats);

        int unread = 0;
        int unreadGroups = 0;
        int unreadCommunities = 0;
        int unreadFavorites = 0;
        int archived = 0;
        int unreadArchived = 0;
        Dictionary<string, int>? unreadByLabel = labelChatJids is { Count: > 0 }
            ? new Dictionary<string, int>(labelChatJids.Count, StringComparer.Ordinal)
            : null;
        if (unreadByLabel is not null && labelChatJids is not null)
        {
            foreach (string labelId in labelChatJids.Keys)
            {
                unreadByLabel[labelId] = 0;
            }
        }

        foreach (ChatSummary chat in allChats)
        {
            if (IsExcludedFromChatList(chat))
            {
                continue;
            }

            if (chat.Archived)
            {
                archived++;
                if (chat.UnreadCount > 0)
                {
                    unreadArchived++;
                }
                continue;
            }

            if (chat.UnreadCount > 0)
            {
                unread++;
                if (chat.IsFavorite)
                {
                    unreadFavorites++;
                }

                if (unreadByLabel is not null && labelChatJids is not null)
                {
                    foreach (KeyValuePair<string, IReadOnlySet<string>> entry in labelChatJids)
                    {
                        if (entry.Value.Contains(chat.ChatJid))
                        {
                            unreadByLabel[entry.Key] = unreadByLabel[entry.Key] + 1;
                        }
                    }
                }
            }

            if (chat.UnreadCount > 0 && IsGroupJid(chat.ChatJid))
            {
                if (!chat.IsParentGroup)
                {
                    unreadGroups++;
                }
                if (IsCommunityChat(chat))
                {
                    unreadCommunities++;
                }
            }
        }

        return new ChatSidebarCounts(unread, unreadGroups, archived, unreadArchived, unreadCommunities, unreadFavorites, unreadByLabel);
    }

    /// <summary>
    /// Matches canonical <c>SearchFilters.COMMUNITY</c>: a group chat that is either a community
    /// parent group or linked to a community parent group.
    /// </summary>
    public static bool IsCommunityChat(ChatSummary chat)
    {
        ArgumentNullException.ThrowIfNull(chat);
        return IsGroupJid(chat.ChatJid)
            && (!string.IsNullOrWhiteSpace(chat.ParentGroupJid) || chat.IsParentGroup);
    }

    public static IReadOnlyList<ChatSummary> FilterAndSortChats(
        IReadOnlyList<ChatSummary> allChats,
        ChatListFilter filter,
        string? searchQuery = null,
        IReadOnlySet<string>? searchMatchedChatJids = null,
        IReadOnlySet<string>? labelMatchedChatJids = null)
    {
        ArgumentNullException.ThrowIfNull(allChats);

        string trimmedQuery = searchQuery?.Trim() ?? string.Empty;
        bool hasQuery = trimmedQuery.Length > 0;

        IEnumerable<ChatSummary> matching = allChats.Where(chat =>
        {
            if (IsExcludedFromChatList(chat))
            {
                return false;
            }

            bool allowArchived = hasQuery;
            bool matchesFilter = filter switch
            {
                ChatListFilter.All => allowArchived || !chat.Archived,
                ChatListFilter.Unread => (allowArchived || !chat.Archived) && chat.UnreadCount > 0,
                ChatListFilter.Favorites => (allowArchived || !chat.Archived) && chat.IsFavorite,
                ChatListFilter.Groups => (allowArchived || !chat.Archived) && IsGroupJid(chat.ChatJid) && !chat.IsParentGroup,
                ChatListFilter.Communities => (allowArchived || !chat.Archived) && IsCommunityChat(chat),
                ChatListFilter.Archived => chat.Archived,
                ChatListFilter.Label => (allowArchived || !chat.Archived) && labelMatchedChatJids?.Contains(chat.ChatJid) == true,
                _ => !chat.Archived
            };

            if (!matchesFilter)
            {
                return false;
            }

            if (!hasQuery)
            {
                return true;
            }

            string display = FormatDisplayName(chat.ChatJid, chat.Name);
            if (display.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase)
                || chat.ChatJid.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(chat.LastMessageText) && chat.LastMessageText.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(chat.DraftText) && chat.DraftText.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            return searchMatchedChatJids?.Contains(chat.ChatJid) == true;
        });

        return matching
            .OrderByDescending(c => filter != ChatListFilter.Archived && c.Pinned)
            .ThenByDescending(c => filter != ChatListFilter.Archived ? c.PinnedTimestamp : 0L)
            .ThenByDescending(c => (filter != ChatListFilter.Archived && c.Pinned) ? 0UL : GetEffectiveSortTimestamp(c))
            .ThenBy(c => c.ChatJid, StringComparer.Ordinal)
            .ToArray();
    }

    public static ChatRowPresentation ToRowPresentation(ChatSummary chat, DateTimeOffset? nowOverride = null)
    {
        ArgumentNullException.ThrowIfNull(chat);
        DateTimeOffset now = nowOverride ?? DateTimeOffset.Now;

        bool isGroup = IsGroupJid(chat.ChatJid);
        string baseName = FormatDisplayName(chat.ChatJid, chat.Name);
        string displayName = FormatDisplayName(chat.ChatJid, chat.Name, chat.IsSelfChat);
        string initials = GetInitials(baseName, isGroup, chat.FirstName, chat.HasAddressBookName);
        int colorIdx = ComputeAvatarColorIndex(chat.ColorJid ?? chat.ChatJid);
        ulong sortTs = GetEffectiveSortTimestamp(chat);
        string timestamp = FormatRelativeTimestamp(sortTs, now);
        (string? draftPrefix, string? senderPrefix, PreviewMediaKind mediaKind, string preview, OutboundTickState tickState) = FormatPreview(chat);
        bool muted = IsMuted(chat.MuteEndTimestamp, now.ToUniversalTime());

        return new ChatRowPresentation(
            ChatJid: chat.ChatJid,
            DisplayName: displayName,
            Initials: initials,
            AvatarColorIndex: colorIdx,
            IsGroup: isGroup,
            TimestampText: timestamp,
            DraftPrefix: draftPrefix,
            SenderPrefix: senderPrefix,
            MediaKind: mediaKind,
            PreviewText: preview,
            TickState: tickState,
            UnreadCount: chat.UnreadCount,
            Pinned: chat.Pinned,
            Archived: chat.Archived,
            IsMuted: muted,
            IsFavorite: chat.IsFavorite,
            SortTimestamp: sortTs,
            UnreadMentionCount: chat.UnreadMentionCount,
            ParentGroupJid: chat.ParentGroupJid,
            ParentGroupName: chat.ParentGroupName,
            IsParentGroup: chat.IsParentGroup);
    }

    public static ulong GetEffectiveSortTimestamp(ChatSummary chat)
    {
        ulong draftSec = chat.DraftTimestampMs is > 0 && !string.IsNullOrWhiteSpace(chat.DraftText)
            ? unchecked((ulong)(chat.DraftTimestampMs.Value / 1000L))
            : 0UL;
        return Math.Max(chat.LastMsgTimestamp, draftSec);
    }

    private static bool IsExcludedFromChatList(ChatSummary chat) =>
        chat.ChatJid.EndsWith("@newsletter", StringComparison.OrdinalIgnoreCase)
        || chat.ChatJid.EndsWith("@broadcast", StringComparison.OrdinalIgnoreCase)
        || (IsGroupJid(chat.ChatJid) && chat.IsParentGroup);

    public static bool IsGroupJid(string chatJid) =>
        chatJid.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase);

    public static bool NeedsDisplayNameResolution(string chatJid, string displayName)
    {
        if (string.IsNullOrWhiteSpace(chatJid) || IsGroupJid(chatJid))
        {
            return false;
        }

        if (!chatJid.EndsWith("@s.whatsapp.net", StringComparison.OrdinalIgnoreCase)
            && !chatJid.EndsWith("@c.us", StringComparison.OrdinalIgnoreCase)
            && !chatJid.EndsWith("@lid", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(displayName))
        {
            return true;
        }

        string trimmed = displayName.Trim();
        if (trimmed.StartsWith('+'))
        {
            return true;
        }

        foreach (char ch in trimmed)
        {
            if (!char.IsAsciiDigit(ch))
            {
                return false;
            }
        }
        return true;
    }

    public static bool IsMuted(long? muteEndTimestamp, DateTimeOffset nowUtc)
    {
        if (muteEndTimestamp is -1)
        {
            return true;
        }
        if (muteEndTimestamp is not > 0)
        {
            return false;
        }

        // AppState MuteAction stores end timestamp in ms (or -1 for indefinite); normalize ms vs s safely.
        long endSec = muteEndTimestamp.Value > 9_999_999_999L
            ? muteEndTimestamp.Value / 1000L
            : muteEndTimestamp.Value;
        return endSec > nowUtc.ToUnixTimeSeconds();
    }

    public static string FormatDisplayName(string chatJid, string? resolvedName, bool isSelfChat = false)
    {
        string baseName;
        if (!string.IsNullOrWhiteSpace(resolvedName))
        {
            baseName = resolvedName.Trim();
        }
        else
        {
            int atIdx = chatJid.IndexOf('@');
            string user = atIdx > 0 ? chatJid[..atIdx] : chatJid;
            int colonIdx = user.IndexOf(':');
            if (colonIdx > 0)
            {
                user = user[..colonIdx];
            }

            if (chatJid.EndsWith("@s.whatsapp.net", StringComparison.OrdinalIgnoreCase)
                || chatJid.EndsWith("@c.us", StringComparison.OrdinalIgnoreCase))
            {
                baseName = user.All(char.IsAsciiDigit) && user.Length > 0 ? $"+{user}" : user;
            }
            else if (chatJid.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase))
            {
                baseName = "Group chat";
            }
            else
            {
                baseName = string.IsNullOrEmpty(user) ? chatJid : user;
            }
        }

        return isSelfChat && !baseName.EndsWith(" (You)", StringComparison.Ordinal)
            ? $"{baseName} (You)"
            : baseName;
    }

    private enum InitialScript
    {
        None,
        Arabic,
        Latin,
        Hebrew,
        Thai,
        Gujarati,
        Devanagari,
        Cyrillic,
        Bengali,
        Han
    }

    public static string GetInitials(
        string displayName,
        bool isGroup,
        string? firstName = null,
        bool hasAddressBookName = true)
    {
        // Groups without a photo always render the filled group silhouette icon (matching WAWebDetailImage).
        if (isGroup || string.IsNullOrWhiteSpace(displayName))
        {
            return string.Empty;
        }

        string trimmed = displayName.Trim();
        string[] parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return string.Empty;
        }

        // Match WAWebInitialsFromNameUtils:
        // - Pushname-only contacts (not saved in the user's address book) show at most one initial.
        // - Address-book contacts split around Syncd's first_name so "Avish rawal INFT" with
        //   first_name="Avish rawal" yields "AI", while "shubham rinwa INFT" with
        //   first_name="shubham rinwa INFT" yields "S".
        // - Before Syncd first_name is populated, multi-word saved names use first + last word.
        string firstWord;
        string? secondWord = null;
        if (!hasAddressBookName)
        {
            firstWord = parts[0];
        }
        else if (!string.IsNullOrWhiteSpace(firstName))
        {
            string cleanFirst = firstName.Trim();
            string[] firstParts = cleanFirst.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            firstWord = firstParts.Length > 0 ? firstParts[0] : parts[0];

            string remainder = ExtractLastNameRemainder(trimmed, cleanFirst);
            if (!string.IsNullOrEmpty(remainder))
            {
                string[] remainderParts = remainder.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (remainderParts.Length > 0)
                {
                    secondWord = remainderParts[0];
                }
            }
        }
        else
        {
            firstWord = parts[0];
            if (parts.Length >= 2)
            {
                secondWord = parts[^1];
            }
        }

        if (!TryExtractScriptInitial(firstWord, allowTwoHan: secondWord is null && hasAddressBookName, out string firstInitial, out InitialScript firstScript))
        {
            return string.Empty;
        }

        if (secondWord is null || IsSingleInitialScript(firstScript))
        {
            return firstInitial;
        }

        if (!TryExtractScriptInitial(secondWord, allowTwoHan: false, out string secondInitial, out InitialScript secondScript)
            || secondScript != firstScript)
        {
            return firstInitial;
        }

        return string.Concat(firstInitial, secondInitial);
    }

    private static string ExtractLastNameRemainder(string fullName, string firstName)
    {
        if (fullName.StartsWith(firstName, StringComparison.OrdinalIgnoreCase))
        {
            return fullName[firstName.Length..].Trim();
        }

        int idx = fullName.IndexOf(firstName, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            return string.Concat(fullName[..idx], " ", fullName[(idx + firstName.Length)..]).Trim();
        }

        return string.Empty;
    }

    private static bool IsSingleInitialScript(InitialScript script) =>
        script is InitialScript.Arabic
            or InitialScript.Thai
            or InitialScript.Gujarati
            or InitialScript.Devanagari
            or InitialScript.Bengali;

    private static bool TryExtractScriptInitial(
        string word,
        bool allowTwoHan,
        out string initial,
        out InitialScript script)
    {
        initial = string.Empty;
        script = InitialScript.None;
        if (string.IsNullOrEmpty(word))
        {
            return false;
        }

        Rune firstRune = Rune.GetRuneAt(word, 0);
        script = ClassifyScript(firstRune);
        if (script == InitialScript.None)
        {
            return false;
        }

        if (script == InitialScript.Han)
        {
            var sb = new StringBuilder(2);
            int idx = 0;
            int count = 0;
            int max = allowTwoHan ? 2 : 1;
            while (idx < word.Length && count < max)
            {
                Rune r = Rune.GetRuneAt(word, idx);
                if (ClassifyScript(r) != InitialScript.Han)
                {
                    break;
                }
                sb.Append(r.ToString());
                idx += r.Utf16SequenceLength;
                count++;
            }
            initial = sb.ToString();
            return initial.Length > 0;
        }

        if (script is InitialScript.Devanagari or InitialScript.Bengali or InitialScript.Gujarati)
        {
            int nextIdx = firstRune.Utf16SequenceLength;
            if (nextIdx < word.Length && !IsIndicVowelSign(word[0], script) && IsIndicVowelSign(word[nextIdx], script))
            {
                initial = word.Substring(0, nextIdx + 1);
                return true;
            }
            initial = firstRune.ToString();
            return true;
        }

        initial = firstRune.ToString().ToUpper(CultureInfo.CurrentCulture);
        return true;
    }

    private static bool IsIndicVowelSign(char ch, InitialScript script) => script switch
    {
        InitialScript.Devanagari => ch is '\u093A' or '\u093B' or (>= '\u093E' and <= '\u094C') or '\u094E' or '\u094F' or '\u0955' or '\u0956' or '\u0957' or '\u0962' or '\u0963',
        InitialScript.Bengali => ch is (>= '\u09BE' and <= '\u09CC') or '\u09E2' or '\u09E3',
        InitialScript.Gujarati => ch is (>= '\u0ABE' and <= '\u0ACC') or '\u0AE2' or '\u0AE3',
        _ => false
    };

    private static InitialScript ClassifyScript(Rune r)
    {
        int cp = r.Value;
        if ((cp >= 0x0041 && cp <= 0x005A) || (cp >= 0x0061 && cp <= 0x007A)
            || (cp >= 0x00C0 && cp <= 0x024F && cp != 0x00D7 && cp != 0x00F7)
            || (cp >= 0x1E00 && cp <= 0x1EFF))
        {
            return InitialScript.Latin;
        }
        if ((cp >= 0x0900 && cp <= 0x0950) || (cp >= 0x0955 && cp <= 0x0963) || (cp >= 0x0966 && cp <= 0x097F) || (cp >= 0xA8E0 && cp <= 0xA8FF))
            return InitialScript.Devanagari;
        if ((cp >= 0x0A81 && cp <= 0x0AE3) || (cp >= 0x0AE6 && cp <= 0x0AFF))
            return InitialScript.Gujarati;
        if ((cp >= 0x0980 && cp <= 0x09E3) || (cp >= 0x09E6 && cp <= 0x09FE))
            return InitialScript.Bengali;
        if ((cp >= 0x0600 && cp <= 0x06FF) || (cp >= 0x0750 && cp <= 0x077F) || (cp >= 0x0870 && cp <= 0x08FF) || (cp >= 0xFB50 && cp <= 0xFDFF) || (cp >= 0xFE70 && cp <= 0xFEFC))
            return InitialScript.Arabic;
        if ((cp >= 0x0591 && cp <= 0x05F4) || (cp >= 0xFB1D && cp <= 0xFB4F))
            return InitialScript.Hebrew;
        if (cp >= 0x0E01 && cp <= 0x0E5B)
            return InitialScript.Thai;
        if ((cp >= 0x0400 && cp <= 0x052F) || (cp >= 0x1C80 && cp <= 0x1C88) || (cp >= 0x2DE0 && cp <= 0x2DFF) || (cp >= 0xA640 && cp <= 0xA69F))
            return InitialScript.Cyrillic;
        if ((cp >= 0x2E80 && cp <= 0x303B) || (cp >= 0x3400 && cp <= 0x4DBF) || (cp >= 0x4E00 && cp <= 0x9FFF) || (cp >= 0xF900 && cp <= 0xFAD9))
            return InitialScript.Han;

        return InitialScript.None;
    }

    public static string FormatRelativeTimestamp(ulong unixSeconds, DateTimeOffset nowLocal)
    {
        if (unixSeconds == 0)
        {
            return string.Empty;
        }

        DateTimeOffset dtLocal;
        try
        {
            dtLocal = DateTimeOffset.FromUnixTimeSeconds(unchecked((long)unixSeconds)).ToOffset(nowLocal.Offset);
        }
        catch (ArgumentOutOfRangeException)
        {
            return string.Empty;
        }

        DateOnly today = DateOnly.FromDateTime(nowLocal.DateTime);
        DateOnly msgDate = DateOnly.FromDateTime(dtLocal.DateTime);

        if (msgDate == today)
        {
            return dtLocal.ToString("h:mm tt", CultureInfo.InvariantCulture).ToLowerInvariant();
        }

        if (msgDate == today.AddDays(-1))
        {
            return "Yesterday";
        }

        if (msgDate >= today.AddDays(-6) && msgDate < today)
        {
            return dtLocal.ToString("dddd", CultureInfo.CurrentCulture);
        }

        return dtLocal.ToString("d", CultureInfo.CurrentCulture);
    }

    public static (string? DraftPrefix, string? SenderPrefix, PreviewMediaKind MediaKind, string PreviewText, OutboundTickState TickState) FormatPreview(ChatSummary chat)
    {
        if (!string.IsNullOrWhiteSpace(chat.DraftText))
        {
            return ("Draft: ", null, PreviewMediaKind.None, CollapseWhitespace(chat.DraftText), OutboundTickState.None);
        }

        if (!string.IsNullOrWhiteSpace(chat.LastReactionEmoji))
        {
            var (_, _, quoteLabel) = ExtractMediaPresentation(chat.LastReactionTargetType, chat.LastReactionTargetText);
            string reactionHeader;
            if (chat.LastReactionFromMe)
            {
                reactionHeader = $"You reacted {chat.LastReactionEmoji}";
            }
            else if (IsGroupJid(chat.ChatJid))
            {
                string actor = string.IsNullOrWhiteSpace(chat.LastReactionSenderName)
                    ? "Someone"
                    : chat.LastReactionSenderName.Trim();
                reactionHeader = $"{actor} reacted {chat.LastReactionEmoji}";
            }
            else
            {
                reactionHeader = $"Reacted {chat.LastReactionEmoji}";
            }

            string reactionPreview = string.IsNullOrEmpty(quoteLabel)
                ? reactionHeader
                : $"{reactionHeader} to: \"{quoteLabel}\"";
            return (null, null, PreviewMediaKind.None, reactionPreview, OutboundTickState.None);
        }

        if (chat.LastMessageIsRevoked)
        {
            string revoked = chat.LastMessageFromMe
                ? "You deleted this message"
                : "This message was deleted";
            string? revokedSenderPrefix = IsGroupJid(chat.ChatJid)
                && !chat.LastMessageFromMe
                && !string.IsNullOrWhiteSpace(chat.LastMessageSenderName)
                ? $"{chat.LastMessageSenderName.Trim()}:"
                : null;
            return (null, revokedSenderPrefix, PreviewMediaKind.Revoked, revoked, OutboundTickState.None);
        }

        var (mediaKind, label, _) = ExtractMediaPresentation(chat.LastMessageType, chat.LastMessageText);
        if (chat.LastMessageType == MessageType.Protocol)
        {
            return (null, null, mediaKind, label, OutboundTickState.None);
        }

        string? senderPrefix = IsGroupJid(chat.ChatJid)
            && (!string.IsNullOrEmpty(label) || mediaKind != PreviewMediaKind.None)
            ? (chat.LastMessageFromMe
                ? "You:"
                : (!string.IsNullOrWhiteSpace(chat.LastMessageSenderName) ? $"{chat.LastMessageSenderName.Trim()}:" : null))
            : null;

        OutboundTickState tickState = ResolveTickState(chat);
        return (null, senderPrefix, mediaKind, label, tickState);
    }

    private static (PreviewMediaKind MediaKind, string Label, string QuoteLabel) ExtractMediaPresentation(MessageType messageType, string? rawText)
    {
        string? body = string.IsNullOrWhiteSpace(rawText)
            ? null
            : CollapseWhitespace(StripInlineMarkdown(rawText));

        switch (messageType)
        {
            case MessageType.Protocol:
            {
                if (body is not null && body.StartsWith("[Voice call", StringComparison.Ordinal))
                {
                    string callLabel = FormatCallPreviewLabel(body, "Voice call");
                    return (PreviewMediaKind.VoiceCall, callLabel, callLabel);
                }
                if (body is not null && body.StartsWith("[Video call", StringComparison.Ordinal))
                {
                    string callLabel = FormatCallPreviewLabel(body, "Video call");
                    return (PreviewMediaKind.VideoCall, callLabel, callLabel);
                }
                string protoPreview = body is not null && body.StartsWith('[') && body.EndsWith(']')
                    ? string.Empty
                    : body ?? string.Empty;
                return (PreviewMediaKind.None, protoPreview, protoPreview);
            }
            case MessageType.Image:
            {
                string? cleanPhoto = StripLeadingPrefix(body, "📷");
                string label = string.IsNullOrEmpty(cleanPhoto) ? "Photo" : cleanPhoto;
                string quote = string.IsNullOrEmpty(cleanPhoto) ? "📷 Photo" : $"🖼️ {cleanPhoto}";
                return (PreviewMediaKind.Photo, label, quote);
            }
            case MessageType.Video:
            {
                string? cleanVideo = StripLeadingPrefix(body, "🎥");
                string label = string.IsNullOrEmpty(cleanVideo) ? "Video" : cleanVideo;
                return (PreviewMediaKind.Video, label, $"🎥 {label}");
            }
            case MessageType.Sticker:
                return (PreviewMediaKind.Sticker, "Sticker", "Sticker");
            case MessageType.Audio:
                if (string.Equals(body, "🎤 Voice message", StringComparison.Ordinal))
                {
                    return (PreviewMediaKind.VoiceNote, "Voice message", "🎤 Voice message");
                }
                string? cleanAudio = StripLeadingPrefix(body, "🔊") ?? StripLeadingPrefix(body, "🎤");
                string audioLabel = string.IsNullOrEmpty(cleanAudio) ? "Audio" : cleanAudio;
                return (PreviewMediaKind.Audio, audioLabel, $"🔊 {audioLabel}");
            case MessageType.Document:
            {
                string? cleanDoc = StripLeadingPrefix(body, "📄");
                string docLabel = string.IsNullOrEmpty(cleanDoc) ? "Document" : cleanDoc;
                return (PreviewMediaKind.Document, docLabel, $"📄 {docLabel}");
            }
            default:
                string textLabel = body ?? string.Empty;
                return (PreviewMediaKind.None, textLabel, textLabel);
        }
    }

    private static OutboundTickState ResolveTickState(ChatSummary chat)
    {
        if (!chat.LastMessageFromMe || chat.LastMessageType == MessageType.Unknown)
        {
            return OutboundTickState.None;
        }

        if (chat.IsSelfChat && chat.LastMessageStatus is MessageStatus.Unknown or MessageStatus.ServerAck or MessageStatus.DeliveryAck)
        {
            return OutboundTickState.DoubleBlue;
        }

        return chat.LastMessageStatus switch
        {
            MessageStatus.Read or MessageStatus.Played => OutboundTickState.DoubleBlue,
            MessageStatus.DeliveryAck => OutboundTickState.DoubleGrey,
            _ => OutboundTickState.SingleGrey
        };
    }

    private static string FormatCallPreviewLabel(string body, string defaultLabel)
    {
        string inner = body.Trim('[', ']').Trim();
        int colonIdx = inner.IndexOf(':');
        if (colonIdx > 0)
        {
            inner = inner[..colonIdx].TrimEnd();
        }
        return inner.Length > 0 ? inner : defaultLabel;
    }

    private static string? StripLeadingPrefix(string? value, string emojiPrefix)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (value.StartsWith(emojiPrefix, StringComparison.Ordinal))
        {
            string rest = value[emojiPrefix.Length..].Trim();
            return rest.Length == 0 ? null : rest;
        }

        return value;
    }

    private static string StripInlineMarkdown(string value)
    {
        if (string.IsNullOrEmpty(value) || value.IndexOfAny(['*', '~', '`']) < 0)
        {
            return value;
        }

        return InlineMarkdownRegex.Replace(value, "$2");
    }

    private static readonly Regex InlineMarkdownRegex = new(
        @"(?<![\w/])(\*|~|`)([^\s*~\n`](?:[^\n]*?[^\s*~\n`])?)\1(?![\w/])",
        RegexOptions.Compiled);

    public static int ComputeAvatarColorIndex(string chatJid)
    {
        if (string.IsNullOrWhiteSpace(chatJid))
        {
            return 0;
        }

        int atIdx = chatJid.IndexOf('@');
        string user = atIdx > 0 ? chatJid[..atIdx] : chatJid;
        int colonIdx = user.IndexOf(':');
        if (colonIdx > 0)
        {
            user = user[..colonIdx];
        }

        // Matches useWAWebDefaultProfileColors: numeric JIDs index directly by last digit (0-9).
        if (user.Length > 0 && user[^1] is >= '0' and <= '9')
        {
            return user[^1] - '0';
        }

        // Non-numeric JIDs sum lowercase MD5 hex char codes modulo 10.
        byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes(chatJid));
        string hex = Convert.ToHexStringLower(hash);
        int sum = 0;
        foreach (char c in hex)
        {
            sum += c;
        }
        return sum % 10;
    }

    private static string CollapseWhitespace(string value)
    {
        Span<char> buf = value.Length <= 256 ? stackalloc char[value.Length] : new char[value.Length];
        int len = 0;
        bool prevSpace = false;
        foreach (char c in value.AsSpan().Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace)
                {
                    buf[len++] = ' ';
                    prevSpace = true;
                }
            }
            else
            {
                buf[len++] = c;
                prevSpace = false;
            }
        }
        return new string(buf[..len]);
    }

    /// <summary>
    /// Updates <paramref name="target"/> in place to match <paramref name="nextPresentations"/>
    /// without clearing unchanged items, preserving scroll offset and avoiding list jumps.
    /// </summary>
    public static void ReconcileRows<TRow>(
        ObservableCollection<TRow> target,
        IReadOnlyList<ChatRowPresentation> nextPresentations,
        Func<TRow, ChatRowPresentation> getPresentation,
        Func<ChatRowPresentation, TRow> createRow,
        Action<TRow, ChatRowPresentation>? updateRow = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(nextPresentations);
        ArgumentNullException.ThrowIfNull(getPresentation);
        ArgumentNullException.ThrowIfNull(createRow);

        var nextJids = new HashSet<string>(nextPresentations.Count, StringComparer.Ordinal);
        foreach (ChatRowPresentation p in nextPresentations)
        {
            nextJids.Add(p.ChatJid);
        }

        // 1. Remove rows no longer present (reverse order keeps indices valid).
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!nextJids.Contains(getPresentation(target[i]).ChatJid))
            {
                target.RemoveAt(i);
            }
        }

        // 2. Track remaining JIDs in target so inserts vs moves don't scan unnecessarily.
        var existingJids = new HashSet<string>(target.Count, StringComparer.Ordinal);
        foreach (TRow row in target)
        {
            existingJids.Add(getPresentation(row).ChatJid);
        }

        // 3. Reconcile positions and update only rows whose presentation changed.
        var seen = new HashSet<string>(nextPresentations.Count, StringComparer.Ordinal);
        int writeIndex = 0;
        foreach (ChatRowPresentation next in nextPresentations)
        {
            if (!seen.Add(next.ChatJid))
            {
                continue;
            }

            if (!existingJids.Contains(next.ChatJid))
            {
                target.Insert(writeIndex, createRow(next));
                existingJids.Add(next.ChatJid);
                writeIndex++;
                continue;
            }

            if (!string.Equals(getPresentation(target[writeIndex]).ChatJid, next.ChatJid, StringComparison.Ordinal))
            {
                int currentIndex = -1;
                for (int j = writeIndex + 1; j < target.Count; j++)
                {
                    if (string.Equals(getPresentation(target[j]).ChatJid, next.ChatJid, StringComparison.Ordinal))
                    {
                        currentIndex = j;
                        break;
                    }
                }

                if (currentIndex > writeIndex)
                {
                    target.Move(currentIndex, writeIndex);
                }
            }

            if (!Equals(getPresentation(target[writeIndex]), next))
            {
                if (updateRow is not null)
                {
                    updateRow(target[writeIndex], next);
                }
                else
                {
                    target[writeIndex] = createRow(next);
                }
            }

            writeIndex++;
        }

        while (target.Count > writeIndex)
        {
            target.RemoveAt(target.Count - 1);
        }
    }
}
