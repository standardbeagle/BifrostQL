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
    /// The built-in chat tools through the whole host: the middleware, the real tool loop and the
    /// default-registered connectors, with only the Anthropic SDK boundary scripted. Pins what the
    /// person on the other end is told: a confirmation card names only what the approved write does,
    /// media bytes stay on the server, a pin names a view of this conversation, and a blank answer
    /// does not end the conversation.
    /// </summary>
    public sealed class ChatEndpointToolLoopTests : IAsyncLifetime
    {
        private const string RowNotFound =
            "No proposal was made: a row it names does not exist or is not visible to the caller. " +
            "Look the rows up and use the primary keys they return.";

        private readonly ChatEndpointHost _h = new();
        private readonly Queue<RawMessageStreamEvent[]> _turns = new();
        private readonly List<MessageCreateParams> _requests = new();

        public async ValueTask InitializeAsync()
        {
            await _h.InitializeAsync();
            await _h.ExecAsync(
                """
                CREATE TABLE tickets (
                    id         INTEGER PRIMARY KEY,
                    region     TEXT NOT NULL,
                    subject    TEXT NULL,
                    status     TEXT NULL,
                    updated_by TEXT NULL,
                    receipt    BLOB NULL
                )
                """);
            await _h.ExecAsync(
                """
                INSERT INTO tickets (id, region, subject, status, receipt) VALUES
                    (1, 'tenant-a', 'Broken lamp', 'open', x'DEADBEEFDEADBEEF'),
                    (2, 'tenant-a', 'Late parcel', 'open', NULL),
                    (3, 'tenant-b', 'Not yours', 'open', NULL)
                """);

            var messages = Substitute.For<IMessageService>();
            messages.CreateStreaming(Arg.Any<MessageCreateParams>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    _requests.Add(call.Arg<MessageCreateParams>());
                    return Stream(_turns.Dequeue());
                });
            var loop = new AnthropicChatCompletionService(messages, new ChatCompletionOptions { ApiKey = "sk-test" });
            _h.Fake.OptionsScript = (history, options, ct) => loop.StreamAsync(history, options, ct);
        }

        public async ValueTask DisposeAsync() => await _h.DisposeAsync();

        private static readonly string[] Tickets =
        {
            "*.tickets { chat-connector: plan,explore; chat-plan-operations: insert,update,delete; tenant-filter: region }",
            "*.tickets.updated_by { populate: updated-by }",
            ":root { user-audit-key: user_id }",
        };

        // ---- the scripted model ---------------------------------------------------------

        private static async IAsyncEnumerable<RawMessageStreamEvent> Stream(RawMessageStreamEvent[] events)
        {
            foreach (var e in events)
            {
                await Task.Yield();
                yield return e;
            }
        }

        private static RawMessageStreamEvent Event(object json) =>
            JsonSerializer.Deserialize<RawMessageStreamEvent>(JsonSerializer.Serialize(json))!;

        private static RawMessageStreamEvent Start() => Event(new
        {
            type = "message_start",
            message = new
            {
                id = "msg_test", type = "message", role = "assistant", model = "claude-opus-4-8",
                content = Array.Empty<object>(), stop_reason = (string?)null, stop_sequence = (string?)null,
                usage = new { input_tokens = 1, output_tokens = 0 },
            },
        });

        private static RawMessageStreamEvent End(string stopReason) => Event(new
        {
            type = "message_delta",
            delta = new { stop_reason = stopReason, stop_sequence = (string?)null },
            usage = new { output_tokens = 1 },
        });

        /// <summary>The model's next turn calls one tool.</summary>
        private void ModelCalls(string tool, string input) => _turns.Enqueue(new[]
        {
            Start(),
            Event(new
            {
                type = "content_block_start", index = 0,
                content_block = new { type = "tool_use", id = $"toolu_{_turns.Count}", name = tool, input = new { } },
            }),
            Event(new { type = "content_block_delta", index = 0, delta = new { type = "input_json_delta", partial_json = input } }),
            End("tool_use"),
        });

        /// <summary>The model's next turn is its answer; an empty one streams no text at all.</summary>
        private void ModelAnswers(string text) => _turns.Enqueue(text.Length == 0
            ? new[] { Start(), End("end_turn") }
            : new[]
            {
                Start(),
                Event(new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text } }),
                End("end_turn"),
            });

        /// <summary>The tool result the model read at the start of its latest turn.</summary>
        private (string Text, bool IsError) LastToolResult()
        {
            _requests[^1].Messages[^1].Content.TryPickContentBlockParams(out var blocks).Should().BeTrue();
            blocks![0].TryPickToolResult(out var result).Should().BeTrue();
            result!.Content!.TryPickString(out var text).Should().BeTrue();
            return (text!, result.IsError == true);
        }

        /// <summary>
        /// Posts and reads to the turn's end, or to a confirmation card: nobody answers one here, so
        /// an unexpected card is returned at once and not waited out.
        /// </summary>
        private async Task<List<SseEvent>> AskAsync(HttpClient client, long conversation)
        {
            using var response = await _h.PostMessageAsync(
                client, conversation, "Please.", completion: HttpCompletionOption.ResponseHeadersRead);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
            var events = new List<SseEvent>();
            do
                events.Add(await SseReader.ReadNextAsync(reader));
            while (events[^1].Name is not ("done" or "error" or "confirmation"));
            if (events[^1].Name != "confirmation")
                await RequestEndedAsync(reader);
            return events;
        }

        private JsonElement InputSchema(string tool)
        {
            var definition = _h.Fake.OptionsCalls[^1]!.Tools!.Tools.Single(t => t.Name == tool);
            using var doc = JsonDocument.Parse(definition.InputSchemaJson);
            return doc.RootElement.Clone();
        }

        /// <summary>Posts, waits for the card, runs <paramref name="beforeApproval"/>, approves, and reads to the end.</summary>
        private async Task<(string ConfirmationId, List<SseEvent> After)> ApproveAsync(
            HttpClient client, long conversation, Func<Task>? beforeApproval = null)
        {
            using var response = await _h.PostMessageAsync(
                client, conversation, "Please.", completion: HttpCompletionOption.ResponseHeadersRead);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
            SseEvent evt;
            do
                evt = await SseReader.ReadNextAsync(reader);
            while (evt.Name is not ("confirmation" or "error" or "done"));
            evt.Name.Should().Be("confirmation", evt.Data.ToString());
            if (beforeApproval is not null)
                await beforeApproval();

            var id = evt.Data.GetProperty("confirmationId").GetString()!;
            using (var approve = await client.SendAsync(ChatEndpointHost.Post(
                $"/_chat/conversations/{conversation}/confirmations/{id}",
                new { approve = true }, "user-of-tenant-a", "tenant-a")))
                approve.StatusCode.Should().Be(HttpStatusCode.OK);

            var after = new List<SseEvent>();
            do
                after.Add(await SseReader.ReadNextAsync(reader));
            while (after[^1].Name is not ("done" or "error"));
            await RequestEndedAsync(reader);
            return (id, after);
        }

        /// <summary>
        /// Waits for the turn's request to end. The conversation takes its next message only then,
        /// which is after "done" is on the wire: a post in between is answered 409.
        /// </summary>
        private static Task RequestEndedAsync(StreamReader reader)
            => reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));

        // ---- the card says what is written ------------------------------------------------

        [Theory]
        [InlineData("plan_insert_tickets", """{"rows":[{"subject":"New","region":"tenant-b"}]}""", "region")]
        [InlineData("plan_update_tickets", """{"rows":[{"id":1,"region":"tenant-b"}]}""", "region")]
        [InlineData("plan_insert_tickets", """{"rows":[{"subject":"New","updated_by":"the boss"}]}""", "updated_by")]
        [InlineData("plan_update_tickets", """{"rows":[{"id":1,"updated_by":"the boss"}]}""", "updated_by")]
        public async Task A_column_the_server_sets_is_not_offered_and_is_refused_before_a_card(
            string tool, string input, string column)
        {
            var client = await _h.StartAsync(extraMetadata: Tickets);
            var conversation = await _h.CreateConversationAsync(client, "tenant-a");
            ModelCalls(tool, input);
            ModelAnswers("I cannot set that.");

            var events = await AskAsync(client, conversation);

            events.Select(e => e.Name).Should().Equal("message-accepted", "tool", "tool", "delta", "done");
            LastToolResult().Should().Be(($"Column '{column}' on 'tickets' is read-only. The server sets its value.", true));
            var offered = InputSchema(tool).GetProperty("properties").GetProperty("rows").GetProperty("items")
                .GetProperty("properties").EnumerateObject().Select(p => p.Name).ToList();
            offered.Should().NotContain(column).And.Contain(new[] { "subject", "status" }, "control: the writable columns stay");
        }

        [Theory]
        [InlineData("plan_update_tickets", """{"rows":[{"id":3,"status":"closed"}]}""")]
        [InlineData("plan_update_tickets", """{"rows":[{"id":99,"status":"closed"}]}""")]
        [InlineData("plan_update_tickets", """{"rows":[{"id":1,"status":"closed"},{"id":3,"status":"closed"}]}""")]
        [InlineData("plan_delete_tickets", """{"rows":[{"id":3}]}""")]
        [InlineData("plan_delete_tickets", """{"rows":[{"id":99}]}""")]
        public async Task A_row_the_caller_cannot_see_is_refused_before_a_card_like_one_that_does_not_exist(
            string tool, string input)
        {
            var client = await _h.StartAsync(extraMetadata: Tickets);
            var conversation = await _h.CreateConversationAsync(client, "tenant-a");
            ModelCalls(tool, input);
            ModelAnswers("I cannot find it.");

            var events = await AskAsync(client, conversation);

            events.Select(e => e.Name).Should().Equal("message-accepted", "tool", "tool", "delta", "done");
            LastToolResult().Should().Be((RowNotFound, true));
            (await _h.ScalarAsync("SELECT COUNT(*) FROM messages WHERE role = 'system'")).Should().Be(0L);
            (await _h.ScalarAsync("SELECT COUNT(*) FROM tickets WHERE status = 'open'")).Should().Be(3L);
        }

        [Fact]
        public async Task One_proposal_naming_a_row_twice_is_refused_before_a_card()
        {
            // The pipeline keeps the last change of a row named twice, so the card would list a
            // change that is not made.
            var client = await _h.StartAsync(extraMetadata: Tickets);
            var conversation = await _h.CreateConversationAsync(client, "tenant-a");
            ModelCalls("plan_update_tickets", """{"rows":[{"id":1,"status":"closed"},{"id":1,"status":"waiting"}]}""");
            ModelAnswers("One change per ticket, then.");

            var events = await AskAsync(client, conversation);

            events.Select(e => e.Name).Should().NotContain("confirmation");
            LastToolResult().Should().Be(
                ("No proposal was made: it names the same row twice. Name each row once, with all of its changes.", true));
        }

        [Fact]
        public async Task An_approved_update_writes_what_the_card_showed()
        {
            var client = await _h.StartAsync(extraMetadata: Tickets);
            var conversation = await _h.CreateConversationAsync(client, "tenant-a");
            ModelCalls("plan_update_tickets", """{"rows":[{"id":1,"status":"closed"},{"id":2,"status":"closed"}]}""");
            ModelAnswers("Closed both.");

            var (id, after) = await ApproveAsync(client, conversation);

            after.Select(e => e.Name).Should().Equal("confirmation-resolved", "tool", "delta", "done");
            LastToolResult().Should().Be(("""{"approved":true,"affected":2}""", false));
            (await _h.ScalarAsync("SELECT content FROM messages WHERE role = 'system'"))
                .Should().Be($"[plan proposal {id} (update on tickets): approved]");
            (await _h.ScalarAsync("SELECT COUNT(*) FROM tickets WHERE status = 'closed'")).Should().Be(2L);
        }

        [Fact]
        public async Task A_row_that_vanished_before_the_approval_is_counted_in_the_result_and_the_transcript()
        {
            var client = await _h.StartAsync(extraMetadata: Tickets);
            var conversation = await _h.CreateConversationAsync(client, "tenant-a");
            ModelCalls("plan_update_tickets", """{"rows":[{"id":1,"status":"closed"},{"id":2,"status":"closed"}]}""");
            ModelAnswers("Only one was closed.");

            var (id, after) = await ApproveAsync(client, conversation,
                beforeApproval: () => _h.ExecAsync("UPDATE tickets SET region = 'tenant-b' WHERE id = 2"));

            after.Select(e => e.Name).Should().Equal("confirmation-resolved", "tool", "delta", "done");
            LastToolResult().Should().Be((
                """{"approved":true,"affected":1,"proposed":2,"note":"1 of 2 proposed rows were affected; the rest changed or went away after the proposal. Tell the user."}""",
                false));
            (await _h.ScalarAsync("SELECT content FROM messages WHERE role = 'system'"))
                .Should().Be($"[plan proposal {id} (update on tickets): approved, 1 of 2 rows affected]");
        }

        [Fact]
        public async Task An_approved_write_the_server_rejects_is_recorded_as_affecting_no_row()
        {
            var client = await _h.StartAsync(extraMetadata: Tickets);
            await _h.ExecAsync(
                """
                CREATE TRIGGER tickets_refuse BEFORE UPDATE ON tickets WHEN NEW.status = 'closed'
                BEGIN SELECT RAISE(ABORT, 'secret rule'); END
                """);
            var conversation = await _h.CreateConversationAsync(client, "tenant-a");
            ModelCalls("plan_update_tickets", """{"rows":[{"id":1,"status":"closed"}]}""");
            ModelAnswers("The server refused it.");

            var (id, _) = await ApproveAsync(client, conversation);

            LastToolResult().IsError.Should().BeTrue();
            LastToolResult().Text.Should().Contain("NO rows were written").And.NotContain("secret rule");
            (await _h.ScalarAsync("SELECT content FROM messages WHERE role = 'system'"))
                .Should().Be($"[plan proposal {id} (update on tickets): approved, 0 of 1 rows affected]");
        }

        [Fact]
        public async Task An_approved_write_on_an_approval_table_is_reported_as_waiting()
        {
            // The table's own approval gate stores the rows as pending changes; "NO rows were
            // written" sent the model off to propose them again.
            await _h.ExecAsync(
                "CREATE TABLE pending_changes (id INTEGER PRIMARY KEY, \"table\" TEXT NOT NULL, op TEXT NOT NULL, " +
                "intended_payload TEXT NOT NULL, requester TEXT NULL, tenant TEXT NULL, requester_context TEXT NULL, " +
                "\"state\" TEXT NOT NULL, approver TEXT NULL, decided_at TEXT NULL, reason TEXT NULL)");
            var client = await _h.StartAsync(extraMetadata: Tickets.Append(
                "*.tickets { approval: enabled; approver-role: manager }").ToArray());
            var conversation = await _h.CreateConversationAsync(client, "tenant-a");
            ModelCalls("plan_update_tickets", """{"rows":[{"id":1,"status":"closed"}]}""");
            ModelAnswers("It waits for a manager.");

            var (id, _) = await ApproveAsync(client, conversation);

            LastToolResult().Should().Be((
                """{"approved":true,"affected":0,"proposed":1,"note":"The change is recorded and waits for a second approval by an authorized approver; no row has changed yet. Do not propose it again. Tell the user."}""",
                false));
            (await _h.ScalarAsync("SELECT COUNT(*) FROM pending_changes")).Should().Be(1L);
            (await _h.ScalarAsync("SELECT content FROM messages WHERE role = 'system'"))
                .Should().Be($"[plan proposal {id} (update on tickets): approved, 0 of 1 rows affected]");
        }

        // ---- binary columns stay on the server ----------------------------------------------

        [Theory]
        [InlineData("explore_tickets", """{"columns":["id","receipt"]}""", "columns")]
        [InlineData("explore_tickets", """{"filters":{"receipt":{"_eq":"x"}}}""", "filters")]
        [InlineData("explore_tickets", """{"sort":{"column":"receipt"}}""", "sort")]
        [InlineData("aggregate_tickets", """{"groupBy":["receipt"],"measures":[{"fn":"count"}]}""", "groupBy")]
        [InlineData("aggregate_tickets", """{"measures":[{"fn":"max","column":"receipt"}]}""", "measures")]
        [InlineData("show_grid", """{"table":"tickets","columns":["id","receipt"]}""", "columns")]
        [InlineData("show_chart", """{"table":"tickets","chartType":"bar","dimension":{"column":"receipt"},"measures":[{"fn":"count"}]}""", "dimension")]
        [InlineData("show_pivot", """{"table":"tickets","rowKeys":["receipt"],"pivotColumn":"status","valueColumn":"id","aggregate":"count"}""", "rowKeys")]
        public async Task A_binary_column_is_refused_by_every_read_tool(string tool, string input, string argument)
        {
            var client = await _h.StartAsync(extraMetadata: Tickets);
            var conversation = await _h.CreateConversationAsync(client, "tenant-a");
            ModelCalls(tool, input);
            ModelAnswers("I cannot read that column.");

            await AskAsync(client, conversation);

            LastToolResult().Should().Be(
                ($"Column 'receipt' cannot be used in '{argument}'; it holds binary data.", true));
        }

        [Fact]
        public async Task No_read_tool_offers_a_binary_column()
        {
            var client = await _h.StartAsync(extraMetadata: Tickets);
            var conversation = await _h.CreateConversationAsync(client, "tenant-a");
            ModelCalls("explore_tickets", """{"columns":["nope"]}""");
            ModelAnswers("No such column.");

            await AskAsync(client, conversation);

            LastToolResult().Text.Should().Contain("Unknown column 'nope'").And.Contain("subject").And.NotContain("receipt");
            foreach (var tool in _h.Fake.OptionsCalls[^1]!.Tools!.Tools.Where(t => !t.Name.StartsWith("plan_", StringComparison.Ordinal)))
                (tool.Description + tool.InputSchemaJson).Should().NotContain("receipt", tool.Name);
            InputSchema("explore_tickets").GetRawText().Should().Contain("subject", "control: the other columns are offered");
        }

        // ---- a pin names a view of this conversation ------------------------------------------

        [Fact]
        public async Task A_pin_is_proposed_only_for_a_view_of_this_conversation()
        {
            const string unknown =
                "No view in this conversation has that viewId. Show the view again and use the viewId the tool returns.";
            var client = await _h.StartAsync(extraMetadata: Tickets);
            var conversation = await _h.CreateConversationAsync(client, "tenant-a");
            var other = await _h.CreateConversationAsync(client, "tenant-a");
            ModelCalls("show_grid", """{"table":"tickets"}""");
            ModelAnswers("Here they are.");
            var viewId = (await AskAsync(client, conversation)).Single(e => e.Name == "view")
                .Data.GetProperty("viewId").GetString();

            // An id no view has.
            ModelCalls("pin_to_dashboard", """{"viewId":"v_0123456789abcdef0123456789abcdef","dashboard":"Desk"}""");
            ModelAnswers("I cannot pin that.");
            (await AskAsync(client, conversation)).Select(e => e.Name).Should().NotContain("pin-proposal");
            LastToolResult().Should().Be((unknown, true));

            // Another conversation's view reads the same.
            ModelCalls("pin_to_dashboard", $$"""{"viewId":"{{viewId}}","dashboard":"Desk"}""");
            ModelAnswers("I cannot pin that.");
            (await AskAsync(client, other)).Select(e => e.Name).Should().NotContain("pin-proposal");
            LastToolResult().Should().Be((unknown, true));

            // This conversation's view, shown in an earlier turn.
            ModelCalls("pin_to_dashboard", $$"""{"viewId":"{{viewId}}","dashboard":"Desk"}""");
            ModelAnswers("The pin is waiting for you.");
            (await AskAsync(client, conversation)).Single(e => e.Name == "pin-proposal")
                .Data.GetProperty("viewId").GetString().Should().Be(viewId);
        }

        // ---- a blank answer ---------------------------------------------------------------------

        [Theory]
        [InlineData("")]
        [InlineData(" \n ")]
        public async Task A_blank_answer_ends_in_a_provider_error_and_the_next_turn_works(string blank)
        {
            var client = await _h.StartAsync();
            var conversation = await _h.CreateConversationAsync(client, "tenant-a");
            ModelAnswers(blank);

            var last = (await AskAsync(client, conversation))[^1];

            last.Name.Should().Be("error");
            last.Data.GetProperty("code").GetString().Should().Be("provider-error");
            last.Data.GetProperty("message").GetString().Should().Be("The model returned an empty answer.");
            last.Data.GetProperty("retryable").GetBoolean().Should().BeTrue();
            (await _h.ScalarAsync("SELECT COUNT(*) FROM messages WHERE role = 'assistant'")).Should().Be(0L);

            ModelAnswers("Hello.");
            (await AskAsync(client, conversation))[^1].Name.Should().Be("done");
        }

        [Fact]
        public async Task A_blank_answer_after_an_approved_write_is_not_retryable()
        {
            // Sending the message again would propose the same insert again.
            var client = await _h.StartAsync(extraMetadata: Tickets);
            var conversation = await _h.CreateConversationAsync(client, "tenant-a");
            ModelCalls("plan_insert_tickets", """{"rows":[{"subject":"New","status":"open"}]}""");
            ModelAnswers("");

            var (_, after) = await ApproveAsync(client, conversation);

            after[^1].Name.Should().Be("error");
            after[^1].Data.GetProperty("code").GetString().Should().Be("provider-error");
            after[^1].Data.GetProperty("retryable").GetBoolean().Should().BeFalse();
        }

        [Fact]
        public async Task A_blank_row_already_stored_does_not_end_the_next_turn()
        {
            var client = await _h.StartAsync();
            var conversation = await _h.CreateConversationAsync(client, "tenant-a");
            await _h.ExecAsync(
                $"""
                INSERT INTO messages (tenant_id, conversation_id, role, content, created_at) VALUES
                    ('tenant-a', {conversation}, 'user', 'First question', '2026-01-01 00:00:00'),
                    ('tenant-a', {conversation}, 'assistant', '', '2026-01-01 00:00:01'),
                    ('tenant-a', {conversation}, 'system', '  ', '2026-01-01 00:00:02')
                """);
            ModelAnswers("Hello again.");

            (await AskAsync(client, conversation))[^1].Name.Should().Be("done");

            _h.Fake.Calls[^1].Select(m => m.Content).Should().Equal("First question", "Please.");
        }
    }
}
