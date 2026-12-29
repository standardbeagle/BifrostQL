using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Test.OData;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test
{
    /// <summary>
    /// <c>auto-filter</c> alternatives: <c>person_id:visible_person_ids | project_id:managed_project_ids</c>
    /// scopes a caller to its own rows OR rows on the projects it manages, on reads and writes, on
    /// the stack the production registrar composes.
    /// </summary>
    public sealed class AutoFilterAlternativesTests : IAsyncLifetime
    {
        private static readonly string[] Rules =
        {
            "main.time_entries { auto-filter: person_id:visible_person_ids | project_id:managed_project_ids }",
        };

        private static readonly string[] Seed =
        {
            "CREATE TABLE time_entries (id INTEGER PRIMARY KEY, person_id INTEGER NOT NULL, project_id INTEGER NOT NULL, note TEXT NOT NULL);",
            // 1: own row. 2: someone else's row on a managed project. 3: neither. 4: own row on an unmanaged project.
            "INSERT INTO time_entries VALUES (1, 1, 10, 'n1'), (2, 2, 20, 'n2'), (3, 3, 30, 'n3'), (4, 1, 30, 'n4');",
        };

        private ODataRealDbHarness _db = null!;

        public async ValueTask InitializeAsync() => _db = await ODataRealDbHarness.StartAsync("autofilter-or", Rules, Seed);

        public async ValueTask DisposeAsync() => await _db.DisposeAsync();

        /// <summary>Person 1, who manages project 20.</summary>
        private static Dictionary<string, object?> Manager(object? managed = null) => new()
        {
            ["user_id"] = "u-1",
            ["visible_person_ids"] = new object[] { 1L },
            ["managed_project_ids"] = managed ?? new object[] { 20L },
            ["roles"] = Array.Empty<string>(),
        };

        private async Task<QueryIntentResult> ReadAsync(Dictionary<string, object?> userContext)
        {
            var model = await _db.ModelAsync();
            var entries = model.GetTableFromDbName("time_entries");
            return await _db.Reads.ExecuteAsync(new QueryIntent
            {
                Query = new GqlObjectQuery
                {
                    DbTable = entries,
                    SchemaName = entries.TableSchema,
                    TableName = entries.DbName,
                    GraphQlName = entries.GraphQlName,
                    Path = entries.GraphQlName,
                    Sort = { "id_asc" },
                    ScalarColumns = { new GqlObjectColumn("id") },
                },
                UserContext = userContext,
                Endpoint = ODataRealDbHarness.EndpointPath,
            });
        }

        private static IEnumerable<long> Ids(QueryIntentResult result) => result.Rows.Select(r => Convert.ToInt64(r["id"]));

        private async Task<Exception?> WriteAsync(
            MutationIntentAction action, Dictionary<string, object?> data, object? key, Dictionary<string, object?> userContext)
        {
            try
            {
                await _db.Writes.ExecuteAsync(new MutationIntent
                {
                    Table = "time_entries",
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

        private async Task<object?> Column(string column, int id)
            => await _db.ScalarAsync($"SELECT {column} FROM time_entries WHERE id = {id}");

        [Fact]
        public async Task Read_ReturnsRowsOfEitherAlternative()
        {
            // AND of the two mappings would return nothing: no row is both person 1's and on project 20.
            Ids(await ReadAsync(Manager())).Should().Equal(1L, 2L, 4L);
        }

        [Fact]
        public async Task Read_EmptyArrayAlternative_ContributesNothing()
        {
            var result = await ReadAsync(Manager(managed: Array.Empty<object>()));

            Ids(result).Should().Equal(1L, 4L);
            result.Sql.Should().Contain("1 = 0");
        }

        [Fact]
        public async Task Read_MissingClaimInOneAlternative_FailsTheWholeFilter()
        {
            var missing = Manager();
            missing.Remove("managed_project_ids");
            var nullClaim = Manager();
            nullClaim["managed_project_ids"] = null;

            foreach (var context in new[] { missing, nullClaim })
            {
                var act = () => ReadAsync(context);
                (await act.Should().ThrowAsync<BifrostExecutionError>())
                    .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
            }
        }

        [Fact]
        public async Task UpdateAndDelete_ReachOnlyRowsOfAnAlternative()
        {
            (await WriteAsync(MutationIntentAction.Update, new() { ["id"] = 2, ["note"] = "managed" }, 2, Manager())).Should().BeNull();
            await WriteAsync(MutationIntentAction.Update, new() { ["id"] = 3, ["note"] = "taken" }, 3, Manager());
            await WriteAsync(MutationIntentAction.Delete, new(), 3, Manager());
            (await WriteAsync(MutationIntentAction.Delete, new(), 4, Manager())).Should().BeNull();

            (await Column("note", 2)).Should().Be("managed");
            (await Column("note", 3)).Should().Be("n3");
            (await _db.ScalarAsync("SELECT COUNT(*) FROM time_entries WHERE id = 4")).Should().Be(0L, "an own row is deleted");
        }

        [Fact]
        public async Task Update_KeepsARowInsideSomeAlternative()
        {
            // Row 2 stays in scope through its managed project when its person moves outside.
            (await WriteAsync(MutationIntentAction.Update,
                new() { ["id"] = 2, ["person_id"] = 9 }, 2, Manager())).Should().BeNull();
            (await Column("person_id", 2)).Should().Be(9L);

            // Row 4 is in scope only as person 1's row: moving its person out would leave every
            // alternative, so the update reaches no row.
            await WriteAsync(MutationIntentAction.Update, new() { ["id"] = 4, ["person_id"] = 9 }, 4, Manager());
            (await Column("person_id", 4)).Should().Be(1L);
        }

        [Fact]
        public async Task Update_ThatNoAlternativeAdmits_IsRefused()
        {
            var moved = await WriteAsync(MutationIntentAction.Update,
                new() { ["id"] = 1, ["person_id"] = 9, ["project_id"] = 30 }, 1, Manager());

            moved.Should().BeOfType<BifrostExecutionError>()
                .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
            (await Column("person_id", 1)).Should().Be(1L);
        }

        [Theory]
        [InlineData(11, 1, 99, true)]   // own row
        [InlineData(12, 5, 20, true)]   // on a managed project
        [InlineData(13, 5, 99, false)]  // neither
        public async Task Insert_NeedsOneAlternative(int id, int person, int project, bool allowed)
        {
            var result = await WriteAsync(MutationIntentAction.Insert,
                new() { ["id"] = id, ["person_id"] = person, ["project_id"] = project, ["note"] = "new" }, null, Manager());

            if (allowed)
                result.Should().BeNull();
            else
                result.Should().BeOfType<BifrostExecutionError>()
                    .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
            (await _db.ScalarAsync($"SELECT COUNT(*) FROM time_entries WHERE id = {id}")).Should().Be(allowed ? 1L : 0L);
        }
    }
}
