using WhatsApp.Protocol.Binary;
using WhatsApp.Protocol.Binary.Stanzas;

namespace WhatsApp.Protocol.Tests;

[TestClass]
public sealed class StanzaBuildersTests
{
    [TestMethod]
    public void PassiveAndPingIqs_BuildAndRoundTrip()
    {
        var active = RoundTrip(PassiveIq.BuildActive("iq-active-1"));
        Assert.AreEqual("iq", active.Tag);
        Assert.AreEqual("set", active.GetAttr("type"));
        Assert.AreEqual("passive", active.GetAttr("xmlns"));
        Assert.AreEqual("s.whatsapp.net", active.GetAttr("to"));
        Assert.IsNotNull(active.GetChild("active"));

        var activeResult = new Node("iq", new Dictionary<string, NodeValue> { ["type"] = "result" }, new Node[] { new("active") });
        Assert.IsTrue(PassiveIq.IsSuccessResponse(activeResult, expectPassive: false));
        Assert.IsFalse(PassiveIq.IsSuccessResponse(activeResult, expectPassive: true));

        var passive = RoundTrip(PassiveIq.BuildPassive("iq-passive-2"));
        Assert.IsNotNull(passive.GetChild("passive"));

        var ping = RoundTrip(PingIq.BuildPing("iq-ping-3"));
        Assert.AreEqual("iq", ping.Tag);
        Assert.AreEqual("get", ping.GetAttr("type"));
        Assert.AreEqual("w:p", ping.GetAttr("xmlns"));
    }

    [TestMethod]
    public void OfflineBatchAndDirtyBits_BuildAndRoundTrip()
    {
        var batch = RoundTrip(OfflineBatchIb.BuildOfflineBatch(200));
        Assert.AreEqual("ib", batch.Tag);
        var batchChild = batch.GetChild("offline_batch");
        Assert.IsNotNull(batchChild);
        Assert.AreEqual("200", batchChild.GetAttr("count"));

        var preview = RoundTrip(new Node("ib", new Node[]
        {
            new("offline_preview", new Dictionary<string, NodeValue> { ["count"] = "42" })
        }));
        Assert.IsTrue(OfflineBatchIb.TryParseOfflinePreview(preview, out int previewCount));
        Assert.AreEqual(42, previewCount);

        var dirty = RoundTrip(DirtyBitsIq.BuildClean(
            "iq-dirty-1",
            new DirtyBit(DirtyBitsIq.TypeGroups, 1779643793),
            new DirtyBit(DirtyBitsIq.TypeSyncdAppState),
            new DirtyBit(DirtyBitsIq.TypeOrgs, 1779643794),
            new DirtyBit(DirtyBitsIq.TypeEventMetadata)));
        Assert.AreEqual("urn:xmpp:whatsapp:dirty", dirty.GetAttr("xmlns"));
        var cleanChildren = dirty.GetChildren("clean").ToList();
        Assert.AreEqual(4, cleanChildren.Count);
        Assert.AreEqual("groups", cleanChildren[0].GetAttr("type"));
        Assert.AreEqual("1779643793", cleanChildren[0].GetAttr("timestamp"));
        Assert.AreEqual("syncd_app_state", cleanChildren[1].GetAttr("type"));
        Assert.IsNull(cleanChildren[1].GetAttr("timestamp"));
        Assert.AreEqual("orgs", cleanChildren[2].GetAttr("type"));
        Assert.AreEqual("1779643794", cleanChildren[2].GetAttr("timestamp"));
        Assert.AreEqual("event_metadata", cleanChildren[3].GetAttr("type"));
        Assert.IsNull(cleanChildren[3].GetAttr("timestamp"));

        Assert.ThrowsException<ArgumentNullException>(() => DirtyBitsIq.BuildClean("iq-dirty-null", (DirtyBit)null!));
    }

    [TestMethod]
    public void PreKeyIqs_BuildAndRoundTrip()
    {
        var countIq = RoundTrip(PreKeyIq.BuildPreKeyCount("iq-pk-count"));
        Assert.AreEqual("encrypt", countIq.GetAttr("xmlns"));
        Assert.IsNotNull(countIq.GetChild("count"));

        var countResp = new Node("iq", new Node[]
        {
            new("count", new Dictionary<string, NodeValue> { ["value"] = "42" })
        });
        Assert.AreEqual(42, PreKeyIq.ParsePreKeyCount(countResp));

        var digestIq = RoundTrip(PreKeyIq.BuildDigestKeyBundle("iq-pk-digest"));
        Assert.IsNotNull(digestIq.GetChild("digest"));

        var targetJid = Jid.PnDevice("15550101001", 0);
        var fetchIq = RoundTrip(PreKeyIq.BuildFetchPreKeys("iq-pk-fetch", [targetJid], reason: "retry"));
        var keyNode = fetchIq.GetChild("key");
        Assert.IsNotNull(keyNode);
        var userNode = keyNode.GetChild("user");
        Assert.IsNotNull(userNode);
        Assert.AreEqual("15550101001@s.whatsapp.net", userNode.GetAttr("jid"));
        Assert.AreEqual("retry", userNode.GetAttr("reason"));

        byte[] idPub = Enumerable.Repeat((byte)0x11, 32).ToArray();
        byte[] sPub = Enumerable.Repeat((byte)0x22, 32).ToArray();
        byte[] sSig = Enumerable.Repeat((byte)0x33, 64).ToArray();
        byte[] otPub = Enumerable.Repeat((byte)0x44, 32).ToArray();

        var uploadIq = RoundTrip(PreKeyIq.BuildUploadPreKeys(
            "iq-pk-upload",
            registrationId: 0x01020304,
            idPub,
            signedPreKeyId: 0x00050607,
            sPub,
            sSig,
            [new PreKeyPairBytes(0x00000809, otPub)]));

        Assert.AreEqual("set", uploadIq.GetAttr("type"));
        Assert.IsNotNull(uploadIq.GetChild("registration"));
        CollectionAssert.AreEqual(
            new byte[] { 0x01, 0x02, 0x03, 0x04 },
            ((NodeContent.BytesContent)uploadIq.GetChild("registration")!.Content!).Bytes);

        var skey = uploadIq.GetChild("skey");
        Assert.IsNotNull(skey);
        CollectionAssert.AreEqual(
            new byte[] { 0x05, 0x06, 0x07 },
            ((NodeContent.BytesContent)skey.GetChild("id")!.Content!).Bytes);

        byte[] digestHash = WhatsApp.Protocol.Signal.PreKeyManager.ComputeKeyBundleDigest(idPub, sPub, sSig, [otPub]);
        var digestResp = RoundTrip(new Node("iq", new Dictionary<string, NodeValue> { ["id"] = "iq-pk-digest", ["type"] = "result" }, new Node[]
        {
            new("digest", new Node[]
            {
                new("registration", StanzaBuilder.EncodeUInt32BigEndian(0x01020304)),
                new("type", new[] { PreKeyIq.DjbKeyType }),
                new("identity", idPub),
                new("skey", new Node[]
                {
                    new("id", StanzaBuilder.EncodeKeyId24(0x00050607)),
                    new("value", sPub),
                    new("signature", sSig)
                }),
                new("list", new Node[]
                {
                    new("key", StanzaBuilder.EncodeKeyId24(0x00000809))
                }),
                new("hash", digestHash)
            })
        }));

        DigestKeyBundle parsedDigest = PreKeyIq.ParseDigestKeyBundle(digestResp);
        Assert.AreEqual(0x01020304u, parsedDigest.RegistrationId);
        Assert.AreEqual(PreKeyIq.DjbKeyType, parsedDigest.KeyType);
        CollectionAssert.AreEqual(idPub, parsedDigest.IdentityKey);
        Assert.AreEqual(0x00050607u, parsedDigest.SignedPreKeyId);
        CollectionAssert.AreEqual(sPub, parsedDigest.SignedPreKeyPublic);
        CollectionAssert.AreEqual(sSig, parsedDigest.SignedPreKeySignature);
        CollectionAssert.AreEqual(new uint[] { 0x00000809u }, parsedDigest.PreKeyIds.ToArray());
        CollectionAssert.AreEqual(digestHash, parsedDigest.Hash);
    }

    [TestMethod]
    public void AppStateUsyncMediaPrivacyBlocklist_BuildAndRoundTrip()
    {
        var appState = RoundTrip(AppStateSyncIq.BuildSync(
            "iq-syncd-1",
            [
                AppStateSyncIq.BuildCollectionRequest("critical_block", version: 12, returnSnapshot: true),
                AppStateSyncIq.BuildCollectionRequest("regular", encodedPatch: [1, 2, 3])
            ],
            authoritative: true));
        Assert.AreEqual("w:sync:app:state", appState.GetAttr("xmlns"));
        var syncNode = appState.GetChild("sync");
        Assert.IsNotNull(syncNode);
        Assert.AreEqual("3", syncNode.GetAttr("data_namespace"));
        var collections = syncNode.GetChildren("collection").ToList();
        Assert.AreEqual(2, collections.Count);
        Assert.AreEqual("12", collections[0].GetAttr("version"));
        Assert.AreEqual("true", collections[0].GetAttr("return_snapshot"));
        Assert.AreEqual("0", collections[1].GetAttr("version"));
        Assert.AreEqual("true", collections[1].GetAttr("return_snapshot"));

        var incremental = AppStateSyncIq.BuildCollectionRequest("regular", version: 5);
        Assert.AreEqual("5", incremental.GetAttr("version"));
        Assert.AreEqual("false", incremental.GetAttr("return_snapshot"));

        var usync = RoundTrip(UsyncIq.BuildDeviceListQuery("iq-usync-1", "sid-1", [Jid.Pn("15550101001")]));
        Assert.AreEqual("usync", usync.GetAttr("xmlns"));
        var usyncChild = usync.GetChild("usync");
        Assert.IsNotNull(usyncChild);
        Assert.AreEqual("sid-1", usyncChild.GetAttr("sid"));
        Assert.IsNotNull(usyncChild.GetChild("query")?.GetChild("devices"));

        var mediaConn = RoundTrip(MediaConnIq.BuildGetMediaConn("iq-mc-1"));
        Assert.AreEqual("w:m", mediaConn.GetAttr("xmlns"));
        Assert.IsNotNull(mediaConn.GetChild("media_conn"));

        var privacySet = RoundTrip(PrivacyIq.BuildSetPrivacy("iq-priv-1", "readreceipts", "all"));
        Assert.AreEqual("privacy", privacySet.GetAttr("xmlns"));
        Assert.AreEqual("readreceipts", privacySet.GetChild("privacy")?.GetChild("category")?.GetAttr("name"));

        var blockIq = RoundTrip(BlocklistIq.BuildUpdateItem("iq-blk-1", Jid.Lid("10000001"), block: true, pnJid: Jid.Pn("15550101001")));
        Assert.AreEqual("blocklist", blockIq.GetAttr("xmlns"));
        Assert.AreEqual("block", blockIq.GetChild("item")?.GetAttr("action"));
    }

    [TestMethod]
    public void AckAndReceiptStanzas_BuildAndRoundTrip()
    {
        var ack = RoundTrip(AckStanza.Build("stz-1", "message", Jid.Pn("15550101001"), type: "sender"));
        Assert.AreEqual("ack", ack.Tag);
        Assert.AreEqual("stz-1", ack.GetAttr("id"));
        Assert.AreEqual("message", ack.GetAttr("class"));
        Assert.AreEqual("sender", ack.GetAttr("type"));

        var receipt = RoundTrip(ReceiptStanza.Build(
            "msg-1",
            new Jid("120363000000000", Server.Group),
            type: ReceiptStanza.TypeRead,
            participant: Jid.Lid("10000001"),
            additionalMessageIds: ["msg-2", "msg-3"]));
        Assert.AreEqual("receipt", receipt.Tag);
        Assert.AreEqual("read", receipt.GetAttr("type"));
        var list = receipt.GetChild("list");
        Assert.IsNotNull(list);
        Assert.AreEqual(2, list.GetChildren("item").Count());

        var histReceipt = RoundTrip(ReceiptStanza.Build("msg-hs", Jid.Lid("10000001"), type: ReceiptStanza.TypeHistSync));
        Assert.AreEqual("receipt", histReceipt.Tag);
        Assert.AreEqual("hist_sync", histReceipt.GetAttr("type"));

        var peerReceipt = RoundTrip(ReceiptStanza.Build("msg-pm", Jid.Lid("10000001"), type: ReceiptStanza.TypePeerMsg));
        Assert.AreEqual("receipt", peerReceipt.Tag);
        Assert.AreEqual("peer_msg", peerReceipt.GetAttr("type"));

        // Canonical delivery receipt omits wire type attribute even when TypeDelivery is passed
        var deliveryReceipt = RoundTrip(ReceiptStanza.Build("msg-del", Jid.Pn("15550101001"), type: ReceiptStanza.TypeDelivery));
        Assert.IsNull(deliveryReceipt.GetAttr("type"));

        // Inactive receipt & meta mode
        var inactiveReceipt = RoundTrip(ReceiptStanza.Build(
            "msg-inact",
            Jid.Pn("15550101001"),
            type: ReceiptStanza.TypeInactive,
            metaMode: (int)ReceiptMetaMode.NoCheckmarkUx));
        Assert.AreEqual(ReceiptStanza.TypeInactive, inactiveReceipt.GetAttr("type"));
        Assert.AreEqual("2", inactiveReceipt.GetChild("meta")?.GetAttr("mode"));

        // Sender / peer_msg omit <meta> even if metaMode > 0
        var senderNoMeta = ReceiptStanza.Build("msg-snd", Jid.Pn("15550101001"), type: ReceiptStanza.TypeSender, metaMode: 2);
        Assert.AreEqual(ReceiptStanza.TypeSender, senderNoMeta.GetAttr("type"));
        Assert.IsNull(senderNoMeta.GetChild("meta"));

        // Status receipt auto-sets class="status", peer_participant_pn, timestamp, subtype (only for read/read-self), sts, bot
        var statusRead = RoundTrip(ReceiptStanza.Build(
            "msg-st",
            new Jid("status", Server.Broadcast),
            type: ReceiptStanza.TypeRead,
            participant: new Jid("10000001", Server.Lid, 2),
            peerParticipantPn: new Jid("15550101001", Server.Pn, 3),
            timestamp: "1700000000",
            subtype: "chat",
            sts: 1699999999,
            botClientThreadId: "thread-1"));
        Assert.AreEqual("status", statusRead.GetAttr("class"));
        Assert.AreEqual("1700000000", statusRead.GetAttr("t"));
        Assert.AreEqual("15550101001@s.whatsapp.net", statusRead.GetAttr("peer_participant_pn"));
        Assert.AreEqual("chat", statusRead.GetAttr("subtype"));
        Assert.AreEqual("1699999999", statusRead.GetAttr("sts"));
        Assert.AreEqual("thread-1", statusRead.GetChild("bot")?.GetAttr("client_thread_id"));

        // Subtype is dropped when type is not read / read-self
        var playedNoSubtype = ReceiptStanza.Build(
            "msg-pl",
            Jid.Pn("15550101001"),
            type: ReceiptStanza.TypePlayed,
            subtype: "chat");
        Assert.IsNull(playedNoSubtype.GetAttr("subtype"));

        // AckStanza drops participant == to and supports recipient + additionalMessageIds
        var ackSameParticipant = RoundTrip(AckStanza.Build(
            "ack-1",
            "receipt",
            Jid.Pn("15550101001"),
            participant: Jid.Pn("15550101001")));
        Assert.IsNull(ackSameParticipant.GetAttr("participant"));

        var botAck = RoundTrip(AckStanza.Build(
            "ack-bot",
            "message",
            Jid.Pn("15550000000"),
            type: "text",
            recipient: new Jid("15550101001", Server.Pn, 4),
            additionalMessageIds: ["ack-bot-2"]));
        Assert.AreEqual("15550101001@s.whatsapp.net", botAck.GetAttr("recipient"));
        Assert.AreEqual("ack-bot-2", botAck.GetChild("list")?.GetChild("item")?.GetAttr("id"));

        // Batching at canonical 256-ID ceiling
        var tooMany = Enumerable.Range(1, ReceiptStanza.MaxBatchSize).Select(i => $"m-{i}").ToArray();
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            ReceiptStanza.Build("m-0", Jid.Pn("15550101001"), additionalMessageIds: tooMany));

        var allIds = Enumerable.Range(0, 260).Select(i => $"m-{i}").ToArray();
        var batches = ReceiptStanza.BuildBatches(allIds, Jid.Pn("15550101001"), type: ReceiptStanza.TypeRead);
        Assert.AreEqual(2, batches.Count);
        Assert.AreEqual("m-0", batches[0].GetAttr("id"));
        Assert.AreEqual(255, batches[0].GetChild("list")?.GetChildren("item").Count());
        Assert.AreEqual("m-256", batches[1].GetAttr("id"));
        Assert.AreEqual(3, batches[1].GetChild("list")?.GetChildren("item").Count());
    }

    private static Node RoundTrip(Node original)
    {
        var encoder = new BinaryEncoder();
        encoder.WriteNode(original);
        byte[] packed = BinaryPacker.Pack(encoder.ToArray());
        byte[] unpacked = BinaryPacker.Unpack(packed);
        var decoder = new BinaryDecoder(unpacked);
        Node decoded = decoder.ReadNode();
        Assert.IsTrue(decoder.IsFinished, $"Expected decoder to consume all bytes for <{original.Tag}>");
        return decoded;
    }
}
