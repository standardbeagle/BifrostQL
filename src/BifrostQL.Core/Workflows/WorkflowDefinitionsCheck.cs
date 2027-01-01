using BifrostQL.Core.Model;

namespace BifrostQL.Core.Workflows;

/// <summary>
/// Reads the host's registered workflow definitions before a request runs. A host registers them as a
/// lazy singleton, whose first reader would otherwise be the observers of a write that has already
/// committed: that write then answered an error for a row it had stored.
/// </summary>
internal static class WorkflowDefinitionsCheck
{
    /// <summary>
    /// Throws <see cref="ModelConfigValidationException"/>, naming the problem, when the definitions
    /// <paramref name="services"/> holds cannot be built. A host without any passes. A registration
    /// that failed is built again on the next call, so a corrected file is picked up.
    /// </summary>
    public static void ThrowIfInvalid(IServiceProvider? services)
    {
        try
        {
            services?.GetService(typeof(IReadOnlyDictionary<string, WorkflowDefinition>));
        }
        catch (Exception ex)
        {
            throw new ModelConfigValidationException(
                $"The workflow definitions could not be loaded: {(ex.InnerException as ModelConfigValidationException ?? ex).Message}", ex);
        }
    }
}
