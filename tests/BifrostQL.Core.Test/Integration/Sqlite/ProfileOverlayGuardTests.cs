using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// A profile overlay may only tighten tenant, soft-delete, visibility and policy rules
/// (<see cref="ProfileOverlayGuard"/>). One case per closed kind of change: each widening is refused
/// with the rule named, each tightening passes, and an unchanged key passes.
/// </summary>
public sealed class ProfileOverlayGuardTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_profile_overlay_guard_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await using var cmd = new SqliteCommand(
            "DROP TABLE IF EXISTS orders; DROP TABLE IF EXISTS ledger; DROP TABLE IF EXISTS audit;" +
            "CREATE TABLE orders (id INTEGER PRIMARY KEY, tenant_id TEXT NOT NULL, other_tenant TEXT NULL, " +
            "deleted_at TEXT NULL, removed_at TEXT NULL, secret TEXT NULL, note TEXT NULL);" +
            "CREATE TABLE ledger (id INTEGER PRIMARY KEY, amount TEXT NULL, order_id INTEGER NULL REFERENCES orders(id));" +
            "CREATE TABLE audit (id INTEGER PRIMARY KEY, entry TEXT NULL);", _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private static async Task<IReadOnlyList<string>> WideningAsync(string[] baseRules, string[] overlay)
    {
        var loader = new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(baseRules));
        var read = await loader.ReadAsync();
        var baseModel = loader.BuildModel(read, new MetadataLoader(baseRules), null);
        var profileModel = loader.BuildModel(read, new MetadataLoader(baseRules.Concat(overlay).ToList()), null);
        return ProfileOverlayGuard.FindWidening(baseModel, profileModel);
    }

    private static readonly string[] Base =
    {
        ":root { tenant-context-key: tenant_id }",
        "*.orders { tenant-filter: tenant_id; soft-delete: deleted_at; policy-actions: read,update; policy-read-deny: secret }",
        "*.orders.note { visibility: hidden }",
        "*.audit { visibility: hidden }",
    };

    public static TheoryData<string, string> Widenings => new()
    {
        { "*.orders.note { visibility: visible }", "main.orders.note is hidden in the base and published by the profile" },
        { "*.audit { visibility: visible }", "main.audit is hidden in the base and published by the profile" },
        { "*.orders { tenant-filter: other_tenant }", "'tenant-filter' changes from 'tenant_id' to 'other_tenant'" },
        { ":root { tenant-context-key: org_id }", "'tenant-context-key' changes from 'tenant_id' to 'org_id'" },
        { "*.orders { soft-delete: removed_at }", "'soft-delete' changes from 'deleted_at' to 'removed_at'" },
        { "*.orders { policy-read-deny: note }", "'policy-read-deny' changes from 'secret' to 'note'" },
        { "*.orders { policy-actions: read,update,delete }", "'policy-actions' changes from 'read,update' to 'read,update,delete'" },
        { "*.orders { policy-read-deny-roles: auditor }", "'policy-read-deny-roles' changes from unset to 'auditor'" },
        { ":root { policy-admin-role: partner }", "'policy-admin-role' changes from unset to 'partner'" },
        { "*.orders { policy-row-scope-exempt: all.rows }", "'policy-row-scope-exempt' changes from unset to 'all.rows'" },
    };

    [Theory]
    [MemberData(nameof(Widenings))]
    public async Task A_widening_overlay_is_reported_with_the_rule_named(string overlay, string expected)
    {
        var widened = await WideningAsync(Base, new[] { overlay });

        // A :root key is inherited by every table, so each reports it; nothing else may.
        widened.Should().NotBeEmpty().And.OnlyContain(w => w.Contains(expected));
    }

    public static TheoryData<string> Tightenings => new()
    {
        "*.orders.secret { visibility: hidden }",
        "*.ledger { visibility: hidden }",
        "*.ledger { tenant-filter: id }",
        "*.ledger { soft-delete: amount }",
        "*.orders { policy-read-deny: secret,note }",
        "*.orders { policy-actions: read }",
        "*.ledger { policy-actions: read }",
        "*.orders { policy-row-scope: id = {user_id} }",
        "*.ledger { policy-default: deny }",
        "*.ledger { policy-write-when: amount is null; policy-write-when-code: closed; policy-write-when-actions: delete }",
        "*.ledger.order_id { fk-requires: id is not null; fk-requires-code: closed }",
        "*.orders { tenant-filter: tenant_id }",
    };

    [Theory]
    [MemberData(nameof(Tightenings))]
    public async Task A_tightening_or_unchanged_overlay_passes(string overlay)
    {
        (await WideningAsync(Base, new[] { overlay })).Should().BeEmpty();
    }

    [Fact]
    public async Task Adding_actions_to_a_table_the_base_already_restricts_is_widening()
    {
        // A table with a policy key and no policy-actions denies every action to non-admins, so
        // adding actions there grants them.
        var widened = await WideningAsync(
            new[] { "*.ledger { policy-read-deny: amount }" },
            new[] { "*.ledger { policy-actions: read }" });

        widened.Should().ContainSingle().Which.Should().Contain("'policy-actions' changes from unset to 'read'");
    }

    [Theory]
    [InlineData("policy-write-when: amount is not null", "'policy-write-when' changes from 'amount is null'")]
    [InlineData("policy-write-when-actions: delete", "'policy-write-when-actions' changes from unset to 'delete'")]
    public async Task Changing_the_bases_write_when_is_widening(string overlay, string expected)
    {
        var widened = await WideningAsync(
            new[] { "*.ledger { policy-write-when: amount is null; policy-write-when-code: closed }" },
            new[] { $"*.ledger {{ {overlay} }}" });

        widened.Should().ContainSingle().Which.Should().Contain(expected);
    }

    [Fact]
    public async Task Changing_the_bases_fk_requires_is_widening()
    {
        var widened = await WideningAsync(
            new[] { "*.ledger.order_id { fk-requires: id is not null; fk-requires-code: closed }" },
            new[] { "*.ledger.order_id { fk-requires: id is null; fk-requires-code: shut }" });

        widened.Should().ContainSingle().Which.Should().Contain("'fk-requires' changes from 'id is not null'");
    }

    [Fact]
    public async Task AllowWidening_lets_the_profile_build()
    {
        var loader = new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(Base));
        var read = await loader.ReadAsync();
        var overlay = new[] { "*.orders.note { visibility: visible }" };
        var registry = new BifrostProfileRegistry();
        registry.Add(new BifrostProfile { Name = "strict", Modules = Array.Empty<string>(), Metadata = overlay });
        registry.Add(new BifrostProfile { Name = "opted", Modules = Array.Empty<string>(), Metadata = overlay, AllowWidening = true });
        var cache = new ProfileModelCache(loader, read, Base, null, registry);

        var strict = () => cache.GetFor("strict");
        strict.Should().Throw<ProfileOverlayWideningException>().WithMessage("*Profile 'strict'*main.orders.note*");
        cache.GetFor("opted").Model.GetTableFromDbName("orders").ColumnLookup["note"]
            .CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden).Should().BeFalse();

        // The endpoint-load check refuses the strict profile too, without building any schema.
        cache.Invoking(c => c.ValidateOverlays()).Should().Throw<ProfileOverlayWideningException>();
    }
}
