using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using BifrostQL.Core.Modules.Chat;

namespace BifrostQL.UI.E2E.Host;

/// <summary>
/// A deterministic stand-in for the model, over the E-commerce quickstart's <c>orders</c> table. It
/// runs the same tool loop the Anthropic service does, through the request's own
/// <see cref="IChatToolExecutor"/> (so the real view connector validates the input and reads the
/// rows), and relays the loop's events in the same order:
/// <list type="bullet">
/// <item>a question naming a dashboard: <c>build_dashboard</c> (a chart tile and a table tile), then
/// <c>pin_to_dashboard</c> with the dashboard's viewId;</item>
/// <item>any other question: <c>show_chart</c>, the sum of <c>total</c> per <c>status</c> as bars.</item>
/// </list>
/// </summary>
internal sealed class ScriptedChatModel : IChatCompletionService
{
    public const string PinnedDashboard = "Order review";

    private static readonly JsonObject Chart = new()
    {
        ["table"] = "orders",
        ["title"] = "Order totals by status",
        ["chartType"] = "bar",
        ["dimension"] = new JsonObject { ["column"] = "status" },
        ["measures"] = new JsonArray(new JsonObject { ["fn"] = "sum", ["column"] = "total" }),
    };

    private static readonly JsonObject Dashboard = new()
    {
        ["title"] = "Orders at a glance",
        ["tiles"] = new JsonArray(
            new JsonObject { ["kind"] = "chart", ["args"] = Chart.DeepClone(), ["w"] = 6, ["h"] = 6 },
            new JsonObject
            {
                ["kind"] = "table",
                ["args"] = new JsonObject
                {
                    ["table"] = "orders",
                    ["title"] = "Orders",
                    ["columns"] = new JsonArray("order_id", "status", "total"),
                },
                ["w"] = 6,
                ["h"] = 6,
            }),
    };

    public async IAsyncEnumerable<ChatCompletionEvent> StreamAsync(
        IReadOnlyList<ChatCompletionMessage> history,
        ChatCompletionRequestOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var tools = options?.Tools ?? throw new ChatCompletionException(
            "The scripted model needs the view tools: the profile exposes no chat-connector table.", retryable: false);
        var question = history.LastOrDefault(m => m.Role == ChatMessageRoles.User)?.Content ?? "";
        var text = new StringBuilder();

        ChatCompletionDelta Say(string delta)
        {
            text.Append(delta);
            return new ChatCompletionDelta(delta);
        }

        if (question.Contains("dashboard", StringComparison.OrdinalIgnoreCase))
        {
            yield return Say("Here is a dashboard of your orders. ");
            string? viewId = null;
            await foreach (var e in RunToolAsync(tools, ChatViewTools.BuildDashboard, Dashboard, cancellationToken))
            {
                if (e is ChatToolViewActivity view)
                    viewId = view.View.ViewId;
                yield return e;
            }
            if (viewId is not null)
            {
                var pin = new JsonObject { ["viewId"] = viewId, ["dashboard"] = PinnedDashboard, ["title"] = "Orders at a glance" };
                await foreach (var e in RunToolAsync(tools, ChatViewTools.PinToDashboard, pin, cancellationToken))
                    yield return e;
                yield return Say("Click a bar to filter the table. I can pin it to your dashboards too.");
            }
        }
        else
        {
            yield return Say("Here are the order totals for each status. ");
            await foreach (var e in RunToolAsync(tools, ChatViewTools.ShowChart, Chart, cancellationToken))
                yield return e;
            yield return Say("Click a bar to see its orders.");
        }

        yield return new ChatCompletionResult(text.ToString(), ChatCompletionStopReason.Complete, null, 0, 0);
    }

    /// <summary>One tool round-trip, with the events the real loop emits around it.</summary>
    private static async IAsyncEnumerable<ChatCompletionEvent> RunToolAsync(
        ChatCompletionToolOptions tools, string name, JsonObject input, [EnumeratorCancellation] CancellationToken ct)
    {
        var inputJson = input.ToJsonString();
        yield return new ChatToolActivity(name, ChatToolPhase.Call, inputJson);
        ChatToolResult result;
        try
        {
            result = await tools.Executor.ExecuteAsync(name, inputJson, ct);
        }
        catch (ChatToolInputException refused)
        {
            result = new ChatToolResult { TextPayload = refused.Message, IsError = true };
        }
        yield return new ChatToolActivity(name, ChatToolPhase.Result, Summary(result.TextPayload));
        if (result.IsError)
            yield break;
        if (result.View is not null)
            yield return new ChatToolViewActivity(name, result.View);
        if (result.PinProposal is not null)
            yield return new ChatToolPinProposalActivity(name, result.PinProposal);
    }

    // The real loop's summary is a truncated rendering too: display material, not the payload.
    private static string Summary(string payload) => payload.Length > 200 ? payload[..200] + "…" : payload;
}
