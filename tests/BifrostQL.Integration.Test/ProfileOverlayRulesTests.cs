using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Ngsql;
using BifrostQL.SqlServer;
using BifrostQL.TestDb;
using FluentAssertions;
using FluentAssertions.Execution;

namespace BifrostQL.Integration.Test;

/// <summary>
/// Which keys a profile's metadata overlay may set over the base rules, on models read from
/// PostgreSQL and SQL Server: presentation and declared tightenings load, any other difference
/// stops the load with the profile, the key and <c>allowWidening</c> named, and
/// <c>allowWidening</c> loads it. The per-key cases of the policy, tenant and soft-delete rules
/// are in <c>ProfileOverlayGuardTests</c> (SQLite).
/// </summary>
public sealed class ProfileOverlayRulesTests
{
    private const string PgDdl =
        """
        CREATE TABLE orders (id INT PRIMARY KEY, status TEXT NULL, version INT NOT NULL,
          created_by TEXT NULL, updated_by TEXT NULL, card TEXT NULL);
        CREATE TABLE notes (id INT PRIMARY KEY, body TEXT NULL);
        CREATE TABLE change_history (id BIGSERIAL PRIMARY KEY, entity TEXT NOT NULL, entity_id JSONB NOT NULL,
          op TEXT NOT NULL, actor TEXT NULL, changed_at TIMESTAMPTZ NOT NULL DEFAULT now(),
          before JSONB NULL, after JSONB NULL, changed_columns JSONB NULL);
        """;

    private const string SqlDdl =
        """
        CREATE TABLE dbo.orders (id INT PRIMARY KEY, status NVARCHAR(20) NULL, version INT NOT NULL,
          created_by NVARCHAR(50) NULL, updated_by NVARCHAR(50) NULL, card NVARCHAR(400) NULL);
        CREATE TABLE dbo.notes (id INT PRIMARY KEY, body NVARCHAR(400) NULL);
        CREATE TABLE dbo.change_history (id BIGINT IDENTITY PRIMARY KEY, entity NVARCHAR(200) NOT NULL,
          entity_id NVARCHAR(400) NOT NULL, op NVARCHAR(20) NOT NULL, actor NVARCHAR(200) NULL,
          changed_at DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(), [before] NVARCHAR(MAX) NULL,
          [after] NVARCHAR(MAX) NULL, changed_columns NVARCHAR(MAX) NULL);
        """;

    private static string[] Base(string schema) => new[]
    {
        $":root {{ user-audit-key: user_id; history-table: {schema}.change_history; max-query-rows: 500; " +
        "storage: `bucket:files;provider:local` }",
        $"{schema}.orders {{ history: enabled }}",
        $"{schema}.orders.updated_by {{ populate: updated-by }}",
        $"{schema}.orders.card {{ encrypt: aes-256-gcm; key-ref: config:cards; mask: last4 }}",
        $"{schema}.notes.body {{ read-requires: }}",
        $"{schema}.notes {{ approval: enabled; approver-role: manager; self-approve: false }}",
    };

    // {s} is the engine's schema. One case per family of keys; an x- key stands for the ones
    // nothing in the library knows.
    private static readonly (string Overlay, string Key)[] Refused =
    {
        (":root { user-audit-key: display_name }", "user-audit-key"),
        ("{s}.orders.updated_by { populate: created-by }", "populate"),
        ("{s}.orders { history: delete }", "history"),
        ("{s}.orders { history-columns: status }", "history-columns"),
        ("{s}.notes { approver-role: staff }", "approver-role"),
        ("{s}.notes { self-approve: true }", "self-approve"),
        ("{s}.orders.card { unmask-role: staff }", "unmask-role"),
        ("{s}.orders.card { key-ref: config:other }", "key-ref"),
        ("{s}.orders { soft-delete: created_by }", "soft-delete"),
        ("{s}.notes.body { read-requires: staff }", "read-requires"),
        (":root { raw-sql: enabled }", "raw-sql"),
        (":root { max-query-rows: 5000 }", "max-query-rows"),
        (":root { storage: `bucket:elsewhere;provider:local` }", "storage"),
        (":root { db-error-passthrough: P0001 }", "db-error-passthrough"),
        ("{s}.notes { x-host-rule: off }", "x-host-rule"),
    };

    private static readonly string[] Accepted =
    {
        "{s}.orders.status { label: State; description: Where the order stands }",
        "{s}.orders.status { visibility: hidden }",
        "{s}.orders { policy-actions: read }",
        "{s}.orders { concurrency-token: version }",
        "{s}.orders { chat-connector: explore }",
        // The base's own value, said again.
        "{s}.orders.updated_by { populate: updated-by }",
    };

    [Theory]
    [InlineData(TestEngine.Postgres)]
    [InlineData(TestEngine.SqlServer)]
    public async Task An_overlay_loads_only_the_changes_a_profile_may_make(TestEngine engine)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        await using var database = await TestDatabases.CreateAsync(engine, "profile_overlay");
        await database.ExecuteAsync(engine == TestEngine.Postgres ? PgDdl : SqlDdl);
        IDbConnFactory factory = engine == TestEngine.Postgres
            ? new PostgresDbConnFactory(database.ConnectionString)
            : new SqlServerDbConnFactory(database.ConnectionString);
        var schema = engine == TestEngine.Postgres ? "public" : "dbo";
        var baseRules = Base(schema);
        var loader = new DbModelLoader(factory, new MetadataLoader(baseRules));
        var read = await loader.ReadAsync();

        ProfileModelCache Cache(string overlay, bool allowWidening)
        {
            var registry = new BifrostProfileRegistry();
            registry.Add(new BifrostProfile
            {
                Name = "partner", Modules = Array.Empty<string>(), AllowWidening = allowWidening,
                Metadata = new[] { overlay.Replace("{s}", schema) },
            });
            return new ProfileModelCache(loader, read, baseRules, null, registry);
        }

        using var scope = new AssertionScope();
        foreach (var (overlay, key) in Refused)
        {
            var strict = Cache(overlay, allowWidening: false);
            foreach (var load in new Action[] { () => strict.GetFor("partner"), strict.ValidateOverlays })
                load.Should().Throw<ProfileOverlayWideningException>(overlay)
                    .WithMessage($"*'partner'*'{key}' changes*allowWidening: true*", overlay);
            Cache(overlay, allowWidening: true).Invoking(c => c.GetFor("partner")).Should().NotThrow(overlay);
        }
        foreach (var overlay in Accepted)
            Cache(overlay, allowWidening: false).Invoking(c => c.GetFor("partner")).Should().NotThrow(overlay);
    }
}
