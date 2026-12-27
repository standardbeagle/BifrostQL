using System.Net;
using System.Text.Json;
using Anthropic.Models.Messages;
using Anthropic.Services;
using BifrostQL.Core.Modules.Chat;
using FluentAssertions;
using NSubstitute;
using Xunit;

namespace BifrostQL.Server.Test
{
    /// <summary>
    /// Invariant 3 (.claude/rules/protocol-adapter-security.md) on the chat wire: no
    /// Bifrost-internal exception message may be forwarded verbatim to a client.
    ///
    /// <para>There is no type-level signal separating a curated user-facing
    /// <c>BifrostExecutionError</c> from one carrying schema or infrastructure detail —
    /// <c>TenantFilterTransformer</c> proves it, tagging a denial with the same
    /// <c>AccessDeniedCode</c> the policy transformer uses while embedding the fully
    /// qualified table name and the tenant context-key name in the message. Nor is
    /// <c>InvalidOperationException.Message</c> curated for a wire. Both must be logged
    /// server-side and answered with an adapter-owned, generic message.</para>
    ///
    /// <para>Status codes are deliberately unchanged: 403 for a denial and 404 for a
    /// missing conversation are the actionable, non-enumerating signals the caller needs.
    /// Only the MESSAGE is sanitized.</para>
    /// </summary>
    public sealed class ChatErrorSanitizationTests : IAsyncLifetime
    {
        private readonly ChatEndpointHost _h = new();

        public ValueTask InitializeAsync() => new(_h.InitializeAsync());
        public async ValueTask DisposeAsync() => await _h.DisposeAsync();

        [Fact]
        public async Task A_tenant_denial_does_not_leak_the_table_or_context_key_name()
        {
            var client = await _h.StartAsync();
            var conversationId = await _h.CreateConversationAsync(client, "tenant-a");

            // Authenticated but tenant-less: TenantFilterTransformer throws
            // "Tenant context required but not found. Expected 'tenant_id' in user context
            //  for table 'main.messages'." tagged AccessDeniedCode.
            using var response = await client.SendAsync(ChatEndpointHost.Post(
                $"/_chat/conversations/{conversationId}/messages", new { content = "no tenant" },
                "user-x", tenant: null));

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);

            var message = await ErrorMessage(response);
            message.Should().NotBeNullOrWhiteSpace("a denial still needs an actionable answer");
            message.Should().NotContain("messages", "the wire must not name a table");
            message.Should().NotContain("conversations", "the wire must not name a table");
            message.Should().NotContain("main.", "the wire must not name a schema");
            message.Should().NotContain("tenant_id", "the wire must not name a context key or column");
        }

        [Fact]
        public async Task A_conversation_create_denial_does_not_leak_internal_detail()
        {
            var client = await _h.StartAsync();

            using var response = await client.SendAsync(ChatEndpointHost.Post(
                "/_chat/conversations", new { title = "t" }, "user-x", tenant: null));

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);

            var message = await ErrorMessage(response);
            message.Should().NotContain("conversations");
            message.Should().NotContain("main.");
            message.Should().NotContain("tenant_id");
        }

        [Fact]
        public async Task A_not_found_conversation_keeps_its_adapter_owned_message()
        {
            // The 404 path already answers with a message this adapter owns; sanitizing the
            // others must not collapse it into the same opaque string, or the endpoint loses
            // the one distinction that is genuinely useful to a caller.
            var client = await _h.StartAsync();

            using var response = await client.SendAsync(ChatEndpointHost.Post(
                "/_chat/conversations/999999/messages", new { content = "hi" }, "user-a", "tenant-a"));

            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ErrorMessage(response)).Should().Be("Conversation not found.");
        }

        // ---- tool faults reach the model as a type name ----------------------------------

        /// <summary>
        /// The real tool loop (<see cref="AnthropicChatCompletionService"/>, only the SDK's message
        /// service faked) over the real middleware and the built-in view connector: one
        /// <c>show_chart</c> call per message, then a closing text turn. Returns the tool_result
        /// text each message fed the model.
        /// </summary>
        private List<string> ScriptShowChart(string inputJson)
        {
            var toolResults = new List<string>();
            _h.Fake.OptionsScript = (history, options, ct) =>
            {
                var turn = 0;
                var messages = Substitute.For<IMessageService>();
                messages.CreateStreaming(Arg.Any<MessageCreateParams>(), Arg.Any<CancellationToken>())
                    .Returns(call =>
                    {
                        turn++;
                        if (turn == 1)
                            return Stream(
                                Event("""{"type":"message_start","message":{"id":"m1","type":"message","role":"assistant","model":"claude-opus-4-8","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":1,"output_tokens":0}}}"""),
                                Event("""{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_1","name":"TOOL","input":{}}}""".Replace("TOOL", ChatViewTools.ShowChart)),
                                Event(JsonSerializer.Serialize(new Dictionary<string, object?>
                                {
                                    ["type"] = "content_block_delta",
                                    ["index"] = 0,
                                    ["delta"] = new Dictionary<string, object?> { ["type"] = "input_json_delta", ["partial_json"] = inputJson },
                                })),
                                Event("""{"type":"content_block_stop","index":0}"""),
                                Event("""{"type":"message_delta","delta":{"stop_reason":"tool_use","stop_sequence":null},"usage":{"output_tokens":1}}"""));
                        var request = call.Arg<MessageCreateParams>();
                        request.Messages[^1].Content.TryPickContentBlockParams(out var blocks).Should().BeTrue();
                        blocks![0].TryPickToolResult(out var toolResult).Should().BeTrue();
                        toolResult!.Content!.TryPickString(out var text).Should().BeTrue();
                        toolResults.Add(text!);
                        return Stream(
                            Event("""{"type":"message_start","message":{"id":"m2","type":"message","role":"assistant","model":"claude-opus-4-8","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":1,"output_tokens":0}}}"""),
                            Event("""{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Done."}}"""),
                            Event("""{"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":1}}"""));
                    });
                var service = new AnthropicChatCompletionService(messages, new ChatCompletionOptions { ApiKey = "sk-test" });
                return service.StreamAsync(history, options, ct);
            };
            return toolResults;
        }

        private static RawMessageStreamEvent Event(string json) => JsonSerializer.Deserialize<RawMessageStreamEvent>(json)!;

        private static async IAsyncEnumerable<RawMessageStreamEvent> Stream(params RawMessageStreamEvent[] events)
        {
            foreach (var e in events)
            {
                await Task.Yield();
                yield return e;
            }
        }

        [Fact]
        public async Task A_view_tool_fault_reaches_the_model_as_the_type_name_only()
        {
            await _h.ExecAsync(
                "CREATE TABLE sales_ledger (id INTEGER PRIMARY KEY, tenant_id TEXT NOT NULL, region TEXT NOT NULL, total REAL NOT NULL)");
            await _h.ExecAsync("INSERT INTO sales_ledger (tenant_id, region, total) VALUES ('tenant-a', 'west', 4242)");
            var client = await _h.StartAsync(
                extraMetadata: new[] { "*.sales_ledger { chat-connector: explore; tenant-filter: tenant_id }" });
            var toolResults = ScriptShowChart(
                """{"table":"sales_ledger","chartType":"bar","dimension":{"column":"region"},"measures":[{"fn":"sum","column":"total"}]}""");
            var conversationId = await _h.CreateConversationAsync(client, "tenant-a");

            // Paired control: the same call reads the seeded total while the table exists.
            using (var ok = await _h.PostMessageAsync(client, conversationId, "Chart it."))
                SseReader.Parse(await ok.Content.ReadAsStringAsync()).Select(e => e.Name).Should().Contain("view");
            toolResults.Should().ContainSingle().Which.Should().Contain("4242");

            // An internal fault: the database no longer has the table the model was built from, so
            // the read fails with the driver's text, which names the table.
            await _h.ExecAsync("DROP TABLE sales_ledger");
            using var failed = await _h.PostMessageAsync(client, conversationId, "Chart it again.");
            var events = SseReader.Parse(await failed.Content.ReadAsStringAsync());

            toolResults.Should().HaveCount(2);
            toolResults[1].Should().Be("Tool 'show_chart' failed: BifrostExecutionError.",
                "the model reads the tool name and the exception type, nothing else");
            var toolEvents = string.Join("\n", events.Where(e => e.Name == "tool").Select(e => e.Data.GetRawText()));
            toolEvents.Should().Contain("failed: BifrostExecutionError.").And.NotContain("no such table");
            events.Select(e => e.Name).Should().NotContain("view", "a failed tool shows nothing");
            events.Last().Name.Should().Be("done", "the stream survives the fault");
        }

        private static async Task<string> ErrorMessage(HttpResponseMessage response)
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return doc.RootElement.GetProperty("message").GetString() ?? string.Empty;
        }
    }
}
