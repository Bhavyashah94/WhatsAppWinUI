using Microsoft.Data.Sqlite;

namespace WhatsApp.Storage.Sqlite.Tests;

[TestClass]
public sealed class SqliteRunnerAndMigrationTests
{
    private static string CreateTempDbPath() =>
        Path.Combine(Path.GetTempPath(), $"wa_sqlite_test_{Guid.NewGuid():N}.db");

    private static void CleanupDbFiles(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            string candidate = dbPath + suffix;
            if (File.Exists(candidate))
            {
                try { File.Delete(candidate); } catch { /* ignore transient Windows file lock */ }
            }
        }
    }

    [TestMethod]
    public async Task InitializeAsync_EnablesWalPragmasAndCreatesAllNormalizedTables()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var backend = new SqliteBackend(dbPath);
            await backend.InitializeAsync();

            var (journalMode, synchronous, foreignKeys, tables, indexes, migrationCount) =
                await backend.Runner.RunReadAsync(async (conn, ct) =>
                {
                    static async Task<string> ScalarTextAsync(SqliteConnection c, string sql, CancellationToken token)
                    {
                        using var cmd = c.CreateCommand();
                        cmd.CommandText = sql;
                        return Convert.ToString(await cmd.ExecuteScalarAsync(token)) ?? string.Empty;
                    }

                    string jm = await ScalarTextAsync(conn, "PRAGMA journal_mode;", ct);
                    string sync = await ScalarTextAsync(conn, "PRAGMA synchronous;", ct);
                    string fk = await ScalarTextAsync(conn, "PRAGMA foreign_keys;", ct);

                    var tbls = new HashSet<string>(StringComparer.Ordinal);
                    using (var tCmd = conn.CreateCommand())
                    {
                        tCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table';";
                        using var r = await tCmd.ExecuteReaderAsync(ct);
                        while (await r.ReadAsync(ct)) tbls.Add(r.GetString(0));
                    }

                    var idxs = new HashSet<string>(StringComparer.Ordinal);
                    using (var iCmd = conn.CreateCommand())
                    {
                        iCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index';";
                        using var r = await iCmd.ExecuteReaderAsync(ct);
                        while (await r.ReadAsync(ct)) idxs.Add(r.GetString(0));
                    }

                    using var mCmd = conn.CreateCommand();
                    mCmd.CommandText = "SELECT COUNT(*) FROM schema_migrations;";
                    long migCount = Convert.ToInt64(await mCmd.ExecuteScalarAsync(ct));

                    return (jm, sync, fk, tbls, idxs, migCount);
                });

            Assert.AreEqual("wal", journalMode.ToLowerInvariant());
            Assert.AreEqual("1", synchronous, "PRAGMA synchronous=NORMAL corresponds to 1");
            Assert.AreEqual("1", foreignKeys, "PRAGMA foreign_keys=ON corresponds to 1");
            Assert.AreEqual(24L, migrationCount);

            foreach (string expectedTable in new[]
            {
                "schema_migrations",
                "device",
                "signal_identities",
                "signal_sessions",
                "prekeys",
                "signed_prekeys",
                "sender_keys",
                "sender_key_devices",
                "app_state_keys",
                "app_state_versions",
                "app_state_mutation_macs",
                "lid_pn_mapping",
                "device_list_cache",
                "tc_tokens",
                "inbound_retry_counts",
                "outbound_retry_cache",
                "msg_secrets",
                "chats",
                "contacts",
                "groups",
                "messages",
                "messages_fts",
                "active_message_ranges",
                "labels",
                "label_chats",
                "pending_history_syncs",
                "history_sync_state"
            })
            {
                Assert.IsTrue(tables.Contains(expectedTable), $"Missing expected table: {expectedTable}");
            }

            foreach (string expectedIndex in new[]
            {
                "idx_lid_pn_phone",
                "idx_msg_secrets_expires",
                "idx_chats_recent",
                "idx_contacts_phone",
                "idx_messages_chat_ts",
                "idx_outbound_retry_created",
                "idx_pending_history_syncs_created",
                "idx_pending_history_syncs_ready"
            })
            {
                Assert.IsTrue(indexes.Contains(expectedIndex), $"Missing expected index: {expectedIndex}");
            }
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task InitializeAsync_IsIdempotentAcrossReopens()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using (var first = new SqliteBackend(dbPath))
            {
                await first.InitializeAsync();
                await first.InitializeAsync();
            }

            await using var second = new SqliteBackend(dbPath);
            await second.InitializeAsync();

            long migrationCount = await second.Runner.RunReadAsync(async (conn, ct) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM schema_migrations;";
                return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
            });

            Assert.AreEqual(24L, migrationCount);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task RunWriteTransactionAsync_RollsBackAtomicallyOnException()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var backend = new SqliteBackend(dbPath);

            await Assert.ThrowsExceptionAsync<InvalidOperationException>(async () =>
            {
                await backend.Runner.RunWriteTransactionAsync(async (conn, ct) =>
                {
                    using var insertCmd = conn.CreateCommand();
                    insertCmd.CommandText = """
                        INSERT INTO contacts (jid, device_id, name)
                        VALUES ('15550100101@s.whatsapp.net', 1, 'Alice Example');
                        """;
                    await insertCmd.ExecuteNonQueryAsync(ct);

                    throw new InvalidOperationException("Simulated failure mid-transaction");
                });
            });

            long count = await backend.Runner.RunReadAsync(async (conn, ct) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM contacts;";
                return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
            });

            Assert.AreEqual(0L, count, "Failed write transaction must roll back cleanly");
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task RunWriteTransactionAsync_HandlesConcurrentWritersWithoutBusyFailure()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            await using var backend = new SqliteBackend(dbPath);
            await backend.InitializeAsync();

            var tasks = Enumerable.Range(1, 24).Select(i =>
                backend.Runner.RunWriteTransactionAsync(async (conn, ct) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = """
                        INSERT INTO contacts (jid, device_id, name, phone_number)
                        VALUES ($jid, 1, $name, $phone);
                        """;
                    cmd.Parameters.AddWithValue("$jid", $"100000000000{i:D3}@lid");
                    cmd.Parameters.AddWithValue("$name", $"Contact {i}");
                    cmd.Parameters.AddWithValue("$phone", $"1555010{i:D4}@s.whatsapp.net");
                    await cmd.ExecuteNonQueryAsync(ct);
                }));

            await Task.WhenAll(tasks);

            long count = await backend.Runner.RunReadAsync(async (conn, ct) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM contacts;";
                return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
            });

            Assert.AreEqual(24L, count);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public void SqliteOptions_DefaultsAndForPath_MatchExpectedValues()
    {
        var defaults = new SqliteOptions { DatabasePath = "wa.db" };
        Assert.AreEqual("wa.db", defaults.DatabasePath);
        Assert.AreEqual(1, defaults.DeviceId);
        Assert.AreEqual(5_000, defaults.BusyTimeoutMs);
        Assert.AreEqual(8, defaults.MaxLockRetries);
        Assert.IsTrue(defaults.EnableWal);

        var viaFactory = SqliteOptions.ForPath("custom.db", deviceId: 3);
        Assert.AreEqual("custom.db", viaFactory.DatabasePath);
        Assert.AreEqual(3, viaFactory.DeviceId);
        Assert.AreEqual(5_000, viaFactory.BusyTimeoutMs);
        Assert.AreEqual(8, viaFactory.MaxLockRetries);
        Assert.IsTrue(viaFactory.EnableWal);
    }

    [TestMethod]
    public void SqliteRunner_RejectsInvalidOptions()
    {
        Assert.ThrowsException<ArgumentNullException>(() => new SqliteRunner(null!));
        Assert.ThrowsException<ArgumentException>(() => new SqliteRunner(new SqliteOptions { DatabasePath = "   " }));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => new SqliteRunner(new SqliteOptions { DatabasePath = ":memory:", BusyTimeoutMs = -1 }));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => new SqliteRunner(new SqliteOptions { DatabasePath = ":memory:", MaxLockRetries = -1 }));
    }

    [TestMethod]
    public async Task InitializeAsync_RespectsEnableWalFalseAndBusyTimeoutMs()
    {
        string dbPath = CreateTempDbPath();
        try
        {
            var options = new SqliteOptions
            {
                DatabasePath = dbPath,
                EnableWal = false,
                BusyTimeoutMs = 1_234
            };
            await using var backend = new SqliteBackend(options);
            await backend.InitializeAsync();

            var (journalMode, busyTimeout) = await backend.Runner.RunReadAsync(async (conn, ct) =>
            {
                using var jmCmd = conn.CreateCommand();
                jmCmd.CommandText = "PRAGMA journal_mode;";
                string jm = Convert.ToString(await jmCmd.ExecuteScalarAsync(ct)) ?? string.Empty;

                using var btCmd = conn.CreateCommand();
                btCmd.CommandText = "PRAGMA busy_timeout;";
                long bt = Convert.ToInt64(await btCmd.ExecuteScalarAsync(ct));

                return (jm, bt);
            });

            Assert.AreNotEqual("wal", journalMode.ToLowerInvariant());
            Assert.AreEqual(1_234L, busyTimeout);
        }
        finally
        {
            CleanupDbFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task MemoryDatabase_PersistsAcrossOperationsAndIsolatesBetweenBackends()
    {
        await using var backendA = new SqliteBackend(":memory:");
        await using var backendB = new SqliteBackend(":memory:");

        await backendA.Runner.RunWriteTransactionAsync(async (conn, ct) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO contacts (jid, device_id, name) VALUES ('15550001@s.whatsapp.net', 1, 'Alice');";
            await cmd.ExecuteNonQueryAsync(ct);
        });

        long countA = await backendA.Runner.RunReadAsync(async (conn, ct) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM contacts;";
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
        });

        long countB = await backendB.Runner.RunReadAsync(async (conn, ct) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM contacts;";
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
        });

        Assert.AreEqual(1L, countA);
        Assert.AreEqual(0L, countB);
    }

    [TestMethod]
    public async Task RunReadAsync_RespectsMaxLockRetriesOnBusyErrors()
    {
        await using var zeroRetryBackend = new SqliteBackend(new SqliteOptions
        {
            DatabasePath = ":memory:",
            MaxLockRetries = 0
        });
        int zeroRetryAttempts = 0;
        var ex = await Assert.ThrowsExceptionAsync<SqliteException>(() =>
            zeroRetryBackend.Runner.RunReadAsync<int>((_, _) =>
            {
                zeroRetryAttempts++;
                throw new SqliteException("database is busy", 5);
            }));
        Assert.AreEqual(5, ex.SqliteErrorCode);
        Assert.AreEqual(1, zeroRetryAttempts);

        await using var twoRetryBackend = new SqliteBackend(new SqliteOptions
        {
            DatabasePath = ":memory:",
            MaxLockRetries = 2
        });
        int attempts = 0;
        int result = await twoRetryBackend.Runner.RunReadAsync<int>((_, _) =>
        {
            attempts++;
            if (attempts < 3)
            {
                throw new SqliteException("database is locked", 6);
            }

            return Task.FromResult(42);
        });
        Assert.AreEqual(42, result);
        Assert.AreEqual(3, attempts);
    }

    [TestMethod]
    public async Task SqliteRunner_ThrowsObjectDisposedAfterDispose_AndDisposeIsIdempotent()
    {
        var backend = new SqliteBackend(":memory:");
        await backend.InitializeAsync();
        await backend.DisposeAsync();
        await backend.DisposeAsync();
        backend.Runner.Dispose();

        await Assert.ThrowsExceptionAsync<ObjectDisposedException>(() => backend.InitializeAsync());
        await Assert.ThrowsExceptionAsync<ObjectDisposedException>(() => backend.Runner.RunReadAsync((_, _) => Task.FromResult(1)));
        await Assert.ThrowsExceptionAsync<ObjectDisposedException>(() => backend.Runner.RunWriteTransactionAsync((_, _) => Task.CompletedTask));
        await Assert.ThrowsExceptionAsync<ObjectDisposedException>(() => backend.Runner.RunWriteTransactionAsync((_, _) => Task.FromResult(1)));
    }

    [TestMethod]
    public async Task SqliteRunner_ValidatesNullActionAndPreCancelledTokens()
    {
        await using var backend = new SqliteBackend(":memory:");
        await backend.InitializeAsync();

        await Assert.ThrowsExceptionAsync<ArgumentNullException>(() => backend.Runner.RunReadAsync<int>(null!));
        await Assert.ThrowsExceptionAsync<ArgumentNullException>(() => backend.Runner.RunWriteTransactionAsync((Func<SqliteConnection, CancellationToken, Task>)null!));
        await Assert.ThrowsExceptionAsync<ArgumentNullException>(() => backend.Runner.RunWriteTransactionAsync<int>(null!));

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => backend.InitializeAsync(cts.Token));
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => backend.Runner.RunReadAsync((_, _) => Task.FromResult(1), cts.Token));
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => backend.Runner.RunWriteTransactionAsync((_, _) => Task.CompletedTask, cts.Token));
    }

    [TestMethod]
    public void IsRetriableLockError_MatchesOnlyBusyAndLockedCodes()
    {
        Assert.IsTrue(SqliteRunner.IsRetriableLockError(new SqliteException("busy", 5)));
        Assert.IsTrue(SqliteRunner.IsRetriableLockError(new SqliteException("locked", 6)));
        Assert.IsTrue(SqliteRunner.IsRetriableLockError(new SqliteException("busy recovery", 5, 261)));
        Assert.IsTrue(SqliteRunner.IsRetriableLockError(new SqliteException("locked sharedcache", 6, 262)));

        Assert.IsFalse(SqliteRunner.IsRetriableLockError(new SqliteException("no such column: is_locked", 1)));
        Assert.IsFalse(SqliteRunner.IsRetriableLockError(new SqliteException("CHECK constraint failed: busy_flag", 19)));
    }
}
