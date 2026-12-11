using FluentAssertions;
using GraphQLParser;
using BifrostQL.Core.QueryModel;
using BifrostQL.Model;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using GraphQL;

namespace BifrostQL.Core.QueryModel
{
    public sealed class SqlVisitorToSqlTest
    {
        private static Dictionary<string, string> GetSql(GqlObjectQuery query, IDbModel model)
        {
            var dialect = SqlServerDialect.Instance;
            var parameters = new SqlParameterCollection();
            Dictionary<string, ParameterizedSql> sqls = new();
            query.AddSqlParameterized(model, dialect, sqls, parameters);
            return sqls.ToDictionary(kv => kv.Key, kv => kv.Value.Sql);
        }

        private static Dictionary<string, string>[] GetSqls(SqlContext ctx, IDbModel model)
        {
            return ctx.GetFinalQueries(model).Select(q => GetSql(q, model)).ToArray();
        }

        [Fact]
        public async Task SimpleQuerySuccess()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { work__shops { data { id } } }");
            await visitor.VisitAsync(ast, ctx);
            var sqls = GetSqls(ctx, model);
            sqls.Should().ContainSingle()
                .Which.Should().Equal(new Dictionary<string, string> {
                    { "work__shops", "SELECT [id] [id] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY"},
                    { "work__shops=>count", "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) THEN (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) ELSE (SELECT COUNT(*) FROM [dbo].[work shops]) END"},
                });

        }

        // SimpleCountQuerySuccess removed: it asserted a single-table
        // global aggregate (`SELECT Count(id) FROM work shops`) under
        // `_agg(value: id ...)` — the bare-column form. That shape
        // belonged to the now-removed top-level `__agg_<table>` field;
        // inside `data { _agg }` the per-row reader has no place to put
        // a single global value. The visitor now throws a clear
        // BifrostExecutionError when value lacks a nested-FK link
        // (BareColumnAggregate_ThrowsWithClearError verifies that).
        [Fact]
        public async Task BareColumnAggregate_ThrowsWithClearError()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { work__shops { data { id _agg(value: { column: id } operation: Count) } } }");
            await visitor.VisitAsync(ast, ctx);

            Action act = () => GetSqls(ctx, model);
            act.Should().Throw<BifrostExecutionError>()
                .WithMessage("*at least one nested-FK link*");
        }

        [Fact]
        public async Task JoinCountQuerySuccess()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { work__shops { data { id _agg(value: { sessions: id } operation: count) } } }");
            await visitor.VisitAsync(ast, ctx);
            var sqls = GetSqls(ctx, model);
            sqls.Should().ContainSingle()
                .Which.Should().Equal(new Dictionary<string, string> {
                    { "work__shops", "SELECT [id] [id] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY"},
                    { "work__shops=>count", "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) THEN (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) ELSE (SELECT COUNT(*) FROM [dbo].[work shops]) END"},
                    { "work__shops=>agg__agg", "SELECT [src].[srcId], Count([next].[sid]) [_agg] FROM (SELECT [work shops].[id] AS [joinId], [work shops].[id] AS [srcId] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY) [src] INNER JOIN [dbo].[sessions] [next] ON [src].[joinId] = [next].[workshopid] GROUP BY [src].[srcId]"}
                });
        }

        [Fact]
        public async Task DoubleJoinAvgQuerySuccess()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { work__shops { data { id _agg(value: { sessions: {entry: value } } operation: avg) } } }");
            await visitor.VisitAsync(ast, ctx);
            var sqls = GetSqls(ctx, model);
            sqls.Should().ContainSingle()
                .Which.Should().Equal(new Dictionary<string, string> {
                    { "work__shops", "SELECT [id] [id] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY"},
                    { "work__shops=>count", "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) THEN (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) ELSE (SELECT COUNT(*) FROM [dbo].[work shops]) END"},
                    { "work__shops=>agg__agg", "SELECT [src].[srcId], AVG([next].[value]) [_agg] FROM (SELECT [next].[sid] AS [joinId], [src].[srcId] FROM (SELECT [work shops].[id] AS [joinId], [work shops].[id] AS [srcId] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY) [src] INNER JOIN [dbo].[sessions] [next] ON [src].[joinId] = [next].[workshopid]) [src] INNER JOIN [dbo].[entry] [next] ON [src].[joinId] = [next].[session_id] GROUP BY [src].[srcId]"}
                });
        }

        // A nested _agg average over an int column runs through the same dialect seam as the
        // grouped and pivot averages, so SQL Server keeps its fraction here too (6 and 7 → 6.5).
        [Fact]
        public async Task DoubleJoinAvgOfAnIntColumnKeepsItsFractionOnSqlServer()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables(entryValueType: "int") };
            var ast = Parser.Parse("query { work__shops { data { id _agg(value: { sessions: {entry: value } } operation: avg) } } }");
            await visitor.VisitAsync(ast, ctx);
            var sqls = GetSqls(ctx, model);
            sqls.Should().ContainSingle()
                .Which["work__shops=>agg__agg"].Should().StartWith(
                    "SELECT [src].[srcId], AVG(CAST([next].[value] AS decimal(38, 10))) [_agg] FROM ");
        }

        [Fact]
        public async Task FilterDoubleJoinAvgQuerySuccess()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { work__shops(filter: { id: { _eq: 1 } } ) { data { id _agg(value: { sessions: {entry: value } } operation: avg) } } }");
            await visitor.VisitAsync(ast, ctx);
            var sqls = GetSqls(ctx, model);
            sqls.Should().ContainSingle()
                .Which.Should().Equal(new Dictionary<string, string> {
                    { "work__shops", "SELECT [id] [id] FROM [dbo].[work shops] WHERE [work shops].[id] = @p0 ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY"},
                    { "work__shops=>count", "SELECT COUNT(*) FROM [dbo].[work shops] WHERE [work shops].[id] = @p0"},
                    { "work__shops=>agg__agg", "SELECT [src].[srcId], AVG([next].[value]) [_agg] FROM (SELECT [next].[sid] AS [joinId], [src].[srcId] FROM (SELECT [work shops].[id] AS [joinId], [work shops].[id] AS [srcId] FROM [dbo].[work shops] WHERE [work shops].[id] = @p0 ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY) [src] INNER JOIN [dbo].[sessions] [next] ON [src].[joinId] = [next].[workshopid]) [src] INNER JOIN [dbo].[entry] [next] ON [src].[joinId] = [next].[session_id] GROUP BY [src].[srcId]"}
                });
        }

        [Fact]
        public async Task ExplicitJoinOnClause_MapsGraphQlColumnNamesToDbNames()
        {
            // The `on:` argument names columns by GraphQL field name. They must be
            // mapped to real DB column names, or a renamed column emits an invalid
            // identifier. Here `percentage_34` -> `percentage%` (work shops) and
            // `id` -> `sid` (sessions).
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();
            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { work__shops { data { id j:_join_sessions(on: { percentage_34: { _eq: id } }) { status } } } }");
            await visitor.VisitAsync(ast, ctx);
            var sqls = GetSqls(ctx, model);

            var joinSql = sqls[0]["work__shops->j"];
            joinSql.Should().Contain("[percentage%] AS [JoinId]");
            joinSql.Should().Contain("[b].[sid]");
            joinSql.Should().NotContain("[percentage_34]");
            joinSql.Should().NotContain("[b].[id]");
        }

        [Fact]
        public async Task BigIntLiteralFilter_ParsesAsInt64_WithoutOverflow()
        {
            // A bigint literal (> Int32.MaxValue) previously threw OverflowException
            // in VisitIntValueAsync (Convert.ToInt32). It must now parse as Int64 and
            // bind as a parameter; small literals still parse as Int32 so limit/offset
            // `(int?)` casts keep working (covered by the nested-limit paging tests).
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();
            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { work__shops(filter: { id: { _eq: 5000000000 } }) { data { id } } }");
            await visitor.VisitAsync(ast, ctx);

            var query = ctx.GetFinalQueries(model).Single();
            var parameters = new SqlParameterCollection();
            var sqls = new Dictionary<string, ParameterizedSql>();
            query.AddSqlParameterized(model, SqlServerDialect.Instance, sqls, parameters);

            parameters.Parameters.Should().ContainSingle();
            parameters.Parameters[0].Value.Should().BeOfType<long>().Which.Should().Be(5000000000L);
        }

        [Fact]
        public async Task IntLiteralBeyondInt64_ParsesAsBigInteger_WithoutOverflow()
        {
            // A literal beyond Int64 range reached long.Parse and threw OverflowException —
            // an unclassified exception escaping document parsing (OverflowException is not
            // FormatException, so no guard caught it). It must now parse as BigInteger, which
            // cannot overflow; DbParameterBinder binds an out-of-range BigInteger as a string.
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();
            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { work__shops(filter: { id: { _eq: 99999999999999999999999999 } }) { data { id } } }");

            // Must not throw OverflowException during the visit.
            await visitor.VisitAsync(ast, ctx);

            var query = ctx.GetFinalQueries(model).Single();
            var parameters = new SqlParameterCollection();
            var sqls = new Dictionary<string, ParameterizedSql>();
            query.AddSqlParameterized(model, SqlServerDialect.Instance, sqls, parameters);

            parameters.Parameters.Should().ContainSingle();
            // Parsed as BigInteger (no overflow); the filter path binds it directly.
            parameters.Parameters[0].Value.Should().BeOfType<System.Numerics.BigInteger>()
                .Which.Should().Be(System.Numerics.BigInteger.Parse("99999999999999999999999999"));
        }

        [Fact]
        public async Task AliasCountQuerySuccess()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { work__shops { data { id ct: _agg(value: {sessions: id} operation: count) } } }");
            await visitor.VisitAsync(ast, ctx);
            var sqls = GetSqls(ctx, model);
            sqls.Should().ContainSingle()
                .Which.Should().Equal(new Dictionary<string, string> {
                    { "work__shops", "SELECT [id] [id] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY"},
                    { "work__shops=>count", "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) THEN (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) ELSE (SELECT COUNT(*) FROM [dbo].[work shops]) END"},
                    { "work__shops=>agg_ct", "SELECT [src].[srcId], Count([next].[sid]) [ct] FROM (SELECT [work shops].[id] AS [joinId], [work shops].[id] AS [srcId] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY) [src] INNER JOIN [dbo].[sessions] [next] ON [src].[joinId] = [next].[workshopid] GROUP BY [src].[srcId]"}
                });

        }

        [Fact]
        public async Task MultipleAggregateQuerySuccess()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { work__shops { data { id ct: _agg(value: {sessions: id} operation: count) sum: _agg(value: {sessions: id} operation: sum) } } }");
            await visitor.VisitAsync(ast, ctx);
            var sqls = GetSqls(ctx, model);
            sqls.Should().ContainSingle()
                .Which.Should().Equal(new Dictionary<string, string> {
                    { "work__shops", "SELECT [id] [id] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY"},
                    { "work__shops=>count", "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) THEN (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) ELSE (SELECT COUNT(*) FROM [dbo].[work shops]) END"},
                    { "work__shops=>agg_ct", "SELECT [src].[srcId], Count([next].[sid]) [ct] FROM (SELECT [work shops].[id] AS [joinId], [work shops].[id] AS [srcId] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY) [src] INNER JOIN [dbo].[sessions] [next] ON [src].[joinId] = [next].[workshopid] GROUP BY [src].[srcId]"},
                    { "work__shops=>agg_sum", "SELECT [src].[srcId], Sum([next].[sid]) [sum] FROM (SELECT [work shops].[id] AS [joinId], [work shops].[id] AS [srcId] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY) [src] INNER JOIN [dbo].[sessions] [next] ON [src].[joinId] = [next].[workshopid] GROUP BY [src].[srcId]"}
                });
        }

        [Fact]
        public async Task SimpleQueryNonStandardColumnSuccess()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { work__shops { data { id percentage_34 } } }");
            await visitor.VisitAsync(ast, ctx);
            var sqls = GetSqls(ctx, model);
            sqls.Should().ContainSingle()
                .Which.Should().Equal(new Dictionary<string, string> {
                    { "work__shops", "SELECT [id] [id],[percentage%] [percentage_34] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY"},
                    { "work__shops=>count", "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) THEN (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) ELSE (SELECT COUNT(*) FROM [dbo].[work shops]) END"},
                });

        }

        [Fact]
        public async Task SimpleJoinQuerySuccess()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { work__shops { data { id sess:_join_sessions(on: {id: {_neq: workshopid}}) { id status } } } }");
            await visitor.VisitAsync(ast, ctx);
            var sqls = GetSqls(ctx, model);
            sqls.Should().ContainSingle()
                .Which.Should().Equal(new Dictionary<string, string> {
                    { "work__shops", "SELECT [id] [id] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY"},
                    { "work__shops=>count", "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) THEN (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) ELSE (SELECT COUNT(*) FROM [dbo].[work shops]) END"},
                    // Explicit `_join_` with no explicit limit no longer applies a
                    // GLOBAL default cap (previously FETCH NEXT 100): a global LIMIT
                    // silently dropped matched rows once the combined child count
                    // crossed it. With no limit requested every parent keeps all its
                    // matched rows — bounded now by the max-query-rows ceiling
                    // (FETCH NEXT 10000, the no-limit sentinel clamped), not literally
                    // unbounded. An explicitly requested limit is still honored
                    // (see ToConnectedSqlParameterized_JoinQueryType_*).
                    { "work__shops->sess", "SELECT [a].[JoinId] [src_id], [b].[sid] AS [id],[b].[status] AS [status] FROM (SELECT DISTINCT [JoinId] FROM (SELECT [id] AS [JoinId] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY) [p]) [a] INNER JOIN [dbo].[sessions] [b] ON [a].[JoinId] != [b].[workshopid] ORDER BY [b].[sid] asc OFFSET 0 ROWS FETCH NEXT 10000 ROWS ONLY" },
                });

        }

        // SimpleAggQuerySuccess + SimpleAggAndJoinQuerySuccess removed:
        // they asserted SQL for a top-level `__agg_<table>(operation:
        // count value: id)` aggregate field that was never implemented.
        // No call sites in src/, no schema generation path, and the
        // original test queries themselves were malformed (missing
        // closing brace). The nested-join `_agg(value:{joinTable:{column:
        // ...}})` form covers the same use case and is verified end-to-
        // end against all four engines in the *FullIntegrationTests
        // (Aggregate_NestedJoinCount/Sum/Avg).

        [Fact]
        public async Task SimpleJoinNonStandardColumnQuerySuccess()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { work__shops { data { id sess:_join_sessions(on: {id: {_neq: workshopid}}) { id status } } } }");
            await visitor.VisitAsync(ast, ctx);
            var sqls = GetSqls(ctx, model);
            sqls.Should().ContainSingle()
                .Which.Should().Equal(new Dictionary<string, string> {
                    { "work__shops", "SELECT [id] [id] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY"},
                    { "work__shops=>count", "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) THEN (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) ELSE (SELECT COUNT(*) FROM [dbo].[work shops]) END"},
                    // Explicit `_join_` with no explicit limit no longer applies a
                    // GLOBAL default cap (previously FETCH NEXT 100): a global LIMIT
                    // silently dropped matched rows once the combined child count
                    // crossed it. With no limit requested every parent keeps all its
                    // matched rows — bounded now by the max-query-rows ceiling
                    // (FETCH NEXT 10000, the no-limit sentinel clamped), not literally
                    // unbounded. An explicitly requested limit is still honored
                    // (see ToConnectedSqlParameterized_JoinQueryType_*).
                    { "work__shops->sess", "SELECT [a].[JoinId] [src_id], [b].[sid] AS [id],[b].[status] AS [status] FROM (SELECT DISTINCT [JoinId] FROM (SELECT [id] AS [JoinId] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY) [p]) [a] INNER JOIN [dbo].[sessions] [b] ON [a].[JoinId] != [b].[workshopid] ORDER BY [b].[sid] asc OFFSET 0 ROWS FETCH NEXT 10000 ROWS ONLY" },
                });

        }

        [Fact]
        public async Task SimpleLinkQuerySuccess()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { work__shops { data { id sess:sessions { data { id status } } } } }");
            await visitor.VisitAsync(ast, ctx);
            var sqls = GetSqls(ctx, model);
            sqls.Should().ContainSingle()
                .Which.Should().Equal(new Dictionary<string, string> {
                    { "work__shops", "SELECT [id] [id] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY"},
                    { "work__shops=>count", "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) THEN (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) ELSE (SELECT COUNT(*) FROM [dbo].[work shops]) END"},
                    { "work__shops->sess", "SELECT * FROM (SELECT [a].[JoinId] [src_id], [b].[sid] AS [id],[b].[status] AS [status], ROW_NUMBER() OVER (PARTITION BY [a].[JoinId] ORDER BY [b].[sid] asc) AS [__rn], COUNT(*) OVER (PARTITION BY [a].[JoinId]) AS [__total] FROM (SELECT DISTINCT [JoinId] FROM (SELECT [id] AS [JoinId] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY) [p]) [a] INNER JOIN [dbo].[sessions] [b] ON [a].[JoinId] = [b].[workshopid]) [p] WHERE [__rn] BETWEEN 1 AND 100" },
                });

        }
        [Fact]
        public async Task SimpleLinkQueryFilterSuccess()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { work__shops { data { id sess:sessions(filter: { status: {_eq : 0} }) { data { id status } } } } }");
            await visitor.VisitAsync(ast, ctx);
            var sqls = GetSqls(ctx, model);
            sqls.Should().ContainSingle()
                .Which.Should().Equal(new Dictionary<string, string> {
                    { "work__shops", "SELECT [id] [id] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY"},
                    { "work__shops=>count", "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) THEN (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) ELSE (SELECT COUNT(*) FROM [dbo].[work shops]) END"},
                    { "work__shops->sess", "SELECT * FROM (SELECT [a].[JoinId] [src_id], [b].[sid] AS [id],[b].[status] AS [status], ROW_NUMBER() OVER (PARTITION BY [a].[JoinId] ORDER BY [b].[sid] asc) AS [__rn], COUNT(*) OVER (PARTITION BY [a].[JoinId]) AS [__total] FROM (SELECT DISTINCT [JoinId] FROM (SELECT [id] AS [JoinId] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY) [p]) [a] INNER JOIN [dbo].[sessions] [b] ON [a].[JoinId] = [b].[workshopid] WHERE [b].[status] = @p0) [p] WHERE [__rn] BETWEEN 1 AND 100" },
                });

        }

        [Fact]
        public async Task MultipleFilterSameTableQuerySuccess()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse(
                "query { work__shops { data { id } } a: work__shops(filter: null) { data { id } } b: work__shops(filter: { id: { _eq: 1} }) { data { id } }}");
            await visitor.VisitAsync(ast, ctx);
            var sqls = GetSqls(ctx, model);
            sqls.Should().HaveCount(3);
            sqls[0].Should().Equal(new Dictionary<string, string>
            {
                { "work__shops", "SELECT [id] [id] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY" },
                { "work__shops=>count", "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) THEN (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) ELSE (SELECT COUNT(*) FROM [dbo].[work shops]) END" },
            });
            sqls[1].Should().Equal(new Dictionary<string, string>
            {
                { "a", "SELECT [id] [id] FROM [dbo].[work shops] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY" },
                { "a=>count", "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) THEN (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[work shops]') AND p.index_id IN (0, 1)) ELSE (SELECT COUNT(*) FROM [dbo].[work shops]) END" },
            });
            sqls[2].Should().Equal(new Dictionary<string, string>
            {
                { "b", "SELECT [id] [id] FROM [dbo].[work shops] WHERE [work shops].[id] = @p0 ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY" },
                { "b=>count", "SELECT COUNT(*) FROM [dbo].[work shops] WHERE [work shops].[id] = @p0" },
            });
        }

        // Validation refuses same-key fields with different arguments; a document that
        // skipped it must not have one field's filter silently merged away.
        [Fact]
        public async Task SameResponseKeyWithDifferentArguments_Throws()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse(
                "query { work__shops { data { id } } work__shops(filter: { id: { _eq: 1} }) { data { id } }}");

            var act = () => visitor.VisitAsync(ast, ctx).AsTask();

            await act.Should().ThrowAsync<BifrostExecutionError>()
                .WithMessage("Two fields with one response key carry different arguments.");
        }

        [Fact]
        public async Task SimpleSingleLinkQueryException()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { sessions { data { id work__shops { id number } } } }");
            await visitor.VisitAsync(ast, ctx);
            var sqls = GetSqls(ctx, model);
            sqls.Should().ContainSingle()
                .Which.Should().Equal(new Dictionary<string, string> {
                    { "sessions", "SELECT [sid] [id],[workshopid] [workshopid] FROM [dbo].[sessions] ORDER BY [sid] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY"},
                    { "sessions=>count", "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[sessions]') AND p.index_id IN (0, 1)) THEN (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[sessions]') AND p.index_id IN (0, 1)) ELSE (SELECT COUNT(*) FROM [dbo].[sessions]) END"},
                    { "sessions->work__shops", "SELECT [a].[JoinId] [src_id], [b].[id] AS [id],[b].[number] AS [number] FROM (SELECT DISTINCT [JoinId] FROM (SELECT [workshopid] AS [JoinId] FROM [dbo].[sessions] ORDER BY [sid] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY) [p]) [a] INNER JOIN [dbo].[work shops] [b] ON [a].[JoinId] = [b].[id]" },
                });
        }

        [Fact]
        public async Task AliasSingleLinkQuerySuccess()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { sessions { data { id shops: work__shops { id number } } } }");
            await visitor.VisitAsync(ast, ctx);
            var sqls = GetSqls(ctx, model);
            sqls.Should().ContainSingle()
                .Which.Should().Equal(new Dictionary<string, string> {
                    { "sessions", "SELECT [sid] [id],[workshopid] [workshopid] FROM [dbo].[sessions] ORDER BY [sid] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY"},
                    { "sessions=>count", "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[sessions]') AND p.index_id IN (0, 1)) THEN (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[sessions]') AND p.index_id IN (0, 1)) ELSE (SELECT COUNT(*) FROM [dbo].[sessions]) END"},
                    { "sessions->shops", "SELECT [a].[JoinId] [src_id], [b].[id] AS [id],[b].[number] AS [number] FROM (SELECT DISTINCT [JoinId] FROM (SELECT [workshopid] AS [JoinId] FROM [dbo].[sessions] ORDER BY [sid] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY) [p]) [a] INNER JOIN [dbo].[work shops] [b] ON [a].[JoinId] = [b].[id]" },
                });
        }

        [Fact]
        public async Task PageBaseQuerySuccess()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { sessions(offset: 3 limit: 2) { data { id shops: work__shops { id number } } } }");
            await visitor.VisitAsync(ast, ctx);
            var sqls = GetSqls(ctx, model);
            sqls.Should().ContainSingle()
                .Which.Should().Equal(new Dictionary<string, string> {
                    { "sessions", "SELECT [sid] [id],[workshopid] [workshopid] FROM [dbo].[sessions] ORDER BY [sid] asc OFFSET 3 ROWS FETCH NEXT 2 ROWS ONLY"},
                    { "sessions=>count", "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[sessions]') AND p.index_id IN (0, 1)) THEN (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[sessions]') AND p.index_id IN (0, 1)) ELSE (SELECT COUNT(*) FROM [dbo].[sessions]) END"},
                    // Parent paging is forwarded by pre-paging the parent rows in a
                    // non-DISTINCT inner query, then DISTINCT-projecting the join-ids in an
                    // outer wrap — a top-level `SELECT DISTINCT ... ORDER BY` is invalid on
                    // SQL Server when the sort columns aren't in the DISTINCT projection.
                    { "sessions->shops", "SELECT [a].[JoinId] [src_id], [b].[id] AS [id],[b].[number] AS [number] FROM (SELECT DISTINCT [JoinId] FROM (SELECT [workshopid] AS [JoinId] FROM [dbo].[sessions] ORDER BY [sid] asc OFFSET 3 ROWS FETCH NEXT 2 ROWS ONLY) [p]) [a] INNER JOIN [dbo].[work shops] [b] ON [a].[JoinId] = [b].[id]" },
                });
        }

        [Fact]
        public async Task SimpleSingleLinkQuerySuccess()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { sessions { data { id work__shops { id number } } } }");
            await visitor.VisitAsync(ast, ctx);
            var sqls = GetSqls(ctx, model);
            sqls.Should().ContainSingle()
                .Which.Should().Equal(new Dictionary<string, string> {
                    { "sessions", "SELECT [sid] [id],[workshopid] [workshopid] FROM [dbo].[sessions] ORDER BY [sid] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY"},
                    { "sessions=>count", "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[sessions]') AND p.index_id IN (0, 1)) THEN (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[sessions]') AND p.index_id IN (0, 1)) ELSE (SELECT COUNT(*) FROM [dbo].[sessions]) END"},
                    { "sessions->work__shops", "SELECT [a].[JoinId] [src_id], [b].[id] AS [id],[b].[number] AS [number] FROM (SELECT DISTINCT [JoinId] FROM (SELECT [workshopid] AS [JoinId] FROM [dbo].[sessions] ORDER BY [sid] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY) [p]) [a] INNER JOIN [dbo].[work shops] [b] ON [a].[JoinId] = [b].[id]" },
                });
        }

        [Fact]
        public async Task SimpleDoubleLinkQuerySuccess()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { sessions { data { id work__shops { id number participants__table { data { id firstname } } } } } }");
            await visitor.VisitAsync(ast, ctx);
            var gqlObjectQueries = ctx.GetFinalQueries(model);
            var sqls = GetSqls(ctx, model);
            sqls.Should().ContainSingle()
                .Which.Should().Equal(new Dictionary<string, string> {
                    { "sessions", "SELECT [sid] [id],[workshopid] [workshopid] FROM [dbo].[sessions] ORDER BY [sid] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY"},
                    { "sessions=>count", "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[sessions]') AND p.index_id IN (0, 1)) THEN (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[sessions]') AND p.index_id IN (0, 1)) ELSE (SELECT COUNT(*) FROM [dbo].[sessions]) END"},
                    { "sessions->work__shops", "SELECT [a].[JoinId] [src_id], [b].[id] AS [id],[b].[number] AS [number] FROM (SELECT DISTINCT [JoinId] FROM (SELECT [workshopid] AS [JoinId] FROM [dbo].[sessions] ORDER BY [sid] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY) [p]) [a] INNER JOIN [dbo].[work shops] [b] ON [a].[JoinId] = [b].[id]" },
                    { "sessions->work__shops->participants__table", "SELECT * FROM (SELECT [a].[JoinId] [src_id], [b].[sid] AS [id],[b].[firstname] AS [firstname], ROW_NUMBER() OVER (PARTITION BY [a].[JoinId] ORDER BY [b].[sid] asc) AS [__rn], COUNT(*) OVER (PARTITION BY [a].[JoinId]) AS [__total] FROM (SELECT DISTINCT [JoinId] FROM (SELECT [b].[id] AS [JoinId] FROM (SELECT DISTINCT [JoinId] FROM (SELECT [workshopid] AS [JoinId] FROM [dbo].[sessions] ORDER BY [sid] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY) [p]) [a] INNER JOIN [dbo].[work shops] [b] ON [a].[JoinId] = [b].[id]) [r]) [a] INNER JOIN [dbo].[participants table] [b] ON [a].[JoinId] = [b].[workshopid]) [p] WHERE [__rn] BETWEEN 1 AND 100" },
                });
        }

        [Fact]
        public async Task FilterDoubleLinkQuerySuccess()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { sessions(filter: { id: {_eq: 1}}) { data { id work__shops { id number participants__table { data { id firstname } } } } } }");
            await visitor.VisitAsync(ast, ctx);
            var gqlObjectQueries = ctx.GetFinalQueries(model);
            var sqls = GetSqls(ctx, model);
            sqls.Should().ContainSingle()
                .Which.Should().Equal(new Dictionary<string, string> {
                    { "sessions", "SELECT [sid] [id],[workshopid] [workshopid] FROM [dbo].[sessions] WHERE [sessions].[sid] = @p0 ORDER BY [sid] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY"},
                    { "sessions=>count", "SELECT COUNT(*) FROM [dbo].[sessions] WHERE [sessions].[sid] = @p0"},
                    { "sessions->work__shops", "SELECT [a].[JoinId] [src_id], [b].[id] AS [id],[b].[number] AS [number] FROM (SELECT DISTINCT [JoinId] FROM (SELECT [workshopid] AS [JoinId] FROM [dbo].[sessions] WHERE [sessions].[sid] = @p1 ORDER BY [sid] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY) [p]) [a] INNER JOIN [dbo].[work shops] [b] ON [a].[JoinId] = [b].[id]" },
                    { "sessions->work__shops->participants__table", "SELECT * FROM (SELECT [a].[JoinId] [src_id], [b].[sid] AS [id],[b].[firstname] AS [firstname], ROW_NUMBER() OVER (PARTITION BY [a].[JoinId] ORDER BY [b].[sid] asc) AS [__rn], COUNT(*) OVER (PARTITION BY [a].[JoinId]) AS [__total] FROM (SELECT DISTINCT [JoinId] FROM (SELECT [b].[id] AS [JoinId] FROM (SELECT DISTINCT [JoinId] FROM (SELECT [workshopid] AS [JoinId] FROM [dbo].[sessions] WHERE [sessions].[sid] = @p2 ORDER BY [sid] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY) [p]) [a] INNER JOIN [dbo].[work shops] [b] ON [a].[JoinId] = [b].[id]) [r]) [a] INNER JOIN [dbo].[participants table] [b] ON [a].[JoinId] = [b].[workshopid]) [p] WHERE [__rn] BETWEEN 1 AND 100" },
                });
        }

        [Fact]
        public async Task SimpleDynamicSingleLinkQuerySuccess()
        {
            var ctx = new SqlContext();
            var visitor = new SqlVisitor();

            var model = new DbModel { Tables = GetFakeTables() };
            var ast = Parser.Parse("query { sessions { data { id workshop: _single_Work__shops(on: {workshopid: {_eq: id }}) { id number } } } }");
            await visitor.VisitAsync(ast, ctx);
            var sqls = GetSqls(ctx, model);
            sqls.Should().ContainSingle()
                .Which.Should().Equal(new Dictionary<string, string> {
                    { "sessions", "SELECT [sid] [id],[workshopid] [workshopid] FROM [dbo].[sessions] ORDER BY [sid] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY"},
                    { "sessions=>count", "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[sessions]') AND p.index_id IN (0, 1)) THEN (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'[dbo].[sessions]') AND p.index_id IN (0, 1)) ELSE (SELECT COUNT(*) FROM [dbo].[sessions]) END"},
                    { "sessions->workshop", "SELECT [a].[JoinId] [src_id], [b].[id] AS [id],[b].[number] AS [number] FROM (SELECT DISTINCT [JoinId] FROM (SELECT [workshopid] AS [JoinId] FROM [dbo].[sessions] ORDER BY [sid] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY) [p]) [a] INNER JOIN [dbo].[work shops] [b] ON [a].[JoinId] = [b].[id]" },
                });

        }


        public static List<DbTable> GetFakeTables(string? entryValueType = null)
        {
            var workshopColumns = new Dictionary<string, ColumnDto> {
                { "id", new ColumnDto { TableName = "work shops", ColumnName= "id", GraphQlName= "id", IsPrimaryKey= true } },
                { "number", new ColumnDto { TableName = "work shops", ColumnName= "number", GraphQlName= "number", IsPrimaryKey= false } },
                { "percentage%", new ColumnDto { TableName = "work shops", ColumnName= "percentage%", GraphQlName= "percentage%", IsPrimaryKey= false } },
            };
            var workshops = new DbTable
            {
                TableSchema = "dbo",
                DbName = "work shops",
                GraphQlName = "work__shops",
                NormalizedName = "work__shops",
                ColumnLookup = workshopColumns.ToNormalized(),
                GraphQlLookup = workshopColumns.ToNormalized().ToGraphQlLookup(),
            };
            var sessionColumns = new Dictionary<string, ColumnDto> {
                { "id", new ColumnDto { TableName = "sessions", ColumnName= "sid", GraphQlName= "id", IsPrimaryKey= true } },
                { "status", new ColumnDto { TableName = "sessions", ColumnName= "status", GraphQlName= "status", IsPrimaryKey= false } },
                { "workshopid", new ColumnDto { TableName = "sessions", ColumnName= "workshopid", GraphQlName= "workshopid", IsPrimaryKey= false } },
                { "percentage%", new ColumnDto { TableName = "sessions", ColumnName= "percentage%", GraphQlName= "percentage%", IsPrimaryKey= false } },
            };
            var sessions = new DbTable
            {
                TableSchema = "dbo",
                DbName = "sessions",
                GraphQlName = "sessions",
                NormalizedName = "sessions",
                ColumnLookup = sessionColumns.ToNormalized(),
                GraphQlLookup = sessionColumns.ToNormalized().ToGraphQlLookup(),
            };
            var participantColumns = new Dictionary<string, ColumnDto> {
                { "id", new ColumnDto { TableName = "participants table", ColumnName= "sid", GraphQlName= "id", IsPrimaryKey= true } },
                { "status code", new ColumnDto { TableName = "participants table", ColumnName= "status code", GraphQlName= "status code", IsPrimaryKey= false } },
                { "firstname", new ColumnDto { TableName = "participants table", ColumnName= "firstname", GraphQlName= "firstname", IsPrimaryKey= false } },
                { "lastname", new ColumnDto { TableName = "participants table", ColumnName= "lastname", GraphQlName= "lastname", IsPrimaryKey= false } },
                { "workshopid", new ColumnDto { TableName = "participants table", ColumnName= "workshopid", GraphQlName= "workshopid", IsPrimaryKey= false } },
            };
            var participants = new DbTable
            {
                TableSchema = "dbo",
                DbName = "participants table",
                GraphQlName = "participants__table",
                NormalizedName = "participants__table",
                ColumnLookup = participantColumns.ToNormalized(),
                GraphQlLookup = participantColumns.ToNormalized().ToGraphQlLookup(),
            };
            var entryColumns = new Dictionary<string, ColumnDto> {
                { "id", new ColumnDto { TableName = "entry", ColumnName="id", GraphQlName= "id", IsPrimaryKey= true } },
                { "value", new ColumnDto { TableName = "entry", ColumnName= "value", GraphQlName= "value", IsPrimaryKey= false, DataType = entryValueType! } },
                { "session_id", new ColumnDto { TableName = "entry", ColumnName= "session_id", GraphQlName= "session_id", IsPrimaryKey= false } },
            };
            var entries = new DbTable
            {
                TableSchema = "dbo",
                DbName = "entry",
                GraphQlName = "entry",
                NormalizedName = "entry",
                ColumnLookup = entryColumns.ToNormalized(),
                GraphQlLookup = entryColumns.ToNormalized().ToGraphQlLookup(),
            };
            workshops.MultiLinks.Add("sessions", new TableLinkDto
            {
                Name = "sessions",
                ParentTable = workshops,
                ParentId = workshops.ColumnLookup["id"],
                ChildTable = sessions,
                ChildId = sessions.ColumnLookup["workshopid"],
            });
            sessions.SingleLinks.Add("work__shops", new TableLinkDto
            {
                Name = "work shops",
                ParentTable = workshops,
                ParentId = workshops.ColumnLookup["id"],
                ChildTable = sessions,
                ChildId = sessions.ColumnLookup["workshopid"],
            });
            workshops.MultiLinks.Add("participants__table", new TableLinkDto
            {
                Name = "participants table",
                ParentTable = workshops,
                ParentId = workshops.ColumnLookup["id"],
                ChildTable = participants,
                ChildId = participants.ColumnLookup["workshopid"],
            });
            participants.SingleLinks.Add("work__shops", new TableLinkDto
            {
                Name = "work shops",
                ParentTable = workshops,
                ParentId = workshops.ColumnLookup["id"],
                ChildTable = participants,
                ChildId = participants.ColumnLookup["workshopid"],
            });
            sessions.MultiLinks.Add("entry", new TableLinkDto
            {
                Name = "entry",
                ParentTable = sessions,
                ParentId = sessions.ColumnLookup["id"],
                ChildTable = entries,
                ChildId = entries.ColumnLookup["session_id"],
            });
            entries.SingleLinks.Add("sessions", new TableLinkDto
            {
                Name = "sessions",
                ParentTable = sessions,
                ParentId = sessions.ColumnLookup["id"],
                ChildTable = entries,
                ChildId = entries.ColumnLookup["session_id"],
            });
            var tables = new List<DbTable>() { workshops, sessions, participants };
            return tables;
        }
    }

    public static class TestExtensions
    {
        public static IDictionary<string, ColumnDto> ToNormalized(this IDictionary<string, ColumnDto> lookup)
        {
            return lookup.ToDictionary(kv => kv.Key, kv => new ColumnDto()
            {
                TableName = kv.Value.TableName,
                ColumnName = kv.Value.ColumnName,
                NormalizedName = kv.Value.ColumnName,
                GraphQlName = System.Text.RegularExpressions.Regex.Replace(kv.Value.GraphQlName ?? kv.Key, "[^A-Za-z0-9_]", "_"),
                IsPrimaryKey = kv.Value.IsPrimaryKey,
                DataType = kv.Value.DataType,
            });
        }
        public static IDictionary<string, ColumnDto> ToGraphQlLookup(this IDictionary<string, ColumnDto> lookup)
        {
            return lookup.ToDictionary(kv => kv.Key.Replace("%", "_34"), kv => new ColumnDto()
            {
                TableName = kv.Value.TableName,
                ColumnName = kv.Value.ColumnName,
                NormalizedName = kv.Value.NormalizedName,
                GraphQlName = System.Text.RegularExpressions.Regex.Replace(kv.Value.GraphQlName ?? kv.Key, "[^A-Za-z0-9_]", "_"),
                IsPrimaryKey = kv.Value.IsPrimaryKey,
                DataType = kv.Value.DataType,
            });
        }
    }
}
