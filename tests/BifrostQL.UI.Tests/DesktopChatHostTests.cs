using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Chat;
using BifrostQL.Sqlite;
using BifrostQL.UI.Web;
using FluentAssertions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// The chat assistant inside bifrostui (LLM slice C4): <c>/_chat</c> is served from loopback as
/// the fixed desktop principal when <c>ANTHROPIC_API_KEY</c> is set and the model has the chat
/// tables; a foreign Host is refused; <c>--expose</c> with a key exits 2; no key means
/// <c>/api/health</c> says <c>no-key</c> and <c>/_chat</c> is 404; the key never appears in an
/// <c>/api/*</c> response or the log.
/// </summary>
public sealed class DesktopChatHostTests
{
    private static readonly string[] ChatRules =
    [
        "main.conversations { chat-conversations: enabled; chat-title: title }",
        "main.messages { chat-messages: enabled; chat-role: role; chat-content: content; " +
            "chat-conversation-fk: conversation_id; chat-created-at: created_at }",
    ];

    // ---- Real process: the environment is the only key source (D13) -----------------------------

    [Fact]
    public async Task KeyInEnvironment_AndChatTables_CreatesConversationFromLoopback_RefusesForeignHost_NeverLeaksTheKey()
    {
        var dir = NewScratchDir();
        try
        {
            var db = Path.Combine(dir, "c4-chat.db");
            await CreateChatDatabaseAsync(db);
            var canary = $"sk-ant-c4-canary-{Guid.NewGuid():N}";
            var env = new Dictionary<string, string>
            {
                ["ANTHROPIC_API_KEY"] = canary,
                ["BifrostQL__Metadata__0"] = ChatRules[0],
                ["BifrostQL__Metadata__1"] = ChatRules[1],
            };

            await using var ui = await UiProcess.StartAsync(
                $"\"Data Source={db}\" --headless --vault \"{Path.Combine(dir, "c4-vault.json")}\"", env);

            // Health names the chat ready: the key reached the host (the control for every
            // absence assertion below).
            var health = await ui.GetJsonAsync("/api/health");
            health.GetProperty("chat").GetString().Should().Be("ready", ui.Log);

            // Loopback: the conversation is created, as the desktop principal, in the user's DB.
            using (var create = await ui.Client.PostAsync("/_chat/conversations",
                       new StringContent("{\"title\":\"c4 loopback\"}", Encoding.UTF8, "application/json")))
            {
                var body = await create.Content.ReadAsStringAsync();
                create.StatusCode.Should().Be(HttpStatusCode.OK, body);
                JsonDocument.Parse(body).RootElement.GetProperty("id").GetInt64().Should().BeGreaterThan(0);
            }
            (await CountConversationsAsync(db, "c4 loopback")).Should().Be(1);

            // A foreign Host (DNS rebinding) is refused, and nothing is written.
            using (var foreign = new HttpRequestMessage(HttpMethod.Post, "/_chat/conversations"))
            {
                foreign.Headers.Host = $"evil.example:{ui.Port}";
                foreign.Content = new StringContent("{\"title\":\"c4 foreign\"}", Encoding.UTF8, "application/json");
                using var refused = await ui.Client.SendAsync(foreign);
                refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            }
            (await CountConversationsAsync(db, "c4 foreign")).Should().Be(0);

            // Every GET /api/* route the host maps: none carries the key.
            var routes = await ApiGetRoutesAsync();
            routes.Should().Contain("/api/health").And.Contain("/api/diagnostics");
            foreach (var route in routes)
            {
                using var response = await ui.Client.GetAsync(route);
                var text = await response.Content.ReadAsStringAsync();
                text.Should().NotContain(canary, "GET {0} must never carry the api key", route);
            }

            var log = await ui.StopAsync();
            log.Should().Contain("Chat assistant: ANTHROPIC_API_KEY is set", "the log is captured (control)");
            log.Should().NotContain(canary, "the api key must never be logged");
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task ExposeWithKeyInEnvironment_ExitsTwo_NamingBothSettings()
    {
        var dir = NewScratchDir();
        try
        {
            var env = new Dictionary<string, string> { ["ANTHROPIC_API_KEY"] = "sk-ant-c4-expose" };
            var (exitCode, log) = await UiProcess.RunToExitAsync(
                $"--headless --expose --port {GetFreePort()} --vault \"{Path.Combine(dir, "c4-vault.json")}\"",
                env, TimeSpan.FromSeconds(30));

            exitCode.Should().Be(2, log);
            log.Should().Contain("--expose").And.Contain("ANTHROPIC_API_KEY");
            log.Should().NotContain("sk-ant-c4-expose");
            log.Should().NotContain("server started", "the host must not start beyond loopback");
        }
        finally
        {
            TryDelete(dir);
        }
    }

    // ---- In-process host: the mount decisions ---------------------------------------------------

    [Fact]
    public async Task NoKey_HealthSaysNoKey_AndChatIs404()
    {
        var dir = NewScratchDir();
        try
        {
            var db = Path.Combine(dir, "c4-chat.db");
            await CreateChatDatabaseAsync(db);
            await using var host = await InProcessHost.StartAsync(db, apiKey: null);
            host.Registry.ReplaceAll([ChatProfile("chatty")]);

            (await host.HealthChatAsync(null)).Should().Be("no-key");
            (await host.HealthChatAsync("chatty")).Should().Be("no-key");

            using var response = await host.PostConversationAsync("?profile=chatty");
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await response.Content.ReadAsStringAsync()).Should().Contain("\"not-found\"",
                "the gate answers, not the SPA fallback's index.html");
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task Key_ChatTablesOnlyInAProfile_HealthAndChatFollowTheSelectedProfile()
    {
        var dir = NewScratchDir();
        try
        {
            var db = Path.Combine(dir, "c4-chat.db");
            await CreateChatDatabaseAsync(db);
            await using var host = await InProcessHost.StartAsync(db, apiKey: "sk-ant-c4-inproc");
            host.Registry.ReplaceAll([ChatProfile("chatty"), ChatProfile("gated", requireRole: "chat-user")]);

            // The raw database declares no chat pair.
            (await host.HealthChatAsync(null)).Should().Be("no-tables");
            using (var raw = await host.PostConversationAsync(""))
                raw.StatusCode.Should().Be(HttpStatusCode.NotFound);

            // The selected profile declares it: the chat runs pinned to that profile.
            (await host.HealthChatAsync("chatty")).Should().Be("ready");
            using (var pinned = await host.PostConversationAsync("?profile=chatty"))
                pinned.StatusCode.Should().Be(HttpStatusCode.OK, await pinned.Content.ReadAsStringAsync());
            (await CountConversationsAsync(db, "c4 in-process")).Should().Be(1);

            // A profile the desktop principal may not use (requireRole) is refused, not widened.
            using (var refused = await host.PostConversationAsync("?profile=gated"))
                refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);

            // An unknown profile is 404.
            using (var unknown = await host.PostConversationAsync("?profile=nosuch"))
                unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await CountConversationsAsync(db, "c4 in-process")).Should().Be(1);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    // ---- A-25: a profile that is not ready says which prerequisite is unresolved -----------------

    [Fact]
    public async Task NotReady_HealthNamesEachUnresolvedChatPrerequisite()
    {
        var dir = NewScratchDir();
        try
        {
            var db = Path.Combine(dir, "a25-chat.db");
            await CreateChatDatabaseAsync(db);
            await using var host = await InProcessHost.StartAsync(db, apiKey: "sk-ant-a25-inproc");
            host.Registry.ReplaceAll([
                ChatProfile("chatty"),
                new BifrostProfile { Name = "explore-only", Metadata = ["main.conversations { chat-connector: explore }"] },
                new BifrostProfile { Name = "half-pair", Metadata = [ChatRules[0]] },
            ]);

            // Control: a ready profile lists nothing.
            var ready = await host.HealthAsync("chatty");
            ready.GetProperty("chat").GetString().Should().Be("ready");
            ready.GetProperty("chatProblems").EnumerateArray().Should().BeEmpty();

            // Neither half marked: both are named, by the key that marks them.
            var none = await host.HealthAsync("explore-only");
            none.GetProperty("chat").GetString().Should().Be("no-tables");
            Problems(none).Should().Equal(
                "The profile 'explore-only' has no conversations table: no table is marked 'chat-conversations: enabled'.",
                "The profile 'explore-only' has no messages table: no table is marked 'chat-messages: enabled' with its " +
                    "chat-role, chat-content, chat-conversation-fk and chat-created-at columns.");

            // Half a pair: the profile does not build, and the model validator's own words say why.
            var half = await host.HealthAsync("half-pair");
            half.GetProperty("chat").GetString().Should().Be("no-tables");
            Problems(half).Should().ContainSingle().Which.Should()
                .StartWith("The profile 'half-pair' does not build: ")
                .And.Contain("main.conversations").And.Contain("chat-messages");

            // A profile the server does not hold is named as not applied.
            var unknown = await host.HealthAsync("nosuch");
            Problems(unknown).Should().Equal(
                "The profile 'nosuch' is not applied on the server. Save it and press Apply in the Metadata pane, or choose another profile.");

            // Chat rules whose selectors name no table (a profile file edited by hand): the
            // selector is named, in the Metadata pane's Validate words.
            host.Registry.ReplaceAll([new BifrostProfile
            {
                Name = "typo",
                Metadata = [ChatRules[0].Replace("main.conversations", "main.conversation"), ChatRules[1].Replace("main.messages", "main.message")],
            }]);
            Problems(await host.HealthAsync("typo")).Should().HaveCount(4).And.EndWith(
            [
                "The profile 'typo' marks a chat table with a rule that matches nothing: " +
                    "Selector 'main.conversation' matches nothing: it names no table in the database (expected 'schema.table'). The rule would have no effect; check the spelling.",
                "The profile 'typo' marks a chat table with a rule that matches nothing: " +
                    "Selector 'main.message' matches nothing: it names no table in the database (expected 'schema.table'). The rule would have no effect; check the spelling.",
            ]);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    // A-25: a profile replaced under its own name (the registry rebound, its models never reset)
    // was answered from the replaced profile's model: chat rules added to an applied profile left
    // the Assistant at "no chat tables" though the profile validated.
    [Fact]
    public async Task A_profile_rebound_with_chat_rules_is_ready_without_a_model_reset()
    {
        var dir = NewScratchDir();
        try
        {
            var db = Path.Combine(dir, "a25-rebind.db");
            await CreateChatDatabaseAsync(db);
            await using var host = await InProcessHost.StartAsync(db, apiKey: "sk-ant-a25-inproc");
            host.Registry.ReplaceAll([new BifrostProfile { Name = "hunt2", Metadata = ["main.conversations { chat-connector: explore }"] }]);
            (await host.HealthChatAsync("hunt2")).Should().Be("no-tables", "the control: the first rules mark no chat pair");

            host.Registry.ReplaceAll([new BifrostProfile { Name = "hunt2", Metadata = ChatRules }]);

            var health = await host.HealthAsync("hunt2");
            Problems(health).Should().BeEmpty();
            health.GetProperty("chat").GetString().Should().Be("ready");
        }
        finally
        {
            TryDelete(dir);
        }
    }

    private static List<string?> Problems(JsonElement health) =>
        health.GetProperty("chatProblems").EnumerateArray().Select(e => e.GetString()).ToList();

    // ---- The embedding seam (the desktop E2E suite's scripted model, C5) -------------------------

    [Fact]
    public async Task HostRegisteredModel_NoKey_ServesTheChatOnThatModel()
    {
        var dir = NewScratchDir();
        try
        {
            var db = Path.Combine(dir, "c5-chat.db");
            await CreateChatDatabaseAsync(db);
            var model = new SilentModel();
            await using var host = await InProcessHost.StartAsync(db, apiKey: null,
                hostServices: services => services.AddSingleton<IChatCompletionService>(model));
            host.Registry.ReplaceAll([ChatProfile("chatty")]);

            (await host.HealthChatAsync("chatty")).Should().Be("ready", "a host-registered model enables the chat with no key");
            using var created = await host.PostConversationAsync("?profile=chatty");
            created.StatusCode.Should().Be(HttpStatusCode.OK, await created.Content.ReadAsStringAsync());
            host.Services.GetRequiredService<IChatCompletionService>().Should().BeSameAs(model,
                "the app resolves the host's model, not the Anthropic client");
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void HostRegisteredModel_IsNeverServedOnAnExposedHost(bool expose, bool enabled)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IChatCompletionService>(new SilentModel());
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();

        DesktopChat.Configure(services, configuration, new ConnectionState(), apiKey: null, expose).Enabled
            .Should().Be(enabled);
    }

    private sealed class SilentModel : IChatCompletionService
    {
        public async IAsyncEnumerable<ChatCompletionEvent> StreamAsync(
            IReadOnlyList<ChatCompletionMessage> history,
            ChatCompletionRequestOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatCompletionResult("", ChatCompletionStopReason.Complete, null, 0, 0);
        }
    }

    // ---- Desktop principal ----------------------------------------------------------------------

    [Theory]
    [InlineData("127.0.0.1", "localhost", true)]
    [InlineData("::1", "[::1]", true)]
    [InlineData("::ffff:127.0.0.1", "127.0.0.1", true)]
    [InlineData("192.168.1.20", "localhost", false)]
    [InlineData("127.0.0.1", "evil.example", false)]
    [InlineData(null, "localhost", false)]
    public void DesktopPrincipal_IsStampedOnlyOnLoopbackPeerAndHost(string? remote, string host, bool stamped)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Connection.RemoteIpAddress = remote is null ? null : IPAddress.Parse(remote);
        context.Request.Host = new Microsoft.AspNetCore.Http.HostString(host, 5000);

        DesktopPrincipal.TryStamp(context).Should().Be(stamped);

        context.User.Identity?.IsAuthenticated.Should().Be(stamped);
        if (stamped)
            context.User.FindFirst("sub")?.Value.Should().Be("desktop");
    }

    // ---- Fixtures -------------------------------------------------------------------------------

    private static BifrostProfile ChatProfile(string name, string? requireRole = null) => new()
    {
        Name = name,
        Metadata = ChatRules,
        RequireRole = requireRole,
    };

    private static async Task CreateChatDatabaseAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE conversations (
                id    INTEGER PRIMARY KEY,
                title TEXT NULL
            );
            CREATE TABLE messages (
                id              INTEGER PRIMARY KEY,
                conversation_id INTEGER NOT NULL REFERENCES conversations(id),
                role            TEXT NOT NULL,
                content         TEXT NULL,
                created_at      DATETIME NULL
            );
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountConversationsAsync(string path, string title)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM conversations WHERE title = $title";
        command.Parameters.AddWithValue("$title", title);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>The GET routes under /api the desktop host maps, read from its endpoint data sources.</summary>
    private static async Task<List<string>> ApiGetRoutesAsync()
    {
        var state = new ConnectionState();
        await using var sshTunnel = new SshTunnelManager();
        var app = BifrostUiWebHost.Build(null, 0, state, sshTunnel);
        try
        {
            return ((IEndpointRouteBuilder)app).DataSources
                .SelectMany(source => source.Endpoints)
                .OfType<RouteEndpoint>()
                .Where(e => e.RoutePattern.RawText?.StartsWith("/api/", StringComparison.Ordinal) == true
                            && e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()
                                ?.HttpMethods.Contains("GET") == true
                            && e.RoutePattern.Parameters.Count == 0)
                .Select(e => e.RoutePattern.RawText!)
                .Distinct()
                .ToList();
        }
        finally
        {
            await ((IAsyncDisposable)app).DisposeAsync();
        }
    }

    private static string NewScratchDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"c4-desktop-chat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>The desktop host built and started in this process on a loopback port.</summary>
    private sealed class InProcessHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly SshTunnelManager _ssh;

        private InProcessHost(WebApplication app, SshTunnelManager ssh, HttpClient client)
        {
            _app = app;
            _ssh = ssh;
            Client = client;
        }

        public HttpClient Client { get; }

        public BifrostProfileRegistry Registry => _app.Services.GetRequiredService<BifrostProfileRegistry>();

        public IServiceProvider Services => _app.Services;

        public static async Task<InProcessHost> StartAsync(string dbPath, string? apiKey, Action<IServiceCollection>? hostServices = null)
        {
            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            var connectionString = $"Data Source={dbPath}";
            var state = new ConnectionState();
            state.SetInitial(connectionString, BifrostDbProvider.Sqlite);
            var ssh = new SshTunnelManager();
            var app = BifrostUiWebHost.Build(connectionString, 0, state, ssh, expose: false, chatApiKey: apiKey, hostServices);
            var failure = await HostStartup.TryStartAsync(app, 0, CancellationToken.None);
            failure.Should().BeNull();
            var address = new Uri(app.Urls.Single());
            return new InProcessHost(app, ssh, new HttpClient { BaseAddress = address });
        }

        public async Task<string?> HealthChatAsync(string? profile)
        {
            var path = profile is null ? "/api/health" : $"/api/health?profile={Uri.EscapeDataString(profile)}";
            var text = await Client.GetStringAsync(path);
            return JsonDocument.Parse(text).RootElement.GetProperty("chat").GetString();
        }

        public async Task<JsonElement> HealthAsync(string? profile)
        {
            var path = profile is null ? "/api/health" : $"/api/health?profile={Uri.EscapeDataString(profile)}";
            return JsonDocument.Parse(await Client.GetStringAsync(path)).RootElement.Clone();
        }

        public Task<HttpResponseMessage> PostConversationAsync(string query) =>
            Client.PostAsync($"/_chat/conversations{query}",
                new StringContent("{\"title\":\"c4 in-process\"}", Encoding.UTF8, "application/json"));

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            await _ssh.DisposeAsync();
        }
    }

    /// <summary>bifrostui run as a child process, with its output captured.</summary>
    private sealed class UiProcess : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly StringBuilder _log;

        private UiProcess(Process process, StringBuilder log, int port)
        {
            _process = process;
            _log = log;
            Port = port;
            Client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        }

        public int Port { get; }
        public HttpClient Client { get; }

        public string Log
        {
            get { lock (_log) return _log.ToString(); }
        }

        public static async Task<UiProcess> StartAsync(string arguments, IReadOnlyDictionary<string, string> env)
        {
            var port = GetFreePort();
            var (process, log) = Launch($"{arguments} --port {port}", env);
            var ui = new UiProcess(process, log, port);
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < deadline)
            {
                if (process.HasExited)
                {
                    process.WaitForExit();
                    throw new InvalidOperationException($"bifrostui exited early ({process.ExitCode}).\n{ui.Log}");
                }
                try
                {
                    using var probe = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    using var response = await ui.Client.GetAsync("/api/health", probe.Token);
                    if (response.IsSuccessStatusCode)
                        return ui;
                }
                catch (HttpRequestException) { }
                catch (OperationCanceledException) { }
                await Task.Delay(250);
            }
            await ui.DisposeAsync();
            throw new TimeoutException($"bifrostui did not become healthy.\n{ui.Log}");
        }

        public static async Task<(int ExitCode, string Log)> RunToExitAsync(
            string arguments, IReadOnlyDictionary<string, string> env, TimeSpan timeout)
        {
            var (process, log) = Launch(arguments, env);
            using (process)
            {
                using var cts = new CancellationTokenSource(timeout);
                try
                {
                    await process.WaitForExitAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    lock (log) return (-1, "did not exit: " + log);
                }
                process.WaitForExit();
                lock (log) return (process.ExitCode, log.ToString());
            }
        }

        public async Task<JsonElement> GetJsonAsync(string path)
        {
            var text = await Client.GetStringAsync(path);
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        /// <summary>Stops the process and returns everything it wrote.</summary>
        public async Task<string> StopAsync()
        {
            await DisposeAsync();
            return Log;
        }

        public ValueTask DisposeAsync()
        {
            Client.Dispose();
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
                _process.WaitForExit(10_000);
                _process.WaitForExit();
            }
            catch (InvalidOperationException) { }
            _process.Dispose();
            return ValueTask.CompletedTask;
        }

        private static (Process Process, StringBuilder Log) Launch(string arguments, IReadOnlyDictionary<string, string> env)
        {
            var uiDll = HeadlessUiServer.ResolveUiAssembly();
            var psi = new ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"\"{uiDll}\" {arguments}",
                WorkingDirectory = Path.GetDirectoryName(uiDll)!,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.Environment.Remove("ANTHROPIC_API_KEY");
            foreach (var (key, value) in env)
                psi.Environment[key] = value;

            var log = new StringBuilder();
            var process = new Process { StartInfo = psi };
            process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return (process, log);
        }
    }
}
