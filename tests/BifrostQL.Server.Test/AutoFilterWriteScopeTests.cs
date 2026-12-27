using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Test.OData;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test
{
    /// <summary>
    /// <c>auto-filter</c> scopes writes as well as reads, on the stack the production registrar
    /// composes. The org-model puts <c>auto-filter: tenant_id:tenant_ids</c> on <c>tenants</c>
    /// (and no <c>tenant-filter</c>), so before the write half existed any caller could update,
    /// delete or create an organization they are not a member of, and move a scoped row into
    /// one.
    /// </summary>
    public sealed class AutoFilterWriteScopeTests : IAsyncLifetime
    {
        private static readonly string[] Rules =
        {
            ":root { auto-filter-bypass-role: platform-admin }",
            "main.tenants { auto-filter: tenant_id:tenant_ids }",
            "main.app_users { auto-filter: tenant_id:tenant_ids }",
        };

        private static readonly string[] Seed =
        {
            "CREATE TABLE tenants (tenant_id INTEGER PRIMARY KEY, name TEXT NOT NULL);",
            "INSERT INTO tenants VALUES (1, 'club-1'), (2, 'club-2'), (3, 'club-3');",
            "CREATE TABLE app_users (user_id INTEGER PRIMARY KEY, tenant_id INTEGER NOT NULL, email TEXT NOT NULL);",
            "INSERT INTO app_users VALUES (10, 1, 'a@one'), (30, 3, 'c@three');",
        };

        private ODataRealDbHarness _db = null!;

        public async ValueTask InitializeAsync() => _db = await ODataRealDbHarness.StartAsync("autofilter-writes", Rules, Seed);

        public async ValueTask DisposeAsync() => await _db.DisposeAsync();

        /// <summary>A member of clubs 1 and 2.</summary>
        private static Dictionary<string, object?> Member(params string[] roles) => new()
        {
            ["user_id"] = "u-1",
            ["tenant_ids"] = new object[] { 1L, 2L },
            ["roles"] = roles,
        };

        private async Task<Exception?> WriteAsync(
            string table, MutationIntentAction action, Dictionary<string, object?> data, object? key,
            Dictionary<string, object?> userContext)
        {
            try
            {
                await _db.Writes.ExecuteAsync(new MutationIntent
                {
                    Table = table,
                    Action = action,
                    Data = data,
                    PrimaryKey = key is null ? null : new[] { key },
                    UserContext = userContext,
                    Endpoint = ODataRealDbHarness.EndpointPath,
                });
                return null;
            }
            catch (BifrostExecutionError ex)
            {
                return ex;
            }
        }

        private async Task<string?> TenantName(int id)
            => (string?)await _db.ScalarAsync($"SELECT name FROM tenants WHERE tenant_id = {id}");

        [Fact]
        public async Task Update_OfAnOrganizationOutsideTheMembership_ChangesNothing()
        {
            await WriteAsync("tenants", MutationIntentAction.Update,
                new() { ["tenant_id"] = 3, ["name"] = "taken" }, 3, Member());
            (await WriteAsync("tenants", MutationIntentAction.Update,
                new() { ["tenant_id"] = 1, ["name"] = "renamed" }, 1, Member())).Should().BeNull();

            (await TenantName(3)).Should().Be("club-3");
            (await TenantName(1)).Should().Be("renamed", "a member still updates their own organization");
        }

        [Fact]
        public async Task Delete_OfAnOrganizationOutsideTheMembership_DeletesNothing()
        {
            await WriteAsync("tenants", MutationIntentAction.Delete, new(), 3, Member());
            (await WriteAsync("tenants", MutationIntentAction.Delete, new(), 2, Member())).Should().BeNull();

            (await TenantName(3)).Should().Be("club-3");
            (await TenantName(2)).Should().BeNull("a member still deletes their own organization");
        }

        [Fact]
        public async Task Insert_OutsideTheMembership_IsRefused_AndInsideIsServed()
        {
            var outside = await WriteAsync("app_users", MutationIntentAction.Insert,
                new() { ["user_id"] = 31, ["tenant_id"] = 3, ["email"] = "x@three" }, null, Member());
            var noChoice = await WriteAsync("tenants", MutationIntentAction.Insert,
                new() { ["name"] = "club-new" }, null, Member());
            var inside = await WriteAsync("app_users", MutationIntentAction.Insert,
                new() { ["user_id"] = 21, ["tenant_id"] = 2, ["email"] = "b@two" }, null, Member());

            outside.Should().BeOfType<BifrostExecutionError>()
                .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
            noChoice.Should().BeOfType<BifrostExecutionError>()
                .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
            inside.Should().BeNull();
            (await _db.ScalarAsync("SELECT COUNT(*) FROM app_users WHERE user_id = 31")).Should().Be(0L);
            (await _db.ScalarAsync("SELECT COUNT(*) FROM tenants WHERE name = 'club-new'")).Should().Be(0L);
            (await _db.ScalarAsync("SELECT COUNT(*) FROM app_users WHERE user_id = 21")).Should().Be(1L);
        }

        [Fact]
        public async Task Update_ThatMovesARowOutOfTheMembership_IsRefused()
        {
            var moved = await WriteAsync("app_users", MutationIntentAction.Update,
                new() { ["user_id"] = 10, ["tenant_id"] = 3 }, 10, Member());

            moved.Should().BeOfType<BifrostExecutionError>()
                .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
            (await _db.ScalarAsync("SELECT tenant_id FROM app_users WHERE user_id = 10")).Should().Be(1L);
        }

        /// <summary>A caller whose array claim is present but empty: a member of no club.</summary>
        private static Dictionary<string, object?> MemberOfNothing() => new()
        {
            ["user_id"] = "u-0",
            ["tenant_ids"] = Array.Empty<object>(),
            ["roles"] = Array.Empty<string>(),
        };

        private async Task<QueryIntentResult> ReadAppUsersAsync(Dictionary<string, object?> userContext)
        {
            var model = await _db.ModelAsync();
            var users = model.GetTableFromDbName("app_users");
            return await _db.Reads.ExecuteAsync(new QueryIntent
            {
                Query = new GqlObjectQuery
                {
                    DbTable = users,
                    SchemaName = users.TableSchema,
                    TableName = users.DbName,
                    GraphQlName = users.GraphQlName,
                    Path = users.GraphQlName,
                    ScalarColumns = { new GqlObjectColumn("user_id") },
                },
                UserContext = userContext,
                Endpoint = ODataRealDbHarness.EndpointPath,
            });
        }

        [Fact]
        public async Task EmptyArrayClaim_ReadsNoRows_InsteadOfAborting()
        {
            var member = await ReadAppUsersAsync(Member());
            member.Rows.Select(r => Convert.ToInt64(r["user_id"])).Should().Equal(new[] { 10L },
                "control: a member of clubs 1 and 2 reads club 1's user");

            var nobody = await ReadAppUsersAsync(MemberOfNothing());

            nobody.Rows.Should().BeEmpty();
            nobody.Sql.Should().Contain("1 = 0");
        }

        [Fact]
        public async Task MissingOrNullClaim_StillFailsClosed()
        {
            var missing = new Dictionary<string, object?> { ["user_id"] = "u-0", ["roles"] = Array.Empty<string>() };
            var nullClaim = new Dictionary<string, object?>(missing) { ["tenant_ids"] = null };

            foreach (var context in new[] { missing, nullClaim })
            {
                var act = () => ReadAppUsersAsync(context);
                (await act.Should().ThrowAsync<BifrostExecutionError>())
                    .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
            }
        }

        [Fact]
        public async Task EmptyArrayClaim_WritesReachNothing()
        {
            var outOfScope = await WriteAsync("tenants", MutationIntentAction.Update,
                new() { ["tenant_id"] = 3, ["name"] = "taken" }, 3, Member());
            var update = await WriteAsync("tenants", MutationIntentAction.Update,
                new() { ["tenant_id"] = 1, ["name"] = "taken" }, 1, MemberOfNothing());
            var delete = await WriteAsync("tenants", MutationIntentAction.Delete, new(), 2, MemberOfNothing());
            var insert = await WriteAsync("app_users", MutationIntentAction.Insert,
                new() { ["user_id"] = 11, ["tenant_id"] = 1, ["email"] = "x@one" }, null, MemberOfNothing());

            // An update by a member of nothing answers exactly like an update outside a
            // member's clubs: the scoped WHERE reaches no row.
            // Same outcome type, code and text: never the claim-level refusal.
            update?.GetType().Should().Be(outOfScope?.GetType());
            (update as BifrostExecutionError)?.ErrorCode.Should().Be((outOfScope as BifrostExecutionError)?.ErrorCode);
            update?.Message.Should().Be(outOfScope?.Message);
            delete?.Message.Should().NotContain("tenant_ids", "the delete is scoped, not refused for the claim");
            (await TenantName(1)).Should().Be("club-1");
            (await TenantName(2)).Should().Be("club-2", "the delete reached no row");
            insert.Should().BeOfType<BifrostExecutionError>()
                .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
            (await _db.ScalarAsync("SELECT COUNT(*) FROM app_users WHERE user_id = 11")).Should().Be(0L);
        }

        [Fact]
        public async Task BypassRole_WritesAcrossTheMembership_AsItReadsAcrossIt()
        {
            (await WriteAsync("tenants", MutationIntentAction.Update,
                new() { ["tenant_id"] = 3, ["name"] = "admin-renamed" }, 3, Member("platform-admin"))).Should().BeNull();

            (await TenantName(3)).Should().Be("admin-renamed");
        }
    }
}
