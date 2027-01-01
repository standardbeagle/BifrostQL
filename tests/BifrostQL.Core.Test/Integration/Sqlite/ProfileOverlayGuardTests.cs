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
/// A profile overlay may change presentation, chat and link keys and tighten tenant, soft-delete,
/// visibility and policy rules; every other key keeps its base value
/// (<see cref="ProfileOverlayGuard"/>). One case per closed kind of change: each refused one is
/// reported with the key named, each tightening passes, and an unchanged key passes.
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
            "DROP TABLE IF EXISTS orders_log; DROP TABLE IF EXISTS bifrost_outbox; DROP TABLE IF EXISTS wp_users; DROP TABLE IF EXISTS wp_posts; DROP TABLE IF EXISTS wp_options;" +
            "CREATE TABLE orders (id INTEGER PRIMARY KEY, tenant_id TEXT NOT NULL, other_tenant TEXT NULL, " +
            "deleted_at TEXT NULL, removed_at TEXT NULL, secret TEXT NULL, note TEXT NULL, " +
            "created_by TEXT NULL, updated_by TEXT NULL, version INTEGER NOT NULL DEFAULT 1);" +
            "CREATE TABLE ledger (id INTEGER PRIMARY KEY, amount TEXT NULL, order_id INTEGER NULL REFERENCES orders(id));" +
            "CREATE TABLE audit (id INTEGER PRIMARY KEY, entry TEXT NULL);" +
            "CREATE TABLE orders_log (id INTEGER PRIMARY KEY, kind TEXT NULL, target INTEGER NULL);" +
            "CREATE TABLE bifrost_outbox (id INTEGER PRIMARY KEY, aggregate TEXT NOT NULL, op TEXT NOT NULL, " +
            "payload TEXT NULL, tenant TEXT NULL, created_at TEXT NOT NULL, dispatched_at TEXT NULL, " +
            "attempts INTEGER NOT NULL DEFAULT 0, dead INTEGER NOT NULL DEFAULT 0);" +
            "CREATE TABLE wp_users (ID INTEGER PRIMARY KEY, user_login TEXT NULL);" +
            "CREATE TABLE wp_posts (ID INTEGER PRIMARY KEY, post_title TEXT NULL);" +
            "CREATE TABLE wp_options (option_id INTEGER PRIMARY KEY, option_value TEXT NULL);", _keepAlive);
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
        ":root { tenant-context-key: tenant_id; user-audit-key: user_id; max-query-rows: 500; schema-excluded: staging }",
        "*.orders { tenant-filter: tenant_id; soft-delete: deleted_at; policy-actions: read,update; policy-read-deny: secret }",
        "*.orders.note { visibility: hidden }",
        "*.audit { visibility: hidden }",
        "*.orders.updated_by { populate: updated-by }",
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
        // Read as no policy at all, so it is not "fewer actions".
        { "*.orders { policy-actions: }", "'policy-actions' changes from 'read,update' to ''" },
        // Spaces inside backticks are part of the value, and a padded word is another value.
        { "*.orders.note { visibility: ` hidden ` }", "main.orders.note is hidden in the base and published by the profile" },
        { "*.orders { policy-read-deny-roles: auditor }", "'policy-read-deny-roles' changes from unset to 'auditor'" },
        { ":root { policy-admin-role: partner }", "'policy-admin-role' changes from unset to 'partner'" },
        { "*.orders { policy-row-scope-exempt: all.rows }", "'policy-row-scope-exempt' changes from unset to 'all.rows'" },
        { ":root { user-audit-key: display_name }", "'user-audit-key' changes from 'user_id' to 'display_name'" },
        { "*.orders.updated_by { populate: created-by }", "'populate' changes from 'updated-by' to 'created-by'" },
        { ":root { raw-sql: enabled }", "'raw-sql' changes from unset to 'enabled'" },
        { ":root { max-query-rows: 5000 }", "'max-query-rows' changes from '500' to '5000'" },
        { ":root { max-query-rows: 50 }", "'max-query-rows' changes from '500' to '50'" },
        { ":root { schema-excluded: archive }", "'schema-excluded' changes from 'staging' to 'archive'" },
        // A key nothing in the library knows is refused like any other that is not named as free.
        { "*.ledger { x-host-rule: off }", "'x-host-rule' changes (values not shown)" },
        { "*.ledger.amount { x-host-rule: off }", "main.ledger.amount 'x-host-rule' changes (values not shown)" },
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
        "*.orders { concurrency-token: version }",
        ":root { schema-excluded: staging,archive }",
    };

    public static TheoryData<string> FreeChanges => new()
    {
        "*.ledger.amount { label: Amount due; description: What is owed; display-format: number; display-format-preview: raw }",
        "*.ledger { label: amount; description: Money in and out }",
        "*.orders_log { polymorphic-type-column: kind; polymorphic-id-column: target; polymorphic-map: ledger=ledger }",
        "*.ledger { chat-connector: explore,plan; chat-plan-operations: insert; chat-tool-description: The ledger }",
    };

    [Theory]
    [MemberData(nameof(FreeChanges))]
    public async Task A_change_to_a_free_key_passes(string overlay)
    {
        (await WideningAsync(Base, new[] { overlay })).Should().BeEmpty();
    }

    // A blank requirement lets nobody through, so replacing it is not an addition.
    [Theory]
    [InlineData("read-requires")]
    [InlineData("write-requires")]
    public async Task A_blank_base_value_is_a_value(string key)
    {
        var widened = await WideningAsync(
            new[] { $"*.ledger.amount {{ {key}: }}" }, new[] { $"*.ledger.amount {{ {key}: staff }}" });

        widened.Should().ContainSingle().Which.Should().Contain($"'{key}' changes from '' to 'staff'");
    }

    [Theory]
    [InlineData("policy-actions: read,delete[site admin]", "policy-actions: read,delete[siteadmin]")]
    [InlineData("policy-actions: delete,delete[admin]", "policy-actions: delete")]
    [InlineData("policy-default: deny", "policy-default: ` deny `")]
    public async Task A_policy_value_is_compared_as_the_policy_reads_it(string baseRule, string overlay)
    {
        (await WideningAsync(new[] { $"*.ledger {{ {baseRule} }}" }, new[] { $"*.ledger {{ {overlay} }}" }))
            .Should().ContainSingle();
    }

    [Theory]
    [InlineData("policy-actions: read, delete[ admin , lead ]", "policy-actions: DELETE[lead,admin]")]
    [InlineData("policy-default: allow", "policy-default: deny")]
    public async Task A_narrower_policy_value_passes(string baseRule, string overlay)
    {
        (await WideningAsync(new[] { $"*.ledger {{ {baseRule} }}" }, new[] { $"*.ledger {{ {overlay} }}" }))
            .Should().BeEmpty();
    }

    // A soft delete is recorded as an update, so it may not be added over a base that records deletes.
    [Theory]
    [InlineData("history: delete; history-writer: host-writer")]
    [InlineData("emit-events: delete; event-sink: outbox")]
    public async Task Soft_delete_is_not_added_to_a_table_whose_writes_the_base_records(string baseRule)
    {
        var widened = await WideningAsync(
            new[] { ":root { outbox-table: main.bifrost_outbox }", $"*.ledger {{ {baseRule} }}" },
            new[] { "*.ledger { soft-delete: amount }" });

        widened.Should().ContainSingle().Which.Should().Contain("'soft-delete' changes from unset to 'amount'");
    }

    [Theory]
    [InlineData("*.audit { policy-actions: read; policy-read-deny: entry }")]
    [InlineData("*.audit.entry { visibility: hidden }")]
    [InlineData("*.audit.entry { encrypt: aes-256-gcm; key-ref: config:pii }")]
    public async Task A_link_is_not_added_over_a_restricted_table_or_column(string baseRule)
    {
        var widened = await WideningAsync(new[] { baseRule }, new[]
        {
            "*.audit { polymorphic-type-column: entry; polymorphic-id-column: id; polymorphic-map: ledger=ledger }",
        });

        widened.Should().HaveCount(3).And.OnlyContain(w => w.Contains("'polymorphic-"));
    }

    [Fact]
    public async Task A_free_key_may_replace_the_bases_value()
    {
        var widened = await WideningAsync(
            new[] { "*.ledger { description: Old }", "*.ledger.amount { label: Old }" },
            new[] { "*.ledger { description: New }", "*.ledger.amount { label: New }" });

        widened.Should().BeEmpty();
    }

    // What the base declares for the assistant is a limit; a table it does not mention is the profile's to declare.
    [Theory]
    [InlineData("chat-connector: plan", null)]
    [InlineData("chat-plan-operations: insert", null)]
    [InlineData("chat-tool-description: The ledger", null)]
    [InlineData("chat-plan-operations: insert,update,delete", "'chat-plan-operations' changes from 'insert,update' to 'insert,update,delete'")]
    public async Task A_chat_connector_the_base_declares_may_only_be_narrowed(string overlay, string? expected)
    {
        var widened = await WideningAsync(
            new[] { "*.ledger { chat-connector: explore,plan; chat-plan-operations: insert,update }" },
            new[] { $"*.ledger {{ {overlay} }}" });

        if (expected is null)
            widened.Should().BeEmpty();
        else
            widened.Should().ContainSingle().Which.Should().Contain(expected);
    }

    [Fact]
    public async Task Adding_plan_writes_to_the_bases_connector_is_refused()
    {
        var widened = await WideningAsync(
            new[] { "*.ledger { chat-connector: explore }" },
            new[] { "*.ledger { chat-connector: explore,plan; chat-plan-operations: delete }" });

        widened.Should().HaveCount(2)
            .And.Contain(w => w.Contains("'chat-connector' changes from 'explore'"))
            .And.Contain(w => w.Contains("'chat-plan-operations' changes from unset to 'delete'"));
    }

    [Fact]
    public async Task A_changed_signing_secret_is_named_without_its_value()
    {
        var widened = await WideningAsync(
            new[] { ":root { webhook-secret: made-up-one }" }, new[] { ":root { webhook-secret: made-up-two }" });

        widened.Should().Equal(":root 'webhook-secret' changes (values not shown)");
    }

    // Model load writes keys of its own when it recognises an application's tables (detected-app,
    // detection-confidence, table labels). They are on both models and are no change by the profile.
    [Fact]
    public async Task Keys_model_load_derives_are_not_reported()
    {
        var baseRules = new[] { "*.orders { policy-actions: read }" };
        var loader = new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(baseRules));
        var model = await loader.LoadAsync();
        model.Metadata.Should().ContainKey(MetadataKeys.AppSchema.Detected).And.ContainKey(MetadataKeys.AppSchema.DetectionConfidence);

        (await WideningAsync(baseRules, new[]
        {
            "*.wp_posts { visibility: hidden }",
            "*.wp_users { label: user_login }",
            ":root { policy-default: deny }",
        })).Should().BeEmpty();
    }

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

    // grpc-write opens writes with the value 'enabled' and with no other.
    [Theory]
    [InlineData("grpc-write: enabled", "grpc-write: disabled", null)]
    [InlineData("grpc-write: enabled", "grpc-write: ", null)]
    [InlineData("label: amount", "grpc-write: disabled", null)]
    [InlineData("grpc-write: disabled", "grpc-write: enabled", "'grpc-write' changes from 'disabled' to 'enabled'")]
    [InlineData("label: amount", "grpc-write: enabled", "'grpc-write' changes from unset to 'enabled'")]
    public async Task Grpc_writes_may_be_closed_and_not_opened(string baseRule, string overlay, string? expected)
    {
        var widened = await WideningAsync(new[] { $"*.ledger {{ {baseRule} }}" }, new[] { $"*.ledger {{ {overlay} }}" });

        if (expected is null)
            widened.Should().BeEmpty();
        else
            widened.Should().ContainSingle().Which.Should().Contain(expected);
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
