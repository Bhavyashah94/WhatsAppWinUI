using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using WhatsApp.Protocol.Abstractions;
using WhatsApp.Protocol.AppState;
using WhatsApp.Protocol.HistorySync;
using WhatsApp.Protocol.Noise;
using WhatsApp.Protocol.Signal;
using PbHistorySyncType = global::Whatsapp.HistorySync.Types.HistorySyncType;

namespace WhatsApp.Storage.Sqlite.Tests;

[TestClass]
public sealed class SqliteHistoryStoreTests
{
    private static string CreateTempDbPath() =>
        Path.Combine(Path.GetTempPath(), $"wa_history_test_{Guid.NewGuid():N}.db");

    private static void CleanupDbFiles(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            string candidate = dbPath + suffix;
            if (File.Exists(candidate))
            {
                try { File.Delete(candidate); } catch { }
            }
        }
    }

    [TestMethod]
    public async Task UpsertBatchAsync_PersistsContactsChatsMessagesAndStitchesRanges()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            byte[] mediaKey = RandomNumberGenerator.GetBytes(32);
            byte[] fileHash = RandomNumberGenerator.GetBytes(32);
            byte[] fileEncHash = RandomNumberGenerator.GetBytes(32);

            var batch = new HistorySyncBatch(
                PbHistorySyncType.InitialBootstrap,
                ChunkOrder: 1,
                Progress: 50,
                LidMappings: [new LidPnMappingRecord("15550100101@c.us", "100000000000101@lid")],
                Pushnames: [new PushnameRecord("100000000000101@lid", "Alice")],
                InlineContacts:
                [
                    new InlineContactRecord("15550100102@s.whatsapp.net", "100000000000102@lid", "Bob Example", "Bob", "bob")
                ],
                Conversations:
                [
                    new ConversationRecord(
                        Id: "120363000000000101@g.us",
                        Name: "Project Group",
                        UnreadCount: 2,
                        LastMsgTimestamp: 1_700_000_300,
                        Archived: false,
                        Messages:
                        [
                            new MessageRecord("M1", "120363000000000101@g.us", "100000000000101@lid", false, 1_700_000_100, MessageType.Text, "First"),
                            new MessageRecord("M2", "120363000000000101@g.us", "100000000000102@lid", true, 1_700_000_200, MessageType.Sticker, null, "image/webp", "/v/t62/s.enc", mediaKey, fileHash, fileEncHash),
                            new MessageRecord("M3", "120363000000000101@g.us", "100000000000101@lid", false, 1_700_000_300, MessageType.Text, "Third")
                        ])
                ]);

            await using (var first = new SqliteBackend(dbPath))
            {
                await first.History.UpsertBatchAsync(batch);
            }

            await using var reopened = new SqliteBackend(dbPath);
            var mappings = await reopened.Protocol.LoadLidPnMappingsAsync();
            Assert.AreEqual(1, mappings.Count);
            Assert.AreEqual("15550100101@s.whatsapp.net", mappings[0].PnJid);

            var page = await reopened.History.GetMessagesAsync("120363000000000101@g.us", beforeTimestamp: null, limit: 10);
            Assert.AreEqual(3, page.Count);
            Assert.AreEqual("M3", page[0].Id);
            Assert.AreEqual("M2", page[1].Id);
            Assert.AreEqual(MessageType.Sticker, page[1].Type);
            Assert.AreEqual("image/webp", page[1].MimeType);
            CollectionAssert.AreEqual(mediaKey, page[1].MediaKey);
            CollectionAssert.AreEqual(fileHash, page[1].FileHash);
            CollectionAssert.AreEqual(fileEncHash, page[1].FileEncHash);
            Assert.AreEqual("M1", page[2].Id);

            var range = await reopened.History.GetMessageRangeAsync("120363000000000101@g.us");
            Assert.IsNotNull(range);
            Assert.AreEqual(1_700_000_100UL, range.MinTimestamp);
            Assert.AreEqual(1_700_000_300UL, range.MaxTimestamp);

            long contactsCount = await reopened.Runner.RunReadAsync(async (conn, ct) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM contacts WHERE device_id = 1;";
                return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
            });
            Assert.AreEqual(2L, contactsCount);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task SaveMessageAsync_And_GetMessagesAsync_SupportsCursorPaginationAndIdempotency()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            const string chatJid = "15550100199@s.whatsapp.net";
            await using var backend = new SqliteBackend(dbPath);

            for (ulong i = 1; i <= 5; i++)
            {
                await backend.History.SaveMessageAsync(new MessageRecord(
                    $"MSG_{i}",
                    chatJid,
                    chatJid,
                    i % 2 == 0,
                    1_700_001_000 + (i * 10),
                    MessageType.Text,
                    $"Body {i}"));
            }

            // Re-saving same (chat_jid, id) updates instead of duplicating rows
            await backend.History.SaveMessageAsync(new MessageRecord(
                "MSG_5",
                chatJid,
                chatJid,
                false,
                1_700_001_050,
                MessageType.Text,
                "Body 5 edited"));

            var page1 = await backend.History.GetMessagesAsync(chatJid, beforeTimestamp: null, limit: 2);
            Assert.AreEqual(2, page1.Count);
            Assert.AreEqual("MSG_5", page1[0].Id);
            Assert.AreEqual("Body 5 edited", page1[0].Text);
            Assert.AreEqual("MSG_4", page1[1].Id);

            var page2 = await backend.History.GetMessagesAsync(chatJid, beforeTimestamp: page1[^1].Timestamp, limit: 2);
            Assert.AreEqual(2, page2.Count);
            Assert.AreEqual("MSG_3", page2[0].Id);
            Assert.AreEqual("MSG_2", page2[1].Id);

            var page3 = await backend.History.GetMessagesAsync(chatJid, beforeTimestamp: page2[^1].Timestamp, limit: 2);
            Assert.AreEqual(1, page3.Count);
            Assert.AreEqual("MSG_1", page3[0].Id);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task UpdateMessageRangeAsync_ExpandsMonotonicallyAndIsolatesByDeviceId()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            const string chatJid = "100000000000101@lid";
            await using var dev1 = new SqliteBackend(dbPath, deviceId: 1);
            await using var dev2 = new SqliteBackend(dbPath, deviceId: 2);

            await dev1.History.UpdateMessageRangeAsync(new ActiveMessageRange(chatJid, 200, 300));
            // Narrower PDO response must NOT shrink stored bounds
            await dev1.History.UpdateMessageRangeAsync(new ActiveMessageRange(chatJid, 220, 280));
            // Older + newer backfill stitches full span
            await dev1.History.UpdateMessageRangeAsync(new ActiveMessageRange(chatJid, 100, 450));

            var range1 = await dev1.History.GetMessageRangeAsync(chatJid);
            Assert.IsNotNull(range1);
            Assert.AreEqual(100UL, range1.MinTimestamp);
            Assert.AreEqual(450UL, range1.MaxTimestamp);
            Assert.IsNull(await dev2.History.GetMessageRangeAsync(chatJid));
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task LiveWebShapeCompatibility_RoundTripsWebIndexedDbFormats()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var backend = new SqliteBackend(dbPath);

            // Signal addresses matching web.whatsapp.com signal-storage key shapes (`<user>@lid.0`, `group::sender@lid.0`)
            const string webIdentityAddr = "100000000000101@lid.0";
            byte[] peerPub = Curve25519.GenerateKeyPair().PublicKey;
            await backend.Signal.SaveIdentityAsync(webIdentityAddr, peerPub);
            CollectionAssert.AreEqual(peerPub, await backend.Signal.GetIdentityAsync(webIdentityAddr));

            var senderRec = new SenderKeyRecord();
            _ = SenderKeyCipher.CreateDistribution(senderRec);
            byte[] senderBytes = SignalStateCodec.SerializeSenderKeyRecord(senderRec);
            await backend.Signal.SaveSenderKeyAsync("120363000000000101@g.us", webIdentityAddr, senderBytes);
            CollectionAssert.AreEqual(senderBytes, await backend.Signal.GetSenderKeyAsync("120363000000000101@g.us", webIdentityAddr));

            // AppState shapes matching web.whatsapp.com model-storage (`6B` sync-keys keyId, `128B` ltHash, `32B` MACs)
            byte[] keyId6 = RandomNumberGenerator.GetBytes(6);
            byte[] keyData48 = RandomNumberGenerator.GetBytes(48);
            byte[] ltHash128 = RandomNumberGenerator.GetBytes(128);
            byte[] indexMac32 = RandomNumberGenerator.GetBytes(32);
            byte[] valueMac32 = RandomNumberGenerator.GetBytes(32);

            await backend.AppSync.SaveSyncKeyAsync(keyId6, keyData48);
            await backend.AppSync.CommitPatchAsync(AppStateCollections.CriticalBlock, 42, ltHash128, [(indexMac32, valueMac32)], []);

            CollectionAssert.AreEqual(keyData48, await backend.AppSync.GetSyncKeyAsync(keyId6));
            var (ver, hash) = await backend.AppSync.GetCollectionStateAsync(AppStateCollections.CriticalBlock);
            Assert.AreEqual(42UL, ver);
            CollectionAssert.AreEqual(ltHash128, hash);
            CollectionAssert.AreEqual(valueMac32, await backend.AppSync.GetMutationMacAsync(AppStateCollections.CriticalBlock, indexMac32));

            // Model-storage `@c.us` phoneNumber normalization & active-message-ranges `(chatId, "history")`
            await backend.History.UpsertBatchAsync(new HistorySyncBatch(
                PbHistorySyncType.Recent,
                1,
                100,
                [new LidPnMappingRecord("15550100105@c.us", "100000000000105@lid")],
                [],
                [],
                [
                    new ConversationRecord(
                        "15550100105@c.us",
                        "Web Format Chat",
                        0,
                        1_700_002_000,
                        false,
                        [new MessageRecord("false_15550100105@c.us_ABC123", "15550100105@c.us", "15550100105@c.us", false, 1_700_002_000, MessageType.Text, "hi")])
                ]));

            var loadedMappings = await backend.Protocol.LoadLidPnMappingsAsync();
            Assert.AreEqual("15550100105@s.whatsapp.net", loadedMappings[0].PnJid);
            var activeRange = await backend.History.GetMessageRangeAsync("15550100105@c.us");
            Assert.IsNotNull(activeRange);
            Assert.AreEqual(1_700_002_000UL, activeRange.MaxTimestamp);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task PendingHistorySyncs_PersistAcrossReopen_OrderedAndDeletable()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            byte[] payload1 = [1, 2, 3, 4];
            byte[] payload2 = [5, 6, 7, 8, 9];

            await using (var first = new SqliteBackend(dbPath))
            {
                await first.History.EnqueuePendingHistorySyncAsync("stanza-1", payload1);
                await Task.Delay(15);
                await first.History.EnqueuePendingHistorySyncAsync("stanza-2", payload2);
                // Duplicate enqueue must be idempotent and keep original payload.
                await first.History.EnqueuePendingHistorySyncAsync("stanza-1", new byte[] { 99, 99 });
            }

            await using var reopened = new SqliteBackend(dbPath);
            IReadOnlyList<(string Id, byte[] NotificationProtoBytes)> pending = await reopened.History.GetPendingHistorySyncsAsync();
            Assert.AreEqual(2, pending.Count);
            Assert.AreEqual("stanza-1", pending[0].Id);
            CollectionAssert.AreEqual(payload1, pending[0].NotificationProtoBytes);
            Assert.AreEqual("stanza-2", pending[1].Id);
            CollectionAssert.AreEqual(payload2, pending[1].NotificationProtoBytes);

            await reopened.History.CompletePendingHistorySyncAsync("stanza-1");
            IReadOnlyList<(string Id, byte[] NotificationProtoBytes)> afterDelete = await reopened.History.GetPendingHistorySyncsAsync();
            Assert.AreEqual(1, afterDelete.Count);
            Assert.AreEqual("stanza-2", afterDelete[0].Id);

            // Marking reupload_pending excludes it from normal drains until a replacement arrives.
            await reopened.History.MarkPendingHistorySyncReuploadAsync("stanza-2");
            Assert.AreEqual(0, (await reopened.History.GetPendingHistorySyncsAsync()).Count);

            byte[] replacedPayload = [42, 43, 44];
            await reopened.History.EnqueuePendingHistorySyncAsync("stanza-2", replacedPayload, replaceExisting: true);
            IReadOnlyList<(string Id, byte[] NotificationProtoBytes)> replaced = await reopened.History.GetPendingHistorySyncsAsync();
            Assert.AreEqual(1, replaced.Count);
            Assert.AreEqual("stanza-2", replaced[0].Id);
            CollectionAssert.AreEqual(replacedPayload, replaced[0].NotificationProtoBytes);

            await reopened.History.CompletePendingHistorySyncAsync("stanza-2");
            Assert.AreEqual(0, (await reopened.History.GetPendingHistorySyncsAsync()).Count);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task GetChatsAsync_ReturnsLastMessageFromMeAndRevokedFlags_AndOrdersPinnedAndDrafts()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var backend = new SqliteBackend(dbPath);
            await backend.History.UpsertBatchAsync(new HistorySyncBatch(
                PbHistorySyncType.InitialBootstrap,
                1,
                100,
                [],
                [],
                [],
                [
                    new ConversationRecord(
                        "15550100201@s.whatsapp.net",
                        "Outbound Older Pinned",
                        0,
                        1_700_000_100,
                        false,
                        [new MessageRecord("M_OUT", "15550100201@s.whatsapp.net", null, true, 1_700_000_100, MessageType.Text, "Sent by me")]),
                    new ConversationRecord(
                        "15550100202@s.whatsapp.net",
                        "Draft Chat",
                        1,
                        1_700_000_200,
                        false,
                        [new MessageRecord("M_IN", "15550100202@s.whatsapp.net", null, false, 1_700_000_200, MessageType.Text, "Deleted body")]),
                    new ConversationRecord(
                        "15550100203@s.whatsapp.net",
                        "Regular Newer",
                        0,
                        1_700_000_500,
                        false,
                        [new MessageRecord("M_REG", "15550100203@s.whatsapp.net", null, false, 1_700_000_500, MessageType.Text, "Latest")])
                ]));

            await backend.Runner.RunWriteTransactionAsync(async (conn, ct) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    UPDATE chats SET pinned = 1 WHERE id = '15550100201@s.whatsapp.net';
                    UPDATE chats SET draft_text = 'hello', draft_timestamp_ms = 1700000900000 WHERE id = '15550100202@s.whatsapp.net';
                    UPDATE messages SET is_revoked = 1 WHERE id = 'M_IN';
                    """;
                await cmd.ExecuteNonQueryAsync(ct);
            });

            IReadOnlyList<ChatSummary> chats = await backend.History.GetChatsAsync(limit: 20);
            Assert.AreEqual(3, chats.Count);

            // Pinned first, then Draft (draft_timestamp_ms/1000 = 1700000900 > 1700000500), then Regular Newer.
            Assert.AreEqual("15550100201@s.whatsapp.net", chats[0].ChatJid);
            Assert.IsTrue(chats[0].Pinned);
            Assert.IsTrue(chats[0].LastMessageFromMe);
            Assert.IsFalse(chats[0].LastMessageIsRevoked);

            Assert.AreEqual("15550100202@s.whatsapp.net", chats[1].ChatJid);
            Assert.IsFalse(chats[1].LastMessageFromMe);
            Assert.IsTrue(chats[1].LastMessageIsRevoked);

            Assert.AreEqual("15550100203@s.whatsapp.net", chats[2].ChatJid);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task UpsertBatchAsync_PersistsPinnedAndMuteFromBootstrap_WithoutStaleFullChunkResurrectingUnpin()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var backend = new SqliteBackend(dbPath);
            await backend.History.UpsertBatchAsync(new HistorySyncBatch(
                PbHistorySyncType.InitialBootstrap,
                1,
                100,
                [],
                [],
                [],
                [
                    new ConversationRecord(
                        "15550100301@s.whatsapp.net",
                        "Pinned From Phone",
                        0,
                        1_700_000_100,
                        false,
                        [],
                        Pinned: true,
                        MuteEndTimestamp: -1)
                ]));

            IReadOnlyList<ChatSummary> initial = await backend.History.GetChatsAsync(limit: 10);
            Assert.AreEqual(1, initial.Count);
            Assert.IsTrue(initial[0].Pinned);
            Assert.AreEqual(-1L, initial[0].MuteEndTimestamp);

            // Simulate AppState unpinning the chat locally.
            await backend.History.UpdateChatStateAsync("15550100301@s.whatsapp.net", pinned: false);
            Assert.IsFalse((await backend.History.GetChatsAsync(limit: 10))[0].Pinned);

            // Late historical Full batch must NOT resurrect the unpinned state.
            await backend.History.UpsertBatchAsync(new HistorySyncBatch(
                PbHistorySyncType.Full,
                2,
                100,
                [],
                [],
                [],
                [
                    new ConversationRecord(
                        "15550100301@s.whatsapp.net",
                        "Pinned From Phone",
                        0,
                        1_700_000_100,
                        false,
                        [],
                        Pinned: true,
                        MuteEndTimestamp: -1)
                ]));

            Assert.IsFalse((await backend.History.GetChatsAsync(limit: 10))[0].Pinned);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task GetChatsAsync_UsesLidPnPhoneFallback_AndSkipsSilentProtocolStubsForPreview()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var backend = new SqliteBackend(dbPath);
            await backend.History.UpsertBatchAsync(new HistorySyncBatch(
                PbHistorySyncType.InitialBootstrap,
                1,
                100,
                [new LidPnMappingRecord("918879888371@c.us", "16759096614929@lid")],
                [],
                [],
                [
                    new ConversationRecord(
                        "16759096614929@lid",
                        null,
                        0,
                        1_700_000_200,
                        false,
                        [
                            new MessageRecord("M_REAL", "16759096614929@lid", null, false, 1_700_000_100, MessageType.Text, "Hello from real message"),
                            new MessageRecord("M_STUB", "16759096614929@lid", null, true, 1_700_000_200, MessageType.Protocol, "[E2EEncrypted]")
                        ])
                ]));

            IReadOnlyList<ChatSummary> chats = await backend.History.GetChatsAsync(limit: 10);
            Assert.AreEqual(1, chats.Count);
            Assert.AreEqual("+918879888371", chats[0].Name);
            Assert.AreEqual("Hello from real message", chats[0].LastMessageText);
            Assert.AreEqual(MessageType.Text, chats[0].LastMessageType);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task UpdateChatStateAsync_ResolvesMappedLidChatRow_InsteadOfCreatingPhantomRow()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var backend = new SqliteBackend(dbPath);
            await backend.History.UpsertBatchAsync(new HistorySyncBatch(
                PbHistorySyncType.InitialBootstrap,
                1,
                100,
                [new LidPnMappingRecord("918879888371@c.us", "16759096614929@lid")],
                [],
                [],
                [
                    new ConversationRecord(
                        "16759096614929@lid",
                        "Mapped Contact",
                        0,
                        1_700_000_100,
                        false,
                        [new MessageRecord("M1", "16759096614929@lid", null, false, 1_700_000_100, MessageType.Text, "Hi")])
                ]));

            // Simulate AppState pin_v1 arriving with PN JID while chats row is keyed by LID.
            await backend.History.UpdateChatStateAsync("918879888371@s.whatsapp.net", pinned: true);

            IReadOnlyList<ChatSummary> chats = await backend.History.GetChatsAsync(limit: 10);
            Assert.AreEqual(1, chats.Count);
            Assert.AreEqual("16759096614929@lid", chats[0].ChatJid);
            Assert.IsTrue(chats[0].Pinned);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task UpsertBatchAsync_PersistsGroupMetadataStarredAndReactions()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var backend = new SqliteBackend(dbPath);
            await backend.History.UpsertBatchAsync(new HistorySyncBatch(
                PbHistorySyncType.InitialBootstrap,
                1,
                100,
                [],
                [],
                [],
                [
                    new ConversationRecord(
                        "120363000555@g.us",
                        "Launch Group",
                        0,
                        1_700_000_100,
                        false,
                        [
                            new MessageRecord(
                                "M_STAR",
                                "120363000555@g.us",
                                null,
                                false,
                                1_700_000_100,
                                MessageType.Text,
                                "Starred message",
                                ReactionsJson: "{\"me\":\"🔥\"}",
                                IsStarred: true)
                        ],
                        GroupDescription: "Shipping checklist",
                        GroupOwner: "919900112233@s.whatsapp.net",
                        GroupCreation: 1_690_000_000,
                        ParentGroupJid: "120363000999@g.us",
                        IsParentGroup: false,
                        UnreadMentionCount: 2)
                ]));

            await backend.History.UpsertGroupAsync(new GroupMetadataRecord(
                "120363000999@g.us",
                "Product Community",
                null,
                1_689_000_000,
                null,
                ParentGroupJid: null,
                IsParentGroup: true));

            GroupMetadataRecord? grp = await backend.History.GetGroupAsync("120363000555@g.us");
            Assert.IsNotNull(grp);
            Assert.AreEqual("Launch Group", grp.Subject);
            Assert.AreEqual("Shipping checklist", grp.Description);
            Assert.AreEqual("919900112233@s.whatsapp.net", grp.Owner);
            Assert.AreEqual(1_690_000_000UL, grp.Creation);
            Assert.AreEqual("120363000999@g.us", grp.ParentGroupJid);
            Assert.IsFalse(grp.IsParentGroup);

            IReadOnlyList<ChatSummary> chats = await backend.History.GetChatsAsync(limit: 20);
            ChatSummary? subChat = chats.FirstOrDefault(c => c.ChatJid == "120363000555@g.us");
            Assert.IsNotNull(subChat);
            Assert.AreEqual("120363000999@g.us", subChat.ParentGroupJid);
            Assert.AreEqual("Product Community", subChat.ParentGroupName);
            Assert.IsFalse(subChat.IsParentGroup);
            Assert.AreEqual(2u, subChat.UnreadMentionCount);

            IReadOnlyList<MessageRecord> msgs = await backend.History.GetMessagesAsync("120363000555@g.us", null, 10);
            Assert.AreEqual(1, msgs.Count);
            Assert.AreEqual("{\"me\":\"🔥\"}", msgs[0].ReactionsJson);

            long starred = await backend.Runner.RunReadAsync(async (conn, ct) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT is_starred FROM messages WHERE id = 'M_STAR';";
                return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
            });
            Assert.AreEqual(1L, starred);

            IReadOnlyList<MessageRecord> starredMsgs = await backend.History.GetStarredMessagesAsync(10);
            Assert.AreEqual(1, starredMsgs.Count);
            Assert.AreEqual("M_STAR", starredMsgs[0].Id);
            Assert.AreEqual("Starred message", starredMsgs[0].Text);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task HistorySyncProgressState_PersistsAcrossReopen_AndOlderChunkDoesNotClobberNewerUnreadOrArchived()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using (var first = new SqliteBackend(dbPath, deviceId: 1))
            {
                await first.InitializeAsync();
                await first.History.UpsertHistorySyncProgressStateAsync(
                    new HistorySyncProgressState(
                        InitialCompleted: true,
                        RecentCompleted: false,
                        LastChunkOrder: 7,
                        TotalChunks: 15,
                        LatestProgress: 46,
                        PausedUntilUtcMs: 1_700_999_000_000));

                // Save a newer live message & chat state (unread=0, archived=false, ts=2000).
                await first.History.UpsertBatchAsync(new HistorySyncBatch(
                    global::Whatsapp.HistorySync.Types.HistorySyncType.InitialBootstrap,
                    ChunkOrder: 0,
                    Progress: 0,
                    LidMappings: [],
                    Pushnames: [],
                    InlineContacts: [],
                    Conversations:
                    [
                        new ConversationRecord("919911223344@s.whatsapp.net", "Fresh Name", 0, 2_000, Archived: false, [])
                    ]));

                // Out-of-order/older Recent chunk arrives with older timestamp=1_000, stale unread=5, archived=true.
                await first.History.UpsertBatchAsync(new HistorySyncBatch(
                    global::Whatsapp.HistorySync.Types.HistorySyncType.Recent,
                    ChunkOrder: 3,
                    Progress: 20,
                    LidMappings: [],
                    Pushnames: [],
                    InlineContacts: [],
                    Conversations:
                    [
                        new ConversationRecord("919911223344@s.whatsapp.net", null, 5, 1_000, Archived: true, [])
                    ]));
            }

            await using var reopened = new SqliteBackend(dbPath, deviceId: 1);
            await reopened.InitializeAsync();

            HistorySyncProgressState? loaded = await reopened.History.GetHistorySyncProgressStateAsync();
            Assert.IsNotNull(loaded);
            Assert.IsTrue(loaded.InitialCompleted);
            Assert.IsFalse(loaded.RecentCompleted);
            Assert.AreEqual(7, loaded.LastChunkOrder);
            Assert.AreEqual(15, loaded.TotalChunks);
            Assert.AreEqual(46, loaded.LatestProgress);
            Assert.AreEqual(1_700_999_000_000L, loaded.PausedUntilUtcMs);

            IReadOnlyList<ChatSummary> chats = await reopened.History.GetChatsAsync(limit: 10);
            Assert.AreEqual(1, chats.Count);
            Assert.AreEqual(0u, chats[0].UnreadCount);
            Assert.IsFalse(chats[0].Archived);
            Assert.AreEqual(2_000UL, chats[0].LastMsgTimestamp);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task DuplicateSelfAndLidPnChats_ConsolidateIntoSingleRow_PreferContactsOverMaskedName_AndHideProtocolOnlyChats()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var backend = new SqliteBackend(dbPath, deviceId: 1);
            await backend.InitializeAsync();

            DeviceCredentials creds = await backend.Device.LoadOrCreateAsync();
            creds.Pn = WhatsApp.Protocol.Binary.Jid.PnDevice("15550100001", 75);
            creds.Lid = WhatsApp.Protocol.Binary.Jid.LidDevice("100000000000001", 75);
            creds.PushName = "Alex Mercer";
            await backend.Device.SaveAsync(creds);

            // Seed split self-chat (pinned @lid + @s.whatsapp.net), masked bullet name on saved contact, and a protocol-stub-only phantom chat.
            await backend.History.UpsertBatchAsync(new HistorySyncBatch(
                PbHistorySyncType.InitialBootstrap,
                ChunkOrder: 0,
                Progress: 10,
                LidMappings:
                [
                    new LidPnMappingRecord("15550100002@s.whatsapp.net", "100000000000002@lid"),
                    new LidPnMappingRecord("15550100003@s.whatsapp.net", "100000000000003@lid")
                ],
                Pushnames: [],
                InlineContacts:
                [
                    new InlineContactRecord("15550100001@s.whatsapp.net", null, "@alexmercer", null, "alexmercer"),
                    new InlineContactRecord("15550100002@s.whatsapp.net", null, "Jordan Lee TEAM", null, "Jordan Lee"),
                    new InlineContactRecord("15550100003@s.whatsapp.net", null, "Morgan Patel", null, "Morgan Patel")
                ],
                Conversations:
                [
                    new ConversationRecord("100000000000001@lid", null, 0, 1_700_000_500, false,
                        [new MessageRecord("SELF_1", "100000000000001@lid", "100000000000001@lid", true, 1_700_000_500, MessageType.Text, "Note 1")],
                        Pinned: true),
                    new ConversationRecord("15550100001@s.whatsapp.net", "@alexmercer", 0, 1_700_000_400, false,
                        [new MessageRecord("SELF_2", "15550100001@s.whatsapp.net", "15550100001@s.whatsapp.net", true, 1_700_000_400, MessageType.Text, "Note 2")]),
                    new ConversationRecord("100000000000003@lid", null, 0, 0, false, [], Pinned: true),
                    new ConversationRecord("15550100003@s.whatsapp.net", null, 0, 1_700_000_300, false,
                        [new MessageRecord("CONT_1", "15550100003@s.whatsapp.net", "15550100003@s.whatsapp.net", false, 1_700_000_300, MessageType.Text, "Hi Morgan")]),
                    new ConversationRecord("15550100002@s.whatsapp.net", "+15∙∙∙∙∙∙∙∙02", 0, 1_700_000_200, false,
                        [new MessageRecord("CONT_2", "15550100002@s.whatsapp.net", "15550100002@s.whatsapp.net", false, 1_700_000_200, MessageType.Text, "Hello")]),
                    new ConversationRecord("100000000000009@lid", null, 0, 1_700_000_100, false,
                        [new MessageRecord("PROTO_ONLY", "100000000000009@lid", "100000000000009@lid", true, 1_700_000_100, MessageType.Protocol, "[E2EEncrypted]")])
                ]));

            // Incoming live message on self PN routes into existing pinned self LID without creating a second row.
            await backend.History.SaveMessageAsync(new MessageRecord(
                "SELF_3", "15550100001@s.whatsapp.net", "15550100001@s.whatsapp.net", true, 1_700_000_600, MessageType.Text, "Note 3"));

            IReadOnlyList<ChatSummary> chats = await backend.History.GetChatsAsync(limit: 20);
            Assert.AreEqual(3, chats.Count, "Merged DM/self chats must collapse to 1 row each, and protocol-only chat must stay hidden.");

            ChatSummary self = chats.Single(c => c.ChatJid == "100000000000001@lid");
            Assert.IsTrue(self.Pinned);
            Assert.AreEqual("@alexmercer", self.Name);
            Assert.AreEqual("Note 3", self.LastMessageText);
            Assert.AreEqual(3, await backend.History.GetMessageCountAsync("100000000000001@lid"));

            ChatSummary morgan = chats.Single(c => c.ChatJid == "100000000000003@lid");
            Assert.IsTrue(morgan.Pinned);
            Assert.AreEqual("Morgan Patel", morgan.Name);
            Assert.AreEqual("Hi Morgan", morgan.LastMessageText);
            Assert.AreEqual(1_700_000_300UL, morgan.LastMsgTimestamp);

            ChatSummary jordan = chats.Single(c => c.ChatJid == "15550100002@s.whatsapp.net");
            Assert.AreEqual("Jordan Lee TEAM", jordan.Name);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task UpsertContactAndPushnameChats_ProjectFirstNameAndHasAddressBookName()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var backend = new SqliteBackend(dbPath, deviceId: 1);
            await backend.InitializeAsync();

            await backend.History.UpsertBatchAsync(new HistorySyncBatch(
                PbHistorySyncType.InitialBootstrap,
                ChunkOrder: 0,
                Progress: 100,
                LidMappings: [],
                Pushnames: [new PushnameRecord("13135550002@s.whatsapp.net", "Synthetic Bot")],
                InlineContacts: [],
                Conversations:
                [
                    new ConversationRecord("15550101111@s.whatsapp.net", "Taylor Swift Demo", 0, 1_700_000_200, false, []),
                    new ConversationRecord("13135550002@s.whatsapp.net", "Synthetic Bot", 0, 1_700_000_100, false, []),
                ]));

            await backend.History.UpsertContactAsync(new ContactRecord(
                Jid: "15550101111@s.whatsapp.net",
                Name: "Taylor Swift Demo",
                Pushname: null,
                PhoneNumber: "+15550101111",
                IsAddressBookContact: true,
                FirstName: "Taylor Swift"));

            IReadOnlyList<ChatSummary> chats = await backend.History.GetChatsAsync(limit: 10);
            Assert.AreEqual(2, chats.Count);

            ChatSummary saved = chats.Single(c => c.ChatJid == "15550101111@s.whatsapp.net");
            Assert.AreEqual("Taylor Swift", saved.FirstName);
            Assert.IsTrue(saved.HasAddressBookName);

            ChatSummary bot = chats.Single(c => c.ChatJid == "13135550002@s.whatsapp.net");
            Assert.IsNull(bot.FirstName);
            Assert.IsFalse(bot.HasAddressBookName);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task GetChatsAsync_ProjectsColorLidSelfChatVisibleTimestampAndReceiptStatus()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var backend = new SqliteBackend(dbPath, deviceId: 1);
            await backend.InitializeAsync();

            DeviceCredentials creds = await backend.Device.LoadOrCreateAsync();
            creds.Pn = WhatsApp.Protocol.Binary.Jid.PnDevice("15550100001", 75);
            creds.Lid = WhatsApp.Protocol.Binary.Jid.LidDevice("100000000000001", 75);
            await backend.Device.SaveAsync(creds);

            await backend.History.UpsertBatchAsync(new HistorySyncBatch(
                PbHistorySyncType.InitialBootstrap,
                ChunkOrder: 0,
                Progress: 100,
                LidMappings: [new LidPnMappingRecord("15550100004@s.whatsapp.net", "100000000000003@lid")],
                Pushnames: [],
                InlineContacts: [],
                Conversations:
                [
                    new ConversationRecord(
                        "100000000000001@lid",
                        "@alexmercer",
                        UnreadCount: 0,
                        LastMsgTimestamp: 1_700_000_500,
                        Archived: false,
                        Pinned: true,
                        Messages:
                        [
                            new MessageRecord("SELF_DOC", "100000000000001@lid", "100000000000001@lid", true, 1_700_000_200, MessageType.Document, "📄 Report.pdf", Status: MessageStatus.Read),
                            new MessageRecord("SELF_STUB", "100000000000001@lid", "100000000000001@lid", true, 1_700_000_999, MessageType.Protocol, null)
                        ]),
                    new ConversationRecord(
                        "15550100004@s.whatsapp.net",
                        "samir dev DEMO",
                        UnreadCount: 0,
                        LastMsgTimestamp: 1_700_000_100,
                        Archived: false,
                        Messages:
                        [
                            new MessageRecord("PEER_MSG", "15550100004@s.whatsapp.net", "15550100004@s.whatsapp.net", true, 1_700_000_100, MessageType.Text, "ping", Status: MessageStatus.ServerAck)
                        ])
                ]));

            // Live delivery receipt upgrades server_ack -> delivery_ack.
            await backend.History.UpdateMessageStatusAsync("15550100004@s.whatsapp.net", ["PEER_MSG"], MessageStatus.DeliveryAck);

            IReadOnlyList<ChatSummary> chats = await backend.History.GetChatsAsync(limit: 10);
            Assert.AreEqual(2, chats.Count);

            ChatSummary self = chats.Single(c => c.ChatJid == "100000000000001@lid");
            Assert.IsTrue(self.IsSelfChat);
            Assert.AreEqual(1_700_000_200UL, self.LastMsgTimestamp, "Hidden type=6 protocol stub must not override visible message timestamp.");
            Assert.AreEqual(MessageStatus.Read, self.LastMessageStatus);

            ChatSummary peer = chats.Single(c => c.ChatJid == "15550100004@s.whatsapp.net");
            Assert.IsFalse(peer.IsSelfChat);
            Assert.AreEqual("100000000000003@lid", peer.ColorJid);
            Assert.AreEqual(MessageStatus.DeliveryAck, peer.LastMessageStatus);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task GetChatsAsync_ExcludesNewsletters_AndResolvesGroupSenderNamesAndType6Edits()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var backend = new SqliteBackend(dbPath, deviceId: 1);
            await backend.InitializeAsync();

            await backend.History.UpsertBatchAsync(new HistorySyncBatch(
                PbHistorySyncType.InitialBootstrap,
                ChunkOrder: 0,
                Progress: 100,
                LidMappings: [new LidPnMappingRecord("15550102222@s.whatsapp.net", "100000000000011@lid")],
                Pushnames: [new PushnameRecord("100000000000012@lid", "Riley Quinn")],
                InlineContacts: [],
                Conversations:
                [
                    new ConversationRecord(
                        "120363000000000099@newsletter",
                        "Sample Channel",
                        UnreadCount: 125,
                        LastMsgTimestamp: 1_700_000_900,
                        Archived: false,
                        Messages: [new MessageRecord("NL_1", "120363000000000099@newsletter", "120363000000000099@newsletter", false, 1_700_000_900, MessageType.Text, "Channel post")]),
                    new ConversationRecord(
                        "120363000000000001@g.us",
                        "Book Club",
                        UnreadCount: 0,
                        LastMsgTimestamp: 1_700_000_500,
                        Archived: false,
                        Messages: [new MessageRecord("G_SAVED", "120363000000000001@g.us", "100000000000011@lid", false, 1_700_000_500, MessageType.Document, "📄 Report.pdf")]),
                    new ConversationRecord(
                        "120363000000000002@g.us",
                        "Running Group",
                        UnreadCount: 0,
                        LastMsgTimestamp: 1_700_000_400,
                        Archived: false,
                        Messages: [new MessageRecord("G_PUSH", "120363000000000002@g.us", "100000000000012@lid", false, 1_700_000_400, MessageType.Text, "https://example.com")]),
                    new ConversationRecord(
                        "13135550002@s.whatsapp.net",
                        "Synthetic Bot",
                        UnreadCount: 0,
                        LastMsgTimestamp: 1_700_000_300,
                        Archived: false,
                        Messages: [new MessageRecord("AI_1", "13135550002@s.whatsapp.net", "13135550002@s.whatsapp.net", false, 1_700_000_300, MessageType.Protocol, null)]),
                ]));

            await backend.History.UpsertContactAsync(new ContactRecord(
                "15550102222@s.whatsapp.net",
                "Casey Morgan",
                null,
                "+15550102222",
                IsAddressBookContact: true,
                FirstName: "Casey"));

            // Editing a type=6 streaming placeholder promotes it to a visible text message.
            await backend.History.ApplyMessageEditAsync("13135550002@s.whatsapp.net", "AI_1", "Updated translation text", 1_700_000_301);

            Assert.AreEqual(3, await backend.History.GetChatCountAsync());
            IReadOnlyList<ChatSummary> chats = await backend.History.GetChatsAsync(limit: 10);
            Assert.IsFalse(chats.Any(c => c.ChatJid.EndsWith("@newsletter", StringComparison.Ordinal)));

            ChatSummary bookClub = chats.Single(c => c.ChatJid == "120363000000000001@g.us");
            Assert.AreEqual("Casey", bookClub.LastMessageSenderName);

            ChatSummary runGroup = chats.Single(c => c.ChatJid == "120363000000000002@g.us");
            Assert.AreEqual("~Riley Quinn", runGroup.LastMessageSenderName);

            ChatSummary bot = chats.Single(c => c.ChatJid == "13135550002@s.whatsapp.net");
            Assert.AreEqual(MessageType.Text, bot.LastMessageType);
            Assert.AreEqual("Updated translation text", bot.LastMessageText);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task DeleteChatAndMarkRead_ResolveLidPnPeerMappingsCleanly()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var backend = new SqliteBackend(dbPath, deviceId: 1);
            await backend.InitializeAsync();

            await backend.History.UpsertBatchAsync(new HistorySyncBatch(
                PbHistorySyncType.InitialBootstrap,
                ChunkOrder: 0,
                Progress: 100,
                LidMappings:
                [
                    new LidPnMappingRecord("15550100005@s.whatsapp.net", "100000000000005@lid"),
                    new LidPnMappingRecord("15550100006@s.whatsapp.net", "100000000000006@lid")
                ],
                Pushnames: [],
                InlineContacts: [],
                Conversations:
                [
                    new ConversationRecord(
                        "15550100005@s.whatsapp.net",
                        "Chris Nolan",
                        UnreadCount: 0,
                        LastMsgTimestamp: 1_700_000_200,
                        Archived: false,
                        Messages: [new MessageRecord("H1", "15550100005@s.whatsapp.net", "15550100005@s.whatsapp.net", false, 1_700_000_200, MessageType.Text, "Hello")]),
                    new ConversationRecord(
                        "15550100006@s.whatsapp.net",
                        "Dana Kim",
                        UnreadCount: 1,
                        LastMsgTimestamp: 1_700_000_100,
                        Archived: false,
                        Messages: [new MessageRecord("A1", "15550100006@s.whatsapp.net", "15550100006@s.whatsapp.net", false, 1_700_000_100, MessageType.Text, "Hi")])
                ]));

            // Syncd delivers DeleteChat and MarkChatAsRead addressed to @lid while DB rows live under @s.whatsapp.net.
            await backend.History.DeleteChatAsync("100000000000005@lid");
            await backend.History.UpdateChatReadStateAsync("100000000000006@lid", read: true);

            IReadOnlyList<ChatSummary> chats = await backend.History.GetChatsAsync(limit: 10);
            Assert.AreEqual(1, chats.Count);
            Assert.AreEqual("15550100006@s.whatsapp.net", chats[0].ChatJid);
            Assert.AreEqual(0u, chats[0].UnreadCount);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task SaveMessageIncrementUnread_AndGroupReactions_ProjectChatPreviewCleanly()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var backend = new SqliteBackend(dbPath, deviceId: 1);
            await backend.InitializeAsync();

            await backend.History.UpsertBatchAsync(new HistorySyncBatch(
                PbHistorySyncType.InitialBootstrap,
                ChunkOrder: 0,
                Progress: 100,
                LidMappings: [new LidPnMappingRecord("15550102222@s.whatsapp.net", "222222@lid")],
                Pushnames: [],
                InlineContacts:
                [
                    new InlineContactRecord("15550102222@s.whatsapp.net", "222222@lid", "Casey Rivera", null, null),
                    new InlineContactRecord("15550103333@s.whatsapp.net", null, "Dr. Strange", null, null),
                ],
                Conversations:
                [
                    new ConversationRecord(
                        "120363000000000001@g.us",
                        "Weekend Crew",
                        UnreadCount: 0,
                        LastMsgTimestamp: 1_700_000_100,
                        Archived: false,
                        Messages:
                        [
                            new MessageRecord("IMG1", "120363000000000001@g.us", "222222@lid", false, 1_700_000_100, MessageType.Image, "running late today")
                        ]),
                    new ConversationRecord(
                        "120363000000000002@g.us",
                        "Reading Club",
                        UnreadCount: 0,
                        LastMsgTimestamp: 1_700_000_090,
                        Archived: false,
                        Messages:
                        [
                            new MessageRecord("DR1", "120363000000000002@g.us", "15550103333@s.whatsapp.net", false, 1_700_000_090, MessageType.Text, "check notes")
                        ])
                ]));

            // Incoming live message increments unread count once; read-self clears it.
            await backend.History.SaveMessageAsync(
                new MessageRecord("IMG2", "120363000000000001@g.us", "222222@lid", false, 1_700_000_200, MessageType.Image, "running late today"),
                incrementUnread: true);
            await backend.History.SaveMessageAsync(
                new MessageRecord("IMG2", "120363000000000001@g.us", "222222@lid", false, 1_700_000_200, MessageType.Image, "running late today"),
                incrementUnread: true);

            IReadOnlyList<ChatSummary> beforeRead = await backend.History.GetChatsAsync(limit: 10);
            ChatSummary crewBefore = beforeRead.Single(c => c.ChatJid == "120363000000000001@g.us");
            Assert.AreEqual(1u, crewBefore.UnreadCount);
            Assert.AreEqual("Casey", crewBefore.LastMessageSenderName);
            Assert.AreEqual("Dr. Strange", beforeRead.Single(c => c.ChatJid == "120363000000000002@g.us").LastMessageSenderName);

            await backend.History.UpdateChatReadStateAsync("120363000000000001@g.us", read: true);
            await backend.History.UpsertMessageReactionAsync("120363000000000001@g.us", "IMG2", "100000000000001@lid", "😂", fromMe: true, timestampSeconds: 1_700_000_250);

            ChatSummary afterReact = (await backend.History.GetChatsAsync(limit: 10)).Single(c => c.ChatJid == "120363000000000001@g.us");
            Assert.AreEqual(0u, afterReact.UnreadCount);
            Assert.AreEqual(1_700_000_200UL, afterReact.LastMsgTimestamp);
            Assert.AreEqual("😂", afterReact.LastReactionEmoji);
            Assert.IsTrue(afterReact.LastReactionFromMe);
            Assert.AreEqual(MessageType.Image, afterReact.LastReactionTargetType);
            Assert.AreEqual("running late today", afterReact.LastReactionTargetText);

            // Un-reacting clears the reaction preview back to the underlying message.
            await backend.History.UpsertMessageReactionAsync("120363000000000001@g.us", "IMG2", "100000000000001@lid", string.Empty, fromMe: true, timestampSeconds: 1_700_000_260);
            ChatSummary afterUnreact = (await backend.History.GetChatsAsync(limit: 10)).Single(c => c.ChatJid == "120363000000000001@g.us");
            Assert.IsNull(afterUnreact.LastReactionEmoji);

            // HistorySync LastReaction populates chat preview and skips null-text Unknown messages.
            await backend.History.UpsertBatchAsync(new HistorySyncBatch(
                global::Whatsapp.HistorySync.Types.HistorySyncType.Recent,
                1,
                100,
                [],
                [],
                [],
                [
                    new ConversationRecord(
                        "120363000000000088@g.us",
                        "Synthetic Lab",
                        0,
                        1_700_000_300,
                        false,
                        [
                            new MessageRecord("VID-1", "120363000000000088@g.us", "222222@lid", false, 1_700_000_300, MessageType.Video, "🎥 Clip"),
                            new MessageRecord("UNK-2", "120363000000000088@g.us", "222222@lid", false, 1_700_000_350, MessageType.Unknown, null)
                        ],
                        LastReaction: new HistorySyncChatReaction("VID-1", "me", true, "🔥", 1_700_000_320))
                ]));

            ChatSummary synced = (await backend.History.GetChatsAsync(limit: 10)).Single(c => c.ChatJid == "120363000000000088@g.us");
            Assert.AreEqual(MessageType.Video, synced.LastMessageType);
            Assert.AreEqual("🎥 Clip", synced.LastMessageText);
            Assert.AreEqual("🔥", synced.LastReactionEmoji);
            Assert.IsTrue(synced.LastReactionFromMe);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task UpdateChatReadStateAsync_WithTimestamp_PreventsOlderOfflineMessagesFromIncrementingUnread()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var backend = new SqliteBackend(dbPath);
            string chatJid = "120363000000000099@g.us";

            // Simulate Syncd MarkChatAsRead or read-self arriving BEFORE older offline messages.
            await backend.History.SaveMessageAsync(
                new MessageRecord("MSG-OLD-1", chatJid, "111@s.whatsapp.net", false, 1000, MessageType.Text, "older"),
                incrementUnread: true);
            await backend.History.UpdateChatReadStateAsync(chatJid, read: true, readTimestampSeconds: 1000);

            ChatSummary afterRead = (await backend.History.GetChatsAsync(limit: 10)).Single(c => c.ChatJid == chatJid);
            Assert.AreEqual(0u, afterRead.UnreadCount);

            // Older offline message arrives after read watermark -> must not resurrect unread count.
            await backend.History.SaveMessageAsync(
                new MessageRecord("MSG-OLD-2", chatJid, "111@s.whatsapp.net", false, 950, MessageType.Text, "also older"),
                incrementUnread: true);

            ChatSummary afterOlderMsg = (await backend.History.GetChatsAsync(limit: 10)).Single(c => c.ChatJid == chatJid);
            Assert.AreEqual(0u, afterOlderMsg.UnreadCount);

            // Newer message after read watermark -> increments unread count normally.
            await backend.History.SaveMessageAsync(
                new MessageRecord("MSG-NEW-1", chatJid, "111@s.whatsapp.net", false, 1050, MessageType.Text, "new msg"),
                incrementUnread: true);

            ChatSummary afterNewerMsg = (await backend.History.GetChatsAsync(limit: 10)).Single(c => c.ChatJid == chatJid);
            Assert.AreEqual(1u, afterNewerMsg.UnreadCount);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task GetChatsAsync_ResolvesLidMentionDigitsToContactName()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var backend = new SqliteBackend(dbPath);
            string groupJid = "120363000000000111@g.us";
            string lidJid = "61388051464318@lid";
            string pnJid = "918208117344@s.whatsapp.net";

            await backend.History.UpsertBatchAsync(new HistorySyncBatch(
                global::Whatsapp.HistorySync.Types.HistorySyncType.Recent,
                1,
                100,
                [new LidPnMappingRecord(pnJid, lidJid)],
                [],
                [],
                []));
            await backend.History.UpsertContactAsync(new ContactRecord(
                Jid: pnJid,
                Name: "Aariz Quasar",
                Pushname: "Aariz",
                PhoneNumber: "+918208117344",
                IsAddressBookContact: true));
            await backend.History.SaveMessageAsync(
                new MessageRecord("MENTION-1", groupJid, "me", FromMe: true, 1_700_000_500, MessageType.Text, "@61388051464318 login hua?"),
                incrementUnread: false);

            ChatSummary chat = (await backend.History.GetChatsAsync(limit: 10)).Single(c => c.ChatJid == groupJid);
            Assert.AreEqual("@Aariz Quasar login hua?", chat.LastMessageText);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task GetChatsAsync_OrdersPinnedChatsByPinTimestampDescending()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var backend = new SqliteBackend(dbPath);
            // Chat A has older message but newer pin timestamp; Chat B has newer message but older pin timestamp.
            await backend.History.UpdateChatStateAsync("111@s.whatsapp.net", pinned: true, archived: null, muteEndTimestamp: null, clearMute: false, pinTimestamp: 2_000_000_000L);
            await backend.History.UpdateChatStateAsync("222@s.whatsapp.net", pinned: true, archived: null, muteEndTimestamp: null, clearMute: false, pinTimestamp: 1_700_000_000L);
            await backend.History.SaveMessageAsync(new MessageRecord("M1", "111@s.whatsapp.net", "111@s.whatsapp.net", false, 100, MessageType.Text, "older msg"));
            await backend.History.SaveMessageAsync(new MessageRecord("M2", "222@s.whatsapp.net", "222@s.whatsapp.net", false, 999, MessageType.Text, "newer msg"));

            IReadOnlyList<ChatSummary> chats = await backend.History.GetChatsAsync(limit: 10);
            Assert.AreEqual("111@s.whatsapp.net", chats[0].ChatJid);
            Assert.AreEqual("222@s.whatsapp.net", chats[1].ChatJid);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }
}
