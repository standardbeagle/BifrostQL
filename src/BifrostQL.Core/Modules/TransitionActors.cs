using System.Globalization;
using System.Text.Json;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// How a <c>transition-not-by</c> rule judges a caller against one row.
/// </summary>
internal enum NotByVerdict
{
    /// <summary>Every listed column shows the caller is someone else.</summary>
    Clears,

    /// <summary>A listed column cannot show it: an unknown author, a missing or empty record, or no caller actor.</summary>
    Unknown,

    /// <summary>A listed column names the caller.</summary>
    NamesCaller,
}

/// <summary>
/// The one reading of <c>transition-not-by</c> and <c>transition-actors</c>, shared by the write
/// (<see cref="StateMachineMutationTransformer"/>) and the offer
/// (<see cref="StateMachineTransitionsProvider"/>) so the two cannot disagree about who may take
/// a transition.
/// </summary>
internal static class TransitionActors
{
    /// <summary>
    /// The caller's audit actor as invariant text (the same "who" the created-by column is
    /// stamped with), or null when there is none.
    /// </summary>
    public static string? ActorText(IDbModel model, IDictionary<string, object?> userContext)
    {
        var text = Convert.ToString(AuditMutationTransformer.ResolveActor(model, userContext), CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    /// <summary>
    /// Judges <paramref name="actor"/> against every column <paramref name="transition"/> lists,
    /// reading each with <paramref name="read"/>. A created-by column clears a caller it holds a
    /// different author for; a record column clears a caller only when it lists at least one actor
    /// and none is theirs. A column that names the caller wins over one that cannot tell.
    /// </summary>
    public static NotByVerdict Judge(
        StateMachineDefinition definition, StateMachineTransition transition, Func<string, object?> read, string? actor)
    {
        if (transition.DistinctActorColumns.Count == 0)
            return NotByVerdict.Clears;
        if (actor is null)
            return NotByVerdict.Unknown;

        var verdict = NotByVerdict.Clears;
        foreach (var column in transition.DistinctActorColumns)
        {
            var value = read(column);
            NotByVerdict columnVerdict;
            if (definition.RecordIn(column) is not null)
            {
                var actors = ParseRecord(value);
                columnVerdict = actors is null || actors.Count == 0
                    ? NotByVerdict.Unknown
                    : actors.Any(a => StateMachineMutationTransformer.SameActor(a, actor)) ? NotByVerdict.NamesCaller : NotByVerdict.Clears;
            }
            else
            {
                var author = Convert.ToString(value is DBNull ? null : value, CultureInfo.InvariantCulture);
                columnVerdict = string.IsNullOrWhiteSpace(author)
                    ? NotByVerdict.Unknown
                    : StateMachineMutationTransformer.SameActor(author, actor) ? NotByVerdict.NamesCaller : NotByVerdict.Clears;
            }
            if (columnVerdict > verdict)
                verdict = columnVerdict;
        }
        return verdict;
    }

    /// <summary>
    /// The actors a record column holds, or null when it holds none that can be read: SQL NULL, or
    /// anything other than a JSON array of strings and numbers. An empty array reads as empty.
    /// </summary>
    public static IReadOnlyList<string>? ParseRecord(object? value)
    {
        switch (value)
        {
            case null or DBNull:
                return null;
            case JsonElement element:
                return ReadArray(element);
            case JsonDocument document:
                return ReadArray(document.RootElement);
            case string text:
                try
                {
                    using var parsed = JsonDocument.Parse(text);
                    return ReadArray(parsed.RootElement);
                }
                catch (JsonException)
                {
                    return null;
                }
            default:
                return null;
        }
    }

    private static IReadOnlyList<string>? ReadArray(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array)
            return null;
        var actors = new List<string>();
        foreach (var item in element.EnumerateArray())
        {
            var text = item.ValueKind switch
            {
                JsonValueKind.String => item.GetString(),
                JsonValueKind.Number => item.GetRawText(),
                _ => null,
            };
            if (string.IsNullOrWhiteSpace(text))
                return null;
            actors.Add(text);
        }
        return actors;
    }

    /// <summary>The stored form of a record: a JSON array of actor strings.</summary>
    public static string Serialize(IEnumerable<string> actors) => JsonSerializer.Serialize(actors.ToArray());
}
