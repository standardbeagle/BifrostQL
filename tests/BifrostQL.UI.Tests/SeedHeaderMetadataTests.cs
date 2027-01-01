using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using BifrostQL.Core.Model;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// The org-model and membership-manager sample seeds carry their recommended metadata as
/// rule lines in the leading comment block, for operators to copy into the Metadata config.
/// These facts feed those lines verbatim through the real <see cref="MetadataLoader"/> and
/// <see cref="DbModelLoader"/> against the matching DDL, so a header written in a shape the
/// parser does not split (',' between properties, a bare table name that selects a schema)
/// fails here instead of silently dropping <c>auto-filter</c> or <c>tenant-filter</c>.
/// </summary>
public sealed class SeedHeaderMetadataTests
{
    // A rule line in the header: "--     <selector> { ... }" with an optional trailing "-- note".
    private static readonly Regex HeaderRule = new(@"^--\s+(?<rule>[^\s{][^{]*\{.*\})\s*(--.*)?$");

    private static readonly string[] OrgTenantScoped = { "app_users", "organization_memberships", "invitations", "audit_log" };

    private static readonly string[] MembershipTenantScoped =
    {
        "app_users", "organization_memberships", "audit_log", "households", "members", "household_members",
        "membership_plans", "member_memberships", "dues_invoices", "dues_payments", "events", "event_rsvps",
        "event_attendance",
    };

    [Theory]
    [InlineData("org-model")]
    [InlineData("org-model-postgres")]
    public async Task OrgModelHeader_AppliesTenantFilterAndAutoFilter(string seed)
    {
        var model = await LoadWithHeaderRules("org-model", seed);

        foreach (var name in OrgTenantScoped)
        {
            var table = Table(model, name);
            table.GetMetadataValue(MetadataKeys.Security.TenantFilter).Should().Be("tenant_id", $"{seed} header scopes {name}");
            table.GetMetadataValue(MetadataKeys.Security.AutoFilter).Should().Be("tenant_id:tenant_ids", $"{seed} header scopes {name}");
        }

        var tenants = Table(model, "tenants");
        tenants.GetMetadataValue(MetadataKeys.Security.AutoFilter).Should().Be("tenant_id:tenant_ids");
        tenants.GetMetadataValue(MetadataKeys.Security.TenantFilter).Should().BeNull("tenants is the tenant row itself");
        Table(model, "audit_log").GetMetadataValue("policy-actions").Should().Be("read");

        foreach (var name in new[] { "roles", "role_permissions" })
        {
            Table(model, name).GetMetadataValue(MetadataKeys.Security.TenantFilter).Should().BeNull($"{name} is a global lookup");
            Table(model, name).GetMetadataValue(MetadataKeys.Security.AutoFilter).Should().BeNull($"{name} is a global lookup");
        }
    }

    [Theory]
    [InlineData("membership-manager")]
    [InlineData("membership-manager-postgres")]
    public async Task MembershipManagerHeader_AppliesEveryDeclaredKey(string seed)
    {
        var model = await LoadWithHeaderRules("membership-manager", seed);

        model.GetMetadataValue("policy-admin-role").Should().Be("admin");

        foreach (var name in MembershipTenantScoped)
        {
            var table = Table(model, name);
            table.GetMetadataValue(MetadataKeys.Security.TenantFilter).Should().Be("tenant_id", $"{seed} header scopes {name}");
            table.GetMetadataValue(MetadataKeys.Security.AutoFilter).Should().Be("tenant_id:tenant_ids", $"{seed} header scopes {name}");
        }

        var tenants = Table(model, "tenants");
        tenants.GetMetadataValue("label").Should().Be("Clubs");
        tenants.GetMetadataValue(MetadataKeys.Security.AutoFilter).Should().Be("tenant_id:tenant_ids");
        tenants.GetMetadataValue("policy-actions").Should().Be("read");

        Table(model, "app_users").GetMetadataValue("label").Should().Be("App Users");
        Table(model, "app_users").GetMetadataValue("policy-actions").Should().BeNull();
        Table(model, "organization_memberships").GetMetadataValue("policy-actions").Should().Be("read,update");
        Table(model, "households").GetMetadataValue("policy-row-scope").Should().Be("household_id = {household_id}");
        Table(model, "households").GetMetadataValue("policy-row-scope-roles").Should().Be("member");

        var members = Table(model, "members");
        members.GetMetadataValue("soft-delete").Should().Be("deleted_at");
        members.GetMetadataValue("policy-actions").Should().Be("read,create,update,delete");
        members.GetMetadataValue("policy-row-scope").Should().Be("user_id = {user_id}");

        var plans = Table(model, "membership_plans");
        plans.GetMetadataValue("policy-actions").Should().Be("read,create,update,delete");
        plans.GetMetadataValue("policy-read-deny").Should().Be("price_cents");
        plans.GetMetadataValue("policy-read-deny-roles").Should().Be("officer,event_manager,member,read_only");

        foreach (var name in new[] { "dues_invoices", "dues_payments" })
        {
            Table(model, name).GetMetadataValue("policy-actions").Should().Be("read,create,update");
            Table(model, name).GetMetadataValue("policy-read-deny").Should().Be("amount_cents");
        }

        foreach (var name in new[] { "roles", "role_permissions" })
        {
            Table(model, name).GetMetadataValue("policy-actions").Should().Be("read");
            Table(model, name).GetMetadataValue(MetadataKeys.Security.TenantFilter).Should().BeNull($"{name} is a global lookup");
        }
    }

    private static IDbTable Table(IDbModel model, string name) =>
        model.Tables.Single(t => string.Equals(t.DbName, name, StringComparison.OrdinalIgnoreCase));

    private static async Task<IDbModel> LoadWithHeaderRules(string ddlSchema, string seed)
    {
        var seedSql = await QuickstartSchemas.LoadSeedSql(seed, "sample");
        seedSql.Should().NotBeNull($"{seed}-seed-sample.sql is embedded");
        var rules = HeaderRules(seedSql!);
        rules.Should().NotBeEmpty($"{seed} carries recommended metadata in its header");

        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        var connectionString = $"Data Source=seed_header_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync();
        var factory = DbConnFactoryResolver.Create(connectionString, BifrostDbProvider.Sqlite);
        await QuickstartSchemas.ExecuteScriptAsync(factory, (await QuickstartSchemas.LoadSchemaSql(ddlSchema))!, default);

        return await new DbModelLoader(factory, new MetadataLoader(rules)).LoadAsync();
    }

    // The leading comment block ends at the first non-comment line or the first "-- ====" banner.
    private static IReadOnlyList<string> HeaderRules(string sql)
    {
        var rules = new List<string>();
        foreach (var line in sql.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (!line.StartsWith("--", StringComparison.Ordinal) || line.StartsWith("-- ====", StringComparison.Ordinal))
                break;
            var match = HeaderRule.Match(line);
            if (match.Success)
                // The PostgreSQL headers name public; the facts load them over SQLite, whose schema is main.
                rules.Add(Regex.Replace(match.Groups["rule"].Value, @"^public\.", "main."));
        }
        return rules;
    }
}
