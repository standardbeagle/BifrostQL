using BifrostQL.Server.Hooks;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace BifrostQL.Server.Test.Hooks
{
    /// <summary>
    /// The <c>Hooks</c> section parser is the startup validator: a valid table (five's phase 4 and 5
    /// shapes) parses, every problem is reported at once naming the route, and no secret appears in
    /// an error or in a route's text.
    /// </summary>
    public sealed class HookSettingsTests
    {
        private static IConfiguration Config(params (string Key, string Value)[] pairs)
            => new ConfigurationBuilder()
                .AddInMemoryCollection(pairs.ToDictionary(p => p.Key, string? (p) => p.Value))
                .Build();

        /// <summary>A hook inbox is this endpoint's own by Hooks:Endpoint, else when the host has only one.</summary>
        [Theory]
        [InlineData("/GraphQL", 2, true)]
        [InlineData("/other", 1, false)]
        [InlineData(null, 1, true)]
        [InlineData(null, 2, false)]
        public void The_inbox_belongs_to_the_hooks_endpoint_without_routes_too(string? endpoint, int endpointCount, bool isOwn)
        {
            var configuration = endpoint is null
                ? Config(("Hooks:Inbox:Table", "calls"))
                : Config(("Hooks:Inbox:Table", "calls"), ("Hooks:Endpoint", endpoint));

            var reference = HookSettings.InboxReferenceFor("/graphql", configuration, endpointCount);

            reference!.Table.Should().Be("calls");
            reference.IsOwn.Should().Be(isOwn);
            HookSettings.InboxReferenceFor("/graphql", Config(("Hooks:Path", "/hooks")), 1).Should().BeNull();
        }

        [Fact]
        public void No_section_or_no_routes_mounts_nothing()
        {
            HookSettings.FromConfiguration(Config()).Should().BeNull();
            HookSettings.FromConfiguration(Config(("Hooks:Inbox:Table", "public.webhook_inbox"))).Should().BeNull();
        }

        [Fact]
        public void A_provider_and_link_route_table_parses_with_its_defaults()
        {
            var settings = HookSettings.FromConfiguration(Config(
                ("Hooks:Inbox:Table", "public.webhook_inbox"),
                ("Hooks:Routes:0:Name", "postmark"),
                ("Hooks:Routes:0:Methods", "POST"),
                ("Hooks:Routes:0:Auth", "basic"),
                ("Hooks:Routes:0:Username", "pm"),
                ("Hooks:Routes:0:Password", "pm-password"),
                ("Hooks:Routes:0:Handler", "inbox"),
                ("Hooks:Routes:1:Name", "stripe"),
                ("Hooks:Routes:1:Auth", "anonymous"),
                ("Hooks:Routes:1:Signature:Scheme", "timestamped-hmac-sha256"),
                ("Hooks:Routes:1:Signature:Header", "Stripe-Signature"),
                ("Hooks:Routes:1:Signature:Secrets", "whsec_old, whsec_new"),
                ("Hooks:Routes:1:Handler", "inbox"),
                ("Hooks:Routes:1:DeliveryIdPath", "id"),
                ("Hooks:Routes:2:Name", "estimate-decision"),
                ("Hooks:Routes:2:Methods:0", "post"),
                ("Hooks:Routes:2:Auth", "anonymous"),
                ("Hooks:Routes:2:RateLimitPerMinute", "30"),
                ("Hooks:Routes:2:Handler", "function"),
                ("Hooks:Routes:2:Function", "public.estimate_link_decision"),
                ("Hooks:Routes:3:Name", "connected-apps"),
                ("Hooks:Routes:3:Methods", "GET,POST"),
                ("Hooks:Routes:3:Auth", "session"),
                ("Hooks:Routes:3:Handler", "function"),
                ("Hooks:Routes:3:Function", "public.hook_connected_apps")))!;

            settings.Path.Should().Be("/hooks");
            settings.AwaitChannel.Should().Be("bifrost_await");
            settings.Routes.Select(r => r.Name).Should().Equal("postmark", "stripe", "estimate-decision", "connected-apps");

            var postmark = settings.Find("POSTMARK")!;
            postmark.Source.Should().Be("postmark", "Source defaults to the route name");
            postmark.MaxBodyBytes.Should().Be(256 * 1024, "an inbox route's default cap");
            postmark.RateLimitPerMinute.Should().Be(60);
            postmark.IsCredentialed.Should().BeTrue();

            var stripe = settings.Find("stripe")!;
            stripe.Signature!.Secrets.Should().Equal("whsec_old", "whsec_new");
            stripe.Signature.ToleranceSeconds.Should().Be(300);

            var decision = settings.Find("estimate-decision")!;
            decision.Methods.Should().BeEquivalentTo(new[] { "POST" });
            decision.RateLimitPerMinute.Should().Be(30);
            decision.MaxBodyBytes.Should().Be(1024 * 1024, "a function route's default cap");
            decision.ResumeFunction.Should().Be("public.estimate_link_decision_resume");
            decision.ResumeFunctionDeclared.Should().BeFalse();
            decision.IsCredentialed.Should().BeFalse();

            var apps = settings.Find("connected-apps")!;
            apps.Methods.Should().BeEquivalentTo(new[] { "GET", "POST" });
            apps.RateLimitPerMinute.Should().Be(0, "a session route is not rate limited unless it says so");
        }

        [Fact]
        public void Every_problem_is_reported_at_once_and_no_secret_is_printed()
        {
            var act = () => HookSettings.FromConfiguration(Config(
                ("Hooks:Routes:0:Name", "a"),
                ("Hooks:Routes:0:Auth", "basic"),
                ("Hooks:Routes:0:Password", "hunter2-password"),
                ("Hooks:Routes:0:Handler", "inbox"),
                ("Hooks:Routes:1:Name", "b"),
                ("Hooks:Routes:1:Auth", "anonymous"),
                ("Hooks:Routes:1:Handler", "function"),
                ("Hooks:Routes:1:Function", "drop table x;--"),
                ("Hooks:Routes:2:Name", "c"),
                ("Hooks:Routes:2:Auth", "anonymous"),
                ("Hooks:Routes:2:Handler", "function"),
                ("Hooks:Routes:2:Function", "f"),
                ("Hooks:Routes:2:Signature:Scheme", "timestamped-hmac-sha256"),
                ("Hooks:Routes:2:Signature:Secrets", "very-secret-signing-key"),
                ("Hooks:Routes:3:Name", "../etc"),
                ("Hooks:Routes:4:Name", "d"),
                ("Hooks:Routes:4:Auth", "anonymous"),
                ("Hooks:Routes:4:Handler", "function"),
                ("Hooks:Routes:4:Function", "f"),
                ("Hooks:Routes:5:Name", "D"),
                ("Hooks:Routes:5:Auth", "anonymous"),
                ("Hooks:Routes:5:Handler", "function"),
                ("Hooks:Routes:5:Function", "f"),
                ("Hooks:AwaitChannel", "Bad Channel")));

            var message = act.Should().Throw<InvalidOperationException>().Which.Message;
            message.Should().Contain("route 'a': basic auth needs Username and Password");
            message.Should().Contain("route 'a': an inbox route needs Hooks:Inbox:Table");
            message.Should().Contain("route 'b': Function must be a function name");
            message.Should().Contain("route 'c': Signature:Header must name the header");
            message.Should().Contain("Hooks:Routes[3]: Name must be");
            message.Should().Contain("the route name 'D' is declared twice");
            message.Should().Contain("Hooks:AwaitChannel must be");
            message.Should().NotContain("hunter2-password").And.NotContain("very-secret-signing-key");
        }

        [Fact]
        public void A_route_never_prints_its_password_or_secrets()
        {
            var settings = HookSettings.FromConfiguration(Config(
                ("Hooks:Inbox:Table", "inbox"),
                ("Hooks:Routes:0:Name", "pm"),
                ("Hooks:Routes:0:Auth", "basic"),
                ("Hooks:Routes:0:Username", "user"),
                ("Hooks:Routes:0:Password", "hunter2-password"),
                ("Hooks:Routes:0:Signature:Scheme", "hmac-sha256"),
                ("Hooks:Routes:0:Signature:Header", "X-Sig"),
                ("Hooks:Routes:0:Signature:Secrets", "very-secret-signing-key"),
                ("Hooks:Routes:0:Handler", "inbox")))!;
            var route = settings.Routes.Single();
            route.ToString().Should().NotContain("hunter2-password").And.NotContain("very-secret-signing-key");
            route.Signature!.ToString().Should().NotContain("very-secret-signing-key");
        }
    }
}
