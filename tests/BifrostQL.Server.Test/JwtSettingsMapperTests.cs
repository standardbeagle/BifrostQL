using System.Security.Claims;
using BifrostQL.Core.Model;
using BifrostQL.Server.Auth;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test
{
    /// <summary>
    /// <c>JwtSettings:Mapper: google | microsoft365</c> registers that OIDC claim mapper for
    /// <c>JwtSettings:Authority</c> through the production registrar (<c>AddBifrostQL</c>), so a
    /// host signs people in with Google or Microsoft 365 without calling
    /// <c>AddBifrostOidcClaimMappers</c>. Before, only C# filled the issuer-to-mapper table, so a
    /// config-only host had no mapper for its provider. An unknown mapper
    /// name, or a mapper with no authority, stops startup with a message naming the key.
    /// </summary>
    public sealed class JwtSettingsMapperTests : IAsyncLifetime
    {
        private const string GoogleIssuer = "https://accounts.google.com";
        private const string M365Issuer = "https://login.microsoftonline.com/contoso-tenant/v2.0";
        private readonly List<WebApplication> _apps = new();

        private WebApplication Build(Dictionary<string, string?> jwt, Action<IServiceCollection>? before = null,
            Action<IServiceCollection>? after = null, bool disableAuth = false)
        {
            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            var builder = WebApplication.CreateBuilder();
            builder.Environment.EnvironmentName = Environments.Production;
            var values = new Dictionary<string, string?>
            {
                ["Bifrost:DisableAuth"] = disableAuth ? "true" : "false",
                ["Bifrost:Path"] = "/graphql",
                ["JwtSettings:ClientId"] = "jwt-mapper-tests",
            };
            foreach (var (key, value) in jwt)
                values["JwtSettings:" + key] = value;
            var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

            before?.Invoke(builder.Services);
            builder.Services.AddBifrostQL(o => o
                .BindConfiguration(config.GetSection("Bifrost"))
                .AddOidc()
                .BindJwtSettings(config.GetSection("JwtSettings"))
                .BindConnectionString("Data Source=:memory:")
                .BindProvider("sqlite"));
            after?.Invoke(builder.Services);
            var app = builder.Build();
            _apps.Add(app);
            return app;
        }

        private static ClaimsPrincipal Principal(string issuer) => new(new ClaimsIdentity(new[]
        {
            new Claim("iss", issuer),
            new Claim("sub", "person-1"),
            new Claim("email", "person@example.com"),
            new Claim("name", "Person One"),
        }, "oauth2"));

        /// <summary>The user context every transport gate builds for this principal.</summary>
        private static IDictionary<string, object?> Project(WebApplication app, string issuer)
            => BifrostAuthContextFactory.Instance.CreateUserContext(
                new DefaultHttpContext { User = Principal(issuer), RequestServices = app.Services });

        [Theory]
        [InlineData("google", GoogleIssuer, typeof(GoogleClaimMapper))]
        [InlineData("Google", GoogleIssuer + "/", typeof(GoogleClaimMapper))]
        [InlineData("microsoft365", M365Issuer, typeof(Microsoft365ClaimMapper))]
        public void Mapper_RegistersThatMapper_ForTheAuthority(string mapper, string authority, Type expected)
        {
            var app = Build(new() { ["Authority"] = authority, ["Mapper"] = mapper });

            var registry = app.Services.GetRequiredService<OidcClaimMapperRegistry>();

            registry.ResolveFor(Principal(authority.TrimEnd('/'))).Should().BeOfType(expected);
            registry.ResolveFor(Principal("https://other.example")).Should().BeNull("only the authority's issuer is mapped");
            Project(app, authority.TrimEnd('/'))["user_id"].Should().Be("person-1",
                "the principal is projected through the mapper instead of refused");
        }

        [Fact]
        public void NoMapper_RegistersNoMapper_AndAnOidcPrincipalIsNotMapped()
        {
            // Control: the same host without JwtSettings:Mapper has no issuer table (unchanged).
            var app = Build(new() { ["Authority"] = GoogleIssuer });

            app.Services.GetService<OidcClaimMapperRegistry>().Should().BeNull();
        }

        [Fact]
        public void ConfigMapper_ComposesWithAddBifrostOidcClaimMappers_InEitherOrder()
        {
            foreach (var codeFirst in new[] { true, false })
            {
                Action<IServiceCollection> code = s => s.AddBifrostOidcClaimMappers(m => m.AddMicrosoft365(M365Issuer));
                var app = Build(new() { ["Authority"] = GoogleIssuer, ["Mapper"] = "google" },
                    before: codeFirst ? code : null, after: codeFirst ? null : code);

                var registry = app.Services.GetRequiredService<OidcClaimMapperRegistry>();
                registry.ResolveFor(Principal(GoogleIssuer)).Should().BeOfType<GoogleClaimMapper>($"codeFirst={codeFirst}");
                registry.ResolveFor(Principal(M365Issuer)).Should().BeOfType<Microsoft365ClaimMapper>($"codeFirst={codeFirst}");
            }
        }

        [Fact]
        public void SameIssuer_InConfigAndCode_StopsStartup()
        {
            var act = () => Build(new() { ["Authority"] = GoogleIssuer, ["Mapper"] = "google" },
                after: s => s.AddBifrostOidcClaimMappers(m => m.AddGoogle(GoogleIssuer)));

            act.Should().Throw<ArgumentException>().WithMessage($"*already registered for issuer '{GoogleIssuer}'*");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void UnknownMapper_StopsStartup_NamingTheKeyAndTheAcceptedValues(bool disableAuth)
        {
            var act = () => Build(new() { ["Authority"] = GoogleIssuer, ["Mapper"] = "gogle" }, disableAuth: disableAuth);

            act.Should().Throw<InvalidOperationException>()
                .WithMessage("JwtSettings:Mapper: 'gogle' is not a known OIDC claim mapper. Use one of: google, microsoft365.");
        }

        [Fact]
        public void Mapper_WithoutAuthority_StopsStartup()
        {
            var act = () => Build(new() { ["Mapper"] = "google" });

            act.Should().Throw<InvalidOperationException>().WithMessage("*JwtSettings:Mapper*JwtSettings:Authority*");
        }

        public ValueTask InitializeAsync() => ValueTask.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            foreach (var app in _apps)
                await app.DisposeAsync();
        }
    }
}
