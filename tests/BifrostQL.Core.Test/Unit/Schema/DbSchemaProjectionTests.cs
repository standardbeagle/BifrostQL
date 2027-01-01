using System;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Xunit;

namespace BifrostQL.Core.Test.Unit.Schema;

/// <summary>
/// S8: the <c>_dbSchema</c> meta-resolver answers PER CALLER. The model is projected
/// through <see cref="SchemaReadVisibility"/> (a denied table is absent), each table
/// carries <c>allowedActions</c> resolved via <see cref="PolicyEvaluator.CanAct"/>, each
/// column carries <c>readable</c>/<c>writable</c>, and the raw metadata bag (which leaks
/// <c>policy-*</c> rules) is served to admin callers only. <c>_grants</c> returns the
/// caller's own grant set; <c>_policyGrants</c> returns the catalogue of grant names the
/// model's policy metadata references.
/// </summary>
public sealed class DbSchemaProjectionTests
{
    /// <summary>
    /// members: read/create unconditional, update/delete behind the `manager` grant;
    /// cost_rate is read-gated behind `rates.view_cost` (masked by default — still
    /// listed, readable: false). ledger: read behind the `boss` grant, so a member
    /// cannot see the table at all while an admin bypasses the grant.
    /// </summary>
    private static IDbModel Model() => Fixture().Build();

    private static IDbModel ModelWithExtraGrants(string extraGrants) => Fixture()
        .WithModelMetadata(MetadataKeys.Policy.ExtraGrants, extraGrants)
        .Build();

    private static DbModelTestFixture Fixture() => DbModelTestFixture.Create()
        .WithModelMetadata(MetadataKeys.Policy.AdminRole, "admin")
        .WithTable("members", t => t
            .WithSchema("dbo")
            .WithPrimaryKey("id")
            .WithColumn("name")
            .WithColumn("cost_rate", "decimal", graphQlName: "costRate")
            .WithColumnMetadata("name", MetadataKeys.Ui.DisplayFormat, "text")
            .WithColumnMetadata("cost_rate", MetadataKeys.Policy.ReadRequires, "rates.view_cost")
            .WithMetadata(MetadataKeys.Policy.Actions, "read, create, update[manager], delete[manager]"))
        .WithTable("ledger", t => t
            .WithSchema("dbo")
            .WithPrimaryKey("id")
            .WithColumn("amount", "decimal")
            .WithMetadata(MetadataKeys.Policy.Actions, "read[boss], update[boss]"));

    private static IDictionary<string, object?> Ctx(
        string userId, string[] roles, string[]? permissions = null) =>
        new Dictionary<string, object?>
        {
            [MetadataKeys.Auth.DefaultUserIdContextKey] = userId,
            [MetadataKeys.Auth.DefaultRolesContextKey] = roles,
            [MetadataKeys.Auth.DefaultPermissionsContextKey] = permissions ?? Array.Empty<string>(),
        };

    private static readonly string[] MemberRoles = { "member" };
    private static readonly string[] ManagerRoles = { "manager", "rates.view_cost" };

    private static JsonElement Resolve(IDbModel model, IDictionary<string, object?> ctx)
    {
        var result = new MetaSchemaResolver(model)
            .ResolveAsync(new StubContext(ctx)).AsTask().GetAwaiter().GetResult();
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result, options));
        return doc.RootElement.Clone();
    }

    private static JsonElement Table(JsonElement root, string graphQlName) =>
        root.EnumerateArray().First(t => t.GetProperty("graphQlName").GetString() == graphQlName);

    private static JsonElement Column(JsonElement table, string graphQlName) =>
        table.GetProperty("columns").EnumerateArray()
            .First(c => c.GetProperty("graphQlName").GetString() == graphQlName);

    [Fact]
    public void Member_gets_unconditional_actions_only_and_masked_column_is_not_readable()
    {
        var members = Table(Resolve(Model(), Ctx("u1", MemberRoles)), "members");

        members.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString())
            .Should().Equal(new[] { "read", "create" },
                "update/delete sit behind the manager grant the member does not hold");

        var costRate = Column(members, "costRate");
        costRate.GetProperty("readable").GetBoolean().Should().BeFalse(
            "read-requires: rates.view_cost is unmet — the column is masked to null");
        costRate.GetProperty("writable").GetBoolean().Should().BeTrue(
            "no write-requires or write-deny gates the column");
        Column(members, "name").GetProperty("readable").GetBoolean().Should().BeTrue();
    }

    [Theory]
    [InlineData("member")]
    [InlineData("admin")]
    public void A_column_only_the_server_fills_is_not_writable(string role)
    {
        // Clients decide from `writable` alone whether a cell takes an editor. A value sent for
        // one of these columns is refused or replaced, whoever sends it.
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.Policy.AdminRole, "admin")
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("id")
                .WithColumn("status")
                .WithColumn("created_on", "datetime")
                .WithColumn("created_by")
                .WithColumn("updated_on", "datetime")
                .WithColumn("updated_by")
                .WithColumn("deleted_on", "datetime")
                .WithColumn("deleted_by")
                .WithColumnMetadata("created_on", MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.CreatedOn)
                .WithColumnMetadata("created_by", MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.CreatedBy)
                .WithColumnMetadata("updated_on", MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.UpdatedOn)
                .WithColumnMetadata("updated_by", MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.UpdatedBy)
                .WithColumnMetadata("deleted_on", MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.DeletedOn)
                .WithColumnMetadata("deleted_by", MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.DeletedBy)
                .WithMetadata(MetadataKeys.Policy.Actions, "read, create, update"))
            .Build();

        var columns = Table(Resolve(model, Ctx("u1", new[] { role })), "orders").GetProperty("columns").EnumerateArray().ToList();

        columns.Where(c => c.GetProperty("writable").GetBoolean())
            .Select(c => c.GetProperty("graphQlName").GetString())
            .Should().Equal(columns.Where(c => !c.GetProperty("isReadOnly").GetBoolean())
                .Select(c => c.GetProperty("graphQlName").GetString()));
        Column(Table(Resolve(model, Ctx("u1", new[] { role })), "orders"), "updated_by")
            .GetProperty("writable").GetBoolean().Should().BeFalse();
        Column(Table(Resolve(model, Ctx("u1", new[] { role })), "orders"), "status")
            .GetProperty("writable").GetBoolean().Should().BeTrue("control: an ordinary column stays writable");
    }

    [Fact]
    public void Manager_gets_all_actions_and_reads_the_gated_column()
    {
        var members = Table(Resolve(Model(), Ctx("u2", ManagerRoles)), "members");

        members.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString())
            .Should().Equal("read", "create", "update", "delete");
        Column(members, "costRate").GetProperty("readable").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void A_denied_table_is_absent_for_the_member_and_present_for_admin()
    {
        var member = Resolve(Model(), Ctx("u1", MemberRoles));
        member.EnumerateArray().Select(t => t.GetProperty("graphQlName").GetString())
            .Should().NotContain("ledger", "read sits behind the boss grant");

        var admin = Resolve(Model(), Ctx("root", new[] { "admin" }));
        admin.EnumerateArray().Select(t => t.GetProperty("graphQlName").GetString())
            .Should().Contain("ledger", "the admin bypass covers the grant requirement");
    }

    [Fact]
    public void The_non_admin_body_never_contains_a_policy_key()
    {
        var json = Resolve(Model(), Ctx("u1", MemberRoles)).GetRawText();
        json.Should().NotContain("policy-",
            "the raw metadata bag is served to admin callers only");
    }

    [Fact]
    public void Non_admin_keeps_editor_display_metadata_but_not_policy_metadata()
    {
        var members = Table(Resolve(Model(), Ctx("u1", MemberRoles)), "members");
        members.GetProperty("columns").EnumerateArray().First(c => c.GetProperty("graphQlName").GetString() == "name")
            .GetProperty("metadata").EnumerateObject().Select(kv => kv.Name)
            .Should().Contain(MetadataKeys.Ui.DisplayFormat);
        members.GetRawText().Should().NotContain("policy-");
    }

    [Fact]
    public void A_table_with_no_visible_columns_still_resolves()
    {
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.Policy.AdminRole, "admin")
            .WithTable("empty_view", t => t
                .WithSchema("dbo")
                .WithColumn("secret")
                .WithMetadata(MetadataKeys.Policy.Actions, "read")
                // `policy-read-deny` is a TABLE key naming columns; a read-denied column is
                // absent from the projection (SchemaReadVisibility), which is what leaves
                // the table with zero visible columns. `read-requires` is deliberately NOT
                // combined here: a masked column stays visible with readable:false, and
                // "deny wins over read-requires on overlap" is S4c's change, not this slice's.
                .WithMetadata(MetadataKeys.Policy.ReadDeny, "secret"))
            .Build();

        // Nothing is selectable for the member, so the table is not advertised at all
        // (labelColumn is String! on the wire; a listed table would null the whole result).
        Resolve(model, Ctx("u1", MemberRoles)).EnumerateArray()
            .Select(t => t.GetProperty("graphQlName").GetString())
            .Should().NotContain("empty_view");
        Table(Resolve(model, Ctx("u1", new[] { "admin" })), "empty_view")
            .GetProperty("columns").GetArrayLength().Should().Be(1, "admin bypasses the column deny");
    }

    [Fact]
    public async Task Wire_dbSchema_executes_without_errors_when_a_readable_table_has_no_readable_column()
    {
        // The resolver-level test above serialises with System.Text.Json and never meets the
        // schema's non-null rules; this one executes the real document through the schema.
        var model = DbModelTestFixture.Create()
            .WithTable("empty_view", t => t
                .WithSchema("dbo")
                .WithColumn("secret")
                .WithMetadata(MetadataKeys.Policy.Actions, "read")
                .WithMetadata(MetadataKeys.Policy.ReadDeny, "secret"))
            .WithTable("members", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("id")
                .WithColumn("name")
                .WithMetadata(MetadataKeys.Policy.Actions, "read"))
            .Build();
        var schema = DbSchema.FromModel(model);
        schema.Initialize();

        var execution = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = "{ _dbSchema { graphQlName labelColumn columns { graphQlName } } }";
            options.UserContext = Ctx("u1", MemberRoles);
            options.Extensions = new Inputs(new Dictionary<string, object?> { ["model"] = model });
        });

        execution.Errors.Should().BeNullOrEmpty("a table with nothing selectable must not null the whole _dbSchema result");
        var json = new GraphQLSerializer().Serialize(execution);
        json.Should().Contain("\"members\"").And.NotContain("empty_view");
    }

    [Fact]
    public void A_table_whose_readable_columns_are_all_hidden_is_absent()
    {
        // `visibility: hidden` leaves the column out of the generated GraphQL type, so a
        // table whose every readable column is hidden has nothing selectable, exactly like
        // a table with no readable column. Listing it gave `columns: []` and a labelColumn
        // naming the hidden column.
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.Policy.AdminRole, "admin")
            .WithTable("hidden_only", t => t
                .WithSchema("dbo")
                .WithColumn("secret")
                .WithColumnMetadata("secret", MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden))
            .WithTable("members", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("id")
                .WithColumn("name"))
            .Build();

        foreach (var ctx in new[] { Ctx("u1", MemberRoles), Ctx("a1", new[] { "admin" }) })
        {
            var names = Resolve(model, ctx).EnumerateArray()
                .Select(t => t.GetProperty("graphQlName").GetString()).ToList();
            names.Should().NotContain("hidden_only");
            names.Should().Contain("members", "control: a table with a listed column is advertised");
        }
    }

    [Fact]
    public async Task Wire_dbSchema_labelColumn_never_names_a_hidden_column()
    {
        var model = DbModelTestFixture.Create()
            .WithTable("members", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("id")
                .WithColumn("name")
                .WithColumn("nickname")
                .WithMetadata(MetadataKeys.Ui.Label, "name")
                .WithColumnMetadata("name", MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden))
            .WithTable("teams", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("id")
                .WithColumn("name")
                .WithColumn("nickname")
                .WithMetadata(MetadataKeys.Ui.Label, "nickname"))
            .Build();
        var schema = DbSchema.FromModel(model);
        schema.Initialize();

        var execution = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = "{ _dbSchema { graphQlName labelColumn columns { graphQlName } } }";
            options.UserContext = Ctx("u1", MemberRoles);
            options.Extensions = new Inputs(new Dictionary<string, object?> { ["model"] = model });
        });

        execution.Errors.Should().BeNullOrEmpty();
        using var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(execution));
        var tables = doc.RootElement.GetProperty("data").GetProperty("_dbSchema").EnumerateArray().ToList();
        string? LabelOf(string table) => tables
            .Single(t => t.GetProperty("graphQlName").GetString() == table)
            .GetProperty("labelColumn").GetString();

        LabelOf("members").Should().NotBe("name", "a hidden column is not a field the client can select");
        LabelOf("members").Should().BeOneOf("id", "nickname");
        LabelOf("teams").Should().Be("nickname", "control: a declared, listed label column is honoured");
    }

    [Fact]
    public async Task Wire_dbSchema_labelColumn_is_the_key_when_no_column_identifies_a_row()
    {
        // R1-02: Order Lines named every order "paid". The label fell to orders.status, the
        // first text column; with that gone, to the first listed column, status again here.
        var model = DbModelTestFixture.Create()
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithColumn("status", "varchar(20)")
                .WithColumn("total", "decimal")
                .WithColumn("id", "int", isPrimaryKey: true))
            .WithTable("customers", t => t
                .WithSchema("dbo")
                .WithColumn("notes", "varchar(200)")
                .WithColumn("full_name", "varchar(100)")
                .WithColumn("id", "int", isPrimaryKey: true))
            .Build();
        var schema = DbSchema.FromModel(model);
        schema.Initialize();

        var execution = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = "{ _dbSchema { graphQlName labelColumn } }";
            options.UserContext = Ctx("u1", MemberRoles);
            options.Extensions = new Inputs(new Dictionary<string, object?> { ["model"] = model });
        });

        execution.Errors.Should().BeNullOrEmpty();
        using var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(execution));
        var tables = doc.RootElement.GetProperty("data").GetProperty("_dbSchema").EnumerateArray().ToList();
        string? LabelOf(string table) => tables
            .Single(t => t.GetProperty("graphQlName").GetString() == table)
            .GetProperty("labelColumn").GetString();

        LabelOf("orders").Should().Be("id", "status repeats across orders; the key names one");
        LabelOf("customers").Should().Be("full_name", "control: a name-like column still labels the row");
    }

    [Fact]
    public void The_admin_body_keeps_the_raw_metadata()
    {
        var members = Table(
            Resolve(Model(), Ctx("root", new[] { "admin" })), "members");
        // The wire shape is [dbMetadataSchema!]!; raw JSON serialization of the
        // dictionary projects it as an object — the keys are what matters here.
        members.GetProperty("metadata").EnumerateObject()
            .Select(kv => kv.Name)
            .Should().Contain("policy-actions", "admin keeps the raw metadata bag");
    }

    [Fact]
    public async Task Grants_returns_the_union_of_roles_and_permissions()
    {
        var grants = await new CallerGrantsResolver()
            .ResolveAsync(new StubContext(Ctx("u1", MemberRoles, new[] { "perm.a" })));

        grants.Should().BeAssignableTo<IEnumerable<string>>()
            .Subject.Should().BeEquivalentTo(new[] { "member", "perm.a" });
    }

    [Fact]
    public async Task PolicyGrants_returns_the_referenced_grant_catalogue_sorted_and_deduped()
    {
        var grants = await new PolicyGrantCatalogueResolver(Model())
            .ResolveAsync(new StubContext(Ctx("u1", MemberRoles)));

        grants.Should().BeAssignableTo<IEnumerable<string>>()
            .Subject.Should().Equal("boss", "manager", "rates.view_cost");
    }

    [Fact]
    public async Task PolicyGrants_adds_the_roots_extra_grants_deduped_and_sorted_with_the_rest()
    {
        // reports.export is used only in SQL; Manager repeats a policy grant in another case.
        var model = ModelWithExtraGrants(" reports.export ,Manager, ");

        var grants = await new PolicyGrantCatalogueResolver(model)
            .ResolveAsync(new StubContext(Ctx("u1", MemberRoles)));

        grants.Should().BeAssignableTo<IEnumerable<string>>()
            .Subject.Should().Equal("boss", "manager", "rates.view_cost", "reports.export");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" , ,")]
    public void PolicyExtraGrants_naming_no_grant_fails_model_load(string value)
    {
        var model = ModelWithExtraGrants(value);

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(":root [policy-extra-grants]: policy-extra-grants must contain comma-separated grant names");
    }

    [Fact]
    public void PolicyExtraGrants_with_grant_names_passes_model_load()
    {
        var model = ModelWithExtraGrants("reports.export, billing.refund");

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().NotThrow();
    }

    private static IDbModel ModelWithLoginGrants(TableWriteGrants? grants)
    {
        var model = Model();
        model.Tables.OfType<DbTable>().Single(t => t.DbName == "members").LoginGrants = grants;
        return model;
    }

    private static string?[] Actions(IDbModel model, IDictionary<string, object?> ctx) =>
        Table(Resolve(model, ctx), "members").GetProperty("allowedActions").EnumerateArray()
            .Select(a => a.GetString()).ToArray();

    [Theory]
    [InlineData(TableWriteGrants.None, new[] { "read" })]
    [InlineData(TableWriteGrants.Insert, new[] { "read", "create" })]
    [InlineData(TableWriteGrants.Update, new[] { "read", "update" })]
    [InlineData(TableWriteGrants.Delete, new[] { "read", "delete" })]
    [InlineData(TableWriteGrants.Update | TableWriteGrants.Delete, new[] { "read", "update", "delete" })]
    [InlineData(TableWriteGrants.All, new[] { "read", "create", "update", "delete" })]
    public void The_database_logins_grants_narrow_the_actions_a_policy_allows(TableWriteGrants grants, string[] expected)
    {
        // The manager's policy allows every action; each write the login lacks drops out alone.
        Actions(ModelWithLoginGrants(grants), Ctx("u2", ManagerRoles)).Should().Equal(expected);
    }

    [Fact]
    public void The_database_logins_grants_never_widen_the_policy()
    {
        Actions(ModelWithLoginGrants(TableWriteGrants.All), Ctx("u1", MemberRoles))
            .Should().Equal(new[] { "read", "create" }, "update/delete still sit behind the manager grant");
        Actions(ModelWithLoginGrants(TableWriteGrants.None), Ctx("root", new[] { "admin" }))
            .Should().Equal(new[] { "read" }, "the admin bypass covers policy, not the database login");
    }

    [Fact]
    public void Unknown_login_grants_leave_the_policy_answer_alone()
    {
        Actions(ModelWithLoginGrants(null), Ctx("u2", ManagerRoles))
            .Should().Equal("read", "create", "update", "delete");
    }

    /// <summary>
    /// people.photo is a file column capped at 5 MiB by its own `file` settings, in the model's
    /// 10 MiB bucket; people.cv takes the bucket's 2 MiB cap and its content types. A member who is
    /// listed the columns gets the limits the upload enforces, though the raw `file` and
    /// `storage` pairs stay admin-only.
    /// </summary>
    [Fact]
    public void Every_caller_listed_a_file_column_gets_its_enforced_upload_limits()
    {
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.Policy.AdminRole, "admin")
            // A model-wide bucket says where file columns store; it makes no column a file column.
            .WithModelMetadata(MetadataKeys.Storage.Config, "bucket:uploads;provider:local;maxSize:10485760")
            .WithTable("people", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("id")
                .WithColumn("name")
                .WithColumn("photo")
                .WithColumn("cv")
                .WithMetadata(MetadataKeys.Policy.Actions, "read, update")
                .WithColumnMetadata("photo", MetadataKeys.FileStorage.File, "type:image;maxSize:5242880;accept:image/*")
                .WithColumnMetadata("cv", MetadataKeys.Storage.Config,
                    "bucket:cvs;provider:local;maxSize:2097152;allowedMimeTypes:application/pdf,text/plain"))
            .Build();

        foreach (var ctx in new[] { Ctx("u1", MemberRoles), Ctx("root", new[] { "admin" }) })
        {
            var people = Table(Resolve(model, ctx), "people");

            var photo = Column(people, "photo").GetProperty("file");
            photo.GetProperty("maxSize").GetDouble().Should().Be(5242880, "the column's cap is below the bucket's");
            photo.GetProperty("accept").EnumerateArray().Select(a => a.GetString()).Should().Equal("image/*");

            var cv = Column(people, "cv").GetProperty("file");
            cv.GetProperty("maxSize").GetDouble().Should().Be(2097152, "the column's own bucket caps it");
            cv.GetProperty("accept").EnumerateArray().Select(a => a.GetString())
                .Should().Equal("application/pdf", "text/plain");

            Column(people, "name").GetProperty("file").ValueKind.Should().Be(JsonValueKind.Null, "not a file column");
        }

        var memberJson = Table(Resolve(model, Ctx("u1", MemberRoles)), "people").GetRawText();
        memberJson.Should().NotContain("bucket:", "the raw storage pair is admin-only");
        memberJson.Should().NotContain("type:image", "the raw file pair is admin-only");
    }

    [Fact]
    public void The_schema_declares_the_caller_projected_fields_and_root_fields()
    {
        var sdl = BifrostQL.Core.Schema.MetadataSchemaGenerator.Generate();
        sdl.Should().Contain("allowedActions: [String!]!");
        sdl.Should().Contain("readable: Boolean!");
        sdl.Should().Contain("writable: Boolean!");
        sdl.Should().Contain("file: dbFileColumnSchema");
        sdl.Should().Contain("maxSize: Float!");

        var schema = BifrostQL.Core.Schema.SchemaGenerator.SchemaTextFromModel(Model());
        schema.Should().Contain("_grants: [String!]!");
        schema.Should().Contain("_policyGrants: [String!]!");
    }

    private sealed class StubContext : IBifrostFieldContext
    {
        private readonly IDictionary<string, object?> _userContext;
        public StubContext(IDictionary<string, object?> userContext) => _userContext = userContext;
        public string FieldName => "_dbSchema";
        public string? FieldAlias => null;
        public object? Source => null;
        public IReadOnlyList<object> Path => Array.Empty<object>();
        public IDictionary<string, object?> UserContext => _userContext;
        public IServiceProvider? RequestServices => null;
        public bool HasSubFields => true;
        public object Document => null!;
        public object Operation => null!;
        public object Variables => null!;
        public IDictionary<string, object?> InputExtensions => new Dictionary<string, object?>();
        public CancellationToken CancellationToken => CancellationToken.None;
        public bool HasArgument(string name) => false;
        public T? GetArgument<T>(string name) => default;
    }
}
