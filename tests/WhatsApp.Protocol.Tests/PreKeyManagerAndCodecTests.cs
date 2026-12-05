using System.Security.Cryptography;
using WhatsApp.Protocol.Noise;
using WhatsApp.Protocol.Signal;

namespace WhatsApp.Protocol.Tests;

[TestClass]
public sealed class PreKeyManagerAndCodecTests
{
    [TestMethod]
    public void PreKeyManager_GeneratesSignedBatchComputesDigestAndRoundTripsRecords()
    {
        var identity = Curve25519.GenerateKeyPair();
        var spk = PreKeyManager.CreateSignedPreKey(id: 7, identity, timestampSeconds: 1_779_643_793);

        Assert.IsTrue(XEdDSA.Verify(identity.PublicKey, PreKeySignalMessage.TagKey(spk.KeyPair.PublicKey), spk.Signature));
        var decodedSpk = PreKeyManager.DecodeSignedPreKeyRecord(spk.RecordBytes);
        Assert.AreEqual(7u, decodedSpk.Id);
        CollectionAssert.AreEqual(spk.KeyPair.PublicKey, decodedSpk.KeyPair.PublicKey);
        CollectionAssert.AreEqual(spk.KeyPair.PrivateKey, decodedSpk.KeyPair.PrivateKey);
        CollectionAssert.AreEqual(spk.Signature, decodedSpk.Signature);
        Assert.AreEqual(1_779_643_793UL, decodedSpk.Timestamp);

        var batch = PreKeyManager.GeneratePreKeys(startId: 100, count: 10);
        Assert.AreEqual(10, batch.Count);
        Assert.AreEqual(109u, batch[^1].Id);
        CollectionAssert.AreEqual(
            batch[3].KeyPair.PublicKey,
            PreKeyManager.TryExtractPreKeyPublicKey(batch[3].RecordBytes));
        Assert.IsNull(PreKeyManager.TryExtractPreKeyPublicKey([0xFF, 0xFF]));

        // Explicit SHA1 concatenation check matching WAWebDigestKeyJob & prekeys.rs
        var uploadItems = PreKeyManager.ToUploadItems(batch);
        Assert.AreEqual(10, uploadItems.Count);
        byte[] digest = PreKeyManager.ComputeKeyBundleDigest(
            identity.PublicKey,
            spk.KeyPair.PublicKey,
            spk.Signature,
            batch.Select(p => p.KeyPair.PublicKey));
        Assert.AreEqual(20, digest.Length);

        byte[] concat =
        [
            .. identity.PublicKey,
            .. spk.KeyPair.PublicKey,
            .. spk.Signature,
            .. batch.SelectMany(p => p.KeyPair.PublicKey)
        ];
        CollectionAssert.AreEqual(SHA1.HashData(concat), digest);
        Assert.IsTrue(PreKeyManager.NeedsReplenishment(4));
        Assert.IsFalse(PreKeyManager.NeedsReplenishment(5));
    }

    [TestMethod]
    public void PreKeyManager_EncodesTaggedPublicKeysAndWrapsIdsAt24BitBorder()
    {
        var identity = Curve25519.GenerateKeyPair();
        var spk = PreKeyManager.CreateSignedPreKey(id: 7, identity, timestampSeconds: 1_779_643_793);

        var spkProto = global::Whatsapp.SignedPreKeyRecordStructure.Parser.ParseFrom(spk.RecordBytes);
        Assert.AreEqual(33, spkProto.PublicKey.Length);
        Assert.AreEqual(0x05, spkProto.PublicKey[0]);

        var nearBorder = PreKeyManager.GeneratePreKeys(startId: PreKeyManager.PreKeyNonInclusiveUpperBorder - 2, count: 4);
        CollectionAssert.AreEqual(
            new[]
            {
                PreKeyManager.PreKeyNonInclusiveUpperBorder - 2,
                PreKeyManager.PreKeyNonInclusiveUpperBorder - 1,
                1u,
                2u
            },
            nearBorder.Select(k => k.Id).ToArray());

        var pkProto = global::Whatsapp.PreKeyRecordStructure.Parser.ParseFrom(nearBorder[0].RecordBytes);
        Assert.AreEqual(33, pkProto.PublicKey.Length);
        Assert.AreEqual(0x05, pkProto.PublicKey[0]);

        var wrappedStart = PreKeyManager.GeneratePreKeys(startId: PreKeyManager.PreKeyNonInclusiveUpperBorder, count: 2);
        CollectionAssert.AreEqual(new[] { 1u, 2u }, wrappedStart.Select(k => k.Id).ToArray());

        Assert.ThrowsException<ArgumentOutOfRangeException>(() => PreKeyManager.GeneratePreKeys(0, 1));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            PreKeyManager.CreateSignedPreKey(PreKeyManager.PreKeyNonInclusiveUpperBorder, identity));
    }

    [TestMethod]
    public void SignalStateCodec_RoundTripsSessionWithPendingPreKeyAndSkippedMessages()
    {
        var aliceId = Curve25519.GenerateKeyPair();
        var bobId = Curve25519.GenerateKeyPair();
        var bobSpk = PreKeyManager.CreateSignedPreKey(11, bobId);
        var bobOtps = PreKeyManager.GeneratePreKeys(200, 1);

        var bundle = new PreKeyBundle(
            RegistrationId: 1111,
            DeviceId: 0,
            bobSpk.Id,
            bobSpk.KeyPair.PublicKey,
            bobSpk.Signature,
            bobId.PublicKey,
            bobOtps[0].Id,
            bobOtps[0].KeyPair.PublicKey);

        SignalSession aliceSession = SignalCipher.InitiateSession(bundle, aliceId, localRegistrationId: 2222);

        // Encrypt #0, #1, #2; deliver #2 first to Bob so Bob stores skipped keys #0 and #1!
        var m0 = SignalCipher.Encrypt(aliceSession, "msg-0"u8, aliceId, 2222);
        var m1 = SignalCipher.Encrypt(aliceSession, "msg-1"u8, aliceId, 2222);
        var m2 = SignalCipher.Encrypt(aliceSession, "msg-2"u8, aliceId, 2222);

        var (d2, bobSession) = SignalCipher.DecryptPreKey(
            PreKeySignalMessage.Parse(m2.Bytes), bobId, bobSpk.KeyPair, bobOtps[0].KeyPair);
        CollectionAssert.AreEqual("msg-2"u8.ToArray(), d2);

        // Persist and reload BOTH Alice and Bob sessions cleanly through SessionStructure protobuf!
        SignalSession reloadedAlice = SignalStateCodec.DeserializeSession(SignalStateCodec.SerializeSession(aliceSession));
        SignalSession reloadedBob = SignalStateCodec.DeserializeSession(SignalStateCodec.SerializeSession(bobSession));

        Assert.AreEqual(2, reloadedBob.SkippedMessageKeys.Count);
        Assert.IsNotNull(reloadedAlice.PendingPreKey);

        // Reloaded Bob still decrypts out-of-order m0 & m1 cleanly and rejects replay of m0!
        var (d0, _) = SignalCipher.DecryptPreKey(
            PreKeySignalMessage.Parse(m0.Bytes), bobId, bobSpk.KeyPair, existingSession: reloadedBob);
        var (d1, _) = SignalCipher.DecryptPreKey(
            PreKeySignalMessage.Parse(m1.Bytes), bobId, bobSpk.KeyPair, existingSession: reloadedBob);
        CollectionAssert.AreEqual("msg-0"u8.ToArray(), d0);
        CollectionAssert.AreEqual("msg-1"u8.ToArray(), d1);
        Assert.ThrowsException<CryptographicException>(() =>
            SignalCipher.DecryptPreKey(PreKeySignalMessage.Parse(m0.Bytes), bobId, bobSpk.KeyPair, existingSession: reloadedBob));

        // Reloaded Bob replies -> Reloaded Alice decrypts, ratchets, and clears PendingPreKey!
        var bobReply = SignalCipher.Encrypt(reloadedBob, "bob-after-restart"u8, bobId, 1111);
        byte[] aliceGot = SignalCipher.DecryptSignal(SignalMessage.Parse(bobReply.Bytes), reloadedAlice, aliceId);
        CollectionAssert.AreEqual("bob-after-restart"u8.ToArray(), aliceGot);
        Assert.IsNull(reloadedAlice.PendingPreKey);
    }

    [TestMethod]
    public void SignalStateCodec_RoundTripsSenderKeyRecordWithSkippedGroupSeeds()
    {
        var sender = new SenderKeyRecord();
        var receiver = new SenderKeyRecord();

        byte[] dist = SenderKeyCipher.CreateDistribution(sender);
        SenderKeyCipher.ProcessDistribution(receiver, dist);

        byte[] g0 = SenderKeyCipher.Encrypt(sender, "grp-0"u8);
        byte[] g1 = SenderKeyCipher.Encrypt(sender, "grp-1"u8);

        // Deliver g1 first so receiver stores skipped seed #0
        CollectionAssert.AreEqual("grp-1"u8.ToArray(), SenderKeyCipher.Decrypt(receiver, g1));

        // Serialize + reload both sender and receiver records through SenderKeyRecordStructure protobuf!
        var reloadedSender = SignalStateCodec.DeserializeSenderKeyRecord(SignalStateCodec.SerializeSenderKeyRecord(sender));
        var reloadedReceiver = SignalStateCodec.DeserializeSenderKeyRecord(SignalStateCodec.SerializeSenderKeyRecord(receiver));

        CollectionAssert.AreEqual("grp-0"u8.ToArray(), SenderKeyCipher.Decrypt(reloadedReceiver, g0));
        Assert.ThrowsException<CryptographicException>(() => SenderKeyCipher.Decrypt(reloadedReceiver, g0));

        byte[] g2 = SenderKeyCipher.Encrypt(reloadedSender, "grp-2-after-restart"u8);
        CollectionAssert.AreEqual("grp-2-after-restart"u8.ToArray(), SenderKeyCipher.Decrypt(reloadedReceiver, g2));
    }

    [TestMethod]
    public void SignalStateCodec_EmitsRecordStructureAndAcceptsTaggedOrLegacySessionStructure()
    {
        var aliceId = Curve25519.GenerateKeyPair();
        var bobId = Curve25519.GenerateKeyPair();
        var bobSpk = PreKeyManager.CreateSignedPreKey(19, bobId);
        var bundle = new PreKeyBundle(1111, 0, bobSpk.Id, bobSpk.KeyPair.PublicKey, bobSpk.Signature, bobId.PublicKey);

        SignalSession session = SignalCipher.InitiateSession(bundle, aliceId, 2222);
        byte[] encoded = SignalStateCodec.SerializeSession(session);

        // Verify canonical RecordStructure envelope parses cleanly
        var recordProto = global::Whatsapp.RecordStructure.Parser.ParseFrom(encoded);
        Assert.IsNotNull(recordProto.CurrentSession);

        // Legacy bare SessionStructure with 0x05-tagged 33B Curve25519 keys still deserializes cleanly
        var taggedBare = recordProto.CurrentSession.Clone();
        taggedBare.LocalIdentityPublic = Google.Protobuf.ByteString.CopyFrom(PreKeySignalMessage.TagKey(aliceId.PublicKey));
        taggedBare.RemoteIdentityPublic = Google.Protobuf.ByteString.CopyFrom(PreKeySignalMessage.TagKey(bobId.PublicKey));
        SignalSession fromLegacy = SignalStateCodec.DeserializeSession(Google.Protobuf.MessageExtensions.ToByteArray(taggedBare));

        CollectionAssert.AreEqual(aliceId.PublicKey, fromLegacy.LocalIdentity);
        CollectionAssert.AreEqual(bobId.PublicKey, fromLegacy.RemoteIdentity);
    }

    [TestMethod]
    public void SignalStateCodec_EmitsTaggedKeysAndValidatesVersionAndKeyLengths()
    {
        var aliceId = Curve25519.GenerateKeyPair();
        var bobId = Curve25519.GenerateKeyPair();
        var bobSpk = PreKeyManager.CreateSignedPreKey(21, bobId);
        var bundle = new PreKeyBundle(1111, 0, bobSpk.Id, bobSpk.KeyPair.PublicKey, bobSpk.Signature, bobId.PublicKey);

        SignalSession session = SignalCipher.InitiateSession(bundle, aliceId, 2222);
        byte[] encoded = SignalStateCodec.SerializeSession(session);
        var recordProto = global::Whatsapp.RecordStructure.Parser.ParseFrom(encoded);
        Assert.AreEqual(33, recordProto.CurrentSession.LocalIdentityPublic.Length);
        Assert.AreEqual(0x05, recordProto.CurrentSession.LocalIdentityPublic[0]);
        Assert.AreEqual(33, recordProto.CurrentSession.RemoteIdentityPublic.Length);
        Assert.AreEqual(0x05, recordProto.CurrentSession.RemoteIdentityPublic[0]);
        Assert.AreEqual(33, recordProto.CurrentSession.SenderChain.SenderRatchetKey.Length);
        Assert.AreEqual(0x05, recordProto.CurrentSession.SenderChain.SenderRatchetKey[0]);

        // Bad sessionVersion (< 3 or > 4)
        var badVer = recordProto.Clone();
        badVer.CurrentSession.SessionVersion = 5;
        Assert.ThrowsException<InvalidDataException>(() =>
            SignalStateCodec.DeserializeSession(Google.Protobuf.MessageExtensions.ToByteArray(badVer)));

        // Truncated rootKey
        var badRoot = recordProto.Clone();
        badRoot.CurrentSession.RootKey = Google.Protobuf.ByteString.CopyFrom(new byte[16]);
        Assert.ThrowsException<InvalidDataException>(() =>
            SignalStateCodec.DeserializeSession(Google.Protobuf.MessageExtensions.ToByteArray(badRoot)));

        // Missing senderChain.chainKey
        var missingChainKey = recordProto.Clone();
        missingChainKey.CurrentSession.SenderChain.ChainKey = null;
        Assert.ThrowsException<InvalidDataException>(() =>
            SignalStateCodec.DeserializeSession(Google.Protobuf.MessageExtensions.ToByteArray(missingChainKey)));

        // Bad messageKey IV length
        var badMk = recordProto.Clone();
        badMk.CurrentSession.ReceiverChains.Add(new global::Whatsapp.SessionStructure.Types.Chain
        {
            SenderRatchetKey = Google.Protobuf.ByteString.CopyFrom(PreKeySignalMessage.TagKey(bobSpk.KeyPair.PublicKey)),
            ChainKey = new global::Whatsapp.SessionStructure.Types.Chain.Types.ChainKey
            {
                Index = 0,
                Key = Google.Protobuf.ByteString.CopyFrom(new byte[32])
            },
            MessageKeys =
            {
                new global::Whatsapp.SessionStructure.Types.Chain.Types.MessageKey
                {
                    Index = 0,
                    CipherKey = Google.Protobuf.ByteString.CopyFrom(new byte[32]),
                    MacKey = Google.Protobuf.ByteString.CopyFrom(new byte[32]),
                    Iv = Google.Protobuf.ByteString.CopyFrom(new byte[8])
                }
            }
        });
        Assert.ThrowsException<InvalidDataException>(() =>
            SignalStateCodec.DeserializeSession(Google.Protobuf.MessageExtensions.ToByteArray(badMk)));

        // SenderKeyRecord: 0x05-tagged signing public key + seed length validation
        var sender = new SenderKeyRecord();
        SenderKeyCipher.CreateDistribution(sender);
        byte[] skBytes = SignalStateCodec.SerializeSenderKeyRecord(sender);
        var skProto = global::Whatsapp.SenderKeyRecordStructure.Parser.ParseFrom(skBytes);
        Assert.AreEqual(33, skProto.SenderKeyStates[0].SenderSigningKey.Public.Length);
        Assert.AreEqual(0x05, skProto.SenderKeyStates[0].SenderSigningKey.Public[0]);

        var badSkSeed = skProto.Clone();
        badSkSeed.SenderKeyStates[0].SenderChainKey.Seed = Google.Protobuf.ByteString.CopyFrom(new byte[16]);
        Assert.ThrowsException<InvalidDataException>(() =>
            SignalStateCodec.DeserializeSenderKeyRecord(Google.Protobuf.MessageExtensions.ToByteArray(badSkSeed)));
    }
}
