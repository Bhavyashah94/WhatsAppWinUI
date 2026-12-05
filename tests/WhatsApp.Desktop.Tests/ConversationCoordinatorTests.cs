using Microsoft.VisualStudio.TestTools.UnitTesting;
using WhatsApp.Desktop.Services;
using WhatsApp.Protocol.HistorySync;

namespace WhatsApp.Desktop.Tests;

[TestClass]
public sealed class ConversationCoordinatorTests
{
    private static MessageRecord MakeMsg(
        string id,
        ulong ts,
        bool fromMe = false,
        string? senderJid = "15550101@s.whatsapp.net",
        MessageType type = MessageType.Text,
        string? text = "hello",
        MessageStatus status = MessageStatus.Read,
        bool isRevoked = false,
        bool isStarred = false,
        long? editedTs = null,
        string? quotedId = null,
        string? quotedSender = null,
        string? quotedText = null,
        string? reactionsJson = null) =>
        new(
            Id: id,
            RemoteJid: "1203630001@g.us",
            SenderJid: senderJid,
            FromMe: fromMe,
            Timestamp: ts,
            Type: type,
            Text: text,
            QuotedMessageId: quotedId,
            QuotedSenderJid: quotedSender,
            QuotedText: quotedText,
            EditedTimestamp: editedTs,
            IsRevoked: isRevoked,
            ReactionsJson: reactionsJson,
            IsStarred: isStarred,
            Status: status);

    [TestMethod]
    public void BuildTimelineEntries_InsertsDateAndUnreadDividers_AndGroupsConsecutiveMessages()
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1_700_086_400).ToLocalTime();
        ulong todayBase = unchecked((ulong)new DateTimeOffset(now.Date.AddHours(10), now.Offset).ToUnixTimeSeconds());
        ulong yesterdayBase = todayBase - 86_400;

        // Input is newest-first (as returned by GetMessagesAsync)
        MessageRecord[] newestFirst =
        [
            MakeMsg("m5", todayBase + 300, fromMe: false, senderJid: "b@lid", text: "unread 2"),
            MakeMsg("m4", todayBase + 200, fromMe: false, senderJid: "b@lid", text: "unread 1"),
            MakeMsg("m3", todayBase + 120, fromMe: false, senderJid: "a@lid", text: "today 2"),
            MakeMsg("m2", todayBase + 60, fromMe: false, senderJid: "a@lid", text: "today 1"),
            MakeMsg("m1", yesterdayBase + 60, fromMe: true, senderJid: "me@lid", text: "yesterday")
        ];

        IReadOnlyList<ConversationTimelineEntry> entries = ConversationCoordinator.BuildTimelineEntries(
            newestFirst,
            isGroup: true,
            initialUnreadCount: 2,
            now: now,
            resolveSenderName: jid => jid switch
            {
                "a@lid" => "Alice",
                "b@lid" => "Bob",
                _ => null
            });

        // Expected: Date(Yesterday), m1(Single), Date(Today), m2(Front), m3(End), Unread(2), m4(Front), m5(End)
        Assert.AreEqual(8, entries.Count);
        Assert.IsInstanceOfType<DateDividerEntry>(entries[0]);
        Assert.AreEqual("Yesterday", ((DateDividerEntry)entries[0]).Label);

        var b1 = ((MessageBubbleEntry)entries[1]).Presentation;
        Assert.AreEqual("m1", b1.MessageId);
        Assert.AreEqual(MessageBubblePosition.Single, b1.Position);
        Assert.IsTrue(b1.ShowTail);
        Assert.IsFalse(b1.ShowAuthor); // FromMe never shows author

        Assert.AreEqual("Today", ((DateDividerEntry)entries[2]).Label);

        var b2 = ((MessageBubbleEntry)entries[3]).Presentation;
        Assert.AreEqual(MessageBubblePosition.Front, b2.Position);
        Assert.IsTrue(b2.ShowTail);
        Assert.IsTrue(b2.ShowAuthor);
        Assert.AreEqual("Alice", b2.AuthorName);

        var b3 = ((MessageBubbleEntry)entries[4]).Presentation;
        Assert.AreEqual(MessageBubblePosition.End, b3.Position);
        Assert.IsFalse(b3.ShowTail);
        Assert.IsFalse(b3.ShowAuthor);

        Assert.IsInstanceOfType<UnreadDividerEntry>(entries[5]);
        Assert.AreEqual("2 unread messages", ((UnreadDividerEntry)entries[5]).Label);

        var b4 = ((MessageBubbleEntry)entries[6]).Presentation;
        Assert.AreEqual(MessageBubblePosition.Front, b4.Position);
        Assert.AreEqual("Bob", b4.AuthorName);

        var b5 = ((MessageBubbleEntry)entries[7]).Presentation;
        Assert.AreEqual(MessageBubblePosition.End, b5.Position);
    }

    [TestMethod]
    public void BuildTimelineEntries_HandlesSystemRevokedQuotesAndReactions()
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1_700_086_400).ToLocalTime();
        ulong todayBase = unchecked((ulong)new DateTimeOffset(now.Date.AddHours(12), now.Offset).ToUnixTimeSeconds());

        MessageRecord[] newestFirst =
        [
            MakeMsg("m3", todayBase + 30, fromMe: true, status: MessageStatus.DeliveryAck, isRevoked: true, text: "secret"),
            MakeMsg("m2", todayBase + 20, fromMe: false, senderJid: "a@lid", text: "reply!", quotedId: "m1", quotedSender: "me@lid", quotedText: "orig", reactionsJson: "{\"me@lid\":\"👍\",\"a@lid\":\"👍\",\"c@lid\":\"❤️\"}", editedTs: 1_700_000_000, isStarred: true),
            MakeMsg("sys", todayBase + 10, fromMe: false, type: MessageType.Protocol, text: "Messages are end-to-end encrypted")
        ];

        IReadOnlyList<ConversationTimelineEntry> entries = ConversationCoordinator.BuildTimelineEntries(
            newestFirst,
            isGroup: true,
            initialUnreadCount: 0,
            now: now,
            resolveSenderName: jid => jid == "me@lid" ? "You" : "Alice",
            ownJid: "me@lid");

        Assert.AreEqual(4, entries.Count); // Date, sys, m2, m3
        Assert.IsInstanceOfType<SystemMessageEntry>(entries[1]);
        Assert.AreEqual("Messages are end-to-end encrypted", ((SystemMessageEntry)entries[1]).Text);

        var b2 = ((MessageBubbleEntry)entries[2]).Presentation;
        Assert.IsTrue(b2.IsEdited);
        Assert.IsTrue(b2.IsStarred);
        Assert.AreEqual("You", b2.QuotedSenderName);
        Assert.AreEqual("orig", b2.QuotedPreviewText);
        Assert.AreEqual(2, b2.Reactions.Count);
        Assert.AreEqual("👍", b2.Reactions[0].Emoji);
        Assert.AreEqual(2, b2.Reactions[0].Count);
        Assert.IsTrue(b2.Reactions[0].IncludesMe);

        var b3 = ((MessageBubbleEntry)entries[3]).Presentation;
        Assert.AreEqual("You deleted this message", b3.DisplayText);
        Assert.AreEqual(OutboundTickState.None, b3.TickState);
    }

    [TestMethod]
    public void FormatHeaderSubtitle_FormatsTypingOnlineLastSeenAndGroupParticipants()
    {
        DateTimeOffset now = new(2026, 12, 5, 14, 0, 0, TimeSpan.Zero);
        long localSeenSec = new DateTimeOffset(now.ToLocalTime().Date.AddHours(9).AddMinutes(30), now.ToLocalTime().Offset).ToUnixTimeSeconds();

        Assert.AreEqual("typing...", ConversationCoordinator.FormatHeaderSubtitle(false, "composing", null, true, null, null, now));
        Assert.AreEqual("Alice is recording audio...", ConversationCoordinator.FormatHeaderSubtitle(true, "recording_audio", "Alice", null, null, null, now));
        Assert.AreEqual("online", ConversationCoordinator.FormatHeaderSubtitle(false, null, null, true, null, null, now));
        StringAssert.StartsWith(
            ConversationCoordinator.FormatHeaderSubtitle(false, null, null, false, localSeenSec, null, now),
            "last seen today at ");
        Assert.AreEqual("Alice, Bob, Charlie +2", ConversationCoordinator.FormatHeaderSubtitle(true, null, null, null, null, ["Alice", "Bob", "Charlie", "Dan", "Eve"], now));
    }

    [TestMethod]
    public void BuildTimelineEntries_CoversMidPositionQuotedAuthorOverrideCallLogAndSingularUnread()
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1_700_086_400).ToLocalTime();
        ulong todayBase = unchecked((ulong)new DateTimeOffset(now.Date.AddHours(10), now.Offset).ToUnixTimeSeconds());
        ulong yesterdayBase = todayBase - 86_400;

        MessageRecord[] newestFirst =
        [
            MakeMsg("m5", todayBase + 400, fromMe: false, senderJid: "a@lid", text: "end"),
            MakeMsg("m4", todayBase + 300, fromMe: false, senderJid: "a@lid", text: "mid-quote", quotedId: "m1", quotedText: "hi"),
            MakeMsg("m3", todayBase + 200, fromMe: false, senderJid: "a@lid", text: "front-unread"),
            MakeMsg("call", todayBase + 100, fromMe: false, senderJid: "a@lid", type: MessageType.Protocol, text: "[Voice call]"),
            MakeMsg("m1", yesterdayBase + 60, fromMe: false, senderJid: "a@lid", text: "prev-day")
        ];

        IReadOnlyList<ConversationTimelineEntry> entries = ConversationCoordinator.BuildTimelineEntries(
            newestFirst,
            isGroup: true,
            initialUnreadCount: 1,
            now: now,
            resolveSenderName: _ => "Alice");

        // Yesterday: Date, m1(Single)
        Assert.AreEqual(MessageBubblePosition.Single, ((MessageBubbleEntry)entries[1]).Presentation.Position);

        // Today: Date, call(Front, non-system), m3(End), Unread(1), m4(Mid? Wait: Unread breaks grouping before m4 -> Front!), m5(End)
        // Let's verify m4/m5 with initialUnreadCount = 1: unread is m5 (newest non-FromMe), so:
        // Today: Date, call(Front), m3(Mid), m4(End), Unread(1 unread message), m5(Single)
        var callBubble = ((MessageBubbleEntry)entries[3]).Presentation;
        Assert.AreEqual("call", callBubble.MessageId);
        Assert.AreEqual(MessageBubblePosition.Front, callBubble.Position);
        Assert.IsTrue(callBubble.ShowAuthor);

        var m3Bubble = ((MessageBubbleEntry)entries[4]).Presentation;
        Assert.AreEqual(MessageBubblePosition.Mid, m3Bubble.Position);
        Assert.IsFalse(m3Bubble.ShowAuthor);

        var m4Bubble = ((MessageBubbleEntry)entries[5]).Presentation;
        Assert.AreEqual(MessageBubblePosition.End, m4Bubble.Position);
        Assert.IsTrue(m4Bubble.ShowAuthor); // Quoted message in End still shows author

        Assert.AreEqual("1 unread message", ((UnreadDividerEntry)entries[6]).Label);
        Assert.AreEqual(MessageBubblePosition.Single, ((MessageBubbleEntry)entries[7]).Presentation.Position);
    }

    [TestMethod]
    public void ParseReactions_MatchesLegacyMeKeyAndOwnAliases()
    {
        var ownAliases = new HashSet<string>(StringComparer.Ordinal) { "15550101@s.whatsapp.net", "100001@lid" };
        IReadOnlyList<ReactionSummary> reactions = ConversationCoordinator.ParseReactions(
            "{\"me\":\"👍\",\"100001@lid\":\"❤️\",\"other@lid\":\"❤️\"}",
            ownAliases: ownAliases);

        Assert.AreEqual(2, reactions.Count);
        Assert.AreEqual("❤️", reactions[0].Emoji);
        Assert.AreEqual(2, reactions[0].Count);
        Assert.IsTrue(reactions[0].IncludesMe);
        Assert.AreEqual("👍", reactions[1].Emoji);
        Assert.AreEqual(1, reactions[1].Count);
        Assert.IsTrue(reactions[1].IncludesMe);
    }

    [TestMethod]
    public void ReconcileTimelineRows_UpdatesChangedRowsInPlaceWithoutClearingUnchangedRows()
    {
        var list = new System.Collections.ObjectModel.ObservableCollection<string> { "D:1", "M:1", "M:2" };
        int resetCount = 0;
        list.CollectionChanged += (_, args) =>
        {
            if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                resetCount++;
            }
        };

        ConversationCoordinator.ReconcileTimelineRows(
            list,
            ["D:1", "M:1", "M:2-edited", "M:3"],
            getKey: s => s.Split('-')[0],
            contentEquals: (a, b) => string.Equals(a, b, StringComparison.Ordinal));

        Assert.AreEqual(0, resetCount);
        CollectionAssert.AreEqual(new[] { "D:1", "M:1", "M:2-edited", "M:3" }, list.ToArray());
    }

    [TestMethod]
    public void BuildTimelineEntries_QuotedOwnSender_UsesYouInsteadOfDisplayName()
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1_700_086_400).ToLocalTime();
        var ownAliases = new HashSet<string>(StringComparer.Ordinal) { "919900001111@s.whatsapp.net", "123456@lid" };
        MessageRecord msg = MakeMsg(
            "m1",
            1_700_086_400,
            fromMe: true,
            quotedId: "q1",
            quotedSender: "123456@lid",
            quotedText: "original");

        IReadOnlyList<ConversationTimelineEntry> entries = ConversationCoordinator.BuildTimelineEntries(
            [msg],
            isGroup: true,
            initialUnreadCount: 0,
            now: now,
            resolveSenderName: _ => "@bhavyashah4312",
            ownAliases: ownAliases);

        MessageBubbleEntry bubble = entries.OfType<MessageBubbleEntry>().Single();
        Assert.AreEqual("You", bubble.Presentation.QuotedSenderName);
    }
}
