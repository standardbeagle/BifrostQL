using System.Data.Common;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using GraphQL;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Server.Connectors
{
    /// <summary>A connection row as the endpoints read it (no secret).</summary>
    internal sealed record ConnectionRow(object Id, string Provider, object? PersonId, string? Status, string? Error);

    /// <summary>
    /// A fault of the host's own setup. <see cref="Detail"/> names the table, column or setting for
    /// the log and never carries a secret; the message is the constant the caller may see.
    /// </summary>
    internal sealed class ConnectionFault(string detail) : BifrostExecutionError(ConnectionStore.WireMessage)
    {
        public string Detail { get; } = detail;
    }

    /// <summary>
    /// Reads and writes connection rows. Every non-secret read and every write goes through
    /// BifrostQL's own read and write paths as the caller (the tenant filter, auto-filter, audit and
    /// history apply), carrying the engine marker because the endpoint, not the table's grants,
    /// decides who may connect: the table needs no <c>create</c> action and its secret columns stay
    /// <c>visibility: hidden</c> to every API. Secrets are written as plaintext into that write path,
    /// where the <c>encrypt</c> transformer seals them under the column's <c>key-ref</c> (envelope
    /// encryption: a per-key-ref data key wrapped by the operator's root key), and are read back
    /// only to revoke at the provider.
    /// </summary>
    internal sealed class ConnectionStore
    {
        internal const string WireMessage = "The connection could not be saved.";

        private readonly IServiceProvider _services;
        private readonly IDbConnFactory _connFactory;
        private readonly ColumnDto _key;

        private readonly HashSet<string> _secrets;

        private ConnectionStore(IServiceProvider services, IDbModel model, IDbConnFactory connFactory, IDbTable table, string? endpoint,
            ConnectorSettings settings)
        {
            _services = services;
            _secrets = new HashSet<string>(
                ConnectorSettings.SecretColumns.Concat(settings.Providers.Values.SelectMany(p => p.Credentials)),
                StringComparer.OrdinalIgnoreCase);
            Model = model;
            _connFactory = connFactory;
            Table = table;
            Endpoint = endpoint;
            _key = table.KeyColumns.Single();
        }

        public IDbModel Model { get; }
        public IDbConnFactory ConnFactory => _connFactory;
        public IDbTable Table { get; }
        public string? Endpoint { get; }

        public static async Task<ConnectionStore> ResolveAsync(IServiceProvider services, ConnectorSettings settings)
        {
            var cache = services.GetRequiredService<PathCache<Inputs>>();
            var endpoint = settings.Endpoint?.ToLowerInvariant();
            if (endpoint is null)
            {
                if (cache.Count != 1)
                    throw Fault($"{cache.Count} GraphQL endpoints are registered; set Connectors:Endpoint to the one holding the connections table.");
                endpoint = cache.Paths[0];
            }
            if (!cache.HasPath(endpoint))
                throw Fault($"Connectors:Endpoint '{endpoint}' is not a registered GraphQL endpoint.");
            var inputs = await cache.GetValueAsync(endpoint);
            if (!inputs.TryGetValue("model", out var m) || m is not IDbModel model
                || !inputs.TryGetValue("connFactory", out var f) || f is not IDbConnFactory connFactory)
                throw Fault($"Endpoint '{endpoint}' has no model or connection.");

            var name = settings.ConnectionsTable;
            var dot = name.IndexOf('.');
            IDbTable? table = null;
            var found = dot > 0
                ? model.TryGetTableFromDbName(name[..dot], name[(dot + 1)..], out table)
                : model.TryGetTableFromDbName(name, out table);
            if (!found || table is null)
                throw Fault($"Connectors:ConnectionsTable '{name}' is not a table of endpoint '{endpoint}'.");
            foreach (var column in new[] { "provider", "person_id", "status", "error", "connected_at", "external_account_id", "external_account_name" })
            {
                if (!table.ColumnLookup.ContainsKey(column))
                    throw Fault($"Connectors:ConnectionsTable '{name}' has no '{column}' column.");
            }
            if (table.KeyColumns.Count() != 1)
                throw Fault($"Connectors:ConnectionsTable '{name}' needs a single-column primary key.");
            return new ConnectionStore(services, model, connFactory, table, endpoint, settings);
        }

        /// <summary>
        /// <paramref name="text"/> as a value of the key column's type (a uuid, an integer or text),
        /// or null when it cannot be one, so a lookup never compares a key with the wrong type.
        /// </summary>
        public object? ParseId(string? text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 200)
                return null;
            var type = _key.DataType;
            if (type.Contains("uuid", StringComparison.OrdinalIgnoreCase) || type.Contains("uniqueidentifier", StringComparison.OrdinalIgnoreCase))
                return Guid.TryParse(text, out var guid) ? guid : null;
            if (type.Contains("char", StringComparison.OrdinalIgnoreCase) || type.Contains("text", StringComparison.OrdinalIgnoreCase))
                return text;
            if (type.Contains("int", StringComparison.OrdinalIgnoreCase) || type.Contains("serial", StringComparison.OrdinalIgnoreCase))
                return long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : null;
            return text;
        }

        /// <summary>The caller's context with the engine marker: the endpoint has already decided.</summary>
        public static IDictionary<string, object?> AsEngine(IDictionary<string, object?> userContext)
            => new Dictionary<string, object?>(userContext, StringComparer.OrdinalIgnoreCase)
            {
                [PolicyIdentity.EngineContextKey] = PolicyIdentity.EngineMarker,
            };

        /// <summary>The caller's connection to <paramref name="provider"/> (account-scoped when <paramref name="personId"/> is null), in the caller's tenant.</summary>
        public async Task<ConnectionRow?> FindAsync(IDictionary<string, object?> userContext, string provider, object? personId, CancellationToken ct)
        {
            var filter = new TableFilter
            {
                FilterType = FilterType.And,
                And = new List<TableFilter>
                {
                    TableFilterFactory.Equals(Table, "provider", provider),
                    personId is null ? TableFilterFactory.IsNull(Table, "person_id") : TableFilterFactory.Equals(Table, "person_id", personId),
                },
            };
            return (await ReadAsync(userContext, filter, ct)).FirstOrDefault();
        }

        /// <summary>The connection <paramref name="id"/>, when it is in the caller's tenant.</summary>
        public async Task<ConnectionRow?> GetAsync(IDictionary<string, object?> userContext, object id, CancellationToken ct)
            => (await ReadAsync(userContext, TableFilterFactory.Equals(Table, _key.ColumnName, id), ct)).FirstOrDefault();

        private async Task<IReadOnlyList<ConnectionRow>> ReadAsync(IDictionary<string, object?> userContext, TableFilter filter, CancellationToken ct)
        {
            var reads = _services.GetRequiredService<IQueryIntentExecutor>();
            var query = new GqlObjectQuery
            {
                DbTable = Table,
                SchemaName = Table.TableSchema,
                TableName = Table.DbName,
                GraphQlName = Table.GraphQlName,
                Path = Table.GraphQlName,
                Filter = filter,
                Limit = 2,
            };
            foreach (var column in new[] { _key.ColumnName, "provider", "person_id", "status", "error" })
                query.ScalarColumns.Add(new GqlObjectColumn(Table.ColumnLookup[column].ColumnName));
            var result = await reads.ExecuteAsync(new QueryIntent
            {
                Query = query,
                UserContext = AsEngine(userContext),
                Endpoint = Endpoint,
            }, ct);
            // The read path may hand a key back as text; every later lookup binds it typed.
            return result.Rows.Select(r => new ConnectionRow(
                ParseId(Convert.ToString(Get(r, _key), System.Globalization.CultureInfo.InvariantCulture)) ?? Get(r, _key)!,
                Get(r, Table.ColumnLookup["provider"])?.ToString() ?? "",
                Get(r, Table.ColumnLookup["person_id"]),
                Get(r, Table.ColumnLookup["status"])?.ToString(),
                Get(r, Table.ColumnLookup["error"])?.ToString())).ToList();
        }

        private static object? Get(IReadOnlyDictionary<string, object?> row, ColumnDto column)
            => row.TryGetValue(column.GraphQlName, out var v) || row.TryGetValue(column.ColumnName, out v) ? v : null;

        /// <summary>Inserts a connection through the write path; returns its id.</summary>
        public async Task<object> InsertAsync(IDictionary<string, object?> userContext, Dictionary<string, object?> data, CancellationToken ct)
        {
            var result = await Writes().ExecuteAsync(new MutationIntent
            {
                Table = MutationIntent.TableNameOf(Table),
                Action = MutationIntentAction.Insert,
                Data = data,
                UserContext = AsEngine(userContext),
                Endpoint = Endpoint,
                HiddenColumnWrite = HiddenColumnWrite.Granted,
            }, ct);
            if (result.AffectedRows is 0)
                throw new BifrostExecutionError("The connection could not be saved for you.") { ErrorCode = BifrostExecutionError.AccessDeniedCode };
            if (result.Value is not null && ParseId(Convert.ToString(result.Value, System.Globalization.CultureInfo.InvariantCulture)) is { } inserted)
                return inserted;
            // An insert whose key the database generated and did not report: read it back.
            var row = await FindAsync(userContext, (string)data["provider"]!, data.GetValueOrDefault("person_id"), ct);
            return row?.Id ?? throw Fault("The inserted connection could not be read back.");
        }

        /// <summary>Updates connection <paramref name="id"/> through the write path, refusing secret columns that are not sealed.</summary>
        public async Task UpdateAsync(IDictionary<string, object?> userContext, object id, Dictionary<string, object?> data, CancellationToken ct)
        {
            foreach (var (column, value) in data)
            {
                if (value is not null && _secrets.Contains(column))
                    RequireSealed(column);
            }
            var result = await Writes().ExecuteAsync(new MutationIntent
            {
                Table = MutationIntent.TableNameOf(Table),
                Action = MutationIntentAction.Update,
                Data = data,
                PrimaryKey = new[] { id },
                UserContext = AsEngine(userContext),
                Endpoint = Endpoint,
                HiddenColumnWrite = HiddenColumnWrite.Granted,
            }, ct);
            if (result.AffectedRows is 0)
                throw new BifrostExecutionError("The connection could not be saved for you.") { ErrorCode = BifrostExecutionError.AccessDeniedCode };
        }

        /// <summary>The secret columns this table has: the fixed set and every provider's credentials.</summary>
        public IReadOnlyList<string> SecretColumnsPresent()
            => _secrets.Where(Table.ColumnLookup.ContainsKey).ToList();

        /// <summary>
        /// Refuses (a server fault) when a secret written to <paramref name="columns"/> could not be
        /// sealed: no encryption key, or a column <see cref="RequireSealed"/> refuses. Asked before a
        /// person is sent to a provider or a row is made, so the fault is found with no token issued.
        /// </summary>
        public void RequireCanSeal(IEnumerable<string> columns)
        {
            foreach (var column in columns)
                RequireSealed(column);
            if (_services.GetService<EnvelopeKeyManager>() is null)
                throw Fault("No encryption key is configured (Encryption:RootKey and Encryption:KeyDirectory); refusing to store a secret in plaintext.");
        }

        /// <summary>The columns the OAuth flow writes tokens to: <c>access_token</c>, and <c>refresh_token</c> when the table has it.</summary>
        public IReadOnlyList<string> TokenColumns()
            => Table.ColumnLookup.ContainsKey("refresh_token") ? new[] { "access_token", "refresh_token" } : new[] { "access_token" };

        /// <summary>
        /// Refuses (a server fault) a secret column that is not both <c>encrypt</c>ed and
        /// <c>visibility: hidden</c>: storing a secret in a column the API returns, or in plaintext,
        /// is the misconfiguration this feature exists to prevent.
        /// </summary>
        public void RequireSealed(string column)
        {
            if (!Table.ColumnLookup.TryGetValue(column, out var dto))
                throw Fault($"Connections table has no '{column}' column.");
            if (string.IsNullOrWhiteSpace(dto.GetMetadataValue(MetadataKeys.Crypto.Encrypt)))
                throw Fault($"Secret column '{Table.DbName}.{column}' is not encrypted (encrypt, key-ref); refusing to store a secret in plaintext.");
            if (!dto.CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden))
                throw Fault($"Secret column '{Table.DbName}.{column}' is not visibility: hidden; refusing to store a secret an API can return.");
        }

        /// <summary>
        /// Reads and decrypts <paramref name="column"/> of connection <paramref name="id"/>, as the
        /// system: called only after the endpoint authorized the caller for that row. Null when the
        /// column is empty or its value does not decrypt. A data key that is unavailable is refused:
        /// the value is good, and an operator can bring the key back.
        /// </summary>
        public async Task<string?> ReadSecretAsync(object id, string column, CancellationToken ct)
        {
            if (!Table.ColumnLookup.TryGetValue(column, out var dto))
                return null;
            var keyRef = dto.GetMetadataValue(MetadataKeys.Crypto.KeyRef);
            var keyManager = _services.GetService<EnvelopeKeyManager>();
            if (keyManager is null || string.IsNullOrWhiteSpace(keyRef))
                return null;
            var d = _connFactory.Dialect;
            await using var connection = await WriteConnection.OpenAsync(_connFactory, ct);
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {d.EscapeIdentifier(dto.ColumnName)} FROM {d.TableReference(Table.TableSchema, Table.DbName)} " +
                                  $"WHERE {d.EscapeIdentifier(_key.ColumnName)} = {d.ParameterPrefix}id";
            var parameter = command.CreateParameter();
            parameter.ParameterName = d.ParameterPrefix + "id";
            parameter.Value = id;
            command.Parameters.Add(parameter);
            if (await command.ExecuteScalarAsync(ct) is not string envelope || envelope.Length == 0)
                return null;
            try
            {
                var version = FieldCipher.PeekKeyVersion(envelope);
                var dek = version is null
                    ? await keyManager.GetDataKeyAsync(keyRef, ct)
                    : await keyManager.GetDataKeyAsync(keyRef, version.Value, ct);
                return FieldCipher.Decrypt(dek, envelope, CryptoAad.Build(Table.TableSchema, Table.DbName, dto.ColumnName));
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !DataKeyUnavailable.Is(ex))
            {
                return null;
            }
        }

        private IMutationIntentExecutor Writes() => _services.GetRequiredService<IMutationIntentExecutor>();

        internal static ConnectionFault Fault(string detail)
        {
            BifrostErrorSink.ServerFault(WireMessage, detail, nameof(ConnectionStore));
            return new ConnectionFault(detail);
        }
    }
}
