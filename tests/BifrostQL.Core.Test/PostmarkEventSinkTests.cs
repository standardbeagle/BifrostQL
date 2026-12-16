using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Modules.Cdc;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BifrostQL.Core.Test;

/// <summary>
/// The Postmark CDC sink (<see cref="PostmarkEventSink"/>), its configuration parser
/// (<see cref="PostmarkSinkSettings"/>) and the prefix router (<see cref="AggregatePrefixRoutingSink"/>).
/// No live Postmark: every request lands on a stub <see cref="HttpMessageHandler"/>.
/// </summary>
public class PostmarkEventSinkTests
{
    private const string Token = "pm-server-token-7f3a";
    private const string Recipient = "ada@example.test";

    internal static PostmarkSinkSettings Settings(
        string? prefix = null, string? stream = null, string token = Token, string from = "Hourbook <noreply@example.test>")
    {
        var values = new Dictionary<string, string?>
        {
            [PostmarkSinkSettings.ServerTokenKey] = token,
            [PostmarkSinkSettings.FromKey] = from,
        };
        if (prefix is not null) values[PostmarkSinkSettings.AggregatePrefixKey] = prefix;
        if (stream is not null) values[PostmarkSinkSettings.MessageStreamKey] = stream;
        return PostmarkSinkSettings.FromConfiguration(Config(values))!;
    }

    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    internal static JsonObject Envelope(string aggregate, JsonObject data, string id = "4821") => new()
    {
        ["specversion"] = "1.0",
        ["id"] = id,
        ["source"] = aggregate,
        ["type"] = $"bifrostql.{aggregate}.insert",
        ["subject"] = id,
        ["data"] = data,
    };

    private static (PostmarkEventSink Sink, StubHandler Handler, ListLogger Logger) Build(
        StubHandler handler, PostmarkSinkSettings? settings = null)
    {
        var logger = new ListLogger();
        var http = new HttpClient(handler) { BaseAddress = PostmarkEventSink.DefaultBaseAddress };
        return (new PostmarkEventSink(http, settings ?? Settings(), logger), handler, logger);
    }

    [Fact]
    public async Task Posts_withTemplate_with_token_header_and_the_payload_fields()
    {
        var (sink, handler, _) = Build(StubHandler.Respond(HttpStatusCode.OK, """{"ErrorCode":0}"""));
        var data = new JsonObject
        {
            ["to"] = Recipient,
            ["cc"] = "boss@example.test",
            ["replyTo"] = "help@example.test",
            ["tag"] = "invitation",
            ["messageStream"] = "outbound",
            ["templateModel"] = new JsonObject { ["name"] = "Ada", ["link"] = "https://x.test/i/1" },
        };

        var result = await sink.DeliverAsync(Envelope("email.invitation", data), "4821", CancellationToken.None);

        result.Should().Be(EventDeliveryResult.Delivered);
        handler.Calls.Should().Be(1);
        handler.Method.Should().Be(HttpMethod.Post);
        handler.RequestUri.Should().Be(new Uri("https://api.postmarkapp.com/email/withTemplate"));
        handler.Token.Should().Be(Token);
        handler.ContentType.Should().Be("application/json");

        var body = JsonNode.Parse(handler.Body!)!.AsObject();
        body["From"]!.GetValue<string>().Should().Be("Hourbook <noreply@example.test>");
        body["To"]!.GetValue<string>().Should().Be(Recipient);
        body["TemplateAlias"]!.GetValue<string>().Should().Be("invitation");
        body["Cc"]!.GetValue<string>().Should().Be("boss@example.test");
        body["ReplyTo"]!.GetValue<string>().Should().Be("help@example.test");
        body["Tag"]!.GetValue<string>().Should().Be("invitation");
        body["MessageStream"]!.GetValue<string>().Should().Be("outbound");
        body["TemplateModel"]!.ToJsonString().Should().Be("""{"name":"Ada","link":"https://x.test/i/1"}""");
        body["Metadata"]!["bifrost-event-id"]!.GetValue<string>().Should().Be("4821");
        body.ContainsKey("Bcc").Should().BeFalse("an absent optional field is not sent");
    }

    [Fact]
    public async Task Without_TemplateModel_the_payload_minus_routing_fields_is_the_model()
    {
        var (sink, handler, _) = Build(StubHandler.Respond(HttpStatusCode.OK, "{}"), Settings(stream: "reminders"));
        var data = new JsonObject { ["To"] = Recipient, ["project"] = "Apollo", ["hours"] = 12 };

        await sink.DeliverAsync(Envelope("email.reminder", data), "9", CancellationToken.None);

        var body = JsonNode.Parse(handler.Body!)!.AsObject();
        body["TemplateModel"]!.ToJsonString().Should().Be("""{"project":"Apollo","hours":12}""");
        body["MessageStream"]!.GetValue<string>().Should().Be("reminders", "the configured stream applies when the payload names none");
    }

    [Theory]
    [InlineData("email.invitation", "email.", "invitation")]
    [InlineData("email.budget-alert", "email.", "budget-alert")]
    [InlineData("mail/welcome", "mail/", "welcome")]
    [InlineData("email.", "email.", null)]
    [InlineData("public.users", "email.", null)]
    [InlineData("EMAIL.invitation", "email.", null)]
    public void Template_alias_is_the_aggregate_after_the_prefix(string aggregate, string prefix, string? expected)
        => PostmarkEventSink.TemplateAlias(aggregate, prefix).Should().Be(expected);

    [Fact]
    public async Task Configured_prefix_drives_the_alias_on_the_wire()
    {
        var (sink, handler, _) = Build(StubHandler.Respond(HttpStatusCode.OK, "{}"), Settings(prefix: "notify:"));

        await sink.DeliverAsync(Envelope("notify:project-deleted", new JsonObject { ["To"] = Recipient }), "1", CancellationToken.None);

        JsonNode.Parse(handler.Body!)!["TemplateAlias"]!.GetValue<string>().Should().Be("project-deleted");
    }

    [Theory]
    [InlineData(300)] // invalid email request (e.g. a malformed To)
    [InlineData(406)] // inactive recipient
    [InlineData(1101)] // template not found
    public async Task Permanent_422_error_codes_dead_letter(int errorCode)
    {
        var (sink, _, logger) = Build(StubHandler.Respond(
            (HttpStatusCode)422, $$"""{"ErrorCode":{{errorCode}},"Message":"Address is inactive: {{Recipient}}"}"""));

        var result = await sink.DeliverAsync(
            Envelope("email.invitation", new JsonObject { ["To"] = Recipient }), "1", CancellationToken.None);

        result.Should().Be(EventDeliveryResult.PermanentFailure);
        logger.Messages.Should().ContainSingle().Which.Should().Contain(errorCode.ToString());
    }

    [Theory]
    [InlineData(422, """{"ErrorCode":412,"Message":"pending"}""")] // account pending: operator-fixable
    [InlineData(422, """not json""")]
    [InlineData(401, """{"ErrorCode":10,"Message":"bad token"}""")]
    [InlineData(429, "")]
    [InlineData(500, """{"ErrorCode":101}""")]
    [InlineData(503, """{"ErrorCode":100}""")]
    public async Task Other_failures_are_transient(int status, string body)
    {
        var (sink, _, _) = Build(StubHandler.Respond((HttpStatusCode)status, body));

        var result = await sink.DeliverAsync(
            Envelope("email.invitation", new JsonObject { ["To"] = Recipient }), "1", CancellationToken.None);

        result.Should().Be(EventDeliveryResult.TransientFailure);
    }

    [Theory]
    [InlineData(422, 406, EventDeliveryResult.PermanentFailure)]
    [InlineData(500, 406, EventDeliveryResult.TransientFailure)] // a permanent code only counts on a 422
    [InlineData(429, 300, EventDeliveryResult.TransientFailure)]
    [InlineData(422, null, EventDeliveryResult.TransientFailure)]
    [InlineData(200, null, EventDeliveryResult.Delivered)]
    public void Classify_keys_permanence_on_422_and_the_error_code(int status, int? errorCode, EventDeliveryResult expected)
        => PostmarkEventSink.Classify((HttpStatusCode)status, errorCode).Should().Be(expected);

    [Theory]
    [InlineData(429, EventFaultScope.Endpoint)]
    [InlineData(500, EventFaultScope.Endpoint)]
    [InlineData(503, EventFaultScope.Endpoint)]
    [InlineData(404, EventFaultScope.Event)]
    [InlineData(422, EventFaultScope.Event)]
    public void Rate_limits_and_server_errors_are_the_endpoint_s(int status, EventFaultScope scope)
        => PostmarkEventSink.ClassifyScope((HttpStatusCode)status, null).Should().Be(scope);

    internal static EventDeliveryContext Context(int attempt = 1) =>
        new(NSubstitute.Substitute.For<BifrostQL.Core.Model.IDbModel>(),
            NSubstitute.Substitute.For<BifrostQL.Core.Model.IDbConnFactory>(), attempt, int.MaxValue);

    [Fact]
    public async Task A_429_passes_on_its_Retry_After_and_names_the_endpoint()
    {
        var handler = StubHandler.From(() =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)429) { Content = new StringContent("{}") };
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
            return response;
        });
        var (sink, _, _) = Build(handler);

        var delivery = await sink.DeliverAsync(
            Envelope("email.invitation", new JsonObject { ["To"] = Recipient }), "1", Context(), CancellationToken.None);

        delivery.Result.Should().Be(EventDeliveryResult.TransientFailure);
        delivery.Scope.Should().Be(EventFaultScope.Endpoint);
        delivery.RetryAfter.Should().Be(TimeSpan.FromSeconds(45));
        delivery.Reason.Should().Be("Postmark returned 429");
    }

    [Fact]
    public async Task Network_fault_and_client_timeout_are_transient()
    {
        var (faulted, _, _) = Build(StubHandler.Throw(new HttpRequestException("connection refused")));
        (await faulted.DeliverAsync(Envelope("email.x", new JsonObject { ["To"] = Recipient }), "1", CancellationToken.None))
            .Should().Be(EventDeliveryResult.TransientFailure);

        // HttpClient.Timeout surfaces as a TaskCanceledException the caller did not ask for.
        var (timedOut, _, _) = Build(StubHandler.Throw(new TaskCanceledException("timeout")));
        (await timedOut.DeliverAsync(Envelope("email.x", new JsonObject { ["To"] = Recipient }), "1", CancellationToken.None))
            .Should().Be(EventDeliveryResult.TransientFailure);
    }

    [Fact]
    public async Task Caller_cancellation_propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var (sink, _, _) = Build(StubHandler.Respond(HttpStatusCode.OK, "{}"));

        var act = async () => await sink.DeliverAsync(
            Envelope("email.x", new JsonObject { ["To"] = Recipient }), "1", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData("""{"name":"no recipient"}""")]
    [InlineData("""{"To":""}""")]
    [InlineData("""{"To":42}""")]
    [InlineData("""{"To":"a@b.test","Cc":["x@y.test"]}""")]
    public async Task Payload_without_a_usable_recipient_is_permanent_and_never_sent(string payload)
    {
        var (sink, handler, _) = Build(StubHandler.Respond(HttpStatusCode.OK, "{}"));

        var result = await sink.DeliverAsync(
            Envelope("email.invitation", JsonNode.Parse(payload)!.AsObject()), "1", CancellationToken.None);

        result.Should().Be(EventDeliveryResult.PermanentFailure);
        handler.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Attachments_reach_the_request_body_unchanged()
    {
        var (sink, handler, _) = Build(StubHandler.Respond(HttpStatusCode.OK, "{}"));
        var xml = Convert.ToBase64String(Encoding.UTF8.GetBytes("<Invoice><ID>INV-0042</ID></Invoice>"));
        var data = new JsonObject
        {
            ["To"] = Recipient,
            ["TemplateModel"] = new JsonObject { ["number"] = "INV-0042" },
            ["attachments"] = new JsonArray(
                new JsonObject { ["Name"] = "INV-0042.xml", ["Content"] = xml, ["ContentType"] = "application/xml" },
                new JsonObject
                {
                    ["Name"] = "logo.png", ["Content"] = "iVBORw0KGgo=", ["ContentType"] = "image/png",
                    ["ContentID"] = "cid:logo",
                }),
        };

        var result = await sink.DeliverAsync(Envelope("email.einvoice", data), "77", CancellationToken.None);

        result.Should().Be(EventDeliveryResult.Delivered);
        var body = JsonNode.Parse(handler.Body!)!.AsObject();
        var attachments = body["Attachments"]!.AsArray();
        attachments.Should().HaveCount(2);
        JsonNode.DeepEquals(attachments[0], data["attachments"]![0]).Should().BeTrue("the first attachment is forwarded as given");
        JsonNode.DeepEquals(attachments[1], data["attachments"]![1]).Should().BeTrue("ContentID rides along when present");
        attachments[0]!["Content"]!.GetValue<string>().Should().Be(xml);
        body["TemplateModel"]!.ToJsonString().Should().Be("""{"number":"INV-0042"}""");
    }

    [Fact]
    public async Task Attachments_are_not_part_of_the_derived_template_model()
    {
        var (sink, handler, _) = Build(StubHandler.Respond(HttpStatusCode.OK, "{}"));
        var data = new JsonObject
        {
            ["To"] = Recipient,
            ["number"] = "INV-1",
            ["Attachments"] = new JsonArray(
                new JsonObject { ["Name"] = "a.txt", ["Content"] = "YQ==", ["ContentType"] = "text/plain" }),
        };

        await sink.DeliverAsync(Envelope("email.einvoice", data), "78", CancellationToken.None);

        var body = JsonNode.Parse(handler.Body!)!.AsObject();
        body["TemplateModel"]!.ToJsonString().Should().Be("""{"number":"INV-1"}""");
        body["Attachments"]!.AsArray().Should().HaveCount(1);
    }

    public static TheoryData<string, string> MalformedAttachments => new()
    {
        { "not an array", """{"To":"a@b.test","Attachments":{"Name":"a.txt"}}""" },
        { "entry not an object", """{"To":"a@b.test","Attachments":["YQ=="]}""" },
        { "content not base64", """{"To":"a@b.test","Attachments":[{"Name":"a.txt","Content":"not base64!","ContentType":"text/plain"}]}""" },
        { "content unpadded", """{"To":"a@b.test","Attachments":[{"Name":"a.txt","Content":"YQ","ContentType":"text/plain"}]}""" },
        { "content not text", """{"To":"a@b.test","Attachments":[{"Name":"a.txt","Content":42,"ContentType":"text/plain"}]}""" },
        { "no name", """{"To":"a@b.test","Attachments":[{"Content":"YQ==","ContentType":"text/plain"}]}""" },
        { "no content type", """{"To":"a@b.test","Attachments":[{"Name":"a.txt","Content":"YQ=="}]}""" },
    };

    [Theory]
    [MemberData(nameof(MalformedAttachments))]
    public async Task Malformed_attachments_dead_letter_without_calling_postmark(string label, string payload)
    {
        var (sink, handler, logger) = Build(StubHandler.Respond(HttpStatusCode.OK, "{}"));

        var result = await sink.DeliverAsync(
            Envelope("email.einvoice", JsonNode.Parse(payload)!.AsObject()), "5", CancellationToken.None);

        result.Should().Be(EventDeliveryResult.PermanentFailure, label);
        handler.Calls.Should().Be(0, label);
        logger.Messages.Should().ContainSingle(m => m.Contains("dead-lettering") && m.Contains("attachment", StringComparison.OrdinalIgnoreCase), label);
    }

    [Fact]
    public async Task Attachments_over_ten_megabytes_in_total_dead_letter_without_calling_postmark()
    {
        var (sink, handler, _) = Build(StubHandler.Respond(HttpStatusCode.OK, "{}"));
        // Two attachments of 6 MiB each: each is under the limit, the total is over it.
        var six = Convert.ToBase64String(new byte[6 * 1024 * 1024]);
        var data = new JsonObject
        {
            ["To"] = Recipient,
            ["Attachments"] = new JsonArray(
                new JsonObject { ["Name"] = "a.bin", ["Content"] = six, ["ContentType"] = "application/octet-stream" },
                new JsonObject { ["Name"] = "b.bin", ["Content"] = six, ["ContentType"] = "application/octet-stream" }),
        };

        var result = await sink.DeliverAsync(Envelope("email.einvoice", data), "6", CancellationToken.None);

        result.Should().Be(EventDeliveryResult.PermanentFailure);
        handler.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Attachments_at_exactly_ten_megabytes_are_sent()
    {
        var (sink, handler, _) = Build(StubHandler.Respond(HttpStatusCode.OK, "{}"));
        var exact = Convert.ToBase64String(new byte[PostmarkEventSink.MaxAttachmentBytes]);
        var data = new JsonObject
        {
            ["To"] = Recipient,
            ["Attachments"] = new JsonArray(
                new JsonObject { ["Name"] = "a.bin", ["Content"] = exact, ["ContentType"] = "application/octet-stream" }),
        };

        var result = await sink.DeliverAsync(Envelope("email.einvoice", data), "7", CancellationToken.None);

        result.Should().Be(EventDeliveryResult.Delivered);
        handler.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("YQ==", 1)]
    [InlineData("YWI=", 2)]
    [InlineData("YWJj", 3)]
    [InlineData("YQ", -1)]
    [InlineData("Y=Q=", -1)]
    [InlineData("YW\nI=", -1)]
    [InlineData("YWJjYQ==", 4)]
    [InlineData("YWJ-", -1)]
    public void Decoded_length_counts_strict_base64(string text, long expected)
        => PostmarkEventSink.DecodedLength(text).Should().Be(expected);

    [Fact]
    public async Task Logs_never_carry_the_token_or_the_recipient()
    {
        var (sink, _, logger) = Build(StubHandler.Respond(
            (HttpStatusCode)422, $$"""{"ErrorCode":406,"Message":"Address is inactive: {{Recipient}}"}"""));

        await sink.DeliverAsync(Envelope("email.invitation", new JsonObject { ["To"] = Recipient }), "1", CancellationToken.None);

        logger.Messages.Should().NotBeEmpty("the control: a refusal is logged");
        logger.Messages.Should().NotContain(m => m.Contains(Token) || m.Contains(Recipient));
    }

    // ---- configuration ----

    [Fact]
    public void Absent_section_turns_the_sink_off()
        => PostmarkSinkSettings.FromConfiguration(Config(new() { ["Cdc:WebhookUrl"] = "https://h.test/" }))
            .Should().BeNull();

    [Fact]
    public void Section_is_parsed_with_the_default_prefix()
    {
        var settings = Settings();
        settings.ServerToken.Should().Be(Token);
        settings.AggregatePrefix.Should().Be("email.");
        settings.MessageStream.Should().BeNull();
        settings.ToString().Should().NotContain(Token);
    }

    [Theory]
    [InlineData(null, "noreply@example.test", PostmarkSinkSettings.ServerTokenKey)]
    [InlineData("  ", "noreply@example.test", PostmarkSinkSettings.ServerTokenKey)]
    [InlineData(Token, null, PostmarkSinkSettings.FromKey)]
    public void Missing_token_or_from_fails_naming_the_key(string? token, string? from, string missingKey)
    {
        var values = new Dictionary<string, string?> { [PostmarkSinkSettings.AggregatePrefixKey] = "email." };
        if (token is not null) values[PostmarkSinkSettings.ServerTokenKey] = token;
        if (from is not null) values[PostmarkSinkSettings.FromKey] = from;

        var act = () => PostmarkSinkSettings.FromConfiguration(Config(values));

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(missingKey).And.NotContain(Token);
    }

    [Fact]
    public void Blank_prefix_is_refused()
    {
        var act = () => PostmarkSinkSettings.FromConfiguration(Config(new()
        {
            [PostmarkSinkSettings.ServerTokenKey] = Token,
            [PostmarkSinkSettings.FromKey] = "noreply@example.test",
            [PostmarkSinkSettings.AggregatePrefixKey] = "",
        }));

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(PostmarkSinkSettings.AggregatePrefixKey);
    }

    // ---- base address ----

    private static PostmarkSinkSettings WithBaseAddress(string? baseAddress) =>
        PostmarkSinkSettings.FromConfiguration(Config(new()
        {
            [PostmarkSinkSettings.ServerTokenKey] = Token,
            [PostmarkSinkSettings.FromKey] = "noreply@example.test",
            [PostmarkSinkSettings.BaseAddressKey] = baseAddress,
        }))!;

    [Fact]
    public void Base_address_defaults_to_postmarks_api()
        => Settings().BaseAddress.Should().Be(new Uri("https://api.postmarkapp.com/"));

    [Theory]
    [InlineData("http://127.0.0.1:8025", "http://127.0.0.1:8025/")]
    [InlineData("http://localhost:8025/", "http://localhost:8025/")]
    [InlineData("http://[::1]:8025/postmark", "http://[::1]:8025/postmark/")]
    [InlineData("http://127.0.0.2:8025/", "http://127.0.0.2:8025/")]
    [InlineData("https://postmark-stand-in.example.test/api", "https://postmark-stand-in.example.test/api/")]
    public void Base_address_accepts_https_or_loopback_http_and_ends_in_a_slash(string configured, string expected)
        => WithBaseAddress(configured).BaseAddress.Should().Be(new Uri(expected));

    [Theory]
    [InlineData("http://mail.example.test/")]
    [InlineData("http://10.0.0.5:8025/")]
    [InlineData("http://0.0.0.0:8025/")]
    [InlineData("http://127.0.0.1.example.test/")]
    public void Plain_http_to_a_host_that_is_not_loopback_is_refused(string configured)
    {
        var act = () => WithBaseAddress(configured);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(PostmarkSinkSettings.BaseAddressKey)
            .And.Contain("loopback").And.NotContain(Token);
    }

    [Theory]
    [InlineData("")]
    [InlineData("api.postmarkapp.com")]
    [InlineData("/email")]
    [InlineData("ftp://127.0.0.1/")]
    [InlineData("https://user:pw@api.postmarkapp.com/")]
    [InlineData("https://api.postmarkapp.com/?x=1")]
    public void Base_address_that_is_not_a_plain_absolute_http_uri_is_refused(string configured)
    {
        var act = () => WithBaseAddress(configured);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(PostmarkSinkSettings.BaseAddressKey).And.NotContain(Token);
    }

    [Fact]
    public async Task A_path_in_the_base_address_is_kept_on_the_wire()
    {
        var settings = WithBaseAddress("http://127.0.0.1:8025/postmark");
        var handler = StubHandler.Respond(HttpStatusCode.OK, """{"ErrorCode":0}""");
        var sink = new PostmarkEventSink(new HttpClient(handler) { BaseAddress = settings.BaseAddress }, settings);

        await sink.DeliverAsync(Envelope("email.welcome", new JsonObject { ["To"] = Recipient }), "1", CancellationToken.None);

        handler.RequestUri.Should().Be(new Uri("http://127.0.0.1:8025/postmark/email/withTemplate"));
    }

    // ---- routing ----

    [Fact]
    public async Task Router_sends_prefixed_rows_to_postmark_and_others_to_the_default_sink()
    {
        var (postmark, handler, _) = Build(StubHandler.Respond(HttpStatusCode.OK, "{}"));
        var fallback = new RecordingSink();
        var router = new AggregatePrefixRoutingSink("email.", postmark, fallback);

        var other = await router.DeliverAsync(
            Envelope("public.projects", new JsonObject { ["id"] = 7, ["To"] = Recipient }, id: "10"), "10", CancellationToken.None);

        other.Should().Be(EventDeliveryResult.Delivered);
        fallback.Ids.Should().Equal("10");
        handler.Calls.Should().Be(0, "a row outside the prefix never reaches Postmark");

        var email = await router.DeliverAsync(
            Envelope("email.invitation", new JsonObject { ["To"] = Recipient }, id: "11"), "11", CancellationToken.None);

        email.Should().Be(EventDeliveryResult.Delivered);
        handler.Calls.Should().Be(1);
        fallback.Ids.Should().Equal(new[] { "10" }, "a prefixed row never reaches the default sink");
    }

    [Fact]
    public async Task Router_without_a_default_sink_dead_letters_unrouted_rows()
    {
        var (postmark, handler, _) = Build(StubHandler.Respond(HttpStatusCode.OK, "{}"));
        var router = new AggregatePrefixRoutingSink("email.", postmark, fallback: null);

        var result = await router.DeliverAsync(
            Envelope("public.projects", new JsonObject { ["id"] = 7 }), "10", CancellationToken.None);

        result.Should().Be(EventDeliveryResult.PermanentFailure);
        handler.Calls.Should().Be(0);
    }

    // ---- fakes ----

    internal sealed class RecordingSink : IEventSink
    {
        public List<string> Ids { get; } = new();

        public ValueTask<EventDeliveryResult> DeliverAsync(JsonObject envelope, string idempotencyKey, CancellationToken cancellationToken)
        {
            Ids.Add(idempotencyKey);
            return ValueTask.FromResult(EventDeliveryResult.Delivered);
        }
    }

    internal sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpResponseMessage> _respond;

        private StubHandler(Func<HttpResponseMessage> respond) => _respond = respond;

        public static StubHandler Respond(HttpStatusCode status, string body) =>
            new(() => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

        public static StubHandler Throw(Exception ex) => new(() => throw ex);

        public static StubHandler From(Func<HttpResponseMessage> respond) => new(respond);

        public int Calls { get; private set; }
        public HttpMethod? Method { get; private set; }
        public Uri? RequestUri { get; private set; }
        public string? Token { get; private set; }
        public string? ContentType { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            Method = request.Method;
            RequestUri = request.RequestUri;
            Token = request.Headers.TryGetValues(PostmarkEventSink.ServerTokenHeader, out var t) ? t.Single() : null;
            ContentType = request.Content?.Headers.ContentType?.MediaType;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return _respond();
        }
    }

    internal sealed class ListLogger : ILogger
    {
        public List<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}
