using BifrostQL.Core.Model;

namespace BifrostQL.Server.Test.SchemaReload;

/// <summary>Database-sourced metadata a test changes between loads, as a migration would.</summary>
internal sealed class SwitchableMetadataSource : IMetadataSource
{
    public IDictionary<string, IDictionary<string, object?>> Tables { get; set; } =
        new Dictionary<string, IDictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);

    public int Priority => 100;

    public Task<IDictionary<string, IDictionary<string, object?>>> LoadTableMetadataAsync()
        => Task.FromResult(Tables);
}
