using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using WhatsApp.Protocol.Abstractions;
using WhatsApp.Protocol.AppState;
using WhatsApp.Protocol.HistorySync;

namespace WhatsApp.Storage.Sqlite.Tests;

[TestClass]
public sealed class SqliteAppSyncAndProtocolTests
{
    private static string CreateTempDbPath() =>
        Path.Combine(Path.GetTempPath(), $"wa_appsync_test_{Guid.NewGuid():N}.db");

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
    public async Task AppSync_PersistsKeysCollectionVersionLtHashAndMutationMacs()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            byte[] keyId = RandomNumberGenerator.GetBytes(8);
            byte[] keyData = RandomNumberGenerator.GetBytes(32);
            byte[] hash1 = Enumerable.Repeat((byte)0x11, 128).ToArray();
            byte[] idxA = Enumerable.Repeat((byte)0xA1, 32).ToArray();
            byte[] valA = Enumerable.Repeat((byte)0xA2, 32).ToArray();
            byte[] idxB = Enumerable.Repeat((byte)0xB1, 32).ToArray();
            byte[] valB = Enumerable.Repeat((byte)0xB2, 32).ToArray();

            await using (var first = new SqliteBackend(dbPath))
            {
                var (initVer, initHash) = await first.AppSync.GetCollectionStateAsync(AppStateCollections.Regular);
                Assert.AreEqual(0UL, initVer);
                CollectionAssert.AreEqual(new byte[128], initHash);

                await first.AppSync.SaveSyncKeyAsync(keyId, keyData);
                await first.AppSync.CommitPatchAsync(
                    AppStateCollections.Regular,
                    newVersion: 1,
                    hash1,
                    addedMacs: [(idxA, valA), (idxB, valB)],
                    removedIndexMacs: []);
            }

            byte[] hash2 = Enumerable.Repeat((byte)0x22, 128).ToArray();
            byte[] idxC = Enumerable.Repeat((byte)0xC1, 32).ToArray();
            byte[] valC = Enumerable.Repeat((byte)0xC2, 32).ToArray();

            await using var second = new SqliteBackend(dbPath);
            CollectionAssert.AreEqual(keyData, await second.AppSync.GetSyncKeyAsync(keyId));

            await second.AppSync.CommitPatchAsync(
                AppStateCollections.Regular,
                newVersion: 2,
                hash2,
                addedMacs: [(idxC, valC)],
                removedIndexMacs: [idxA]);

            var (ver, ltHash) = await second.AppSync.GetCollectionStateAsync(AppStateCollections.Regular);
            Assert.AreEqual(2UL, ver);
            CollectionAssert.AreEqual(hash2, ltHash);
            Assert.IsNull(await second.AppSync.GetMutationMacAsync(AppStateCollections.Regular, idxA));
            CollectionAssert.AreEqual(valB, await second.AppSync.GetMutationMacAsync(AppStateCollections.Regular, idxB));
            CollectionAssert.AreEqual(valC, await second.AppSync.GetMutationMacAsync(AppStateCollections.Regular, idxC));
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task AppSync_CommitPatchFailureRollsBackVersionAndBothMacChangesAtomically()
    {
        foreach (string triggerTarget in new[]
        {
            "UPDATE ON app_state_versions",
            "DELETE ON app_state_mutation_macs",
            "INSERT ON app_state_mutation_macs"
        })
        {
            string dbPath = CreateTempDbPath();
            try
            {
                byte[] beforeHash = Enumerable.Repeat((byte)0x01, 128).ToArray();
                byte[] afterHash = Enumerable.Repeat((byte)0x02, 128).ToArray();
                byte[] oldIdx = Enumerable.Repeat((byte)0x10, 32).ToArray();
                byte[] oldVal = Enumerable.Repeat((byte)0x11, 32).ToArray();
                byte[] newIdx = Enumerable.Repeat((byte)0x20, 32).ToArray();
                byte[] newVal = Enumerable.Repeat((byte)0x21, 32).ToArray();

                await using var dev1 = new SqliteBackend(dbPath, deviceId: 1);
                await using var dev2 = new SqliteBackend(dbPath, deviceId: 2);

                await dev1.AppSync.CommitPatchAsync(AppStateCollections.Regular, 1, beforeHash, [(oldIdx, oldVal)], []);
                await dev2.AppSync.CommitPatchAsync(AppStateCollections.Regular, 1, beforeHash, [(oldIdx, oldVal)], []);

                await dev1.Runner.RunWriteTransactionAsync(async (conn, ct) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"""
                        CREATE TRIGGER fail_commit BEFORE {triggerTarget}
                        BEGIN
                            SELECT RAISE(ABORT, 'synthetic commit failure');
                        END;
                        """;
                    await cmd.ExecuteNonQueryAsync(ct);
                });

                var ex = await Assert.ThrowsExceptionAsync<SqliteException>(async () =>
                {
                    await dev1.AppSync.CommitPatchAsync(
                        AppStateCollections.Regular,
                        newVersion: 2,
                        afterHash,
                        addedMacs: [(newIdx, newVal)],
                        removedIndexMacs: [oldIdx]);
                });
                StringAssert.Contains(ex.Message, "synthetic commit failure", triggerTarget);

                foreach (var store in new[] { dev1, dev2 })
                {
                    var (ver, ltHash) = await store.AppSync.GetCollectionStateAsync(AppStateCollections.Regular);
                    Assert.AreEqual(1UL, ver, triggerTarget);
                    CollectionAssert.AreEqual(beforeHash, ltHash, triggerTarget);
                    CollectionAssert.AreEqual(oldVal, await store.AppSync.GetMutationMacAsync(AppStateCollections.Regular, oldIdx), triggerTarget);
                    Assert.IsNull(await store.AppSync.GetMutationMacAsync(AppStateCollections.Regular, newIdx), triggerTarget);
                }
            }
            finally
            {
                CleanupDbFiles(dbPath);
            }
        }
    }

    [TestMethod]
    public async Task ProtocolStore_LidPn_DeviceList_And_TcTokens_PersistAndIsolateByDeviceId()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var dev1 = new SqliteBackend(dbPath, deviceId: 1);
            await using var dev2 = new SqliteBackend(dbPath, deviceId: 2);

            await dev1.Protocol.UpsertLidPnMappingsAsync(
            [
                new LidPnMappingRecord("15550100101@c.us", "100000000000101@lid"),
                new LidPnMappingRecord("15550100102@s.whatsapp.net", "100000000000102@lid")
            ]);
            await dev1.Protocol.UpsertLidPnMappingsAsync(
            [
                new LidPnMappingRecord("15550100109@s.whatsapp.net", "100000000000101@lid")
            ]);

            var mappings1 = await dev1.Protocol.LoadLidPnMappingsAsync();
            Assert.AreEqual(2, mappings1.Count);
            Assert.IsTrue(mappings1.Any(m => m.LidJid == "100000000000101@lid" && m.PnJid == "15550100109@s.whatsapp.net"));
            Assert.AreEqual(0, (await dev2.Protocol.LoadLidPnMappingsAsync()).Count);

            await dev1.Protocol.SaveDeviceListAsync("100000000000101@lid", [0u, 2u, 5u]);
            CollectionAssert.AreEqual(new uint[] { 0u, 2u, 5u }, (await dev1.Protocol.GetDeviceListAsync("100000000000101@lid")).ToArray());
            Assert.AreEqual(0, (await dev1.Protocol.GetDeviceListAsync("100000000000999@lid")).Count);
            Assert.AreEqual(0, (await dev2.Protocol.GetDeviceListAsync("100000000000101@lid")).Count);

            byte[] tcToken = [1, 2, 3, 4, 5, 6];
            await dev1.Protocol.StoreTcTokenAsync("100000000000101@lid", tcToken, timestamp: 1_700_000_000);
            CollectionAssert.AreEqual(tcToken, await dev1.Protocol.GetTcTokenAsync("100000000000101@lid"));
            Assert.IsNull(await dev2.Protocol.GetTcTokenAsync("100000000000101@lid"));
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task MsgSecrets_PutGetAndExpirySweep_RespectsCutoffAndNeverExpireRows()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var dev1 = new SqliteBackend(dbPath, deviceId: 1);
            await using var dev2 = new SqliteBackend(dbPath, deviceId: 2);

            byte[] sExpired = [10, 11];
            byte[] sActive = [20, 21];
            byte[] sNever = [30, 31];

            await dev1.MsgSecrets.PutMsgSecretsAsync(
            [
                ("MSG_EXPIRED", sExpired, 1_000L),
                ("MSG_ACTIVE", sActive, 2_500L),
                ("MSG_NEVER", sNever, null)
            ]);
            await dev2.MsgSecrets.PutMsgSecretsAsync([("MSG_EXPIRED", [99], 500L)]);

            var got = await dev1.MsgSecrets.GetMsgSecretAsync("MSG_ACTIVE");
            Assert.IsNotNull(got);
            CollectionAssert.AreEqual(sActive, got.Value.Secret);
            Assert.AreEqual(2_500L, got.Value.Timestamp);

            await dev1.MsgSecrets.DeleteExpiredMsgSecretsAsync(cutoffTimestamp: 1_500L);

            Assert.IsNull(await dev1.MsgSecrets.GetMsgSecretAsync("MSG_EXPIRED"));
            Assert.IsNotNull(await dev1.MsgSecrets.GetMsgSecretAsync("MSG_ACTIVE"));
            var gotNever = await dev1.MsgSecrets.GetMsgSecretAsync("MSG_NEVER");
            Assert.IsNotNull(gotNever);
            Assert.IsNull(gotNever.Value.Timestamp);

            // Device 2's row must remain intact
            Assert.IsNotNull(await dev2.MsgSecrets.GetMsgSecretAsync("MSG_EXPIRED"));
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task AppSync_GetLatestSyncKeyId_SelectsMaxEpochThenMinDeviceIdRegardlessOfInsertOrder()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            static byte[] MakeKeyId(ushort deviceId, uint epoch)
            {
                byte[] id = new byte[6];
                BinaryPrimitives.WriteUInt16BigEndian(id.AsSpan(0, 2), deviceId);
                BinaryPrimitives.WriteUInt32BigEndian(id.AsSpan(2, 4), epoch);
                return id;
            }

            byte[] keyEpoch5Dev2 = MakeKeyId(deviceId: 2, epoch: 5);
            byte[] keyEpoch5Dev1 = MakeKeyId(deviceId: 1, epoch: 5);
            byte[] keyEpoch2Dev0 = MakeKeyId(deviceId: 0, epoch: 2);
            byte[] keyData = RandomNumberGenerator.GetBytes(32);

            await using var store = new SqliteBackend(dbPath);
            Assert.IsNull(await store.AppSync.GetLatestSyncKeyIdAsync());

            // Insert highest epoch first, then tie-break deviceId, then older epoch last.
            await store.AppSync.SaveSyncKeyAsync(keyEpoch5Dev2, keyData);
            await store.AppSync.SaveSyncKeyAsync(keyEpoch5Dev1, keyData);
            await store.AppSync.SaveSyncKeyAsync(keyEpoch2Dev0, keyData);

            // Non-32-byte key_data must still be ignored.
            await store.AppSync.SaveSyncKeyAsync(MakeKeyId(deviceId: 0, epoch: 99), new byte[16]);

            CollectionAssert.AreEqual(keyEpoch5Dev1, await store.AppSync.GetLatestSyncKeyIdAsync());
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task AppSync_CollectionMetadata_And_CommitSnapshot_PreserveEachOther()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            byte[] snapHash = Enumerable.Repeat((byte)0x55, 128).ToArray();
            byte[] oldIdx = Enumerable.Repeat((byte)0x11, 32).ToArray();
            byte[] oldVal = Enumerable.Repeat((byte)0x12, 32).ToArray();
            byte[] snapIdx = Enumerable.Repeat((byte)0x21, 32).ToArray();
            byte[] snapVal = Enumerable.Repeat((byte)0x22, 32).ToArray();

            await using var store = new SqliteBackend(dbPath);
            Assert.IsNull(await store.AppSync.GetCollectionMetadataAsync(AppStateCollections.Regular));

            await store.AppSync.CommitPatchAsync(AppStateCollections.Regular, 1, new byte[128], [(oldIdx, oldVal)], []);
            await store.AppSync.SaveCollectionMetadataAsync(
                AppStateCollections.Regular,
                new AppSyncCollectionMetadata("blocked", 1_700_000_000_000L, true));

            await store.AppSync.CommitSnapshotAsync(AppStateCollections.Regular, 4, snapHash, [(snapIdx, snapVal)]);

            var (ver, ltHash) = await store.AppSync.GetCollectionStateAsync(AppStateCollections.Regular);
            Assert.AreEqual(4UL, ver);
            CollectionAssert.AreEqual(snapHash, ltHash);
            Assert.IsNull(await store.AppSync.GetMutationMacAsync(AppStateCollections.Regular, oldIdx));
            CollectionAssert.AreEqual(snapVal, await store.AppSync.GetMutationMacAsync(AppStateCollections.Regular, snapIdx));

            var meta = await store.AppSync.GetCollectionMetadataAsync(AppStateCollections.Regular);
            Assert.IsNotNull(meta);
            Assert.AreEqual("blocked", meta.State);
            Assert.AreEqual(1_700_000_000_000L, meta.FiniteFailureStartTimeMs);
            Assert.IsTrue(meta.IsMacMismatchFatal);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task ProtocolStore_TcTokenTimestampGuard_DeviceListMetadata_And_RetryStores()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var store = new SqliteBackend(dbPath, deviceId: 1);

            // TcToken: newer timestamp overwrites older; stale out-of-order timestamp does NOT overwrite newer.
            byte[] olderToken = [1, 1, 1];
            byte[] newerToken = [2, 2, 2];
            byte[] staleToken = [3, 3, 3];
            await store.Protocol.StoreTcTokenAsync("100000000000101@lid", olderToken, timestamp: 1_700_000_000);
            await store.Protocol.StoreTcTokenAsync("100000000000101@lid", newerToken, timestamp: 1_700_000_100);
            await store.Protocol.StoreTcTokenAsync("100000000000101@lid", staleToken, timestamp: 1_700_000_050);
            CollectionAssert.AreEqual(newerToken, await store.Protocol.GetTcTokenAsync("100000000000101@lid"));

            // DeviceListRecord: preserves ADV metadata when SaveDeviceListAsync updates only DeviceIds, and deletes cleanly.
            var fullRecord = new DeviceListRecord(
                DeviceIds: [0u, 1u],
                RawId: 0x8000_0001u,
                Timestamp: 1_700_000_200L,
                ValidIndexes: [0u, 1u],
                CurrentIndex: 1u,
                ExpectedTs: 1_700_000_300L,
                AdvAccountType: "hosted");
            await store.Protocol.SaveDeviceListRecordAsync("15550100101@s.whatsapp.net", fullRecord);
            await store.Protocol.SaveDeviceListAsync("15550100101@s.whatsapp.net", [0u, 1u, 2u]);

            var loadedRecord = await store.Protocol.GetDeviceListRecordAsync("15550100101@s.whatsapp.net");
            Assert.IsNotNull(loadedRecord);
            CollectionAssert.AreEqual(new uint[] { 0u, 1u, 2u }, loadedRecord.DeviceIds.ToArray());
            Assert.AreEqual(0x8000_0001u, loadedRecord.RawId);
            Assert.AreEqual(1_700_000_200L, loadedRecord.Timestamp);
            CollectionAssert.AreEqual(new uint[] { 0u, 1u }, loadedRecord.ValidIndexes!.ToArray());
            Assert.AreEqual(1u, loadedRecord.CurrentIndex);
            Assert.AreEqual(1_700_000_300L, loadedRecord.ExpectedTs);
            Assert.AreEqual("hosted", loadedRecord.AdvAccountType);

            await store.Protocol.DeleteDeviceListAsync("15550100101@s.whatsapp.net");
            Assert.IsNull(await store.Protocol.GetDeviceListRecordAsync("15550100101@s.whatsapp.net"));

            // Inbound retry counts: increment and clear.
            Assert.AreEqual(1, await store.Protocol.IncrementInboundRetryCountAsync("chat@g.us", "MSG_1"));
            Assert.AreEqual(2, await store.Protocol.IncrementInboundRetryCountAsync("chat@g.us", "MSG_1"));
            await store.Protocol.ClearInboundRetryCountAsync("chat@g.us", "MSG_1");
            Assert.AreEqual(1, await store.Protocol.IncrementInboundRetryCountAsync("chat@g.us", "MSG_1"));

            // Outbound retry cache: save, get, and prune expired.
            await store.Protocol.SaveOutboundRetryAsync(new OutboundRetryEntry(
                "OUT_OLD", "15550100101@s.whatsapp.net", "text", null, false, [10, 20], "pn", ["15550100101"], 1_000L));
            await store.Protocol.SaveOutboundRetryAsync(new OutboundRetryEntry(
                "OUT_NEW", "15550100101@s.whatsapp.net", "media", "image", true, [30, 40], "lid", ["100000000000101"], 2_000L));

            await store.Protocol.PruneExpiredOutboundRetriesAsync(cutoffUnixSeconds: 1_500L);
            Assert.IsNull(await store.Protocol.GetOutboundRetryAsync("OUT_OLD"));
            var outNew = await store.Protocol.GetOutboundRetryAsync("OUT_NEW");
            Assert.IsNotNull(outNew);
            Assert.AreEqual("media", outNew.StanzaType);
            Assert.AreEqual("image", outNew.MediaType);
            Assert.IsTrue(outNew.HideDecryptFail);
            CollectionAssert.AreEqual(new byte[] { 30, 40 }, outNew.UnpaddedProtobufBytes);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }
}
