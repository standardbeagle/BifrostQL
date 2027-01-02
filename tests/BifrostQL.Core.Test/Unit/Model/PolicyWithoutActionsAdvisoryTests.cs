using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Core.Test.Model;

/// <summary>
/// A table with a policy key but no <c>policy-actions</c> has an empty allow-list, so every
/// non-admin caller is denied every action and the table leaves their schema. That is the
/// documented semantics (guides/authorization.mdx: a column-deny table with no actions is
/// deny-all), and a demo hit it with <c>policy-write-deny</c> alone: the table vanished
/// from the desktop UI with nothing saying why. The model load now logs a Warning naming
/// the table, the keys and the fix. Access is unchanged: the deny fact pins that the
/// advisory never widens it. Runs the production loader over in-memory SQLite.
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class PolicyWithoutActionsAdvisoryTests : IAsyncLifetime
{
    private string _connectionString = null!;
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _connectionString = $"Data Source=bifrost_policy_advisory_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync();
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await new SqliteCommand(
            @"CREATE TABLE tblStock (whse TEXT NOT NULL, item TEXT NOT NULL, reorder_pt INTEGER NOT NULL, secret TEXT NULL, PRIMARY KEY (whse, item));
              CREATE TABLE tblItem (item TEXT PRIMARY KEY, price REAL NOT NULL);
              CREATE TABLE tblLog (id INTEGER PRIMARY KEY, note TEXT NULL);", conn).ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private Task<IDbModel> Load(params string[] metadata) =>
        new DbModelLoader(new SqliteDbConnFactory(_connectionString), new MetadataLoader(metadata)).LoadAsync();

    [Fact]
    public async Task WriteDenyWithoutActions_LogsAWarningNamingTheTableTheKeyAndTheFix()
    {
        using var capture = new ErrorSinkCapture();

        await Load("main.tblStock { policy-write-deny: reorder_pt }");

        var warning = capture.Warnings.Should().ContainSingle(w => w.Contains("main.tblStock")).Subject;
        warning.Should().Contain("policy-write-deny").And.Contain("policy-actions")
            .And.Contain("hidden").And.Contain("policy-actions: read,create,update,delete");
    }

    [Fact]
    public async Task EveryPolicyKeyWithoutActions_IsNamed_AndOnlyThoseTablesWarn()
    {
        using var capture = new ErrorSinkCapture();

        var model = await Load(
            "main.tblStock { policy-read-deny: secret; policy-write-deny: reorder_pt }",
            "main.tblItem { policy-actions: read,update; policy-write-deny: price }");

        var advisories = ModelConfigValidator.PolicyAdvisories(model);
        advisories.Should().ContainSingle()
            .Which.Should().StartWith("main.tblStock sets policy-read-deny, policy-write-deny but no policy-actions");
        capture.Warnings.Should().NotContain(w => w.Contains("tblItem"), "a table that lists its actions is not deny-all");
    }

    [Fact]
    public async Task DefaultDenyAlone_IsDeliberate_AndGetsNoAdvisory()
    {
        var model = await Load(":root { policy-default: deny }", "main.tblItem { policy-actions: read }");

        PolicyConfigCollector.FromTable(model.GetTableFromDbName("tblLog")).HasPolicy.Should().BeTrue(
            "the control: default-deny does give the table a policy");
        ModelConfigValidator.PolicyAdvisories(model).Should().BeEmpty();
    }

    [Fact]
    public async Task HiddenTableWhoseTenantColumnDoesNotExist_IsNamed()
    {
        var model = await Load(
            "main.tblLog { tenant-filter: tenant_idd; visibility: hidden }", "main.tblStock { visibility: hidden }");

        ModelConfigValidator.PolicyAdvisories(model).Should().ContainSingle()
            .Which.Should().StartWith("main.tblLog is hidden and its tenant-filter names 'tenant_idd'");
    }

    [Fact]
    public async Task TheAdvisoryLeavesTheTableDenied()
    {
        var model = await Load("main.tblStock { policy-write-deny: reorder_pt }");

        var policy = PolicyConfigCollector.FromTable(model.GetTableFromDbName("tblStock"));
        var anonymous = PolicyIdentity.FromUserContext(new Dictionary<string, object?>());
        new PolicyEvaluator().CanAct(policy, PolicyAction.Read, anonymous).Allowed.Should().BeFalse();
        ModelConfigValidator.PolicyAdvisories(model).Should().ContainSingle();
    }
}
