using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using BifrostQL.Core.AppMetadata;
using BifrostQL.Core.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace BifrostQL.Server.Test
{
    /// <summary>
    /// <c>/_app-metadata</c> is an INTROSPECTION surface — it enumerates entities, fields, grid
    /// columns and relationships — so it is gated like one: authentication by default, and the
    /// served overlay narrowed to what the caller may READ under the same policy evaluator the
    /// query path enforces (.claude/rules/protocol-adapter-security.md invariant 4).
    ///
    /// <para>These facts run over a real seeded SQLite model behind the full endpoint stack, so
    /// the filter is exercised through the actual <c>PolicyConfigCollector</c> /
    /// <c>PolicyEvaluator</c> path rather than a stub. The callers here are DELIBERATELY
    /// anonymous or role-less: an authenticated-admin-only suite cannot manifest this class of
    /// disclosure at all.</para>
    /// </summary>
    public sealed class AppMetadataVisibilityTests : IAsyncLifetime
    {
        private readonly string _connString =
            $"Data Source=appmeta_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        private SqliteConnection _keepAlive = null!;
        private IHost? _host;

        public async ValueTask InitializeAsync()
        {
            _keepAlive = new SqliteConnection(_connString);
            await _keepAlive.OpenAsync();
            await Exec("CREATE TABLE members (id INTEGER PRIMARY KEY, first_name TEXT, salary REAL)");
            await Exec("CREATE TABLE ledger (id INTEGER PRIMARY KEY, amount REAL)");
            await Exec("CREATE TABLE teams (team_id INTEGER PRIMARY KEY, name TEXT, budget REAL, \"cost-code\" TEXT)");
            await Exec("CREATE TABLE visits (visit_id INTEGER PRIMARY KEY, team_id INTEGER, member_id INTEGER, place TEXT)");
        }

        public async ValueTask DisposeAsync()
        {
            if (_host is not null)
            {
                await _host.StopAsync();
                _host.Dispose();
            }
            await _keepAlive.DisposeAsync();
        }

        // members is readable but hides `salary` from every non-admin caller; ledger denies
        // read outright to non-admins (read requires the admin grant).
        private static readonly string[] Metadata =
        {
            ":root { policy-admin-role: admin }",
            "main.members { policy-actions: read; policy-read-deny: salary }",
            "main.ledger { policy-actions: read[admin],update }",
            "main.teams { policy-actions: read; policy-read-deny: budget,cost-code }",
            "main.visits { policy-actions: read; policy-read-deny: team_id }",
        };

        /// <summary>
        /// Every place of the overlay that names a column of its own table, of a linked table or
        /// through a path, each once with a readable name and once with a closed one. The labels
        /// hold none of the closed names, so the whole response body can be searched for them.
        /// </summary>
        private static AppMetadataModel OverlayNamingColumnsEverywhere() => new()
        {
            Entities = new Dictionary<string, EntityMetadata>
            {
                ["main.teams"] = new EntityMetadata
                {
                    Label = "Teams",
                    Grid = new GridPresetMetadata
                    {
                        DefaultFilters = new[] { "name = red", "name = red and cost-code = 7" },
                        DefaultSort = new[] { "name desc", "name desc, budget desc" },
                        SavedViews = new Dictionary<string, SavedViewMetadata>
                        {
                            ["top"] = new SavedViewMetadata
                            {
                                Name = "Top teams",
                                Columns = new[] { "name", "budget" },
                                Filters = new[] { "name = red", "budget > 10" },
                                Sort = new[] { "name", "budget desc" },
                            },
                        },
                    },
                    Relationships = new Dictionary<string, RelationshipMetadata>
                    {
                        ["trips"] = new RelationshipMetadata
                        {
                            TargetEntity = "main.visits",
                            Kind = RelationshipKind.ChildCollection,
                            ForeignKeyField = "team_id",
                            DisplayColumns = new[] { "place", "team_id" },
                        },
                    },
                },
                ["main.members"] = new EntityMetadata
                {
                    Label = "Members",
                    Grid = new GridPresetMetadata
                    {
                        DefaultFilters = new[]
                        {
                            "first_name = teams.name", "first_name = teams.budget", "first_name = \"main\".\"ledger\".\"id\"",
                        },
                    },
                    Relationships = new Dictionary<string, RelationshipMetadata>
                    {
                        ["trips"] = new RelationshipMetadata
                        {
                            TargetEntity = "main.visits",
                            Kind = RelationshipKind.ChildCollection,
                            ForeignKeyField = "member_id",
                        },
                    },
                },
                ["main.visits"] = new EntityMetadata { Label = "Visits" },
                ["main.ledger"] = new EntityMetadata { Label = "Books" },
            },
        };

        private static AppMetadataModel Overlay() => new()
        {
            Entities = new Dictionary<string, EntityMetadata>
            {
                ["main.members"] = new EntityMetadata
                {
                    Label = "Members",
                    DisplayFields = new[] { "first_name", "salary" },
                    Fields = new Dictionary<string, FieldMetadata>
                    {
                        ["first_name"] = new FieldMetadata { Widget = "text" },
                        ["salary"] = new FieldMetadata { Widget = "currency" },
                    },
                    Grid = new GridPresetMetadata
                    {
                        DefaultColumns = new[] { "first_name", "salary" },
                        // A direction-suffixed sort on a VISIBLE column must survive; one on a
                        // read-denied column (salary) must be dropped like any other reference.
                        DefaultSort = new[] { "first_name desc", "salary asc" },
                        // Free-form filter expressions: one on a visible column survives; one
                        // led by, and one merely mentioning, the read-denied column are dropped.
                        DefaultFilters = new[] { "first_name = bob", "salary > 10", "first_name = salary" },
                    },
                    Relationships = new Dictionary<string, RelationshipMetadata>
                    {
                        ["entries"] = new RelationshipMetadata { TargetEntity = "main.ledger" },
                    },
                },
                ["main.ledger"] = new EntityMetadata { Label = "Ledger" },
                // An overlay entry for a table this deployment does not expose at all.
                ["main.ghost"] = new EntityMetadata { Label = "Ghost" },
            },
            // A workflow naming a table a plain caller cannot read.
            Workflows = new[]
            {
                new BifrostQL.Core.Workflows.WorkflowDefinition
                {
                    Name = "post-ledger",
                    Trigger = new BifrostQL.Core.Workflows.WorkflowTrigger { Type = "manual" },
                    Steps = new[]
                    {
                        new BifrostQL.Core.Workflows.WorkflowStep
                        {
                            Name = "post", Type = "mutation",
                            Payload = System.Text.Json.JsonDocument.Parse("""{ "table": "ledger", "values": {} }""").RootElement.Clone(),
                        },
                    },
                },
            },
        };

        [Fact]
        public async Task Workflow_definitions_are_never_served_on_the_overlay_endpoint()
        {
            // The loader now carries the overlay's workflows. A definition names tables and step
            // logic the caller may not read, and nothing projects it per caller, so the client
            // endpoint never serves it, not even to an admin.
            var client = await StartAsync();

            var plain = await GetOverlay(client, user: "plain-user");
            var admin = await GetOverlay(client, user: "root", role: "admin");

            plain.Entities.Should().ContainKey("main.members", "control: the overlay is served");
            plain.Workflows.Should().BeEmpty();
            admin.Workflows.Should().BeEmpty();
        }

        [Fact]
        public async Task An_anonymous_caller_is_rejected_when_the_overlay_requires_auth()
        {
            // This host's GraphQL endpoint sets DisableAuth, so the inherited default is open
            // (HttpMountAuthRequirementTests pins the inheritance and its fail-closed default).
            // RequireAuth = true keeps the overlay closed in front of an anonymous endpoint.
            var client = await StartAsync(requireAuth: true);

            using var response = await client.GetAsync("/_app-metadata");

            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
                "the overlay is introspection and RequireAuth = true must close it");
        }

        [Fact]
        public async Task The_overlay_inherits_the_anonymous_endpoint_it_filters_against()
        {
            var client = await StartAsync();

            using var response = await client.GetAsync("/_app-metadata");

            response.StatusCode.Should().Be(HttpStatusCode.OK,
                "with RequireAuth unset the overlay carries its GraphQL endpoint's DisableAuth posture");
        }

        [Fact]
        public async Task A_read_denied_entity_is_absent_from_the_served_overlay()
        {
            var client = await StartAsync();

            var overlay = await GetOverlay(client, user: "plain-user");

            overlay.Entities.Should().ContainKey("main.members");
            overlay.Entities.Should().NotContainKey("main.ledger",
                "the caller cannot read the table, so the overlay must not disclose it");
        }

        [Fact]
        public async Task A_read_denied_column_is_absent_from_every_reference()
        {
            var client = await StartAsync();

            var overlay = await GetOverlay(client, user: "plain-user");
            var members = overlay.Entities["main.members"];

            members.Fields.Should().ContainKey("first_name");
            members.Fields.Should().NotContainKey("salary");
            members.DisplayFields.Should().Equal("first_name");
            members.Grid!.DefaultColumns.Should().Equal("first_name");
        }

        [Fact]
        public async Task A_direction_suffixed_default_sort_on_a_visible_column_survives()
        {
            // Regression: the visibility filter tested the whole directive ("first_name desc")
            // as a column name, so HasColumn was always false and EVERY descending/asc-suffixed
            // default sort was stripped for every caller — a functional bug, not a policy one.
            // The sort on the read-denied column must still drop.
            var client = await StartAsync();

            var overlay = await GetOverlay(client, user: "plain-user");
            var grid = overlay.Entities["main.members"].Grid!;

            // A direction-suffixed sort on a visible column is preserved intact, while the
            // sort on the read-denied 'salary' column is dropped.
            grid.DefaultSort.Should().Equal(new[] { "first_name desc" });
        }

        [Fact]
        public async Task A_free_form_default_filter_on_a_visible_column_survives()
        {
            // Regression: the visibility filter tested the whole expression ("first_name = bob")
            // as a column name, so every free-form default filter was dropped for every caller.
            var client = await StartAsync();

            var overlay = await GetOverlay(client, user: "plain-user");

            overlay.Entities["main.members"].Grid!.DefaultFilters.Should().Equal(
                new[] { "first_name = bob" },
                "a filter naming the read-denied 'salary' anywhere must still drop");
        }

        [Fact]
        public async Task An_admin_caller_sees_every_default_filter()
        {
            // Control for the fact above: the two salary filters are dropped by policy, not by
            // a parser that rejects them.
            var client = await StartAsync();

            var overlay = await GetOverlay(client, user: "root", role: "admin");

            overlay.Entities["main.members"].Grid!.DefaultFilters.Should().Equal(
                "first_name = bob", "salary > 10", "first_name = salary");
        }

        [Fact]
        public async Task A_relationship_to_an_invisible_entity_is_omitted()
        {
            var client = await StartAsync();

            var overlay = await GetOverlay(client, user: "plain-user");

            overlay.Entities["main.members"].Relationships.Should().NotContainKey("entries",
                "advertising a link to a table the caller cannot read is the same disclosure");
        }

        [Fact]
        public async Task An_entity_with_no_matching_table_is_dropped_fail_closed()
        {
            var client = await StartAsync();

            var overlay = await GetOverlay(client, user: "plain-user");

            overlay.Entities.Should().NotContainKey("main.ghost");
        }

        [Fact]
        public async Task An_admin_caller_sees_the_whole_overlay()
        {
            // The filter must be the policy evaluator's answer, not a blanket redaction: the
            // evaluator's admin bypass has to carry through, or the fact above would pass
            // vacuously against a filter that simply drops everything.
            var client = await StartAsync();

            var overlay = await GetOverlay(client, user: "root", role: "admin");

            overlay.Entities.Keys.Should().Contain(new[] { "main.members", "main.ledger" });
            overlay.Entities["main.members"].Fields.Should().ContainKey("salary");
            overlay.Entities["main.members"].Relationships.Should().ContainKey("entries");
        }

        [Fact]
        public async Task An_operator_can_still_opt_into_the_open_anonymous_endpoint()
        {
            var client = await StartAsync(requireAuth: false);

            using var response = await client.GetAsync("/_app-metadata");

            response.StatusCode.Should().Be(HttpStatusCode.OK,
                "RequireAuth = false is the explicit opt-in that used to be the default");
        }

        [Theory]
        [InlineData("plain-user")]
        [InlineData(null)]
        public async Task No_part_of_the_overlay_names_a_closed_table_or_column(string? user)
        {
            // null: a caller who is not signed in, on an endpoint that admits one.
            var client = await StartAsync(overlay: OverlayNamingColumnsEverywhere());

            var body = await GetBody(client, user);

            foreach (var name in new[] { "budget", "cost-code", "cost_code", "ledger" })
                body.Should().NotContain(name);
            var teams = AppMetadataJson.Deserialize(body).Entities["main.teams"];
            teams.Grid!.DefaultFilters.Should().Equal("name = red");
            teams.Grid.DefaultSort.Should().Equal("name desc");
            var view = teams.Grid.SavedViews["top"];
            view.Name.Should().Be("Top teams");
            view.Columns.Should().Equal("name");
            view.Filters.Should().Equal("name = red");
            view.Sort.Should().Equal("name");
        }

        [Fact]
        public async Task A_child_collection_names_only_readable_columns_of_its_target()
        {
            // team_id is readable on teams and closed on visits, the table the link's columns
            // belong to; member_id exists on visits only.
            var client = await StartAsync(overlay: OverlayNamingColumnsEverywhere());

            var overlay = AppMetadataJson.Deserialize(await GetBody(client, "plain-user"));

            var ofTeams = overlay.Entities["main.teams"].Relationships["trips"];
            ofTeams.DisplayColumns.Should().Equal("place");
            ofTeams.ForeignKeyField.Should().BeNull();
            overlay.Entities["main.members"].Relationships["trips"].ForeignKeyField.Should().Be("member_id");
        }

        [Fact]
        public async Task A_path_to_a_readable_column_stays_in_a_filter()
        {
            var client = await StartAsync(overlay: OverlayNamingColumnsEverywhere());

            var overlay = AppMetadataJson.Deserialize(await GetBody(client, "plain-user"));

            overlay.Entities["main.members"].Grid!.DefaultFilters.Should().Equal("first_name = teams.name");
        }

        [Fact]
        public async Task An_admin_caller_gets_every_name_the_overlay_holds()
        {
            // Control for the three facts above: the names are there to be served.
            var client = await StartAsync(overlay: OverlayNamingColumnsEverywhere());

            var overlay = AppMetadataJson.Deserialize(await GetBody(client, "root", "admin"));

            overlay.Should().BeEquivalentTo(OverlayNamingColumnsEverywhere());
        }

        [Theory]
        [InlineData("plain-user", null)]
        [InlineData("root", "admin")]
        [InlineData(null, null)]
        public async Task An_overlay_of_workflows_alone_answers_no_workflow(string? user, string? role)
        {
            var client = await StartAsync(overlay: Overlay() with { Entities = new Dictionary<string, EntityMetadata>() });

            var overlay = AppMetadataJson.Deserialize(await GetBody(client, user, role));

            overlay.Workflows.Should().BeEmpty();
            overlay.Entities.Should().BeEmpty();
        }

        [Fact]
        public async Task A_profile_the_host_gives_a_caller_narrows_the_overlay_too()
        {
            var profile = new BifrostQL.Core.Modules.BifrostProfile
            {
                Name = "front-desk",
                Modules = Array.Empty<string>(),
                Metadata = new[] { "main.teams { visibility: hidden }", "main.visits { policy-read-deny: team_id,place }" },
            };
            var client = await StartAsync(overlay: OverlayNamingColumnsEverywhere(), assigned: profile);

            var overlay = AppMetadataJson.Deserialize(await GetBody(client, "plain-user"));

            overlay.Entities.Keys.Should().BeEquivalentTo("main.members", "main.visits");
            overlay.Entities["main.members"].Grid!.DefaultFilters.Should().BeEmpty(
                "the one filter that stays without the profile names a table the profile hides");
        }

        [Fact]
        public async Task An_entry_with_null_parts_leaves_the_others_served()
        {
            // `"fields": null` and `"grid": { "savedViews": { "x": null } }` are valid JSON.
            var overlay = new AppMetadataModel
            {
                Entities = new Dictionary<string, EntityMetadata>
                {
                    ["main.teams"] = AppMetadataJson.DeserializeEntity(
                        """
                        { "label": "Teams", "displayFields": null, "fields": null, "relationships": { "x": null },
                          "grid": { "defaultColumns": ["name", null], "defaultFilters": [null], "defaultSort": [null],
                                    "bulkActions": null, "savedViews": { "x": null, "y": { "columns": null } } } }
                        """),
                    ["main.visits"] = null!,
                    ["main.members"] = new EntityMetadata { Label = "Members" },
                },
            };
            var client = await StartAsync(overlay: overlay);

            var served = AppMetadataJson.Deserialize(await GetBody(client, "plain-user"));

            served.Entities.Keys.Should().BeEquivalentTo("main.teams", "main.members");
            served.Entities["main.teams"].Grid!.DefaultColumns.Should().Equal("name");
            served.Entities["main.teams"].Grid!.SavedViews.Keys.Should().Equal("y");
        }

        // ---- helpers ----

        private static async Task<string> GetBody(HttpClient client, string? user, string? role = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/_app-metadata");
            if (user is not null)
                request.Headers.Add(RoleHeaderAuthHandler.UserHeader, user);
            if (role is not null)
                request.Headers.Add(RoleHeaderAuthHandler.RoleHeader, role);

            using var response = await client.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            return await response.Content.ReadAsStringAsync();
        }

        /// <summary>The default identity projection, with the profile a host assigns its callers.</summary>
        private sealed class ProfileAssigningFactory : IBifrostAuthContextFactory
        {
            private readonly BifrostQL.Core.Modules.BifrostProfile _profile;
            public ProfileAssigningFactory(BifrostQL.Core.Modules.BifrostProfile profile) => _profile = profile;

            public IDictionary<string, object?> CreateUserContext(Microsoft.AspNetCore.Http.HttpContext context)
                => Stamp(BifrostAuthContextFactory.Instance.CreateUserContext(context));

            private IDictionary<string, object?> Stamp(IDictionary<string, object?> projected)
                => new Dictionary<string, object?>(projected)
                {
                    [BifrostQL.Core.Modules.BifrostProfile.UserContextKey] = _profile,
                };
        }

        private static async Task<AppMetadataModel> GetOverlay(
            HttpClient client, string user, string? role = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/_app-metadata");
            request.Headers.Add(RoleHeaderAuthHandler.UserHeader, user);
            if (role is not null)
                request.Headers.Add(RoleHeaderAuthHandler.RoleHeader, role);

            using var response = await client.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            return AppMetadataJson.Deserialize(await response.Content.ReadAsStringAsync());
        }

        /// <summary>
        /// Starts the host. <paramref name="requireAuth"/> null leaves the option UNSET, so the
        /// gate facts exercise the real DEFAULT rather than a value the fixture supplied — a
        /// fixture that always sets it cannot prove what the default is.
        /// </summary>
        private async Task<HttpClient> StartAsync(
            bool? requireAuth = null, AppMetadataModel? overlay = null, BifrostQL.Core.Modules.BifrostProfile? assigned = null)
        {
            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            var builder = new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddAuthentication(RoleHeaderAuthHandler.SchemeName)
                        .AddScheme<AuthenticationSchemeOptions, RoleHeaderAuthHandler>(
                            RoleHeaderAuthHandler.SchemeName, _ => { });
                    services.AddBifrostAppMetadata(new IAppMetadataSource[] { new StaticSource(overlay ?? Overlay()) });
                    if (assigned is not null)
                        services.AddSingleton<IBifrostAuthContextFactory>(new ProfileAssigningFactory(assigned));
                    services.AddBifrostEndpoints(o =>
                    {
                        if (assigned is not null)
                            o.AddProfile(assigned);
                        o.AddEndpoint(e =>
                        {
                            e.ConnectionString = _connString;
                            e.Provider = "sqlite";
                            e.Path = "/graphql";
                            e.Metadata = Metadata;
                            e.DisableAuth = true;
                        });
                    });
                });
                web.Configure(app =>
                {
                    app.UseAuthentication();
                    app.UseBifrostAppMetadata(o =>
                    {
                        if (requireAuth is { } value)
                            o.RequireAuth = value;
                    });
                    app.UseBifrostEndpoints();
                });
            });
            _host = await builder.StartAsync();
            return _host.GetTestClient();
        }

        private async Task Exec(string sql)
        {
            await using var cmd = new SqliteCommand(sql, _keepAlive);
            await cmd.ExecuteNonQueryAsync();
        }

        private sealed class StaticSource : IAppMetadataSource
        {
            private readonly AppMetadataModel _model;
            public StaticSource(AppMetadataModel model) => _model = model;
            public int Priority => 0;
            public Task<IDictionary<string, EntityMetadata>> LoadEntityMetadataAsync()
                => Task.FromResult<IDictionary<string, EntityMetadata>>(
                    _model.Entities.ToDictionary(kv => kv.Key, kv => kv.Value));
            public Task<IReadOnlyList<BifrostQL.Core.Workflows.WorkflowDefinition>> LoadWorkflowsAsync()
                => Task.FromResult(_model.Workflows);
        }
    }

    /// <summary>
    /// Header-driven test authentication carrying a role claim, so the policy evaluator's
    /// admin bypass and role-qualified denies are both reachable from a test request.
    /// </summary>
    internal sealed class RoleHeaderAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public const string SchemeName = "RoleTest";
        public const string UserHeader = "X-Test-User";
        public const string RoleHeader = "X-Test-Role";

        public RoleHeaderAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
            : base(options, logger, encoder)
        {
        }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var user = Request.Headers[UserHeader].ToString();
            if (string.IsNullOrEmpty(user))
                return Task.FromResult(AuthenticateResult.NoResult());

            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user) };
            var role = Request.Headers[RoleHeader].ToString();
            if (!string.IsNullOrEmpty(role))
                claims.Add(new Claim(ClaimTypes.Role, role));

            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
        }
    }
}
