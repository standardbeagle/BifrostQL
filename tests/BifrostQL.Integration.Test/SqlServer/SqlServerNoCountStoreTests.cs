using System.Reflection;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Core.Modules.Connectors;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.SavedObjects;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.Model;
using BifrostQL.Server.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace BifrostQL.Integration.Test.SqlServer;

/// <summary>
/// The stores that decide by the rows their own UPDATE or DELETE changed, on a server where every
/// connection opens with <c>SET NOCOUNT ON</c> (#206).
/// </summary>
public sealed class SqlServerNoCountStoreTests : IAsyncLifetime
{
    private const string Owner = SavedObjectOwner.Anonymous;
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private TestDatabase? _db;
    private NoCountSqlServerFactory _factory = null!;

    public async ValueTask InitializeAsync()
    {
        if (!SqlServerGraphQlHost.IsConfigured)
            return;
        _db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "nocount stores");
        _factory = new NoCountSqlServerFactory(_db.ConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
            await _db.DisposeAsync();
    }

    [Fact]
    public async Task Saved_objects_take_the_current_version_and_refuse_a_lost_race()
    {
        Assert.SkipWhen(_db is null, SqlServerGraphQlHost.SkipReason);
        var store = new DbSavedObjectStore(_factory);
        var created = await store.PutAsync(Owner, Saved("first", 0));
        var updated = await store.PutAsync(Owner, Saved("second", created.Version));
        updated.Version.Should().Be(created.Version + 1);

        // Another writer gets in between the read of the version and the write (its own connections).
        var connections = 0;
        _factory.BeforeConnection = () =>
        {
            if (++connections == 2)
                _db!.ExecuteAsync($"UPDATE {DbSavedObjectStore.DefaultTableName} SET name = N'other', version = 9").GetAwaiter().GetResult();
        };
        var late = async () => await store.PutAsync(Owner, Saved("late", updated.Version));
        await late.Should().ThrowAsync<SavedObjectVersionConflictException>();
        connections.Should().BeGreaterThan(1, "control: the write was tried");
        (await store.GetAsync(Owner, SavedObjectType.Query, "one"))!.Name.Should().Be("other");
    }

    [Fact]
    public async Task Local_sign_in_state_counts_failures_and_revokes_sessions()
    {
        Assert.SkipWhen(_db is null, SqlServerGraphQlHost.SkipReason);
        var store = new DbLocalAuthStateStore(_factory);
        var until = Now.AddMinutes(30);
        await store.RecordFailedLoginAsync("u-1", Now, 3, until, default);
        await store.RecordFailedLoginAsync("u-1", Now, 3, until, default);
        (await store.GetLockoutAsync("u-1", default)).FailedCount.Should().Be(2);
        (await store.RecordFailedLoginAsync("u-1", Now, 3, until, default)).LockedNow.Should().BeTrue();
        (await store.ClearExpiredLockoutAsync("u-1", Now, default)).Should().BeFalse();
        (await store.ClearExpiredLockoutAsync("u-1", until.AddMinutes(1), default)).Should().BeTrue();

        await store.CreateSessionAsync(new LocalSession("hash", "u-1", Now, Now, Now.AddHours(1), null, null, null, "stamp"), default);
        (await store.RevokeSessionAsync("other", Now, "sign out", default)).Should().BeFalse();
        (await store.RevokeSessionAsync("hash", Now, "sign out", default)).Should().BeTrue();
        (await store.RevokeSessionAsync("hash", Now, "sign out", default)).Should().BeFalse("it is revoked already");
    }

    [Fact]
    public async Task An_upgraded_password_hash_gives_the_session_its_stamp()
    {
        Assert.SkipWhen(_db is null, SqlServerGraphQlHost.SkipReason);
        var weak = new PasswordHasher<string>(Options.Create(new PasswordHasherOptions { CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV2 }));
        await _db!.ExecuteAsync($"""
            CREATE TABLE app_users (id NVARCHAR(20) PRIMARY KEY, email NVARCHAR(100) NOT NULL, password_hash NVARCHAR(400) NOT NULL,
                display_name NVARCHAR(100) NULL, tenant_id NVARCHAR(20) NULL, roles NVARCHAR(100) NULL);
            INSERT INTO app_users (id, email, password_hash) VALUES (N'u-1', N'a@example.com', N'{weak.HashPassword("a@example.com", "secret")}');
            """);
        var store = new LocalUserStore(_factory, new LocalAuthOptions());
        var login = await store.VerifyCredentialsAsync("a@example.com", "secret");
        login.Succeeded.Should().BeTrue();

        // Internal: the login endpoint calls it once its lockout check has passed.
        var upgrade = typeof(LocalUserStore).GetMethod("UpgradePasswordHashAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var account = await (Task<LocalAccountState>)upgrade.Invoke(store, new object[] { login, "a@example.com", "secret", CancellationToken.None })!;

        var stored = await store.FindAccountByIdAsync("u-1");
        account.CredentialStamp.Should().Be(stored!.State.CredentialStamp).And.NotBe(login.Account!.CredentialStamp);
    }

    [Fact]
    public async Task Refreshed_connection_tokens_are_reported_written_once()
    {
        Assert.SkipWhen(_db is null, SqlServerGraphQlHost.SkipReason);
        await _db!.ExecuteAsync("""
            CREATE TABLE connections (id INT PRIMARY KEY, access_token NVARCHAR(100) NULL, refresh_token NVARCHAR(100) NULL);
            INSERT INTO connections VALUES (1, N'old', N'r-1');
            """);
        var store = ConnectionStore.For(await ModelAsync(), _factory, "dbo.connections", null);
        var from = (await store.ReadAsync("1", default))!;
        (await store.WriteTokensAsync("1", from, "new", "r-2", null, default)).Should().BeTrue();
        (await store.WriteTokensAsync("1", from, "late", "r-3", null, default)).Should().BeFalse("another refresh replaced the token");
        (await store.ReadAsync("1", default))!.AccessToken.Should().Be("new");
    }

    [Fact]
    public async Task Requeueing_answers_the_events_it_requeued()
    {
        Assert.SkipWhen(_db is null, SqlServerGraphQlHost.SkipReason);
        await _db!.ExecuteAsync("""
            CREATE TABLE widgets (id INT PRIMARY KEY, name NVARCHAR(64) NOT NULL);
            CREATE TABLE __outbox (id BIGINT IDENTITY(1,1) PRIMARY KEY, aggregate NVARCHAR(256) NOT NULL, op NVARCHAR(16) NOT NULL,
                payload NVARCHAR(MAX) NOT NULL, tenant NVARCHAR(128) NULL, created_at DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                dispatched_at DATETIME2 NULL, attempts INT NOT NULL DEFAULT 0, dead BIT NOT NULL DEFAULT 0);
            INSERT INTO __outbox (aggregate, op, payload, dead) VALUES (N'dbo.widgets', N'insert', N'{}', 1), (N'dbo.widgets', N'insert', N'{}', 1), (N'dbo.widgets', N'insert', N'{}', 0);
            """);
        var model = await ModelAsync("dbo.widgets { emit-events: insert }", ":root { outbox-table: dbo.__outbox }");
        (await OutboxRequeue.RequeueAsync(model, _factory, null, default)).Should().Be(2);
        (await OutboxRequeue.RequeueAsync(model, _factory, null, default)).Should().Be(0);
    }

    [Fact]
    public async Task A_pending_change_is_decided_once()
    {
        Assert.SkipWhen(_db is null, SqlServerGraphQlHost.SkipReason);
        await _db!.ExecuteAsync("""
            CREATE TABLE pending_changes (id BIGINT IDENTITY(1,1) PRIMARY KEY, [table] NVARCHAR(256) NOT NULL, op NVARCHAR(16) NOT NULL,
                intended_payload NVARCHAR(MAX) NOT NULL, requester NVARCHAR(128) NOT NULL, tenant NVARCHAR(128) NULL,
                requester_context NVARCHAR(MAX) NULL, state NVARCHAR(16) NOT NULL, approver NVARCHAR(128) NULL,
                decided_at DATETIME2 NULL, reason NVARCHAR(MAX) NULL);
            INSERT INTO pending_changes ([table], op, intended_payload, requester, state) VALUES (N'dbo.orders', N'insert', N'{}', N'u-1', N'pending');
            """);
        var approvals = new ApprovalDecisionService(await ModelAsync(), _factory, new NoMutations());
        await approvals.ExpireAsync(1, "too late");
        var again = async () => await approvals.ExpireAsync(1, "too late");
        await again.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*already been decided*");
    }

    private Task<IDbModel> ModelAsync(params string[] metadata) => new DbModelLoader(_factory, new MetadataLoader(metadata)).LoadAsync();

    private static SavedObject Saved(string name, int version) => new()
    {
        Id = "one", Type = SavedObjectType.Query, Name = name, Version = version,
        Definition = JsonSerializer.SerializeToElement(new { }),
    };

    // An expiry replays nothing.
    private sealed class NoMutations : IMutationIntentExecutor
    {
        public Task<MutationIntentResult> ExecuteAsync(MutationIntent intent, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MutationBatchIntentResult> ExecuteBatchAsync(MutationBatchIntent intent, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
