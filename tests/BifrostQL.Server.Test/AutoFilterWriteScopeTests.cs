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

        public async Task InitializeAsync() => _db = await ODataRealDbHarness.StartAsync("autofilter-writes", Rules, Seed);

        public async Task DisposeAsync() => await _db.DisposeAsync();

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

        [Fact]
        public async Task BypassRole_WritesAcrossTheMembership_AsItReadsAcrossIt()
        {
            (await WriteAsync("tenants", MutationIntentAction.Update,
                new() { ["tenant_id"] = 3, ["name"] = "admin-renamed" }, 3, Member("platform-admin"))).Should().BeNull();

            (await TenantName(3)).Should().Be("admin-renamed");
        }
    }
}
