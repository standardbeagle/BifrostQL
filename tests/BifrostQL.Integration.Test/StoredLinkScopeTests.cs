using FluentAssertions;
using Npgsql;
using BifrostQL.Integration.Test.Infrastructure;
using Host = BifrostQL.Integration.Test.WriteScopeIntegrationTests.Host;
using Caller = BifrostQL.Integration.Test.WriteScopeIntegrationTests.Caller;

namespace BifrostQL.Integration.Test;

/// <summary>The stored half of a composite foreign key is read under the scope on the write.</summary>
public sealed class StoredLinkScopeTests
{
    private const string Ddl =
        """
        CREATE TABLE people (subject text PRIMARY KEY, email text NOT NULL, account_id text NOT NULL, role text NOT NULL);
        INSERT INTO people VALUES ('ann', 'ann@example.com', 'acct-a', 'member');
        CREATE TABLE slots (account_id text NOT NULL, day int NOT NULL, slot int NOT NULL, PRIMARY KEY (day, slot));
        INSERT INTO slots VALUES ('acct-a', 1, 1), ('acct-a', 1, 2), ('acct-b', 1, 3);
        CREATE TABLE rooms (id int PRIMARY KEY, account_id text NOT NULL);
        INSERT INTO rooms VALUES (1, 'acct-a');
        CREATE TABLE shifts (id int PRIMARY KEY, account_id text NOT NULL, owner text NOT NULL, day int NOT NULL, slot int NOT NULL, deleted_at timestamptz NULL,
          room int NULL REFERENCES rooms(id),
          FOREIGN KEY (day, slot) REFERENCES slots(day, slot));
        INSERT INTO shifts VALUES (1, 'acct-a', 'ann', 1, 1), (2, 'acct-a', 'bob', 1, 1), (3, 'acct-a', 'ann', 1, 1);
        UPDATE shifts SET deleted_at = now() WHERE id = 3;
        CREATE FUNCTION public.sign_in_context(p_subject text, p_email text)
        RETURNS TABLE (tenant_id text, roles text[], person text) LANGUAGE sql STABLE AS $fn$
          SELECT p.account_id, ARRAY[p.role], p.subject FROM people p WHERE p.subject = p_subject AND p.email = p_email
        $fn$;
        """;

    private static Task<Host> StartAsync() => Host.StartPostgresAsync(Ddl, new[]
    {
        ":root { user-context-function: public.sign_in_context }",
        "public.slots { tenant-filter: account_id }",
        "public.rooms { tenant-filter: account_id }",
        "public.shifts { tenant-filter: account_id; soft-delete: deleted_at; policy-actions: read, create, update, delete; policy-row-scope: owner = {person} }",
    });

    /// <summary>
    /// A partial update of a two-column foreign key completes it from the stored row. A row the
    /// caller cannot reach (row scope, soft delete) lends it nothing: the write answers as it does
    /// for a key that does not exist, whether or not the completed reference would be allowed.
    /// </summary>
    [SkippableTheory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task APartialForeignKey_IsCompletedOnlyFromARowTheCallerReaches(int id)
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await StartAsync();
        async Task<string> Run(string query) =>
            (await host.QueryAsync(query, new Caller("ann", "ann@example.com"))).Body.RootElement.GetRawText();
        Task<string> Update(int row, int slot) => Run($"mutation {{ shifts(update: {{ id: {row}, slot: {slot} }}) }}");

        (await Run("{ shifts { data { id } } }")).Should().Contain("[{\"id\":1}]");
        foreach (var slot in new[] { 2, 3, 9 })
            (await Update(id, slot)).Equals(await Update(999, slot), StringComparison.Ordinal).Should().BeTrue($"slot {slot}");

        (await Update(1, 9)).Should().Contain("ACCESS_DENIED", "the caller's own row is still judged");
        (await Update(1, 2)).Should().NotContain("errors");
    }

    /// <summary>
    /// The row comes into the caller's reach after the check read nothing and before the update
    /// runs. The check never judged its reference, so the update must not store one.
    /// </summary>
    [SkippableFact]
    public async Task ARowThatComesIntoReachDuringTheWrite_KeepsItsReference()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await StartAsync();
        await using var other = new NpgsqlConnection(host.ConnectionString);
        await other.OpenAsync();
        await using var tx = await other.BeginTransactionAsync();
        await using (var handOver = new NpgsqlCommand(
                         "SELECT 1 FROM rooms WHERE id = 1 FOR UPDATE; UPDATE shifts SET owner = 'ann' WHERE id = 2", other, tx))
            await handOver.ExecuteNonQueryAsync();

        // The room's check waits for the other transaction, after the shift was read.
        var write = host.QueryAsync("mutation { shifts(update: { id: 2, room: 1, slot: 3 }) }", new Caller("ann", "ann@example.com"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (await ScalarAsync(host, "SELECT COUNT(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") == 0)
        {
            write.IsCompleted.Should().BeFalse("the write must wait for the room");
            await Task.Delay(20, deadline.Token);
        }
        await tx.CommitAsync();

        (await write.WaitAsync(TimeSpan.FromSeconds(30))).Body.RootElement.GetRawText().Should().NotContain("errors");
        (await ScalarAsync(host, "SELECT slot FROM shifts WHERE id = 2 AND owner = 'ann'")).Should().Be(1);
    }

    private static async Task<long> ScalarAsync(Host host, string sql)
    {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
