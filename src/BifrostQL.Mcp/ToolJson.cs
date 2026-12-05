using BifrostQL.Core.Auth;
using System.Text.Json;
using System.Text.Json.Nodes;
using BifrostQL.Core.Model;

namespace BifrostQL.Mcp
{
    /// <summary>
    /// Shared argument-parsing and JSON-shaping helpers for the MCP data tools.
    /// Argument mistakes throw <see cref="ToolPromptException"/> with an
    /// agent-actionable message; table resolution reuses the schema tools'
    /// did-you-mean prompt so every tool corrects a typo in one round trip.
    /// </summary>
    internal static class ToolJson
    {
        /// <summary>
        /// Resolves a caller-named table against the tables that caller may READ. The
        /// prompt-style failure lists only the VISIBLE tables, so a mistyped table name
        /// never enumerates the schema past the caller's authorization, and a
        /// read-denied table resolves exactly like a non-existent one — no oracle
        /// (protocol-adapter-security invariant 4).
        /// </summary>
        internal static IDbTable ResolveTable(
            IDbModel model, IDictionary<string, object?> userContext, string tableName)
        {
            // Resolution itself is against the FULL model on purpose: a policy-denied
            // table must still reach the transformer pipeline so the caller gets the
            // AUTHORITATIVE server-side rejection, the same condition every other
            // adapter raises for it (invariant 10 — one condition, one wire status
            // across adapters; the shared conformance kit pins this).
            var visible = SchemaReadVisibility.Project(model, userContext);
            return ResolveTable(model, visible, tableName);
        }

        internal static IDbTable ResolveTable(
            IDbModel model, IReadOnlyList<VisibleTable> visible, string tableName) =>
            FindUnambiguous(model, visible, tableName)
            // The FAILURE message is an introspection surface: it names only the tables
            // this caller may READ (invariant 4).
            ?? throw new ToolPromptException(SchemaDescriber.UnknownTableMessage(visible, tableName));

        /// <summary>
        /// Table lookup that never guesses between schemas. A <c>schema.name</c> argument
        /// resolves exactly. A bare name two schemas both define cannot be narrowed by its
        /// text, and the first-match pick (the prior behavior) silently bound the caller's
        /// operation to an arbitrary schema's table, with THAT table's policy/tenant scope.
        ///
        /// <para>A cross-schema duplicate is first narrowed by the caller's READABLE set:
        /// exactly one readable candidate is the only table this caller can mean (and keeps
        /// the tool usable — and silent about the hidden twin — for a caller who can read
        /// just one of them); zero readable candidates fall through to the caller's
        /// visibility-scoped unknown-table prompt, indistinguishable from a name that does
        /// not exist (invariant 4); two or more readable candidates are genuinely ambiguous
        /// for this caller, and the refusal discloses nothing hidden.</para>
        /// </summary>
        private static IDbTable? FindUnambiguous(
            IDbModel model, IReadOnlyList<VisibleTable> visible, string tableName)
        {
            var qualified = FindQualified(model, tableName);
            if (qualified is not null)
                return qualified;

            var matches = model.Tables
                .Where(t => string.Equals(t.DbName, tableName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches.Count <= 1)
                return matches.Count == 1 ? matches[0] : null;

            var readable = matches
                .Where(t => SchemaReadVisibility.Find(visible, t) is not null)
                .ToList();
            if (readable.Count == 1)
                return readable[0];
            if (readable.Count == 0)
                return null; // caller's unknown-table prompt — same answer as nonexistent

            throw Ambiguous(tableName);
        }

        /// <summary>
        /// The refusal for a bare name two READABLE tables share. It names the qualified form
        /// the unknown-table list already offers (<see cref="SchemaReadVisibility.ClientName"/>),
        /// so the caller can send back a name that resolves.
        /// </summary>
        private static ToolPromptException Ambiguous(string tableName) =>
            new($"Table name '{tableName}' is ambiguous: more than one schema defines a table " +
                "with this name. Address it as 'schema.name'.");

        /// <summary>
        /// The exact table a <c>schema.name</c> argument names, split on the FIRST dot like
        /// <see cref="SchemaReadVisibility.FindByClientName"/>, or null for a bare or unmatched name.
        /// </summary>
        private static IDbTable? FindQualified(IDbModel model, string tableName)
        {
            var dot = tableName.IndexOf('.');
            if (dot <= 0 || dot >= tableName.Length - 1)
                return null;
            var schema = tableName[..dot];
            var dbName = tableName[(dot + 1)..];
            return model.Tables.FirstOrDefault(t =>
                string.Equals(t.TableSchema, schema, StringComparison.OrdinalIgnoreCase)
                && string.Equals(t.DbName, dbName, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Resolves a caller-named table to the caller's READABLE projection of it, or throws the
        /// same "unknown table" prompt a NON-EXISTENT table gets — so a read-denied table is
        /// indistinguishable from one that does not exist (invariant 4), exactly as
        /// <c>bifrost_describe_table</c> already answers. Unlike <see cref="ResolveTable(IDbModel,IDictionary{string,object?},string)"/>
        /// (which returns the raw table on purpose so a data operation reaches the pipeline for the
        /// authoritative rejection), the aggregate/search/row-context tools build column/key error
        /// PROMPTS off the resolved table BEFORE execution; resolving those through the visible
        /// projection keeps a denied table's column and key names — and its very existence — out of
        /// those prompts. Returns the <see cref="VisibleTable"/> so callers use its readable columns.
        /// </summary>
        internal static VisibleTable ResolveVisibleTable(
            IDbModel model, IReadOnlyList<VisibleTable> visible, string tableName)
        {
            // Same rule as describe_table: schema.name resolves exactly, a bare name only when
            // one readable table carries it. A bare name two readable tables share is refused
            // with the qualified form to use; both candidates are readable, so the message
            // discloses nothing hidden.
            var found = SchemaReadVisibility.FindByClientName(visible, tableName);
            if (found is null && visible.Count(v =>
                    string.Equals(v.Table.DbName, tableName, StringComparison.OrdinalIgnoreCase)) > 1)
                throw Ambiguous(tableName);
            return found
                ?? throw new ToolPromptException(SchemaDescriber.UnknownTableMessage(visible, tableName));
        }

        /// <inheritdoc cref="ResolveVisibleTable(IDbModel,IReadOnlyList{VisibleTable},string)"/>
        internal static VisibleTable ResolveVisibleTable(
            IDbModel model, IDictionary<string, object?> userContext, string tableName) =>
            ResolveVisibleTable(model, SchemaReadVisibility.Project(model, userContext), tableName);

        /// <summary>
        /// Parses an <c>id</c> argument into the ordered primary-key value list every tool
        /// addresses a row by: an array in key-column order, a <c>'v1|v2'</c> delimited string, or
        /// a single scalar.
        ///
        /// <para>The key's ARITY decides whether <c>'|'</c> separates values. On a composite key it
        /// is the documented delimiter; on a single-column key it is an ordinary character of the
        /// value, so splitting there made a row the read tools can address unwritable. This is the
        /// one place that rule lives — the read and write sides had drifted into two.</para>
        /// </summary>
        /// <param name="parameterName">The argument name to quote in the failure prompt.</param>
        internal static List<object?> ParseKeyValues(
            JsonElement idElement, int keyColumnCount, string parameterName = "id") =>
            idElement.ValueKind switch
            {
                JsonValueKind.Array => idElement.EnumerateArray().Select(QueryToolCompiler.ToClrValue).ToList(),
                JsonValueKind.String when keyColumnCount > 1 =>
                    idElement.GetString()!.Split('|').Select(s => (object?)s).ToList(),
                JsonValueKind.String or JsonValueKind.Number =>
                    new List<object?> { QueryToolCompiler.ToClrValue(idElement) },
                _ => throw new ToolPromptException(
                    $"'{parameterName}' must be a primary-key value: a scalar, an array in key-column order, " +
                    "or a 'v1|v2' delimited string."),
            };

        internal static JsonArray ToJsonRows(IReadOnlyList<IReadOnlyDictionary<string, object?>> rows) =>
            new(rows.Select(r => (JsonNode?)ToJsonRow(r)).ToArray());

        internal static JsonObject ToJsonRow(IReadOnlyDictionary<string, object?> row)
        {
            var obj = new JsonObject();
            foreach (var (column, value) in row)
                obj[column] = ToJsonNode(value);
            return obj;
        }

        internal static JsonNode? ToJsonNode(object? value) =>
            value is null ? null : JsonSerializer.SerializeToNode(value, BifrostQL.Core.Utils.WireJson.Options);

        internal static JsonElement? GetArgument(IDictionary<string, JsonElement>? args, string name) =>
            args is not null && args.TryGetValue(name, out var value) ? value : null;

        internal static string? GetStringArgument(IDictionary<string, JsonElement>? args, string name)
        {
            var element = GetArgument(args, name);
            if (element is not { } e || e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return null;
            if (e.ValueKind != JsonValueKind.String)
                throw new ToolPromptException($"Argument '{name}' must be a string.");
            return e.GetString();
        }

        internal static string? GetString(JsonElement obj, string property)
        {
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(property, out var value)
                || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return null;
            if (value.ValueKind != JsonValueKind.String)
                throw new ToolPromptException($"'{property}' must be a string.");
            return value.GetString();
        }

        internal static IReadOnlyList<string>? GetStringArray(IDictionary<string, JsonElement>? args, string name)
        {
            var element = GetArgument(args, name);
            if (element is not { } e || e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return null;
            if (e.ValueKind != JsonValueKind.Array)
                throw new ToolPromptException($"Argument '{name}' must be an array of strings.");
            var values = new List<string>();
            foreach (var item in e.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    throw new ToolPromptException($"Argument '{name}' must contain only strings.");
                values.Add(item.GetString()!);
            }
            return values;
        }

        internal static JsonElement ParseSchema(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
    }
}
