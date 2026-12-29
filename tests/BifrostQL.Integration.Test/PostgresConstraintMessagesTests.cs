using System.Text.Json;
using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.Server;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Integration.Test;

/// <summary>
/// <c>constraint-messages</c> on PostgreSQL, behind the production host: a write the database
/// refuses on a listed constraint answers with the operator's sentence, keeps its code and
/// <c>extensions.constraint</c>, and adds <c>extensions.columns</c> (GraphQL field names). One
/// fact per constraint kind (unique, foreign key, check, exclusion), plus an unlisted control, a
/// host mapper that wins, and a batch.
///
/// <para><c>rooms."room-no"</c> surfaces as the GraphQL field <c>room_no</c>: the metadata names the
/// database column and the wire carries the field name.</para>
/// </summary>
public sealed class PostgresConstraintMessagesTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE EXTENSION IF NOT EXISTS btree_gist;
        CREATE TABLE clients (
            id INT PRIMARY KEY,
            name TEXT NOT NULL CONSTRAINT clients_name_unique UNIQUE,
            email TEXT NOT NULL CONSTRAINT clients_email_unique UNIQUE,
            code TEXT NULL CONSTRAINT clients_code_unique UNIQUE);
        CREATE TABLE projects (
            id INT PRIMARY KEY,
            client_id INT NOT NULL CONSTRAINT projects_client_fk REFERENCES clients (id),
            budget INT NOT NULL CONSTRAINT projects_budget_positive CHECK (budget > 0));
        CREATE TABLE rooms (
            id INT PRIMARY KEY,
            "room-no" INT NOT NULL,
            CONSTRAINT rooms_one_booking EXCLUDE USING gist ("room-no" WITH =));
        INSERT INTO clients VALUES (1, 'Acme', 'ops@acme.test', 'A1'), (2, 'Idle', 'idle@idle.test', NULL);
        INSERT INTO projects VALUES (10, 1, 100);
        INSERT INTO rooms VALUES (1, 101);
        """;

    private const string HasProjects = "This client still has projects. Archive it instead.";
    private const string EmailTaken = "Another client already uses this email.";
    private const string BudgetPositive = "The budget must be more than zero.";
    private const string RoomBooked = "That room is already booked.";

    private static readonly string[] Metadata =
    {
        $"public.clients {{ constraint-messages: projects_client_fk = {HasProjects} | clients_email_unique[email] = {EmailTaken} | clients_name_unique[name] = Operator sentence the mapper overrides. }}",
        $"public.projects {{ constraint-messages: projects_budget_positive[budget] = {BudgetPositive} }}",
        $"public.rooms {{ constraint-messages: rooms_one_booking[room-no] = {RoomBooked} }}",
    };

    private PostgresGraphQlHost? _host;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync(
            "constraint_messages", Ddl, Metadata,
            services: s => s.AddBifrostDatabaseErrorMapper<NameMapper>());
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [Fact]
    public async Task Unique_AnswersTheSentence_UnderItsField()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var error = PostgresGraphQlHost.FirstError(await _host!.PostAsync(
            """mutation { clients(insert: { id: 3, name: "New", email: "ops@acme.test" }) }"""));

        AssertWorded(error, EmailTaken, BifrostExecutionError.ConflictCode, "clients_email_unique", "email");
    }

    [Fact]
    public async Task ForeignKey_OnDelete_AnswersTheSentence_WithNoColumns()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var error = PostgresGraphQlHost.FirstError(await _host!.PostAsync("""mutation { clients(delete: { id: 1 }) }"""));

        AssertWorded(error, HasProjects, BifrostExecutionError.ForeignKeyViolationCode, "projects_client_fk");
        error.GetProperty("extensions").TryGetProperty("columns", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Check_AnswersTheSentence_UnderItsField()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var error = PostgresGraphQlHost.FirstError(await _host!.PostAsync(
            """mutation { projects(insert: { id: 11, client_id: 2, budget: -5 }) }"""));

        AssertWorded(error, BudgetPositive, BifrostExecutionError.CheckViolationCode, "projects_budget_positive", "budget");
    }

    [Fact]
    public async Task Exclusion_AnswersTheSentence_UnderTheGraphQlFieldName()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var error = PostgresGraphQlHost.FirstError(await _host!.PostAsync(
            """mutation { rooms(insert: { id: 2, room_no: 101 }) }"""));

        AssertWorded(error, RoomBooked, BifrostExecutionError.ExclusionViolationCode, "rooms_one_booking", "room_no");
        error.GetRawText().Should().NotContain("room-no", "the wire names the GraphQL field, not the database column");
    }

    [Fact]
    public async Task UnlistedConstraint_NamesItsKeyColumn_WithTheDefaultSentence()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var error = PostgresGraphQlHost.FirstError(await _host!.PostAsync(
            """mutation { clients(insert: { id: 4, name: "Other", email: "o@o.test", code: "A1" }) }"""));

        error.GetProperty("message").GetString().Should().Be("A record with this Code already exists.");
        error.GetProperty("extensions").GetProperty("constraint").GetString().Should().Be("clients_code_unique");
        error.GetProperty("extensions").GetProperty("columns").EnumerateArray().Select(c => c.GetString())
            .Should().Equal("code");
    }

    [Fact]
    public async Task HostMapper_WinsOverTheListedSentence()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var error = PostgresGraphQlHost.FirstError(await _host!.PostAsync(
            """mutation { clients(insert: { id: 5, name: "Acme", email: "fresh@acme.test" }) }"""));

        error.GetProperty("message").GetString().Should().Be(NameMapper.Message);
        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be(NameMapper.Code);
        error.GetProperty("extensions").TryGetProperty("columns", out _).Should().BeFalse();
    }

    [Fact]
    public async Task InABatch_TheSentenceCarriesItsFieldsAndTheActionIndex()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var error = PostgresGraphQlHost.FirstError(await _host!.PostAsync(
            """
            mutation { projects_batch(actions: [
              { update: { id: 10, budget: 200 } },
              { update: { id: 10, client_id: 2 } },
              { insert: { id: 12, client_id: 1, budget: 0 } }]) }
            """));

        AssertWorded(error, BudgetPositive, BifrostExecutionError.CheckViolationCode, "projects_budget_positive", "budget");
        error.GetProperty("extensions").GetProperty("actionIndex").GetInt32().Should().Be(2);
    }

    private static void AssertWorded(JsonElement error, string sentence, string code, string constraint, params string[] columns)
    {
        error.GetProperty("message").GetString().Should().Be(sentence);
        var extensions = error.GetProperty("extensions");
        extensions.GetProperty("code").GetString().Should().Be(code);
        extensions.GetProperty("constraint").GetString().Should().Be(constraint);
        if (columns.Length > 0)
            extensions.GetProperty("columns").EnumerateArray().Select(c => c.GetString()).Should().Equal(columns);
    }

    /// <summary>Answers only the client-name unique index, which constraint-messages also lists.</summary>
    private sealed class NameMapper : IDatabaseErrorMapper
    {
        public const string Code = "NAME_TAKEN";
        public const string Message = "The host's own sentence.";

        public BifrostExecutionError? Map(DatabaseConstraintViolation violation)
            => violation is { Kind: DatabaseConstraintKind.Unique, ConstraintName: "clients_name_unique" }
                ? new BifrostExecutionError(Message) { ErrorCode = Code }
                : null;
    }
}
