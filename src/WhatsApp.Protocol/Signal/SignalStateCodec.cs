using Google.Protobuf;
using Whatsapp;
using WhatsApp.Protocol.Noise;

namespace WhatsApp.Protocol.Signal;

/// <summary>
/// Protobuf persistence codecs for <see cref="SignalSession"/> (<see cref="RecordStructure"/> / <see cref="SessionStructure"/>)
/// and <see cref="SenderKeyRecord"/> (<see cref="SenderKeyRecordStructure"/>).
/// </summary>
public static class SignalStateCodec
{
    public static byte[] SerializeSession(SignalSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        var proto = new SessionStructure
        {
            SessionVersion = session.Version,
            LocalIdentityPublic = ByteString.CopyFrom(PreKeySignalMessage.TagKey(session.LocalIdentity)),
            RemoteIdentityPublic = ByteString.CopyFrom(PreKeySignalMessage.TagKey(session.RemoteIdentity)),
            RootKey = ByteString.CopyFrom(session.RootKey),
            PreviousCounter = session.PreviousSendCounter,
            RemoteRegistrationId = session.RemoteRegistrationId,
            LocalRegistrationId = session.LocalRegistrationId
        };

        if (session.AliceBaseKey is { Length: > 0 } aliceBase)
        {
            proto.AliceBaseKey = ByteString.CopyFrom(PreKeySignalMessage.TagKey(aliceBase));
        }

        if (session.PendingPreKey is { } pending)
        {
            var pkProto = new SessionStructure.Types.PendingPreKey
            {
                SignedPreKeyId = unchecked((int)pending.SignedPreKeyId),
                BaseKey = ByteString.CopyFrom(PreKeySignalMessage.TagKey(pending.BaseKey))
            };
            if (pending.PreKeyId is uint preKeyId)
            {
                pkProto.PreKeyId = preKeyId;
            }
            proto.PendingPreKey = pkProto;
        }

        if (session.SenderChain is { } sender)
        {
            proto.SenderChain = new SessionStructure.Types.Chain
            {
                SenderRatchetKey = ByteString.CopyFrom(PreKeySignalMessage.TagKey(sender.RatchetKeyPair.PublicKey)),
                SenderRatchetKeyPrivate = ByteString.CopyFrom(sender.RatchetKeyPair.PrivateKey),
                ChainKey = new SessionStructure.Types.Chain.Types.ChainKey
                {
                    Index = sender.Index,
                    Key = ByteString.CopyFrom(sender.ChainKey)
                }
            };
        }

        foreach (var recv in session.ReceiverChains)
        {
            var chainProto = new SessionStructure.Types.Chain
            {
                SenderRatchetKey = ByteString.CopyFrom(PreKeySignalMessage.TagKey(recv.RatchetPublicKey)),
                ChainKey = new SessionStructure.Types.Chain.Types.ChainKey
                {
                    Index = recv.Index,
                    Key = ByteString.CopyFrom(recv.ChainKey)
                }
            };

            string ratchetHex = Convert.ToHexString(recv.RatchetPublicKey);
            foreach (var ((keyHex, counter), materialOrSeed) in session.SkippedMessageKeys)
            {
                if (!string.Equals(keyHex, ratchetHex, StringComparison.Ordinal))
                {
                    continue;
                }

                byte[] cipherKey;
                byte[] macKey;
                byte[] iv;
                if (materialOrSeed.Length == 80)
                {
                    cipherKey = materialOrSeed[..32];
                    macKey = materialOrSeed[32..64];
                    iv = materialOrSeed[64..80];
                }
                else
                {
                    SignalCipher.ExpandMessageKeys(materialOrSeed, out cipherKey, out macKey, out iv);
                }

                chainProto.MessageKeys.Add(new SessionStructure.Types.Chain.Types.MessageKey
                {
                    Index = counter,
                    CipherKey = ByteString.CopyFrom(cipherKey),
                    MacKey = ByteString.CopyFrom(macKey),
                    Iv = ByteString.CopyFrom(iv)
                });
            }

            proto.ReceiverChains.Add(chainProto);
        }

        return new RecordStructure
        {
            CurrentSession = proto
        }.ToByteArray();
    }

    public static SignalSession DeserializeSession(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            throw new InvalidDataException("Empty Signal session bytes.");
        }

        // Canonical format wraps SessionStructure inside RecordStructure (field 1, wire type 2 = 0x0A);
        // keep bare SessionStructure fallback (field 1, varint 0x08) for backwards compatibility.
        SessionStructure proto;
        if (bytes[0] != 0x08)
        {
            var record = RecordStructure.Parser.ParseFrom(bytes);
            proto = record.CurrentSession
                ?? throw new InvalidDataException("RecordStructure is missing currentSession.");
        }
        else
        {
            proto = SessionStructure.Parser.ParseFrom(bytes);
        }
        uint version = proto.HasSessionVersion ? proto.SessionVersion : 3u;
        if (version < 3u || version > 4u)
        {
            throw new InvalidDataException($"Signal: bad session version {version}.");
        }

        var session = new SignalSession
        {
            Version = (byte)version,
            LocalRegistrationId = proto.LocalRegistrationId,
            RemoteRegistrationId = proto.RemoteRegistrationId,
            LocalIdentity = StripAndRequirePubKey(proto.LocalIdentityPublic, "localIdentityPublic"),
            RemoteIdentity = StripAndRequirePubKey(proto.RemoteIdentityPublic, "remoteIdentityPublic"),
            RootKey = RequireBytes(proto.RootKey, 32, "rootKey"),
            PreviousSendCounter = proto.PreviousCounter,
            AliceBaseKey = proto.HasAliceBaseKey
                ? StripAndRequirePubKey(proto.AliceBaseKey, "aliceBaseKey")
                : null
        };

        if (proto.PendingPreKey is { } pending)
        {
            session.PendingPreKey = new PendingPreKeyInfo(
                pending.HasPreKeyId ? pending.PreKeyId : null,
                unchecked((uint)pending.SignedPreKeyId),
                StripAndRequirePubKey(pending.BaseKey, "pendingPreKey.baseKey"));
        }

        if (proto.SenderChain is { } sender)
        {
            var chainKey = sender.ChainKey
                ?? throw new InvalidDataException("Signal: protobuf is missing senderChain.chainKey.");
            session.SenderChain = new SignalSenderChain
            {
                RatchetKeyPair = new KeyPair(
                    RequireBytes(sender.SenderRatchetKeyPrivate, 32, "senderChain.senderRatchetKeyPrivate"),
                    StripAndRequirePubKey(sender.SenderRatchetKey, "senderChain.senderRatchetKey")),
                ChainKey = RequireBytes(chainKey.Key, 32, "senderChain.chainKey.key"),
                Index = chainKey.Index
            };
        }

        foreach (var recvProto in proto.ReceiverChains)
        {
            var chainKey = recvProto.ChainKey
                ?? throw new InvalidDataException("Signal: protobuf is missing receiverChains[].chainKey.");
            byte[] ratchetPub = StripAndRequirePubKey(recvProto.SenderRatchetKey, "receiverChains[].senderRatchetKey");
            session.ReceiverChains.Add(new SignalReceivingChain
            {
                RatchetPublicKey = ratchetPub,
                ChainKey = RequireBytes(chainKey.Key, 32, "receiverChains[].chainKey.key"),
                Index = chainKey.Index
            });

            if (recvProto.MessageKeys.Count > 0)
            {
                var skipped = new List<(uint Counter, byte[] Material)>(recvProto.MessageKeys.Count);
                foreach (var mk in recvProto.MessageKeys)
                {
                    if (mk.CipherKey.Length != 32 || mk.MacKey.Length != 32 || mk.Iv.Length != 16)
                    {
                        throw new InvalidDataException(
                            $"Signal: invalid messageKey lengths (cipher={mk.CipherKey.Length}, mac={mk.MacKey.Length}, iv={mk.Iv.Length}).");
                    }

                    byte[] combined80 = new byte[80];
                    mk.CipherKey.Span.CopyTo(combined80);
                    mk.MacKey.Span.CopyTo(combined80.AsSpan(32));
                    mk.Iv.Span.CopyTo(combined80.AsSpan(64));
                    skipped.Add((mk.Index, combined80));
                }
                session.StoreSkippedKeys(ratchetPub, skipped);
            }
        }

        return session;
    }

    public static byte[] SerializeSenderKeyRecord(SenderKeyRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        var proto = new SenderKeyRecordStructure();
        foreach (var state in record.States)
        {
            var stateProto = new SenderKeyStateStructure
            {
                SenderKeyId = state.Id,
                SenderChainKey = new SenderKeyStateStructure.Types.SenderChainKey
                {
                    Iteration = state.Iteration,
                    Seed = ByteString.CopyFrom(state.ChainKey)
                },
                SenderSigningKey = new SenderKeyStateStructure.Types.SenderSigningKey
                {
                    Public = ByteString.CopyFrom(PreKeySignalMessage.TagKey(state.SigningPublicKey))
                }
            };

            if (state.SigningPrivateKey is { Length: > 0 } priv)
            {
                stateProto.SenderSigningKey.Private = ByteString.CopyFrom(priv);
            }

            foreach (var (iter, seed) in state.SkippedMessageSeeds)
            {
                stateProto.SenderMessageKeys.Add(new SenderKeyStateStructure.Types.SenderMessageKey
                {
                    Iteration = iter,
                    Seed = ByteString.CopyFrom(seed)
                });
            }

            proto.SenderKeyStates.Add(stateProto);
        }

        return proto.ToByteArray();
    }

    public static SenderKeyRecord DeserializeSenderKeyRecord(ReadOnlySpan<byte> bytes)
    {
        var proto = SenderKeyRecordStructure.Parser.ParseFrom(bytes);
        var record = new SenderKeyRecord();

        foreach (var stateProto in proto.SenderKeyStates)
        {
            var chainKey = stateProto.SenderChainKey
                ?? throw new InvalidDataException("Signal: protobuf is missing senderChainKey.");
            var signingKey = stateProto.SenderSigningKey
                ?? throw new InvalidDataException("Signal: protobuf is missing senderSigningKey.");

            var state = new SenderKeyState
            {
                Id = stateProto.SenderKeyId,
                Iteration = chainKey.Iteration,
                ChainKey = RequireBytes(chainKey.Seed, 32, "senderChainKey.seed"),
                SigningPublicKey = StripAndRequirePubKey(signingKey.Public, "senderSigningKey.public"),
                SigningPrivateKey = signingKey.HasPrivate
                    ? RequireBytes(signingKey.Private, 32, "senderSigningKey.private")
                    : null
            };

            if (stateProto.SenderMessageKeys.Count > 0)
            {
                var skipped = new List<(uint, byte[])>(stateProto.SenderMessageKeys.Count);
                foreach (var mk in stateProto.SenderMessageKeys)
                {
                    if (mk.Seed.Length is not (32 or 50))
                    {
                        throw new InvalidDataException(
                            $"Signal: senderMessageKey.seed must be 32 or 50 bytes, got {mk.Seed.Length}.");
                    }
                    skipped.Add((mk.Iteration, mk.Seed.ToByteArray()));
                }
                state.StoreSkippedSeeds(skipped);
            }

            record.States.Add(state);
        }

        return record;
    }

    private static byte[] RequireBytes(ByteString bytes, int expectedLength, string fieldName)
    {
        if (bytes.Length != expectedLength)
        {
            throw new InvalidDataException($"Signal: {fieldName} must be {expectedLength} bytes, got {bytes.Length}.");
        }
        return bytes.ToByteArray();
    }

    private static byte[] StripAndRequirePubKey(ByteString bytes, string fieldName)
    {
        byte[] stripped = PreKeySignalMessage.StripKeyPrefix(bytes.ToByteArray());
        if (stripped.Length != 32)
        {
            throw new InvalidDataException(
                $"Signal: {fieldName} must be a 32-byte public key (or 33-byte 0x05-tagged), got {bytes.Length} bytes.");
        }
        return stripped;
    }
}
