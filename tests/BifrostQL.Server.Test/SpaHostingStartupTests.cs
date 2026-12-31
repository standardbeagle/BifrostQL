using BifrostQL.Server;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace BifrostQL.Server.Test
{
    /// <summary>What <c>UseBifrostSpa</c> says, at startup, about a host that cannot serve its app.</summary>
    public sealed class SpaHostingStartupTests : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("bifrost-spa-").FullName;
        private readonly FakeLogCollector _logs = new();

        public void Dispose() => Directory.Delete(_root, recursive: true);

        private WebApplicationBuilder Builder(string? webRoot = null)
        {
            // Production: Development loads the test project's static web assets as a web root.
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ContentRootPath = _root,
                WebRootPath = webRoot,
                EnvironmentName = Environments.Production,
            });
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(new FakeLoggerProvider(_logs));
            return builder;
        }

        private IConfiguration Config(string? playground)
            => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BifrostQL:DisableAuth"] = "true",
                ["BifrostQL:Playground"] = playground,
            }).Build();

        private IEnumerable<string> Warnings()
            => _logs.GetSnapshot().Where(r => r.Level == LogLevel.Warning).Select(r => r.Message);

        [Theory]
        [InlineData(null, "wwwroot")]
        [InlineData("client-dist", "client-dist")]
        public async Task MissingWebRoot_FailsAtStartup_NamingTheFolder(string? webRoot, string folder)
        {
            await using var app = Builder(webRoot).Build();

            var act = () => app.UseBifrostSpa();

            act.Should().Throw<InvalidOperationException>()
                .WithMessage($"*{Path.Combine(_root, folder)}*AssetDirectory*");
        }

        [Fact]
        public async Task EmptyWebRoot_Starts()
        {
            Directory.CreateDirectory(Path.Combine(_root, "wwwroot"));
            await using var app = Builder().Build();

            var act = () => app.UseBifrostSpa();

            act.Should().NotThrow();
        }

        [Theory]
        [InlineData(null)]
        [InlineData("/")]
        public async Task PlaygroundOnRoot_WarnsOnce_NamingTheSetting(string? playground)
        {
            var builder = Builder();
            var config = Config(playground);
            builder.Services.AddBifrostQL(o => o
                .BindConfiguration(config.GetSection("BifrostQL"))
                .BindConnectionString($"Data Source={Path.Combine(_root, "app.db")}")
                .BindProvider("sqlite"));
            await using var app = builder.Build();
            app.UseBifrostQL();

            app.UseBifrostSpa(spa => spa.AssetDirectory = _root);

            Warnings().Should().ContainSingle(m => m.Contains("playground"))
                .Which.Should().Contain("BifrostQL:Playground").And.Contain("\"/playground\"");
        }

        [Fact]
        public async Task PlaygroundElsewhere_DoesNotWarn()
        {
            var builder = Builder();
            var config = Config("/playground");
            builder.Services.AddBifrostQL(o => o
                .BindConfiguration(config.GetSection("BifrostQL"))
                .BindConnectionString($"Data Source={Path.Combine(_root, "app.db")}")
                .BindProvider("sqlite"));
            await using var app = builder.Build();
            app.UseBifrostQL();

            app.UseBifrostSpa(spa => spa.AssetDirectory = _root);

            Warnings().Should().NotContain(m => m.Contains("playground"));
        }

        [Fact]
        public async Task EndpointWithPlaygroundOnRoot_Warns()
        {
            var builder = Builder();
            builder.Services.AddBifrostEndpoints(o => o.AddEndpoint(e =>
            {
                e.Path = "/graphql/app";
                e.ConnectionString = $"Data Source={Path.Combine(_root, "app.db")}";
                e.Provider = "sqlite";
                e.DisableAuth = true;
            }));
            await using var app = builder.Build();
            app.UseBifrostEndpoints();

            app.UseBifrostSpa(spa => spa.AssetDirectory = _root);

            Warnings().Should().ContainSingle(m => m.Contains("playground"))
                .Which.Should().Contain("PlaygroundPath");
        }
    }
}
