using System.Text.Json;
using BifrostQL.Core.AppMetadata;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using Microsoft.Data.SqlClient;

namespace BifrostQL.SqlServer
{
    /// <summary>
    /// Loads the app-metadata overlay from a SQL Server table (default
    /// <c>_bifrost_app_metadata</c>). Expected schema: <c>table_name</c>
    /// (nvarchar) holding the qualified table name, <c>metadata</c> (nvarchar)
    /// holding the <see cref="EntityMetadata"/> for that entity serialized with
    /// the stable camelCase contract. A missing table yields an empty overlay.
    /// A row with no name, no metadata or metadata that is not valid JSON for an
    /// entry is skipped, the last with a warning in the log.
    /// </summary>
    public sealed class DatabaseAppMetadataSource : IAppMetadataSource
    {
        private readonly string _connectionString;
        private readonly string _tableName;

        public int Priority { get; }

        public DatabaseAppMetadataSource(
            string connectionString,
            string tableName = BifrostSystemTables.AppMetadataPrefix,
            int priority = 100)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
            ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
            BifrostSystemTables.RequirePrefix(tableName, BifrostSystemTables.AppMetadataPrefix, nameof(tableName));
            _connectionString = connectionString;
            _tableName = tableName.Replace("]", "]]");
            Priority = priority;
        }

        public async Task<IDictionary<string, EntityMetadata>> LoadEntityMetadataAsync()
        {
            var result = new Dictionary<string, EntityMetadata>(StringComparer.OrdinalIgnoreCase);

            if (!await TableExistsAsync())
                return result;

            await using var conn = new SqlConnection(_connectionString);
            await conn.OpenAsync();

            var sql = $"SELECT [table_name], [metadata] FROM [{_tableName}]";
            var cmd = new SqlCommand(sql, conn);
            await using var reader = await cmd.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                if (reader.IsDBNull(0) || reader.IsDBNull(1))
                    continue;

                var tableName = reader.GetString(0);
                var entityJson = reader.GetString(1);
                if (string.IsNullOrWhiteSpace(entityJson))
                    continue;

                try
                {
                    result[tableName] = AppMetadataJson.DeserializeEntity(entityJson);
                }
                catch (JsonException ex)
                {
                    BifrostErrorSink.Handled(nameof(DatabaseAppMetadataSource),
                        $"Skipped the row for '{tableName}' in [{_tableName}]: its metadata is not a valid overlay entry", ex);
                }
            }

            return result;
        }

        private async Task<bool> TableExistsAsync()
        {
            await using var conn = new SqlConnection(_connectionString);
            await conn.OpenAsync();

            var sql = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = @tableName";
            var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@tableName", _tableName);
            var count = (int)(await cmd.ExecuteScalarAsync())!;
            return count > 0;
        }
    }
}
