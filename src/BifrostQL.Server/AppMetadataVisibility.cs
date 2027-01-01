using BifrostQL.Core.AppMetadata;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;

namespace BifrostQL.Server
{
    /// <summary>
    /// Renders the shared <see cref="SchemaReadVisibility"/> projection — the single funnel every
    /// introspection surface shares, calling the SAME evaluator the query path enforces — onto the
    /// app-metadata overlay, so the served overlay describes only what the caller may actually
    /// READ. The authorization decision, and its fail-closed handling of an unparseable policy,
    /// live in Core; only the overlay reshaping is here.
    ///
    /// <para>The overlay is an INTROSPECTION surface: it enumerates entities, their fields, their
    /// grid columns and their relationships. Served unfiltered it discloses the shape of relations
    /// a caller cannot query — the exact information-disclosure side channel invariant 4
    /// (.claude/rules/protocol-adapter-security.md) forbids.</para>
    ///
    /// <para><b>Fail closed.</b> An entity whose table is absent from the model, or whose policy
    /// cannot be evaluated, is EXCLUDED — never included on a benefit-of-the-doubt basis. A field
    /// naming a column that does not exist, or one the caller may not read, is dropped, and every
    /// column reference that survives (display fields, the columns, filters and sort of the grid and of
    /// its saved views, a relationship's foreign-key field) is filtered against the same set; a
    /// relationship's display columns are filtered against the target's. A relationship whose target entity is
    /// not visible is omitted, so the overlay never advertises an unreachable endpoint.</para>
    ///
    /// <para>Workflows are never served: a definition names tables, columns and step logic the
    /// caller may not be able to read, and nothing here can project it per caller. The client
    /// endpoint always answers <c>workflows: []</c>; the server reads workflows from the cached
    /// overlay directly.</para>
    /// </summary>
    internal static class AppMetadataVisibility
    {
        /// <summary>
        /// Returns the overlay restricted to the entities and fields <paramref name="userContext"/>
        /// may read under <paramref name="model"/>.
        /// </summary>
        public static AppMetadataModel Project(
            AppMetadataModel overlay, IDbModel model, IDictionary<string, object?> userContext)
        {
            if (overlay is null) throw new ArgumentNullException(nameof(overlay));

            var visible = SchemaReadVisibility.Project(model, userContext);

            // First pass: which overlay keys resolve to a table this caller may read. Relationship
            // targets are filtered against this set, so a link to a hidden entity never surfaces.
            var readable = new Dictionary<string, VisibleTable>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, _) in overlay.Entities)
            {
                if (FindTable(visible, key) is { } table)
                    readable[key] = table;
            }

            var closed = new Lazy<IReadOnlyList<string>>(() => ClosedNames(model, visible));
            var entities = new Dictionary<string, EntityMetadata>(overlay.Entities.Count, StringComparer.Ordinal);
            foreach (var (key, entity) in overlay.Entities)
            {
                if (!readable.TryGetValue(key, out var table))
                    continue;

                entities[key] = ProjectEntity(entity, table, readable, closed);
            }

            return overlay with { Entities = entities, Workflows = Array.Empty<BifrostQL.Core.Workflows.WorkflowDefinition>() };
        }

        private static EntityMetadata ProjectEntity(
            EntityMetadata entity, VisibleTable table, IReadOnlyDictionary<string, VisibleTable> readable,
            Lazy<IReadOnlyList<string>> closed)
        {
            var fields = entity.Fields
                .Where(kv => table.HasColumn(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

            var relationships = new Dictionary<string, RelationshipMetadata>(StringComparer.Ordinal);
            foreach (var (name, relationship) in entity.Relationships)
            {
                if (relationship.TargetEntity is not { } key || !readable.TryGetValue(key, out var target))
                    continue;

                relationships[name] = relationship with
                {
                    ForeignKeyField = ForeignKeyField(relationship, table, target),
                    DisplayColumns = Filter(relationship.DisplayColumns, target),
                };
            }

            var denied = DeniedNames(table);
            return entity with
            {
                DisplayFields = Filter(entity.DisplayFields, table),
                Fields = fields,
                Grid = entity.Grid is null ? null : entity.Grid with
                {
                    DefaultColumns = Filter(entity.Grid.DefaultColumns, table),
                    DefaultFilters = FilterExpressions(entity.Grid.DefaultFilters, table, denied, closed),
                    DefaultSort = FilterSort(entity.Grid.DefaultSort, table, denied, closed),
                    SavedViews = entity.Grid.SavedViews.ToDictionary(
                        kv => kv.Key,
                        kv => kv.Value with
                        {
                            Columns = Filter(kv.Value.Columns, table),
                            Filters = FilterExpressions(kv.Value.Filters, table, denied, closed),
                            Sort = FilterSort(kv.Value.Sort, table, denied, closed),
                        },
                        StringComparer.Ordinal),
                },
                Relationships = relationships,
            };
        }

        /// <summary>
        /// The relationship's foreign-key field when the caller may read it on the table it belongs
        /// to: this entity for a selector, the target for a child collection. A nested panel does
        /// not say which, so there it must be readable on one of them and closed on neither.
        /// </summary>
        private static string? ForeignKeyField(RelationshipMetadata relationship, VisibleTable table, VisibleTable target)
        {
            if (relationship.ForeignKeyField is not { } field)
                return null;
            var readable = relationship.Kind switch
            {
                RelationshipKind.ForeignKeySelector => table.HasColumn(field),
                RelationshipKind.ChildCollection => target.HasColumn(field),
                _ => (table.HasColumn(field) || target.HasColumn(field))
                    && !DeniedNames(table).Concat(DeniedNames(target)).Contains(field, StringComparer.OrdinalIgnoreCase),
            };
            return readable ? field : null;
        }

        private static IReadOnlyList<string> Filter(IReadOnlyList<string> names, VisibleTable table)
            => names.Count == 0 ? names : names.Where(table.HasColumn).ToList();

        /// <summary>
        /// Filters sort directives by the visibility of the COLUMN they sort on. A directive is
        /// "<c>column</c>" or "<c>column desc</c>"/"<c>column asc</c>" (see
        /// <see cref="BifrostQL.Core.AppMetadata.GridPresetMetadata.DefaultSort"/>), so the whole
        /// string is never a column name — testing it verbatim (the previous behaviour) stripped
        /// EVERY direction-suffixed default sort for every caller, not just denied columns. The
        /// column token (before the first whitespace) is what must be visible, and the rest may
        /// name nothing closed ("<c>name desc, salary desc</c>"); the directive is preserved
        /// intact when both hold.
        /// </summary>
        private static IReadOnlyList<string> FilterSort(
            IReadOnlyList<string> sorts, VisibleTable table, IReadOnlyList<string> denied, Lazy<IReadOnlyList<string>> closed)
            => sorts.Count == 0
                ? sorts
                : sorts.Where(s => table.HasColumn(SortColumn(s)) && !NamesClosed(s, denied, closed)).ToList();

        /// <summary>
        /// Filters filter expressions. An entry is an opaque, client-interpreted expression
        /// such as "<c>status = active</c>", so the whole string is never a column name — testing it
        /// verbatim (the previous behaviour) dropped every expression for every caller. An entry is
        /// kept when its leading identifier is a column the caller may read AND nothing in it
        /// names something closed to the caller (<see cref="NamesClosed"/>).
        /// </summary>
        private static IReadOnlyList<string> FilterExpressions(
            IReadOnlyList<string> filters, VisibleTable table, IReadOnlyList<string> denied, Lazy<IReadOnlyList<string>> closed)
            => filters.Count == 0
                ? filters
                : filters.Where(f => table.HasColumn(LeadingIdentifier(f)) && !NamesClosed(f, denied, closed)).ToList();

        /// <summary>
        /// True when <paramref name="expression"/> mentions a column of its own table the caller may
        /// not read, anywhere, or has a path ("<c>households.secret</c>") through a closed name of
        /// the rest of the model. Outside a path a word is as likely a value as a name, so only the
        /// own table's names count there. What a path starts from is not resolved: a column closed on
        /// one readable table closes the path even if another table's column of that name is open.
        /// </summary>
        private static bool NamesClosed(
            string expression, IReadOnlyList<string> denied, Lazy<IReadOnlyList<string>> closed)
            => denied.Any(name => Mentions(expression, name, inPath: false))
                || (expression.Contains('.') && closed.Value.Any(name => Mentions(expression, name, inPath: true)));

        /// <summary>Both spellings of every column of <paramref name="table"/> the caller may not read.</summary>
        private static IReadOnlyList<string> DeniedNames(VisibleTable table)
            => table.Table.Columns
                .Where(c => !table.HasColumn(c.DbName))
                .SelectMany(c => new[] { c.DbName, c.GraphQlName })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        /// <summary>
        /// The names a path may not go through: the denied columns of every readable table, and the
        /// tables the caller may not read with their columns, less the names a readable table or
        /// column shares.
        /// </summary>
        private static IReadOnlyList<string> ClosedNames(IDbModel model, IReadOnlyList<VisibleTable> visible)
        {
            var open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var table in visible)
            {
                open.Add(table.Table.DbName);
                open.Add(table.Table.GraphQlName);
                foreach (var column in table.Columns)
                {
                    open.Add(column.DbName);
                    open.Add(column.GraphQlName);
                }
            }

            var shown = visible.Select(v => v.Table).ToHashSet(ReferenceEqualityComparer.Instance);
            return model.Tables.Concat(model.HiddenTables)
                .Where(t => !shown.Contains(t))
                .SelectMany(t => t.Columns.SelectMany(c => new[] { c.DbName, c.GraphQlName })
                    .Append(t.DbName).Append(t.GraphQlName))
                .Where(name => !open.Contains(name))
                .Concat(visible.SelectMany(DeniedNames))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>
        /// True when <paramref name="name"/> stands in <paramref name="text"/> as a whole word;
        /// with <paramref name="inPath"/>, only next to a dot, past a quote or bracket around it.
        /// A search for the name rather than a split into identifiers, because a column name may
        /// hold characters an identifier cannot ("<c>cost-code</c>").
        /// </summary>
        private static bool Mentions(string text, string name, bool inPath)
        {
            if (name.Length == 0)
                return false;
            for (var at = text.IndexOf(name, StringComparison.OrdinalIgnoreCase);
                 at >= 0;
                 at = text.IndexOf(name, at + 1, StringComparison.OrdinalIgnoreCase))
            {
                var end = at + name.Length;
                if ((at > 0 && IsWordPart(text[at - 1])) || (end < text.Length && IsWordPart(text[end])))
                    continue;
                if (!inPath || DotFollows(text, at - 1, -1) || DotFollows(text, end, 1))
                    return true;
            }
            return false;
        }

        private static bool DotFollows(string text, int i, int step)
        {
            while (i >= 0 && i < text.Length && text[i] is '"' or '`' or '[' or ']' or ' ')
                i += step;
            return i >= 0 && i < text.Length && text[i] == '.';
        }

        private static bool IsWordPart(char c) => char.IsLetterOrDigit(c) || c == '_';

        private static string? LeadingIdentifier(string expression)
        {
            var start = 0;
            while (start < expression.Length && !IsWordPart(expression[start]))
                start++;
            var end = start;
            while (end < expression.Length && IsWordPart(expression[end]))
                end++;
            return end == start ? null : expression[start..end];
        }

        private static string SortColumn(string directive)
        {
            var trimmed = directive.AsSpan().Trim();
            var space = trimmed.IndexOf(' ');
            return (space < 0 ? trimmed : trimmed[..space]).ToString();
        }

        /// <summary>
        /// Resolves an overlay key (a qualified table name, e.g. <c>dbo.users</c>) to the caller's
        /// projection of that table. Returns null when the model has no such table, and equally
        /// when the caller may not read it — an overlay entry describing something this deployment
        /// does not expose, or this caller may not see, is dropped rather than published.
        /// </summary>
        private static VisibleTable? FindTable(IReadOnlyList<VisibleTable> visible, string key)
            => visible.FirstOrDefault(v =>
                string.Equals($"{v.Table.TableSchema}.{v.Table.DbName}", key, StringComparison.OrdinalIgnoreCase));
    }
}
