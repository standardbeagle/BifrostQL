using BifrostQL.Core.Model;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// A broken state machine fails model load with one line that names the key that is wrong, its
/// value and the reason, so an operator is not pointed at a key that is right.
/// </summary>
public sealed class StateMachineConfigMessageTests : IAsyncLifetime
{
    private readonly string _connString = $"Data Source=state_config_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    private static readonly (string Key, string Value)[] Sound =
    {
        ("state-column", "status"),
        ("initial-state", "draft"),
        ("states", "draft,sent,paid"),
        ("transitions", "draft->sent|sent->paid"),
    };

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await using var command = new SqliteCommand(
            "CREATE TABLE invoices (id INTEGER PRIMARY KEY, status TEXT NOT NULL, author TEXT NULL, sent_by TEXT NULL)",
            _keepAlive);
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Theory]
    // A required key is missing.
    [InlineData("state-column", null, "state-column", "", "required key is missing")]
    [InlineData("initial-state", null, "initial-state", "", "required key is missing")]
    [InlineData("states", null, "states", "", "required key is missing")]
    [InlineData("transitions", null, "transitions", "", "required key is missing")]
    // states and initial-state.
    [InlineData("states", ",", "states", ",", "lists no state")]
    [InlineData("initial-state", "drft", "initial-state", "drft", "'drft' is not in 'states'")]
    // transitions.
    [InlineData("transitions", "|", "transitions", "|", "lists no transition")]
    [InlineData("transitions", "draft->sendt|sent->paid", "transitions", "draft->sendt", "'sendt' is not in 'states'")]
    [InlineData("transitions", "drfat->sent", "transitions", "drfat->sent", "'drfat' is not in 'states'")]
    [InlineData("transitions", "draft-sent", "transitions", "draft-sent", "must be 'from->to'")]
    [InlineData("transitions", "draft->", "transitions", "draft->", "must be 'from->to'")]
    [InlineData("transitions", "draft->sent[clerk", "transitions", "draft->sent[clerk", BracketReason)]
    [InlineData("transitions", "draft->sent]", "transitions", "draft->sent]", BracketReason)]
    [InlineData("transitions", "draft->sent@", "transitions", "draft->sent@", "'@' is not followed by an event name")]
    [InlineData("transitions", "draft->sent@a@b", "transitions", "draft->sent@a@b", "names more than one '@event'")]
    // transition-not-by.
    [InlineData("transition-not-by", "draft->sent", "transition-not-by", "draft->sent", "must be 'from->to:column'")]
    [InlineData("transition-not-by", "draft->paid:author", "transition-not-by", "draft->paid:author",
        "'draft->paid' is not a transition in 'transitions'")]
    [InlineData("transition-not-by", "draft->sent:author,draft->sent:author", "transition-not-by", "draft->sent:author",
        "lists column 'author' for 'draft->sent' twice")]
    // transition-not-by-messages.
    [InlineData("transition-not-by-messages", "draft->sent", "transition-not-by-messages", "draft->sent",
        "must be 'from->to = Sentence.'")]
    [InlineData("transition-not-by-messages", "draft->sent = No.", "transition-not-by-messages", "draft->sent = No.",
        "'draft->sent' has no 'transition-not-by' rule")]
    // transition-actors.
    [InlineData("transition-actors", "sent", "transition-actors", "sent", "must be 'state:column'")]
    [InlineData("transition-actors", "snet:sent_by", "transition-actors", "snet:sent_by", "'snet' is not in 'states'")]
    [InlineData("transition-actors", "sent:sent_by,paid:sent_by", "transition-actors", "paid:sent_by",
        "names column 'sent_by' twice")]
    public async Task ABrokenStateMachine_NamesTheWrongKey(
        string changed, string? to, string key, string value, string reason)
    {
        var rules = Sound.Where(r => r.Key != changed).ToList();
        if (to is not null)
            rules.Add((changed, to));

        await RefusedWith(rules, $"  main.invoices [{key}]: '{value}' - {reason}");
    }

    [Fact]
    public async Task ARepeatedRefusalSentence_NamesTheEntry()
        => await RefusedWith(
            Sound.Append(("transition-not-by", "draft->sent:author"))
                .Append(("transition-not-by-messages", "draft->sent = One. | draft->sent = Two.")),
            "  main.invoices [transition-not-by-messages]: 'draft->sent = Two.' - lists 'draft->sent' twice");

    [Fact]
    public async Task SeveralMissingKeys_AreAllNamed()
        => await RefusedWith(
            new[] { ("state-column", "status"), ("states", "draft,sent") },
            "  main.invoices [initial-state]: '' - required key is missing (also missing: 'transitions')");

    [Fact]
    public async Task NoTransition_IsReported_BeforeTheRulesThatNameOne()
        => await RefusedWith(
            Sound.Where(r => r.Key != "transitions").Append(("transitions", "|"))
                .Append(("transition-not-by", "draft->sent:author")),
            "  main.invoices [transitions]: '|' - lists no transition");

    private const string BracketReason = "grants must be one '[...]' closing the transition, before any '@event'";

    private async Task RefusedWith(IEnumerable<(string Key, string Value)> rules, string line)
    {
        // One rule per key: a sentence and a transition list hold characters the others split on.
        var metadata = rules.Select(r => $"main.invoices {{ {r.Key}: {r.Value} }}").ToArray();
        var load = () => new DbModelLoader(new SqliteDbConnFactory(_connString),
            new MetadataLoader(metadata.Prepend(":root { user-audit-key: user_id }").ToArray())).LoadAsync();

        var refusal = (await load.Should().ThrowAsync<ModelConfigValidationException>()).Which;

        refusal.Message.Split(Environment.NewLine).Skip(1).Should().Equal(line);
    }
}
