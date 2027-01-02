using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using MySqlConnector;

namespace BifrostQL.MySql;

/// <summary>
/// MySQL/MariaDB connection factory using MySqlConnector.
/// Provides the MySQL dialect, schema reader, and type mapper.
/// </summary>
public sealed class MySqlDbConnFactory : IDbConnFactory
{
    private readonly string _connectionString;
    private string? _readConnectionString;

    /// <summary>
    /// Creates a new MySQL/MariaDB connection factory.
    /// </summary>
    /// <param name="connectionString">MySQL connection string (e.g., "Server=localhost;Database=mydb;Uid=root;Pwd=xxx").</param>
    public MySqlDbConnFactory(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    /// <inheritdoc />
    public ISqlDialect Dialect => MySqlDialect.Instance;

    /// <inheritdoc />
    public ISchemaReader SchemaReader => new MySqlSchemaReader();

    /// <inheritdoc />
    public ITypeMapper TypeMapper => MySqlTypeMapper.Instance;

    /// <inheritdoc />
    public DbConnection GetConnection()
    {
        return new MySqlConnection(_readConnectionString ??= WithoutZeroDateTime(_connectionString));
    }

    /// <summary>
    /// The connection string without <c>AllowZeroDateTime</c>. With it the driver answers every date
    /// as a <see cref="MySqlDateTime"/>, which nothing above the driver knows. A zero date reads as
    /// null without it (<see cref="MySqlNoDate"/>).
    /// </summary>
    private static string WithoutZeroDateTime(string connectionString)
    {
        var builder = new MySqlConnectionStringBuilder(connectionString);
        if (!builder.AllowZeroDateTime)
            return connectionString;
        builder.AllowZeroDateTime = false;
        return builder.ConnectionString;
    }

    /// <inheritdoc />
    public void ClearPool(DbConnection connection)
    {
        if (connection is MySqlConnection pooled)
            MySqlConnection.ClearPool(pooled);
    }

    /// <inheritdoc />
    public Core.Resolvers.BulkBatch.IBulkBatchExecutor? BulkBatchExecutor => MySqlBulkBatchExecutor.Instance;

    /// <inheritdoc />
    public async Task<string[]> ListDatabasesAsync(CancellationToken cancellationToken = default)
    {
        var builder = new MySqlConnectionStringBuilder(_connectionString) { Database = "" };
        await using var conn = new MySqlConnection(builder.ConnectionString);
        await conn.OpenAsync(cancellationToken);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT schema_name FROM information_schema.schemata ORDER BY schema_name";

        var databases = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            databases.Add(reader.GetString(0));
        return databases.ToArray();
    }
}
