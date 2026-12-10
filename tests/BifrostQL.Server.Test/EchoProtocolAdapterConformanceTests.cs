using BifrostQL.AdapterConformance;
using BifrostQL.Core.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Server.Test
{
    /// <summary>
    /// Runs the shared protocol-adapter security-conformance suite against the
    /// reference <see cref="EchoProtocolAdapter"/>. This derivation is the template
    /// for real adapters (RESP, MQTT, pgwire, …): register the adapter, translate
    /// <see cref="ConformanceReadRequest"/> into the wire format, and let server
    /// errors propagate — the base class supplies every fact.
    /// </summary>
    public sealed class EchoProtocolAdapterConformanceTests : ProtocolAdapterConformanceTests
    {
        protected override void RegisterAdapter(BifrostMultiDbOptions options)
            => options.AddProtocolAdapter<EchoProtocolAdapter>();

        // Reject: the echo adapter is a thin pass-through over the shared read pipeline, so the
        // pipeline's chosen mechanism (PolicyFilterTransformer.AssertColumnsReadable throws) is
        // the wire behavior verbatim — this is the reference derivation the default describes.
        protected override DeniedColumnSelectionExpectation DeniedColumnSelection => DeniedColumnSelectionExpectation.Reject;

        protected override async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ExecuteReadAsync(
            ConformanceReadRequest request)
        {
            var adapter = Host.Services.GetRequiredService<EchoProtocolAdapter>();
            return await adapter.ExecuteAsync(new EchoRequest
            {
                Table = request.Table,
                Columns = request.Columns,
                Filter = request.Filter,
                Principal = request.Principal,
                Endpoint = request.Endpoint,
            });
        }

        // The echo adapter exposes writes (MutateAsync), so it must prove the
        // mutation facts; a read-only adapter would leave these members alone.
        protected override bool AdapterSupportsMutations => true;

        // Its writes run the shared write seam, so a write to an operation-id: required table is
        // refused there; the echo wire propagates the server's error, code and all.
        protected override bool AdapterSupportsOperationIdRefusal => true;

        // The echo wire carries the caller's operation id (EchoMutationRequest.OperationId), so the
        // replay and REUSED/INVALID_VALUE/ANONYMOUS refusals run end to end. Every write it sends
        // records the id, so none can be refused as unsupported.
        protected override bool AdapterCarriesOperationId => true;
        protected override bool AdapterSupportsUnrecordableWrite => false;

        protected override async Task<object?> ExecuteMutationAsync(ConformanceMutationRequest request)
        {
            var adapter = Host.Services.GetRequiredService<EchoProtocolAdapter>();
            return await adapter.MutateAsync(new EchoMutationRequest
            {
                Table = request.Table,
                Action = request.Action switch
                {
                    ConformanceMutationAction.Insert => MutationIntentAction.Insert,
                    ConformanceMutationAction.Update => MutationIntentAction.Update,
                    ConformanceMutationAction.Delete => MutationIntentAction.Delete,
                    _ => throw new ArgumentOutOfRangeException(nameof(request), request.Action, "Unknown conformance mutation action."),
                },
                Data = request.Data,
                PrimaryKey = request.PrimaryKey,
                Principal = request.Principal,
                Endpoint = request.Endpoint,
                OperationId = request.OperationId,
            });
        }
    }
}
