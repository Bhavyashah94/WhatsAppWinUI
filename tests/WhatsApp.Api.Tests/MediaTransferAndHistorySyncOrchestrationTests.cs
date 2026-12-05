using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Google.Protobuf;
using Whatsapp;
using WhatsApp.Protocol.Abstractions;
using WhatsApp.Protocol.Binary;
using WhatsApp.Protocol.Binary.Stanzas;
using WhatsApp.Protocol.Crypto;
using WhatsApp.Protocol.HistorySync;
using WhatsApp.Protocol.Noise;
using WhatsApp.Protocol.Signal;
using WhatsApp.Storage.Sqlite;
using LocalWirePair = WhatsApp.Api.Tests.UsyncAndNotificationOrchestrationTests.LocalWirePair;

namespace WhatsApp.Api.Tests;

[TestClass]
public sealed class MediaTransferAndHistorySyncOrchestrationTests
{
    private sealed class MockMmsHttpClient : IHttpClient
    {
        public ConcurrentQueue<(string Method, Uri Url, int BodyLen)> Requests { get; } = new();
        public Dictionary<string, byte[]> StoredBlobs { get; } = new(StringComparer.Ordinal);
        public HashSet<string> FailingHosts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, HttpStatusCode> HostStatusOverrides { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int ResumeOffsetToReturn { get; set; }
        public string UploadResponsePath { get; set; } = "/v/t62.7118-24/uploaded-1.enc";

        public Task<byte[]> GetBytesAsync(Uri url, long maxBytes = 64 * 1024 * 1024, CancellationToken ct = default)
        {
            Requests.Enqueue(("GET", url, 0));
            if (FailingHosts.Contains(url.Host))
            {
                throw new HttpRequestException($"Simulated CDN failure on {url.Host}");
            }
            if (StoredBlobs.TryGetValue(url.AbsolutePath, out byte[]? blob))
            {
                return Task.FromResult(blob);
            }
            throw new HttpRequestException("404 Not Found", null, HttpStatusCode.NotFound);
        }

        public Task<byte[]> PostBytesAsync(Uri url, ReadOnlyMemory<byte> body, string contentType = "application/octet-stream", CancellationToken ct = default)
        {
            Requests.Enqueue(("POST", url, body.Length));
            if (HostStatusOverrides.TryGetValue(url.Host, out HttpStatusCode status))
            {
                throw new HttpRequestException($"HTTP {(int)status}", null, status);
            }
            if (FailingHosts.Contains(url.Host))
            {
                throw new HttpRequestException($"Simulated CDN upload failure on {url.Host}");
            }
            if (url.Query.Contains("resume=1", StringComparison.Ordinal))
            {
                return Task.FromResult(Encoding.UTF8.GetBytes($"{{\"resume\":{ResumeOffsetToReturn}}}"));
            }
            StoredBlobs[UploadResponsePath] = body.ToArray();
            string json = $"{{\"url\":\"https://{url.Host}{UploadResponsePath}\",\"direct_path\":\"{UploadResponsePath}\",\"handle\":\"hnd-123\"}}";
            return Task.FromResult(Encoding.UTF8.GetBytes(json));
        }
    }

    private static byte[] CompressZlib(ReadOnlySpan<byte> raw)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            z.Write(raw);
        }
        return ms.ToArray();
    }

    [TestMethod]
    public async Task MediaTransferClient_Failover_Upload_Download_And_ResumableProbe_WorkEndToEnd()
    {
        await using var wire = new LocalWirePair();
        await using var router = new StanzaRouter(wire.Socket, wire.Iq, new StanzaHandlers());
        var http = new MockMmsHttpClient();
        http.FailingHosts.Add("primary-bad.cdn.whatsapp.net");

        var mediaClient = new MediaTransferClient(wire.Iq, http);

        // 1) Encrypted upload with automatic primary -> fallback failover
        byte[] imageData = new byte[8192];
        new Random(11).NextBytes(imageData);

        Task<UploadedMediaResult> uploadTask = mediaClient.UploadAsync(imageData, WaMediaType.Image);
        Node mcReq = await wire.ReadClientNodeAsync();
        Assert.AreEqual("w:m", mcReq.GetAttr("xmlns"));
        wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue> { ["id"] = mcReq.GetAttr("id")!, ["type"] = "result" }, new Node[]
        {
            new("media_conn", new Dictionary<string, NodeValue> { ["auth"] = "TEST_AUTH", ["ttl"] = "3600" }, new Node[]
            {
                new("host", new Dictionary<string, NodeValue> { ["hostname"] = "primary-bad.cdn.whatsapp.net", ["type"] = "primary", ["fallback_hostname"] = "good-fallback.cdn.whatsapp.net" })
            })
        }));

        UploadedMediaResult uploaded = await uploadTask;
        Assert.AreEqual("/v/t62.7118-24/uploaded-1.enc", uploaded.DirectPath);
        Assert.AreEqual("hnd-123", uploaded.Handle);
        Assert.AreEqual(8192UL, uploaded.FileLength);
        Assert.IsTrue(http.Requests.Any(r => r.Method == "POST" && r.Url.Host == "good-fallback.cdn.whatsapp.net"));

        // 2) Download reuses cached media_conn (no extra IQ!) & decrypts + validates hashes
        byte[] downloaded = await mediaClient.DownloadAsync(
            uploaded.DirectPath,
            WaMediaType.Image,
            uploaded.MediaKey32,
            uploaded.FileSha256,
            uploaded.FileEncSha256);
        CollectionAssert.AreEqual(imageData, downloaded);

        // 3) Large (>= 1 MiB) upload triggers ?resume=1 probe & uploads only remaining byte range!
        byte[] bigVideo = new byte[MediaTransferClient.ResumableMinBytes + 1024];
        new Random(22).NextBytes(bigVideo);
        http.ResumeOffsetToReturn = 500_000;
        http.UploadResponsePath = "/v/t62.7118-24/resumed-vid.enc";

        UploadedMediaResult bigUploaded = await mediaClient.UploadAsync(bigVideo, WaMediaType.Video);
        Assert.AreEqual(500_000, bigUploaded.UploadedFromOffset);
        Assert.IsNotNull(bigUploaded.StreamingSidecar);
        Assert.IsTrue(http.Requests.Any(r => r.Method == "POST" && r.Url.Query.Contains("resume=1")));
        Assert.IsTrue(http.Requests.Any(r => r.Method == "POST" && r.Url.Query.Contains("bytestart=500000")));

        // 4) Streaming upload with resume probe + full streaming upload/download round-trip
        http.ResumeOffsetToReturn = 250_000;
        http.UploadResponsePath = "/v/t62.7118-24/streamed-doc.enc";
        using var srcStream = new MemoryStream(bigVideo);
        UploadedMediaResult streamUp = await mediaClient.UploadFromStreamAsync(srcStream, WaMediaType.Document);
        Assert.AreEqual(250_000, streamUp.UploadedFromOffset);
        Assert.AreEqual((ulong)bigVideo.Length, streamUp.FileLength);

        http.ResumeOffsetToReturn = 0;
        srcStream.Position = 0;
        UploadedMediaResult fullStreamUp = await mediaClient.UploadFromStreamAsync(srcStream, WaMediaType.Document);
        using var dlStream = new MemoryStream();
        await mediaClient.DownloadToStreamAsync(
            fullStreamUp.DirectPath,
            dlStream,
            WaMediaType.Document,
            fullStreamUp.MediaKey32,
            fullStreamUp.FileSha256,
            fullStreamUp.FileEncSha256);
        CollectionAssert.AreEqual(bigVideo, dlStream.ToArray());
    }

    [TestMethod]
    public async Task HistorySyncCoordinator_And_PdoHistoryClient_IngestInlineAndCdnChunks_SeedSecrets_And_RequestBackfill()
    {
        await using var backend = new SqliteBackend(":memory:");
        DeviceCredentials creds = await backend.Device.LoadOrCreateAsync();
        creds.Pn = Jid.PnDevice("15551110000", 1);
        creds.Lid = Jid.LidDevice("100000000000001", 1);
        await backend.Device.SaveAsync(creds);

        var cache = new LidPnCache();
        var events = Channel.CreateUnbounded<WhatsAppEvent>();
        await using var wire = new LocalWirePair();
        await using var router = new StanzaRouter(wire.Socket, wire.Iq, new StanzaHandlers());
        var http = new MockMmsHttpClient();
        var mediaClient = new MediaTransferClient(wire.Iq, http);
        var historySync = new HistorySyncCoordinator(backend, cache, mediaClient, e => events.Writer.WriteAsync(e));

        // 1) Initial bootstrap inline payload (no CDN roundtrip!)
        byte[] msgSecret = Enumerable.Repeat((byte)0x5A, 32).ToArray();
        var hsInlineProto = new HistorySync
        {
            SyncType = HistorySync.Types.HistorySyncType.InitialBootstrap,
            ChunkOrder = 0,
            Progress = 25
        };
        hsInlineProto.PhoneNumberToLidMappings.Add(new PhoneNumberToLIDMapping
        {
            PnJid = "15552220000@s.whatsapp.net",
            LidJid = "100000000000002@lid"
        });
        var conv = new Conversation { Id = "15552220000@s.whatsapp.net", Name = "Bob" };
        conv.Messages.Add(new HistorySyncMsg
        {
            Message = new WebMessageInfo
            {
                Key = new MessageKey { Id = "HIST-1", RemoteJid = "15552220000@s.whatsapp.net", FromMe = false },
                MessageTimestamp = 1700000100,
                Message = new Message
                {
                    Conversation = "Historical hello",
                    MessageContextInfo = new MessageContextInfo { MessageSecret = ByteString.CopyFrom(msgSecret) }
                }
            }
        });
        hsInlineProto.Conversations.Add(conv);

        var inlineNotif = new Message.Types.HistorySyncNotification
        {
            SyncType = Message.Types.HistorySyncType.InitialBootstrap,
            ChunkOrder = 0,
            Progress = 25,
            InitialHistBootstrapInlinePayload = ByteString.CopyFrom(CompressZlib(hsInlineProto.ToByteArray()))
        };

        HistorySyncBatch inlineBatch = await historySync.ProcessNotificationAsync(inlineNotif);
        Assert.AreEqual(HistorySync.Types.HistorySyncType.InitialBootstrap, inlineBatch.SyncType);
        Assert.IsTrue(cache.TryGetLid("15552220000@s.whatsapp.net", out string? lid));
        Assert.AreEqual("100000000000002@lid", lid);
        Assert.IsNotNull(await backend.MsgSecrets.GetMsgSecretAsync("HIST-1"));

        // 2) CDN ON_DEMAND HistorySyncNotification download + decrypt + range stitch
        var hsOnDemandProto = new HistorySync
        {
            SyncType = HistorySync.Types.HistorySyncType.OnDemand,
            Progress = 100
        };
        var convOlder = new Conversation { Id = "15552220000@s.whatsapp.net" };
        convOlder.Messages.Add(new HistorySyncMsg
        {
            Message = new WebMessageInfo
            {
                Key = new MessageKey { Id = "HIST-0", RemoteJid = "15552220000@s.whatsapp.net", FromMe = true },
                MessageTimestamp = 1700000050,
                Message = new Message { Conversation = "Older backfilled message" }
            }
        });
        hsOnDemandProto.Conversations.Add(convOlder);

        MediaUploadEncryptionResult encHist = MediaCipher.EncryptForUpload(CompressZlib(hsOnDemandProto.ToByteArray()), WaMediaType.History);
        http.StoredBlobs["/v/hist-ondemand-1.enc"] = encHist.DataToUpload;

        var cdnNotif = new Message.Types.HistorySyncNotification
        {
            SyncType = Message.Types.HistorySyncType.OnDemand,
            DirectPath = "/v/hist-ondemand-1.enc",
            MediaKey = ByteString.CopyFrom(encHist.MediaKey32),
            FileSha256 = ByteString.CopyFrom(encHist.FileSha256),
            FileEncSha256 = ByteString.CopyFrom(encHist.FileEncSha256),
            PeerDataRequestSessionId = "PDO-SESS-9"
        };

        Task<HistorySyncBatch> cdnTask = historySync.ProcessNotificationAsync(cdnNotif);
        Node mcReq = await wire.ReadClientNodeAsync();
        wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue> { ["id"] = mcReq.GetAttr("id")!, ["type"] = "result" }, new Node[]
        {
            new("media_conn", new Dictionary<string, NodeValue> { ["auth"] = "HIST_AUTH", ["ttl"] = "3600" }, new Node[]
            {
                new("host", new Dictionary<string, NodeValue> { ["hostname"] = "hist-cdn.whatsapp.net", ["type"] = "primary" })
            })
        }));

        HistorySyncBatch cdnBatch = await cdnTask;
        Assert.AreEqual(HistorySync.Types.HistorySyncType.OnDemand, cdnBatch.SyncType);

        IReadOnlyList<MessageRecord> history = await backend.History.GetMessagesAsync("15552220000@s.whatsapp.net", null, 10);
        Assert.AreEqual(2, history.Count);
        Assert.AreEqual("HIST-0", history[^1].Id);

        ActiveMessageRange? range = await backend.History.GetMessageRangeAsync("15552220000@s.whatsapp.net");
        Assert.IsNotNull(range);
        Assert.AreEqual(1700000050UL, range.MinTimestamp);
        Assert.AreEqual(1700000100UL, range.MaxTimestamp);

        // 3) PdoHistoryClient picks oldest synced message (HIST-0 @ 1700000050s) automatically!
        var primaryCreds = new DeviceCredentials { RegistrationId = 999, IdentityKey = Curve25519.GenerateKeyPair(), SignedPreKeyId = 1, SignedPreKey = Curve25519.GenerateKeyPair() };
        primaryCreds.SignedPreKeySignature = XEdDSA.Sign(primaryCreds.IdentityKey.PrivateKey, WhatsApp.Protocol.Signal.PreKeySignalMessage.TagKey(primaryCreds.SignedPreKey.PublicKey));
        var primaryPreKeys = PreKeyManager.GeneratePreKeys(1, 2);
        var bundle = new PreKeyBundle(primaryCreds.RegistrationId, 0, 1, primaryCreds.SignedPreKey.PublicKey, primaryCreds.SignedPreKeySignature, primaryCreds.IdentityKey.PublicKey, primaryPreKeys[0].Id, primaryPreKeys[0].KeyPair.PublicKey);
        await backend.Protocol.SaveDeviceListAsync("100000000000001@lid", [0u, 1u]);
        await backend.Signal.SaveSessionAsync(Jid.LidDevice("100000000000001", 0).ToProtocolAddress(), SignalCipher.InitiateSession(bundle, creds.IdentityKey, creds.RegistrationId));

        var preKeys = new PreKeyFetchClient(wire.Iq, backend, cache, creds);
        var retry = new RetryCoordinator(wire.Socket, backend, preKeys, cache, creds, e => events.Writer.WriteAsync(e));
        var sender = new MessageSender(wire.Socket, new UsyncClient(wire.Iq, backend, cache), preKeys, backend, cache, creds, retry);
        var pdoClient = new PdoHistoryClient(backend, sender, creds);

        Task<SendMessageResult?> pdoTask = pdoClient.RequestNextOlderPageAsync(Jid.Pn("15552220000"), count: 40);
        Node pdoWire = await wire.ReadClientNodeAsync();
        SendMessageResult? pdoRes = await pdoTask;
        Assert.IsNotNull(pdoRes);
        Assert.AreEqual("peer", pdoWire.GetAttr("category"));
    }

    [TestMethod]
    public async Task MediaTransferClient_Upload_FailsFastOn413_AndRefreshesOnceOn401Async()
    {
        await using var wire = new LocalWirePair();
        await using var router = new StanzaRouter(wire.Socket, wire.Iq, new StanzaHandlers());
        var http = new MockMmsHttpClient();
        http.HostStatusOverrides["h413.cdn.whatsapp.net"] = HttpStatusCode.RequestEntityTooLarge;
        http.HostStatusOverrides["h401.cdn.whatsapp.net"] = HttpStatusCode.Unauthorized;
        var mediaClient = new MediaTransferClient(wire.Iq, http);

        // 1) Initial media_conn returns non-upload fallback (mmg) + h413 + h-never
        byte[] payload = [1, 2, 3, 4, 5];
        Task<UploadedMediaResult> upload413Task = mediaClient.UploadAsync(payload, WaMediaType.Document);
        Node mcReq1 = await wire.ReadClientNodeAsync();
        wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue> { ["id"] = mcReq1.GetAttr("id")!, ["type"] = "result" }, new Node[]
        {
            new("media_conn", new Dictionary<string, NodeValue> { ["auth"] = "AUTH_1", ["ttl"] = "3600" }, new Node[]
            {
                new("host", new Dictionary<string, NodeValue> { ["hostname"] = "mmg.whatsapp.net", ["type"] = "fallback" }),
                new("host", new Dictionary<string, NodeValue> { ["hostname"] = "h413.cdn.whatsapp.net", ["type"] = "primary", ["fallback_hostname"] = "h-never.cdn.whatsapp.net" })
            })
        }));

        await Assert.ThrowsExceptionAsync<IOException>(() => upload413Task);
        // mmg.whatsapp.net (fallback, SupportsUpload=false) was skipped AND h-never was NEVER tried after 413!
        Assert.IsFalse(http.Requests.Any(r => r.Url.Host == "mmg.whatsapp.net"));
        Assert.IsFalse(http.Requests.Any(r => r.Url.Host == "h-never.cdn.whatsapp.net"));
        Assert.AreEqual(1, http.Requests.Count(r => r.Url.Host == "h413.cdn.whatsapp.net"));

        // 2) 401 on host triggers immediate single media_conn refresh and succeeds on refreshed host!
        var http2 = new MockMmsHttpClient();
        http2.HostStatusOverrides["h401.cdn.whatsapp.net"] = HttpStatusCode.Unauthorized;
        var mediaClient2 = new MediaTransferClient(wire.Iq, http2);
        Task<UploadedMediaResult> upload401Task = mediaClient2.UploadAsync(payload, WaMediaType.Document);
        Node mcReq2 = await wire.ReadClientNodeAsync();
        wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue> { ["id"] = mcReq2.GetAttr("id")!, ["type"] = "result" }, new Node[]
        {
            new("media_conn", new Dictionary<string, NodeValue> { ["auth"] = "AUTH_STALE", ["ttl"] = "3600" }, new Node[]
            {
                new("host", new Dictionary<string, NodeValue> { ["hostname"] = "h401.cdn.whatsapp.net", ["type"] = "primary", ["fallback_hostname"] = "h-skipped-stale.cdn.whatsapp.net" })
            })
        }));
        Node mcReq3 = await wire.ReadClientNodeAsync();
        wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue> { ["id"] = mcReq3.GetAttr("id")!, ["type"] = "result" }, new Node[]
        {
            new("media_conn", new Dictionary<string, NodeValue> { ["auth"] = "AUTH_FRESH", ["ttl"] = "3600" }, new Node[]
            {
                new("host", new Dictionary<string, NodeValue> { ["hostname"] = "h-fresh.cdn.whatsapp.net", ["type"] = "primary" })
            })
        }));

        UploadedMediaResult ok = await upload401Task;
        Assert.AreEqual("/v/t62.7118-24/uploaded-1.enc", ok.DirectPath);
        Assert.IsFalse(http2.Requests.Any(r => r.Url.Host == "h-skipped-stale.cdn.whatsapp.net"));
        Assert.IsTrue(http2.Requests.Any(r => r.Url.Host == "h-fresh.cdn.whatsapp.net"));
    }

    [TestMethod]
    public async Task MediaTransferClient_Resume415Fallback_507Throttle_And_DownloadErrorSemanticsAsync()
    {
        await using var wire = new LocalWirePair();
        await using var router = new StanzaRouter(wire.Socket, wire.Iq, new StanzaHandlers());

        // 1) Resumed upload uses exclusive byteend == encTotalLen and falls back to offset 0 on 415.
        var resumeHttp = new Resume415HttpClient();
        var mediaClient = new MediaTransferClient(wire.Iq, resumeHttp);
        byte[] bigPayload = new byte[MediaTransferClient.ResumableMinBytes + 512];
        new Random(42).NextBytes(bigPayload);
        int expectedEncLen = ((bigPayload.Length / 16) + 1) * 16 + 10; // PKCS7 block + 10-byte HMAC trailer

        Task<UploadedMediaResult> resumeTask = mediaClient.UploadAsync(bigPayload, WaMediaType.Document);
        Node mcReq = await wire.ReadClientNodeAsync();
        wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue> { ["id"] = mcReq.GetAttr("id")!, ["type"] = "result" }, new Node[]
        {
            new("media_conn", new Dictionary<string, NodeValue> { ["auth"] = "AUTH_R", ["ttl"] = "3600" }, new Node[]
            {
                new("host", new Dictionary<string, NodeValue> { ["hostname"] = "cdn-r.whatsapp.net", ["type"] = "primary" })
            })
        }));

        UploadedMediaResult resumed = await resumeTask;
        Assert.AreEqual(0, resumed.UploadedFromOffset);
        Assert.IsTrue(resumeHttp.PostUrls.Any(u => u.Query.Contains($"bytestart=500000&byteend={expectedEncLen}", StringComparison.Ordinal)));
        Assert.IsTrue(resumeHttp.PostUrls.Any(u => !u.Query.Contains("resume=1", StringComparison.Ordinal) && !u.Query.Contains("bytestart=", StringComparison.Ordinal)));

        // 2) 507 InsufficientStorage on upload fails fast without trying fallback host.
        var http507 = new MockMmsHttpClient();
        http507.HostStatusOverrides["h507.cdn.whatsapp.net"] = HttpStatusCode.InsufficientStorage;
        var client507 = new MediaTransferClient(wire.Iq, http507);
        Task<UploadedMediaResult> up507 = client507.UploadAsync(new byte[] { 1, 2, 3 }, WaMediaType.Document);
        Node mc507 = await wire.ReadClientNodeAsync();
        wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue> { ["id"] = mc507.GetAttr("id")!, ["type"] = "result" }, new Node[]
        {
            new("media_conn", new Dictionary<string, NodeValue> { ["auth"] = "AUTH_507", ["ttl"] = "3600" }, new Node[]
            {
                new("host", new Dictionary<string, NodeValue> { ["hostname"] = "h507.cdn.whatsapp.net", ["type"] = "primary", ["fallback_hostname"] = "h507-never.cdn.whatsapp.net" })
            })
        }));
        await Assert.ThrowsExceptionAsync<IOException>(() => up507);
        Assert.IsFalse(http507.Requests.Any(r => r.Url.Host == "h507-never.cdn.whatsapp.net"));

        // 3) Download 404 fails fast without hitting fallback host or refreshing media_conn.
        var http404 = new MockMmsHttpClient();
        var client404 = new MediaTransferClient(wire.Iq, http404);
        Task<byte[]> dl404 = client404.DownloadAsync("/v/missing.enc", WaMediaType.Document);
        Node mc404 = await wire.ReadClientNodeAsync();
        wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue> { ["id"] = mc404.GetAttr("id")!, ["type"] = "result" }, new Node[]
        {
            new("media_conn", new Dictionary<string, NodeValue> { ["auth"] = "AUTH_404", ["ttl"] = "3600" }, new Node[]
            {
                new("host", new Dictionary<string, NodeValue> { ["hostname"] = "dl-404.cdn.whatsapp.net", ["type"] = "primary", ["fallback_hostname"] = "dl-never.cdn.whatsapp.net" })
            })
        }));
        await Assert.ThrowsExceptionAsync<IOException>(() => dl404);
        Assert.IsFalse(http404.Requests.Any(r => r.Url.Host == "dl-never.cdn.whatsapp.net"));
        Assert.AreEqual(1, http404.Requests.Count);
    }

    private sealed class Resume415HttpClient : IHttpClient
    {
        public List<Uri> PostUrls { get; } = new();

        public Task<byte[]> GetBytesAsync(Uri url, long maxBytes = 64 * 1024 * 1024, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<byte[]> PostBytesAsync(Uri url, ReadOnlyMemory<byte> body, string contentType = "application/octet-stream", CancellationToken ct = default)
        {
            PostUrls.Add(url);
            if (url.Query.Contains("resume=1", StringComparison.Ordinal))
            {
                return Task.FromResult(Encoding.UTF8.GetBytes("{\"resume\":500000}"));
            }
            if (url.Query.Contains("bytestart=", StringComparison.Ordinal))
            {
                throw new HttpRequestException("415 Unsupported Media Type", null, HttpStatusCode.UnsupportedMediaType);
            }
            return Task.FromResult(Encoding.UTF8.GetBytes("{\"url\":\"https://cdn-r.whatsapp.net/v/ok.enc\",\"direct_path\":\"/v/ok.enc\",\"handle\":\"h-ok\"}"));
        }
    }

    [TestMethod]
    public async Task HistorySyncNotification_CdnFailureAfterAck_IsDurablyQueuedAndDrainedOnReconnect()
    {
        await using var primaryDb = new SqliteBackend(":memory:");
        DeviceCredentials primaryCreds = await primaryDb.Device.LoadOrCreateAsync();
        primaryCreds.Pn = Jid.PnDevice("15551110000", 0);
        primaryCreds.Lid = Jid.LidDevice("100000000000001", 0);
        await primaryDb.Device.SaveAsync(primaryCreds);

        await using var companionDb = new SqliteBackend(":memory:");
        DeviceCredentials compCreds = await companionDb.Device.LoadOrCreateAsync();
        compCreds.Pn = Jid.PnDevice("15551110000", 1);
        compCreds.Lid = Jid.LidDevice("100000000000001", 1);
        await companionDb.Device.SaveAsync(compCreds);

        var spkRecord = PreKeyManager.EncodeSignedPreKeyRecord(
            compCreds.SignedPreKeyId,
            compCreds.SignedPreKey,
            compCreds.SignedPreKeySignature,
            1700000000);
        await companionDb.Signal.SaveSignedPreKeyAsync(new SignedPreKeyEntry(
            compCreds.SignedPreKeyId,
            spkRecord,
            compCreds.SignedPreKeySignature,
            1700000000));
        var otpk = PreKeyManager.GeneratePreKeys(1, 1)[0];
        await companionDb.Signal.SavePreKeysAsync([(otpk.Id, otpk.RecordBytes)]);

        var bundle = new PreKeyBundle(
            compCreds.RegistrationId,
            1,
            compCreds.SignedPreKeyId,
            compCreds.SignedPreKey.PublicKey,
            compCreds.SignedPreKeySignature,
            compCreds.IdentityKey.PublicKey,
            otpk.Id,
            otpk.KeyPair.PublicKey);
        SignalSession senderSession = SignalCipher.InitiateSession(bundle, primaryCreds.IdentityKey, primaryCreds.RegistrationId);

        // Build encrypted CDN history sync chunk that initially fails on CDN download.
        var hsProto = new HistorySync
        {
            SyncType = HistorySync.Types.HistorySyncType.Recent,
            Progress = 100
        };
        var conv = new Conversation { Id = "15553330000@s.whatsapp.net", Name = "Charlie" };
        conv.Messages.Add(new HistorySyncMsg
        {
            Message = new WebMessageInfo
            {
                Key = new MessageKey { Id = "HIST-RETRY-1", RemoteJid = "15553330000@s.whatsapp.net", FromMe = false },
                MessageTimestamp = 1700000200,
                Message = new Message { Conversation = "Recovered after drop" }
            }
        });
        hsProto.Conversations.Add(conv);

        MediaUploadEncryptionResult encHist = MediaCipher.EncryptForUpload(CompressZlib(hsProto.ToByteArray()), WaMediaType.History);

        var cache = new LidPnCache();
        var events = Channel.CreateUnbounded<WhatsAppEvent>();
        await using var wire = new LocalWirePair();
        await using var router = new StanzaRouter(wire.Socket, wire.Iq, new StanzaHandlers());
        var http = new MockMmsHttpClient();
        http.StoredBlobs["/v/hist-retry-1.enc"] = encHist.DataToUpload;
        http.FailingHosts.Add("hist-retry-cdn.whatsapp.net");

        var mediaClient = new MediaTransferClient(wire.Iq, http);
        var historySync = new HistorySyncCoordinator(companionDb, cache, mediaClient, e => events.Writer.WriteAsync(e));
        var retry = new RetryCoordinator(wire.Socket, companionDb, new PreKeyFetchClient(wire.Iq, companionDb, cache, compCreds), cache, compCreds, e => events.Writer.WriteAsync(e));
        var receiver = new MessageReceiver(wire.Socket, companionDb, cache, compCreds, retry, e => events.Writer.WriteAsync(e), historySync: historySync);

        var msg = new Message
        {
            ProtocolMessage = new Message.Types.ProtocolMessage
            {
                Type = Message.Types.ProtocolMessage.Types.Type.HistorySyncNotification,
                HistorySyncNotification = new Message.Types.HistorySyncNotification
                {
                    SyncType = Message.Types.HistorySyncType.Recent,
                    DirectPath = "/v/hist-retry-1.enc",
                    MediaKey = ByteString.CopyFrom(encHist.MediaKey32),
                    FileSha256 = ByteString.CopyFrom(encHist.FileSha256),
                    FileEncSha256 = ByteString.CopyFrom(encHist.FileEncSha256)
                }
            }
        };

        SignalEncryptedPayload encrypted = SignalCipher.Encrypt(
            senderSession,
            MessageFraming.EncodeAndPadMessage(msg),
            primaryCreds.IdentityKey,
            primaryCreds.RegistrationId);

        var incomingStanza = new Node(
            "message",
            new Dictionary<string, NodeValue>
            {
                ["id"] = "HS-STZ-1",
                ["from"] = primaryCreds.Lid!.Value,
                ["to"] = compCreds.Lid!.Value,
                ["type"] = "text",
                ["t"] = "1700000201"
            },
            new Node[]
            {
                new("enc", new Dictionary<string, NodeValue> { ["v"] = "2", ["type"] = encrypted.Type == SignalCiphertextType.PreKeyMessage ? "pkmsg" : "msg" }, encrypted.Bytes)
            });

        Task handleTask = receiver.HandleMessageStanzaAsync(incomingStanza);

        Node receipt = await wire.ReadClientNodeAsync();
        Assert.AreEqual("receipt", receipt.Tag);
        Assert.AreEqual("HS-STZ-1", receipt.GetAttr("id"));
        Assert.AreEqual(ReceiptStanza.TypeHistSync, receipt.GetAttr("type"));

        Node mcReq1 = await wire.ReadClientNodeAsync();
        wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue> { ["id"] = mcReq1.GetAttr("id")!, ["type"] = "result" }, new Node[]
        {
            new("media_conn", new Dictionary<string, NodeValue> { ["auth"] = "HIST_RETRY_AUTH", ["ttl"] = "3600" }, new Node[]
            {
                new("host", new Dictionary<string, NodeValue> { ["hostname"] = "hist-retry-cdn.whatsapp.net", ["type"] = "primary" })
            })
        }));

        // MediaTransferClient performs a forceRefresh media_conn retry when all CDN hosts fail.
        Node mcReq2 = await wire.ReadClientNodeAsync();
        wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue> { ["id"] = mcReq2.GetAttr("id")!, ["type"] = "result" }, new Node[]
        {
            new("media_conn", new Dictionary<string, NodeValue> { ["auth"] = "HIST_RETRY_AUTH", ["ttl"] = "3600" }, new Node[]
            {
                new("host", new Dictionary<string, NodeValue> { ["hostname"] = "hist-retry-cdn.whatsapp.net", ["type"] = "primary" })
            })
        }));

        await handleTask;

        WhatsAppEvent notifEvt = await events.Reader.ReadAsync();
        Assert.IsInstanceOfType<HistorySyncNotificationReceivedEvent>(notifEvt);
        Assert.AreEqual(HistorySync.Types.HistorySyncType.Recent, ((HistorySyncNotificationReceivedEvent)notifEvt).SyncType);

        WhatsAppEvent failureEvt = await events.Reader.ReadAsync();
        Assert.IsInstanceOfType<DecryptionFailureEvent>(failureEvt);
        Assert.AreEqual("HistorySyncDownloadError", ((DecryptionFailureEvent)failureEvt).Reason);

        var pendingAfterFailure = await companionDb.History.GetPendingHistorySyncsAsync();
        Assert.AreEqual(1, pendingAfterFailure.Count);
        Assert.AreEqual("HS-STZ-1", pendingAfterFailure[0].Id);

        // Simulate reconnect where CDN host becomes reachable again and DrainPendingAsync runs.
        http.FailingHosts.Remove("hist-retry-cdn.whatsapp.net");
        int recovered = await historySync.DrainPendingAsync();
        Assert.AreEqual(1, recovered);
        Assert.AreEqual(0, (await companionDb.History.GetPendingHistorySyncsAsync()).Count);

        IReadOnlyList<MessageRecord> recoveredMsgs = await companionDb.History.GetMessagesAsync("15553330000@s.whatsapp.net", null, 10);
        Assert.AreEqual(1, recoveredMsgs.Count);
        Assert.AreEqual("HIST-RETRY-1", recoveredMsgs[0].Id);
        Assert.AreEqual("Recovered after drop", recoveredMsgs[0].Text);
    }

    [TestMethod]
    public async Task HistorySyncNotification_ExpiredCdn404_SendsPeerServerErrorReceipt_MarksReuploadPending_AndRecoversOnOriginalMessageIdReupload()
    {
        await using var primaryDb = new SqliteBackend(":memory:");
        DeviceCredentials primaryCreds = await primaryDb.Device.LoadOrCreateAsync();
        primaryCreds.Pn = Jid.PnDevice("15551110000", 0);
        primaryCreds.Lid = Jid.LidDevice("100000000000001", 0);
        await primaryDb.Device.SaveAsync(primaryCreds);

        await using var companionDb = new SqliteBackend(":memory:");
        DeviceCredentials compCreds = await companionDb.Device.LoadOrCreateAsync();
        compCreds.Pn = Jid.PnDevice("15551110000", 1);
        compCreds.Lid = Jid.LidDevice("100000000000001", 1);
        await companionDb.Device.SaveAsync(compCreds);

        var spkRecord = PreKeyManager.EncodeSignedPreKeyRecord(
            compCreds.SignedPreKeyId,
            compCreds.SignedPreKey,
            compCreds.SignedPreKeySignature,
            1700000000);
        await companionDb.Signal.SaveSignedPreKeyAsync(new SignedPreKeyEntry(
            compCreds.SignedPreKeyId,
            spkRecord,
            compCreds.SignedPreKeySignature,
            1700000000));
        var otpk = PreKeyManager.GeneratePreKeys(1, 1)[0];
        await companionDb.Signal.SavePreKeysAsync([(otpk.Id, otpk.RecordBytes)]);

        var bundle = new PreKeyBundle(
            compCreds.RegistrationId,
            1,
            compCreds.SignedPreKeyId,
            compCreds.SignedPreKey.PublicKey,
            compCreds.SignedPreKeySignature,
            compCreds.IdentityKey.PublicKey,
            otpk.Id,
            otpk.KeyPair.PublicKey);
        SignalSession senderSession = SignalCipher.InitiateSession(bundle, primaryCreds.IdentityKey, primaryCreds.RegistrationId);

        var hsProto = new HistorySync
        {
            SyncType = HistorySync.Types.HistorySyncType.Recent,
            Progress = 100
        };
        var conv = new Conversation { Id = "15554440000@s.whatsapp.net", Name = "Dana" };
        conv.Messages.Add(new HistorySyncMsg
        {
            Message = new WebMessageInfo
            {
                Key = new MessageKey { Id = "HIST-REUPLOADED-1", RemoteJid = "15554440000@s.whatsapp.net", FromMe = false },
                MessageTimestamp = 1700000300,
                Message = new Message { Conversation = "Reuploaded after CDN expiry" }
            }
        });
        hsProto.Conversations.Add(conv);

        byte[] expiredMediaKey = RandomNumberGenerator.GetBytes(32);
        MediaUploadEncryptionResult reuploadedEnc = MediaCipher.EncryptForUpload(CompressZlib(hsProto.ToByteArray()), WaMediaType.History);

        var cache = new LidPnCache();
        var events = Channel.CreateUnbounded<WhatsAppEvent>();
        await using var wire = new LocalWirePair();
        await using var router = new StanzaRouter(wire.Socket, wire.Iq, new StanzaHandlers());
        var http = new MockMmsHttpClient();
        // NOTE: "/v/expired-hist-1.enc" intentionally absent so CDN returns 404 NotFound.
        http.StoredBlobs["/v/reupload-hist-2.enc"] = reuploadedEnc.DataToUpload;

        var mediaClient = new MediaTransferClient(wire.Iq, http);
        var historySync = new HistorySyncCoordinator(
            companionDb,
            cache,
            mediaClient,
            e => events.Writer.WriteAsync(e),
            wire.Socket,
            compCreds);
        var retry = new RetryCoordinator(wire.Socket, companionDb, new PreKeyFetchClient(wire.Iq, companionDb, cache, compCreds), cache, compCreds, e => events.Writer.WriteAsync(e));
        var receiver = new MessageReceiver(wire.Socket, companionDb, cache, compCreds, retry, e => events.Writer.WriteAsync(e), historySync: historySync);

        static Node WrapEncryptedProtocolMessage(
            SignalSession session,
            DeviceCredentials sender,
            DeviceCredentials recipient,
            string stanzaId,
            Message message)
        {
            SignalEncryptedPayload enc = SignalCipher.Encrypt(
                session,
                MessageFraming.EncodeAndPadMessage(message),
                sender.IdentityKey,
                sender.RegistrationId);
            return new Node(
                "message",
                new Dictionary<string, NodeValue>
                {
                    ["id"] = stanzaId,
                    ["from"] = sender.Lid!.Value,
                    ["to"] = recipient.Lid!.Value,
                    ["type"] = "text",
                    ["t"] = "1700000301"
                },
                new Node[]
                {
                    new("enc", new Dictionary<string, NodeValue> { ["v"] = "2", ["type"] = enc.Type == SignalCiphertextType.PreKeyMessage ? "pkmsg" : "msg" }, enc.Bytes)
                });
        }

        // 1) Initial HistorySyncNotification points to expired CDN path -> 404 triggers peer server-error receipt.
        Node expiredStanza = WrapEncryptedProtocolMessage(
            senderSession,
            primaryCreds,
            compCreds,
            "HS-EXP-1",
            new Message
            {
                ProtocolMessage = new Message.Types.ProtocolMessage
                {
                    Type = Message.Types.ProtocolMessage.Types.Type.HistorySyncNotification,
                    HistorySyncNotification = new Message.Types.HistorySyncNotification
                    {
                        SyncType = Message.Types.HistorySyncType.Recent,
                        DirectPath = "/v/expired-hist-1.enc",
                        MediaKey = ByteString.CopyFrom(expiredMediaKey)
                    }
                }
            });

        Task handleExpiredTask = receiver.HandleMessageStanzaAsync(expiredStanza);

        Node histSyncAck = await wire.ReadClientNodeAsync();
        Assert.AreEqual("receipt", histSyncAck.Tag);
        Assert.AreEqual(ReceiptStanza.TypeHistSync, histSyncAck.GetAttr("type"));

        Node nextNode = await wire.ReadClientNodeAsync();
        while (nextNode.Tag == "iq")
        {
            wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue> { ["id"] = nextNode.GetAttr("id")!, ["type"] = "result" }, new Node[]
            {
                new("media_conn", new Dictionary<string, NodeValue> { ["auth"] = "HIST_EXP_AUTH", ["ttl"] = "3600" }, new Node[]
                {
                    new("host", new Dictionary<string, NodeValue> { ["hostname"] = "hist-exp-cdn.whatsapp.net", ["type"] = "primary" })
                })
            }));
            nextNode = await wire.ReadClientNodeAsync();
        }

        Node serverErrReceipt = nextNode;
        Assert.AreEqual("receipt", serverErrReceipt.Tag);
        Assert.AreEqual("HS-EXP-1", serverErrReceipt.GetAttr("id"));
        Assert.AreEqual("server-error", serverErrReceipt.GetAttr("type"));
        Assert.AreEqual("peer", serverErrReceipt.GetAttr("category"));
        Assert.AreEqual(compCreds.Lid!.Value.ToNonAd().ToString(), serverErrReceipt.GetAttr("to"));

        // Cryptographically verify encrypted ServerErrorReceipt matches expiredMediaKey + "HS-EXP-1".
        byte[] encP = ((NodeContent.BytesContent)serverErrReceipt.GetChild("encrypt")!.GetChild("enc_p")!.Content!).Bytes;
        byte[] encIv = ((NodeContent.BytesContent)serverErrReceipt.GetChild("encrypt")!.GetChild("enc_iv")!.Content!).Bytes;
        byte[] derivedKey = MediaRetryCrypto.DeriveKey(expiredMediaKey);
        byte[] plain = new byte[encP.Length - MediaRetryCrypto.TagSizeBytes];
        using (var aes = new AesGcm(derivedKey, MediaRetryCrypto.TagSizeBytes))
        {
            aes.Decrypt(encIv, encP.AsSpan(0, plain.Length), encP.AsSpan(plain.Length), plain, Encoding.UTF8.GetBytes("HS-EXP-1"));
        }
        Assert.AreEqual("HS-EXP-1", ServerErrorReceipt.Parser.ParseFrom(plain).StanzaId);

        await handleExpiredTask;
        Node expMsgAck = await wire.ReadClientNodeAsync();
        Assert.AreEqual("ack", expMsgAck.Tag);
        Assert.AreEqual("HS-EXP-1", expMsgAck.GetAttr("id"));

        Assert.AreEqual(0, await historySync.DrainPendingAsync(), "reuploadPending row must not hammer expired URL");

        // 2) Primary phone responds with a re-uploaded chunk carrying OriginalMessageId = "HS-EXP-1".
        Node reuploadStanza = WrapEncryptedProtocolMessage(
            senderSession,
            primaryCreds,
            compCreds,
            "HS-REUPLOAD-2",
            new Message
            {
                ProtocolMessage = new Message.Types.ProtocolMessage
                {
                    Type = Message.Types.ProtocolMessage.Types.Type.HistorySyncNotification,
                    HistorySyncNotification = new Message.Types.HistorySyncNotification
                    {
                        SyncType = Message.Types.HistorySyncType.Recent,
                        OriginalMessageId = "HS-EXP-1",
                        DirectPath = "/v/reupload-hist-2.enc",
                        MediaKey = ByteString.CopyFrom(reuploadedEnc.MediaKey32),
                        FileSha256 = ByteString.CopyFrom(reuploadedEnc.FileSha256),
                        FileEncSha256 = ByteString.CopyFrom(reuploadedEnc.FileEncSha256)
                    }
                }
            });

        Task handleReuploadTask = receiver.HandleMessageStanzaAsync(reuploadStanza);
        Node reuploadAck = await wire.ReadClientNodeAsync();
        Assert.AreEqual("HS-REUPLOAD-2", reuploadAck.GetAttr("id"));
        Assert.AreEqual(ReceiptStanza.TypeHistSync, reuploadAck.GetAttr("type"));

        await handleReuploadTask;

        Assert.AreEqual(0, (await companionDb.History.GetPendingHistorySyncsAsync()).Count);
        IReadOnlyList<MessageRecord> recovered = await companionDb.History.GetMessagesAsync("15554440000@s.whatsapp.net", null, 10);
        Assert.AreEqual(1, recovered.Count);
        Assert.AreEqual("HIST-REUPLOADED-1", recovered[0].Id);
        Assert.AreEqual("Reuploaded after CDN expiry", recovered[0].Text);
    }

    [TestMethod]
    public async Task InitialBootstrapNotification_TransientFailure_IsNotPersistedInPendingQueue()
    {
        await using var primaryDb = new SqliteBackend(":memory:");
        DeviceCredentials primaryCreds = await primaryDb.Device.LoadOrCreateAsync();
        primaryCreds.Pn = Jid.PnDevice("15551110000", 0);
        primaryCreds.Lid = Jid.LidDevice("100000000000001", 0);
        await primaryDb.Device.SaveAsync(primaryCreds);

        await using var companionDb = new SqliteBackend(":memory:");
        DeviceCredentials compCreds = await companionDb.Device.LoadOrCreateAsync();
        compCreds.Pn = Jid.PnDevice("15551110000", 1);
        compCreds.Lid = Jid.LidDevice("100000000000001", 1);
        await companionDb.Device.SaveAsync(compCreds);

        var spkRecord = PreKeyManager.EncodeSignedPreKeyRecord(
            compCreds.SignedPreKeyId,
            compCreds.SignedPreKey,
            compCreds.SignedPreKeySignature,
            1700000000);
        await companionDb.Signal.SaveSignedPreKeyAsync(new SignedPreKeyEntry(
            compCreds.SignedPreKeyId,
            spkRecord,
            compCreds.SignedPreKeySignature,
            1700000000));
        var otpk = PreKeyManager.GeneratePreKeys(1, 1)[0];
        await companionDb.Signal.SavePreKeysAsync([(otpk.Id, otpk.RecordBytes)]);

        var bundle = new PreKeyBundle(
            compCreds.RegistrationId,
            1,
            compCreds.SignedPreKeyId,
            compCreds.SignedPreKey.PublicKey,
            compCreds.SignedPreKeySignature,
            compCreds.IdentityKey.PublicKey,
            otpk.Id,
            otpk.KeyPair.PublicKey);
        SignalSession senderSession = SignalCipher.InitiateSession(bundle, primaryCreds.IdentityKey, primaryCreds.RegistrationId);

        var hsProto = new HistorySync
        {
            SyncType = HistorySync.Types.HistorySyncType.InitialBootstrap,
            Progress = 0
        };
        var conv = new Conversation { Id = "15559990000@s.whatsapp.net", Name = "Bootstrap User" };
        conv.Messages.Add(new HistorySyncMsg
        {
            Message = new WebMessageInfo
            {
                Key = new MessageKey { Id = "HIST-BOOT-1", RemoteJid = "15559990000@s.whatsapp.net", FromMe = false },
                MessageTimestamp = 1700000400,
                Message = new Message { Conversation = "Bootstrap inline retry test" }
            }
        });
        hsProto.Conversations.Add(conv);

        MediaUploadEncryptionResult encHist = MediaCipher.EncryptForUpload(CompressZlib(hsProto.ToByteArray()), WaMediaType.History);

        var cache = new LidPnCache();
        var events = Channel.CreateUnbounded<WhatsAppEvent>();
        await using var wire = new LocalWirePair();
        await using var router = new StanzaRouter(wire.Socket, wire.Iq, new StanzaHandlers());
        var http = new MockMmsHttpClient();
        http.StoredBlobs["/v/hist-boot-1.enc"] = encHist.DataToUpload;
        http.FailingHosts.Add("hist-boot-cdn.whatsapp.net");

        var mediaClient = new MediaTransferClient(wire.Iq, http);
        var historySync = new HistorySyncCoordinator(companionDb, cache, mediaClient, e => events.Writer.WriteAsync(e), wire.Socket, compCreds);
        var retry = new RetryCoordinator(wire.Socket, companionDb, new PreKeyFetchClient(wire.Iq, companionDb, cache, compCreds), cache, compCreds, e => events.Writer.WriteAsync(e));
        var receiver = new MessageReceiver(wire.Socket, companionDb, cache, compCreds, retry, e => events.Writer.WriteAsync(e), historySync: historySync);

        var msg = new Message
        {
            ProtocolMessage = new Message.Types.ProtocolMessage
            {
                Type = Message.Types.ProtocolMessage.Types.Type.HistorySyncNotification,
                HistorySyncNotification = new Message.Types.HistorySyncNotification
                {
                    SyncType = Message.Types.HistorySyncType.InitialBootstrap,
                    DirectPath = "/v/hist-boot-1.enc",
                    MediaKey = ByteString.CopyFrom(encHist.MediaKey32),
                    FileSha256 = ByteString.CopyFrom(encHist.FileSha256),
                    FileEncSha256 = ByteString.CopyFrom(encHist.FileEncSha256),
                    FileLength = 2048
                }
            }
        };

        SignalEncryptedPayload encrypted = SignalCipher.Encrypt(
            senderSession,
            MessageFraming.EncodeAndPadMessage(msg),
            primaryCreds.IdentityKey,
            primaryCreds.RegistrationId);

        var bootStanza = new Node(
            "message",
            new Dictionary<string, NodeValue>
            {
                ["id"] = "HS-BOOT-1",
                ["from"] = primaryCreds.Lid!.Value,
                ["to"] = compCreds.Lid!.Value,
                ["type"] = "text",
                ["t"] = "1700000401"
            },
            new Node[]
            {
                new("enc", new Dictionary<string, NodeValue> { ["v"] = "2", ["type"] = encrypted.Type == SignalCiphertextType.PreKeyMessage ? "pkmsg" : "msg" }, encrypted.Bytes)
            });

        Task handleTask = receiver.HandleMessageStanzaAsync(bootStanza);

        Node ack = await wire.ReadClientNodeAsync();
        Assert.AreEqual(ReceiptStanza.TypeHistSync, ack.GetAttr("type"));

        // ProcessCriticalBootstrapNotificationAsync retries up to 3 attempts, and each failed CDN pass
        // triggers a forceRefresh media_conn IQ in MediaTransferClient. Answer all media_conn IQs until handleTask completes.
        while (!handleTask.IsCompleted)
        {
            Task<Node> nextNodeTask = wire.ReadClientNodeAsync();
            Task completed = await Task.WhenAny(handleTask, nextNodeTask);
            if (completed == handleTask)
            {
                break;
            }

            Node mcReq = await nextNodeTask;
            if (mcReq.Tag != "iq")
            {
                continue;
            }
            wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue> { ["id"] = mcReq.GetAttr("id")!, ["type"] = "result" }, new Node[]
            {
                new("media_conn", new Dictionary<string, NodeValue> { ["auth"] = "HIST_BOOT_AUTH", ["ttl"] = "3600" }, new Node[]
                {
                    new("host", new Dictionary<string, NodeValue> { ["hostname"] = "hist-boot-cdn.whatsapp.net", ["type"] = "primary" })
                })
            }));
        }

        await handleTask;

        // HistorySyncNotificationReceivedEvent was emitted immediately before download, followed by failure.
        WhatsAppEvent ev1 = await events.Reader.ReadAsync();
        Assert.IsInstanceOfType<HistorySyncNotificationReceivedEvent>(ev1);
        Assert.AreEqual(HistorySync.Types.HistorySyncType.InitialBootstrap, ((HistorySyncNotificationReceivedEvent)ev1).SyncType);
        Assert.AreEqual(2048UL, ((HistorySyncNotificationReceivedEvent)ev1).FileLength);

        WhatsAppEvent ev2 = await events.Reader.ReadAsync();
        Assert.IsInstanceOfType<DecryptionFailureEvent>(ev2);

        // InitialBootstrap must NEVER sit in pending_history_syncs to replay stale state hours later.
        Assert.AreEqual(0, (await companionDb.History.GetPendingHistorySyncRecordsAsync()).Count);
    }

    [TestMethod]
    public async Task DrainPendingAsync_PipelinesMultipleChunks_AndAppliesAllReadyRows()
    {
        await using var companionDb = new SqliteBackend(":memory:");
        await companionDb.InitializeAsync();

        var cache = new LidPnCache();
        var events = Channel.CreateUnbounded<WhatsAppEvent>();
        await using var wire = new LocalWirePair();
        await using var router = new StanzaRouter(wire.Socket, wire.Iq, new StanzaHandlers());
        var http = new MockMmsHttpClient();

        for (int i = 1; i <= 4; i++)
        {
            var hs = new HistorySync
            {
                SyncType = HistorySync.Types.HistorySyncType.Recent,
                ChunkOrder = (uint)i,
                Progress = (uint)(i * 25)
            };
            var conv = new Conversation { Id = $"1555000000{i}@s.whatsapp.net", Name = $"Chat {i}" };
            conv.Messages.Add(new HistorySyncMsg
            {
                Message = new WebMessageInfo
                {
                    Key = new MessageKey { Id = $"PIPE-{i}", RemoteJid = conv.Id, FromMe = false },
                    MessageTimestamp = (ulong)(1_700_000_000 + i),
                    Message = new Message { Conversation = $"Message {i}" }
                }
            });
            hs.Conversations.Add(conv);

            MediaUploadEncryptionResult enc = MediaCipher.EncryptForUpload(CompressZlib(hs.ToByteArray()), WaMediaType.History);
            string path = $"/v/pipe-{i}.enc";
            http.StoredBlobs[path] = enc.DataToUpload;

            var notif = new Message.Types.HistorySyncNotification
            {
                SyncType = Message.Types.HistorySyncType.Recent,
                ChunkOrder = (uint)i,
                Progress = (uint)(i * 25),
                DirectPath = path,
                MediaKey = ByteString.CopyFrom(enc.MediaKey32),
                FileSha256 = ByteString.CopyFrom(enc.FileSha256),
                FileEncSha256 = ByteString.CopyFrom(enc.FileEncSha256)
            };
            await companionDb.History.EnqueuePendingHistorySyncAsync($"HS-PIPE-{i}", notif.ToByteArray());
        }

        var mediaClient = new MediaTransferClient(wire.Iq, http);
        var historySync = new HistorySyncCoordinator(companionDb, cache, mediaClient, e => events.Writer.WriteAsync(e));

        Task<int> drainTask = historySync.DrainPendingAsync();

        // Respond to initial media_conn IQ query cleanly.
        Node mcReq = await wire.ReadClientNodeAsync();
        Assert.AreEqual("iq", mcReq.Tag);
        wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue> { ["id"] = mcReq.GetAttr("id")!, ["type"] = "result" }, new Node[]
        {
            new("media_conn", new Dictionary<string, NodeValue> { ["auth"] = "PIPE_AUTH", ["ttl"] = "3600" }, new Node[]
            {
                new("host", new Dictionary<string, NodeValue> { ["hostname"] = "pipe-cdn.whatsapp.net", ["type"] = "primary" })
            })
        }));

        int recovered = await drainTask;
        Assert.AreEqual(4, recovered);
        Assert.AreEqual(0, (await companionDb.History.GetPendingHistorySyncRecordsAsync()).Count);
        Assert.AreEqual(4, await companionDb.History.GetChatCountAsync());
        Assert.AreEqual(4, await companionDb.History.GetMessageCountAsync());

        HistorySyncProgressState? state = await companionDb.History.GetHistorySyncProgressStateAsync();
        Assert.IsNotNull(state);
        Assert.IsTrue(state.RecentCompleted);
        Assert.AreEqual(4, state.LastChunkOrder);
        Assert.AreEqual(4, state.TotalChunks);
        Assert.AreEqual(100, state.LatestProgress);
    }

    [TestMethod]
    public async Task HistorySyncCoordinator_PersistsInitialBootstrapCompletion_SkipsDuplicates_And_DropsInvalidOnDemandChunks()
    {
        await using var backend = new SqliteBackend(":memory:");
        await backend.InitializeAsync();
        var cache = new LidPnCache();
        var events = Channel.CreateUnbounded<WhatsAppEvent>();
        var historySync = new HistorySyncCoordinator(backend, cache, mediaClient: null, e => events.Writer.WriteAsync(e));

        // 1) InitialBootstrap sets InitialCompleted = true
        var bootProto1 = new HistorySync { SyncType = HistorySync.Types.HistorySyncType.InitialBootstrap, ChunkOrder = 0, Progress = 100 };
        bootProto1.Conversations.Add(new Conversation { Id = "15553330001@s.whatsapp.net", Name = "First" });
        var bootNotif1 = new Message.Types.HistorySyncNotification
        {
            SyncType = Message.Types.HistorySyncType.InitialBootstrap,
            ChunkOrder = 0,
            Progress = 100,
            InitialHistBootstrapInlinePayload = ByteString.CopyFrom(CompressZlib(bootProto1.ToByteArray()))
        };
        HistorySyncBatch b1 = await historySync.ProcessNotificationAsync(bootNotif1);
        Assert.AreEqual(1, b1.Conversations.Count);

        HistorySyncProgressState? state = await backend.History.GetHistorySyncProgressStateAsync();
        Assert.IsNotNull(state);
        Assert.IsTrue(state.InitialCompleted);

        // 2) Duplicate InitialBootstrap is skipped without overwriting/persisting
        var bootProto2 = new HistorySync { SyncType = HistorySync.Types.HistorySyncType.InitialBootstrap, ChunkOrder = 0, Progress = 100 };
        bootProto2.Conversations.Add(new Conversation { Id = "15553330002@s.whatsapp.net", Name = "Duplicate" });
        var bootNotif2 = new Message.Types.HistorySyncNotification
        {
            SyncType = Message.Types.HistorySyncType.InitialBootstrap,
            ChunkOrder = 0,
            Progress = 100,
            InitialHistBootstrapInlinePayload = ByteString.CopyFrom(CompressZlib(bootProto2.ToByteArray()))
        };
        HistorySyncBatch b2 = await historySync.ProcessNotificationAsync(bootNotif2);
        Assert.AreEqual(0, b2.Conversations.Count);
        Assert.AreEqual(1, await backend.History.GetChatCountAsync());

        // 3) ON_DEMAND with != 1 conversations (0 or 2) is dropped per WAWebHandleHistorySyncChunk
        var badOnDemandProto = new HistorySync { SyncType = HistorySync.Types.HistorySyncType.OnDemand, Progress = 100 };
        badOnDemandProto.Conversations.Add(new Conversation { Id = "15553330003@s.whatsapp.net", Name = "A" });
        badOnDemandProto.Conversations.Add(new Conversation { Id = "15553330004@s.whatsapp.net", Name = "B" });
        var badOnDemandNotif = new Message.Types.HistorySyncNotification
        {
            SyncType = Message.Types.HistorySyncType.OnDemand,
            Progress = 100,
            InitialHistBootstrapInlinePayload = ByteString.CopyFrom(CompressZlib(badOnDemandProto.ToByteArray()))
        };
        HistorySyncBatch b3 = await historySync.ProcessNotificationAsync(badOnDemandNotif);
        Assert.AreEqual(0, b3.Conversations.Count);
        Assert.AreEqual(1, await backend.History.GetChatCountAsync());
    }
}
