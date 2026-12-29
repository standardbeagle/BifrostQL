using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Test.OData;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Server.Test
{
    /// <summary>
    /// An <c>insert-only</c> <c>auto-filter</c> alternative
    /// (<c>project_id:report_project_ids | insert-only created_by:person_id</c>) admits a new row
    /// its creator names even when the parent-id claim does not hold the parent yet, and admits
    /// nothing else: reads, updates and deletes keep the plain alternatives, and the table's
    /// <c>policy-write-scope</c> judges the parent the new row names. On the stack the
    /// production registrar composes.
    /// </summary>
    public sealed class AutoFilterInsertOnlyTests : IAsyncLifetime
    {
        private static readonly string[] Rules =
        {
            "main.project_fees { auto-filter: project_id:report_project_ids | insert-only created_by:person_id; " +
            "policy-write-scope: project_id in main.project_people(project_id: person_id = {person_id}) }",
            // Two terms, one over a column a caller may leave out.
            "main.project_notes { auto-filter: project_id:report_project_ids | insert-only created_by:person_id; " +
            "policy-write-scope: person_id = {person_id} | project_id in main.project_people(project_id: person_id = {person_id}) }",
            "main.project_defaults { auto-filter: project_id:report_project_ids | insert-only created_by:person_id; " +
            "policy-write-scope: person_id = {person_id} | project_id in main.project_people(project_id: person_id = {person_id}) }",
        };

        private static readonly string[] Seed =
        {
            "CREATE TABLE project_fees (id INTEGER PRIMARY KEY, project_id INTEGER NOT NULL, created_by INTEGER NOT NULL, name TEXT NOT NULL);",
            "CREATE TABLE project_people (id INTEGER PRIMARY KEY, project_id INTEGER NOT NULL, person_id INTEGER NOT NULL);",
            "INSERT INTO project_people VALUES (1, 50, 1), (2, 60, 2);",
            "CREATE TABLE project_notes (id INTEGER PRIMARY KEY, project_id INTEGER NOT NULL, created_by INTEGER NOT NULL, person_id INTEGER NULL);",
            "CREATE TABLE project_defaults (id INTEGER PRIMARY KEY, project_id INTEGER NOT NULL, created_by INTEGER NOT NULL, person_id INTEGER NULL DEFAULT 1);",
            // What the database would say of a project id nobody has.
            "CREATE TRIGGER project_notes_parent BEFORE INSERT ON project_notes WHEN NEW.project_id NOT IN (50, 60) " +
            "BEGIN SELECT RAISE(ABORT, 'no such project'); END;",
        };

        private ODataRealDbHarness _db = null!;

        public async ValueTask InitializeAsync() => _db = await ODataRealDbHarness.StartAsync("autofilter-insert-only", Rules, Seed);

        public async ValueTask DisposeAsync() => await _db.DisposeAsync();

        /// <summary>Person 1, whose parent-id claim holds <paramref name="projects"/>.</summary>
        private static Dictionary<string, object?> Creator(params long[] projects) => new()
        {
            ["user_id"] = "u-1",
            ["person_id"] = 1L,
            ["report_project_ids"] = projects.Cast<object>().ToArray(),
            ["roles"] = Array.Empty<string>(),
        };

        private async Task<BifrostExecutionError?> WriteAsync(
            MutationIntentAction action, Dictionary<string, object?> data, Dictionary<string, object?> caller, string table = "project_fees")
        {
            try
            {
                await _db.Writes.ExecuteAsync(new MutationIntent
                {
                    Table = table,
                    Action = action,
                    Data = data,
                    UserContext = caller,
                    Endpoint = ODataRealDbHarness.EndpointPath,
                });
                return null;
            }
            catch (BifrostExecutionError ex)
            {
                return ex;
            }
        }

        private async Task<List<long>> ReadIdsAsync(Dictionary<string, object?> caller)
        {
            var model = await _db.ModelAsync();
            var fees = model.GetTableFromDbName("project_fees");
            var result = await _db.Reads.ExecuteAsync(new QueryIntent
            {
                Query = new GqlObjectQuery
                {
                    DbTable = fees,
                    SchemaName = fees.TableSchema,
                    TableName = fees.DbName,
                    GraphQlName = fees.GraphQlName,
                    Path = fees.GraphQlName,
                    Sort = { "id_asc" },
                    ScalarColumns = { new GqlObjectColumn("id") },
                },
                UserContext = caller,
                Endpoint = ODataRealDbHarness.EndpointPath,
            });
            return result.Rows.Select(r => Convert.ToInt64(r["id"])).ToList();
        }

        private async Task<object?> Name(int id) => await _db.ScalarAsync($"SELECT name FROM project_fees WHERE id = {id}");

        [Fact]
        public async Task TheCreator_InsertsUnderAParentTheClaimDoesNotHold_ButNotForAnotherCreator()
        {
            (await WriteAsync(MutationIntentAction.Insert,
                new() { ["id"] = 1, ["project_id"] = 50, ["created_by"] = 1, ["name"] = "setup" }, Creator())).Should().BeNull();

            var other = await WriteAsync(MutationIntentAction.Insert,
                new() { ["id"] = 2, ["project_id"] = 50, ["created_by"] = 2, ["name"] = "theirs" }, Creator());

            other!.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
            (await _db.ScalarAsync("SELECT COUNT(*) FROM project_fees")).Should().Be(1L);
        }

        [Fact]
        public async Task TheCreator_IsRefusedUnderAParentTheWriteScopeDoesNotHold()
        {
            var refused = await WriteAsync(MutationIntentAction.Insert,
                new() { ["id"] = 1, ["project_id"] = 60, ["created_by"] = 1, ["name"] = "theirs" }, Creator());

            refused!.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
            (await _db.ScalarAsync("SELECT COUNT(*) FROM project_fees")).Should().Be(0L);
        }

        /// <summary>
        /// Leaving out a column the write scope reads does not put the check off until after the
        /// INSERT, where the database answers a missing project (70) unlike another's (60).
        /// </summary>
        [Theory]
        [InlineData(60)]
        [InlineData(70)]
        public async Task LeavingOutAnOptionalScopedColumn_StillAnswersExistingAndMissingParentsAlike(int project)
        {
            var refused = await WriteAsync(MutationIntentAction.Insert,
                new() { ["id"] = 1, ["project_id"] = project, ["created_by"] = 1 }, Creator(), "project_notes");

            refused!.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
            refused.Message.Should().Be(AutoFilterMutationTransformer.OutOfScopeMessage);
        }

        [Fact]
        public async Task LeavingOutAnOptionalScopedColumn_IsAdmittedByTheTermThatHolds()
        {
            (await WriteAsync(MutationIntentAction.Insert,
                new() { ["id"] = 1, ["project_id"] = 50, ["created_by"] = 1 }, Creator(), "project_notes")).Should().BeNull();
        }

        /// <summary>The database fills the column with the caller, so the stored row decides.</summary>
        [Fact]
        public async Task LeavingOutAColumnWithADefault_IsJudgedOnTheStoredRow()
        {
            (await WriteAsync(MutationIntentAction.Insert,
                new() { ["id"] = 1, ["project_id"] = 60, ["created_by"] = 1 }, Creator(), "project_defaults")).Should().BeNull();
        }

        [Fact]
        public async Task WithTheClaimStillEmpty_TheCreatorCannotRead_Update_OrDeleteTheRow()
        {
            await _db.ScalarAsync("INSERT INTO project_fees VALUES (1, 50, 1, 'setup')");

            (await ReadIdsAsync(Creator())).Should().BeEmpty();
            await WriteAsync(MutationIntentAction.Update, new() { ["id"] = 1, ["name"] = "changed" }, Creator());
            await WriteAsync(MutationIntentAction.Delete, new() { ["id"] = 1 }, Creator());

            (await Name(1)).Should().Be("setup", "an insert-only alternative scopes no update or delete");
        }

        [Fact]
        public async Task AnUpdateSettingTheCreatorColumn_IsNotAdmittedByTheInsertOnlyAlternative()
        {
            await _db.ScalarAsync("INSERT INTO project_fees VALUES (1, 50, 2, 'theirs')");

            await WriteAsync(MutationIntentAction.Update, new() { ["id"] = 1, ["created_by"] = 1 }, Creator());

            (await _db.ScalarAsync("SELECT created_by FROM project_fees WHERE id = 1")).Should().Be(2L);
        }

        [Fact]
        public async Task WithTheParentInTheClaim_TheCreatorReads_Updates_AndDeletes()
        {
            await _db.ScalarAsync("INSERT INTO project_fees VALUES (1, 50, 1, 'setup'), (2, 50, 1, 'other')");

            (await ReadIdsAsync(Creator(50))).Should().Equal(1L, 2L);
            (await WriteAsync(MutationIntentAction.Update, new() { ["id"] = 1, ["name"] = "changed" }, Creator(50))).Should().BeNull();
            (await WriteAsync(MutationIntentAction.Delete, new() { ["id"] = 2 }, Creator(50))).Should().BeNull();

            (await Name(1)).Should().Be("changed");
            (await _db.ScalarAsync("SELECT COUNT(*) FROM project_fees WHERE id = 2")).Should().Be(0L);
        }

        [Fact]
        public async Task AMissingInsertOnlyClaim_StillFailsClosed_OnAReadToo()
        {
            var caller = Creator(50);
            caller.Remove("person_id");

            var read = () => ReadIdsAsync(caller);

            (await read.Should().ThrowAsync<BifrostExecutionError>())
                .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        }

        [Theory]
        [InlineData("main.project_fees { auto-filter: insert-only created_by:person_id }", "*every alternative is 'insert-only'*")]
        [InlineData("main.project_fees { auto-filter: project_id:report_project_ids | insert-only created_by:person_id }", "*also needs a 'policy-write-scope'*")]
        [InlineData("main.project_fees { auto-filter: project_id:report_project_ids | insert-only  }", "*'insert-only' names no mapping*")]
        [InlineData("main.project_fees { auto-filter: project_id:report_project_ids | insert-only nope:person_id }", "*auto-filter column does not exist*")]
        public async Task ModelLoad_RefusesAMalformedInsertOnlyAlternative(string rule, string message)
        {
            var connString = $"Data Source=afio_load_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            await using var keepAlive = new SqliteConnection(connString);
            await keepAlive.OpenAsync();
            await using (var cmd = keepAlive.CreateCommand())
            {
                cmd.CommandText = Seed[0];
                await cmd.ExecuteNonQueryAsync();
            }

            var load = () => new DbModelLoader(new SqliteDbConnFactory(connString), new MetadataLoader(new[] { rule })).LoadAsync();

            await load.Should().ThrowAsync<InvalidOperationException>().WithMessage(message);
        }
    }
}
