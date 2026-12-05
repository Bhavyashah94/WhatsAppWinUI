using System.Security.Cryptography;
using WhatsApp.Protocol.Abstractions;
using WhatsApp.Protocol.Binary;
using WhatsApp.Protocol.Binary.Stanzas;
using WhatsApp.Protocol.HistorySync;
using WhatsApp.Protocol.Noise;
using WhatsApp.Protocol.Signal;
using WhatsApp.Storage.Sqlite;
using LocalWirePair = WhatsApp.Api.Tests.UsyncAndNotificationOrchestrationTests.LocalWirePair;

namespace WhatsApp.Api.Tests;

[TestClass]
public sealed class PreKeyFetchClientTests
{
    private static Node BuildPreKeyUserNode(Jid jid, DeviceCredentials creds, uint preKeyId, byte[] preKeyPub, byte[]? signatureOverride = null) =>
        new("user", new Dictionary<string, NodeValue> { ["jid"] = jid }, new Node[]
        {
            new("registration", StanzaBuilder.EncodeUInt32BigEndian(creds.RegistrationId)),
            new("type", new[] { PreKeyIq.DjbKeyType }),
            new("identity", creds.IdentityKey.PublicKey),
            new("key", new Node[] { new("id", StanzaBuilder.EncodeKeyId24(preKeyId)), new("value", preKeyPub) }),
            new("skey", new Node[]
            {
                new("id", StanzaBuilder.EncodeKeyId24(creds.SignedPreKeyId)),
                new("value", creds.SignedPreKey.PublicKey),
                new("signature", signatureOverride ?? creds.SignedPreKeySignature)
            })
        });

    [TestMethod]
    public async Task EnsureSessionsAsync_IqLevel406OnCompanionOnlyBatch_RejectsAndEvictsDeviceList()
    {
        await using var backend = new SqliteBackend(":memory:");
        DeviceCredentials creds = await backend.Device.LoadOrCreateAsync();
        await backend.Protocol.SaveDeviceListAsync("15550001001@s.whatsapp.net", [0, 1]);

        var lidPn = new LidPnCache();
        await using var wire = new LocalWirePair();
        await using var router = new StanzaRouter(wire.Socket, wire.Iq, new StanzaHandlers());
        var prekeys = new PreKeyFetchClient(wire.Iq, backend, lidPn, creds);

        Jid companion = Jid.PnDevice("15550001001", 1);
        Task<SessionEnsureResult> task = prekeys.EnsureSessionsAsync([companion]);

        Node req = await wire.ReadClientNodeAsync();
        wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue>
        {
            ["id"] = req.GetAttr("id")!,
            ["type"] = "error"
        }, new[]
        {
            new Node("error", new Dictionary<string, NodeValue>
            {
                ["code"] = "406",
                ["text"] = "not-acceptable"
            })
        }));

        SessionEnsureResult result = await task;
        Assert.AreEqual(0, result.Sessions.Count);
        Assert.AreEqual(1, result.RejectedDevices.Count);
        Assert.AreEqual(companion, result.RejectedDevices[0].DeviceJid);
        Assert.AreEqual(406, result.RejectedDevices[0].Code);
        Assert.AreEqual(0, (await backend.Protocol.GetDeviceListAsync("15550001001@s.whatsapp.net")).Count);
    }

    [TestMethod]
    public async Task EnsureSessionsAsync_IqLevel406WithPrimaryDevice_ThrowsIqException()
    {
        await using var backend = new SqliteBackend(":memory:");
        DeviceCredentials creds = await backend.Device.LoadOrCreateAsync();
        var lidPn = new LidPnCache();
        await using var wire = new LocalWirePair();
        await using var router = new StanzaRouter(wire.Socket, wire.Iq, new StanzaHandlers());
        var prekeys = new PreKeyFetchClient(wire.Iq, backend, lidPn, creds);

        Jid primary = Jid.PnDevice("15550001002", 0);
        Task<SessionEnsureResult> task = prekeys.EnsureSessionsAsync([primary]);

        Node req = await wire.ReadClientNodeAsync();
        wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue>
        {
            ["id"] = req.GetAttr("id")!,
            ["type"] = "error"
        }, new[]
        {
            new Node("error", new Dictionary<string, NodeValue>
            {
                ["code"] = "406",
                ["text"] = "not-acceptable"
            })
        }));

        var ex = await Assert.ThrowsExceptionAsync<IqException>(() => task);
        Assert.AreEqual(406, ex.ErrorCode);
    }

    [TestMethod]
    public async Task EnsureSessionsAsync_InvalidSignatureOnOneDevice_DoesNotAbortOtherDevicesInBatch()
    {
        await using var aliceDb = new SqliteBackend(":memory:");
        DeviceCredentials aliceCreds = await aliceDb.Device.LoadOrCreateAsync();
        await using var bobDb = new SqliteBackend(":memory:");
        DeviceCredentials bobCreds = await bobDb.Device.LoadOrCreateAsync();
        await using var carolDb = new SqliteBackend(":memory:");
        DeviceCredentials carolCreds = await carolDb.Device.LoadOrCreateAsync();

        var lidPn = new LidPnCache();
        await using var wire = new LocalWirePair();
        await using var router = new StanzaRouter(wire.Socket, wire.Iq, new StanzaHandlers());
        var prekeys = new PreKeyFetchClient(wire.Iq, aliceDb, lidPn, aliceCreds);

        Jid bobJid = Jid.PnDevice("15550002001", 0);
        Jid carolJid = Jid.PnDevice("15550002002", 0);
        byte[] badSig = new byte[64];
        RandomNumberGenerator.Fill(badSig);

        Task<SessionEnsureResult> task = prekeys.EnsureSessionsAsync([bobJid, carolJid]);
        Node req = await wire.ReadClientNodeAsync();

        wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue>
        {
            ["id"] = req.GetAttr("id")!,
            ["type"] = "result"
        }, new[]
        {
            new Node("list", new[]
            {
                BuildPreKeyUserNode(bobJid, bobCreds, 1, Curve25519.GenerateKeyPair().PublicKey, signatureOverride: badSig),
                BuildPreKeyUserNode(carolJid, carolCreds, 1, Curve25519.GenerateKeyPair().PublicKey)
            })
        }));

        SessionEnsureResult result = await task;
        Assert.IsFalse(result.Sessions.ContainsKey(bobJid));
        Assert.IsTrue(result.Sessions.ContainsKey(carolJid));
    }
}
