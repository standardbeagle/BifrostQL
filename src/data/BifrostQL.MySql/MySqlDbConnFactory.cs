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

    static MySqlDbConnFactory()
    {
        // A DECIMAL past decimal's 28-29 digits (MySQL allows 65) is read as its exact text.
        Core.Resolvers.DbCell.RegisterExactNumberReader(typeof(MySqlDataReader),
            (reader, ordinal) => ((MySqlDataReader)reader).GetMySqlDecimal(ordinal).ToString());
    }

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
        return new MySqlConnection(_connectionString);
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
