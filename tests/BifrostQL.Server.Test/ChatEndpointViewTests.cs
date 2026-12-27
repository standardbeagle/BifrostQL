using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using BifrostQL.Core.Modules.Chat;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test
{
    /// <summary>
    /// The client-tools contract at the HTTP seam: a <see cref="ChatToolViewActivity"/> reaches the
    /// client as an SSE <c>view</c> event carrying the shared fixture's JSON exactly
    /// (<c>tests/Shared/chat-view-spec</c>, which <c>@bifrostql/react/chat</c> parses too), and a
    /// <see cref="ChatToolPinProposalActivity"/> as <c>pin-proposal</c>, both in stream order after
    /// the tool's result event. Neither is persisted: the assistant row stays the final text.
    /// </summary>
    public class ChatEndpointViewTests : IAsyncLifetime
    {
        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
        private readonly ChatEndpointHost _h = new();

        public ValueTask InitializeAsync() => new(_h.InitializeAsync());

        public async ValueTask DisposeAsync() => await _h.DisposeAsync();

        private static string Fixture(string name) => File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "chat-view-spec", name));

        /// <summary>The fixture as the view a connector would build: every field from the file.</summary>
        private static ChatToolViewActivity ViewFrom(string fixtureName)
        {
            using var doc = JsonDocument.Parse(Fixture(fixtureName));
            var root = doc.RootElement;
            ChatViewPreview? preview = null;
            if (root.TryGetProperty("preview", out var p))
                preview = new ChatViewPreview(
                    p.GetProperty("columns").EnumerateArray().Select(c => c.GetString()!).ToList(),
                    p.GetProperty("rows").EnumerateArray()
                        .Select(r => (IReadOnlyList<object?>)r.EnumerateArray().Select(v => (object?)v.Clone()).ToList())
                        .ToList(),
                    p.GetProperty("truncated").GetBoolean());
            var view = new ChatViewSpec(
                root.GetProperty("viewId").GetString()!,
                root.GetProperty("kind").GetString()!,
                root.GetProperty("title").GetString()!,
                root.GetProperty("spec"),
                preview);
            return new ChatToolViewActivity(root.GetProperty("toolName").GetString()!, view);
        }

        private static async IAsyncEnumerable<ChatCompletionEvent> Events(
            ChatCompletionEvent[] events, [EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var evt in events)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return evt;
            }
        }

        [Theory]
        [InlineData("chart.view.json")]
        [InlineData("grid.view.json")]
        [InlineData("pivot.view.json")]
        [InlineData("dashboard.view.json")]
        public async Task A_view_reaches_the_client_as_the_fixture_json(string fixtureName)
        {
            var client = await _h.StartAsync();
            var view = ViewFrom(fixtureName);
            _h.Fake.Script = (_, ct) => Events(new ChatCompletionEvent[]
            {
                new ChatToolActivity(view.ToolName, ChatToolPhase.Call, "{}"),
                new ChatToolActivity(view.ToolName, ChatToolPhase.Result, """{"groups":2}"""),
                view,
                new ChatCompletionDelta("Here it is."),
                new ChatCompletionResult("Here it is.", ChatCompletionStopReason.Complete, null, 1, 1),
            }, ct);
            var conversationId = await _h.CreateConversationAsync(client, "tenant-a");

            using var response = await _h.PostMessageAsync(client, conversationId, "Show me.");
            var events = SseReader.Parse(await response.Content.ReadAsStringAsync());

            events.Select(e => e.Name).Should().Equal(
                "message-accepted", "tool", "tool", "view", "delta", "done");
            var wire = events[3].Data;
            using var expected = JsonDocument.Parse(Fixture(fixtureName));
            // Same bytes as the fixture written by System.Text.Json: field order, values, escaping.
            wire.GetRawText().Should().Be(JsonSerializer.Serialize(expected.RootElement, Web));
            JsonNode.DeepEquals(JsonNode.Parse(wire.GetRawText()), JsonNode.Parse(Fixture(fixtureName)))
                .Should().BeTrue();

            (await _h.ScalarAsync("SELECT content FROM messages WHERE role = 'assistant'"))
                .Should().Be("Here it is.", "a view is never persisted in the transcript");
        }

        [Fact]
        public async Task A_view_without_a_preview_omits_the_field()
        {
            var client = await _h.StartAsync();
            var view = ViewFrom("grid.view.json");
            view.View.Preview.Should().BeNull();
            _h.Fake.Script = (_, ct) => Events(new ChatCompletionEvent[]
            {
                view,
                new ChatCompletionResult("", ChatCompletionStopReason.Complete, null, 1, 1),
            }, ct);
            var conversationId = await _h.CreateConversationAsync(client, "tenant-a");

            using var response = await _h.PostMessageAsync(client, conversationId, "Show me.");
            var events = SseReader.Parse(await response.Content.ReadAsStringAsync());

            events[1].Name.Should().Be("view");
            events[1].Data.TryGetProperty("preview", out _).Should().BeFalse();
            events[1].Data.GetProperty("spec").GetProperty("table").GetString().Should().Be("order_line");
        }

        [Fact]
        public async Task A_pin_proposal_reaches_the_client_as_the_fixture_json()
        {
            var client = await _h.StartAsync();
            using var fixture = JsonDocument.Parse(Fixture("pin-proposal.json"));
            var root = fixture.RootElement;
            _h.Fake.Script = (_, ct) => Events(new ChatCompletionEvent[]
            {
                new ChatToolPinProposalActivity(
                    root.GetProperty("toolName").GetString()!,
                    new ChatViewPinProposal(
                        root.GetProperty("viewId").GetString()!,
                        root.GetProperty("dashboard").GetString()!,
                        root.GetProperty("title").GetString())),
                new ChatCompletionResult("Proposed.", ChatCompletionStopReason.Complete, null, 1, 1),
            }, ct);
            var conversationId = await _h.CreateConversationAsync(client, "tenant-a");

            using var response = await _h.PostMessageAsync(client, conversationId, "Pin it.");
            var events = SseReader.Parse(await response.Content.ReadAsStringAsync());

            events.Select(e => e.Name).Should().Equal("message-accepted", "pin-proposal", "done");
            events[1].Data.GetRawText().Should().Be(JsonSerializer.Serialize(root, Web));
        }
    }
}
