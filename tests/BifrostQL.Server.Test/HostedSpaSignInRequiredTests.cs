using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// The HostedSpa sample asks for a sign-in for everything but its widgets. A caller with no
/// login cookie reads <c>widgets</c>, writes nothing, and is shown no other table. Every
/// signed-in caller, one without a role included, has the operational tables.
/// Every fact drives the real sample host through its own <c>/graphql</c> door.
/// </summary>
public sealed class HostedSpaSignInRequiredTests
{
    /// <summary>Every table the sample serves but <c>widgets</c>, with its key column.</summary>
    public static readonly TheoryData<string, string> ClosedTables = new()
    {
        { "app_users", "user_id" },
        { "audit_log", "audit_id" },
        { "dues_invoices", "invoice_id" },
        { "dues_payments", "payment_id" },
        { "event_attendance", "attendance_id" },
        { "events", "event_id" },
        { "member_memberships", "member_membership_id" },
        { "members", "member_id" },
        { "membership_plans", "plan_id" },
    };

    private static readonly IReadOnlyDictionary<string, string> Inserts = new Dictionary<string, string>
    {
        ["app_users"] = "tenant_id: 1, email: \"new@example.com\", display_name: \"New\", is_active: 1, created_at: \"2025-01-01\"",
        ["audit_log"] = "tenant_id: 1, action: \"note\", entity_type: \"member\", entity_id: \"1\", created_at: \"2025-01-01\"",
        ["dues_invoices"] = "tenant_id: 1, member_id: 1, amount_cents: 1, issued_on: \"2025-01-01\", due_on: \"2025-01-01\", status: \"open\"",
        ["dues_payments"] = "tenant_id: 1, invoice_id: 1, paid_on: \"2025-01-01\", method: \"cash\", amount_cents: 1",
        ["event_attendance"] = "tenant_id: 1, event_id: 1, member_id: 2, checked_in_at: \"2025-01-01\"",
        ["events"] = "tenant_id: 1, title: \"New\", status: \"draft\", starts_at: \"2025-01-01\", created_at: \"2025-01-01\"",
        ["member_memberships"] = "tenant_id: 1, member_id: 1, plan_id: 1, start_date: \"2025-01-01\", status: \"active\"",
        ["members"] = "tenant_id: 1, first_name: \"New\", last_name: \"Member\", status: \"pending\", joined_on: \"2025-01-01\"",
        ["membership_plans"] = "tenant_id: 1, name: \"New\", billing_period: \"annual\", price_cents: 1, is_active: 1",
        ["widgets"] = "name: \"New\", color: \"red\"",
    };

    [Theory]
    [MemberData(nameof(ClosedTables))]
    public async Task Table_WithoutASignIn_IsNotRead(string table, string key)
    {
        await using var factory = new HostedSpaPolicyTests.PolicyFactory();
        var client = factory.CreateClient();
        var other = Inserts[table][..Inserts[table].IndexOf(':')];

        var queries = new[]
        {
            $"{{ {table} {{ total data {{ {key} }} }} }}",
            $"{{ {table}(filter: {{ {key}: {{ _eq: 1 }} }}) {{ data {{ {key} }} }} }}",
            $"{{ {table}Aggregate(groupBy: [{key}]) {{ {key} _count }} }}",
            $"{{ {table}Pivot(rowKeys: [{key}], pivotColumn: {other}, valueColumn: {key}, aggregate: count) }}",
        };
        foreach (var query in queries)
            await AssertRefusedAsync(client, query);

        // Control: the same queries answer a caller the policy admits.
        await HostedSpaLogins.SignInAsync(client, HostedSpaLogins.Admin);
        foreach (var query in queries)
            (await GraphQlAsync(client, query)).TryGetProperty("errors", out _).Should().BeFalse($"`{query}` is a valid query");
    }

    [Theory]
    [MemberData(nameof(ClosedTables))]
    public async Task Table_WithoutASignIn_IsNotWritten(string table, string key)
    {
        await using var factory = new HostedSpaPolicyTests.PolicyFactory();
        var client = factory.CreateClient();
        await AssertNoWriteAsync(factory, client, table, key);
    }

    [Fact]
    public async Task Widgets_WithoutASignIn_AreReadAndNotWritten()
    {
        await using var factory = new HostedSpaPolicyTests.PolicyFactory();
        var client = factory.CreateClient();

        var root = await GraphQlAsync(client, "{ widgets { data { name } } }");
        root.TryGetProperty("errors", out _).Should().BeFalse();
        root.GetProperty("data").GetProperty("widgets").GetProperty("data").GetArrayLength().Should().Be(3);

        await AssertNoWriteAsync(factory, client, "widgets", "id");
    }

    [Fact]
    public async Task Discovery_WithoutASignIn_ShowsOnlyWidgets()
    {
        await using var factory = new HostedSpaPolicyTests.PolicyFactory();
        var client = factory.CreateClient();

        var data = (await GraphQlAsync(client,
            "{ _dbSchema { graphQlName allowedActions } _grants __type(name: \"widgets\") { fields { name } } }"))
            .GetProperty("data");

        var table = data.GetProperty("_dbSchema").EnumerateArray().Should().ContainSingle().Subject;
        table.GetProperty("graphQlName").GetString().Should().Be("widgets");
        Strings(table.GetProperty("allowedActions")).Should().Equal("read");
        Strings(data.GetProperty("_grants")).Should().BeEmpty();
        data.GetProperty("__type").GetProperty("fields").EnumerateArray()
            .Select(field => field.GetProperty("name").GetString()!)
            .Should().NotContain(name => Inserts.ContainsKey(name), "no row of a widget leads to another table");
    }

    /// <summary>What each signed-in caller may do, table by table; the same with and without a role.</summary>
    [Theory]
    [InlineData("", false, false, false)]
    [InlineData("member", false, false, false)]
    [InlineData("finance", false, false, true)]
    [InlineData("officer", true, true, false)]
    [InlineData("admin", true, true, true)]
    public async Task SignedInCaller_HasTheOperationalTables(string role, bool deletesEvents, bool updatesUsers, bool deletesDues)
    {
        await using var factory = new HostedSpaPolicyTests.PolicyFactory();
        var client = factory.CreateClient();
        await HostedSpaLogins.SignInAsync(client, HostedSpaLogins.ByRole(role));

        var root = await GraphQlAsync(client, "{ _dbSchema { graphQlName allowedActions } }");
        var actions = root.GetProperty("data").GetProperty("_dbSchema").EnumerateArray()
            .Where(table => Inserts.ContainsKey(table.GetProperty("graphQlName").GetString()!))
            .ToDictionary(
                table => table.GetProperty("graphQlName").GetString()!,
                table => string.Join(",", Strings(table.GetProperty("allowedActions"))));

        const string all = "read,create,update,delete";
        var expected = new Dictionary<string, string>
        {
            ["app_users"] = updatesUsers ? "read,update" : "read",
            ["audit_log"] = "read,create",
            ["dues_invoices"] = deletesDues ? all : "read,create,update",
            ["dues_payments"] = deletesDues ? all : "read,create,update",
            ["event_attendance"] = all,
            ["events"] = deletesEvents ? all : "read,create,update",
            ["member_memberships"] = all,
            ["members"] = all,
            ["membership_plans"] = all,
            ["widgets"] = "read",
        };
        actions.Should().BeEquivalentTo(expected);

        foreach (var (table, allowed) in expected)
        {
            var read = await GraphQlAsync(client, $"{{ {table} {{ total }} }}");
            read.TryGetProperty("errors", out _).Should().BeFalse($"{table} is read by a signed-in caller");

            // amount_cents asks for dues.manage, which HostedSpaPolicyTests covers.
            if (!allowed.Contains("create", StringComparison.Ordinal) || table == "dues_payments")
                continue;
            var insert = await GraphQlAsync(client, $"mutation {{ {table}(insert: {{ {Inserts[table]} }}) }}");
            insert.TryGetProperty("errors", out var errors).Should().BeFalse($"{table} takes a row from a signed-in caller: {errors}");
        }

        var update = await GraphQlAsync(client,
            "mutation { dues_invoices(update: { invoice_id: 1, status: \"void\" }) membership_plans(delete: { plan_id: 2 }) }");
        update.TryGetProperty("errors", out _).Should().BeFalse();
        factory.Dump().Should().Contain("|void|");
    }

    /// <summary>A second club's rows are not read, changed or deleted, and a write cannot name its tenant.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("officer")]
    [InlineData("admin")]
    public async Task SignedInCaller_KeepsToItsOwnClub(string role)
    {
        await using var factory = new HostedSpaPolicyTests.PolicyFactory();
        var client = factory.CreateClient();
        factory.Run(
            """
            INSERT INTO tenants (tenant_id, name, slug) VALUES (2, 'Hilltop Tennis Club', 'hilltop-tennis');
            INSERT INTO app_users (user_id, tenant_id, email, display_name) VALUES (90, 2, 'pat@hilltop.example', 'Pat');
            INSERT INTO members (member_id, tenant_id, first_name, last_name) VALUES (90, 2, 'Pat', 'Hill');
            INSERT INTO membership_plans (plan_id, tenant_id, name) VALUES (90, 2, 'Hilltop');
            INSERT INTO member_memberships (member_membership_id, tenant_id, member_id, plan_id, start_date) VALUES (90, 2, 90, 90, '2025-01-01');
            INSERT INTO dues_invoices (invoice_id, tenant_id, member_id, amount_cents, issued_on, due_on) VALUES (90, 2, 90, 100, '2025-01-01', '2025-02-01');
            INSERT INTO dues_payments (payment_id, tenant_id, invoice_id, amount_cents, paid_on, method) VALUES (90, 2, 90, 100, '2025-01-01', 'cash');
            INSERT INTO events (event_id, tenant_id, title, starts_at) VALUES (90, 2, 'Hilltop Day', '2025-01-01');
            INSERT INTO event_attendance (attendance_id, tenant_id, event_id, member_id) VALUES (90, 2, 90, 90);
            INSERT INTO audit_log (audit_id, tenant_id, action, entity_type, entity_id) VALUES (90, 2, 'note', 'member', '90');
            """);
        await HostedSpaLogins.SignInAsync(client, HostedSpaLogins.ByRole(role));

        foreach (var row in ClosedTables)
        {
            var (table, key) = row.Data;
            var read = await GraphQlAsync(client, $"{{ {table}(filter: {{ {key}: {{ _eq: 90 }} }}) {{ total data {{ {key} }} }} }}");
            read.GetProperty("data").GetProperty(table).GetProperty("data").GetArrayLength()
                .Should().Be(0, $"{table} row 90 belongs to the other club");
        }

        var club = OtherClub(factory);
        await GraphQlAsync(client, "mutation { membership_plans(update: { plan_id: 90, name: \"Changed\" }) }");
        await GraphQlAsync(client, "mutation { membership_plans(delete: { plan_id: 90 }) }");
        await GraphQlAsync(client, "mutation { membership_plans(insert: { tenant_id: 2, name: \"Planted\", billing_period: \"annual\", price_cents: 1, is_active: 1 }) }");
        OtherClub(factory).Should().Equal(club);

        static string[] OtherClub(HostedSpaPolicyTests.PolicyFactory factory) => factory.Dump().Split('\n')
            .Where(line => line.StartsWith("membership_plans|", StringComparison.Ordinal) && line.Split('|')[2] == "2")
            .ToArray();
    }

    /// <summary>The list of clubs is hidden: no login, the admin role included, reads or writes it through the API.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("officer")]
    [InlineData("admin")]
    public async Task Tenants_AreNotServed(string role)
    {
        await using var factory = new HostedSpaPolicyTests.PolicyFactory();
        var client = factory.CreateClient();
        factory.Run("INSERT INTO tenants (tenant_id, name, slug) VALUES (2, 'Hilltop Tennis Club', 'hilltop-tennis');");
        await HostedSpaLogins.SignInAsync(client, HostedSpaLogins.ByRole(role));
        var before = factory.Dump();

        using var scope = new AssertionScope();
        var read = await GraphQlAsync(client, "{ tenants { data { tenant_id name } } }");
        read.GetRawText().Should().NotContain("Hilltop");

        foreach (var write in new[]
        {
            "update: { tenant_id: 2, name: \"Changed\" }",
            "insert: { name: \"New\", slug: \"new\", plan: \"standard\", is_active: 1, created_at: \"2025-01-01\" }",
            "delete: { tenant_id: 2 }",
        })
        {
            await GraphQlAsync(client, $"mutation {{ tenants({write}) }}");
            (factory.Dump() == before).Should().BeTrue($"`{write}` changes nothing");
        }
    }

    [Fact]
    public async Task NewMember_WithoutAStatus_StartsPending()
    {
        await using var factory = new HostedSpaPolicyTests.PolicyFactory();
        var client = factory.CreateClient();
        await HostedSpaLogins.SignInAsync(client, HostedSpaLogins.Officer);

        var insert = await GraphQlAsync(client,
            "mutation { members(insert: { tenant_id: 1, first_name: \"New\", last_name: \"Member\", joined_on: \"2025-01-01\" }) }");
        insert.TryGetProperty("errors", out var errors).Should().BeFalse($"{errors}");

        var read = await GraphQlAsync(client, "{ members(filter: { first_name: { _eq: \"New\" } }) { data { status } } }");
        read.GetProperty("data").GetProperty("members").GetProperty("data")[0].GetProperty("status").GetString()
            .Should().Be("pending");
    }

    private static async Task AssertNoWriteAsync(
        HostedSpaPolicyTests.PolicyFactory factory, HttpClient client, string table, string key)
    {
        var before = factory.Dump();
        var row = Inserts[table];
        var first = row[..row.IndexOf(", ", StringComparison.Ordinal)];

        foreach (var mutation in new[]
                 {
                     $"mutation {{ {table}(insert: {{ {row} }}) }}",
                     $"mutation {{ {table}(update: {{ {key}: 1, {first} }}) }}",
                     $"mutation {{ {table}(upsert: {{ {key}: 1, {row} }}) }}",
                     $"mutation {{ {table}(delete: {{ {key}: 1 }}) }}",
                     $"mutation {{ {table}_batch(actions: [{{ insert: {{ {row} }} }}]) }}",
                     $"mutation {{ {table}_batch(actions: [{{ update: {{ {key}: 1, {first} }} }}]) }}",
                     $"mutation {{ {table}_batch(actions: [{{ delete: {{ {key}: 1 }} }}]) }}",
                 })
        {
            await AssertRefusedAsync(client, mutation);
        }

        factory.Dump().Should().Be(before, "a refused write changes no row of any table");
    }

    private static async Task AssertRefusedAsync(HttpClient client, string document)
    {
        var root = await GraphQlAsync(client, document);
        root.TryGetProperty("errors", out var errors).Should().BeTrue($"`{document}` needs a sign-in");
        errors.EnumerateArray()
            .Select(error => error.TryGetProperty("extensions", out var extensions)
                && extensions.TryGetProperty("code", out var code)
                    ? code.GetString()
                    : error.GetProperty("message").GetString())
            .Should().OnlyContain(code => code == "ACCESS_DENIED", $"the policy is what refuses `{document}`");
    }

    private static string[] Strings(JsonElement array) =>
        array.EnumerateArray().Select(item => item.GetString()!).ToArray();

    private static async Task<JsonElement> GraphQlAsync(HttpClient client, string query)
    {
        var response = await client.PostAsJsonAsync("/graphql", new { query });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }
}
