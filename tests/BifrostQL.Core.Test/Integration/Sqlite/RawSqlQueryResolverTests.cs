using System.Data.Common;
using System.Security.Claims;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using NSubstitute;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// Resolver-level tests for <see cref="RawSqlQueryResolver"/>. The
/// <c>RawSqlValidator</c> is unit-tested separately; these cover the resolver's
/// own responsibilities: role-based authorization, validate-then-execute
/// ordering (a rejected query never touches the database), and the invariant
/// that the exact validated string is the one executed — verified end-to-end
/// against a real SQLite database.
/// </summary>
public sealed class RawSqlQueryResolverTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteDbConnFactory _factory;

    public RawSqlQueryResolverTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"bifrost-rawsql-resolver-{Guid.NewGuid():N}.db");
        _factory = new SqliteDbConnFactory($"Data Source={_dbPath}");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath))
            File.Delete(_dbPath);
    }

    private const string Role = "bifrost-raw-sql";

    private static IDbModel BuildModel() => DbModelTestFixture.Create()
        .WithTable("widget", t => t.WithPrimaryKey("id").WithColumn("name", "text"))
        .Build();

    private async Task SeedAsync()
    {
        await RawSqlExecutor.ExecuteAsync(_factory,
            "CREATE TABLE widget (id INTEGER PRIMARY KEY, name TEXT)", null, 30, 1000);
        await RawSqlExecutor.ExecuteAsync(_factory,
            "INSERT INTO widget (id, name) VALUES (1,'alpha'),(2,'beta')", null, 30, 1000);
    }

    private static ClaimsPrincipal PrincipalWithRole(string role) =>
        new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, role) }, "test"));

    private RawSqlContext Context(IDbModel model, object? user, string sql,
        Dictionary<string, object?>? sqlParams = null, CancellationToken cancellationToken = default)
    {
        var ctx = new RawSqlContext(_factory, model, sql, sqlParams) { CancellationToken = cancellationToken };
        if (user != null)
            ctx.UserContext["user"] = user;
        return ctx;
    }

    [Fact]
    public async Task NoAuthenticatedUser_Throws()
    {
        var model = BuildModel();
        var resolver = new RawSqlQueryResolver(model);

        var act = async () => await resolver.ResolveAsync(Context(model, user: null, "SELECT 1"));

        (await act.Should().ThrowAsync<BifrostExecutionError>())
            .Which.Message.Should().Contain("Authentication required");
    }

    [Fact]
    public async Task UserWithoutRequiredRole_Throws()
    {
        var model = BuildModel();
        var resolver = new RawSqlQueryResolver(model);

        var act = async () => await resolver.ResolveAsync(
            Context(model, PrincipalWithRole("some-other-role"), "SELECT 1"));

        (await act.Should().ThrowAsync<BifrostExecutionError>())
            .Which.Message.Should().Contain("required role");
    }

    [Fact]
    public async Task CustomRoleFromMetadata_IsEnforced()
    {
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.RawSql.Role, "db-admin")
            .WithTable("widget", t => t.WithPrimaryKey("id").WithColumn("name", "text"))
            .Build();
        var resolver = new RawSqlQueryResolver(model);

        // The default role must not satisfy a model that requires a custom role.
        var defaultRoleAct = async () => await resolver.ResolveAsync(
            Context(model, PrincipalWithRole(Role), "SELECT 1"));
        (await defaultRoleAct.Should().ThrowAsync<BifrostExecutionError>())
            .Which.Message.Should().Contain("db-admin");
    }

    [Fact]
    public async Task InvalidSql_RejectedBeforeExecution()
    {
        await SeedAsync();
        var model = BuildModel();
        var resolver = new RawSqlQueryResolver(model);

        // A non-SELECT statement fails validation; it must never reach the database.
        var act = async () => await resolver.ResolveAsync(
            Context(model, PrincipalWithRole(Role), "UPDATE widget SET name='x'"));

        (await act.Should().ThrowAsync<BifrostExecutionError>())
            .Which.Message.Should().Contain("SQL validation failed");
        // Prove nothing was mutated: both rows keep their seeded names.
        var rows = await RawSqlExecutor.ExecuteAsync(_factory,
            "SELECT name FROM widget ORDER BY id", null, 30, 1000);
        rows.Rows.Select(r => r[0]).Should().Equal("alpha", "beta");
    }

    [Fact]
    public async Task ExecutionError_RedactsRawDriverText_NotForwardedVerbatim()
    {
        await SeedAsync();
        var model = BuildModel();
        var resolver = new RawSqlQueryResolver(model);

        // A SELECT that passes the SELECT-only validator but fails at execution because the
        // table does not exist. SQLite's raw message is "no such table: ghost_table_xyz" —
        // it must NOT reach the client verbatim (it can carry schema/identifier/driver detail);
        // the resolver routes DbExceptions through the redaction seam.
        var act = async () => await resolver.ResolveAsync(
            Context(model, PrincipalWithRole(Role), "SELECT id FROM ghost_table_xyz"));

        var thrown = (await act.Should().ThrowAsync<BifrostExecutionError>()).Which;
        thrown.Message.Should().NotContain("ghost_table_xyz",
            "raw driver text (table/identifier names) must not be forwarded to the client");
        thrown.Message.Should().NotContain("no such table",
            "the driver's phrasing is infrastructure detail, redacted by default");
        thrown.ErrorCode.Should().Be("DATABASE_ERROR");
        // The original driver exception is retained server-side for logging.
        thrown.InnerException.Should().BeAssignableTo<System.Data.Common.DbException>();
    }

    [Fact]
    public async Task ValidatedSql_IsTheSqlExecutedVerbatim()
    {
        await SeedAsync();
        var model = BuildModel();
        var resolver = new RawSqlQueryResolver(model);

        // The resolver validates `sql` then hands that same string to the executor.
        // A sentinel projection proves the executed statement is the validated one:
        // any rewrite would change the returned value.
        var result = (List<Dictionary<string, object?>>)(await resolver.ResolveAsync(
            Context(model, PrincipalWithRole(Role),
                "SELECT id, name FROM widget WHERE name = @n",
                new Dictionary<string, object?> { ["n"] = "beta" })))!;

        result.Should().ContainSingle();
        result[0]["id"].Should().Be(2L);
        result[0]["name"].Should().Be("beta");
    }

    [Theory]
    [InlineData("1", false)]
    [InlineData("2", true)]
    public async Task RowsPastTheCap_AreRefused_NotSilentlyCut(string maxRows, bool fits)
    {
        await SeedAsync();
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(RawSqlQueryResolver.MaxRowsMetadataKey, maxRows)
            .WithTable("widget", t => t.WithPrimaryKey("id").WithColumn("name", "text"))
            .Build();
        var resolver = new RawSqlQueryResolver(model);

        var act = async () => (List<Dictionary<string, object?>>)(await resolver.ResolveAsync(
            Context(model, PrincipalWithRole(Role), "SELECT id FROM widget ORDER BY id")))!;

        // The field is a bare list: a page cut at the cap would look complete.
        if (fits)
            (await act()).Select(r => r["id"]).Should().Equal(1L, 2L);
        else
            (await act.Should().ThrowAsync<BifrostExecutionError>())
                .Which.Message.Should().Contain("more than 1 rows");
    }

    [Fact]
    public async Task CancelledRequest_StopsTheQuery()
    {
        await SeedAsync();
        var model = BuildModel();
        var resolver = new RawSqlQueryResolver(model);

        var act = async () => await resolver.ResolveAsync(
            Context(model, PrincipalWithRole(Role), "SELECT id FROM widget",
                cancellationToken: new CancellationToken(canceled: true)));

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData("3", null, 3)]
    [InlineData("3", 60, 3)]
    [InlineData("3", 0, 3)]
    [InlineData("3", -1, 3)]
    [InlineData("3", 2, 2)]
    [InlineData("45", 0, 45)]
    [InlineData(null, 0, RawSqlQueryResolver.DefaultTimeoutSeconds)]
    [InlineData(null, 60, RawSqlQueryResolver.DefaultTimeoutSeconds)]
    public async Task Timeout_IsTheRequestedOne_UpToTheConfiguredLimit(string? configured, int? requested, int expected)
    {
        await SeedAsync();
        var fixture = DbModelTestFixture.Create();
        if (configured is not null)
            fixture = fixture.WithModelMetadata(RawSqlQueryResolver.TimeoutMetadataKey, configured);
        var model = fixture.WithTable("widget", t => t.WithPrimaryKey("id").WithColumn("name", "text")).Build();
        var recording = new CommandRecordingFactory($"Data Source={_dbPath}");
        var context = new RawSqlContext(recording, model, "SELECT id FROM widget", null)
        {
            Timeout = requested,
        };
        context.UserContext["user"] = PrincipalWithRole(Role);

        await new RawSqlQueryResolver(model).ResolveAsync(context);

        recording.Commands.Single(c => c.CommandText.Contains("FROM widget")).CommandTimeout.Should().Be(expected);
    }

    /// <summary>
    /// Keeps every command created on its connections. The connection is a real
    /// <see cref="SqliteConnection"/>, which the dialect's read-only scope needs.
    /// </summary>
    private sealed class CommandRecordingFactory(string connectionString) : IDbConnFactory
    {
        private readonly SqliteDbConnFactory _inner = new(connectionString);

        public List<SqliteCommand> Commands { get; } = new();
        public DbConnection GetConnection() => new RecordingConnection(connectionString, Commands);
        public ISqlDialect Dialect => _inner.Dialect;
        public ISchemaReader SchemaReader => _inner.SchemaReader;
        public ITypeMapper TypeMapper => _inner.TypeMapper;

        private sealed class RecordingConnection(string connectionString, List<SqliteCommand> commands)
            : SqliteConnection(connectionString)
        {
            public override SqliteCommand CreateCommand()
            {
                var command = base.CreateCommand();
                commands.Add(command);
                return command;
            }
        }
    }

    /// <summary>Minimal raw-SQL resolver context backed by a real connection factory.</summary>
    private sealed class RawSqlContext : IBifrostFieldContext
    {
        private readonly string _sql;
        private readonly Dictionary<string, object?>? _params;

        public RawSqlContext(IDbConnFactory connFactory, IDbModel model, string sql, Dictionary<string, object?>? sqlParams)
        {
            _sql = sql;
            _params = sqlParams;
            InputExtensions = new Dictionary<string, object?>
            {
                ["connFactory"] = connFactory,
                ["model"] = model,
                ["tableReaderFactory"] = Substitute.For<ISqlExecutionManager>(),
            };
        }

        public IDictionary<string, object?> UserContext { get; } = new Dictionary<string, object?>();
        public IServiceProvider? RequestServices => null;
        public IDictionary<string, object?> InputExtensions { get; }
        public CancellationToken CancellationToken { get; init; }
        public int? Timeout { get; init; }
        public string FieldName => "_rawQuery";
        public string? FieldAlias => null;
        public object? Source => null;
        public IReadOnlyList<object> Path => Array.Empty<object>();
        public bool HasSubFields => false;
        public object Document => null!;
        public object Operation => null!;
        public object Variables => null!;

        public bool HasArgument(string name) => name switch
        {
            "sql" => true,
            "params" => _params != null,
            "timeout" => Timeout is not null,
            _ => false,
        };

        public T? GetArgument<T>(string name)
        {
            object? value = name switch
            {
                "sql" => _sql,
                "params" => _params,
                "timeout" => Timeout,
                _ => null,
            };
            return value is T typed ? typed : default;
        }
    }
}
