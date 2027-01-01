using BifrostQL.Core.Model;

namespace BifrostQL.Core.Workflows;

/// <summary>
/// The endpoint a write happened on, held while what the write started runs: its
/// <c>on-mutation</c> and <c>on-state-transition</c> workflows and the transition's audit row.
/// The workflow executor runs those on that endpoint, whatever the request path or
/// <c>Workflows:Endpoint</c> says. It is read off the model the write ran against, which the
/// endpoint's own <see cref="Schema.ProfileModelCache"/> built, so a profile's model and a model
/// replaced by a schema reload still name it.
/// </summary>
internal sealed class WriteEndpoint
{
    private static readonly AsyncLocal<WriteEndpoint?> Ambient = new();

    private WriteEndpoint(string? path) => Path = path;

    /// <summary>The endpoint's path; null when the write's model does not say.</summary>
    public string? Path { get; }

    /// <summary>The write being followed, or null: no write started the current call.</summary>
    public static WriteEndpoint? Current => Ambient.Value;

    /// <summary>Follows the write that ran against <paramref name="writeModel"/> until disposed.</summary>
    public static IDisposable Enter(IDbModel writeModel)
    {
        var previous = Ambient.Value;
        Ambient.Value = new WriteEndpoint((writeModel as DbModel)?.EndpointPath);
        return new Restore(previous);
    }

    private sealed class Restore(WriteEndpoint? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}
