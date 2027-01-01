using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Ngsql;
using BifrostQL.Server.Hooks;
using BifrostQL.TestDb;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;

namespace BifrostQL.Server.Test.Hooks
{
    /// <summary>
    /// One PostgreSQL database and one host (the production registrar, <c>AddBifrostQL</c> +
    /// <c>BindStandardConfig</c>, with auth on and a SPA behind it) shared by
    /// <see cref="InboundHooksHttpTests"/>.
    /// </summary>
    public sealed class InboundHooksFixture : IAsyncLifetime
    {
        public const string OldSecret = "old-secret";
        public const string NewSecret = "new-secret";
        public const string TestUserHeader = "X-Test-User";

        public TestDatabase Db { get; private set; } = null!;
        public IHost Host { get; private set; } = null!;
        public HttpClient Client { get; private set; } = null!;
        private string _spaDir = null!;

        public async ValueTask InitializeAsync()
        {
            if (!TestDatabases.IsConfigured(TestEngine.Postgres))
                return;
            Db = await TestDatabases.CreateAsync(TestEngine.Postgres, "inbound hooks");
            await Db.ExecuteAsync(SeedSql);

            _spaDir = Path.Combine(Path.GetTempPath(), "hooks-spa-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_spaDir);
            await File.WriteAllTextAsync(Path.Combine(_spaDir, "index.html"), "<html>spa index</html>");

            DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
            var settings = new Dictionary<string, string?>
            {
                ["ConnectionStrings:bifrost"] = Db.ConnectionString,
                ["BifrostQL:Path"] = "/graphql",
                ["BifrostQL:Provider"] = "postgres",
                // Stated: the test output folder carries a sample's appsettings.json, which turns auth off.
                ["BifrostQL:DisableAuth"] = "false",
                ["JwtSettings:Authority"] = "https://login.example.test",
                ["JwtSettings:ClientId"] = "test-client",
                ["Hooks:Inbox:Table"] = "public.webhook_inbox",
            };
            void Route(int i, params (string Key, string Value)[] values)
            {
                foreach (var (k, v) in values)
                    settings[$"Hooks:Routes:{i}:{k}"] = v;
            }
            var secrets = $"{OldSecret},{NewSecret}";
            Route(0, ("Name", "signed-plain"), ("Auth", "anonymous"), ("Handler", "inbox"), ("Source", "plain"),
                ("DeliveryIdPath", "id"),
                ("Signature:Scheme", "hmac-sha256"), ("Signature:Header", "X-Signature"), ("Signature:Secrets", secrets));
            Route(1, ("Name", "stripe"), ("Auth", "anonymous"), ("Handler", "inbox"), ("Source", "stripe"),
                ("DeliveryIdPath", "id"),
                ("Signature:Scheme", "timestamped-hmac-sha256"), ("Signature:Header", "Stripe-Signature"),
                ("Signature:Secrets", secrets));
            Route(2, ("Name", "slack"), ("Auth", "anonymous"), ("Handler", "function"), ("Function", "public.echo_hook"),
                ("Signature:Scheme", "slack-v0"), ("Signature:Secrets", secrets));
            Route(3, ("Name", "postmark"), ("Auth", "basic"), ("Username", "pm-user"), ("Password", "pm-password"),
                ("Handler", "inbox"));
            Route(4, ("Name", "echo"), ("Methods", "GET,POST"), ("Auth", "anonymous"), ("RateLimitPerMinute", "0"),
                ("Handler", "function"), ("Function", "public.echo_hook"));
            Route(5, ("Name", "limited"), ("Auth", "anonymous"), ("RateLimitPerMinute", "2"),
                ("Handler", "function"), ("Function", "public.echo_hook"));
            Route(6, ("Name", "session-echo"), ("Auth", "session"), ("Handler", "function"), ("Function", "public.echo_hook"));
            Route(7, ("Name", "decide"), ("Auth", "anonymous"), ("RateLimitPerMinute", "0"),
                ("Handler", "function"), ("Function", "public.decide_hook"));
            Route(8, ("Name", "boom"), ("Auth", "anonymous"), ("RateLimitPerMinute", "0"),
                ("Handler", "function"), ("Function", "public.boom_hook"));
            Route(9, ("Name", "wait"), ("Auth", "anonymous"), ("RateLimitPerMinute", "0"), ("MaxAwaitSeconds", "20"),
                ("Handler", "function"), ("Function", "public.wait_hook"));
            Route(10, ("Name", "open-inbox"), ("Auth", "anonymous"), ("RateLimitPerMinute", "0"), ("Handler", "inbox"),
                ("DeliveryIdHeader", "X-Delivery"));
            Route(11, ("Name", "stripe-limited"), ("Auth", "anonymous"), ("RateLimitPerMinute", "3"), ("Handler", "inbox"),
                ("Source", "stripe-limited"), ("DeliveryIdPath", "id"),
                ("Signature:Scheme", "timestamped-hmac-sha256"), ("Signature:Header", "Stripe-Signature"),
                ("Signature:Secrets", secrets));
            Route(12, ("Name", "bad-header"), ("Auth", "anonymous"), ("RateLimitPerMinute", "0"),
                ("Handler", "function"), ("Function", "public.bad_header_hook"));
            // The objects these two name are missing at startup; their tests create them.
            Route(13, ("Name", "late"), ("Auth", "anonymous"), ("RateLimitPerMinute", "0"),
                ("Handler", "function"), ("Function", "public.late_hook"));
            Route(14, ("Name", "late-wait"), ("Auth", "anonymous"), ("RateLimitPerMinute", "0"), ("MaxAwaitSeconds", "1"),
                ("Handler", "function"), ("Function", "public.late_wait_hook"));

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var builder = WebApplication.CreateBuilder();
            builder.Configuration.AddConfiguration(configuration);
            builder.WebHost.UseTestServer();
            builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));
            var app = builder.Build();
            // Stands in for a signed-in session: a principal on the request before UseBifrostQL's
            // authentication runs, as BifrostQL:DevIdentity stamps one.
            app.Use(async (context, next) =>
            {
                if (context.Request.Headers[TestUserHeader].ToString() is { Length: > 0 } user)
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(
                        new[] { new Claim("sub", user), new Claim("email", user + "@example.test") }, "Test"));
                await next();
            });
            app.UseBifrostQL();
            app.UseBifrostSpa(spa => spa.AssetDirectory = _spaDir);
            await app.StartAsync();
            Host = app;
            Client = app.GetTestClient();
        }

        public async ValueTask DisposeAsync()
        {
            if (Host is not null)
            {
                await Host.StopAsync();
                (Host as IDisposable)?.Dispose();
            }
            NpgsqlConnection.ClearAllPools();
            if (Db is not null)
                await Db.DisposeAsync();
            if (_spaDir is not null && Directory.Exists(_spaDir))
                Directory.Delete(_spaDir, recursive: true);
        }

        public async Task<long> ScalarAsync(string sql)
        {
            await using var conn = (NpgsqlConnection)Db.CreateConnection();
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }

        public async Task<string?> TextAsync(string sql)
        {
            await using var conn = (NpgsqlConnection)Db.CreateConnection();
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            return await cmd.ExecuteScalarAsync() as string;
        }

        private const string SeedSql = """
            CREATE TABLE webhook_inbox (
              id bigserial PRIMARY KEY,
              source text NOT NULL,
              received_at timestamptz NOT NULL DEFAULT now(),
              delivery_id text,
              payload jsonb NOT NULL,
              processed_at timestamptz,
              error text,
              CONSTRAINT webhook_already_received UNIQUE (source, delivery_id));

            CREATE TABLE hook_writes (id serial PRIMARY KEY, key text, via text);
            CREATE FUNCTION hook_writes_stamp() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN NEW.via := current_setting('bifrost.hook', true); RETURN NEW; END $$;
            CREATE TRIGGER hook_writes_stamp BEFORE INSERT ON hook_writes
              FOR EACH ROW EXECUTE FUNCTION hook_writes_stamp();

            CREATE FUNCTION echo_hook(key text, headers jsonb, body text, caller jsonb) RETURNS jsonb
            LANGUAGE plpgsql AS $$
            BEGIN
              INSERT INTO hook_writes (key) VALUES (key);
              RETURN jsonb_build_object('status', 200, 'body', jsonb_build_object(
                'key', key, 'body', body, 'caller', caller,
                'has_authorization', headers ? 'authorization', 'has_cookie', headers ? 'cookie',
                'marker', headers->>'x-marker'));
            END $$;

            CREATE FUNCTION decide_hook(key text, headers jsonb, body text, caller jsonb) RETURNS jsonb
            LANGUAGE sql AS $$
              SELECT jsonb_build_object('status', 303,
                'headers', jsonb_build_object('Location', '/e/' || key || '?decided=accepted'))
            $$;

            CREATE FUNCTION bad_header_hook(key text, headers jsonb, body text, caller jsonb) RETURNS jsonb
            LANGUAGE plpgsql AS $$
            BEGIN
              INSERT INTO hook_writes (key) VALUES (key);
              RETURN jsonb_build_object('status', 303, 'headers', jsonb_build_object('Location', '/caf' || chr(233)));
            END $$;

            CREATE FUNCTION boom_hook(key text, headers jsonb, body text, caller jsonb) RETURNS jsonb
            LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'secret sql text for %', key; END $$;

            CREATE FUNCTION wait_hook(key text, headers jsonb, body text, caller jsonb) RETURNS jsonb
            LANGUAGE plpgsql AS $$
            BEGIN
              PERFORM pg_notify('hook_test_ready', key);
              RETURN jsonb_build_object('await', key,
                'timeout_seconds', COALESCE((body::jsonb->>'timeout')::numeric, 20));
            END $$;

            CREATE FUNCTION late_wait_hook(key text, headers jsonb, body text, caller jsonb) RETURNS jsonb
            LANGUAGE sql AS $$ SELECT jsonb_build_object('await', key, 'timeout_seconds', 1) $$;

            CREATE FUNCTION wait_hook_resume(key text, context jsonb) RETURNS jsonb
            LANGUAGE sql AS $$
              SELECT jsonb_build_object('status', 200,
                'body', jsonb_build_object('key', key, 'timed_out', context->'timed_out'))
            $$;
            """;
    }

    /// <summary>
    /// X-72 inbound hooks end to end against PostgreSQL: the three signature schemes, the inbox
    /// handler's idempotence and body cap, basic credentials, the function handler's anonymous and
    /// session callers, redirects, the <c>bifrost.hook</c> setting a trigger reads, awaiting a
    /// NOTIFY (and its timeout, and two waiters on different keys), a function's exception, the
    /// anonymous rate limit, and the login gate and SPA fallback leaving the routes alone.
    /// </summary>
    public sealed class InboundHooksHttpTests : IClassFixture<InboundHooksFixture>
    {
        private readonly InboundHooksFixture _f;

        public InboundHooksHttpTests(InboundHooksFixture fixture) => _f = fixture;

        private static void SkipUnlessConfigured()
            => Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));

        private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        private static HttpRequestMessage Post(string path, string body, string contentType = "application/json")
            => new(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, contentType) };

        private static string Unique(string prefix) => prefix + "_" + Guid.NewGuid().ToString("N")[..12];

        private Task<long> InboxCount(string source)
            => _f.ScalarAsync($"SELECT COUNT(*) FROM webhook_inbox WHERE source = '{source}'");

        private Task<long> WritesFor(string key)
            => _f.ScalarAsync($"SELECT COUNT(*) FROM hook_writes WHERE key = '{key}'");

        // ---- signatures -------------------------------------------------------------------

        public static TheoryData<string> SignedRoutes => new() { "signed-plain", "stripe", "slack" };

        // Signs body for the route; slack is a function route (counted in hook_writes by key),
        // the other two are inbox routes (counted in webhook_inbox by delivery id).
        private static HttpRequestMessage Signed(string route, string body, string secret, long t, string? key = null)
        {
            var path = "/hooks/" + route + (key is null ? "" : "/" + key);
            var request = Post(path, body);
            var bytes = Encoding.UTF8.GetBytes(body);
            switch (route)
            {
                case "signed-plain":
                    request.Headers.Add("X-Signature", "sha256=" + HookSignature.Hex(secret, null, bytes));
                    break;
                case "stripe" or "stripe-limited":
                    request.Headers.Add("Stripe-Signature", HookSignature.SignTimestamped(secret, t, bytes));
                    break;
                default:
                    request.Headers.Add("X-Slack-Signature", "v0=" + HookSignature.Hex(secret, $"v0:{t}:", bytes));
                    request.Headers.Add("X-Slack-Request-Timestamp", t.ToString());
                    break;
            }
            return request;
        }

        private async Task<long> StoredOrCalled(string route, string id)
            => route == "slack"
                ? await WritesFor(id)
                : await _f.ScalarAsync($"SELECT COUNT(*) FROM webhook_inbox WHERE delivery_id = '{id}'");

        [Theory]
        [MemberData(nameof(SignedRoutes))]
        public async Task A_correctly_signed_call_is_accepted_and_a_rotated_secret_list_takes_either(string route)
        {
            SkipUnlessConfigured();
            foreach (var secret in new[] { InboundHooksFixture.OldSecret, InboundHooksFixture.NewSecret })
            {
                var id = Unique("ok");
                using var response = await _f.Client.SendAsync(Signed(route, $"{{\"id\":\"{id}\"}}", secret, Now, key: id));
                response.StatusCode.Should().Be(HttpStatusCode.OK, $"{route} signed with {secret}");
                (await StoredOrCalled(route, id)).Should().Be(1);
            }
        }

        [Theory]
        [MemberData(nameof(SignedRoutes))]
        public async Task A_tampered_body_wrong_secret_stale_timestamp_or_missing_header_is_401_and_stores_or_calls_nothing(string route)
        {
            SkipUnlessConfigured();
            var cases = new List<(string Why, Func<string, HttpRequestMessage> Build)>
            {
                ("tampered body", id =>
                {
                    var good = Signed(route, $"{{\"id\":\"{id}\"}}", InboundHooksFixture.NewSecret, Now, key: id);
                    var tampered = Post(good.RequestUri!.ToString(), $"{{\"id\":\"{id}\",\"x\":1}}");
                    foreach (var h in good.Headers)
                        tampered.Headers.TryAddWithoutValidation(h.Key, h.Value);
                    return tampered;
                }),
                ("wrong secret", id => Signed(route, $"{{\"id\":\"{id}\"}}", "some-other-secret", Now, key: id)),
                ("missing header", id => Post($"/hooks/{route}/{id}", $"{{\"id\":\"{id}\"}}")),
            };
            if (route != "signed-plain")
                cases.Add(("stale timestamp", id => Signed(route, $"{{\"id\":\"{id}\"}}", InboundHooksFixture.NewSecret, Now - 600, key: id)));

            foreach (var (why, build) in cases)
            {
                var id = Unique("bad");
                using var response = await _f.Client.SendAsync(build(id));
                response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, why);
                (await StoredOrCalled(route, id)).Should().Be(0, $"a {why} stores or calls nothing");
            }
        }

        [Fact]
        public async Task Failed_signatures_fill_the_window_but_a_correctly_signed_delivery_is_still_admitted()
        {
            SkipUnlessConfigured();
            var statuses = new List<HttpStatusCode>();
            for (var i = 0; i < 4; i++)
            {
                using var bad = await _f.Client.SendAsync(Signed("stripe-limited", $"{{\"id\":\"{Unique("junk")}\"}}", "wrong", Now));
                statuses.Add(bad.StatusCode);
            }
            statuses.Should().Equal(HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized,
                (HttpStatusCode)429);

            var id = Unique("real");
            using var good = await _f.Client.SendAsync(Signed("stripe-limited", $"{{\"id\":\"{id}\"}}", InboundHooksFixture.NewSecret, Now));
            good.StatusCode.Should().Be(HttpStatusCode.OK, "a verified signature is never refused for the rate");
            (await _f.ScalarAsync($"SELECT COUNT(*) FROM webhook_inbox WHERE delivery_id = '{id}'")).Should().Be(1);
        }

        // ---- inbox ------------------------------------------------------------------------

        [Fact]
        public async Task Json_that_jsonb_refuses_is_kept_as_a_string_rather_than_failing_every_retry()
        {
            SkipUnlessConfigured();
            var delivery = Unique("nul");
            var request = Post("/hooks/open-inbox", "{\"name\":\"a\\u0000b\",\"lone\":\"\\ud800\"}");
            request.Headers.Add("X-Delivery", delivery);
            using var response = await _f.Client.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await _f.TextAsync($"SELECT jsonb_typeof(payload) FROM webhook_inbox WHERE delivery_id = '{delivery}'"))
                .Should().Be("string");
        }

        [Theory]
        [InlineData("\"note\":\"\\u0000\"")]
        [InlineData("\"note\":\"\\ud800\"")]
        [InlineData("\"\\ud800\":1")]
        public async Task A_retry_of_json_that_jsonb_refuses_is_stored_once_under_its_delivery_id(string member)
        {
            SkipUnlessConfigured();
            var id = Unique("nul-id");
            var body = $"{{\"id\":\"{id}\",{member}}}";
            var answers = new List<string>();
            for (var i = 0; i < 2; i++)
            {
                using var response = await _f.Client.SendAsync(Signed("stripe", body, InboundHooksFixture.NewSecret, Now));
                response.StatusCode.Should().Be(HttpStatusCode.OK, $"delivery {i + 1}");
                answers.Add(await response.Content.ReadAsStringAsync());
            }

            answers.Should().Equal("{\"received\":true}", "{\"received\":true,\"duplicate\":true}");
            (await _f.ScalarAsync($"SELECT COUNT(*) FROM webhook_inbox WHERE payload::text LIKE '%{id}%'")).Should().Be(1);
            (await _f.TextAsync($"SELECT jsonb_typeof(payload) FROM webhook_inbox WHERE source = 'stripe' AND delivery_id = '{id}'"))
                .Should().Be("string");
        }

        [Fact]
        public async Task A_delivery_id_that_text_cannot_hold_is_left_out_and_the_event_is_still_stored()
        {
            SkipUnlessConfigured();
            foreach (var escape in new[] { "\\u0000", "\\ud800" })
            {
                var marker = Unique("bad-id");
                using var response = await _f.Client.SendAsync(Signed("stripe",
                    $"{{\"id\":\"{escape}\",\"marker\":\"{marker}\"}}", InboundHooksFixture.NewSecret, Now));
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                (await _f.ScalarAsync($"SELECT COUNT(*) FROM webhook_inbox WHERE payload::text LIKE '%{marker}%' AND delivery_id IS NULL"))
                    .Should().Be(1);
            }
        }

        [Fact]
        public async Task The_same_delivery_id_twice_stores_once_and_answers_200_both_times()
        {
            SkipUnlessConfigured();
            var id = Unique("evt");
            var body = $"{{\"id\":\"{id}\",\"type\":\"checkout.session.completed\"}}";
            for (var i = 0; i < 2; i++)
            {
                using var response = await _f.Client.SendAsync(Signed("stripe", body, InboundHooksFixture.NewSecret, Now));
                response.StatusCode.Should().Be(HttpStatusCode.OK, $"delivery {i + 1}");
            }
            (await _f.ScalarAsync($"SELECT COUNT(*) FROM webhook_inbox WHERE source = 'stripe' AND delivery_id = '{id}'")).Should().Be(1);
            (await _f.TextAsync($"SELECT payload->>'type' FROM webhook_inbox WHERE delivery_id = '{id}'"))
                .Should().Be("checkout.session.completed", "the body is stored as jsonb");
        }

        [Fact]
        public async Task Each_call_without_a_delivery_id_is_its_own_row_and_a_non_json_body_is_kept_as_a_string()
        {
            SkipUnlessConfigured();
            var marker = Unique("form");
            for (var i = 0; i < 2; i++)
            {
                using var response = await _f.Client.SendAsync(Post("/hooks/open-inbox", $"a=1&marker={marker}",
                    "application/x-www-form-urlencoded"));
                response.StatusCode.Should().Be(HttpStatusCode.OK);
            }
            (await _f.ScalarAsync($"SELECT COUNT(*) FROM webhook_inbox WHERE source = 'open-inbox' AND payload #>> '{{}}' = 'a=1&marker={marker}'"))
                .Should().Be(2, "no delivery id means no deduplication, and the body survives as a JSON string");

            var delivery = Unique("hdr");
            for (var i = 0; i < 2; i++)
            {
                var request = Post("/hooks/open-inbox", "{}");
                request.Headers.Add("X-Delivery", delivery);
                using var response = await _f.Client.SendAsync(request);
                response.StatusCode.Should().Be(HttpStatusCode.OK);
            }
            (await _f.ScalarAsync($"SELECT COUNT(*) FROM webhook_inbox WHERE delivery_id = '{delivery}'"))
                .Should().Be(1, "DeliveryIdHeader deduplicates on the header's value");
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_300_KiB_body_is_413_with_or_without_a_declared_length_and_stores_nothing(bool declared)
        {
            SkipUnlessConfigured();
            var before = await InboxCount("open-inbox");
            var payload = Encoding.UTF8.GetBytes("{\"pad\":\"" + new string('x', 300 * 1024) + "\"}");
            using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/open-inbox")
            {
                Content = declared
                    ? new ByteArrayContent(payload)
                    : new StreamContent(new NonSeekableStream(payload)),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            if (!declared)
                request.Content.Headers.ContentLength.Should().BeNull("the chunked probe declares no length");
            using var response = await _f.Client.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
            (await InboxCount("open-inbox")).Should().Be(before);
        }

        [Fact]
        public async Task A_route_answers_without_a_session_and_is_never_served_the_spa()
        {
            SkipUnlessConfigured();
            // Control: the login gate covers every other route (auth is on), and the SPA serves index.html.
            using var spaRequest = new HttpRequestMessage(HttpMethod.Get, "/some/spa/route");
            spaRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using (var gated = await _f.Client.SendAsync(spaRequest))
                gated.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the gate answers an API-style caller 401");
            using var signedIn = new HttpRequestMessage(HttpMethod.Get, "/some/spa/route");
            signedIn.Headers.Add(InboundHooksFixture.TestUserHeader, "ada");
            using (var spa = await _f.Client.SendAsync(signedIn))
                (await spa.Content.ReadAsStringAsync()).Should().Contain("spa index", "control: the SPA fallback serves other routes");

            using var hook = await _f.Client.SendAsync(Post("/hooks/open-inbox", "{\"a\":1}"));
            hook.StatusCode.Should().Be(HttpStatusCode.OK, "a hook route is ahead of the login gate");

            using var unknown = await _f.Client.GetAsync("/hooks/no-such-route");
            unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await unknown.Content.ReadAsStringAsync()).Should().NotContain("spa index");

            using var deep = await _f.Client.GetAsync("/hooks/echo/a/b");
            deep.StatusCode.Should().Be(HttpStatusCode.NotFound, "a route takes at most one key segment");

            using var wrongMethod = await _f.Client.GetAsync("/hooks/open-inbox");
            wrongMethod.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
            wrongMethod.Content.Headers.Allow.Should().Contain("POST");
        }

        // ---- basic ------------------------------------------------------------------------

        [Fact]
        public async Task Basic_credentials_are_checked_and_a_wrong_password_is_401()
        {
            SkipUnlessConfigured();
            var before = await InboxCount("postmark");

            HttpRequestMessage Bounce(string user, string password)
            {
                var r = Post("/hooks/postmark", "{\"RecordType\":\"Bounce\",\"Email\":\"a@example.test\"}");
                r.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
                return r;
            }

            using (var wrong = await _f.Client.SendAsync(Bounce("pm-user", "nope")))
            {
                wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
                wrong.Headers.WwwAuthenticate.Should().ContainSingle(h => h.Scheme == "Basic");
            }
            using (var none = await _f.Client.SendAsync(Post("/hooks/postmark", "{}")))
                none.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await InboxCount("postmark")).Should().Be(before, "a refused delivery stores nothing");

            using var right = await _f.Client.SendAsync(Bounce("pm-user", "pm-password"));
            right.StatusCode.Should().Be(HttpStatusCode.OK);
            (await InboxCount("postmark")).Should().Be(before + 1);
        }

        // ---- function ---------------------------------------------------------------------

        private static async Task<JsonElement> Json(HttpResponseMessage response)
            => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

        [Fact]
        public async Task An_anonymous_route_passes_key_and_body_with_a_null_caller_and_withholds_credentials_headers()
        {
            SkipUnlessConfigured();
            var key = Unique("tok");
            var request = Post($"/hooks/echo/{key}", "decision=accepted&note=ok", "application/x-www-form-urlencoded");
            request.Headers.Add("Cookie", "session=abc");
            request.Headers.TryAddWithoutValidation("Authorization", "Basic Zm9vOmJhcg==");
            request.Headers.Add("X-Marker", "seen");
            using var response = await _f.Client.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            var body = await Json(response);
            body.GetProperty("key").GetString().Should().Be(key);
            body.GetProperty("body").GetString().Should().Be("decision=accepted&note=ok");
            body.GetProperty("caller").ValueKind.Should().Be(JsonValueKind.Null);
            body.GetProperty("marker").GetString().Should().Be("seen", "other headers reach the function");
            body.GetProperty("has_cookie").GetBoolean().Should().BeFalse();
            body.GetProperty("has_authorization").GetBoolean().Should().BeFalse();
        }

        [Fact]
        public async Task A_function_created_after_the_route_answered_503_serves_a_later_call()
        {
            SkipUnlessConfigured();
            using (var missing = await _f.Client.SendAsync(Post("/hooks/late/k", "")))
                missing.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            await _f.Db.ExecuteAsync("""
                CREATE FUNCTION late_hook(key text, headers jsonb, body text, caller jsonb) RETURNS jsonb
                LANGUAGE sql AS $$ SELECT jsonb_build_object('body', 'here now') $$
                """);

            (await AnswerOnceReadyAsync("/hooks/late/k")).Should().Be((HttpStatusCode.OK, "here now"));
        }

        [Fact]
        public async Task A_resume_function_created_after_a_call_could_not_wait_serves_a_later_call()
        {
            SkipUnlessConfigured();
            using (var missing = await _f.Client.SendAsync(Post("/hooks/late-wait/k", "")))
                missing.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            await _f.Db.ExecuteAsync("""
                CREATE FUNCTION late_wait_hook_resume(key text, context jsonb) RETURNS jsonb
                LANGUAGE sql AS $$ SELECT jsonb_build_object('body', 'resumed') $$
                """);

            (await AnswerOnceReadyAsync("/hooks/late-wait/k")).Should().Be((HttpStatusCode.OK, "resumed"));
        }

        // Calls until the route answers 200, for at most 10 seconds; returns the last answer.
        private async Task<(HttpStatusCode, string)> AnswerOnceReadyAsync(string path)
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                using var response = await _f.Client.SendAsync(Post(path, ""));
                if (response.StatusCode == HttpStatusCode.OK || waited.Elapsed > TimeSpan.FromSeconds(10))
                    return (response.StatusCode, await response.Content.ReadAsStringAsync());
                await Task.Delay(200);
            }
        }

        [Fact]
        public async Task A_trigger_sees_bifrost_hook_set_to_the_route_name()
        {
            SkipUnlessConfigured();
            var key = Unique("trg");
            using var response = await _f.Client.SendAsync(Post($"/hooks/echo/{key}", ""));
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await _f.TextAsync($"SELECT via FROM hook_writes WHERE key = '{key}'")).Should().Be("echo");
            (await _f.TextAsync("SELECT coalesce(current_setting('bifrost.hook', true), '')"))
                .Should().BeEmpty("the setting is transaction-local and never leaks to another session");
        }

        [Fact]
        public async Task A_session_route_refuses_an_anonymous_caller_and_passes_the_caller_context()
        {
            SkipUnlessConfigured();
            var key = Unique("ses");
            using (var anonymous = await _f.Client.SendAsync(Post($"/hooks/session-echo/{key}", "{}")))
                anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await WritesFor(key)).Should().Be(0, "a refused call calls nothing");

            var crossSite = Post($"/hooks/session-echo/{key}", "{}");
            crossSite.Headers.Add(InboundHooksFixture.TestUserHeader, "ada");
            crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
            crossSite.Headers.Add("Cookie", "session=abc");
            using (var refused = await _f.Client.SendAsync(crossSite))
                refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, "a cookie session from another site is not the caller's intent");

            var request = Post($"/hooks/session-echo/{key}", "{}");
            request.Headers.Add(InboundHooksFixture.TestUserHeader, "ada");
            request.Headers.Add("Sec-Fetch-Site", "same-origin");
            request.Headers.Add("Cookie", "session=abc");
            using var response = await _f.Client.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var caller = (await Json(response)).GetProperty("caller");
            caller.ValueKind.Should().Be(JsonValueKind.Object);
            caller.EnumerateObject().Select(p => p.Value.ToString()).Should().Contain("ada", "the caller's identity reaches the function");
            caller.TryGetProperty("user", out _).Should().BeFalse("the raw principal is not serialized");
        }

        [Fact]
        public async Task A_returned_303_redirects_a_plain_form_post()
        {
            SkipUnlessConfigured();
            using var response = await _f.Client.SendAsync(Post("/hooks/decide/tok123", "decision=accepted",
                "application/x-www-form-urlencoded"));
            response.StatusCode.Should().Be(HttpStatusCode.SeeOther);
            response.Headers.Location!.ToString().Should().Be("/e/tok123?decided=accepted");
        }

        [Fact]
        public async Task A_header_value_that_cannot_be_sent_is_a_500_found_before_the_commit()
        {
            SkipUnlessConfigured();
            var key = Unique("hdr");
            using var response = await _f.Client.SendAsync(Post($"/hooks/bad-header/{key}", "{}"));
            response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            (await WritesFor(key)).Should().Be(0, "the function's work is rolled back, not committed behind a 500");
        }

        [Fact]
        public async Task A_function_exception_is_a_500_whose_body_carries_no_sql_text()
        {
            SkipUnlessConfigured();
            using var response = await _f.Client.SendAsync(Post("/hooks/boom/k1", "{}"));
            response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            var text = await response.Content.ReadAsStringAsync();
            text.Should().Be("{\"error\":\"hook_failed\"}");
            text.Should().NotContain("secret sql text");
        }

        [Fact]
        public async Task The_anonymous_rate_limit_answers_429()
        {
            SkipUnlessConfigured();
            for (var i = 0; i < 2; i++)
            {
                using var ok = await _f.Client.SendAsync(Post($"/hooks/limited/{Unique("rl")}", "{}"));
                ok.StatusCode.Should().Be(HttpStatusCode.OK, $"call {i + 1} of 2 per minute");
            }
            var key = Unique("rl");
            using var limited = await _f.Client.SendAsync(Post($"/hooks/limited/{key}", "{}"));
            limited.StatusCode.Should().Be((HttpStatusCode)429);
            limited.Headers.RetryAfter.Should().NotBeNull();
            (await WritesFor(key)).Should().Be(0);
        }

        // ---- await ------------------------------------------------------------------------

        // Listens on the channel wait_hook notifies inside its own transaction: the notification is
        // delivered at that transaction's commit, after the hook registered its waiter.
        private sealed class ReadyListener : IAsyncDisposable
        {
            private readonly NpgsqlConnection _conn;
            private readonly Dictionary<string, TaskCompletionSource> _ready = new();
            private readonly CancellationTokenSource _stop = new();
            private readonly Task _loop;

            private ReadyListener(NpgsqlConnection conn)
            {
                _conn = conn;
                _conn.Notification += (_, e) =>
                {
                    lock (_ready)
                        if (_ready.TryGetValue(e.Payload, out var tcs))
                            tcs.TrySetResult();
                };
                _loop = Task.Run(async () =>
                {
                    try
                    {
                        while (!_stop.IsCancellationRequested)
                            await _conn.WaitAsync(_stop.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        // Disposed: the listen ends.
                    }
                });
            }

            public static async Task<ReadyListener> StartAsync(string connectionString)
            {
                var conn = new NpgsqlConnection(connectionString);
                await conn.OpenAsync();
                await using (var cmd = new NpgsqlCommand("LISTEN hook_test_ready", conn))
                    await cmd.ExecuteNonQueryAsync();
                return new ReadyListener(conn);
            }

            public Task Ready(string key)
            {
                lock (_ready)
                {
                    if (!_ready.TryGetValue(key, out var tcs))
                        _ready[key] = tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    return tcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
                }
            }

            public async ValueTask DisposeAsync()
            {
                _stop.Cancel();
                await _loop;
                await _conn.DisposeAsync();
            }
        }

        private Task Notify(string key) => _f.ScalarAsync($"SELECT 0 FROM (SELECT pg_notify('bifrost_await', '{key}')) n");

        [Fact]
        public async Task An_awaiting_call_answers_when_the_notify_arrives()
        {
            SkipUnlessConfigured();
            await using var ready = await ReadyListener.StartAsync(_f.Db.ConnectionString);
            var key = Unique("await");
            var readyTask = ready.Ready(key);
            var started = DateTimeOffset.UtcNow;
            var call = _f.Client.SendAsync(Post($"/hooks/wait/{key}", "{\"timeout\":20}"));
            await readyTask;
            call.IsCompleted.Should().BeFalse("the call waits for the notify");
            await Notify(key);

            using var response = await call;
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await Json(response);
            body.GetProperty("key").GetString().Should().Be(key);
            body.GetProperty("timed_out").GetBoolean().Should().BeFalse();
            (DateTimeOffset.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(15), "it answered on the event, not at the timeout");
        }

        [Fact]
        public async Task An_awaiting_call_answers_timed_out_at_its_timeout()
        {
            SkipUnlessConfigured();
            var key = Unique("late");
            var started = DateTimeOffset.UtcNow;
            using var response = await _f.Client.SendAsync(Post($"/hooks/wait/{key}", "{\"timeout\":1}"));
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await Json(response)).GetProperty("timed_out").GetBoolean().Should().BeTrue();
            (DateTimeOffset.UtcNow - started).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1));
        }

        [Fact]
        public async Task Two_concurrent_waiters_on_different_keys_each_get_their_own_answer()
        {
            SkipUnlessConfigured();
            await using var ready = await ReadyListener.StartAsync(_f.Db.ConnectionString);
            var a = Unique("wa");
            var b = Unique("wb");
            var readyA = ready.Ready(a);
            var readyB = ready.Ready(b);
            var callA = _f.Client.SendAsync(Post($"/hooks/wait/{a}", "{\"timeout\":20}"));
            var callB = _f.Client.SendAsync(Post($"/hooks/wait/{b}", "{\"timeout\":20}"));
            await Task.WhenAll(readyA, readyB);

            await Notify(b);
            using (var responseB = await callB)
            {
                var bodyB = await Json(responseB);
                bodyB.GetProperty("key").GetString().Should().Be(b);
                bodyB.GetProperty("timed_out").GetBoolean().Should().BeFalse();
            }
            callA.IsCompleted.Should().BeFalse("b's notify does not wake a");

            await Notify(a);
            using var responseA = await callA;
            var bodyA = await Json(responseA);
            bodyA.GetProperty("key").GetString().Should().Be(a);
            bodyA.GetProperty("timed_out").GetBoolean().Should().BeFalse();
        }

        internal sealed class NonSeekableStream : Stream
        {
            private readonly MemoryStream _inner;
            public NonSeekableStream(byte[] bytes) => _inner = new MemoryStream(bytes);
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
