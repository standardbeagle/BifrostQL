using System.Text.Json;
using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// <c>constraint-messages</c> answers only for the constraint it was written for. A constraint
/// name is unique per table on PostgreSQL and per schema on SQL Server, so two tables can each
/// have a check (or a foreign key) of the same name. Only one lists it; a refusal by the other
/// table's constraint keeps the generic answer instead of borrowing the sentence and the
/// columns. A foreign key's sentence still matches from either end of the key: listed on the
/// parent, it words both the child's insert of a missing parent and the parent's delete.
/// </summary>
public sealed class ConstraintMessagesScopeTests
{
    private const string QtySentence = "Quantity must be positive.";
    private const string OwnerSentence = "This owner still has items, or does not exist.";

    // ---- PostgreSQL: one schema, the names repeat per table ----------------------------------

    private const string PgDdl =
        """
        CREATE TABLE items_a (id INT PRIMARY KEY, qty INT NOT NULL CONSTRAINT qty_positive CHECK (qty > 0));
        CREATE TABLE items_b (id INT PRIMARY KEY, qty INT NOT NULL CONSTRAINT qty_positive CHECK (qty > 0));
        CREATE TABLE owners_a (id INT PRIMARY KEY);
        CREATE TABLE pets_a (id INT PRIMARY KEY, owner_id INT NOT NULL CONSTRAINT owner_fk REFERENCES owners_a (id));
        CREATE TABLE owners_b (id INT PRIMARY KEY);
        CREATE TABLE pets_b (id INT PRIMARY KEY, owner_id INT NOT NULL CONSTRAINT owner_fk REFERENCES owners_b (id));
        INSERT INTO owners_a VALUES (1); INSERT INTO pets_a VALUES (1, 1);
        INSERT INTO owners_b VALUES (1); INSERT INTO pets_b VALUES (1, 1);
        """;

    private static readonly string[] PgMetadata =
    {
        $"public.items_a {{ constraint-messages: qty_positive[qty] = {QtySentence} }}",
        $"public.owners_a {{ constraint-messages: owner_fk = {OwnerSentence} }}",
    };

    [SkippableFact]
    public async Task Postgres_SameNamedCheck_OnAnotherTable_KeepsTheGenericAnswer()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PostgresGraphQlHost.StartAsync("constraint_scope", PgDdl, PgMetadata);

        AssertWorded(await host.PostAsync("mutation { items_a(insert: { id: 2, qty: 0 }) }"),
            QtySentence, BifrostExecutionError.CheckViolationCode, "qty_positive", "qty");
        AssertGeneric(await host.PostAsync("mutation { items_b(insert: { id: 2, qty: 0 }) }"),
            BifrostExecutionError.CheckViolationMessage, BifrostExecutionError.CheckViolationCode, "qty_positive");
    }

    [SkippableFact]
    public async Task Postgres_ForeignKey_ListedOnTheParent_WordsBothEnds_ButNotASameNamedKey()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PostgresGraphQlHost.StartAsync("constraint_scope", PgDdl, PgMetadata);

        AssertWorded(await host.PostAsync("mutation { pets_a(insert: { id: 2, owner_id: 99 }) }"),
            OwnerSentence, BifrostExecutionError.ForeignKeyViolationCode, "owner_fk");
        AssertWorded(await host.PostAsync("mutation { owners_a(delete: { id: 1 }) }"),
            OwnerSentence, BifrostExecutionError.ForeignKeyViolationCode, "owner_fk");
        AssertDefaultLink(await host.PostAsync("mutation { pets_b(insert: { id: 2, owner_id: 99 }) }"), "owner_fk",
            "Owner Id must match an existing Owners B record.");
        AssertDefaultLink(await host.PostAsync("mutation { owners_b(delete: { id: 1 }) }"), "owner_fk",
            "This Owners B record is still referenced by Pets B (Owner Id). Delete or reassign those Pets B first.");
    }

    // ---- SQL Server: names are unique per schema, so the repeats live in two schemas ----------

    private static readonly string[] SqlBatches =
    {
        "CREATE SCHEMA s1",
        "CREATE SCHEMA s2",
        """
        CREATE TABLE s1.items_a (id INT PRIMARY KEY, qty INT NOT NULL CONSTRAINT ck_qty CHECK (qty > 0));
        CREATE TABLE s2.items_b (id INT PRIMARY KEY, qty INT NOT NULL CONSTRAINT ck_qty CHECK (qty > 0));
        CREATE TABLE s1.owners_a (id INT PRIMARY KEY);
        CREATE TABLE s1.pets_a (id INT PRIMARY KEY, owner_id INT NOT NULL CONSTRAINT fk_owner REFERENCES s1.owners_a (id));
        CREATE TABLE s2.owners_b (id INT PRIMARY KEY);
        CREATE TABLE s2.pets_b (id INT PRIMARY KEY, owner_id INT NOT NULL CONSTRAINT fk_owner REFERENCES s2.owners_b (id));
        INSERT INTO s1.owners_a VALUES (1); INSERT INTO s1.pets_a VALUES (1, 1);
        INSERT INTO s2.owners_b VALUES (1); INSERT INTO s2.pets_b VALUES (1, 1);
        """,
    };

    private static readonly string[] SqlMetadata =
    {
        $"s1.items_a {{ constraint-messages: ck_qty[qty] = {QtySentence} }}",
        $"s1.owners_a {{ constraint-messages: fk_owner = {OwnerSentence} }}",
    };

    [SkippableFact]
    public async Task SqlServer_SameNamedCheck_InAnotherSchema_KeepsTheGenericAnswer()
    {
        Skip.IfNot(SqlServerGraphQlHost.IsConfigured, SqlServerGraphQlHost.SkipReason);
        await using var host = await SqlServerGraphQlHost.StartAsync("constraint_scope", SqlBatches, SqlMetadata);

        AssertWorded(await host.PostAsync("mutation { items_a(insert: { id: 2, qty: 0 }) }"),
            QtySentence, BifrostExecutionError.CheckViolationCode, "ck_qty", "qty");
        AssertGeneric(await host.PostAsync("mutation { items_b(insert: { id: 2, qty: 0 }) }"),
            BifrostExecutionError.CheckViolationMessage, BifrostExecutionError.CheckViolationCode, "ck_qty");
    }

    [SkippableFact]
    public async Task SqlServer_ForeignKey_ListedOnTheParent_WordsBothEnds_ButNotASameNamedKey()
    {
        Skip.IfNot(SqlServerGraphQlHost.IsConfigured, SqlServerGraphQlHost.SkipReason);
        await using var host = await SqlServerGraphQlHost.StartAsync("constraint_scope", SqlBatches, SqlMetadata);

        AssertWorded(await host.PostAsync("mutation { pets_a(insert: { id: 2, owner_id: 99 }) }"),
            OwnerSentence, BifrostExecutionError.ForeignKeyViolationCode, "fk_owner");
        AssertWorded(await host.PostAsync("mutation { owners_a(delete: { id: 1 }) }"),
            OwnerSentence, BifrostExecutionError.ForeignKeyViolationCode, "fk_owner");
        AssertDefaultLink(await host.PostAsync("mutation { pets_b(insert: { id: 2, owner_id: 99 }) }"), "fk_owner",
            "Owner Id must match an existing Owners B record.");
        AssertDefaultLink(await host.PostAsync("mutation { owners_b(delete: { id: 1 }) }"), "fk_owner",
            "This Owners B record is still referenced by Pets B (Owner Id). Delete or reassign those Pets B first.");
    }

    private static void AssertWorded(JsonDocument reply, string sentence, string code, string constraint, params string[] columns)
    {
        var error = PostgresGraphQlHost.FirstError(reply);
        error.GetProperty("message").GetString().Should().Be(sentence, error.GetRawText());
        var extensions = error.GetProperty("extensions");
        extensions.GetProperty("code").GetString().Should().Be(code);
        extensions.GetProperty("constraint").GetString().Should().Be(constraint);
        if (columns.Length > 0)
            extensions.GetProperty("columns").EnumerateArray().Select(c => c.GetString()).Should().Equal(columns);
    }

    /// <summary>
    /// The unlisted same-named key gets the default sentence naming its own tables
    /// (Pets B, Owners B), worded for the side the write was on, never the sentence listed for the other pair.
    /// </summary>
    private static void AssertDefaultLink(JsonDocument reply, string constraint, string sentence)
    {
        var error = PostgresGraphQlHost.FirstError(reply);
        error.GetProperty("message").GetString().Should().Be(sentence, error.GetRawText());
        error.GetProperty("message").GetString().Should().NotBe(OwnerSentence);
        var extensions = error.GetProperty("extensions");
        extensions.GetProperty("code").GetString().Should().Be(BifrostExecutionError.ForeignKeyViolationCode);
        extensions.GetProperty("constraint").GetString().Should().Be(constraint);
        extensions.GetProperty("columns").EnumerateArray().Select(c => c.GetString()).Should().Equal("owner_id");
    }

    private static void AssertGeneric(JsonDocument reply, string message, string code, string constraint)
    {
        var error = PostgresGraphQlHost.FirstError(reply);
        error.GetProperty("message").GetString().Should().Be(message, error.GetRawText());
        var extensions = error.GetProperty("extensions");
        extensions.GetProperty("code").GetString().Should().Be(code);
        extensions.GetProperty("constraint").GetString().Should().Be(constraint);
        extensions.TryGetProperty("columns", out _).Should().BeFalse("another table's columns must not travel with it");
    }
}
