using Npgsql;

namespace Accounts.Tests.TestSupport;

/// <summary>
/// A test that needs a real PostgreSQL server. Skipped unless <c>ACCOUNTS_TEST_POSTGRES</c> holds a connection
/// string for a user that may create databases, for example
/// <c>Host=localhost;Port=5432;Username=postgres;Password=postgres</c>.
/// </summary>
public sealed class PostgresFactAttribute : FactAttribute
{
    public const string EnvironmentVariable = "ACCOUNTS_TEST_POSTGRES";

    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(ServerConnectionString))
            Skip = $"Set {EnvironmentVariable} to a PostgreSQL connection string to run this test.";
    }

    public static string? ServerConnectionString => Environment.GetEnvironmentVariable(EnvironmentVariable);
}

/// <summary>
/// A uniquely named database on the <see cref="PostgresFactAttribute"/> server. Not created up front (the
/// migrator creates it); dropped on dispose.
/// </summary>
public sealed class TemporaryDatabase : IAsyncDisposable
{
    private readonly string _serverConnectionString;

    private TemporaryDatabase(string serverConnectionString)
    {
        _serverConnectionString = serverConnectionString;
        Name = $"accounts_test_{Guid.NewGuid():N}"[..30];
        ConnectionString = new NpgsqlConnectionStringBuilder(serverConnectionString) { Database = Name }.ConnectionString;
    }

    public string Name { get; }

    public string ConnectionString { get; }

    public static TemporaryDatabase Create() =>
        new(PostgresFactAttribute.ServerConnectionString
            ?? throw new InvalidOperationException($"{PostgresFactAttribute.EnvironmentVariable} is not set."));

    public async Task<long> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    /// <summary>
    /// Runs <paramref name="sql"/> about <c>@id</c>, which locks a row of <paramref name="table"/>, and commits it once
    /// <paramref name="request"/> waits for that row: so the request read what it did before, and goes on with what is there now.
    /// </summary>
    public async Task<T> WhileItWaitsAsync<T>(string table, string id, string sql, Func<Task<T>> request)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();

        var pending = request();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (await ScalarAsync($"""
            SELECT count(*) FROM pg_stat_activity
            WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%"{table}"%'
            """) == 0)
        {
            if (pending.IsCompleted)
                return await pending;
            await Task.Delay(25, timeout.Token);
        }
        await transaction.CommitAsync();
        return await pending;
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        var admin = new NpgsqlConnectionStringBuilder(_serverConnectionString) { Database = "postgres" };
        await using var connection = new NpgsqlConnection(admin.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{Name}\" WITH (FORCE)", connection);
        await command.ExecuteNonQueryAsync();
    }
}
