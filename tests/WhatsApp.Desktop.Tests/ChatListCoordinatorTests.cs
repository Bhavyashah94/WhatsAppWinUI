using System.Collections.ObjectModel;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using WhatsApp.Desktop.Services;
using WhatsApp.Protocol.HistorySync;

namespace WhatsApp.Desktop.Tests;

[TestClass]
public sealed class ChatListCoordinatorTests
{
    private static ChatSummary MakeChat(
        string jid,
        string? name = null,
        uint unreadCount = 0,
        ulong lastMsgTimestamp = 1_700_000_000,
        bool archived = false,
        bool pinned = false,
        long? muteEndTimestamp = null,
        bool isFavorite = false,
        string? draftText = null,
        long? draftTimestampMs = null,
        string? lastMessageText = null,
        MessageType lastMessageType = MessageType.Text,
        bool lastMessageFromMe = false,
        bool lastMessageIsRevoked = false) =>
        new(
            ChatJid: jid,
            Name: name,
            UnreadCount: unreadCount,
            LastMsgTimestamp: lastMsgTimestamp,
            Archived: archived,
            Pinned: pinned,
            MuteEndTimestamp: muteEndTimestamp,
            IsFavorite: isFavorite,
            DraftText: draftText,
            DraftTimestampMs: draftTimestampMs,
            LastMessageText: lastMessageText,
            LastMessageType: lastMessageType,
            LastMessageFromMe: lastMessageFromMe,
            LastMessageIsRevoked: lastMessageIsRevoked);

    [TestMethod]
    public void ComputeCounts_CountsUnreadAndGroupsExcludingArchived()
    {
        ChatSummary[] chats =
        [
            MakeChat("15550101@s.whatsapp.net", "Alice", unreadCount: 3),
            MakeChat("1203630001@g.us", "Team", unreadCount: 1),
            MakeChat("1203630002@g.us", "Book Club", unreadCount: 0),
            MakeChat("1203630003@g.us", "Old Group", unreadCount: 9, archived: true),
            MakeChat("15550102@s.whatsapp.net", "Bob", unreadCount: 2, archived: true),
            MakeChat("15550103@s.whatsapp.net", "Read Archived", unreadCount: 0, archived: true),
        ];

        ChatSidebarCounts counts = ChatListCoordinator.ComputeCounts(chats);

        Assert.AreEqual(2, counts.UnreadChats);
        Assert.AreEqual(1, counts.UnreadGroupsCount);
        Assert.AreEqual(3, counts.ArchivedCount);
        Assert.AreEqual(2, counts.UnreadArchivedCount);
    }

    [TestMethod]
    public void FilterAndSortChats_RespectsFiltersPinnedDraftTimestampsAndSearch()
    {
        ChatSummary pinnedOlder = MakeChat("15550101@s.whatsapp.net", "Pinned Pal", lastMsgTimestamp: 100, pinned: true);
        ChatSummary draftNewer = MakeChat("15550102@s.whatsapp.net", "Draft Buddy", lastMsgTimestamp: 200, draftText: "unsent", draftTimestampMs: 900_000, isFavorite: true);
        ChatSummary unreadGroup = MakeChat("1203630001@g.us", "Dev Group", unreadCount: 4, lastMsgTimestamp: 500, lastMessageText: "deploy ready");
        ChatSummary archivedPinned = MakeChat("15550103@s.whatsapp.net", "Archived VIP", unreadCount: 2, lastMsgTimestamp: 300, archived: true, pinned: true);
        ChatSummary archivedNewer = MakeChat("15550104@s.whatsapp.net", "Archived Recent", lastMsgTimestamp: 800, archived: true, pinned: false, lastMessageText: "secret needle");
        ChatSummary ftsOnlyChat = MakeChat("15550105@s.whatsapp.net", "Charlie", lastMsgTimestamp: 400, lastMessageText: "hi");

        ChatSummary[] all = [draftNewer, unreadGroup, pinnedOlder, archivedPinned, archivedNewer, ftsOnlyChat];

        IReadOnlyList<ChatSummary> allVisible = ChatListCoordinator.FilterAndSortChats(all, ChatListFilter.All);
        CollectionAssert.AreEqual(
            new[] { pinnedOlder.ChatJid, draftNewer.ChatJid, unreadGroup.ChatJid, ftsOnlyChat.ChatJid },
            allVisible.Select(c => c.ChatJid).ToArray());

        IReadOnlyList<ChatSummary> unreadVisible = ChatListCoordinator.FilterAndSortChats(all, ChatListFilter.Unread);
        CollectionAssert.AreEqual(new[] { unreadGroup.ChatJid }, unreadVisible.Select(c => c.ChatJid).ToArray());

        IReadOnlyList<ChatSummary> favoritesVisible = ChatListCoordinator.FilterAndSortChats(all, ChatListFilter.Favorites);
        CollectionAssert.AreEqual(new[] { draftNewer.ChatJid }, favoritesVisible.Select(c => c.ChatJid).ToArray());

        IReadOnlyList<ChatSummary> groupsVisible = ChatListCoordinator.FilterAndSortChats(all, ChatListFilter.Groups);
        CollectionAssert.AreEqual(new[] { unreadGroup.ChatJid }, groupsVisible.Select(c => c.ChatJid).ToArray());

        // Archived list sorts by timestamp without pinned priority
        IReadOnlyList<ChatSummary> archivedVisible = ChatListCoordinator.FilterAndSortChats(all, ChatListFilter.Archived);
        CollectionAssert.AreEqual(new[] { archivedNewer.ChatJid, archivedPinned.ChatJid }, archivedVisible.Select(c => c.ChatJid).ToArray());

        // Searching in All includes archived chats and FTS-matched JIDs
        var ftsHits = new HashSet<string>(StringComparer.Ordinal) { ftsOnlyChat.ChatJid };
        IReadOnlyList<ChatSummary> searchHits = ChatListCoordinator.FilterAndSortChats(all, ChatListFilter.All, "needle", ftsHits);
        CollectionAssert.AreEqual(new[] { archivedNewer.ChatJid, ftsOnlyChat.ChatJid }, searchHits.Select(c => c.ChatJid).ToArray());
    }

    [TestMethod]
    public void FormatRelativeTimestamp_HandlesTodayYesterdayWeekdayAndOlder()
    {
        var now = new DateTimeOffset(2026, 11, 28, 15, 30, 0, TimeSpan.FromHours(5.5));
        ulong todaySec = (ulong)new DateTimeOffset(2026, 11, 28, 9, 15, 0, TimeSpan.FromHours(5.5)).ToUnixTimeSeconds();
        ulong yesterdaySec = (ulong)new DateTimeOffset(2026, 11, 27, 20, 0, 0, TimeSpan.FromHours(5.5)).ToUnixTimeSeconds();
        ulong threeDaysAgoSec = (ulong)new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.FromHours(5.5)).ToUnixTimeSeconds();
        ulong olderSec = (ulong)new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.FromHours(5.5)).ToUnixTimeSeconds();

        Assert.AreEqual(string.Empty, ChatListCoordinator.FormatRelativeTimestamp(0, now));
        Assert.AreEqual(
            DateTimeOffset.FromUnixTimeSeconds((long)todaySec).ToLocalTime().ToString("h:mm tt", CultureInfo.InvariantCulture).ToLowerInvariant(),
            ChatListCoordinator.FormatRelativeTimestamp(todaySec, now));
        Assert.AreEqual("Yesterday", ChatListCoordinator.FormatRelativeTimestamp(yesterdaySec, now));
        Assert.AreEqual(
            DateTimeOffset.FromUnixTimeSeconds((long)threeDaysAgoSec).ToOffset(now.Offset).ToString("dddd", CultureInfo.CurrentCulture),
            ChatListCoordinator.FormatRelativeTimestamp(threeDaysAgoSec, now));
        Assert.AreEqual(
            DateTimeOffset.FromUnixTimeSeconds((long)olderSec).ToOffset(now.Offset).ToString("d", CultureInfo.CurrentCulture),
            ChatListCoordinator.FormatRelativeTimestamp(olderSec, now));
    }

    [TestMethod]
    public void FormatDisplayName_And_GetInitials_HandleFallbackAndNamedChats()
    {
        Assert.AreEqual("+15550100101", ChatListCoordinator.FormatDisplayName("15550100101:4@s.whatsapp.net", null));
        Assert.AreEqual("Group chat", ChatListCoordinator.FormatDisplayName("1203630001@g.us", "   "));
        Assert.AreEqual("Alice Bob", ChatListCoordinator.FormatDisplayName("15550100101@s.whatsapp.net", "  Alice Bob  "));
        Assert.AreEqual("@alexmercer (You)", ChatListCoordinator.FormatDisplayName("100000000000001@lid", "@alexmercer", isSelfChat: true));

        Assert.AreEqual("AB", ChatListCoordinator.GetInitials("Alice Bob", isGroup: false));
        Assert.AreEqual("C", ChatListCoordinator.GetInitials("charlie", isGroup: false));
        Assert.AreEqual(string.Empty, ChatListCoordinator.GetInitials("+15550100101", isGroup: false));
        Assert.AreEqual(string.Empty, ChatListCoordinator.GetInitials("@alexmercer", isGroup: false));
        Assert.AreEqual(string.Empty, ChatListCoordinator.GetInitials("Group chat", isGroup: true));
        Assert.AreEqual(string.Empty, ChatListCoordinator.GetInitials("Weekend Hiking Group", isGroup: true));

        // Indic single-initial rule + mixed-script second-initial drop (matching WAWebInitialsFromNameUtils)
        Assert.AreEqual("अ", ChatListCoordinator.GetInitials("अजय शर्मा", isGroup: false));
        Assert.AreEqual("A", ChatListCoordinator.GetInitials("Alice शर्मा", isGroup: false));
        Assert.AreEqual("张伟", ChatListCoordinator.GetInitials("张伟", isGroup: false));

        // Syncd FirstName split + pushname single-initial behavior (matching WAWebInitialsFromNameUtils)
        Assert.AreEqual("AT", ChatListCoordinator.GetInitials("Alice lee TEAM", isGroup: false, firstName: "Alice lee", hasAddressBookName: true));
        Assert.AreEqual("S", ChatListCoordinator.GetInitials("samir patel TEAM", isGroup: false, firstName: "samir patel TEAM", hasAddressBookName: true));
        Assert.AreEqual("S", ChatListCoordinator.GetInitials("Synthetic Bot", isGroup: false, firstName: null, hasAddressBookName: false));
        Assert.AreEqual("AT", ChatListCoordinator.GetInitials("Alice lee TEAM", isGroup: false, firstName: null, hasAddressBookName: true));

        Assert.AreEqual(
            "AT",
            ChatListCoordinator.ToRowPresentation(
                MakeChat("100000000000006@lid", "Alice lee TEAM") with { FirstName = "Alice lee", HasAddressBookName = true }).Initials);
        Assert.AreEqual(
            "S",
            ChatListCoordinator.ToRowPresentation(
                MakeChat("100000000000003@lid", "samir patel TEAM") with { FirstName = "samir patel TEAM", HasAddressBookName = true }).Initials);
        Assert.AreEqual(
            "S",
            ChatListCoordinator.ToRowPresentation(
                MakeChat("13135550002@s.whatsapp.net", "Synthetic Bot") with { HasAddressBookName = false }).Initials);

        // Last-digit JID color mapping (matching useWAWebDefaultProfileColors: LID takes precedence over PN)
        Assert.AreEqual(6, ChatListCoordinator.ToRowPresentation(MakeChat("100000000000006@lid", "Alice")).AvatarColorIndex);
        Assert.AreEqual(3, ChatListCoordinator.ToRowPresentation(MakeChat("100000000000003@lid", "Samir")).AvatarColorIndex);
        Assert.AreEqual(3, ChatListCoordinator.ToRowPresentation(MakeChat("15550100004@s.whatsapp.net", "samir patel TEAM") with { ColorJid = "100000000000003@lid" }).AvatarColorIndex);
        Assert.AreEqual(2, ChatListCoordinator.ToRowPresentation(MakeChat("15550100002:75@s.whatsapp.net", "Self")).AvatarColorIndex);
    }

    [TestMethod]
    public void FormatPreview_FormatsDraftRevokedMediaAndTicks()
    {
        (string? dPrefix, string? dSender, PreviewMediaKind dMedia, string dPreview, OutboundTickState dTick) = ChatListCoordinator.FormatPreview(
            MakeChat("1@s.whatsapp.net", draftText: "hello\n  world", lastMessageText: "old", lastMessageFromMe: true));
        Assert.AreEqual("Draft: ", dPrefix);
        Assert.IsNull(dSender);
        Assert.AreEqual(PreviewMediaKind.None, dMedia);
        Assert.AreEqual("hello world", dPreview);
        Assert.AreEqual(OutboundTickState.None, dTick);

        (string? rMePrefix, string? rMeSender, PreviewMediaKind rMeMedia, string rMeText, OutboundTickState rMeTick) = ChatListCoordinator.FormatPreview(
            MakeChat("1@s.whatsapp.net", lastMessageFromMe: true, lastMessageIsRevoked: true));
        Assert.IsNull(rMePrefix);
        Assert.IsNull(rMeSender);
        Assert.AreEqual(PreviewMediaKind.Revoked, rMeMedia);
        Assert.AreEqual("You deleted this message", rMeText);
        Assert.AreEqual(OutboundTickState.None, rMeTick);

        (_, _, PreviewMediaKind rPeerMedia, string rPeerText, OutboundTickState rPeerTick) = ChatListCoordinator.FormatPreview(
            MakeChat("1@s.whatsapp.net", lastMessageFromMe: false, lastMessageIsRevoked: true));
        Assert.AreEqual(PreviewMediaKind.Revoked, rPeerMedia);
        Assert.AreEqual("This message was deleted", rPeerText);
        Assert.AreEqual(OutboundTickState.None, rPeerTick);

        (_, _, PreviewMediaKind photoMedia, string photoText, OutboundTickState photoTick) = ChatListCoordinator.FormatPreview(
            MakeChat("1@s.whatsapp.net", lastMessageType: MessageType.Image, lastMessageText: "Sunset", lastMessageFromMe: true) with { LastMessageStatus = MessageStatus.DeliveryAck });
        Assert.AreEqual(PreviewMediaKind.Photo, photoMedia);
        Assert.AreEqual("Sunset", photoText);
        Assert.AreEqual(OutboundTickState.DoubleGrey, photoTick);

        (_, _, PreviewMediaKind stickerMedia, string stickerText, _) = ChatListCoordinator.FormatPreview(
            MakeChat("1@s.whatsapp.net", lastMessageType: MessageType.Sticker));
        Assert.AreEqual(PreviewMediaKind.Sticker, stickerMedia);
        Assert.AreEqual("Sticker", stickerText);

        (_, _, PreviewMediaKind audioMedia, string audioText, _) = ChatListCoordinator.FormatPreview(
            MakeChat("1@s.whatsapp.net", lastMessageType: MessageType.Audio));
        Assert.AreEqual(PreviewMediaKind.Audio, audioMedia);
        Assert.AreEqual("Audio", audioText);

        (_, _, PreviewMediaKind voiceMedia, string voiceText, _) = ChatListCoordinator.FormatPreview(
            MakeChat("1@s.whatsapp.net", lastMessageType: MessageType.Audio, lastMessageText: "🎤 Voice message"));
        Assert.AreEqual(PreviewMediaKind.VoiceNote, voiceMedia);
        Assert.AreEqual("Voice message", voiceText);

        (_, _, PreviewMediaKind docMedia, string docText, OutboundTickState docTick) = ChatListCoordinator.FormatPreview(
            MakeChat("100000000000001@lid", lastMessageType: MessageType.Document, lastMessageText: "📄 Report.pdf", lastMessageFromMe: true) with { IsSelfChat = true });
        Assert.AreEqual(PreviewMediaKind.Document, docMedia);
        Assert.AreEqual("Report.pdf", docText);
        Assert.AreEqual(OutboundTickState.DoubleBlue, docTick);

        (_, string? grpSender, PreviewMediaKind grpDocMedia, string grpDocText, _) = ChatListCoordinator.FormatPreview(
            MakeChat("120363000000000002@g.us", lastMessageType: MessageType.Document, lastMessageText: "📄 Report.pdf", lastMessageFromMe: false) with { LastMessageSenderName = "Casey" });
        Assert.AreEqual("Casey:", grpSender);
        Assert.AreEqual(PreviewMediaKind.Document, grpDocMedia);
        Assert.AreEqual("Report.pdf", grpDocText);

        (_, _, PreviewMediaKind docEmptyMedia, string docEmptyText, _) = ChatListCoordinator.FormatPreview(
            MakeChat("1@s.whatsapp.net", lastMessageType: MessageType.Document, lastMessageText: "📄 Document"));
        Assert.AreEqual(PreviewMediaKind.Document, docEmptyMedia);
        Assert.AreEqual("Document", docEmptyText);

        (_, _, _, string stubText, OutboundTickState stubTick) = ChatListCoordinator.FormatPreview(
            MakeChat("1@s.whatsapp.net", lastMessageType: MessageType.Protocol, lastMessageText: "[E2EEncrypted]", lastMessageFromMe: true));
        Assert.AreEqual(string.Empty, stubText);
        Assert.AreEqual(OutboundTickState.None, stubTick);

        (_, _, _, string callText, OutboundTickState callTick) = ChatListCoordinator.FormatPreview(
            MakeChat("1@s.whatsapp.net", lastMessageType: MessageType.Protocol, lastMessageText: "[Voice call: Connected]", lastMessageFromMe: true));
        Assert.AreEqual("Voice call", callText);
        Assert.AreEqual(OutboundTickState.None, callTick);
    }

    [TestMethod]
    public void IsMuted_EvaluatesPermanentAndExpiringMutes()
    {
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        long nowSec = now.ToUnixTimeSeconds();

        Assert.IsFalse(ChatListCoordinator.IsMuted(null, now));
        Assert.IsFalse(ChatListCoordinator.IsMuted(0, now));
        Assert.IsFalse(ChatListCoordinator.IsMuted(nowSec - 10, now));
        Assert.IsTrue(ChatListCoordinator.IsMuted(-1, now));
        Assert.IsTrue(ChatListCoordinator.IsMuted(nowSec + 60, now));
        Assert.IsTrue(ChatListCoordinator.IsMuted((nowSec + 60) * 1000L, now));
        Assert.IsFalse(ChatListCoordinator.IsMuted((nowSec - 10) * 1000L, now));
    }

    [TestMethod]
    public void ReconcileRows_SkipsNoOpUpdatesAndMinimallyAppliesInsertsMovesAndReplacements()
    {
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        ChatRowPresentation a = ChatListCoordinator.ToRowPresentation(MakeChat("a@s.whatsapp.net", "Alice", lastMsgTimestamp: 300), now);
        ChatRowPresentation b = ChatListCoordinator.ToRowPresentation(MakeChat("b@s.whatsapp.net", "Bob", lastMsgTimestamp: 200), now);
        ChatRowPresentation c = ChatListCoordinator.ToRowPresentation(MakeChat("c@s.whatsapp.net", "Charlie", lastMsgTimestamp: 100), now);

        var rows = new ObservableCollection<ChatRowPresentation> { a, b, c };
        int events = 0;
        rows.CollectionChanged += (_, _) => events++;

        // Identical list: 0 CollectionChanged events!
        ChatListCoordinator.ReconcileRows(rows, [a, b, c], static x => x, static x => x);
        Assert.AreEqual(0, events);

        // Append D at the end: only 1 Add event, A/B/C stay untouched.
        ChatRowPresentation d = ChatListCoordinator.ToRowPresentation(MakeChat("d@s.whatsapp.net", "Dana", lastMsgTimestamp: 50), now);
        ChatListCoordinator.ReconcileRows(rows, [a, b, c, d], static x => x, static x => x);
        Assert.AreEqual(1, events);
        CollectionAssert.AreEqual(new[] { a, b, c, d }, rows.ToArray());

        // Move B to top with updated unread count and drop C: no full reset.
        events = 0;
        ChatRowPresentation bUpdated = ChatListCoordinator.ToRowPresentation(MakeChat("b@s.whatsapp.net", "Bob", unreadCount: 2, lastMsgTimestamp: 400), now);
        ChatListCoordinator.ReconcileRows(rows, [bUpdated, a, d], static x => x, static x => x);
        Assert.IsTrue(events > 0 && events <= 3);
        CollectionAssert.AreEqual(new[] { bUpdated, a, d }, rows.ToArray());
    }

    private sealed class MutableTestRow(ChatRowPresentation presentation)
    {
        public ChatRowPresentation Presentation { get; set; } = presentation;
    }

    [TestMethod]
    public void ReconcileRows_WithUpdateRow_UpdatesInPlaceWithoutCollectionChanged()
    {
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        ChatRowPresentation a = ChatListCoordinator.ToRowPresentation(MakeChat("a@s.whatsapp.net", "Alice", lastMsgTimestamp: 300), now);
        var rowA = new MutableTestRow(a);
        var rows = new ObservableCollection<MutableTestRow> { rowA };
        int events = 0;
        rows.CollectionChanged += (_, _) => events++;

        ChatRowPresentation aUpdated = ChatListCoordinator.ToRowPresentation(MakeChat("a@s.whatsapp.net", "Alice", unreadCount: 1, lastMsgTimestamp: 350), now);
        ChatListCoordinator.ReconcileRows(
            rows,
            [aUpdated],
            static r => r.Presentation,
            static p => new MutableTestRow(p),
            static (r, p) => r.Presentation = p);

        Assert.AreEqual(0, events);
        Assert.AreSame(rowA, rows[0]);
        Assert.AreEqual(aUpdated, rows[0].Presentation);
    }

    [TestMethod]
    public void CanPinChat_EnforcesThreeActivePinnedChatLimit()
    {
        ChatSummary[] chats =
        [
            MakeChat("p1@s.whatsapp.net", pinned: true),
            MakeChat("p2@s.whatsapp.net", pinned: true),
            MakeChat("p3@s.whatsapp.net", pinned: true),
            MakeChat("arch@s.whatsapp.net", pinned: true, archived: true),
            MakeChat("u1@s.whatsapp.net", pinned: false),
        ];

        Assert.IsFalse(ChatListCoordinator.CanPinChat(chats, "u1@s.whatsapp.net", out int count));
        Assert.AreEqual(3, count);
        Assert.IsTrue(ChatListCoordinator.CanPinChat(chats, "p1@s.whatsapp.net", out _));

        ChatSummary[] twoPinned =
        [
            MakeChat("p1@s.whatsapp.net", pinned: true),
            MakeChat("p2@s.whatsapp.net", pinned: true),
            MakeChat("arch@s.whatsapp.net", pinned: true, archived: true),
            MakeChat("u1@s.whatsapp.net", pinned: false),
        ];
        Assert.IsTrue(ChatListCoordinator.CanPinChat(twoPinned, "u1@s.whatsapp.net", out int twoCount));
        Assert.AreEqual(2, twoCount);
    }

    [TestMethod]
    public void NeedsDisplayNameResolution_DetectsPhoneAndLidFallbacksOnly()
    {
        Assert.IsTrue(ChatListCoordinator.NeedsDisplayNameResolution("100000000000006@lid", "+15550100006"));
        Assert.IsTrue(ChatListCoordinator.NeedsDisplayNameResolution("100000000000001@lid", "100000000000001"));
        Assert.IsTrue(ChatListCoordinator.NeedsDisplayNameResolution("15550100001@s.whatsapp.net", "+15550100001"));
        Assert.IsFalse(ChatListCoordinator.NeedsDisplayNameResolution("100000000000006@lid", "Dana Kim"));
        Assert.IsFalse(ChatListCoordinator.NeedsDisplayNameResolution("1203630001@g.us", "Reading Club"));
    }

    [TestMethod]
    public void FormatPreview_HandlesMarkdownStrippingGroupYouPrefixAndReactions()
    {
        (_, _, _, string mdPreview, _) = ChatListCoordinator.FormatPreview(
            MakeChat("1@s.whatsapp.net", lastMessageType: MessageType.Image, lastMessageText: "*Sample Alert!* `DOC101_Notes` ~old~"));
        Assert.AreEqual("Sample Alert! DOC101_Notes old", mdPreview);

        (_, string? ownGrpSender, _, string ownGrpPreview, OutboundTickState ownGrpTick) = ChatListCoordinator.FormatPreview(
            MakeChat("120363000000000001@g.us", lastMessageText: "sounds good, let us check", lastMessageFromMe: true) with { LastMessageStatus = MessageStatus.DeliveryAck });
        Assert.AreEqual("You:", ownGrpSender);
        Assert.AreEqual("sounds good, let us check", ownGrpPreview);
        Assert.AreEqual(OutboundTickState.DoubleGrey, ownGrpTick);

        (string? rxDraft, string? rxSender, PreviewMediaKind rxMedia, string rxImgPreview, OutboundTickState rxTick) = ChatListCoordinator.FormatPreview(
            MakeChat("120363000000000001@g.us", lastMessageType: MessageType.Image, lastMessageText: "running late today") with
            {
                LastReactionEmoji = "😂",
                LastReactionFromMe = true,
                LastReactionTargetType = MessageType.Image,
                LastReactionTargetText = "running late today"
            });
        Assert.IsNull(rxDraft);
        Assert.IsNull(rxSender);
        Assert.AreEqual(PreviewMediaKind.None, rxMedia);
        Assert.AreEqual("You reacted 😂 to: \"🖼️ running late today\"", rxImgPreview);
        Assert.AreEqual(OutboundTickState.None, rxTick);

        (_, _, _, string rxPeerText, _) = ChatListCoordinator.FormatPreview(
            MakeChat("120363000000000002@g.us", lastMessageText: "coffee break soon", lastMessageFromMe: true) with
            {
                LastReactionEmoji = "❤️",
                LastReactionFromMe = false,
                LastReactionSenderName = "Casey",
                LastReactionTargetType = MessageType.Text,
                LastReactionTargetText = "*coffee* break soon"
            });
        Assert.AreEqual("Casey reacted ❤️ to: \"coffee break soon\"", rxPeerText);
    }

    [TestMethod]
    public void FilterAndSort_OrdersPinnedChatsByPinnedTimestampDescending()
    {
        ChatSummary[] chats =
        [
            MakeChat("bharat@s.whatsapp.net", "Bharat Shah", pinned: true, lastMsgTimestamp: 300) with { PinnedTimestamp = 100 },
            MakeChat("meena@s.whatsapp.net", "Meena Shah", pinned: true, lastMsgTimestamp: 200) with { PinnedTimestamp = 200 },
            MakeChat("self@s.whatsapp.net", "You", pinned: true, lastMsgTimestamp: 100) with { PinnedTimestamp = 300 },
            MakeChat("other@s.whatsapp.net", "Other", pinned: false, lastMsgTimestamp: 999),
        ];

        IReadOnlyList<ChatSummary> sorted = ChatListCoordinator.FilterAndSortChats(chats, ChatListFilter.All, string.Empty);

        CollectionAssert.AreEqual(
            new[] { "self@s.whatsapp.net", "meena@s.whatsapp.net", "bharat@s.whatsapp.net", "other@s.whatsapp.net" },
            sorted.Select(c => c.ChatJid).ToArray());
    }

    [TestMethod]
    public void FilterAndSort_PinnedEqualTimestampTiebreaksByJidAndIgnoresWhitespaceDraft()
    {
        ChatSummary[] chats =
        [
            MakeChat("b@s.whatsapp.net", "B", pinned: true, lastMsgTimestamp: 999) with { PinnedTimestamp = 100 },
            MakeChat("a@s.whatsapp.net", "A", pinned: true, lastMsgTimestamp: 100) with { PinnedTimestamp = 100 },
            MakeChat("ws@s.whatsapp.net", "WS", lastMsgTimestamp: 200, draftText: "   ", draftTimestampMs: 900_000),
            MakeChat("msg@s.whatsapp.net", "Msg", lastMsgTimestamp: 300),
        ];

        IReadOnlyList<ChatSummary> sorted = ChatListCoordinator.FilterAndSortChats(chats, ChatListFilter.All);

        CollectionAssert.AreEqual(
            new[] { "a@s.whatsapp.net", "b@s.whatsapp.net", "msg@s.whatsapp.net", "ws@s.whatsapp.net" },
            sorted.Select(c => c.ChatJid).ToArray());
    }

    [TestMethod]
    public void FormatPreview_FormatsPeerReactionWithoutActorInOneOnOneChat()
    {
        (_, _, _, string directRx, _) = ChatListCoordinator.FormatPreview(
            MakeChat("15550101@s.whatsapp.net", "Alice") with
            {
                LastReactionEmoji = "👍",
                LastReactionFromMe = false,
                LastReactionSenderName = "Alice",
                LastReactionTargetType = MessageType.Text,
                LastReactionTargetText = "see you at 5"
            });
        Assert.AreEqual("Reacted 👍 to: \"see you at 5\"", directRx);

        (_, _, _, string directRxNoTarget, _) = ChatListCoordinator.FormatPreview(
            MakeChat("15550101@s.whatsapp.net", "Alice") with
            {
                LastReactionEmoji = "🔥",
                LastReactionFromMe = false,
                LastReactionSenderName = "Alice"
            });
        Assert.AreEqual("Reacted 🔥", directRxNoTarget);
    }

    [TestMethod]
    public void ToRowPresentation_ExposesCommunityMetadata_UnreadMentions_And_CallMediaKinds()
    {
        var now = new DateTimeOffset(2026, 12, 5, 13, 0, 0, TimeSpan.Zero);
        ChatRowPresentation voiceCallRow = ChatListCoordinator.ToRowPresentation(
            MakeChat("15550102@s.whatsapp.net", "Sagar", lastMsgTimestamp: 1_796_400_000) with
            {
                LastMessageType = MessageType.Protocol,
                LastMessageText = "[Voice call (3)]"
            },
            now);
        Assert.AreEqual(PreviewMediaKind.VoiceCall, voiceCallRow.MediaKind);
        Assert.AreEqual("Voice call (3)", voiceCallRow.PreviewText);

        ChatRowPresentation videoCallRow = ChatListCoordinator.ToRowPresentation(
            MakeChat("15550103@s.whatsapp.net", "Alex", lastMsgTimestamp: 1_796_400_000) with
            {
                LastMessageType = MessageType.Protocol,
                LastMessageText = "[Video call]"
            },
            now);
        Assert.AreEqual(PreviewMediaKind.VideoCall, videoCallRow.MediaKind);
        Assert.AreEqual("Video call", videoCallRow.PreviewText);

        ChatRowPresentation communityRow = ChatListCoordinator.ToRowPresentation(
            MakeChat("120363046453356280@g.us", "Perfecting Youth Session", unreadCount: 3, lastMsgTimestamp: 1_796_400_000) with
            {
                UnreadMentionCount = 2,
                ParentGroupJid = "120363029568582312@g.us",
                ParentGroupName = "PYS Community",
                IsParentGroup = false
            },
            now);
        Assert.AreEqual(2u, communityRow.UnreadMentionCount);
        Assert.AreEqual("120363029568582312@g.us", communityRow.ParentGroupJid);
        Assert.AreEqual("PYS Community", communityRow.ParentGroupName);
        Assert.IsFalse(communityRow.IsParentGroup);

        (_, string? revokedSender, PreviewMediaKind revokedKind, string revokedText, _) = ChatListCoordinator.FormatPreview(
            MakeChat("120363424272758447@g.us", "BE T&P INFT 2026-27") with
            {
                LastMessageIsRevoked = true,
                LastMessageFromMe = false,
                LastMessageSenderName = "Tejal"
            });
        Assert.AreEqual("Tejal:", revokedSender);
        Assert.AreEqual(PreviewMediaKind.Revoked, revokedKind);
        Assert.AreEqual("This message was deleted", revokedText);
    }

    [TestMethod]
    public void FilterAndSort_LabelFilterMatchesOnlyNonArchivedLabelChatsAndSupportsSearch()
    {
        ChatSummary[] chats =
        [
            MakeChat("111@s.whatsapp.net", "Work Alice", lastMsgTimestamp: 300),
            MakeChat("222@s.whatsapp.net", "Personal Bob", lastMsgTimestamp: 200),
            MakeChat("333@s.whatsapp.net", "Archived Work", archived: true, lastMsgTimestamp: 400),
        ];

        var labelJids = new HashSet<string>(StringComparer.Ordinal) { "111@s.whatsapp.net", "333@s.whatsapp.net" };

        IReadOnlyList<ChatSummary> labelFiltered = ChatListCoordinator.FilterAndSortChats(
            chats,
            ChatListFilter.Label,
            labelMatchedChatJids: labelJids);
        CollectionAssert.AreEqual(new[] { "111@s.whatsapp.net" }, labelFiltered.Select(c => c.ChatJid).ToArray());

        IReadOnlyList<ChatSummary> labelSearch = ChatListCoordinator.FilterAndSortChats(
            chats,
            ChatListFilter.Label,
            searchQuery: "Bob",
            labelMatchedChatJids: labelJids);
        Assert.AreEqual(0, labelSearch.Count);
    }

    [TestMethod]
    public void FilterAndSortChats_CommunitiesMatchesParentAndSubgroupChatsExcludingArchivedAndRegularGroups()
    {
        ChatSummary[] chats =
        [
            MakeChat("15550101@s.whatsapp.net", "Alice", unreadCount: 1),
            MakeChat("1203630001@g.us", "Regular Group", unreadCount: 2),
            MakeChat("1203630002@g.us", "Parent Community", unreadCount: 1) with { IsParentGroup = true },
            MakeChat("1203630003@g.us", "Community Subgroup", unreadCount: 3) with { ParentGroupJid = "1203630002@g.us" },
            MakeChat("1203630004@g.us", "Read Subgroup", unreadCount: 0) with { ParentGroupJid = "1203630002@g.us" },
            MakeChat("1203630005@g.us", "Archived Subgroup", unreadCount: 4, archived: true) with { ParentGroupJid = "1203630002@g.us" }
        ];

        IReadOnlyList<ChatSummary> communityChats = ChatListCoordinator.FilterAndSortChats(chats, ChatListFilter.Communities);
        Assert.AreEqual(2, communityChats.Count);
        CollectionAssert.AreEquivalent(
            new[] { "1203630003@g.us", "1203630004@g.us" },
            communityChats.Select(c => c.ChatJid).ToArray());

        ChatSidebarCounts counts = ChatListCoordinator.ComputeCounts(chats);
        Assert.AreEqual(1, counts.UnreadCommunitiesCount);
    }

    [TestMethod]
    public void ChatListParity_ExcludesParentGroupsAndBroadcasts_ComputesLabelAndFavoriteCounts_AndSearchesArchived()
    {
        ChatSummary[] chats =
        [
            MakeChat("15550101@s.whatsapp.net", "Fav Alice", unreadCount: 2, isFavorite: true),
            MakeChat("15550102@s.whatsapp.net", "Archived Fav", unreadCount: 1, archived: true, isFavorite: true),
            MakeChat("1203630001@g.us", "Parent Community", unreadCount: 3) with { IsParentGroup = true },
            MakeChat("1203630002@g.us", "Subgroup", unreadCount: 1) with { ParentGroupJid = "1203630001@g.us" },
            MakeChat("15550101-1700000000@broadcast", "Broadcast List", unreadCount: 5)
        ];

        // Parent group and @broadcast are excluded from chat list and counts
        IReadOnlyList<ChatSummary> allVisible = ChatListCoordinator.FilterAndSortChats(chats, ChatListFilter.All);
        CollectionAssert.AreEquivalent(
            new[] { "15550101@s.whatsapp.net", "1203630002@g.us" },
            allVisible.Select(c => c.ChatJid).ToArray());

        // Search under Favorites includes matching archived favorite
        IReadOnlyList<ChatSummary> favSearch = ChatListCoordinator.FilterAndSortChats(chats, ChatListFilter.Favorites, searchQuery: "Archived");
        Assert.AreEqual(1, favSearch.Count);
        Assert.AreEqual("15550102@s.whatsapp.net", favSearch[0].ChatJid);

        var labelMap = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["10"] = new HashSet<string>(["15550101@s.whatsapp.net", "15550102@s.whatsapp.net"], StringComparer.Ordinal)
        };
        ChatSidebarCounts counts = ChatListCoordinator.ComputeCounts(chats, labelMap);
        Assert.AreEqual(2, counts.UnreadChats);
        Assert.AreEqual(1, counts.UnreadFavoritesCount);
        Assert.AreEqual(1, counts.UnreadGroupsCount);
        Assert.AreEqual(1, counts.UnreadCommunitiesCount);
        Assert.AreEqual(1, counts.UnreadByLabelId?["10"]);
    }

    [TestMethod]
    public void ComputeTrailingRefreshDelayMs_CoalescesBurstsWithMaxWaitAndImmediateFlush()
    {
        long burstStart = 0;

        // First non-immediate event in realtime starts a 100ms trailing window (not 0ms leading edge).
        int d1 = ChatListCoordinator.ComputeTrailingRefreshDelayMs(false, false, nowMs: 1000, ref burstStart);
        Assert.AreEqual(ChatListCoordinator.RealtimeRefreshDebounceMs, d1);
        Assert.AreEqual(1000L, burstStart);

        // Subsequent event 40ms later shrinks remaining max-wait to 60ms.
        int d2 = ChatListCoordinator.ComputeTrailingRefreshDelayMs(false, false, nowMs: 1040, ref burstStart);
        Assert.AreEqual(60, d2);

        // Once max-wait (100ms) is reached, it flushes immediately and resets burstStart.
        int d3 = ChatListCoordinator.ComputeTrailingRefreshDelayMs(false, false, nowMs: 1100, ref burstStart);
        Assert.AreEqual(0, d3);
        Assert.AreEqual(0L, burstStart);

        // During background/offline sync, uses 1000ms window and resets cleanly on immediate flush.
        int bg1 = ChatListCoordinator.ComputeTrailingRefreshDelayMs(false, true, nowMs: 2000, ref burstStart);
        Assert.AreEqual(ChatListCoordinator.BackgroundSyncRefreshIntervalMs, bg1);
        int bg2 = ChatListCoordinator.ComputeTrailingRefreshDelayMs(true, true, nowMs: 2100, ref burstStart);
        Assert.AreEqual(0, bg2);
        Assert.AreEqual(0L, burstStart);
    }
}
