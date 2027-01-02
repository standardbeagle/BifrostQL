using BifrostQL.Core.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Pluralize.NET.Core;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;

namespace BifrostQL.Model
{
    public sealed class DbModelLoader
    {
        private readonly IDbConnFactory _connFactory;
        private readonly IMetadataLoader _metadataLoader;
        private readonly SignInTables _signInTables;
        private readonly EngineTables _engineTables;

        // Convenience constructor: resolves the connection factory from the connection
        // string via the provider registry. The matching dialect package must be
        // registered (see DbConnFactoryResolver.Register) — Core carries no built-in
        // provider fallback.
        public DbModelLoader(string connectionString, IMetadataLoader metadataLoader)
            : this(BifrostQL.Core.Model.DbConnFactoryResolver.Create(connectionString), metadataLoader)
        {
        }

        public DbModelLoader(IDbConnFactory connFactory, IMetadataLoader metadataLoader)
            : this(connFactory, metadataLoader, SignInTables.None, EngineTables.Of(metadataLoader))
        {
        }

        /// <summary>
        /// A loader whose every model applies <paramref name="signInTables"/> and
        /// <paramref name="engineTables"/>, whatever rules it is built with.
        /// </summary>
        internal DbModelLoader(
            IDbConnFactory connFactory, IMetadataLoader metadataLoader, SignInTables signInTables, EngineTables engineTables)
        {
            _engineTables = engineTables;
            _signInTables = signInTables;
            _connFactory = connFactory;
            _metadataLoader = metadataLoader;
        }

        public Task<IDbModel> LoadAsync()
        {
            return LoadAsync(null);
        }

        public async Task<IDbModel> LoadAsync(IDictionary<string, IDictionary<string, object?>>? additionalMetadata)
        {
            var model = BuildModel(await ReadAsync(), _metadataLoader, additionalMetadata);
            await VerifyCatalogAsync(model);
            return model;
        }

        /// <summary>
        /// The model-load checks that need the database catalog, run after <see cref="BuildModel"/>
        /// (which is synchronous): today, that the <c>user-context-function</c> takes the
        /// parameters its <c>user-context-function-args</c> configure. Throws
        /// <see cref="ModelConfigValidationException"/> on a mismatch.
        /// </summary>
        public Task VerifyCatalogAsync(IDbModel model, CancellationToken cancellationToken = default)
            => BifrostQL.Core.Auth.UserContextFunctionArity.VerifyAsync(model, _connFactory, cancellationToken);

        /// <summary>
        /// Loads the DISTINCT values of every <c>enum:</c>-marked lookup table once,
        /// over a single shared connection, so the (async) schema-loader body can
        /// pre-load them and hand the result to the (synchronous) per-profile cache.
        /// </summary>
        public Task<BifrostQL.Core.Schema.EnumValueLoader.LoadResult> LoadEnumValuesAsync(IDbModel model, CancellationToken cancellationToken = default)
            => BifrostQL.Core.Schema.EnumValueLoader.LoadAsync(model, _connFactory, cancellationToken);

        /// <summary>
        /// Reads the database schema once. The result can drive many
        /// <see cref="BuildModel"/> calls with different metadata loaders, so
        /// per-profile metadata can vary without re-reading the database.
        /// </summary>
        public async Task<SchemaData> ReadAsync(CancellationToken ct = default)
        {
            await using var conn = _connFactory.GetConnection();
            await conn.OpenAsync(ct);
            var read = await _connFactory.SchemaReader.ReadSchemaAsync(conn);
            if (_connFactory.SchemaReader is not ITableGrantReader grantReader)
                return read;
            try
            {
                return read with { TableGrants = await grantReader.ReadTableGrantsAsync(conn, read.Tables) };
            }
            catch (DbException ex) when (conn.State == ConnectionState.Open)
            {
                // The grants only shape what a client offers; the database still refuses a
                // write the login lacks. A probe the engine refuses (an old server, a catalog
                // the login cannot read) leaves them unknown rather than failing the load.
                // A connection that died under the probe (a KILL, a transport fault) is a
                // failed schema read, not a refusal: it propagates, so a reload keeps the old
                // model instead of publishing one read from a session the server ended.
                BifrostQL.Core.Resolvers.BifrostErrorSink.Logger?.LogWarning(ex,
                    "BifrostQL could not read the login's table grants; every table is offered as writable and the database decides.");
                return read;
            }
        }

        /// <summary>
        /// Attaches the login's table grants to their tables. A table the probe did not report
        /// keeps unknown (null) grants.
        /// </summary>
        private static void AttachGrants(IEnumerable<DbTable> tables, IReadOnlyList<DbTableGrant>? grants)
        {
            if (grants is null)
                return;
            var byTable = new Dictionary<(string Schema, string Table), TableWriteGrants>(TupleIgnoreCase.Instance);
            foreach (var grant in grants)
                byTable[(grant.TableSchema, grant.TableName)] = grant.Grants;
            foreach (var table in tables.Where(t => byTable.ContainsKey((t.TableSchema, t.DbName))))
                table.LoginGrants = byTable[(table.TableSchema, table.DbName)];
        }

        /// <summary>
        /// Builds a model from a previously-read schema using a caller-supplied
        /// metadata loader. This is the per-profile build step — metadata shapes
        /// the model (visibility hiding, polymorphic links, soft-delete markers)
        /// at build time, while the expensive DB read is shared via
        /// <see cref="ReadAsync"/>.
        /// </summary>
        public IDbModel BuildModel(
            SchemaData read,
            IMetadataLoader metadataLoader,
            IDictionary<string, IDictionary<string, object?>>? additionalMetadata = null)
        {
            // FromTables mutates its input tables in place (applies metadata,
            // populates link dictionaries). Clone the read's tables so every
            // build starts from the pristine schema and produces an independent
            // model — the contract that makes read-once/build-many safe.
            var tables = read.Tables.Cast<DbTable>().Select(CloneForBuild).ToList();
            AttachIndexes(tables, read.Indexes);
            AttachGrants(tables, read.TableGrants);

            var model = DbModel.FromTables(
                tables,
                metadataLoader,
                read.ForeignKeys,
                additionalMetadata,
                _signInTables,
                _engineTables);
            model.TypeMapper = _connFactory.TypeMapper;
            model.Dialect = _connFactory.Dialect;

            _signInTables.Validate(model);
            if (_signInTables.SchemaAdvisory(tables, additionalMetadata) is { } schemaAdvisory)
                BifrostQL.Core.Resolvers.BifrostErrorSink.Logger?.LogWarning("BifrostQL metadata: {Advisory}", schemaAdvisory);

            // Fail-fast: validate stringly-typed metadata configs now that the model is
            // fully built (ColumnLookup + applied metadata available). Aggregates every
            // structural problem into one descriptive exception instead of letting a typo
            // surface only as a runtime BifrostExecutionError on the first query.
            ModelConfigValidator.Validate(model);
            // Valid but easy to misread (a policy table with no policy-actions is hidden
            // from every non-admin caller; an auto-filter its trail cannot follow; a purge whose
            // cascades leave the model; a file column nothing stores): say why at load, on the error sink's logger.
            foreach (var advisory in ModelConfigValidator.PolicyAdvisories(model)
                .Concat(ModelConfigValidator.HistoryScopeAdvisories(model))
                .Concat(ModelConfigValidator.RetentionCascadeAdvisories(model))
                .Concat(ModelConfigValidator.FileStorageAdvisories(model))
                .Concat(ModelConfigValidator.OperationIdStoreAdvisories(model))
                .Concat(_engineTables.Advisories(model, additionalMetadata)))
                BifrostQL.Core.Resolvers.BifrostErrorSink.Logger?.LogWarning("BifrostQL metadata: {Advisory}", advisory);
            return model;
        }

        /// <summary>
        /// Attaches the schema read's indexes to their tables. Kept separate from
        /// the clone so index data lives once on the read and every per-profile
        /// build re-attaches the same immutable records.
        /// </summary>
        private static void AttachIndexes(IEnumerable<DbTable> tables, IReadOnlyList<DbIndex> indexes)
        {
            if (indexes.Count == 0)
                return;
            var byTable = indexes
                .GroupBy(i => (Schema: i.TableSchema, Table: i.TableName), TupleIgnoreCase.Instance)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<DbIndex>)g.ToList(), TupleIgnoreCase.Instance);
            foreach (var table in tables)
            {
                if (byTable.TryGetValue((table.TableSchema, table.DbName), out var tableIndexes))
                    table.Indexes = tableIndexes;
            }
        }

        private sealed class TupleIgnoreCase : IEqualityComparer<(string Schema, string Table)>
        {
            public static readonly TupleIgnoreCase Instance = new();
            public bool Equals((string Schema, string Table) x, (string Schema, string Table) y) =>
                string.Equals(x.Schema, y.Schema, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Table, y.Table, StringComparison.OrdinalIgnoreCase);
            public int GetHashCode((string Schema, string Table) obj) =>
                HashCode.Combine(
                    StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Schema),
                    StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Table));
        }

        /// <summary>
        /// Produces a copy of a read table with fresh per-build mutable state:
        /// a copied metadata dictionary, copied columns (each with its own
        /// metadata), and empty link dictionaries that <see cref="DbModel.FromTables(List{DbTable}, IMetadataLoader, IReadOnlyCollection{DbForeignKey}, IDictionary{string, IDictionary{string, object?}}?)"/>
        /// will repopulate. Immutable identity (names, schema, keys) is shared.
        /// </summary>
        private static DbTable CloneForBuild(DbTable source)
        {
            var columns = source.ColumnLookup.ToDictionary(
                kv => kv.Key,
                kv => kv.Value.CloneForBuild(),
                StringComparer.OrdinalIgnoreCase);

            return new DbTable
            {
                DbName = source.DbName,
                GraphQlName = source.GraphQlName,
                NormalizedName = source.NormalizedName,
                TableSchema = source.TableSchema,
                TableType = source.TableType,
                Metadata = MetadataDictionary.CopyOf(source.Metadata),
                ColumnLookup = columns,
                GraphQlLookup = columns.Values.ToDictionary(c => c.GraphQlName, c => c),
                ColumnPrefixGroups = source.ColumnPrefixGroups,
                Indexes = source.Indexes,
                LoginGrants = source.LoginGrants,
                FollowedOnUpdate = source.FollowedOnUpdate,
                SharesRowsWithRelatives = source.SharesRowsWithRelatives,
            };
        }
    }
}
