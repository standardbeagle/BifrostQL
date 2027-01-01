using System.Collections.Concurrent;
using System.Net;
using BifrostQL.Core.Crypto;
using BifrostQL.Server.Auth.ApiTokens;
using BifrostQL.Server.OData;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// A host built with <c>AddBifrostEndpoints</c> does not read the root sections <c>ApiTokens</c>,
/// <c>OData</c> and <c>Encryption</c>. It starts as before, and one warning names the ignored ones.
/// </summary>
public sealed class IgnoredRootSectionsTests
{
    private const string RootKey = "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=";

    private static readonly (string Key, string Value)[] AllThree =
    {
        ("ApiTokens:Table", "api_tokens"), ("ApiTokens:Prefix", "acme_pat_"),
        ("OData:Enabled", "true"),
        ("Encryption:RootKey", RootKey), ("Encryption:KeyDirectory", "/nowhere/keys"),
    };

    [Fact]
    public async Task The_sections_have_no_effect_and_one_warning_names_them()
    {
        var logs = new WarningLog();
        using var host = await StartAsync(logs, AllThree);

        host.Services.GetService<ApiTokenSettings>().Should().BeNull();
        host.Services.GetService<ODataOptions>().Should().BeNull();
        host.Services.GetService<EnvelopeKeyManager>().Should().BeNull();
        using var client = host.GetTestClient();
        (await client.PostAsync("/auth/api-tokens", new StringContent("{}"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync("/odata/$metadata")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var line = logs.Ignored.Should().ContainSingle().Which;
        line.Should().Contain("sections: ApiTokens, OData, Encryption. ");
        line.Should().NotContain(RootKey).And.NotContain("acme_pat_").And.NotContain("/nowhere");
    }

    [Fact]
    public async Task Only_the_section_that_is_there_is_named()
    {
        var logs = new WarningLog();
        using var host = await StartAsync(logs, ("ApiTokens:Table", "api_tokens"));

        logs.Ignored.Should().ContainSingle().Which.Should().Contain("sections: ApiTokens. ");
    }

    [Fact]
    public async Task A_host_without_the_sections_or_with_odata_off_warns_of_nothing()
    {
        var logs = new WarningLog();
        using var host = await StartAsync(logs, ("OData:Enabled", "false"));

        logs.Ignored.Should().BeEmpty();
    }

    [Fact]
    public async Task What_the_host_set_up_in_code_is_not_called_ignored()
    {
        var logs = new WarningLog();
        using var host = await StartAsync(logs, AllThree[2..], services =>
        {
            services.AddSingleton<IRootKeyProvider>(ConfigRootKeyProvider.FromBase64(RootKey));
            services.AddSingleton<IDataEncryptionKeyStore>(NSubstitute.Substitute.For<IDataEncryptionKeyStore>());
        }, o => o.AddODataEndpoint());

        logs.Ignored.Should().BeEmpty();
    }

    private static Task<IHost> StartAsync(WarningLog logs, params (string Key, string Value)[] settings)
        => StartAsync(logs, settings, null, null);

    private static async Task<IHost> StartAsync(WarningLog logs, (string Key, string Value)[] settings,
        Action<IServiceCollection>? services, Action<BifrostMultiDbOptions>? options)
        => await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureLogging(l => l.ClearProviders().AddProvider(logs));
            web.ConfigureAppConfiguration(c => c.AddInMemoryCollection(
                settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))));
            web.ConfigureServices(s =>
            {
                services?.Invoke(s);
                s.AddBifrostEndpoints(o =>
                {
                    options?.Invoke(o);
                    o.AddEndpoint(e =>
                    {
                        e.ConnectionString = "Data Source=:memory:";
                        e.Provider = "sqlite";
                        e.Path = "/graphql/shop";
                        e.PlaygroundPath = "/graphiql/shop";
                        e.DisableAuth = true;
                    });
                });
            });
            web.Configure(app => app.UseBifrostEndpoints());
        }).StartAsync();

    private sealed class WarningLog : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _warnings = new();

        public IEnumerable<string> Ignored => _warnings.Where(w => w.Contains("AddBifrostEndpoints"));

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                _warnings.Enqueue(formatter(state, exception));
        }
    }
}
