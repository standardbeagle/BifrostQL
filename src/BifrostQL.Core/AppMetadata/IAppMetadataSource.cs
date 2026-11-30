namespace BifrostQL.Core.AppMetadata
{
    /// <summary>
    /// Provides app-metadata overlay entries from an external source (a JSON
    /// file, a database table, etc.). Each source returns entity-overlay
    /// metadata keyed by qualified table name (e.g. <c>dbo.users</c>) so the
    /// overlay aligns with <c>DbModel</c> tables without modifying them.
    ///
    /// This mirrors the shape of <c>BifrostQL.Core.Model.IMetadataSource</c>,
    /// but it is a separate, coexisting pipeline: the app-metadata overlay is
    /// loaded and exposed alongside — never merged into — the schema-metadata
    /// system.
    /// </summary>
    public interface IAppMetadataSource
    {
        /// <summary>
        /// Loads app-metadata overlay entries from this source. Keys are
        /// qualified table names; values are the <see cref="EntityMetadata"/>
        /// overlay for each entity.
        /// </summary>
        Task<IDictionary<string, EntityMetadata>> LoadEntityMetadataAsync();

        /// <summary>
        /// Loads the declarative workflows this source defines (the overlay's
        /// <c>workflows</c> array). The default returns none, for sources that
        /// carry only entity overlays.
        /// </summary>
        Task<IReadOnlyList<Workflows.WorkflowDefinition>> LoadWorkflowsAsync()
            => Task.FromResult<IReadOnlyList<Workflows.WorkflowDefinition>>(Array.Empty<Workflows.WorkflowDefinition>());

        /// <summary>
        /// Priority of this source. Higher values override lower values when
        /// multiple sources contribute an entry for the same qualified table
        /// name. File-based sources should use low values (e.g. 0), database
        /// sources higher (e.g. 100).
        /// </summary>
        int Priority { get; }
    }

    /// <summary>
    /// Loads the app-metadata overlay from a JSON file on disk. The file
    /// content is the stable camelCase contract defined by
    /// <see cref="AppMetadataJson"/>. A missing file yields an empty overlay so
    /// the source is inert when no overlay file is deployed.
    /// </summary>
    public sealed class FileAppMetadataSource : IAppMetadataSource
    {
        private readonly string _filePath;

        public int Priority { get; }

        public FileAppMetadataSource(string filePath, int priority = 0)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
            _filePath = filePath;
            Priority = priority;
        }

        public async Task<IDictionary<string, EntityMetadata>> LoadEntityMetadataAsync()
        {
            if (!File.Exists(_filePath))
                return new Dictionary<string, EntityMetadata>(StringComparer.OrdinalIgnoreCase);

            var json = await File.ReadAllTextAsync(_filePath);
            var model = AppMetadataJson.Deserialize(json);
            return new Dictionary<string, EntityMetadata>(model.Entities, StringComparer.OrdinalIgnoreCase);
        }

        public async Task<IReadOnlyList<Workflows.WorkflowDefinition>> LoadWorkflowsAsync()
        {
            if (!File.Exists(_filePath))
                return Array.Empty<Workflows.WorkflowDefinition>();

            var json = await File.ReadAllTextAsync(_filePath);
            return AppMetadataJson.Deserialize(json).Workflows;
        }
    }

    /// <summary>
    /// Merges app-metadata overlay entries from multiple sources in priority
    /// order. When more than one source contributes an entry for the same
    /// qualified table name, the higher-priority source's entry wins; entries
    /// are not deep-merged because each source supplies a complete
    /// <see cref="EntityMetadata"/> for an entity.
    /// </summary>
    public sealed class CompositeAppMetadataSource : IAppMetadataSource
    {
        private readonly IReadOnlyList<IAppMetadataSource> _sources;

        public int Priority => _sources.Count > 0 ? _sources.Max(s => s.Priority) : 0;

        public CompositeAppMetadataSource(IReadOnlyList<IAppMetadataSource> sources)
        {
            ArgumentNullException.ThrowIfNull(sources);
            _sources = sources.OrderBy(s => s.Priority).ToList();
        }

        public async Task<IDictionary<string, EntityMetadata>> LoadEntityMetadataAsync()
        {
            var merged = new Dictionary<string, EntityMetadata>(StringComparer.OrdinalIgnoreCase);

            foreach (var source in _sources)
            {
                var sourceData = await source.LoadEntityMetadataAsync();
                foreach (var (tableName, entity) in sourceData)
                {
                    merged[tableName] = entity;
                }
            }

            return merged;
        }

        /// <summary>
        /// The workflows of every source. A higher-priority source's workflow
        /// replaces a lower-priority one of the same name (case-insensitive),
        /// as entity overlays do.
        /// </summary>
        public async Task<IReadOnlyList<Workflows.WorkflowDefinition>> LoadWorkflowsAsync()
        {
            var merged = new Dictionary<string, Workflows.WorkflowDefinition>(StringComparer.OrdinalIgnoreCase);
            var order = new List<string>();

            foreach (var source in _sources)
            {
                foreach (var workflow in await source.LoadWorkflowsAsync())
                {
                    var name = workflow.Name ?? string.Empty;
                    if (!merged.ContainsKey(name))
                        order.Add(name);
                    merged[name] = workflow;
                }
            }

            return order.Select(name => merged[name]).ToList();
        }
    }
}
