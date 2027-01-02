// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Data;
using Dapper;
using InterfaceDB.Engine.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;

namespace InterfaceDB.Development.Benchmarks.Transactions.ProductionGate;

// Compare the indexed *columns*. A B-tree on text does not imply an
// accelerated substring or suffix operator. Actual query plans are separate.
internal static class ComparisonIndexColumns
{
    internal static readonly IReadOnlyList<string> Secondary = Array.AsReadOnly(
        new[] { "Age", "Role", "Name", "Content", "Revision" });

    internal static string Verify(IEnumerable<(string Name, bool Primary, string Column)> keys, bool secondary)
    {
        var rows = keys.ToArray();
        var columns = rows.Where(row => !row.Primary).Select(row => row.Column).ToHashSet(StringComparer.Ordinal);
        if (rows.Length != 1 + (secondary ? Secondary.Count : 0)
            || rows.Select(row => row.Name).Distinct(StringComparer.Ordinal).Count() != rows.Length
            || rows.Count(row => row.Primary) != 1 || !rows.Any(row => row.Primary && row.Column == "Id")
            || (secondary && !columns.SetEquals(Secondary)))
            throw new InvalidDataException("The comparison requires a primary Id and the requested single-column indexes.");
        return secondary ? "Verified primary Id and separate keys on " + string.Join(", ", Secondary) + "."
            : "Verified primary Id only.";
    }
}

internal sealed class SqliteGateStore : IProductionGateStore, IExistenceGateStore, IQueryPlanGateStore, IBatchInsertGateStore, IComparisonIndexProbe
{
    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly StorageDurabilityMode _durabilityMode;
    private readonly SqliteClientKind _clientKind;
    private readonly bool _createSecondaryIndexes;
    private readonly bool _indexedRangeAndPrefix;
    private readonly ConcurrentBag<SqliteConnection> _pool = [];
    private int _disposed;

    public SqliteGateStore(
        string databasePath,
        StorageDurabilityMode durabilityMode,
        SqliteClientKind clientKind,
        bool createSecondaryIndexes = true,
        bool indexedRangeAndPrefix = false)
    {
        _databasePath = databasePath;
        _durabilityMode = durabilityMode;
        _clientKind = clientKind;
        _createSecondaryIndexes = createSecondaryIndexes;
        _indexedRangeAndPrefix = indexedRangeAndPrefix;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
            DefaultTimeout = 30
        }.ToString();
    }

    public string EngineName => (_clientKind == SqliteClientKind.Dapper
        ? "SQLite Dapper"
        : "SQLite Microsoft.Data.Sqlite")
        + (_createSecondaryIndexes ? string.Empty : " (no secondary indexes)");
    public string CacheModeName => "PageCache";
    public string DurabilityModeName => _durabilityMode == StorageDurabilityMode.Durable ? "Full" : "Normal";

    public async ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_databasePath))!);
        var connection = await RentAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS Records(
                    Id TEXT NOT NULL PRIMARY KEY,
                    Name TEXT NOT NULL,
                    Age INTEGER NOT NULL,
                    Role TEXT NOT NULL,
                    Content TEXT NOT NULL,
                    Revision INTEGER NOT NULL
                );
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (_createSecondaryIndexes)
            {
                command.CommandText = _indexedRangeAndPrefix
                    ? string.Join("\n", ComparisonIndexColumns.Secondary.Select(static column =>
                        $"CREATE INDEX IF NOT EXISTS IX_Records_{column} ON Records({column});"))
                    : """
                      CREATE INDEX IF NOT EXISTS IX_Records_Role_Age ON Records(Role, Age);
                      CREATE INDEX IF NOT EXISTS IX_Records_Name ON Records(Name);
                      """;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            Return(connection);
        }
    }

    public async ValueTask SeedAsync(IReadOnlyList<GateRecord> records, CancellationToken cancellationToken = default)
    {
        var connection = await RentAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_clientKind == SqliteClientKind.Dapper)
            {
                foreach (var record in records)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var changed = await connection.ExecuteAsync(new CommandDefinition(
                        InsertSql,
                        record,
                        cancellationToken: cancellationToken)).ConfigureAwait(false);
                    if (changed != 1)
                    {
                        throw new InvalidOperationException(
                            $"SQLite Dapper inserted {changed} rows for '{record.Id}'; expected one.");
                    }
                }

                return;
            }

            await using var command = connection.CreateCommand();
            command.CommandText = InsertSql;
            var id = command.Parameters.Add("@Id", SqliteType.Text);
            var name = command.Parameters.Add("@Name", SqliteType.Text);
            var age = command.Parameters.Add("@Age", SqliteType.Integer);
            var role = command.Parameters.Add("@Role", SqliteType.Text);
            var content = command.Parameters.Add("@Content", SqliteType.Text);
            var revision = command.Parameters.Add("@Revision", SqliteType.Integer);
            await command.PrepareAsync(cancellationToken).ConfigureAwait(false);

            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                id.Value = record.Id;
                name.Value = record.Name;
                age.Value = record.Age;
                role.Value = record.Role;
                content.Value = record.Content;
                revision.Value = record.Revision;
                var changed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                if (changed != 1)
                {
                    throw new InvalidOperationException(
                        $"SQLite Microsoft.Data.Sqlite inserted {changed} rows for '{record.Id}'; expected one.");
                }
            }
        }
        finally
        {
            Return(connection);
        }
    }

    public async ValueTask<GateQueryResult> QueryAsync(
        GateQueryKind kind,
        string exactId,
        CancellationToken cancellationToken = default)
    {
        var connection = await RentAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var sql = QuerySql(kind);

            if (_clientKind == SqliteClientKind.Dapper)
            {
                var parameters = kind == GateQueryKind.Exact ? new { value = exactId } : null;
                var materialized = (await connection.QueryAsync<GateRecord>(new CommandDefinition(
                    sql,
                    parameters,
                    cancellationToken: cancellationToken)).ConfigureAwait(false)).AsList();
                return MaterializedResult(materialized);
            }

            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            if (kind == GateQueryKind.Exact)
            {
                command.Parameters.AddWithValue("@value", exactId);
            }

            return await MaterializeAsync(command, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Return(connection);
        }
    }

    public async ValueTask InsertAsync(GateRecord record, CancellationToken cancellationToken = default)
    {
        _ = await ExecuteWriteAsync(
            InsertSql,
            record,
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask InsertBatchAsync(GateRecord[] records, CancellationToken token = default)
    {
        var connection = await RentAsync(token).ConfigureAwait(false);
        try
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(token);
            if (_clientKind == SqliteClientKind.Dapper)
            {
                var changed = await connection.ExecuteAsync(new CommandDefinition(InsertSql, records, transaction, cancellationToken: token));
                if (changed != records.Length) throw new InvalidDataException("Incomplete Dapper batch.");
            }
            else
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = InsertSql;
                AddRecordParameters(command);
                await command.PrepareAsync(token);
                foreach (var row in records)
                {
                    BindRecord(command, row);
                    if (await command.ExecuteNonQueryAsync(token) != 1) throw new InvalidDataException("Incomplete SQLite batch.");
                }
            }
            await transaction.CommitAsync(token);
        }
        finally { Return(connection); }
    }

    public async ValueTask<bool> UpdateAsync(GateRecord record, CancellationToken cancellationToken = default)
    {
        var changed = await ExecuteWriteAsync(
            "UPDATE Records SET Age = @Age, Content = @Content, Revision = @Revision WHERE Id = @Id",
            record,
            cancellationToken).ConfigureAwait(false);
        return changed == 1;
    }

    public ValueTask<Func<ValueTask<bool>>> PrepareExistenceProbeAsync(string id) =>
        ValueTask.FromResult<Func<ValueTask<bool>>>(() => ExistsAsync(id));

    private async ValueTask<bool> ExistsAsync(string id)
    {
        var connection = await RentAsync(default).ConfigureAwait(false);
        try
        {
            if (_clientKind == SqliteClientKind.Dapper)
                return await connection.ExecuteScalarAsync<long>(
                    "SELECT EXISTS(SELECT 1 FROM Records WHERE Id = @id)", new { id }).ConfigureAwait(false) == 1;
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM Records WHERE Id = @id)";
            command.Parameters.AddWithValue("@id", id);
            return Convert.ToInt64(await command.ExecuteScalarAsync().ConfigureAwait(false)) == 1;
        }
        finally { Return(connection); }
    }

    private string QuerySql(GateQueryKind kind) => kind switch
    {
        GateQueryKind.Exact => SelectSql + " WHERE Id = @value",
        GateQueryKind.Range => SelectSql + " WHERE Age >= 75",
        GateQueryKind.Prefix => SelectSql + (_indexedRangeAndPrefix
            ? " WHERE Name GLOB 'customer-00000*'" : " WHERE Name LIKE 'customer-00000%'"),
        GateQueryKind.Suffix => SelectSql + " WHERE Name LIKE '%special-tail'",
        GateQueryKind.Contains => SelectSql + " WHERE instr(Content, 'rare-needle') > 0",
        GateQueryKind.BroadConjunction => SelectSql + " WHERE Role = 'student' AND Age >= 40",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    public async ValueTask<(bool SecondaryIndexes, string Evidence)> ProbeIndexesAsync()
    {
        var connection = await RentAsync(default).ConfigureAwait(false);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT i.name, i.origin = 'pk', c.name
                FROM pragma_index_list('Records') i
                JOIN pragma_index_info(i.name) c
                WHERE i.partial = 0
                """;
            await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
            var keys = new List<(string, bool, string)>();
            while (await reader.ReadAsync().ConfigureAwait(false))
                keys.Add((reader.GetString(0), reader.GetBoolean(1), reader.GetString(2)));
            return (_createSecondaryIndexes, ComparisonIndexColumns.Verify(keys, _createSecondaryIndexes));
        }
        finally { Return(connection); }
    }

    public async ValueTask<Dictionary<string, string[]>> ExplainQueriesAsync(string exactId)
    {
        var connection = await RentAsync(default).ConfigureAwait(false);
        try
        {
            var plans = new Dictionary<string, string[]>();
            foreach (var kind in Enum.GetValues<GateQueryKind>())
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "EXPLAIN QUERY PLAN " + QuerySql(kind);
                if (kind == GateQueryKind.Exact) command.Parameters.AddWithValue("@value", exactId);
                await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
                var lines = new List<string>();
                while (await reader.ReadAsync().ConfigureAwait(false)) lines.Add(reader.GetString(3));
                plans.Add(kind.ToString(), lines.ToArray());
            }
            return plans;
        }
        finally { Return(connection); }
    }

    public async ValueTask<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        var connection = await RentAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_clientKind == SqliteClientKind.Dapper)
            {
                return await connection.ExecuteAsync(new CommandDefinition(
                    "DELETE FROM Records WHERE Id = @id",
                    new { id },
                    cancellationToken: cancellationToken)).ConfigureAwait(false) == 1;
            }

            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM Records WHERE Id = @id";
            command.Parameters.AddWithValue("@id", id);
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        }
        finally
        {
            Return(connection);
        }
    }

    public async ValueTask<Dictionary<string, GateRecord>> SnapshotAsync(CancellationToken cancellationToken = default)
    {
        var connection = await RentAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_clientKind == SqliteClientKind.Dapper)
            {
                var records = (await connection.QueryAsync<GateRecord>(new CommandDefinition(
                    SelectSql,
                    cancellationToken: cancellationToken)).ConfigureAwait(false)).AsList();
                return records.ToDictionary(static record => record.Id, StringComparer.Ordinal);
            }

            await using var command = connection.CreateCommand();
            command.CommandText = SelectSql;
            var result = new Dictionary<string, GateRecord>(StringComparer.Ordinal);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var record = ReadRecord(reader);
                result.Add(record.Id, record);
            }

            return result;
        }
        finally
        {
            Return(connection);
        }
    }

    public async ValueTask ReopenAsync(CancellationToken cancellationToken = default)
    {
        DisposePool();
        var connection = await RentAsync(cancellationToken).ConfigureAwait(false);
        Return(connection);
    }

    public async ValueTask CheckpointWalAsync(
        bool truncate,
        CancellationToken cancellationToken = default)
    {
        var connection = await RentAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = truncate
                ? "PRAGMA wal_checkpoint(TRUNCATE);"
                : "PRAGMA wal_checkpoint(FULL);";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Return(connection);
        }
    }

    public async ValueTask VacuumAsync(CancellationToken cancellationToken = default)
    {
        DisposePool();
        var connection = await RentAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "VACUUM;";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Return(connection);
        }
    }

    public async ValueTask<bool> VerifyAtomicRollbackAsync(
        GateRecord first,
        GateRecord second,
        CancellationToken cancellationToken = default)
    {
        var connection = await RentAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using (var transaction = (SqliteTransaction)await connection
                             .BeginTransactionAsync(cancellationToken)
                             .ConfigureAwait(false))
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = InsertSql;
                AddRecordParameters(command);
                BindRecord(command, first);
                _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                BindRecord(command, second);
                _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var verify = connection.CreateCommand();
            verify.CommandText = "SELECT COUNT(*) FROM Records WHERE Id IN (@first, @second)";
            verify.Parameters.AddWithValue("@first", first.Id);
            verify.Parameters.AddWithValue("@second", second.Id);
            var count = Convert.ToInt32(
                await verify.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                System.Globalization.CultureInfo.InvariantCulture);
            return count == 0;
        }
        finally
        {
            Return(connection);
        }
    }

    public GateStorageStats GetStorageStats()
    {
        long bytes = 0;
        var files = 0;
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            var path = _databasePath + suffix;
            if (!File.Exists(path))
            {
                continue;
            }

            bytes += new FileInfo(path).Length;
            files++;
        }

        return new GateStorageStats(bytes, files);
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            DisposePool();
            SqliteConnection.ClearPool(new SqliteConnection(_connectionString));
        }

        return ValueTask.CompletedTask;
    }

    private const string InsertSql = """
        INSERT INTO Records(Id, Name, Age, Role, Content, Revision)
        VALUES(@Id, @Name, @Age, @Role, @Content, @Revision)
        """;
    private const string SelectSql = "SELECT Id, Name, Age, Role, Content, Revision FROM Records";

    private async ValueTask<int> ExecuteWriteAsync(
        string sql,
        GateRecord record,
        CancellationToken cancellationToken)
    {
        var connection = await RentAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_clientKind == SqliteClientKind.Dapper)
            {
                return await connection.ExecuteAsync(new CommandDefinition(
                    sql,
                    record,
                    cancellationToken: cancellationToken)).ConfigureAwait(false);
            }

            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("@Id", record.Id);
            command.Parameters.AddWithValue("@Name", record.Name);
            command.Parameters.AddWithValue("@Age", record.Age);
            command.Parameters.AddWithValue("@Role", record.Role);
            command.Parameters.AddWithValue("@Content", record.Content);
            command.Parameters.AddWithValue("@Revision", record.Revision);
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Return(connection);
        }
    }

    private static async ValueTask<GateQueryResult> MaterializeAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var materialized = new List<GateRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            materialized.Add(ReadRecord(reader));
        }

        long checksum = 0;
        foreach (var record in materialized)
        {
            checksum += record.MaterializedChecksum;
        }

        GC.KeepAlive(materialized);
        return new GateQueryResult(materialized.Count, checksum);
    }

    private static GateQueryResult MaterializedResult(List<GateRecord> materialized)
    {
        long checksum = 0;
        foreach (var record in materialized)
        {
            checksum += record.MaterializedChecksum;
        }

        GC.KeepAlive(materialized);
        return new GateQueryResult(materialized.Count, checksum);
    }

    private static GateRecord ReadRecord(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetInt32(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetInt64(5));

    private static void AddRecordParameters(SqliteCommand command)
    {
        _ = command.Parameters.Add("@Id", SqliteType.Text);
        _ = command.Parameters.Add("@Name", SqliteType.Text);
        _ = command.Parameters.Add("@Age", SqliteType.Integer);
        _ = command.Parameters.Add("@Role", SqliteType.Text);
        _ = command.Parameters.Add("@Content", SqliteType.Text);
        _ = command.Parameters.Add("@Revision", SqliteType.Integer);
    }

    private static void BindRecord(SqliteCommand command, GateRecord record)
    {
        command.Parameters["@Id"].Value = record.Id;
        command.Parameters["@Name"].Value = record.Name;
        command.Parameters["@Age"].Value = record.Age;
        command.Parameters["@Role"].Value = record.Role;
        command.Parameters["@Content"].Value = record.Content;
        command.Parameters["@Revision"].Value = record.Revision;
    }

    private async ValueTask<SqliteConnection> RentAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_pool.TryTake(out var pooled))
        {
            return pooled;
        }

        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = _durabilityMode == StorageDurabilityMode.Durable
            ? "PRAGMA busy_timeout=30000; PRAGMA synchronous=FULL;"
            : "PRAGMA busy_timeout=30000; PRAGMA synchronous=NORMAL;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private void Return(SqliteConnection connection)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            _pool.Add(connection);
        }
        else
        {
            connection.Dispose();
        }
    }

    private void DisposePool()
    {
        while (_pool.TryTake(out var connection))
        {
            connection.Dispose();
        }
    }
}

internal sealed class SqlServerGateStore : IProductionGateStore, IExistenceGateStore, IBatchInsertGateStore, IComparisonIndexProbe
{
    private readonly string _connectionString;
    private readonly string _tableName = "InterfaceDbProductionGate_" + Guid.NewGuid().ToString("N");
    private readonly bool _dropOnDispose;
    private readonly bool _indexAge;
    private readonly bool _useDapper;
    private readonly bool _createSecondaryIndexes;
    private readonly bool _bulkCopy;
    private int _initialized;

    public SqlServerGateStore(string connectionString, bool dropOnDispose, bool indexAge = false,
        bool useDapper = false, bool createSecondaryIndexes = true, bool bulkCopy = false)
    {
        _createSecondaryIndexes = createSecondaryIndexes;
        _bulkCopy = bulkCopy;
        _connectionString = connectionString;
        _dropOnDispose = dropOnDispose;
        _indexAge = indexAge;
        _useDapper = useDapper;
    }

    public string EngineName => _bulkCopy ? "SQL Server SqlBulkCopy" : _useDapper ? "SQL Server Dapper" : "SQL Server";
    public string CacheModeName => "BufferPool";
    public string DurabilityModeName => "Committed";
    private string QualifiedTable => $"[dbo].[{_tableName}]";

    public ValueTask<Func<ValueTask<bool>>> PrepareExistenceProbeAsync(string id) =>
        ValueTask.FromResult<Func<ValueTask<bool>>>(async () =>
        {
            await using var connection = await OpenAsync(default).ConfigureAwait(false);
            var sql = $"SELECT CASE WHEN EXISTS(SELECT 1 FROM {QualifiedTable} WHERE Id = @id) THEN 1 ELSE 0 END";
            if (_useDapper) return await connection.ExecuteScalarAsync<int>(sql, KeyParameters("id", id)) == 1;
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.Add("@id", SqlDbType.NVarChar, 64).Value = id;
            return Convert.ToInt32(await command.ExecuteScalarAsync().ConfigureAwait(false)) == 1;
        });

    public async ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE {QualifiedTable}(
                Id NVARCHAR(64) NOT NULL PRIMARY KEY,
                Name NVARCHAR(200) NOT NULL,
                Age INT NOT NULL,
                Role NVARCHAR(40) NOT NULL,
                Content NVARCHAR(1000) NOT NULL,
                Revision BIGINT NOT NULL
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _initialized, 1);
        if (_createSecondaryIndexes)
        {
            command.CommandText = _indexAge
                ? string.Join("\n", ComparisonIndexColumns.Secondary.Select(column =>
                    $"CREATE INDEX [IX_{_tableName}_{column}] ON {QualifiedTable}([{column}]);"))
                : $"CREATE INDEX [IX_{_tableName}_Role_Age] ON {QualifiedTable}(Role, Age);"
                    + $"\nCREATE INDEX [IX_{_tableName}_Name] ON {QualifiedTable}(Name);";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask<(bool SecondaryIndexes, string Evidence)> ProbeIndexesAsync()
    {
        await using var connection = await OpenAsync(default).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT i.name, i.is_primary_key, c.name
            FROM sys.indexes i
            JOIN sys.index_columns k ON k.object_id = i.object_id AND k.index_id = i.index_id
            JOIN sys.columns c ON c.object_id = k.object_id AND c.column_id = k.column_id
            WHERE i.object_id = OBJECT_ID(@table) AND i.index_id > 0 AND i.is_disabled = 0
              AND i.has_filter = 0 AND k.key_ordinal > 0
            """;
        command.Parameters.Add("@table", SqlDbType.NVarChar, 256).Value = QualifiedTable;
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        var keys = new List<(string, bool, string)>();
        while (await reader.ReadAsync().ConfigureAwait(false))
            keys.Add((reader.GetString(0), reader.GetBoolean(1), reader.GetString(2)));
        return (_createSecondaryIndexes, ComparisonIndexColumns.Verify(keys, _createSecondaryIndexes));
    }

    public async ValueTask SeedAsync(IReadOnlyList<GateRecord> records, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO {QualifiedTable}(Id, Name, Age, Role, Content, Revision)
            VALUES(@id, @name, @age, @role, @content, @revision)
            """;
        var id = command.Parameters.Add("@id", SqlDbType.NVarChar, 64);
        var name = command.Parameters.Add("@name", SqlDbType.NVarChar, 200);
        var age = command.Parameters.Add("@age", SqlDbType.Int);
        var role = command.Parameters.Add("@role", SqlDbType.NVarChar, 40);
        var content = command.Parameters.Add("@content", SqlDbType.NVarChar, 1000);
        var revision = command.Parameters.Add("@revision", SqlDbType.BigInt);
        await command.PrepareAsync(cancellationToken).ConfigureAwait(false);

        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            id.Value = record.Id;
            name.Value = record.Name;
            age.Value = record.Age;
            role.Value = record.Role;
            content.Value = record.Content;
            revision.Value = record.Revision;
            var changed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (changed != 1)
            {
                throw new InvalidOperationException(
                    $"SQL Server inserted {changed} rows for '{record.Id}'; expected one.");
            }
        }
    }

    public async ValueTask<GateQueryResult> QueryAsync(
        GateQueryKind kind,
        string exactId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var sql = kind switch
        {
            GateQueryKind.Exact => SelectSql + " WHERE Id = @value",
            GateQueryKind.Range => SelectSql + " WHERE Age >= 75",
            GateQueryKind.Prefix => SelectSql + " WHERE Name LIKE 'customer-00000%'",
            GateQueryKind.Suffix => SelectSql + " WHERE Name LIKE '%special-tail'",
            GateQueryKind.Contains => SelectSql + " WHERE CHARINDEX('rare-needle', Content) > 0",
            GateQueryKind.BroadConjunction => SelectSql + " WHERE Role = 'student' AND Age >= 40",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };
        if (_useDapper)
        {
            var parameters = kind == GateQueryKind.Exact ? KeyParameters("value", exactId) : null;
            var records = (await connection.QueryAsync<GateRecord>(new CommandDefinition(
                sql, parameters, cancellationToken: cancellationToken)).ConfigureAwait(false)).AsList();
            return Summarize(records);
        }
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        if (kind == GateQueryKind.Exact)
        {
            command.Parameters.Add("@value", SqlDbType.NVarChar, 64).Value = exactId;
        }

        var materialized = new List<GateRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            materialized.Add(ReadRecord(reader));
        }

        return Summarize(materialized);
    }

    private static GateQueryResult Summarize(List<GateRecord> materialized)
    {
        long checksum = 0;
        foreach (var record in materialized)
        {
            checksum += record.MaterializedChecksum;
        }

        GC.KeepAlive(materialized);
        return new GateQueryResult(materialized.Count, checksum);
    }

    public async ValueTask InsertAsync(GateRecord record, CancellationToken cancellationToken = default)
    {
        _ = await ExecuteWriteAsync(
            $"INSERT INTO {QualifiedTable}(Id, Name, Age, Role, Content, Revision) VALUES(@id, @name, @age, @role, @content, @revision)",
            record,
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask InsertBatchAsync(GateRecord[] records, CancellationToken token = default)
    {
        if (_bulkCopy)
        {
            await CopyBatchAsync(records, token).ConfigureAwait(false);
            return;
        }

        // One parameterized statement and one commit per group. Keep the same column
        // types as single inserts, with at most 256 * 6 parameters per command.
        await using var connection = await OpenAsync(token);
        await using var command = _useDapper ? null : connection.CreateCommand();
        var parameters = _useDapper ? new DynamicParameters() : null;
        var tuples = new string[records.Length];
        for (var i = 0; i < records.Length; i++)
        {
            var row = records[i];
            tuples[i] = $"(@id{i},@name{i},@age{i},@role{i},@content{i},@revision{i})";
            if (parameters is not null)
            {
                BindRecord(parameters, row, i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                continue;
            }
            command!.Parameters.Add($"@id{i}", SqlDbType.NVarChar, 64).Value = row.Id;
            command.Parameters.Add($"@name{i}", SqlDbType.NVarChar, 200).Value = row.Name;
            command.Parameters.Add($"@age{i}", SqlDbType.Int).Value = row.Age;
            command.Parameters.Add($"@role{i}", SqlDbType.NVarChar, 40).Value = row.Role;
            command.Parameters.Add($"@content{i}", SqlDbType.NVarChar, 1000).Value = row.Content;
            command.Parameters.Add($"@revision{i}", SqlDbType.BigInt).Value = row.Revision;
        }
        var sql = $"INSERT INTO {QualifiedTable}(Id,Name,Age,Role,Content,Revision) VALUES " + string.Join(',', tuples);
        if (command is not null) command.CommandText = sql;
        var written = command is null
            ? await connection.ExecuteAsync(new CommandDefinition(sql, parameters, cancellationToken: token))
            : await command.ExecuteNonQueryAsync(token);
        if (written != records.Length) throw new InvalidDataException("Incomplete SQL Server batch.");
    }

    public async ValueTask<bool> UpdateAsync(GateRecord record, CancellationToken cancellationToken = default) =>
        await ExecuteWriteAsync(
            $"UPDATE {QualifiedTable} SET Age = @age, Content = @content, Revision = @revision WHERE Id = @id",
            record,
            cancellationToken).ConfigureAwait(false) == 1;

    public async ValueTask<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var sql = $"DELETE FROM {QualifiedTable} WHERE Id = @id";
        if (_useDapper) return await connection.ExecuteAsync(new CommandDefinition(
            sql, KeyParameters("id", id), cancellationToken: cancellationToken)).ConfigureAwait(false) == 1;
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.Add("@id", SqlDbType.NVarChar, 64).Value = id;
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public async ValueTask<Dictionary<string, GateRecord>> SnapshotAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        if (_useDapper)
        {
            var records = await connection.QueryAsync<GateRecord>(new CommandDefinition(
                SelectSql, cancellationToken: cancellationToken)).ConfigureAwait(false);
            return records.ToDictionary(record => record.Id, StringComparer.Ordinal);
        }
        await using var command = connection.CreateCommand();
        command.CommandText = SelectSql;
        var result = new Dictionary<string, GateRecord>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var record = ReadRecord(reader);
            result.Add(record.Id, record);
        }

        return result;
    }

    public async ValueTask ReopenAsync(CancellationToken cancellationToken = default)
    {
        SqlConnection.ClearAllPools();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
    }

    public GateStorageStats GetStorageStats() => default;

    public async ValueTask DisposeAsync()
    {
        if (!_dropOnDispose || Interlocked.Exchange(ref _initialized, 0) == 0)
        {
            return;
        }

        try
        {
            await using var connection = await OpenAsync(CancellationToken.None).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"DROP TABLE IF EXISTS {QualifiedTable}";
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        finally
        {
            SqlConnection.ClearAllPools();
        }
    }

    // One transaction per measured group. Include building the client input and opening
    // the pooled connection in the timer, just as for the multi-row INSERT path.
    private async ValueTask CopyBatchAsync(GateRecord[] records, CancellationToken token)
    {
        await using var connection = await OpenAsync(token).ConfigureAwait(false);
        using var table = new DataTable { MinimumCapacity = records.Length };
        table.Columns.Add(nameof(GateRecord.Id), typeof(string));
        table.Columns.Add(nameof(GateRecord.Name), typeof(string));
        table.Columns.Add(nameof(GateRecord.Age), typeof(int));
        table.Columns.Add(nameof(GateRecord.Role), typeof(string));
        table.Columns.Add(nameof(GateRecord.Content), typeof(string));
        table.Columns.Add(nameof(GateRecord.Revision), typeof(long));
        foreach (var row in records)
            table.Rows.Add(row.Id, row.Name, row.Age, row.Role, row.Content, row.Revision);

        using var copy = new SqlBulkCopy(connection,
            SqlBulkCopyOptions.UseInternalTransaction | SqlBulkCopyOptions.CheckConstraints |
            SqlBulkCopyOptions.FireTriggers | SqlBulkCopyOptions.KeepNulls, null)
        {
            DestinationTableName = QualifiedTable, BatchSize = records.Length
        };
        foreach (DataColumn column in table.Columns)
            copy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
        await copy.WriteToServerAsync(table, token).ConfigureAwait(false);
        if (copy.RowsCopied != records.Length)
            throw new InvalidDataException("Incomplete SQL Server bulk copy.");
    }

    private string SelectSql => $"SELECT Id, Name, Age, Role, Content, Revision FROM {QualifiedTable}";

    private static DynamicParameters KeyParameters(string name, string key)
    {
        var parameters = new DynamicParameters();
        parameters.Add(name, key, DbType.String, size: 64);
        return parameters;
    }

    private static void BindRecord(DynamicParameters parameters, GateRecord record, string suffix = "")
    {
        parameters.Add("id" + suffix, record.Id, DbType.String, size: 64);
        parameters.Add("name" + suffix, record.Name, DbType.String, size: 200);
        parameters.Add("age" + suffix, record.Age, DbType.Int32);
        parameters.Add("role" + suffix, record.Role, DbType.String, size: 40);
        parameters.Add("content" + suffix, record.Content, DbType.String, size: 1000);
        parameters.Add("revision" + suffix, record.Revision, DbType.Int64);
    }

    private async ValueTask<int> ExecuteWriteAsync(string sql, GateRecord record, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        if (_useDapper)
        {
            var parameters = new DynamicParameters();
            BindRecord(parameters, record);
            return await connection.ExecuteAsync(new CommandDefinition(
                sql, parameters, cancellationToken: cancellationToken)).ConfigureAwait(false);
        }
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.Add("@id", SqlDbType.NVarChar, 64).Value = record.Id;
        command.Parameters.Add("@name", SqlDbType.NVarChar, 200).Value = record.Name;
        command.Parameters.Add("@age", SqlDbType.Int).Value = record.Age;
        command.Parameters.Add("@role", SqlDbType.NVarChar, 40).Value = record.Role;
        command.Parameters.Add("@content", SqlDbType.NVarChar, 1000).Value = record.Content;
        command.Parameters.Add("@revision", SqlDbType.BigInt).Value = record.Revision;
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static GateRecord ReadRecord(SqlDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetInt32(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetInt64(5));
}
