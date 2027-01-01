using System.Security.Claims;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Server.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace BifrostQL.Server.Test
{
    /// <summary>
    /// The claims that decide whose rows an identity is served (tenant, household, subject, issuer,
    /// provider) hold one value: two different values refuse the identity on the local path and on
    /// the outside-provider path, and the same value twice is one value.
    /// </summary>
    public sealed class SingleValueClaimTests
    {
        private const string GoogleIssuer = "https://accounts.google.com";
        private const string EntraIssuer = "https://login.microsoftonline.com/contoso/v2.0";
        private const string EntraTenantAlias = "http://schemas.microsoft.com/identity/claims/tenantid";
        private const string First = "value-one";
        private const string Second = "value-two";

        // ---- local path ----

        [Theory]
        [InlineData(LocalAuthClaims.Tenant, LocalAuthClaims.Tenant)]
        [InlineData(LocalAuthClaims.Household, LocalAuthClaims.Household)]
        [InlineData(LocalAuthClaims.Provider, LocalAuthClaims.Provider)]
        [InlineData(ClaimTypes.NameIdentifier, ClaimTypes.NameIdentifier)]
        [InlineData("sub", "sub")]
        [InlineData("sub", ClaimTypes.NameIdentifier)]
        public void Local_TwoDifferentValues_AreRefused(string firstType, string secondType)
        {
            var principal = LocalPrincipal(firstType, (firstType, First), (secondType, Second));

            var act = () => Project(principal);

            // The subject is one claim under two names, reported as "sub".
            AssertNamesClaimOnly(act.Should().Throw<InvalidOperationException>().Which,
                firstType == ClaimTypes.NameIdentifier ? "sub" : firstType);
        }

        [Fact]
        public void Local_SameValueTwice_StillSignsIn()
        {
            var context = Project(Principal(
                (ClaimTypes.NameIdentifier, "user-1"), ("sub", "user-1"),
                (LocalAuthClaims.Provider, "local"), (LocalAuthClaims.Provider, "local"),
                (LocalAuthClaims.Tenant, First), (LocalAuthClaims.Tenant, First),
                (LocalAuthClaims.Household, Second), (LocalAuthClaims.Household, Second)));

            context["id"].Should().Be("user-1");
            context[MetadataKeys.Auth.DefaultTenantContextKey].Should().Be(First);
            context[MetadataKeys.Auth.HouseholdClaimKey].Should().Be(Second);
        }

        [Fact]
        public void Local_BlankCopy_IsIgnored()
        {
            var context = Project(Principal(
                (ClaimTypes.NameIdentifier, "user-1"), (LocalAuthClaims.Tenant, " "), (LocalAuthClaims.Tenant, First)));

            context[MetadataKeys.Auth.DefaultTenantContextKey].Should().Be(First);
        }

        [Fact]
        public void Local_BlankSubject_IsRefused_NeverReplacedByTheName()
        {
            var act = () => Project(Principal((ClaimTypes.NameIdentifier, ""), (ClaimTypes.Name, "alice")));

            act.Should().Throw<InvalidOperationException>();
        }

        // ---- outside-provider path ----

        [Theory]
        [InlineData("tid", "tid")]
        [InlineData("tid", EntraTenantAlias)]
        [InlineData(EntraTenantAlias, EntraTenantAlias)]
        [InlineData("sub", "sub")]
        [InlineData("sub", ClaimTypes.NameIdentifier)]
        public void Oidc_TwoDifferentValues_AreRefused(string firstType, string secondType)
        {
            var isSubject = firstType == "sub";
            var claims = new List<(string, string)> { ("iss", EntraIssuer), (firstType, First), (secondType, Second) };
            if (!isSubject)
                claims.Add(("sub", "user-1"));

            var act = () => Project(Principal(claims.ToArray()));

            AssertNamesClaimOnly(act.Should().Throw<InvalidOperationException>().Which, isSubject ? "sub" : "tid");
        }

        [Fact]
        public void Oidc_TwoDifferentIssuers_AreRefused()
        {
            var act = () => Project(Principal(("iss", EntraIssuer), ("iss", GoogleIssuer), ("sub", "user-1")));

            var refusal = act.Should().Throw<InvalidOperationException>().Which;
            refusal.Message.Should().Contain("'iss'").And.NotContain(EntraIssuer).And.NotContain(GoogleIssuer);
        }

        [Fact]
        public void Oidc_SameValueTwice_StillSignsIn()
        {
            var context = Project(Principal(
                ("iss", EntraIssuer), ("iss", EntraIssuer),
                ("sub", "user-1"), (ClaimTypes.NameIdentifier, "user-1"),
                ("tid", First), (EntraTenantAlias, First), ("tid", First)));

            context["id"].Should().Be("user-1");
            context[MetadataKeys.Auth.DefaultTenantContextKey].Should().Be(First);
        }

        // ---- the login gate ----

        [Theory]
        [InlineData("tid", First, Second)]
        [InlineData("iss", EntraIssuer, GoogleIssuer)]
        [InlineData(LocalAuthClaims.Provider, "oidc:microsoft365", Second)]
        public async Task LoginGate_TwoDifferentValues_Is403_AndLogsTheClaimWithoutItsValues(
            string type, string first, string second)
        {
            var claims = new List<(string, string)> { (type, first), (type, second), ("sub", "user-1") };
            if (type != "iss")
                claims.Add(("iss", EntraIssuer));
            using var logs = new FakeLoggerProvider();
            await using var services = Services(logs);
            var proceeded = false;
            var app = new ApplicationBuilder(services);
            app.UseUiAuth();
            app.Run(_ => { proceeded = true; return Task.CompletedTask; });
            var context = new DefaultHttpContext { RequestServices = services, User = Principal(claims.ToArray()) };

            var act = () => app.Build()(context);

            await act.Should().NotThrowAsync("an identity that is refused is an answer, not a host fault");
            context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            proceeded.Should().BeFalse();
            var logged = logs.Collector.GetSnapshot().Should().ContainSingle(r => r.Level == LogLevel.Warning).Subject;
            logged.Exception!.Message.Should().Contain($"'{type}'").And.NotContain(first).And.NotContain(second);
        }

        // ---- claims carried on the re-issued session cookie ----

        [Theory]
        [InlineData("sub")]
        [InlineData(ClaimTypes.NameIdentifier)]
        public void CarriedSubject_BesideACustomMappersId_StillSignsIn_AndReachesTheFunction(string rawType)
        {
            // A host's own mapper may give the identity an id that is not the raw subject.
            var session = Session(new AppIdentity(id: "google:42", provider: "custom"), "claim:sub", (rawType, "42"));

            Project(session)["id"].Should().Be("google:42");
            UserContextArgumentReader.Claim(session, "sub").Should().Be("42");
        }

        [Fact]
        public void CarriedTenant_NeverBecomesTheSessionsTenant()
        {
            var session = Session(new AppIdentity(id: "42", provider: "custom"),
                $"claim:{LocalAuthClaims.Tenant}", (LocalAuthClaims.Tenant, First));

            Project(session).Should().NotContainKey(MetadataKeys.Auth.DefaultTenantContextKey);
            UserContextArgumentReader.Claim(session, LocalAuthClaims.Tenant).Should().Be(First);
        }

        [Fact]
        public void CarriedSubject_EqualToTheMappedId_KeepsItsName()
        {
            var session = Session(new AppIdentity(id: "42", provider: "oidc:google"), "claim:sub", ("sub", "42"));

            session.HasClaim("sub", "42").Should().BeTrue();
            Project(session)["id"].Should().Be("42");
        }

        [Fact]
        public void CarriedName_OnAProvidersOwnPrincipal_IsNotRead()
            => UserContextArgumentReader.Claim(
                    Principal(("iss", GoogleIssuer), ("sub", First), ("bifrost:carried:sub", Second)), "sub")
                .Should().Be(First);

        // ---- endpoints that act on the caller without projecting it ----

        [Theory]
        [InlineData(ClaimTypes.NameIdentifier)]
        [InlineData(LocalAuthClaims.Provider)]
        public async Task MfaEndpoints_TwoDifferentValues_Are403(string type)
        {
            var context = new DefaultHttpContext
            {
                RequestServices = Services(),
                User = LocalPrincipal(type, (type, LocalUserStore.ProviderName), (type, Second)),
            };

            (await LocalMfaEndpoint.SignedInAsync(context)).Should().BeNull();
            context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        }

        [Fact]
        public async Task AdminEndpoints_TwoDifferentSubjects_Are403()
        {
            await using var services = new ServiceCollection()
                .AddSingleton(new LocalAuthOptions { AdminRole = "admin" }).BuildServiceProvider();
            var context = new DefaultHttpContext
            {
                RequestServices = services,
                User = Principal((ClaimTypes.NameIdentifier, First), (ClaimTypes.NameIdentifier, Second), (ClaimTypes.Role, "admin")),
            };
            context.Request.Method = HttpMethods.Post;
            context.Request.ContentType = "application/json";
            context.Request.Body = new MemoryStream("{\"userId\":\"target\"}"u8.ToArray());

            (await LocalAuthEndpoint.ReadAdminTargetAsync(context)).Should().BeNull();
            context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        }

        // ---- helpers ----

        /// <summary>The session principal the login gate re-issues for <paramref name="identity"/>.</summary>
        private static ClaimsPrincipal Session(AppIdentity identity, string arguments, params (string, string)[] raw)
        {
            var session = LocalAuthEndpoint.BuildPrincipal(identity);
            UserContextArgumentReader.CarryClaims(Principal(raw), (ClaimsIdentity)session.Identity!,
                UserContextArgumentReader.ClaimTypes(UserContextFunctionConfig.ParseArguments(arguments)));
            return session;
        }

        private static void AssertNamesClaimOnly(Exception refusal, string claimType)
            => refusal.Message.Should().Contain($"'{claimType}'").And.NotContain(First).And.NotContain(Second);

        private static IDictionary<string, object?> Project(ClaimsPrincipal principal)
            => new BifrostContext(new DefaultHttpContext { RequestServices = Services(), User = principal });

        private static ServiceProvider Services(FakeLoggerProvider? logs = null)
        {
            var services = new ServiceCollection();
            services.AddSingleton(new OidcClaimMapperRegistry(
                new OidcClaimMapperBuilder().AddGoogle(GoogleIssuer).AddMicrosoft365(EntraIssuer).Build()));
            if (logs is not null)
                services.AddLogging(b => b.AddProvider(logs));
            return services.BuildServiceProvider();
        }

        /// <summary>A signed-in local principal: a subject of its own unless the subject is what is tested.</summary>
        private static ClaimsPrincipal LocalPrincipal(string testedType, params (string, string)[] claims)
            => Principal(testedType is "sub" or ClaimTypes.NameIdentifier
                ? claims
                : claims.Append((ClaimTypes.NameIdentifier, "user-1")).ToArray());

        private static ClaimsPrincipal Principal(params (string Type, string Value)[] claims)
            => new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), authenticationType: "test"));
    }
}
