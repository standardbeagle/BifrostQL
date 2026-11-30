using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// <see cref="BifrostSetupOptions.BindStandardConfig"/> names the missing <c>BifrostQL</c>
/// section in its own refusal. <c>GetSection</c> never returns null, so a null check let a
/// config without the section through to the bind, which failed with an unrelated message.
/// </summary>
public sealed class BindStandardConfigGuardTests
{
    private static IConfiguration Config(Dictionary<string, string?> settings)
        => new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

    [Fact]
    public void MissingBifrostQLSection_IsRefusedByItsOwnGuard()
    {
        var config = Config(new()
        {
            ["ConnectionStrings:bifrost"] = "Data Source=guard.db",
            ["JwtSettings:Authority"] = "https://issuer.example",
        });

        var act = () => new BifrostSetupOptions().BindStandardConfig(config);

        act.Should().Throw<ArgumentOutOfRangeException>()
            .WithMessage("Config is missing BifrostQL entry*");
    }

    [Fact]
    public void PresentBifrostQLSection_Binds()
    {
        var config = Config(new()
        {
            ["ConnectionStrings:bifrost"] = "Data Source=guard.db",
            ["BifrostQL:DisableAuth"] = "true",
        });

        var act = () => new BifrostSetupOptions().BindStandardConfig(config);

        act.Should().NotThrow();
    }
}
