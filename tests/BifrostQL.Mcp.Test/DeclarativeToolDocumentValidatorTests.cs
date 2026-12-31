using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Mcp.Test
{
    public sealed class DeclarativeToolDocumentValidatorTests
    {
        [Fact]
        public async Task Validate_AggregatesEveryReferenceError()
        {
            var document = await ToolDocumentAsync(
                rootTable: "dbo.missing",
                rootFields: ["missing_root"],
                byId: "missingParam",
                enumDefault: "invalid");

            var errors = DeclarativeToolDocumentValidator.Validate(document, Model());

            errors.Should().HaveCount(4);
            errors.Should().Contain(error => error.Contains("params.customerId is declared but never used"));
            errors.Should().Contain(error => error.Contains("params.detail.default") && error.Contains("invalid"));
            errors.Should().Contain(error => error.Contains("root.byId") && error.Contains("missingParam"));
            errors.Should().Contain(error => error.Contains("root.table") && error.Contains("dbo.missing"));
        }

        [Fact]
        public async Task Validate_RejectsUnknownIdParameterTableWithPrecisePath()
        {
            var document = await ToolDocumentAsync(idTable: "dbo.missing");

            var errors = DeclarativeToolDocumentValidator.Validate(document, Model());

            errors.Should().ContainSingle()
                .Which.Should().Contain("Tool 'get_customer_context' at params.customerId.table")
                .And.Contain("dbo.missing");
        }

        [Fact]
        public async Task Validate_ReportsRootRelationFilterAndAggregatePaths()
        {
            var model = Model();
            var badRelation = await ToolDocumentAsync(relation: "missing_relation");
            var badColumns = await ToolDocumentAsync(rootFields: ["missing_root"], filterColumn: "missing_filter", aggregateColumn: "missing_total");

            var errors = DeclarativeToolDocumentValidator.Validate(badRelation, model)
                .Concat(DeclarativeToolDocumentValidator.Validate(badColumns, model)).ToList();

            errors.Should().Contain(error => error.Contains("root.fields") && error.Contains("missing_root"));
            errors.Should().Contain(error => error.Contains("include[0].relation") && error.Contains("missing_relation"));
            errors.Should().Contain(error => error.Contains("include[0].filter") && error.Contains("missing_filter"));
            errors.Should().Contain(error => error.Contains("include[0].aggregate.sum") && error.Contains("missing_total"));
        }

        [Fact]
        public async Task StartupValidation_UsesExecutorCachedModelAndAcceptsValidDocument()
        {
            var model = Model();
            var executor = new RecordingExecutor(model);
            var validator = new DeclarativeToolDocumentValidator(
                new DeclarativeToolDocumentProvider(ToolDocumentLoader()), executor);

            await validator.StartAsync(CancellationToken.None);

            executor.GetModelCalls.Should().Be(1);
            executor.LastModel.Should().BeSameAs(model);
        }

        [Fact]
        public async Task Validate_AcceptsCompositePkRootAndCompositeFkInclude()
        {
            // A composite-PK root table with a composite-FK include is now a valid
            // v2 document — startup must not fail it (criterion 3).
            var errors = DeclarativeToolDocumentValidator.Validate(
                await CompositeDocumentAsync(relation: "inventory"), CompositeModel());

            errors.Should().BeEmpty();
        }

        [Fact]
        public async Task Validate_CompositeDocumentStillFailsOnUnknownRelation()
        {
            var errors = DeclarativeToolDocumentValidator.Validate(
                await CompositeDocumentAsync(relation: "missing_relation"), CompositeModel());

            errors.Should().ContainSingle()
                .Which.Should().Contain("include[0].relation").And.Contain("missing_relation");
        }

        private static async Task<DeclarativeToolDocument> CompositeDocumentAsync(string relation)
        {
            var json = $$"""
                {
                  "version": 1,
                  "tools": [{
                    "name": "get_location",
                    "description": "Return a tenant location with inventory.",
                    "params": { "locationKey": { "type": "id", "table": "dbo.tenant_locations" } },
                    "root": { "table": "dbo.tenant_locations", "byId": "locationKey", "fields": ["tenant_id", "location_id", "name"] },
                    "include": [{ "relation": "{{relation}}", "as": "inventory", "fields": ["id", "stock"] }]
                  }]
                }
                """;
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            return await new DeclarativeToolDocumentLoader(
                new StreamDeclarativeToolDocumentSource(_ => Task.FromResult<Stream>(stream), "composite validator test")).LoadAsync(CancellationToken.None);
        }

        private static IDbModel CompositeModel()
        {
            // Composite PK on tenant_locations (tenant_id + location_id).
            var locations = Table("tenant_locations", pk: ["tenant_id", "location_id"], "tenant_id", "location_id", "name");
            var inventory = Table("tenant_inventory", pk: ["id"], "id", "tenant_id", "location_id", "stock");
            var parentIds = new[] { locations.ColumnLookup["tenant_id"], locations.ColumnLookup["location_id"] };
            var childIds = new[] { inventory.ColumnLookup["tenant_id"], inventory.ColumnLookup["location_id"] };
            locations.MultiLinks["inventory"] = new TableLinkDto
            {
                Name = "inventory", ParentTable = locations, ChildTable = inventory,
                ParentId = parentIds[0], ParentIds = parentIds,
                ChildId = childIds[0], ChildIds = childIds,
            };
            return new DbModel
            {
                Tables = [locations, inventory],
                Metadata = new Dictionary<string, object?>(),
            };
        }

        private static Task<DeclarativeToolDocument> ToolDocumentAsync(
            string rootTable = "dbo.customers",
            string idTable = "dbo.customers",
            string[]? rootFields = null,
            string byId = "customerId",
            string enumDefault = "summary",
            string relation = "orders",
            string filterColumn = "status",
            string aggregateColumn = "total") =>
            ToolDocumentLoader(rootTable, idTable, rootFields, byId, enumDefault, relation, filterColumn, aggregateColumn)
                .LoadAsync(CancellationToken.None);

        private static DeclarativeToolDocumentLoader ToolDocumentLoader(
            string rootTable = "dbo.customers",
            string idTable = "dbo.customers",
            string[]? rootFields = null,
            string byId = "customerId",
            string enumDefault = "summary",
            string relation = "orders",
            string filterColumn = "status",
            string aggregateColumn = "total")
        {
            var json = $$"""
                {
                  "version": 1,
                  "tools": [{
                    "name": "get_customer_context",
                    "description": "Return customer context for validation.",
                    "params": {
                      "customerId": { "type": "id", "table": "{{idTable}}" },
                      "detail": { "type": "enum", "values": ["summary", "full"], "default": "{{enumDefault}}" }
                    },
                    "root": { "table": "{{rootTable}}", "byId": "{{byId}}", "fields": {{JsonSerializer.Serialize(rootFields ?? ["id", "name"])}} },
                    "include": [{
                      "relation": "{{relation}}", "as": "orders",
                      "filter": { "{{filterColumn}}": { "_eq": "open" } },
                      "fields": ["id"], "aggregate": { "sum": "{{aggregateColumn}}" }, "detailGate": "full"
                    }]
                  }]
                }
                """;
            return new DeclarativeToolDocumentLoader(new StreamDeclarativeToolDocumentSource(
                _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(json))), "validator test"));
        }

        private static IDbModel Model()
        {
            var customers = Table("customers", "id", "name");
            var orders = Table("orders", "id", "status", "total");
            customers.MultiLinks["orders"] = new TableLinkDto
            {
                Name = "orders", ParentTable = customers, ChildTable = orders,
                ParentId = customers.ColumnLookup["id"], ChildId = orders.ColumnLookup["id"],
            };
            return new DbModel
            {
                Tables = [customers, orders],
                Metadata = new Dictionary<string, object?>(),
            };
        }

        private static DbTable Table(string name, params string[] columnNames) =>
            Table(name, pk: null, columnNames);

        private static DbTable Table(string name, string[]? pk, params string[] columnNames)
        {
            var keySet = pk is null ? null : new HashSet<string>(pk, StringComparer.OrdinalIgnoreCase);
            var columns = columnNames.Select((column, index) => new ColumnDto
            {
                TableCatalog = "test", TableSchema = "dbo", TableName = name,
                ColumnName = column, GraphQlName = column, NormalizedName = column,
                ColumnRef = new ColumnRef("test", "dbo", name, column), DataType = column == "total" ? "int" : "text",
                OrdinalPosition = index + 1,
                IsPrimaryKey = keySet is null ? column == "id" : keySet.Contains(column),
            }).ToArray();
            return new DbTable
            {
                DbName = name, GraphQlName = name, NormalizedName = name,
                TableSchema = "dbo", TableType = "BASE TABLE",
                ColumnLookup = columns.ToDictionary(column => column.ColumnName, StringComparer.OrdinalIgnoreCase),
                GraphQlLookup = columns.ToDictionary(column => column.GraphQlName, StringComparer.OrdinalIgnoreCase),
            };
        }

        private sealed class RecordingExecutor(IDbModel model) : IQueryIntentExecutor
        {
            public int GetModelCalls { get; private set; }
            public IDbModel? LastModel { get; private set; }

            public Task<IDbModel> GetModelAsync(string? endpoint = null)
            {
                GetModelCalls++;
                LastModel = model;
                return Task.FromResult(model);
            }

            public Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();
        }
    }
}
