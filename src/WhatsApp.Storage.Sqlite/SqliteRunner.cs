using Microsoft.Data.Sqlite;

namespace WhatsApp.Storage.Sqlite;

/// <summary>
/// Thread-safe WAL SQLite connection, migration gate, and BEGIN IMMEDIATE retry runner.
/// </summary>
internal sealed class SqliteRunner : IDisposable, IAsyncDisposable
{
    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;

    private readonly SqliteOptions _options;
    private readonly string _connectionString;
    private readonly bool _isMemoryDatabase;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private SqliteConnection? _memoryAnchorConnection;
    private volatile bool _initialized;
    private int _disposed;

    public SqliteRunner(SqliteOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.DatabasePath))
        {
            throw new ArgumentException("Database path cannot be empty.", nameof(options));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(options.BusyTimeoutMs);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxLockRetries);

        _options = options;
        _isMemoryDatabase = options.DatabasePath.Equals(":memory:", StringComparison.OrdinalIgnoreCase);

        if (!_isMemoryDatabase)
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(options.DatabasePath));
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }

        var builder = _isMemoryDatabase
            ? new SqliteConnectionStringBuilder
            {
                DataSource = $"whatsapp_mem_{Guid.NewGuid():N}",
                Mode = SqliteOpenMode.Memory,
                Cache = SqliteCacheMode.Shared,
                Pooling = false
            }
            : new SqliteConnectionStringBuilder
            {
                DataSource = options.DatabasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = true,
                Cache = SqliteCacheMode.Private
            };
        _connectionString = builder.ToString();
    }

    public async Task EnsureInitializedAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        if (_initialized)
        {
            return;
        }

        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_initialized)
            {
                return;
            }

            if (_isMemoryDatabase && _memoryAnchorConnection is null)
            {
                var anchor = await OpenConfiguredConnectionAsync(configureJournalMode: false, ct).ConfigureAwait(false);
                if (Volatile.Read(ref _disposed) != 0)
                {
                    await anchor.DisposeAsync().ConfigureAwait(false);
                    throw new ObjectDisposedException(nameof(SqliteRunner));
                }

                _memoryAnchorConnection = anchor;
            }

            await ExecuteWithRetryAsync(async token =>
            {
                await using var conn = await OpenConfiguredConnectionAsync(configureJournalMode: true, token).ConfigureAwait(false);
                await SqliteMigrations.ApplyPendingAsync(conn, token).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);

            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _initialized = true;
        }
        finally
        {
            try
            {
                _initGate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Dispose() may run concurrently and dispose _initGate.
            }
        }
    }

    public async Task<T> RunReadAsync<T>(Func<SqliteConnection, CancellationToken, Task<T>> action, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        return await ExecuteWithRetryAsync(async token =>
        {
            await using var conn = await OpenConfiguredConnectionAsync(configureJournalMode: false, token).ConfigureAwait(false);
            return await action(conn, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public Task RunWriteTransactionAsync(Func<SqliteConnection, CancellationToken, Task> action, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return RunWriteTransactionAsync<bool>(async (conn, token) =>
        {
            await action(conn, token).ConfigureAwait(false);
            return true;
        }, ct);
    }

    public async Task<T> RunWriteTransactionAsync<T>(Func<SqliteConnection, CancellationToken, Task<T>> action, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        return await ExecuteWithRetryAsync(async token =>
        {
            await using var conn = await OpenConfiguredConnectionAsync(configureJournalMode: false, token).ConfigureAwait(false);
            using (var beginCmd = conn.CreateCommand())
            {
                // Acquiring the reserved write lock up front eliminates deferred read->write deadlocks.
                beginCmd.CommandText = "BEGIN IMMEDIATE;";
                await beginCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            try
            {
                T result = await action(conn, token).ConfigureAwait(false);

                using var commitCmd = conn.CreateCommand();
                commitCmd.CommandText = "COMMIT;";
                await commitCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                return result;
            }
            catch
            {
                try
                {
                    using var rollbackCmd = conn.CreateCommand();
                    rollbackCmd.CommandText = "ROLLBACK;";
                    await rollbackCmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Preserve original exception when rollback also fails (e.g. closed connection).
                }
                throw;
            }
        }, ct).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenConfiguredConnectionAsync(bool configureJournalMode, CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);

            using var pragmaCmd = conn.CreateCommand();
            if (configureJournalMode && _options.EnableWal && !_isMemoryDatabase)
            {
                pragmaCmd.CommandText = $"""
                    PRAGMA busy_timeout = {_options.BusyTimeoutMs};
                    PRAGMA journal_mode = WAL;
                    PRAGMA synchronous = NORMAL;
                    PRAGMA foreign_keys = ON;
                    """;
            }
            else
            {
                pragmaCmd.CommandText = $"""
                    PRAGMA busy_timeout = {_options.BusyTimeoutMs};
                    PRAGMA foreign_keys = ON;
                    """;
            }
            await pragmaCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<T> ExecuteWithRetryAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        long maxAttempts = (long)_options.MaxLockRetries + 1;
        for (long attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                return await operation(ct).ConfigureAwait(false);
            }
            catch (SqliteException ex) when (IsRetriableLockError(ex) && attempt < maxAttempts - 1)
            {
                int delayMs = Math.Min(200, 5 * (1 << (int)Math.Min(attempt, 5)));
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException("Unreachable retry exhaustion.");
    }

    internal static bool IsRetriableLockError(SqliteException ex)
    {
        int primary = ex.SqliteErrorCode & 0xFF;
        int extendedPrimary = ex.SqliteExtendedErrorCode & 0xFF;
        return primary == SqliteBusy ||
               primary == SqliteLocked ||
               extendedPrimary == SqliteBusy ||
               extendedPrimary == SqliteLocked;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _memoryAnchorConnection, null)?.Dispose();
        if (!_isMemoryDatabase)
        {
            using var poolConn = new SqliteConnection(_connectionString);
            SqliteConnection.ClearPool(poolConn);
        }

        _initGate.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        bool entered = false;
        try
        {
            await _initGate.WaitAsync().ConfigureAwait(false);
            entered = true;
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            SqliteConnection? anchor = Interlocked.Exchange(ref _memoryAnchorConnection, null);
            if (anchor is not null)
            {
                await anchor.DisposeAsync().ConfigureAwait(false);
            }

            if (!_isMemoryDatabase)
            {
                using var poolConn = new SqliteConnection(_connectionString);
                SqliteConnection.ClearPool(poolConn);
            }
        }
        finally
        {
            if (entered)
            {
                try
                {
                    _initGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            _initGate.Dispose();
        }
    }
}
