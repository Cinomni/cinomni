using Npgsql;

namespace Cinomni.Perf;

/// <summary>A counter snapshot of the database under test, from the server's own statistics.</summary>
internal readonly record struct DbCounters(long Transactions, long TuplesReturned, long TuplesFetched, long TuplesWritten, long BlocksHit, long BlocksRead, DateTimeOffset At)
{
    public static DbCounters operator +(DbCounters a, DbCounters b) => new(
        a.Transactions + b.Transactions,
        a.TuplesReturned + b.TuplesReturned,
        a.TuplesFetched + b.TuplesFetched,
        a.TuplesWritten + b.TuplesWritten,
        a.BlocksHit + b.BlocksHit,
        a.BlocksRead + b.BlocksRead,
        a.At > b.At ? a.At : b.At);

    public static DbCounters operator -(DbCounters later, DbCounters earlier) => new(
        later.Transactions - earlier.Transactions,
        later.TuplesReturned - earlier.TuplesReturned,
        later.TuplesFetched - earlier.TuplesFetched,
        later.TuplesWritten - earlier.TuplesWritten,
        later.BlocksHit - earlier.BlocksHit,
        later.BlocksRead - earlier.BlocksRead,
        later.At);
}

/// <summary>Reads about the database the Host under test uses, taken over a connection of its own so they are not part of the Host's pool.</summary>
internal sealed class Db(string database)
{
    private readonly string _connection = Defaults.ConnectionString(database) + ";Pooling=false";

    public string Database { get; } = database;

    public static async Task CloneAsync(string template, string target)
    {
        await using var admin = new NpgsqlConnection(Defaults.ConnectionString("postgres") + ";Pooling=false");
        await admin.OpenAsync();
        await using (var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{target}\" WITH (FORCE)", admin))
        {
            await drop.ExecuteNonQueryAsync();
        }

        await using var create = new NpgsqlCommand($"CREATE DATABASE \"{target}\" TEMPLATE \"{template}\"", admin);
        create.CommandTimeout = 300;
        await create.ExecuteNonQueryAsync();
    }

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(_connection);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? default! : (T)Convert.ChangeType(value, typeof(T));
    }

    public async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_connection);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    public async Task<DbCounters> CountersAsync()
    {
        await using var connection = new NpgsqlConnection(_connection);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT xact_commit + xact_rollback, tup_returned, tup_fetched, tup_inserted + tup_updated + tup_deleted, blks_hit, blks_read "
            + "FROM pg_stat_database WHERE datname = current_database()",
            connection);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return new DbCounters(
            reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5),
            DateTimeOffset.UtcNow);
    }

    /// <summary>The server flushes its counters about once a second; asking sooner reads a number that is still on its way.</summary>
    public async Task<DbCounters> SettledCountersAsync()
    {
        await Task.Delay(1600);
        return await CountersAsync();
    }

    public Task<int> ConnectionsAsync() => ScalarAsync<int>(
        "SELECT count(*)::int FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()");

    public Task<long> OutboxTotalAsync() => ScalarAsync<long>("SELECT count(*) FROM operations.outbox");

    public Task<long> OutboxUnpublishedAsync() => ScalarAsync<long>(
        "SELECT count(*) FROM operations.outbox WHERE published = false AND dead_lettered_at IS NULL");

    public Task<long> OutboxDeadAsync() => ScalarAsync<long>("SELECT count(*) FROM operations.outbox WHERE dead_lettered_at IS NOT NULL");

    public Task<long> CommandsInAsync(params string[] states) => ScalarAsync<long>(
        $"SELECT count(*) FROM operations.command WHERE state IN ({string.Join(",", states.Select(s => $"'{s}'"))})");

    public Task<long> OpenSessionsAsync() => ScalarAsync<long>(
        "SELECT count(*) FROM playback.playback_sessions WHERE state NOT IN ('Completed', 'Failed')");
}
