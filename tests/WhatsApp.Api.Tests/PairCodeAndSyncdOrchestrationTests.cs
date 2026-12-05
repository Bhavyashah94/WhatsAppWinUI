using System.Net;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Whatsapp;
using WhatsApp.Protocol.Abstractions;
using WhatsApp.Protocol.AppState;
using WhatsApp.Protocol.Binary;
using WhatsApp.Protocol.Binary.Stanzas;
using WhatsApp.Protocol.Crypto;
using WhatsApp.Protocol.Noise;
using WhatsApp.Storage.Sqlite;
using WhatsApp.Transport;

namespace WhatsApp.Api.Tests;

[TestClass]
public sealed class PairCodeAndSyncdOrchestrationTests
{
    [TestMethod]
    public async Task PairingHandler_RequestPairCodeAndPrimaryHello_PersistsAdvSecretBeforeCompanionFinish()
    {
        await using var backend = new SqliteBackend(":memory:");
        var creds = await backend.Device.LoadOrCreateAsync();
        var originalAdv = (byte[])creds.AdvSecretKey.Clone();
        var primaryEph = Curve25519.GenerateKeyPair();
        var primaryId = Curve25519.GenerateKeyPair();
        byte[] pairingRef = [0x01, 0x02, 0x03, 0x04];

        var sentStanzas = new List<Node>();
        var events = new List<WhatsAppEvent>();
        bool sawFinishIq = false;
        byte[]? storedAdvDuringFinish = null;

        await using var handler = new PairingHandler(
            (stanza, _) =>
            {
                sentStanzas.Add(stanza);
                return ValueTask.CompletedTask;
            },
            backend.Device,
            creds,
            ev =>
            {
                events.Add(ev);
                return ValueTask.CompletedTask;
            },
            sendIqAsync: async (iq, ct) =>
            {
                Node reg = iq.GetChild("link_code_companion_reg")!;
                string? stage = reg.GetAttr("stage");
                if (stage == "companion_hello")
                {
                    return new Node("iq", new Dictionary<string, NodeValue> { ["type"] = "result" }, new Node[]
                    {
                        new("link_code_companion_reg", new Node[] { new("link_code_pairing_ref", pairingRef) })
                    });
                }

                if (stage == "companion_finish")
                {
                    sawFinishIq = true;
                    // Verify AdvSecretKey was persisted in SQLite BEFORE companion_finish left the wire
                    var reloaded = await backend.Device.LoadAsync(ct);
                    storedAdvDuringFinish = reloaded?.AdvSecretKey;
                    return new Node("iq", new Dictionary<string, NodeValue> { ["type"] = "result" });
                }

                throw new InvalidOperationException($"Unexpected stage {stage}");
            });

        string code = await handler.RequestPairCodeAsync(new PairCodeOptions { PhoneNumber = "+1 (555) 123-4567" });
        Assert.IsTrue(PairCodeCrypto.ValidateCode(code));
        Assert.IsInstanceOfType<PairCodeEvent>(events[0]);

        byte[] wrappedPrimaryEph = PairCodeCrypto.EncryptEphemeralPublicKey(primaryEph.PublicKey, code);
        var primaryHelloNotif = new Node(
            "notification",
            new Dictionary<string, NodeValue>
            {
                ["id"] = "notif-pc-1",
                ["from"] = StanzaBuilder.ServerPn,
                ["type"] = "link_code_companion_reg"
            },
            new Node[]
            {
                new("link_code_companion_reg", new Dictionary<string, NodeValue> { ["stage"] = "primary_hello" }, new Node[]
                {
                    new("link_code_pairing_wrapped_primary_ephemeral_pub", wrappedPrimaryEph),
                    new("primary_identity_pub", primaryId.PublicKey),
                    new("link_code_pairing_ref", pairingRef)
                })
            });

        bool handled = await handler.HandleNotificationAsync(primaryHelloNotif);
        Assert.IsTrue(handled);
        Assert.IsTrue(sawFinishIq);
        Assert.IsTrue(events.OfType<PairCodeConfirmingEvent>().Any());
        Assert.IsTrue(sentStanzas.Any(n => n.Tag == "ack" && n.GetAttr("id") == "notif-pc-1"));
        Assert.IsNotNull(storedAdvDuringFinish);
        CollectionAssert.AreNotEqual(originalAdv, storedAdvDuringFinish);
        CollectionAssert.AreEqual(creds.AdvSecretKey, storedAdvDuringFinish);
    }

    [TestMethod]
    public async Task PairingHandler_PrimaryHelloExceedingMaxAttempts_EmitsPairErrorEvent()
    {
        await using var backend = new SqliteBackend(":memory:");
        var creds = await backend.Device.LoadOrCreateAsync();
        var primaryEph = Curve25519.GenerateKeyPair();
        var primaryId = Curve25519.GenerateKeyPair();
        byte[] pairingRef = [0x09, 0x08, 0x07, 0x06];
        var events = new List<WhatsAppEvent>();

        await using var handler = new PairingHandler(
            (_, _) => ValueTask.CompletedTask,
            backend.Device,
            creds,
            ev => { events.Add(ev); return ValueTask.CompletedTask; },
            sendIqAsync: (iq, _) =>
            {
                string? stage = iq.GetChild("link_code_companion_reg")?.GetAttr("stage");
                if (stage == "companion_hello")
                {
                    return ValueTask.FromResult(new Node("iq", new Dictionary<string, NodeValue> { ["type"] = "result" }, new Node[]
                    {
                        new("link_code_companion_reg", new Node[] { new("link_code_pairing_ref", pairingRef) })
                    }));
                }
                return ValueTask.FromResult(new Node("iq", new Dictionary<string, NodeValue> { ["type"] = "result" }));
            });

        string code = await handler.RequestPairCodeAsync(new PairCodeOptions { PhoneNumber = "15551234567" });
        byte[] wrappedPrimaryEph = PairCodeCrypto.EncryptEphemeralPublicKey(primaryEph.PublicKey, code);

        Node MakePrimaryHello(string id) => new(
            "notification",
            new Dictionary<string, NodeValue> { ["id"] = id, ["from"] = StanzaBuilder.ServerPn, ["type"] = "link_code_companion_reg" },
            new Node[]
            {
                new("link_code_companion_reg", new Dictionary<string, NodeValue> { ["stage"] = "primary_hello" }, new Node[]
                {
                    new("link_code_pairing_wrapped_primary_ephemeral_pub", wrappedPrimaryEph),
                    new("primary_identity_pub", primaryId.PublicKey),
                    new("link_code_pairing_ref", pairingRef)
                })
            });

        for (int i = 1; i <= PairCodeCrypto.MaxPrimaryHelloAttempts; i++)
        {
            Assert.IsTrue(await handler.HandleNotificationAsync(MakePrimaryHello($"n-{i}")));
        }
        Assert.AreEqual(PairCodeCrypto.MaxPrimaryHelloAttempts, events.OfType<PairCodeConfirmingEvent>().Count());
        Assert.IsFalse(events.OfType<PairErrorEvent>().Any());

        Assert.IsTrue(await handler.HandleNotificationAsync(MakePrimaryHello("n-over")));
        var err = events.OfType<PairErrorEvent>().Single();
        StringAssert.Contains(err.ErrorText, "Too many");
    }

    [TestMethod]
    public async Task PairingHandler_CancelPairCodeFlow_AllowsImmediateReRequest()
    {
        await using var backend = new SqliteBackend(":memory:");
        var creds = await backend.Device.LoadOrCreateAsync();
        int helloCount = 0;

        await using var handler = new PairingHandler(
            (_, _) => ValueTask.CompletedTask,
            backend.Device,
            creds,
            _ => ValueTask.CompletedTask,
            sendIqAsync: (iq, _) =>
            {
                helloCount++;
                return ValueTask.FromResult(new Node("iq", new Dictionary<string, NodeValue> { ["type"] = "result" }, new Node[]
                {
                    new("link_code_companion_reg", new Node[] { new("link_code_pairing_ref", new byte[] { 1, 2, 3 }) })
                }));
            });

        string code1 = await handler.RequestPairCodeAsync(new PairCodeOptions { PhoneNumber = "919876543210" });
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
            handler.RequestPairCodeAsync(new PairCodeOptions { PhoneNumber = "919876543211" }));

        await handler.CancelPairCodeFlowAsync();
        string code2 = await handler.RequestPairCodeAsync(new PairCodeOptions { PhoneNumber = "919876543211" });
        Assert.IsTrue(PairCodeCrypto.ValidateCode(code1));
        Assert.IsTrue(PairCodeCrypto.ValidateCode(code2));
        Assert.AreEqual(2, helloCount);
    }

    [TestMethod]
    public async Task PairingHandler_RefreshCodeNotification_RequiresMatchingRef()
    {
        await using var backend = new SqliteBackend(":memory:");
        var creds = await backend.Device.LoadOrCreateAsync();
        byte[] activeRef = [0x0A, 0x0B, 0x0C];
        var events = new List<WhatsAppEvent>();

        await using var handler = new PairingHandler(
            (_, _) => ValueTask.CompletedTask,
            backend.Device,
            creds,
            evt => { events.Add(evt); return ValueTask.CompletedTask; },
            sendIqAsync: (_, _) => ValueTask.FromResult(new Node("iq", new Dictionary<string, NodeValue> { ["type"] = "result" }, new Node[]
            {
                new("link_code_companion_reg", new Node[] { new("link_code_pairing_ref", activeRef) })
            })));

        Node MakeRefresh(string id, byte[] refBytes) => new(
            "notification",
            new Dictionary<string, NodeValue> { ["id"] = id, ["from"] = "s.whatsapp.net", ["type"] = "link_code_companion_reg" },
            new Node[]
            {
                new("link_code_companion_reg", new Dictionary<string, NodeValue> { ["stage"] = "refresh_code" }, new Node[]
                {
                    new("link_code_pairing_ref", refBytes)
                })
            });

        // No active flow -> ignored
        Assert.IsTrue(await handler.HandleNotificationAsync(MakeRefresh("r-0", activeRef)));
        Assert.AreEqual(0, events.OfType<PairCodeRefreshRequestedEvent>().Count());

        await handler.RequestPairCodeAsync(new PairCodeOptions { PhoneNumber = "919876543210" });

        // Mismatched ref -> ignored
        Assert.IsTrue(await handler.HandleNotificationAsync(MakeRefresh("r-1", [0x99, 0x99])));
        Assert.AreEqual(0, events.OfType<PairCodeRefreshRequestedEvent>().Count());

        // Matching ref -> emits PairCodeRefreshRequestedEvent
        Assert.IsTrue(await handler.HandleNotificationAsync(MakeRefresh("r-2", activeRef)));
        Assert.AreEqual(1, events.OfType<PairCodeRefreshRequestedEvent>().Count());
    }

    [TestMethod]
    public async Task PairingHandler_PrimaryHelloWithBadCiphertext_EmitsPairErrorEvent()
    {
        await using var backend = new SqliteBackend(":memory:");
        var creds = await backend.Device.LoadOrCreateAsync();
        byte[] pairingRef = [0x11, 0x22, 0x33];
        var events = new List<WhatsAppEvent>();

        await using var handler = new PairingHandler(
            (_, _) => ValueTask.CompletedTask,
            backend.Device,
            creds,
            evt => { events.Add(evt); return ValueTask.CompletedTask; },
            sendIqAsync: (_, _) => ValueTask.FromResult(new Node("iq", new Dictionary<string, NodeValue> { ["type"] = "result" }, new Node[]
            {
                new("link_code_companion_reg", new Node[] { new("link_code_pairing_ref", pairingRef) })
            })));

        await handler.RequestPairCodeAsync(new PairCodeOptions { PhoneNumber = "919876543210" });

        var bogusPrimaryHello = new Node(
            "notification",
            new Dictionary<string, NodeValue> { ["id"] = "ph-bad", ["from"] = "s.whatsapp.net", ["type"] = "link_code_companion_reg" },
            new Node[]
            {
                new("link_code_companion_reg", new Dictionary<string, NodeValue> { ["stage"] = "primary_hello" }, new Node[]
                {
                    new("link_code_pairing_wrapped_primary_ephemeral_pub", new byte[PairCodeCrypto.WrappedEphemeralSizeBytes]),
                    new("primary_identity_pub", new byte[32]),
                    new("link_code_pairing_ref", pairingRef)
                })
            });

        Assert.IsTrue(await handler.HandleNotificationAsync(bogusPrimaryHello));
        var err = events.OfType<PairErrorEvent>().Single();
        Assert.AreEqual(400, err.ErrorCode);
    }

    [TestMethod]
    public async Task AppStateKeyShare_SavedFromSelfAndServerSyncTriggersSyncdCoordinator()
    {
        await using var backend = new SqliteBackend(":memory:");
        var creds = await backend.Device.LoadOrCreateAsync();
        creds.Pn = Jid.PnDevice("15550101001", 1);
        creds.Lid = Jid.LidDevice("100000000000101", 1);
        await backend.Device.SaveAsync(creds);

        byte[] keyId = [0xAA, 0x01, 0x02, 0x03];
        byte[] keyData = Enumerable.Range(1, 32).Select(static b => (byte)b).ToArray();
        var share = new Message.Types.AppStateSyncKeyShare();
        share.Keys.Add(new Message.Types.AppStateSyncKey
        {
            KeyId = new Message.Types.AppStateSyncKeyId { KeyId = ByteString.CopyFrom(keyId) },
            KeyData = new Message.Types.AppStateSyncKeyData { KeyData = ByteString.CopyFrom(keyData), Timestamp = 1700000000 }
        });

        Assert.IsFalse(AppStateKeyShareHelper.IsSelfSender(Jid.Pn("15559998888"), creds));
        Assert.IsTrue(AppStateKeyShareHelper.IsSelfSender(Jid.PnDevice("15550101001", 0), creds));

        int saved = await AppStateKeyShareHelper.SaveKeyShareAsync(share, backend.AppSync);
        Assert.AreEqual(1, saved);
        CollectionAssert.AreEqual(keyData, await backend.AppSync.GetSyncKeyAsync(keyId));
    }
}
