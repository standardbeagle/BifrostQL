using System.Runtime.CompilerServices;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Mcp
{
    /// <summary>
    /// Whether a declarative tool still matches the model the endpoint serves now. Startup and a
    /// schema reload refuse a model that breaks a tool, but a model loaded after a reset (the
    /// desktop UI switching connection) is not checked by either: a tool it breaks is withheld
    /// from <c>tools/list</c> and answers <see cref="UnavailableMessage"/> when called, instead of
    /// failing the whole list or faulting per call, and the problems are logged once per model.
    /// </summary>
    internal static class DeclarativeToolAvailability
    {
        private const string Site = "DeclarativeToolAvailability";

        // One slot per tool definition: the model last checked and its problems. A new model
        // (reload or reset) replaces it, so the check and its log run once per model.
        private static readonly ConditionalWeakTable<DeclarativeToolDefinition, Checked> LastChecked = new();

        private sealed record Checked(IDbModel Model, IReadOnlyList<string> Problems);

        /// <summary>The wire text for a tool the current schema breaks. Names only the tool the caller asked for.</summary>
        public static string UnavailableMessage(string toolName) =>
            $"Tool '{toolName}' is unavailable: the current schema no longer has a table, column or relation it declares. "
            + "The server log names the mismatch.";

        public static bool IsAvailable(DeclarativeToolDefinition tool, IDbModel model)
        {
            if (LastChecked.TryGetValue(tool, out var last) && ReferenceEquals(last.Model, model))
                return last.Problems.Count == 0;

            var problems = DeclarativeToolDocumentValidator.Validate(tool, model);
            LastChecked.AddOrUpdate(tool, new Checked(model, problems));
            if (problems.Count != 0)
                BifrostErrorSink.Handled(Site,
                    $"Declarative MCP tool '{tool.Name}' is unavailable until the schema matches it again: "
                    + string.Join(" ", problems));
            return problems.Count == 0;
        }
    }
}
