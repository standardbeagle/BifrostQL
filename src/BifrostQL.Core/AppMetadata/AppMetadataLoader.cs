namespace BifrostQL.Core.AppMetadata
{
    /// <summary>
    /// Builds the <see cref="AppMetadataModel"/> aggregate from one or more
    /// <see cref="IAppMetadataSource"/> instances.
    ///
    /// This loader is the app-metadata-overlay counterpart of
    /// <c>BifrostQL.Core.Model.MetadataLoader</c>, but it is a deliberately
    /// separate, coexisting pipeline: it does not touch <c>DbModel</c>,
    /// <c>MetadataKeys</c>, or the schema-metadata <c>MetadataLoader</c>. The
    /// overlay it produces is keyed by qualified table name so it aligns with
    /// <c>DbModel</c> tables without modifying them.
    /// </summary>
    public sealed class AppMetadataLoader
    {
        private readonly IAppMetadataSource _source;

        /// <summary>
        /// Creates a loader over a single overlay source. To load from several
        /// sources, pass a <see cref="CompositeAppMetadataSource"/>.
        /// </summary>
        public AppMetadataLoader(IAppMetadataSource source)
        {
            ArgumentNullException.ThrowIfNull(source);
            _source = source;
        }

        /// <summary>
        /// Loads the overlay from the configured source and assembles it into
        /// an <see cref="AppMetadataModel"/> aggregate: its entities and its
        /// workflows. Returns an aggregate with no entities or workflows when
        /// the source supplies none.
        /// </summary>
        public async Task<AppMetadataModel> LoadAsync()
        {
            var entities = await _source.LoadEntityMetadataAsync();
            var workflows = await _source.LoadWorkflowsAsync();
            return new AppMetadataModel
            {
                Entities = entities.Where(kv => kv.Value is not null).ToDictionary(
                    kv => kv.Key, kv => WithoutNulls(kv.Value), StringComparer.OrdinalIgnoreCase),
                Workflows = workflows,
            };
        }

        /// <summary>
        /// The entry with every list, map and item that is declared present but was <c>null</c> in
        /// the JSON (<c>"fields": null</c>) read as absent, so one such entry cannot fail a reader
        /// of the whole overlay.
        /// </summary>
        private static EntityMetadata WithoutNulls(EntityMetadata entity) => entity with
        {
            DisplayFields = Present(entity.DisplayFields),
            Fields = Present(entity.Fields),
            Grid = entity.Grid is null ? null : entity.Grid with
            {
                DefaultColumns = Present(entity.Grid.DefaultColumns),
                DefaultFilters = Present(entity.Grid.DefaultFilters),
                DefaultSort = Present(entity.Grid.DefaultSort),
                BulkActions = Present(entity.Grid.BulkActions),
                SavedViews = Present(entity.Grid.SavedViews).ToDictionary(kv => kv.Key, kv => kv.Value with
                {
                    Columns = Present(kv.Value.Columns),
                    Filters = Present(kv.Value.Filters),
                    Sort = Present(kv.Value.Sort),
                }),
            },
            Relationships = Present(entity.Relationships).ToDictionary(kv => kv.Key, kv => kv.Value with
            {
                DisplayColumns = Present(kv.Value.DisplayColumns),
            }),
        };

        private static IReadOnlyList<string> Present(IReadOnlyList<string>? items)
            => items?.Where(item => item is not null).ToList() ?? [];

        private static IReadOnlyDictionary<string, T> Present<T>(IReadOnlyDictionary<string, T>? items) where T : class
            => items?.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value) ?? [];
    }
}
