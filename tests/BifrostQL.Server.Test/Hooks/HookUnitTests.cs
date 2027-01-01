using System.Net;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Server.Hooks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace BifrostQL.Server.Test.Hooks
{
    /// <summary>
    /// The inbound hooks' pieces that need no database: the await hub's waiter accounting, the
    /// session routes' cross-site check, the rate limiter's source key, the jsonb fit check and the
    /// function result reader.
    /// </summary>
    public sealed class HookUnitTests
    {
        // A listener whose LISTEN is in place at once and whose notifications the test sends.
        private sealed class FakeListener : IDbNotificationListener
        {
            private Action<string>? _onPayload;

            public void Send(string payload) => _onPayload?.Invoke(payload);

            public Task ListenAsync(string channel, Func<Task> onListening, Action onNotification, TimeSpan keepAlive,
                CancellationToken cancellationToken) => throw new NotSupportedException();

            public async Task ListenAsync(string channel, Func<Task> onListening, Action<string> onPayload, TimeSpan keepAlive,
                string applicationName, CancellationToken cancellationToken)
            {
                _onPayload = onPayload;
                await onListening();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
        }

        [Fact]
        public async Task A_notification_wakes_only_the_waiters_on_its_key()
        {
            var listener = new FakeListener();
            await using var hub = new HookAwaitHub("bifrost_await", 100, 10);
            await hub.EnsureListeningAsync(listener, TimeSpan.FromSeconds(5), CancellationToken.None);

            using var a = hub.Register(listener, "a", "ip:1").Wait!;
            using var a2 = hub.Register(listener, "a", "ip:2").Wait!;
            using var b = hub.Register(listener, "b", "ip:1").Wait!;
            var waitA = a.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            var waitA2 = a2.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            var waitB = b.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

            listener.Send("a");
            (await waitA).Should().BeTrue();
            (await waitA2).Should().BeTrue("every waiter on the key wakes");
            waitB.IsCompleted.Should().BeFalse("another key's notification does not wake b");
            listener.Send("b");
            (await waitB).Should().BeTrue();
        }

        [Fact]
        public async Task A_wait_that_hears_nothing_ends_false_at_its_deadline()
        {
            var listener = new FakeListener();
            await using var hub = new HookAwaitHub("bifrost_await", 100, 10);
            await hub.EnsureListeningAsync(listener, TimeSpan.FromSeconds(5), CancellationToken.None);
            using var wait = hub.Register(listener, "k", "ip:1").Wait!;
            (await wait.WaitAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None)).Should().BeFalse();
        }

        [Fact]
        public async Task Waiters_are_capped_per_caller_and_overall_and_a_disposed_wait_frees_its_slots()
        {
            var listener = new FakeListener();
            await using var hub = new HookAwaitHub("bifrost_await", maxWaiters: 3, maxPerCaller: 2);
            await hub.EnsureListeningAsync(listener, TimeSpan.FromSeconds(5), CancellationToken.None);

            var first = hub.Register(listener, "k1", "user:ada").Wait!;
            using var second = hub.Register(listener, "k2", "user:ada").Wait!;
            var refused = hub.Register(listener, "k3", "user:ada");
            refused.Wait.Should().BeNull();
            refused.Refusal.Should().Contain("MaxWaitersPerCaller");

            using var other = hub.Register(listener, "k4", "user:bob").Wait!;
            var full = hub.Register(listener, "k5", "user:cy");
            full.Wait.Should().BeNull();
            full.Refusal.Should().Contain("MaxWaiters");

            first.Dispose();
            first.Dispose(); // a second dispose frees nothing twice
            hub.WaiterCount.Should().Be(2);
            using var again = hub.Register(listener, "k6", "user:ada").Wait;
            again.Should().NotBeNull("ada's slot came back with the disposed wait");
            hub.Register(listener, "k7", "user:ada").Wait.Should().BeNull("and only one slot came back");
        }

        [Fact]
        public async Task A_woken_wait_still_holds_its_caller_slot_until_disposed()
        {
            var listener = new FakeListener();
            await using var hub = new HookAwaitHub("bifrost_await", 100, maxPerCaller: 1);
            await hub.EnsureListeningAsync(listener, TimeSpan.FromSeconds(5), CancellationToken.None);
            var wait = hub.Register(listener, "k", "ip:1").Wait!;
            listener.Send("k");
            (await wait.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)).Should().BeTrue();
            hub.Register(listener, "k2", "ip:1").Wait.Should().BeNull("the call is still answering");
            wait.Dispose();
            hub.Register(listener, "k2", "ip:1").Wait.Should().NotBeNull();
        }

        [Fact]
        public async Task Nothing_registers_on_a_listener_that_is_not_the_one_listening()
        {
            await using var hub = new HookAwaitHub("bifrost_await", 100, 10);
            var listening = new FakeListener();
            await hub.EnsureListeningAsync(listening, TimeSpan.FromSeconds(5), CancellationToken.None);
            var registration = hub.Register(new FakeListener(), "k", "ip:1");
            registration.Wait.Should().BeNull();
            registration.Refusal.Should().Contain("not listening");
        }

        private static HttpRequest Request(params (string, string)[] headers)
        {
            var context = new DefaultHttpContext();
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("app.example.test");
            foreach (var (k, v) in headers)
                context.Request.Headers[k] = v;
            return context.Request;
        }

        [Fact]
        public void A_cookie_call_from_another_site_is_refused_and_a_bearer_header_does_not_switch_the_check_off()
        {
            HooksMiddleware.CrossSiteRefusal(Request(("Cookie", "s=1"), ("Sec-Fetch-Site", "same-origin"))).Should().BeNull();
            HooksMiddleware.CrossSiteRefusal(Request(("Cookie", "s=1"), ("Sec-Fetch-Site", "none"))).Should().BeNull();
            HooksMiddleware.CrossSiteRefusal(Request(("Cookie", "s=1"), ("Origin", "https://app.example.test"))).Should().BeNull();
            HooksMiddleware.CrossSiteRefusal(Request(("Cookie", "s=1"))).Should().BeNull("no browser signal to judge by");

            HooksMiddleware.CrossSiteRefusal(Request(("Cookie", "s=1"), ("Sec-Fetch-Site", "cross-site"))).Should().NotBeNull();
            HooksMiddleware.CrossSiteRefusal(Request(("Cookie", "s=1"), ("Sec-Fetch-Site", "same-site"))).Should().NotBeNull(
                "a sibling subdomain is another site's code");
            HooksMiddleware.CrossSiteRefusal(Request(("Cookie", "s=1"), ("Origin", "https://evil.example"))).Should().NotBeNull();
            HooksMiddleware.CrossSiteRefusal(Request(("Cookie", "s=1"), ("Origin", "null"))).Should().NotBeNull();
            HooksMiddleware.CrossSiteRefusal(Request(("Cookie", "s=1"), ("Origin", "http://app.example.test"))).Should().NotBeNull(
                "another scheme is another origin");
            HooksMiddleware.CrossSiteRefusal(Request(("Cookie", "s=1"), ("Authorization", "Bearer junk"),
                ("Sec-Fetch-Site", "cross-site"))).Should().NotBeNull("the cookie, not the bearer header, decides");

            HooksMiddleware.CrossSiteRefusal(Request(("Authorization", "Bearer t"), ("Sec-Fetch-Site", "cross-site")))
                .Should().BeNull("a call with no cookie carries its own credential");
        }

        [Fact]
        public void The_rate_limit_key_is_the_ipv4_address_or_the_ipv6_slash_64()
        {
            HooksMiddleware.SourceKey(IPAddress.Parse("203.0.113.7")).Should().Be("203.0.113.7");
            HooksMiddleware.SourceKey(IPAddress.Parse("::ffff:203.0.113.7")).Should().Be("203.0.113.7");
            HooksMiddleware.SourceKey(IPAddress.Parse("2001:db8:1:2:aaaa::1"))
                .Should().Be(HooksMiddleware.SourceKey(IPAddress.Parse("2001:db8:1:2:ffff:1:2:3")), "one /64 is one source");
            HooksMiddleware.SourceKey(IPAddress.Parse("2001:db8:1:3::1"))
                .Should().NotBe(HooksMiddleware.SourceKey(IPAddress.Parse("2001:db8:1:2::1")));
            HooksMiddleware.SourceKey(null).Should().Be("unknown");
        }

        [Theory]
        [InlineData("{\"a\":\"plain\",\"b\":[1,\"\\ud83d\\ude00\"]}", true)]
        [InlineData("{\"a\":\"x\\u0000y\"}", false)]
        [InlineData("{\"a\\u0000\":1}", false)]
        [InlineData("[\"\\ud800\"]", false)]
        [InlineData("{\"\\ud800\":1}", false)]
        [InlineData("[\"\\udc00x\"]", false)]
        public void Fits_jsonb_refuses_what_postgres_refuses(string json, bool fits)
        {
            using var doc = JsonDocument.Parse(json);
            HooksMiddleware.FitsJsonb(doc.RootElement).Should().Be(fits);
        }

        [Fact]
        public void A_function_result_is_read_and_checked_before_the_commit()
        {
            var answer = HookFunctionResult.Parse("{\"status\":303,\"headers\":{\"Location\":\"/e/x?decided=accepted\"}}", 25);
            answer.Error.Should().BeNull();
            answer.Status.Should().Be(303);
            answer.Headers.Should().ContainSingle().Which.Should().Be(("Location", "/e/x?decided=accepted"));
            answer.Body.Should().BeNull();

            var text = HookFunctionResult.Parse("{\"body\":\"hi\"}", 25);
            text.Status.Should().Be(200);
            text.ContentType.Should().Be("text/plain; charset=utf-8");
            var json = HookFunctionResult.Parse("{\"body\":{\"ok\":true}}", 25);
            json.ContentType.Should().Be("application/json; charset=utf-8");
            System.Text.Encoding.UTF8.GetString(json.Body!).Should().Be("{\"ok\":true}");

            var wait = HookFunctionResult.Parse("{\"await\":\"k\",\"timeout_seconds\":99}", 25);
            wait.AwaitKey.Should().Be("k");
            wait.Timeout.Should().Be(TimeSpan.FromSeconds(25), "capped by the route's MaxAwaitSeconds");

            HookFunctionResult.Parse(null, 25).Error.Should().NotBeNull();
            HookFunctionResult.Parse("[1]", 25).Error.Should().NotBeNull();
            HookFunctionResult.Parse("{\"status\":102}", 25).Error.Should().NotBeNull();
            HookFunctionResult.Parse("{\"status\":\"200\"}", 25).Error.Should().NotBeNull();
            HookFunctionResult.Parse("{\"await\":\"\"}", 25).Error.Should().NotBeNull();
            HookFunctionResult.Parse("{\"headers\":{\"Location\":\"/caf\u00e9\"}}", 25).Error.Should().Contain("visible ASCII");
            HookFunctionResult.Parse("{\"headers\":{\"X-A\":\"a\\r\\nSet-Cookie: x=1\"}}", 25).Error.Should().NotBeNull();
            HookFunctionResult.Parse("{\"headers\":{\"Bad Name\":\"v\"}}", 25).Error.Should().NotBeNull();
            HookFunctionResult.Parse("{\"content_type\":\"text/html\\r\\nX: y\"}", 25).Error.Should().NotBeNull();
        }
    }
}
