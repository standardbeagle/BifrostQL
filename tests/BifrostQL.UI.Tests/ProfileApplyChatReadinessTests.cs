using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using BifrostQL.Core.Model;
using BifrostQL.SqlServer;
using BifrostQL.TestDb;
using BifrostQL.UI.NativeBridge;
using BifrostQL.UI.Web;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace BifrostQL.UI.Tests;

/// <summary>
/// Hunt 2, A-25: the Metadata pane's author makes a profile, exposes four tables to the assistant,
/// saves and applies it, opens the Assistant (which reads the profile's model), then adds the chat
/// table rules, saves, applies and checks again. The Assistant must then be ready, or name a real
/// cause. Driven through the pane's own bridge kinds and <c>/api/health</c>, on SQL Server with the
/// hunt's own database.
/// </summary>
public sealed class ProfileApplyChatReadinessTests(ITestOutputHelper output)
{
    static ProfileApplyChatReadinessTests()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
    }

    private static readonly string[] Exposed =
    [
        "dbo.OrderLine { chat-connector: explore }",
        "dbo.SalesOrder { chat-connector: explore }",
        "dbo.Product { chat-connector: explore }",
        "dbo.Customer { chat-connector: explore }",
    ];

    private static readonly string[] ChatRules =
    [
        "dbo.conversations { chat-conversations: enabled; chat-title: title }",
        "dbo.messages { chat-messages: enabled; chat-role: role; chat-content: content; chat-conversation-fk: conversation_id; chat-created-at: created_at }",
    ];

    private sealed class CapturingRegistry(Dictionary<string, Func<JsonElement, CancellationToken, Task<object?>>> kinds) : IBridgeRegistry
    {
        public void Register(string kind, Func<JsonElement, CancellationToken, Task<object?>> handler) => kinds[kind] = handler;
    }

    [SkippableFact]
    public async Task Adding_chat_rules_to_an_applied_profile_makes_the_assistant_ready()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "a25 chat profile");
        foreach (var batch in Batches(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "hunt-larkspur.ms.sql"))))
            await db.ExecuteAsync(batch);

        var dir = Directory.CreateTempSubdirectory("a25-profile-").FullName;
        var state = new ConnectionState { VaultPath = Path.Combine(dir, "vault.json") };
        await using var ssh = new SshTunnelManager();
        await using var app = BifrostUiWebHost.Build(db.ConnectionString, 0, state, ssh, expose: false, chatApiKey: "sk-ant-a25-inproc");
        (await HostStartup.TryStartAsync(app, 0, CancellationToken.None)).Should().BeNull();
        try
        {
            await state.ActivateAsync(app.Services, new ActiveConnection(db.ConnectionString, BifrostDbProvider.SqlServer), profileSchema: null, CancellationToken.None);
            var kinds = new Dictionary<string, Func<JsonElement, CancellationToken, Task<object?>>>();
            new MetadataBridgeHandlers(state, app.Services).Register(new CapturingRegistry(kinds));
            async Task<JsonElement> Call(string kind, object payload)
            {
                var result = await kinds[kind](JsonSerializer.SerializeToElement(payload), CancellationToken.None);
                return JsonSerializer.SerializeToElement(result, BridgeDispatcher.JsonOptions);
            }
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            async Task<JsonElement> Health()
                => JsonDocument.Parse(await client.GetStringAsync("/api/health?profile=hunt2")).RootElement.Clone();

            // New profile, four tables exposed to the assistant: Save, Apply, open the Assistant.
            await Call("metadata-profile-save", new { profile = new { name = "hunt2", metadata = Exposed } });
            await Call("metadata-apply", new { profileName = "hunt2" });
            var before = await Health();
            output.WriteLine(before.ToString());
            before.GetProperty("chat").GetString().Should().Be("no-tables", "the control: no chat rules yet");

            // The chat rules appended in Rules: Validate, Save, Apply, Check again.
            var rules = Exposed.Concat(ChatRules).ToArray();
            (await Call("metadata-validate", new { profile = new { name = "hunt2", metadata = rules } }))
                .GetProperty("ok").GetBoolean().Should().BeTrue();
            await Call("metadata-profile-save", new { profile = new { name = "hunt2", metadata = rules } });
            await Call("metadata-apply", new { profileName = "hunt2" });
            var after = await Health();
            output.WriteLine(after.ToString());
            after.GetProperty("chatProblems").EnumerateArray().Select(p => p.GetString()).Should().BeEmpty();
            after.GetProperty("chat").GetString().Should().Be("ready");

            // The Assistant's Check again reads the schema again first; still ready.
            await Call("schema-reload", new { });
            (await Health()).GetProperty("chat").GetString().Should().Be("ready");
        }
        finally
        {
            await app.StopAsync();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private static IEnumerable<string> Batches(string script)
        => Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline)
            .Where(batch => !string.IsNullOrWhiteSpace(batch));
}
