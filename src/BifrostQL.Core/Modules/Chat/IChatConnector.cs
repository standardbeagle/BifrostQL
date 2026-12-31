using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Model;

namespace BifrostQL.Core.Modules.Chat
{
    /// <summary>
    /// A chat connector turns connector-marked tables (<see cref="ChatConnectorConfig"/>)
    /// into Claude tools the chat LLM can call mid-conversation. Implementations are
    /// registered in DI (<c>AddChatConnector&lt;T&gt;</c> on the host options, mirroring
    /// <c>AddFilterTransformer</c>) and collected by <see cref="ChatConnectorRegistry"/>.
    /// A connector owns both sides of its tools: the definitions the model sees and the
    /// execution behind them. Execution receives the caller's auth context explicitly on
    /// every call — there is no ambient identity — so reads/writes ride the intent
    /// executors under the caller's row scope exactly like any other transport.
    /// </summary>
    public interface IChatConnector
    {
        /// <summary>
        /// Orders connectors when building the tool set (ascending; ties keep
        /// registration order). Same bands as the module system: 0-99 built-in,
        /// 100+ application connectors.
        /// </summary>
        int Priority { get; }

        /// <summary>
        /// The tools this connector exposes for one connector table. Descriptions must
        /// be prescriptive about WHEN the model should call the tool (not just what it
        /// does), and must incorporate the table's <c>chat-tool-description</c> metadata
        /// (<see cref="ChatConnectorConfig.ToolDescription"/>) when present — that key
        /// exists so the schema author can steer the model. Return an empty list for a
        /// binding whose connector types this connector does not serve.
        /// </summary>
        IReadOnlyList<ChatToolDefinition> GetToolDefinitions(IDbModel model, ChatConnectorBinding binding);

        /// <summary>
        /// Executes one tool call. <paramref name="toolName"/> is always a name this
        /// connector returned from <see cref="GetToolDefinitions"/>;
        /// <paramref name="inputJson"/> is the model-supplied argument object as JSON
        /// (never null, <c>{}</c> when the model sent no arguments) and must be
        /// re-validated — the model is an untrusted caller. Failures may throw: the
        /// tool loop converts exceptions into an <c>is_error</c> tool result fed back
        /// to the model, never a crashed stream. <paramref name="endpoint"/> is the
        /// GraphQL endpoint the transport serves (the chat mount's
        /// <c>GraphQlEndpoint</c>), the one whose model the tool set was built from:
        /// pass it as the <c>Endpoint</c> of every intent and model lookup, so a
        /// multi-endpoint host runs the tool against the database it advertised.
        /// </summary>
        Task<ChatToolResult> ExecuteAsync(
            string toolName,
            string inputJson,
            string? endpoint,
            IDictionary<string, object?> authContext,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// A connector whose tools belong to the MODEL rather than to one table: the view tools
    /// (<see cref="ChatViewTools"/>) take a table name as an argument, so a model gets one
    /// <c>show_chart</c>, not one per table. <see cref="ChatConnectorRegistry"/> calls
    /// <see cref="GetModelToolDefinitions"/> once per model, after this connector's per-binding
    /// tools, with every connector binding of the model (possibly none: return an empty list
    /// when the tools have nothing to work on). The same name and uniqueness rules apply, so a
    /// model tool named like an <c>explore_&lt;t&gt;</c> tool fails the build naming both
    /// connectors. Execution is <see cref="IChatConnector.ExecuteAsync"/>, as for any tool.
    /// </summary>
    public interface IChatModelConnector : IChatConnector
    {
        /// <summary>
        /// The model-scoped tools. <paramref name="bindings"/> is
        /// <see cref="ChatConnectorConfig.FromModel"/> for <paramref name="model"/>: an input
        /// schema that names tables should offer only bound, visible ones (an enum), and the
        /// connector re-resolves every name at execution, since the model is an untrusted caller.
        /// </summary>
        IReadOnlyList<ChatToolDefinition> GetModelToolDefinitions(
            IDbModel model, IReadOnlyList<ChatConnectorBinding> bindings);
    }

    /// <summary>
    /// One Claude tool as the model sees it. <see cref="InputSchemaJson"/> is a JSON
    /// Schema object (<c>{"type":"object",...}</c>) kept as a JSON string so the
    /// connector contract stays free of provider SDK wire types.
    /// </summary>
    public sealed record ChatToolDefinition(string Name, string Description, string InputSchemaJson)
    {
        /// <summary>
        /// True for tools whose results carry a
        /// <see cref="ChatToolResult.ConfirmationRequest"/> (plan tools). The tool
        /// loop executes a turn's tool calls SERIALLY when any requested tool sets
        /// this, so at most one proposal parks awaiting confirmation at a time.
        /// </summary>
        public bool RequiresConfirmation { get; init; }
    }

    /// <summary>
    /// The outcome of one tool execution. <see cref="TextPayload"/> is the JSON string
    /// returned to the model as the tool result (or the error text when
    /// <see cref="IsError"/>). Media references travel to transports (the chat
    /// middleware relays them as SSE <c>media</c> events); a vision image travels to
    /// the MODEL (the tool loop attaches it to the <c>tool_result</c> as a base64
    /// image block). Confirmation requests are carried for the plan slice that
    /// consumes them.
    /// </summary>
    public sealed record ChatToolResult
    {
        /// <summary>The tool result content fed back to the model (JSON string, or error text).</summary>
        public required string TextPayload { get; init; }

        /// <summary>Marks the result as a tool error (<c>is_error</c> on the wire); the model sees it and recovers.</summary>
        public bool IsError { get; init; }

        /// <summary>
        /// Media rows the result references (media connectors). The tool loop emits
        /// them as a <see cref="ChatToolMediaActivity"/> stream event after the
        /// result phase; they never enter the model conversation themselves.
        /// </summary>
        public IReadOnlyList<ChatToolMediaReference>? MediaReferences { get; init; }

        /// <summary>
        /// An image to attach to the <c>tool_result</c> content as a base64 vision
        /// block (media connectors with <c>chat-media-vision: enabled</c>). Null
        /// means the tool result is text-only and no bytes leave the server.
        /// </summary>
        public ChatToolVisionImage? VisionImage { get; init; }

        /// <summary>
        /// A gated write awaiting user confirmation (plan connectors). The tool loop
        /// does NOT feed <see cref="TextPayload"/> back to the model: it relays the
        /// request to transports (SSE <c>confirmation</c> event), PARKS on
        /// <see cref="ChatToolConfirmationRequest.ResolveAsync"/> until the user
        /// confirms or denies (or the timeout denies), and feeds the outcome's result
        /// back instead. Producing this result must not have written anything.
        /// </summary>
        public ChatToolConfirmationRequest? ConfirmationRequest { get; init; }

        /// <summary>
        /// A live view for the CLIENT (view tools). The tool loop emits it as a
        /// <see cref="ChatToolViewActivity"/> after the result phase (the chat middleware
        /// relays it as the SSE <c>view</c> event); it never enters the model conversation,
        /// which gets <see cref="TextPayload"/> only. Ignored on an <see cref="IsError"/> result.
        /// </summary>
        public ChatViewSpec? View { get; init; }

        /// <summary>
        /// A proposal to pin a shown view to a dashboard (<see cref="ChatViewTools.PinToDashboard"/>).
        /// Emitted as a <see cref="ChatToolPinProposalActivity"/> after the result phase (SSE
        /// <c>pin-proposal</c>). Producing it must not have written anything: the user's click
        /// saves the pin, through the client, under the user's identity. Ignored on an
        /// <see cref="IsError"/> result.
        /// </summary>
        public ChatViewPinProposal? PinProposal { get; init; }
    }

    /// <summary>
    /// A media row a tool result points at, relayed to transports so clients can
    /// render the media alongside the answer. <see cref="MediaReference"/> is the
    /// client-usable reference: the stored URL for URL-mode bindings, or an opaque
    /// <c>bifrost-media://&lt;table&gt;/&lt;id&gt;</c> reference resolved by the
    /// auth-gated media fetch endpoint for binary-mode bindings — the reference
    /// carries no secret because the endpoint re-authorizes the row on every fetch.
    /// <see cref="ContentType"/> is set only when the server has seen the bytes
    /// (vision loads); binary fetches sniff it at request time.
    /// </summary>
    public sealed record ChatToolMediaReference(
        string Table, string Column, object RowId, string? ContentType, string MediaReference, string? Caption);

    /// <summary>
    /// Image bytes a tool result sends to the model as vision input.
    /// <see cref="MediaType"/> is the sniffed image media type (e.g.
    /// <c>image/png</c>); connectors must only attach recognized image formats.
    /// </summary>
    public sealed record ChatToolVisionImage(byte[] Data, string MediaType);

    /// <summary>
    /// A proposed gated write a plan tool wants the user to confirm. The proposal is
    /// data-only for transports (<see cref="Table"/>/<see cref="Operation"/>/
    /// <see cref="Rows"/>/<see cref="Summary"/> travel as the SSE <c>confirmation</c>
    /// event); <see cref="ResolveAsync"/> is the connector-supplied continuation the
    /// tool loop parks on. It completes when the user's decision arrives (or the
    /// timeout denies), EXECUTES the confirmed write inside the connector — under the
    /// original caller's context, through the mutation-intent seam — and returns the
    /// tool result to feed back to the model. <see cref="ConfirmationId"/> is
    /// single-use, cryptographically random, and bound to the requesting identity and
    /// conversation (see <see cref="ChatPlanConfirmationRegistry"/>).
    /// </summary>
    public sealed record ChatToolConfirmationRequest
    {
        /// <summary>The single-use confirmation id transports resolve against.</summary>
        public required string ConfirmationId { get; init; }

        /// <summary>The target table's GraphQL name (client display; execution is bound internally).</summary>
        public required string Table { get; init; }

        /// <summary>The proposed operation: <c>insert</c>, <c>update</c>, or <c>delete</c>.</summary>
        public required string Operation { get; init; }

        /// <summary>The proposed rows exactly as validated, keyed by GraphQL column name.</summary>
        public required IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows { get; init; }

        /// <summary>A one-line human-readable rendering of the proposal.</summary>
        public required string Summary { get; init; }

        /// <summary>
        /// Parks until the user's decision (or the timeout) resolves the proposal,
        /// executes an approved write, and returns the outcome. Cancellation of the
        /// request token is caller teardown and must propagate as
        /// <see cref="OperationCanceledException"/> — nothing is written.
        /// </summary>
        public required Func<CancellationToken, Task<ChatToolConfirmationOutcome>> ResolveAsync { get; init; }
    }

    /// <summary>
    /// The resolution of a parked confirmation: the user's decision plus the tool
    /// result the loop feeds back to the model — the approved write's outcome, a
    /// declined (non-error) result the model continues from, or an <c>is_error</c>
    /// result when the approved write was vetoed by the mutation pipeline (in which
    /// case NOTHING was written: the batch is one transaction).
    /// </summary>
    public sealed record ChatToolConfirmationOutcome(bool Approved, string? Reason, ChatToolResult Result)
    {
        /// <summary>
        /// The number of rows an approved write changed, 0 when the server rejected it; null when
        /// the proposal was declined or the connector did not say.
        /// </summary>
        public int? AffectedRows { get; init; }
    }

    /// <summary>
    /// A tool failure whose message is MODEL-VISIBLE BY DESIGN. Connectors throw this
    /// for validation feedback the model should read and act on (bad arguments, an
    /// unknown tool, a row it may not touch). Every other exception type is sanitized
    /// before it reaches the provider: the model sees only the tool name and the
    /// exception's TYPE name, never the raw message — exception messages routinely
    /// carry connection strings, table internals, and other server-side detail that
    /// must not leave the box. Author messages accordingly: this text goes off-box.
    /// </summary>
    public sealed class ChatToolInputException : Exception
    {
        public ChatToolInputException(string message, Exception? innerException = null)
            : base(message, innerException)
        {
        }
    }

    /// <summary>
    /// Executes tool calls for ONE request: implementations are bound to a caller's
    /// endpoint and auth context at creation (<see cref="ChatToolSet.CreateExecutor"/>), so the
    /// completion layer can run tools without ever holding an identity of its own.
    /// </summary>
    public interface IChatToolExecutor
    {
        /// <inheritdoc cref="IChatConnector.ExecuteAsync"/>
        Task<ChatToolResult> ExecuteAsync(string toolName, string inputJson, CancellationToken cancellationToken);
    }
}
