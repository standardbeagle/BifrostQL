using System.Security.Claims;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Schema;
using FluentAssertions;
using GraphQL;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// The factory-side rules of <c>user-context-function</c> that need no database: which email the
/// function is handed, and when the synchronous projection must refuse because it cannot rule the
/// function out without blocking. The call itself runs in
/// <c>UserContextFunctionIntegrationTests</c> (PostgreSQL, SQL Server).
/// </summary>
public sealed class UserContextFunctionStepTests
{
    private static AppIdentity Identity(string? email) => new("google|42", "oidc:google", email: email);

    private static ClaimsPrincipal Principal(params string[] verified)
        => new(new ClaimsIdentity(verified.Select(v => new Claim("email_verified", v)), "test"));

    [Fact]
    public void VerifiedEmail_NoVerificationClaim_PassesTheEmail()
        => UserContextFunctionStep.VerifiedEmail(Identity("ann@example.com"), Principal()).Should().Be("ann@example.com");

    [Theory]
    [InlineData("true")]
    [InlineData("True")]
    public void VerifiedEmail_VerifiedTrue_PassesTheEmail(string flag)
        => UserContextFunctionStep.VerifiedEmail(Identity("ann@example.com"), Principal(flag)).Should().Be("ann@example.com");

    [Theory]
    [InlineData("false")]
    [InlineData("0")]
    [InlineData("")]
    [InlineData("yes")]
    public void VerifiedEmail_AnythingButTrue_PassesNull(string flag)
        => UserContextFunctionStep.VerifiedEmail(Identity("ann@example.com"), Principal(flag)).Should().BeNull();

    [Fact]
    public void VerifiedEmail_OneFalseAmongTrue_PassesNull()
        => UserContextFunctionStep.VerifiedEmail(Identity("ann@example.com"), Principal("true", "false")).Should().BeNull();

    [Fact]
    public void VerifiedEmail_NoEmail_PassesNull()
        => UserContextFunctionStep.VerifiedEmail(Identity(null), Principal("true")).Should().BeNull();

    // ---- the synchronous projection ---------------------------------------------------------

    private static HttpContext Authenticated(IServiceProvider services) => new DefaultHttpContext
    {
        RequestServices = services,
        User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "u1") }, "test")),
    };

    private static async Task<IServiceProvider> ServicesAsync(string? function, bool load)
    {
        var model = Substitute.For<IDbModel>();
        model.GetMetadataValue(MetadataKeys.Security.UserContextFunction).Returns(function);
        var cache = new PathCache<Inputs>();
        cache.AddLoader("/graphql", () => Task.FromResult(new Inputs(new Dictionary<string, object?> { ["model"] = model })));
        if (load)
            await cache.GetValueAsync("/graphql");
        return new ServiceCollection().AddSingleton(cache).BuildServiceProvider();
    }

    [Fact]
    public async Task SyncProjection_LoadedModelWithoutTheKey_Projects()
    {
        var services = await ServicesAsync(function: null, load: true);
        BifrostAuthContextFactory.Instance.CreateUserContext(Authenticated(services))["user_id"].Should().Be("u1");
    }

    [Fact]
    public async Task SyncProjection_LoadedModelNamingAFunction_Refuses()
    {
        var services = await ServicesAsync(function: "public.sign_in_context", load: true);
        var act = () => BifrostAuthContextFactory.Instance.CreateUserContext(Authenticated(services));
        act.Should().Throw<InvalidOperationException>().WithMessage("*user-context-function*");
    }

    [Fact]
    public async Task SyncProjection_UnloadedModel_Refuses_BecauseItCannotRuleTheFunctionOut()
    {
        var services = await ServicesAsync(function: null, load: false);
        var act = () => BifrostAuthContextFactory.Instance.CreateUserContext(Authenticated(services));
        act.Should().Throw<InvalidOperationException>().WithMessage("*user-context-function*");
    }

    [Fact]
    public async Task AsyncProjection_ModelWithoutTheKey_LeavesTheContextAlone()
    {
        var services = await ServicesAsync(function: null, load: false);
        var context = Authenticated(services);
        var projected = await BifrostAuthContextFactory.Instance.CreateUserContextAsync(context, services, CancellationToken.None);
        projected["user_id"].Should().Be("u1");
    }
}

/// <summary>
/// Registration decides an endpoint's <c>user-context-function</c> from its configuration rules
/// when nothing else can supply root metadata, so a host that names none never loads a model
/// inside identity projection.
/// </summary>
public sealed class UserContextFunctionDeclarationsTests
{
    [Fact]
    public void RulesOnly_WithoutTheKey_IsDecidedNotDeclared()
        => UserContextFunctionDeclarations.Declares(
                new[] { ":root { policy-admin-role: ops }", "dbo.t { tenant-filter: account_id }" },
                Array.Empty<IMetadataSource>())
            .Should().BeFalse();

    [Fact]
    public void RulesOnly_WithTheKey_IsDecidedDeclared()
        => UserContextFunctionDeclarations.Declares(
                new[] { ":root { policy-admin-role: ops }", ":root { user-context-function: public.sign_in_context }" },
                Array.Empty<IMetadataSource>())
            .Should().BeTrue();

    [Fact]
    public void AMetadataSource_LeavesItUndecided()
        => UserContextFunctionDeclarations.Declares(Array.Empty<string>(), new[] { Substitute.For<IMetadataSource>() })
            .Should().BeNull("a file or database source may supply :root keys, so only the model can tell");

    [Fact]
    public async Task ADecidedEndpoint_IsNotLoadedByTheProjection()
    {
        var loads = 0;
        var cache = new PathCache<Inputs>();
        cache.AddLoader("/graphql", () =>
        {
            loads++;
            throw new InvalidOperationException("database down");
        });
        var declarations = new UserContextFunctionDeclarations();
        declarations.Add("/graphql", new[] { ":root { policy-admin-role: ops }" }, Array.Empty<IMetadataSource>());
        var services = new ServiceCollection().AddSingleton(cache).AddSingleton(declarations).BuildServiceProvider();
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "u1") }, "test")),
        };

        var projected = await BifrostAuthContextFactory.Instance.CreateUserContextAsync(context, services, CancellationToken.None);
        BifrostAuthContextFactory.Instance.CreateUserContext(context)["user_id"].Should().Be("u1",
            "the sync path is decided too, without a loaded model");

        projected["user_id"].Should().Be("u1");
        loads.Should().Be(0);
    }

    [Fact]
    public async Task AnUndecidedEndpoint_WhoseModelCannotLoad_RefusesTheCaller()
    {
        var cache = new PathCache<Inputs>();
        cache.AddLoader("/graphql", () => Task.FromException<Inputs>(new InvalidOperationException("database down")));
        var services = new ServiceCollection().AddSingleton(cache).BuildServiceProvider();
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "u1") }, "test")),
        };

        var act = async () => await BifrostAuthContextFactory.Instance.CreateUserContextAsync(context, services, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>("it might name a function, so it is never served claims-only");
    }
}
