using System.Net;
using BifrostQL.Server.SchemaReload;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Server.Test.SchemaReload;

/// <summary>
/// A credential the deployment cannot project (an unmapped OIDC issuer, a principal with no
/// subject) is refused 403 with the one wire-safe text on every HTTP mount (invariant 9). The
/// reload trigger answered 401, which tells the client to sign in again with the same credential.
/// </summary>
public sealed class SchemaReloadIdentityTests
{
    [Fact]
    public async Task An_unprojectable_identity_is_refused_403_like_every_other_mount()
    {
        await using var host = await SchemaReloadHost.StartAsync(
            "CREATE TABLE items (id INTEGER PRIMARY KEY);",
            new[] { ":root { policy-admin-role: admin }" },
            services: s => s.AddSingleton<IBifrostAuthContextFactory, UnmappedIssuerFactory>());

        var (status, body) = await host.ReloadAsync("ops", new[] { "admin" });

        status.Should().Be(HttpStatusCode.Forbidden);
        body.RootElement.GetProperty("error").GetString().Should().Be(BifrostIdentityRejectedException.WireMessage);
        ((BifrostSchemaReloader)host.Services.GetRequiredService<IBifrostSchemaReloader>())
            .ReloadsStarted.Should().Be(0);
    }

    [Fact]
    public async Task An_anonymous_caller_is_still_refused_401()
    {
        // Control: only the projection fault moves to 403.
        await using var host = await SchemaReloadHost.StartAsync(
            "CREATE TABLE items (id INTEGER PRIMARY KEY);",
            new[] { ":root { policy-admin-role: admin }" },
            services: s => s.AddSingleton<IBifrostAuthContextFactory, UnmappedIssuerFactory>());

        var (status, _) = await host.ReloadAsync(user: null);

        status.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>Throws for every principal, as the shared factory does for an unmapped OIDC issuer.</summary>
    private sealed class UnmappedIssuerFactory : IBifrostAuthContextFactory
    {
        public IDictionary<string, object?> CreateUserContext(HttpContext context)
            => throw new InvalidOperationException("Simulated unmapped OIDC issuer.");
    }
}
