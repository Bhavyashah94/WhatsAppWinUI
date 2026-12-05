using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using WhatsApp.Protocol.HistorySync;
using PbHistorySync = global::Whatsapp.HistorySync;
using PbHistorySyncType = global::Whatsapp.HistorySync.Types.HistorySyncType;

namespace WhatsApp.Protocol.Tests;

[TestClass]
public sealed class HistorySyncTests
{
    [TestMethod]
    public void HistorySyncCrypto_Derives_Expected_Key_Lengths()
    {
        byte[] mediaKey = new byte[32];
        RandomNumberGenerator.Fill(mediaKey);

        var (iv, cipherKey, macKey) = HistorySyncCrypto.DeriveMediaKeys(mediaKey, HistorySyncCrypto.HistoryInfo);

        Assert.AreEqual(16, iv.Length, "IV must be 16 bytes");
        Assert.AreEqual(32, cipherKey.Length, "CipherKey must be 32 bytes");
        Assert.AreEqual(32, macKey.Length, "MacKey must be 32 bytes");
    }

    [TestMethod]
    public void HistorySyncCrypto_RoundTrip_Encryption_Decryption()
    {
        byte[] mediaKey = new byte[32];
        RandomNumberGenerator.Fill(mediaKey);

        byte[] payload = Encoding.UTF8.GetBytes("Test History Payload for WhatsApp Multi-Device Parity Verification!");

        byte[] encBlob = HistorySyncCrypto.EncryptBlob(payload, mediaKey, HistorySyncCrypto.HistoryInfo);
        Assert.IsTrue(encBlob.Length > payload.Length, "Encrypted blob must include padding and 10-byte MAC");

        byte[] decrypted = HistorySyncCrypto.DecryptHistoryChunk(encBlob, mediaKey);
        CollectionAssert.AreEqual(payload, decrypted, "Decrypted payload must match original plaintext");
    }

    [TestMethod]
    public void HistorySyncCrypto_Rejects_Corrupted_Mac()
    {
        byte[] mediaKey = new byte[32];
        RandomNumberGenerator.Fill(mediaKey);
        byte[] payload = Encoding.UTF8.GetBytes("Test Integrity");

        byte[] encBlob = HistorySyncCrypto.EncryptBlob(payload, mediaKey, HistorySyncCrypto.HistoryInfo);
        encBlob[^1] ^= 0xFF;

        Assert.ThrowsException<CryptographicException>(() =>
        {
            HistorySyncCrypto.DecryptHistoryChunk(encBlob, mediaKey);
        });
    }

    [TestMethod]
    public void HistorySyncCrypto_Rejects_Mismatched_EncSha256()
    {
        byte[] mediaKey = new byte[32];
        RandomNumberGenerator.Fill(mediaKey);
        byte[] payload = Encoding.UTF8.GetBytes("Test Hash Mismatch");

        byte[] encBlob = HistorySyncCrypto.EncryptBlob(payload, mediaKey, HistorySyncCrypto.HistoryInfo);
        byte[] wrongHash = new byte[32];

        Assert.ThrowsException<CryptographicException>(() =>
        {
            HistorySyncCrypto.DecryptHistoryChunk(encBlob, mediaKey, expectedEncSha256: wrongHash);
        });
    }

    [TestMethod]
    public void HistorySyncInflater_RoundTrip_Zlib_Compression_Decompression()
    {
        byte[] original = new byte[10000];
        RandomNumberGenerator.Fill(original);

        byte[] compressed = HistorySyncInflater.CompressZlib(original);
        Assert.IsTrue(compressed.Length > 0);

        byte[] decompressed = HistorySyncInflater.Decompress(compressed);
        CollectionAssert.AreEqual(original, decompressed);
    }

    [TestMethod]
    public void HistorySyncInflater_Decompresses_Gzip_And_RawDeflate_And_Empty()
    {
        Assert.AreEqual(0, HistorySyncInflater.Decompress(ReadOnlySpan<byte>.Empty).Length);

        byte[] original = new byte[4096];
        RandomNumberGenerator.Fill(original);

        // RFC 1952 gzip (0x1F 0x8B 0x08)
        byte[] gzipped;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                gz.Write(original, 0, original.Length);
            gzipped = ms.ToArray();
        }
        CollectionAssert.AreEqual(original, HistorySyncInflater.Decompress(gzipped));

        // RFC 1951 raw deflate
        byte[] deflated;
        using (var ms = new MemoryStream())
        {
            using (var ds = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                ds.Write(original, 0, original.Length);
            deflated = ms.ToArray();
        }
        CollectionAssert.AreEqual(original, HistorySyncInflater.Decompress(deflated));
    }

    [TestMethod]
    public void HistorySyncDecoder_Harvests_Field15_LidMappings()
    {
        var sync = new PbHistorySync { SyncType = PbHistorySyncType.Recent };

        sync.PhoneNumberToLidMappings.Add(new global::Whatsapp.PhoneNumberToLIDMapping
        {
            PnJid = "15550100101@s.whatsapp.net",
            LidJid = "100000000000101@lid"
        });

        sync.PhoneNumberToLidMappings.Add(new global::Whatsapp.PhoneNumberToLIDMapping
        {
            PnJid = "15550100102@s.whatsapp.net",
            LidJid = "100000000000102@lid"
        });

        byte[] protoBytes = sync.ToByteArray();

        var batch = HistorySyncDecoder.Decode(protoBytes, chunkOrder: 1, progress: 10);

        Assert.AreEqual(PbHistorySyncType.Recent, batch.SyncType);
        Assert.AreEqual(1u, batch.ChunkOrder);
        Assert.AreEqual(10u, batch.Progress);
        Assert.AreEqual(2, batch.LidMappings.Count);

        Assert.AreEqual("15550100101@s.whatsapp.net", batch.LidMappings[0].PnJid);
        Assert.AreEqual("100000000000101@lid", batch.LidMappings[0].LidJid);

        Assert.AreEqual("15550100102@s.whatsapp.net", batch.LidMappings[1].PnJid);
        Assert.AreEqual("100000000000102@lid", batch.LidMappings[1].LidJid);
    }

    [TestMethod]
    public void HistorySyncDecoder_Harvests_Conversations_And_Classifies_Messages()
    {
        var conv = new global::Whatsapp.Conversation
        {
            Id = "120363000000000101@g.us",
            Name = "Sample Discussion Group",
            UnreadCount = 3,
            LastMsgTimestamp = 1700000834
        };

        var textMsg = new global::Whatsapp.HistorySyncMsg
        {
            Message = new global::Whatsapp.WebMessageInfo
            {
                Key = new global::Whatsapp.MessageKey { Id = "MSG_1", RemoteJid = conv.Id, FromMe = false, Participant = "100000000000201@lid" },
                MessageTimestamp = 1700000829,
                Message = new global::Whatsapp.Message { Conversation = "Synthetic sample message payload" }
            }
        };

        byte[] dummyMediaKey = new byte[32];
        var stickerMsg = new global::Whatsapp.HistorySyncMsg
        {
            Message = new global::Whatsapp.WebMessageInfo
            {
                Key = new global::Whatsapp.MessageKey { Id = "MSG_2", RemoteJid = conv.Id, FromMe = false, Participant = "100000000000202@lid" },
                MessageTimestamp = 1700000834,
                Message = new global::Whatsapp.Message
                {
                    StickerMessage = new global::Whatsapp.Message.Types.StickerMessage
                    {
                        DirectPath = "/v/t62.15575-24/dummy.enc",
                        MediaKey = ByteString.CopyFrom(dummyMediaKey),
                        Mimetype = "image/webp"
                    }
                }
            }
        };

        conv.Messages.Add(textMsg);
        conv.Messages.Add(stickerMsg);

        var sync = new PbHistorySync { SyncType = PbHistorySyncType.Recent };
        sync.Conversations.Add(conv);

        byte[] protoBytes = sync.ToByteArray();
        var batch = HistorySyncDecoder.Decode(protoBytes);

        Assert.AreEqual(1, batch.Conversations.Count);
        var decodedConv = batch.Conversations[0];

        Assert.AreEqual("120363000000000101@g.us", decodedConv.Id);
        Assert.AreEqual("Sample Discussion Group", decodedConv.Name);
        Assert.AreEqual(3u, decodedConv.UnreadCount);
        Assert.AreEqual(2, decodedConv.Messages.Count);

        var m1 = decodedConv.Messages[0];
        Assert.AreEqual(MessageType.Text, m1.Type);
        Assert.AreEqual("Synthetic sample message payload", m1.Text);
        Assert.AreEqual("100000000000201@lid", m1.SenderJid);

        var m2 = decodedConv.Messages[1];
        Assert.AreEqual(MessageType.Sticker, m2.Type);
        Assert.AreEqual("image/webp", m2.MimeType);
        Assert.AreEqual("/v/t62.15575-24/dummy.enc", m2.DirectPath);
        Assert.AreEqual("100000000000202@lid", m2.SenderJid);
    }

    [TestMethod]
    public void HistorySyncDecoder_Full_EndToEnd_EncryptedChunk_Pipeline()
    {
        byte[] mediaKey = new byte[32];
        RandomNumberGenerator.Fill(mediaKey);

        var sync = new PbHistorySync { SyncType = PbHistorySyncType.Full };
        sync.PhoneNumberToLidMappings.Add(new global::Whatsapp.PhoneNumberToLIDMapping
        {
            PnJid = "15550100103@s.whatsapp.net",
            LidJid = "100000000000103@lid"
        });
        sync.Pushnames.Add(new global::Whatsapp.Pushname
        {
            Id = "100000000000103@lid",
            Pushname_ = "Alice"
        });

        byte[] rawProto = sync.ToByteArray();
        byte[] zlibCompressed = HistorySyncInflater.CompressZlib(rawProto);
        byte[] encChunk = HistorySyncCrypto.EncryptBlob(zlibCompressed, mediaKey, HistorySyncCrypto.HistoryInfo);

        var batch = HistorySyncDecoder.DecodeEncryptedChunk(encChunk, mediaKey, chunkOrder: 1, progress: 100);

        Assert.AreEqual(PbHistorySyncType.Full, batch.SyncType);
        Assert.AreEqual(1, batch.LidMappings.Count);
        Assert.AreEqual("15550100103@s.whatsapp.net", batch.LidMappings[0].PnJid);
        Assert.AreEqual("100000000000103@lid", batch.LidMappings[0].LidJid);

        Assert.AreEqual(1, batch.Pushnames.Count);
        Assert.AreEqual("Alice", batch.Pushnames[0].Pushname);
    }

    [TestMethod]
    public void HistorySyncDecoder_Decodes_Stubs_RichMessages_Quotes_And_MaxTimestamp()
    {
        var sync = new PbHistorySync { SyncType = PbHistorySyncType.InitialBootstrap };
        var conv = new global::Whatsapp.Conversation
        {
            Id = "120363000000000001@g.us"
        };
        conv.Messages.Add(new global::Whatsapp.HistorySyncMsg
        {
            Message = new global::Whatsapp.WebMessageInfo
            {
                Key = new global::Whatsapp.MessageKey { RemoteJid = conv.Id, Id = "STUB-1", FromMe = false },
                MessageTimestamp = 1700000100,
                MessageStubType = global::Whatsapp.WebMessageInfo.Types.StubType.GroupCreate,
            }
        });
        conv.Messages.Add(new global::Whatsapp.HistorySyncMsg
        {
            Message = new global::Whatsapp.WebMessageInfo
            {
                Key = new global::Whatsapp.MessageKey { RemoteJid = conv.Id, Id = "POLL-1", FromMe = true, Participant = "100000000000201@lid" },
                MessageTimestamp = 1700000250,
                Message = new global::Whatsapp.Message
                {
                    ViewOnceMessageV2Extension = new global::Whatsapp.Message.Types.FutureProofMessage
                    {
                        Message = new global::Whatsapp.Message
                        {
                            PollCreationMessageV3 = new global::Whatsapp.Message.Types.PollCreationMessage
                            {
                                Name = "Lunch spot?",
                                ContextInfo = new global::Whatsapp.ContextInfo
                                {
                                    StanzaId = "ORIG-9",
                                    Participant = "100000000000202@lid",
                                    QuotedMessage = new global::Whatsapp.Message { Conversation = "Where to eat?" }
                                }
                            }
                        }
                    }
                }
            }
        });
        sync.Conversations.Add(conv);

        HistorySyncBatch batch = HistorySyncDecoder.Decode(sync.ToByteArray());
        Assert.AreEqual(1, batch.Conversations.Count);
        ConversationRecord c = batch.Conversations[0];
        Assert.AreEqual(1700000250UL, c.LastMsgTimestamp);
        Assert.AreEqual(2, c.Messages.Count);

        Assert.AreEqual(MessageType.Protocol, c.Messages[0].Type);
        Assert.IsTrue(c.Messages[0].Text?.Contains("GroupCreate", StringComparison.Ordinal) == true);

        Assert.AreEqual(MessageType.Text, c.Messages[1].Type);
        Assert.AreEqual("[Poll] Lunch spot?", c.Messages[1].Text);
        Assert.AreEqual("ORIG-9", c.Messages[1].QuotedMessageId);
        Assert.AreEqual("Where to eat?", c.Messages[1].QuotedText);
    }

    [TestMethod]
    public void HistorySyncDecoder_Decodes_ConversationPinnedAndMuteEndTime()
    {
        var sync = new global::Whatsapp.HistorySync
        {
            SyncType = global::Whatsapp.HistorySync.Types.HistorySyncType.InitialBootstrap
        };
        sync.Conversations.Add(new global::Whatsapp.Conversation
        {
            Id = "15550100301@s.whatsapp.net",
            Name = "Pinned Chat",
            Pinned = 1_700_000_500u,
            MuteEndTime = 1_800_000_000ul
        });
        sync.Conversations.Add(new global::Whatsapp.Conversation
        {
            Id = "15550100302@s.whatsapp.net",
            Name = "Normal Chat",
            Pinned = 0u
        });

        HistorySyncBatch batch = HistorySyncDecoder.Decode(sync.ToByteArray());
        Assert.AreEqual(2, batch.Conversations.Count);

        Assert.IsTrue(batch.Conversations[0].Pinned);
        Assert.AreEqual(1_800_000_000L, batch.Conversations[0].MuteEndTimestamp);

        Assert.IsFalse(batch.Conversations[1].Pinned);
        Assert.IsNull(batch.Conversations[1].MuteEndTimestamp);
    }

    [TestMethod]
    public void HistorySyncDecoder_Harvests_VerifiedBizName_WhenConversationHasNoName()
    {
        var sync = new global::Whatsapp.HistorySync
        {
            SyncType = global::Whatsapp.HistorySync.Types.HistorySyncType.InitialBootstrap
        };
        var bizConv = new global::Whatsapp.Conversation
        {
            Id = "254962865045638@lid"
        };
        bizConv.Messages.Add(new global::Whatsapp.HistorySyncMsg
        {
            Message = new global::Whatsapp.WebMessageInfo
            {
                Key = new global::Whatsapp.MessageKey { Id = "BIZ-1", RemoteJid = "254962865045638@lid", FromMe = false },
                MessageTimestamp = 1_700_000_100,
                VerifiedBizName = "Van Heusen",
                Message = new global::Whatsapp.Message { Conversation = "Offer" }
            }
        });
        sync.Conversations.Add(bizConv);

        HistorySyncBatch batch = HistorySyncDecoder.Decode(sync.ToByteArray());
        Assert.AreEqual(1, batch.Pushnames.Count);
        Assert.AreEqual("254962865045638@lid", batch.Pushnames[0].Id);
        Assert.AreEqual("Van Heusen", batch.Pushnames[0].Pushname);
    }

    [TestMethod]
    public void HistorySyncDecoder_Preserves_DisplayNameMarkedAsUnreadLidMappingsPushNamesReactionsStarredAndGroupMetadata()
    {
        var sync = new global::Whatsapp.HistorySync
        {
            SyncType = global::Whatsapp.HistorySync.Types.HistorySyncType.InitialBootstrap
        };

        var dm = new global::Whatsapp.Conversation
        {
            Id = "9001@lid",
            DisplayName = "Cafe Bistro",
            PnJid = "919900112233@s.whatsapp.net",
            MarkedAsUnread = true,
            ConversationTimestamp = 1_700_000_050
        };
        var msg = new global::Whatsapp.WebMessageInfo
        {
            Key = new global::Whatsapp.MessageKey { Id = "DM-1", RemoteJid = "9001@lid", FromMe = false },
            MessageTimestamp = 1_700_000_100,
            PushName = "Bistro Owner",
            Starred = true,
            Message = new global::Whatsapp.Message { Conversation = "Menu attached" }
        };
        msg.Reactions.Add(new global::Whatsapp.Reaction
        {
            Key = new global::Whatsapp.MessageKey { FromMe = true },
            Text = "👍"
        });
        dm.Messages.Add(new global::Whatsapp.HistorySyncMsg { Message = msg });
        sync.Conversations.Add(dm);

        var grp = new global::Whatsapp.Conversation
        {
            Id = "120363009999@g.us",
            Name = "Project Alpha",
            Description = "Main team chat",
            CreatedBy = "919900112233@s.whatsapp.net",
            CreatedAt = 1_690_000_000
        };
        sync.Conversations.Add(grp);

        HistorySyncBatch batch = HistorySyncDecoder.Decode(sync.ToByteArray());

        Assert.AreEqual(1, batch.LidMappings.Count);
        Assert.AreEqual("919900112233@s.whatsapp.net", batch.LidMappings[0].PnJid);
        Assert.AreEqual("9001@lid", batch.LidMappings[0].LidJid);

        Assert.IsTrue(batch.Pushnames.Any(p => p.Id == "9001@lid" && p.Pushname == "Bistro Owner"));

        Assert.AreEqual(2, batch.Conversations.Count);
        Assert.AreEqual("Cafe Bistro", batch.Conversations[0].Name);
        Assert.AreEqual(1u, batch.Conversations[0].UnreadCount);
        Assert.IsTrue(batch.Conversations[0].Messages[0].IsStarred);
        Assert.IsNotNull(batch.Conversations[0].Messages[0].ReactionsJson);
        var decodedReactions = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(batch.Conversations[0].Messages[0].ReactionsJson!);
        Assert.IsNotNull(decodedReactions);
        Assert.AreEqual("👍", decodedReactions["me"]);

        Assert.AreEqual("Main team chat", batch.Conversations[1].GroupDescription);
        Assert.AreEqual("919900112233@s.whatsapp.net", batch.Conversations[1].GroupOwner);
        Assert.AreEqual(1_690_000_000UL, batch.Conversations[1].GroupCreation);
    }

    [TestMethod]
    public void HistorySyncDecoder_IgnoresBulletMaskedPhonePlaceholderNames()
    {
        var sync = new PbHistorySync
        {
            SyncType = PbHistorySyncType.Recent
        };
        sync.Conversations.Add(new global::Whatsapp.Conversation
        {
            Id = "15550109904@s.whatsapp.net",
            Name = "+1∙∙∙∙∙∙∙∙04",
            DisplayName = "+1∙∙∙∙∙∙∙∙04"
        });

        HistorySyncBatch batch = HistorySyncDecoder.Decode(sync.ToByteArray());
        Assert.AreEqual(1, batch.Conversations.Count);
        Assert.IsNull(batch.Conversations[0].Name);
    }

    [TestMethod]
    public void HistorySyncDecoder_Decodes_MessageAddOnsReactions_RevokeStubs_And_RichResponseEdit()
    {
        var sync = new PbHistorySync { SyncType = PbHistorySyncType.Recent };
        var conv = new global::Whatsapp.Conversation
        {
            Id = "120363000000000777@g.us",
            LastMsgTimestamp = 1_700_000_200
        };

        // 1) MessageAddOn reaction on a peer message reacted by me
        var msgWithAddOn = new global::Whatsapp.WebMessageInfo
        {
            Key = new global::Whatsapp.MessageKey { RemoteJid = conv.Id, Id = "PEER-1", FromMe = false, Participant = "100000000000301@lid" },
            MessageTimestamp = 1_700_000_100,
            Message = new global::Whatsapp.Message { Conversation = "study session?" }
        };
        msgWithAddOn.MessageAddOns.Add(new global::Whatsapp.MessageAddOn
        {
            MessageAddOnType = global::Whatsapp.MessageAddOn.Types.MessageAddOnType.Reaction,
            MessageAddOnKey = new global::Whatsapp.MessageKey { RemoteJid = conv.Id, Id = "RX-1", FromMe = true },
            SenderTimestampMs = 1_700_000_250_000L,
            MessageAddOn_ = new global::Whatsapp.Message
            {
                ReactionMessage = new global::Whatsapp.Message.Types.ReactionMessage
                {
                    Text = "😂",
                    SenderTimestampMs = 1_700_000_250_000L
                }
            }
        });
        conv.Messages.Add(new global::Whatsapp.HistorySyncMsg { Message = msgWithAddOn });

        // 2) Revoke stub should set IsRevoked = true
        conv.Messages.Add(new global::Whatsapp.HistorySyncMsg
        {
            Message = new global::Whatsapp.WebMessageInfo
            {
                Key = new global::Whatsapp.MessageKey { RemoteJid = conv.Id, Id = "REV-1", FromMe = true },
                MessageTimestamp = 1_700_000_200,
                MessageStubType = global::Whatsapp.WebMessageInfo.Types.StubType.Revoke
            }
        });

        // 3) ProtocolMessage.MessageEdit wrapping RichResponseMessage should preserve MessageType.Text
        conv.Messages.Add(new global::Whatsapp.HistorySyncMsg
        {
            Message = new global::Whatsapp.WebMessageInfo
            {
                Key = new global::Whatsapp.MessageKey { RemoteJid = conv.Id, Id = "EDIT-1", FromMe = false },
                MessageTimestamp = 1_700_000_180,
                Message = new global::Whatsapp.Message
                {
                    ProtocolMessage = new global::Whatsapp.Message.Types.ProtocolMessage
                    {
                        Type = global::Whatsapp.Message.Types.ProtocolMessage.Types.Type.MessageEdit,
                        EditedMessage = new global::Whatsapp.Message
                        {
                            RichResponseMessage = new global::Whatsapp.AIRichResponseMessage
                            {
                                UnifiedResponse = new global::Whatsapp.AIRichResponseUnifiedResponse
                                {
                                    Data = Google.Protobuf.ByteString.CopyFromUtf8(
                                        """{"response_id":"r1","sections":[{"view_model":{"primitive":{"text":"Synthesized answer"}}}]}""")
                                }
                            }
                        }
                    }
                }
            }
        });

        // 4) Future empty unknown message should not bump LastMsgTimestamp
        conv.Messages.Add(new global::Whatsapp.HistorySyncMsg
        {
            Message = new global::Whatsapp.WebMessageInfo
            {
                Key = new global::Whatsapp.MessageKey { RemoteJid = conv.Id, Id = "UNK-1", FromMe = false },
                MessageTimestamp = 1_700_000_999
            }
        });

        sync.Conversations.Add(conv);
        HistorySyncBatch batch = HistorySyncDecoder.Decode(sync.ToByteArray());
        ConversationRecord decoded = batch.Conversations[0];

        Assert.AreEqual(1_700_000_200UL, decoded.LastMsgTimestamp);
        Assert.IsNotNull(decoded.LastReaction);
        Assert.AreEqual("PEER-1", decoded.LastReaction.MessageId);
        Assert.AreEqual("😂", decoded.LastReaction.Emoji);
        Assert.IsTrue(decoded.LastReaction.FromMe);
        Assert.AreEqual(1_700_000_250L, decoded.LastReaction.TimestampSeconds);

        var decodedMap = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(decoded.Messages[0].ReactionsJson!);
        Assert.AreEqual("😂", decodedMap!["me"]);
        Assert.IsTrue(decoded.Messages[1].IsRevoked);
        Assert.AreEqual(MessageType.Text, decoded.Messages[2].Type);
        Assert.AreEqual("Synthesized answer", decoded.Messages[2].Text);
    }

    [TestMethod]
    public void HistorySyncDecoder_Decodes_AdminRevoke_WrappedMessageEditQuote_And_SubsecondReactions()
    {
        var sync = new PbHistorySync { SyncType = PbHistorySyncType.Recent };
        var conv = new global::Whatsapp.Conversation
        {
            Id = "120363000000000888@g.us",
            LastMsgTimestamp = 1_700_000_500
        };

        // 1) AdminRevoke stub should set IsRevoked = true and "[Message deleted]"
        conv.Messages.Add(new global::Whatsapp.HistorySyncMsg
        {
            Message = new global::Whatsapp.WebMessageInfo
            {
                Key = new global::Whatsapp.MessageKey { RemoteJid = conv.Id, Id = "ADM-REV-1", FromMe = false },
                MessageTimestamp = 1_700_000_100,
                MessageStubType = global::Whatsapp.WebMessageInfo.Types.StubType.AdminRevoke,
                MessageStubParameters = { "TARGET-MSG-1", "100000000000999@lid" }
            }
        });

        // 2) Ephemeral-wrapped MessageEdit with quoted ExtendedTextMessage should preserve EditedTimestamp and quote fields
        conv.Messages.Add(new global::Whatsapp.HistorySyncMsg
        {
            Message = new global::Whatsapp.WebMessageInfo
            {
                Key = new global::Whatsapp.MessageKey { RemoteJid = conv.Id, Id = "EDIT-Q-1", FromMe = true },
                MessageTimestamp = 1_700_000_200,
                Message = new global::Whatsapp.Message
                {
                    EphemeralMessage = new global::Whatsapp.Message.Types.FutureProofMessage
                    {
                        Message = new global::Whatsapp.Message
                        {
                            ProtocolMessage = new global::Whatsapp.Message.Types.ProtocolMessage
                            {
                                Type = global::Whatsapp.Message.Types.ProtocolMessage.Types.Type.MessageEdit,
                                TimestampMs = 1_700_000_250_000L,
                                EditedMessage = new global::Whatsapp.Message
                                {
                                    ExtendedTextMessage = new global::Whatsapp.Message.Types.ExtendedTextMessage
                                    {
                                        Text = "Edited reply",
                                        ContextInfo = new global::Whatsapp.ContextInfo
                                        {
                                            StanzaId = "ORIG-Q-1",
                                            Participant = "100000000000111@lid",
                                            QuotedMessage = new global::Whatsapp.Message { Conversation = "Original text" }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        });

        // 3) Sub-second reaction add then remove in the same second should result in no reaction
        var msgSubSec = new global::Whatsapp.WebMessageInfo
        {
            Key = new global::Whatsapp.MessageKey { RemoteJid = conv.Id, Id = "RX-SUB-1", FromMe = true },
            MessageTimestamp = 1_700_000_300,
            Message = new global::Whatsapp.Message { Conversation = "ping" }
        };
        msgSubSec.Reactions.Add(new global::Whatsapp.Reaction
        {
            Key = new global::Whatsapp.MessageKey { RemoteJid = conv.Id, Id = "R2", FromMe = false, Participant = "100000000000222@lid" },
            Text = "",
            SenderTimestampMs = 1_700_000_300_800L
        });
        msgSubSec.Reactions.Add(new global::Whatsapp.Reaction
        {
            Key = new global::Whatsapp.MessageKey { RemoteJid = conv.Id, Id = "R1", FromMe = false, Participant = "100000000000222@lid" },
            Text = "👍",
            SenderTimestampMs = 1_700_000_300_200L
        });
        conv.Messages.Add(new global::Whatsapp.HistorySyncMsg { Message = msgSubSec });

        sync.Conversations.Add(conv);
        HistorySyncBatch batch = HistorySyncDecoder.Decode(sync.ToByteArray());
        ConversationRecord decoded = batch.Conversations[0];

        Assert.IsTrue(decoded.Messages[0].IsRevoked);
        Assert.AreEqual("[Message deleted]", decoded.Messages[0].Text);

        Assert.AreEqual("Edited reply", decoded.Messages[1].Text);
        Assert.AreEqual(1_700_000_250L, decoded.Messages[1].EditedTimestamp);
        Assert.AreEqual("ORIG-Q-1", decoded.Messages[1].QuotedMessageId);
        Assert.AreEqual("Original text", decoded.Messages[1].QuotedText);

        Assert.IsNull(decoded.Messages[2].ReactionsJson);
        Assert.IsNull(decoded.LastReaction);
    }
}
