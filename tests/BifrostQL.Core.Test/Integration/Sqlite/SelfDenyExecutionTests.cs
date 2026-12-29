using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// S6b <c>policy-self-deny</c> against a real SQLite database: a keyed update that writes a
/// listed column on the caller's own row is refused <c>ACCESS_DENIED</c>, for admins too
/// (<see cref="SelfDenyGuard"/>), while a row whose self column is NULL belongs to nobody and
/// is writable.
/// </summary>
public sealed class SelfDenyExecutionTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_self_deny_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await Exec("DROP TABLE IF EXISTS users");
        await Exec("CREATE TABLE users (id INTEGER PRIMARY KEY, permission_profile_id INTEGER NULL, display_name TEXT NULL)");
        await Exec("INSERT INTO users(id, permission_profile_id, display_name) VALUES (1, 1, 'admin'), (2, 1, 'colleague')");
        await Exec("DROP TABLE IF EXISTS owned");
        await Exec("CREATE TABLE owned (id INTEGER PRIMARY KEY, owner_id INTEGER NULL, permission_profile_id INTEGER NULL)");
        await Exec("INSERT INTO owned(id, owner_id, permission_profile_id) VALUES (1, 1, 1), (3, NULL, 1)");
        await Exec("DROP TABLE IF EXISTS staff");
        await Exec("CREATE TABLE staff (id INTEGER PRIMARY KEY, owner_id INTEGER NULL, permission_profile_id INTEGER NOT NULL DEFAULT 1, note TEXT NULL)");
        await Exec("DROP TABLE IF EXISTS badges");
        await Exec("CREATE TABLE badges (id INTEGER PRIMARY KEY, owner_id INTEGER NULL, level INTEGER NULL, label TEXT NULL)");
        await Exec("DROP TABLE IF EXISTS members");
        await Exec("CREATE TABLE members (id TEXT PRIMARY KEY, permission_profile_id INTEGER NULL)");
        await Exec("INSERT INTO members(id, permission_profile_id) VALUES ('1', 1), ('2', 1)");
        _model = await new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(new[]
        {
            ":root { user-audit-key: user_id }",
            "main.staff { policy-actions: read,create,update,delete; policy-self-deny: permission_profile_id; policy-self-column: owner_id }",
            "main.badges { policy-actions: read,create,update,delete; policy-self-deny: level; policy-self-column: owner_id }",
            "main.badges.owner_id { populate: created-by }",
            "main.members { policy-actions: read,create,update,delete; policy-self-deny: permission_profile_id; policy-self-column: id }",
            "main.users { policy-actions: read,create,update,delete; policy-self-deny: permission_profile_id; policy-self-column: id }",
            "main.owned { policy-actions: read,update; policy-self-deny: permission_profile_id; policy-self-column: owner_id }",
        })).LoadAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string?> ScalarAsync(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        return (await cmd.ExecuteScalarAsync())?.ToString();
    }

    [Fact]
    public async Task AdminUpdatingOwnPermissionProfile_IsAccessDenied()
    {
        var result = await ExecuteAsync("mutation { users(update: { id: 1, permission_profile_id: 9 }) }", "1", "admin");

        result.Errors.Should().ContainSingle().Which.Message.Should().Be(SelfDeny.DeniedMessage);
        result.Errors![0].Code.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await ScalarAsync("SELECT permission_profile_id FROM users WHERE id = 1")).Should().Be("1");
    }

    [Fact]
    public async Task UpdatingARowWhoseSelfColumnIsNull_Persists()
    {
        // owner_id is NULL on row 3: a person who never signed in owns nothing, so the row is
        // not the caller's own. `owner_id <> 1` alone is unknown for NULL and matched no row.
        var result = await ExecuteAsync("mutation { owned(update: { id: 3, permission_profile_id: 9 }) }", "1", "member");

        result.Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT permission_profile_id FROM owned WHERE id = 3")).Should().Be("9");

        // Control: the caller's own row on the same table is still refused.
        var own = await ExecuteAsync("mutation { owned(update: { id: 1, permission_profile_id: 9 }) }", "1", "member");
        own.Errors.Should().ContainSingle().Which.Code.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await ScalarAsync("SELECT permission_profile_id FROM owned WHERE id = 1")).Should().Be("1");
    }

    [Fact]
    public async Task ClaimingARowByWritingTheSelfColumn_IsAccessDenied()
    {
        // The self column (owner_id) is not a key and not listed in policy-self-deny. Row 3
        // belongs to nobody, so its permission_profile_id is writable; binding it to the caller
        // in the same update would hand the caller a row whose denied field they just chose.
        var claim = await ExecuteAsync(
            "mutation { owned(update: { id: 3, owner_id: 1, permission_profile_id: 9 }) }", "1", "member");

        claim.Errors.Should().ContainSingle().Which.Message.Should().Be(SelfDeny.DeniedMessage);
        claim.Errors![0].Code.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await ScalarAsync("SELECT owner_id FROM owned WHERE id = 3")).Should().BeEmpty();
        (await ScalarAsync("SELECT permission_profile_id FROM owned WHERE id = 3")).Should().Be("1");
    }

    [Fact]
    public async Task UnbindEditRebindOfTheCallersOwnRow_NeverLeavesTheCallerWithAChangedDeniedField()
    {
        // The three-step route around the rule: give the own row away (owner_id is not a listed
        // column), change the denied field while the row is nobody's, then take it back.
        await ExecuteAsync("mutation { owned(update: { id: 1, owner_id: null }) }", "1", "member");
        await ExecuteAsync("mutation { owned(update: { id: 1, permission_profile_id: 9 }) }", "1", "member");
        var rebind = await ExecuteAsync("mutation { owned(update: { id: 1, owner_id: 1 }) }", "1", "member");

        rebind.Errors.Should().ContainSingle().Which.Code.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await ScalarAsync("SELECT COUNT(*) FROM owned WHERE owner_id = 1 AND permission_profile_id = 9")).Should().Be("0");
    }

    [Fact]
    public async Task AssigningARowToSomeoneElse_Persists()
    {
        // Control: writing the self column to another person's id is an ordinary update.
        var result = await ExecuteAsync(
            "mutation { owned(update: { id: 3, owner_id: 2, permission_profile_id: 9 }) }", "1", "member");

        result.Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT owner_id FROM owned WHERE id = 3")).Should().Be("2");
        (await ScalarAsync("SELECT permission_profile_id FROM owned WHERE id = 3")).Should().Be("9");
    }

    [Fact]
    public async Task DeletingTheOwnRowAndInsertingItAgainWithANewProfile_IsAccessDenied()
    {
        // members' self column is its key: the caller (2) deletes their own row, which the rule
        // allows, then inserts it again with the profile the rule protects.
        var delete = await ExecuteAsync("mutation { members(delete: { id: \"2\" }) }", "2", "member");
        delete.Errors.Should().BeNullOrEmpty();

        var reinsert = await ExecuteAsync("mutation { members(insert: { id: \"2\", permission_profile_id: 9 }) }", "2", "member");

        reinsert.Errors.Should().ContainSingle().Which.Message.Should().Be(SelfDeny.DeniedMessage);
        reinsert.Errors![0].Code.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await ScalarAsync("SELECT COUNT(*) FROM members WHERE id = '2'")).Should().Be("0");
    }

    [Fact]
    public async Task InsertingTheOwnRow_WithAProtectedColumnLeftToANonNullDefault_IsAccessDenied()
    {
        var result = await ExecuteAsync("mutation { staff(insert: { owner_id: 1, note: \"x-default\" }) }", "1", "member");

        result.Errors.Should().ContainSingle().Which.Code.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await ScalarAsync("SELECT COUNT(*) FROM staff WHERE note = 'x-default'")).Should().Be("0");
    }

    [Fact]
    public async Task InsertingARowForSomeoneElse_Persists()
    {
        // Control: the insert rule is about the caller's own row only.
        var result = await ExecuteAsync(
            "mutation { staff(insert: { owner_id: 2, permission_profile_id: 9, note: \"other\" }) }", "1", "member");

        result.Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT permission_profile_id FROM staff WHERE note = 'other'")).Should().Be("9");
    }

    [Fact]
    public async Task ASelfColumnTheServerFillsWithTheCaller_CountsAsTheCallersOwnRow()
    {
        // owner_id is a created-by audit column: the client never sends it, the audit transformer
        // fills it with the caller's id.
        var refused = await ExecuteAsync("mutation { badges(insert: { level: 5, label: \"x-audit\" }) }", "1", "member", withAudit: true);

        refused.Errors.Should().ContainSingle().Which.Code.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await ScalarAsync("SELECT COUNT(*) FROM badges WHERE label = 'x-audit'")).Should().Be("0");

        // Control: the same own row with no protected value is an ordinary insert.
        var plain = await ExecuteAsync("mutation { badges(insert: { label: \"plain\" }) }", "1", "member", withAudit: true);
        plain.Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT owner_id FROM badges WHERE label = 'plain'")).Should().Be("1");
    }

    [Fact]
    public async Task BatchAndUpsertInserts_OfTheOwnRow_AreAccessDenied()
    {
        var batch = await ExecuteAsync(
            "mutation { staff_batch(actions: [{ insert: { owner_id: 2, note: \"x-batch-1\" } }, " +
            "{ insert: { owner_id: 1, permission_profile_id: 9, note: \"x-batch-2\" } }]) }", "1", "member");
        batch.Errors.Should().ContainSingle().Which.Code.Should().Be(BifrostExecutionError.AccessDeniedCode);

        var upsert = await ExecuteAsync(
            "mutation { staff(upsert: { owner_id: 1, permission_profile_id: 9, note: \"x-upsert\" }) }", "1", "member");
        upsert.Errors.Should().ContainSingle().Which.Code.Should().Be(BifrostExecutionError.AccessDeniedCode);

        (await ScalarAsync("SELECT COUNT(*) FROM staff WHERE note LIKE 'x-%'")).Should().Be("0",
            "the refused batch rolled back its first row too");
    }

    [Fact]
    public async Task AdminUpdatingColleaguePermissionProfile_Persists()
    {
        var result = await ExecuteAsync("mutation { users(update: { id: 2, permission_profile_id: 9 }) }", "1", "admin");

        result.Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT permission_profile_id FROM users WHERE id = 2")).Should().Be("9");
    }

    [Fact]
    public async Task MemberUpdatingOwnUnlistedColumn_Persists()
    {
        var result = await ExecuteAsync("mutation { users(update: { id: 2, display_name: \"renamed\" }) }", "2", "member");

        result.Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT display_name FROM users WHERE id = 2")).Should().Be("renamed");
    }

    private async Task<ExecutionResult> ExecuteAsync(string mutation, string userId, string role, bool withAudit = false)
    {
        var schema = DbSchema.FromModel(_model);
        var services = new ServiceCollection();
        services.AddSingleton<IMutationTransformers>(new MutationTransformersWrap
        {
            Transformers = withAudit
                ? new IMutationTransformer[] { new PolicyMutationTransformer(), new AuditMutationTransformer() }
                : new IMutationTransformer[] { new PolicyMutationTransformer() },
        });
        await using var provider = services.BuildServiceProvider();

        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = mutation;
            options.RequestServices = provider;
            options.UserContext = new Dictionary<string, object?> { ["user_id"] = userId, ["roles"] = new[] { role } };
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString),
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, NullQueryTransformerService.Instance),
            });
        });
    }
}
