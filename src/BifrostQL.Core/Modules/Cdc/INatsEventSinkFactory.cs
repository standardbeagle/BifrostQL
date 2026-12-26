namespace BifrostQL.Core.Modules.Cdc
{
    /// <summary>
    /// Builds the sink that puts change events on NATS. The package BifrostQL.Nats registers the
    /// implementation (<c>AddBifrostNats</c>); the host asks for it when <c>Cdc:NatsUrl</c> is set.
    /// <para>It is a factory and not an <see cref="IEventSink"/> registration on purpose: a
    /// registered <see cref="IEventSink"/> replaces the whole sink chain, and the Postmark and HTTP
    /// sinks in front of this one would silently stop.</para>
    /// </summary>
    public interface INatsEventSinkFactory
    {
        /// <summary>Builds the sink for the NATS server at <paramref name="url"/>. The caller disposes it.</summary>
        IEventSink Create(string url);
    }
}
