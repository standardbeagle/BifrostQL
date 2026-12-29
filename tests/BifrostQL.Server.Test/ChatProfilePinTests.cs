using System.Net;
using System.Security.Claims;
using System.Text.Json;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Chat;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace BifrostQL.Server.Test
{
    /// <summary>
    /// <see cref="BifrostChatOptions.Profile"/>: the chat mount runs every request under a profile
    /// the server pins, so the tools the model receives and every read they run carry that
    /// profile's overlay (here: <c>notes.secret</c> hidden). The client cannot pick another profile
    /// with the GraphQL selectors (<c>X-BifrostQL-Profile</c>, <c>?profile=</c>), and a caller
    /// without the profile's <c>requireRole</c> is refused with 403 before the body is read.
    /// </summary>
    public sealed class ChatProfilePinTests : IAsyncLifetime
    {
        private const string Sanitized = "sanitized";
        private const string Raw = "raw";
        private const string Gated = "gated";
        private const string GateRole = "analyst";

        private static readonly string[] HideSecret = { "*.notes.secret { visibility: hidden }" };

        private readonly ChatEndpointHost _h = new();

        public async ValueTask InitializeAsync()
        {
            await _h.InitializeAsync();
            await _h.ExecAsync(
                "CREATE TABLE notes (id INTEGER PRIMARY KEY, tenant_id TEXT NOT NULL, title TEXT NOT NULL, secret TEXT NULL)");
            await _h.ExecAsync(
                "INSERT INTO notes VALUES (1, 'tenant-a', 'Q3 plan', 'launch code 4471'), (2, 'tenant-b', 'other', 'b-secret')");
        }

        public async ValueTask DisposeAsync() => await _h.DisposeAsync();

        private Task<HttpClient> StartAsync(string? profile, BodyProbe? probe = null) => _h.StartAsync(
            extraMetadata: new[] { "*.notes { chat-connector: explore; tenant-filter: tenant_id }" },
            configureEndpoints: o =>
            {
                o.AddProfile(new BifrostProfile { Name = Sanitized, Modules = Array.Empty<string>(), Metadata = HideSecret });
                o.AddProfile(new BifrostProfile { Name = Raw, Modules = Array.Empty<string>() });
                o.AddProfile(new BifrostProfile
                {
                    Name = Gated, Modules = Array.Empty<string>(), Metadata = HideSecret, RequireRole = GateRole,
                });
            },
            configureChat: o => o.Profile = profile,
            configureApp: probe is null ? null : app => app.Use(async (context, next) =>
            {
                context.Request.Body = new BodyProbe.Stream(context.Request.Body, probe);
                await next(context);
            }));

        /// <summary>Records whether anything read the request body.</summary>
        private sealed class BodyProbe
        {
            public int Reads;

            public sealed class Stream : System.IO.Stream
            {
                private readonly System.IO.Stream _inner;
                private readonly BodyProbe _probe;
                public Stream(System.IO.Stream inner, BodyProbe probe) { _inner = inner; _probe = probe; }
                public override bool CanRead => true;
                public override bool CanSeek => false;
                public override bool CanWrite => false;
                public override long Length => throw new NotSupportedException();
                public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
                public override void Flush() { }
                public override int Read(byte[] buffer, int offset, int count)
                {
                    Interlocked.Increment(ref _probe.Reads);
                    return _inner.Read(buffer, offset, count);
                }
                public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
                {
                    Interlocked.Increment(ref _probe.Reads);
                    return _inner.ReadAsync(buffer, cancellationToken);
                }
                public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                    => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
                public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
                public override void SetLength(long value) => throw new NotSupportedException();
                public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            }
        }

        /// <summary>Posts one message carrying the client's profile selection; returns the tool set the model got.</summary>
        private async Task<ChatCompletionToolOptions> ToolsOfOneTurnAsync(HttpClient client, string selector)
        {
            var conversationId = await _h.CreateConversationAsync(client, "tenant-a");
            _h.Fake.OptionsCalls.Clear();
            var path = $"/_chat/conversations/{conversationId}/messages" + (selector == "query" ? $"?profile={Raw}" : "");
            using var request = ChatEndpointHost.Post(path, new { content = "what notes?" }, "user-of-tenant-a", "tenant-a");
            if (selector == "header")
                request.Headers.Add("X-BifrostQL-Profile", Raw);
            if (selector == "header-default")
                request.Headers.Add("X-BifrostQL-Profile", ProfileNames.System.Default);
            using var response = await client.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            SseReader.Parse(await response.Content.ReadAsStringAsync()).Last().Name.Should().Be("done");
            return _h.Fake.OptionsCalls.Should().ContainSingle().Which!.Tools
                .Should().BeOfType<ChatCompletionToolOptions>().Which;
        }

        private static string ExploreSchema(ChatCompletionToolOptions tools)
            => tools.Tools.Single(t => t.Name == "explore_notes").InputSchemaJson;

        [Theory]
        [InlineData("none")]
        [InlineData("header")]
        [InlineData("query")]
        [InlineData("header-default")]
        public async Task A_pinned_profile_shapes_the_tools_and_their_reads_whatever_the_client_selects(string selector)
        {
            var client = await StartAsync(Sanitized);

            var tools = await ToolsOfOneTurnAsync(client, selector);

            var schema = ExploreSchema(tools);
            schema.Should().Contain("\"title\"").And.NotContain("secret");
            var result = await tools.Executor.ExecuteAsync("explore_notes", "{}", CancellationToken.None);
            result.TextPayload.Should().Contain("Q3 plan").And.NotContain("launch code").And.NotContain("secret");
            var named = () => tools.Executor.ExecuteAsync("explore_notes", """{"columns":["secret"]}""", CancellationToken.None);
            await named.Should().ThrowAsync<ChatToolInputException>();
        }

        [Fact]
        public async Task Without_a_pin_the_same_mount_publishes_the_column()
        {
            // Control for the theory above: the base model publishes notes.secret, and the
            // client's header is not a chat selector either way.
            var client = await StartAsync(profile: null);

            var tools = await ToolsOfOneTurnAsync(client, "header");

            ExploreSchema(tools).Should().Contain("\"secret\"");
            var result = await tools.Executor.ExecuteAsync("explore_notes", "{}", CancellationToken.None);
            result.TextPayload.Should().Contain("launch code 4471");
        }

        [Theory]
        [InlineData("/_chat/conversations")]
        [InlineData("/_chat/conversations/1/messages")]
        public async Task A_caller_without_the_pinned_profiles_role_is_403_before_the_body_is_read(string path)
        {
            var probe = new BodyProbe();
            var client = await StartAsync(Gated, probe);
            _h.Fake.Calls.Clear();

            using var response = await client.SendAsync(
                ChatEndpointHost.Post(path, new { title = "nope", content = "nope" }, "user-of-tenant-a", "tenant-a"));

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            body.RootElement.GetProperty("code").GetString().Should().Be("forbidden");
            body.RootElement.GetProperty("message").GetString().Should().Be("The caller may not use this chat.");
            (await response.Content.ReadAsStringAsync()).Should().NotContain(Gated).And.NotContain(GateRole);
            probe.Reads.Should().Be(0, "the role gate answers before the body is read");
            _h.Fake.Calls.Should().BeEmpty();
            (await _h.ScalarAsync("SELECT COUNT(*) FROM conversations")).Should().Be(0L);
        }

        [Fact]
        public async Task A_caller_with_the_pinned_profiles_role_is_served()
        {
            // Control for the 403: the same request with the role reads the body and creates.
            var probe = new BodyProbe();
            var client = await StartAsync(Gated, probe);
            using var request = ChatEndpointHost.Post("/_chat/conversations", new { title = "yes" }, "user-of-tenant-a", "tenant-a");
            request.Headers.Add(HeaderAuthHandler.RoleHeader, GateRole);

            using var response = await client.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            probe.Reads.Should().BeGreaterThan(0);
            (await _h.ScalarAsync("SELECT COUNT(*) FROM conversations WHERE title = 'yes'")).Should().Be(1L);
        }

        [Fact]
        public async Task A_pinned_profile_the_registry_does_not_hold_stops_the_host()
        {
            var start = () => StartAsync("sanitised");

            (await start.Should().ThrowAsync<InvalidOperationException>())
                .WithMessage("UseBifrostChat: BifrostChatOptions.Profile names profile 'sanitised', which is not registered*");
        }

        // ---- the binding rule itself ------------------------------------------------

        private static readonly BifrostProfile Pinned = new() { Name = Sanitized, Modules = Array.Empty<string>() };

        private static ClaimsPrincipal User(params string[] roles) => new(new ClaimsIdentity(
            roles.Select(r => new Claim(ClaimTypes.Role, r)).Prepend(new Claim(ClaimTypes.NameIdentifier, "u")), "Test"));

        [Fact]
        public void Stamp_overwrites_nothing_but_the_profile_key_and_stamps_the_pin()
        {
            var context = new Dictionary<string, object?> { ["tenant_id"] = "t1" };

            ChatProfileBinding.Stamp(Pinned, User(), context, null).Should().Be(ProfilePinOutcome.Stamped);

            context[BifrostProfile.UserContextKey].Should().BeSameAs(Pinned);
            context["tenant_id"].Should().Be("t1");
        }

        [Fact]
        public void Stamp_refuses_a_different_profile_the_identity_projection_stamped()
        {
            var other = new BifrostProfile { Name = "other", Modules = Array.Empty<string>() };
            var context = new Dictionary<string, object?> { [BifrostProfile.UserContextKey] = other };

            ChatProfileBinding.Stamp(Pinned, User(), context, null).Should().Be(ProfilePinOutcome.Refused);
            context[BifrostProfile.UserContextKey].Should().BeSameAs(other);

            // The system default and the same profile are not a conflicting pin.
            var asDefault = new Dictionary<string, object?> { [BifrostProfile.UserContextKey] = BifrostProfile.SystemDefault };
            ChatProfileBinding.Stamp(Pinned, User(), asDefault, null).Should().Be(ProfilePinOutcome.Stamped);
            var same = new Dictionary<string, object?> { [BifrostProfile.UserContextKey] = Pinned };
            ChatProfileBinding.Stamp(Pinned, User(), same, null).Should().Be(ProfilePinOutcome.Stamped);
        }

        [Fact]
        public void Stamp_checks_requireRole_on_the_principal()
        {
            var gated = new BifrostProfile { Name = Gated, Modules = Array.Empty<string>(), RequireRole = GateRole };

            ChatProfileBinding.Stamp(gated, User("viewer"), new Dictionary<string, object?>(), null)
                .Should().Be(ProfilePinOutcome.Refused);
            ChatProfileBinding.Stamp(gated, null, new Dictionary<string, object?>(), null)
                .Should().Be(ProfilePinOutcome.Refused);
            ChatProfileBinding.Stamp(gated, User(GateRole), new Dictionary<string, object?>(), null)
                .Should().Be(ProfilePinOutcome.Stamped);
            ChatProfileBinding.Stamp(null, null, new Dictionary<string, object?>(), null)
                .Should().Be(ProfilePinOutcome.NotPinned);
        }
    }
}
