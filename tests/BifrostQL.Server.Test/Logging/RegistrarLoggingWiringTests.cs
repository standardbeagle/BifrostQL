using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Server.Logging;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using NSubstitute;
using Xunit;

namespace BifrostQL.Server.Test.Logging;

/// <summary>
/// Logging wiring done by the production registrar (<c>AddBifrostQL</c>): the
/// <see cref="BifrostLoggingConfiguration"/> it builds from <c>BifrostQL:Logging</c>, and the
/// observer collections whose per-observer failures must reach the host's log.
/// </summary>
public sealed class RegistrarLoggingWiringTests
{
    private sealed class ObserverFailure : Exception
    {
        public ObserverFailure() : base("observer failure marker") { }
    }

    private sealed class ThrowingMutationObserver : IMutationObserver
    {
        public ValueTask OnMutationAsync(MutationObserverContext context) => throw new ObserverFailure();
    }

    private static ServiceCollection ProductionServices(
        IDictionary<string, string?> settings, Action<IServiceCollection>? beforeAddBifrostQL = null,
        FakeLogCollector? log = null)
    {
        var all = new Dictionary<string, string?>(settings)
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
        };
        var config = new ConfigurationBuilder().AddInMemoryCollection(all).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        if (log is not null)
            services.AddSingleton<ILoggerFactory>(new LoggerFactory(new[] { new FakeLoggerProvider(log) }));
        beforeAddBifrostQL?.Invoke(services);
        services.AddBifrostQL(o => o
            .BindConfiguration(config.GetSection("Bifrost"))
            .BindConnectionString("Data Source=registrar-logging-wiring;Mode=Memory;Cache=Shared")
            .BindProvider("sqlite"));
        return services;
    }

    [Fact]
    public void HostRegisteredLoggingConfiguration_KeepsSettingsTheSectionDoesNotName()
    {
        // The host registers its own settings before AddBifrostQL; the section names only LogSql.
        using var provider = ProductionServices(
            new Dictionary<string, string?> { ["Bifrost:Logging:LogSql"] = "false" },
            services => services.AddSingleton(new BifrostLoggingConfiguration
            {
                EnableQueryLogging = false,
                SlowQueryThresholdMs = 50,
                LogSql = true,
            })).BuildServiceProvider();

        var resolved = provider.GetRequiredService<BifrostLoggingConfiguration>();

        resolved.SlowQueryThresholdMs.Should().Be(50, "the section does not name SlowQueryThresholdMs");
        resolved.EnableQueryLogging.Should().BeFalse("the section does not name EnableQueryLogging");
        resolved.LogSql.Should().BeFalse("a key present in BifrostQL:Logging overrides the host's value");
    }

    [Fact]
    public void NoHostRegistration_SectionAndDefaultsApply()
    {
        using var provider = ProductionServices(
            new Dictionary<string, string?> { ["Bifrost:Logging:SlowQueryThresholdMs"] = "250" })
            .BuildServiceProvider();

        var resolved = provider.GetRequiredService<BifrostLoggingConfiguration>();

        resolved.SlowQueryThresholdMs.Should().Be(250);
        resolved.EnableQueryLogging.Should().BeTrue();
        resolved.LogSql.Should().BeFalse();
    }

    [Fact]
    public void AddBifrostLogging_AfterAddBifrostQL_StillAppliesItsCallback()
    {
        var services = ProductionServices(
            new Dictionary<string, string?> { ["Bifrost:Logging:LogSql"] = "true" });
        services.AddBifrostLogging(o => o.SlowQueryThresholdMs = 7);
        using var provider = services.BuildServiceProvider();

        var resolved = provider.GetRequiredService<BifrostLoggingConfiguration>();

        resolved.SlowQueryThresholdMs.Should().Be(7);
        resolved.LogSql.Should().BeTrue("the later call starts from the section-built settings");
    }

    [Fact]
    public async Task MutationObserverFailure_IsLoggedThroughTheHostLogger()
    {
        var log = new FakeLogCollector();
        var services = ProductionServices(new Dictionary<string, string?>(), log: log);
        services.AddSingleton<IMutationObserver>(new ThrowingMutationObserver());
        await using var provider = services.BuildServiceProvider();

        var table = Substitute.For<IDbTable>();
        table.DbName.Returns("widgets");
        await provider.GetRequiredService<MutationObservers>().NotifyAsync(new MutationObserverContext
        {
            Table = table,
            MutationType = MutationType.Insert,
            Data = new Dictionary<string, object?>(),
            Result = 1,
            AffectedRows = 1,
            UserContext = new Dictionary<string, object?>(),
            MutationState = MutationObserverContext.NewMutationState(),
        });

        log.GetSnapshot().Should().Contain(e => e.Level == LogLevel.Error && e.Exception is ObserverFailure,
            "a mutation observer that throws is swallowed, so the log is the only place it shows");
    }

    [Fact]
    public async Task StateTransitionObserverFailure_IsLoggedThroughTheHostLogger()
    {
        var log = new FakeLogCollector();
        var services = ProductionServices(new Dictionary<string, string?>(), log: log);
        // The audit observer writes through the workflow executor; make that write fail.
        var executor = Substitute.For<IBifrostWorkflowExecutor>();
        executor.InsertAsync(Arg.Any<string>(), Arg.Any<object>(), Arg.Any<IDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new ObserverFailure());
        services.AddSingleton(executor);
        await using var provider = services.BuildServiceProvider();

        var model = Substitute.For<IDbModel>();
        var table = Substitute.For<IDbTable>();
        table.TableSchema.Returns("main");
        table.DbName.Returns("orders");
        // A table without the key answers null; the substitute would answer "".
        table.GetMetadataValue(Arg.Any<string>()).Returns((string?)null);
        await provider.GetRequiredService<StateTransitionObservers>().NotifyAsync(
            new StateTransitionInfo(model, table, new Dictionary<string, object?> { ["id"] = 1 },
                "draft", "sent", Actor: null, EventName: null),
            new Dictionary<string, object?>());

        log.GetSnapshot().Should().Contain(e => e.Level == LogLevel.Error && e.Exception is ObserverFailure,
            "a state-transition observer that throws is swallowed, so the log is the only place it shows");
    }
}
