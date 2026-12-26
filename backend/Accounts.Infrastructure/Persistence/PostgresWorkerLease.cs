using System.Data;
using System.Security.Cryptography;
using System.Text;
using Accounts.Application.Abstractions;
using Jagveer.Platform.Runtime.Database;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Accounts.Infrastructure.Persistence;

/// <summary>
/// <see cref="IWorkerLease"/> as session-level PostgreSQL advisory locks, all on one connection per process.
/// <list type="bullet">
/// <item>The connection is outside Npgsql's pool (<c>Pooling=false</c>): closing it always ends the session and so
/// releases its locks. A pooled connection would go back to the pool still holding them, until it's reused.</item>
/// <item>It isn't counted in <c>Database:MaxPoolSize</c>, so locks never take the connections the work needs. It
/// opens with the first lease and stays open (claim sync takes a lease every couple of seconds); when it broke (a
/// restart, an idle timeout), the next lease opens a new one.</item>
/// <item>A lease is an efficiency guard, not a fence: if the connection drops, its locks go with it while the
/// holder keeps working, so another replica can start the same round. Workers must stay safe to overlap.</item>
/// </list>
/// </summary>
public sealed class PostgresWorkerLease : IWorkerLease, IAsyncDisposable
{
    private readonly Lazy<string> _connectionString;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Advisory locks are re-entrant within a session, so the process tracks its own holders.
    private readonly HashSet<long> _held = [];
    private NpgsqlConnection? _connection;

    public PostgresWorkerLease(IOptions<DatabaseOptions> database) => _connectionString = new Lazy<string>(() =>
        new NpgsqlConnectionStringBuilder(database.Value.ConnectionString) { Pooling = false }.ConnectionString);

    public async Task<IAsyncDisposable?> TryAcquireAsync(string name, CancellationToken cancellationToken)
    {
        var key = KeyFor(name);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_held.Contains(key))
                return null;
            bool acquired;
            try
            {
                acquired = await TryLockAsync(await OpenAsync(cancellationToken), key, cancellationToken);
            }
            catch (NpgsqlException) when (!cancellationToken.IsCancellationRequested)
            {
                // The connection broke while idle; its locks went with it. Once more on a new one.
                await CloseAsync();
                acquired = await TryLockAsync(await OpenAsync(cancellationToken), key, cancellationToken);
            }
            if (!acquired)
                return null;
            _held.Add(key);
            return new Lease(this, key);
        }
        finally
        {
            _gate.Release();
        }
    }

    public static long KeyFor(string name) =>
        BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes("accounts:" + name)), 0);

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            _held.Clear();
            await CloseAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ReleaseAsync(long key)
    {
        await _gate.WaitAsync();
        try
        {
            if (!_held.Remove(key) || _connection is not { State: ConnectionState.Open } connection)
                return;
            try
            {
                await ExecuteAsync(connection, "SELECT pg_advisory_unlock(@key)", key, CancellationToken.None);
            }
            catch
            {
                // Closing ends the session (it's outside the pool), which releases every lock it held.
                await CloseAsync();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        if (_connection is { State: ConnectionState.Open } open)
            return open;
        await CloseAsync();
        var connection = new NpgsqlConnection(_connectionString.Value);
        try
        {
            await connection.OpenAsync(cancellationToken);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
        return _connection = connection;
    }

    private async Task CloseAsync()
    {
        if (_connection is null)
            return;
        await _connection.DisposeAsync();
        _connection = null;
    }

    private static async Task<bool> TryLockAsync(NpgsqlConnection connection, long key, CancellationToken cancellationToken) =>
        await ExecuteAsync(connection, "SELECT pg_try_advisory_lock(@key)", key, cancellationToken) is true;

    private static async Task<object?> ExecuteAsync(NpgsqlConnection connection, string sql, long key, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("key", key);
        return await command.ExecuteScalarAsync(cancellationToken);
    }

    private sealed class Lease(PostgresWorkerLease owner, long key) : IAsyncDisposable
    {
        private int _released;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                await owner.ReleaseAsync(key);
        }
    }
}

/// <summary>An in-process lease, for single-process setups and tests that don't use PostgreSQL.</summary>
public sealed class InProcessWorkerLease : IWorkerLease
{
    private static readonly Dictionary<string, SemaphoreSlim> Locks = new();

    public async Task<IAsyncDisposable?> TryAcquireAsync(string name, CancellationToken cancellationToken)
    {
        SemaphoreSlim semaphore;
        lock (Locks)
        {
            if (!Locks.TryGetValue(name, out semaphore!))
                Locks[name] = semaphore = new SemaphoreSlim(1, 1);
        }
        return await semaphore.WaitAsync(0, cancellationToken) ? new Release(semaphore) : null;
    }

    private sealed class Release(SemaphoreSlim semaphore) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            semaphore.Release();
            return ValueTask.CompletedTask;
        }
    }
}
