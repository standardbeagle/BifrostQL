using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Model;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Integration.Test;

/// <summary>
/// What <see cref="SqlExprBuilder.DateDiff"/> and the seconds <see cref="SqlExprBuilder.DatePart"/>
/// answer when the lowered SQL runs on each live engine. PostgreSQL's <c>date - date</c> is an
/// integer, so taking the epoch of the subtraction failed there on two <c>date</c> operands, and
/// its <c>EXTRACT(SECOND ...)</c> keeps the fraction.
/// <para>
/// The engines still round differently: SQL Server counts boundaries crossed, PostgreSQL floors,
/// MySQL and SQLite truncate toward zero. Those answers are recorded here as what the engines do.
/// </para>
/// </summary>
public sealed class DateDiffFunctionTests
{
    [Fact]
    public async Task SqlServer()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "date functions");
        var answers = await Answers(new BifrostQL.SqlServer.SqlServerDbConnFactory(db.ConnectionString),
            "DATETIME2", "DATETIMEOFFSET");

        answers.Should().Equal(Expected(
            tsDay: "1", tsDayBack: "-1", tsHourBack: "-2", tsSecondBack: "-7230", tzDay: "1",
            strings: "2", stringAndDate: "2"));
    }

    [Fact]
    public async Task Postgres()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "date functions");
        // A zone with a clock change, so a shift of a naive operand into UTC would show.
        var factory = new BifrostQL.Ngsql.PostgresDbConnFactory(db.ConnectionString + ";Timezone=America/New_York");
        var answers = await Answers(factory, "TIMESTAMP", "TIMESTAMPTZ");

        // PostgreSQL only: a date or a naive timestamp beside a timestamptz is read in the session's
        // zone, and TIME operands keep working.
        var extra = await Run(factory,
            ("date to timestamptz, hours", b => b.DateDiff(DateUnit.Hour, b.Col("d_dst"), b.Col("tz_b"))),
            ("timestamptz to date, hours", b => b.DateDiff(DateUnit.Hour, b.Col("tz_b"), b.Col("d_dst"))),
            ("timestamp to timestamptz, hours", b => b.DateDiff(DateUnit.Hour, b.Col("ts_dst"), b.Col("tz_b"))),
            ("utc DateTime to timestamptz, hours", b => b.DateDiff(DateUnit.Hour,
                b.Param(new DateTime(2026, 3, 8, 5, 0, 0, DateTimeKind.Utc)), b.Col("tz_b"))),
            ("time to time, minutes", b => b.DateDiff(DateUnit.Minute,
                b.Param(new TimeOnly(1, 0)), b.Param(new TimeOnly(2, 30)))),
            ("null literal to date, days", b => b.DateDiff(DateUnit.Day, b.Lit(null), b.Col("d_b"))),
            ("date to null literal, days", b => b.DateDiff(DateUnit.Day, b.Col("d_a"), b.Lit(null))));

        answers.Concat(extra).Should().Equal(Expected(
            tsDay: "0", tsDayBack: "-1", tsHourBack: "-3", tsSecondBack: "-7231", tzDay: "0",
            strings: "error 42883", stringAndDate: "error 42883", tsToDateHour: "-26").Concat(new[]
        {
            "date to timestamptz, hours = 23",
            "timestamptz to date, hours = -24",
            "timestamp to timestamptz, hours = 23",
            "utc DateTime to timestamptz, hours = 23",
            "time to time, minutes = 90",
            "null literal to date, days = null",
            "date to null literal, days = null",
        }));
    }

    [Fact]
    public async Task MySql()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "date functions");
        var answers = await Answers(new BifrostQL.MySql.MySqlDbConnFactory(db.ConnectionString),
            "DATETIME(6)", "TIMESTAMP(6)");

        answers.Should().Equal(Expected(
            tsDay: "0", tsDayBack: "0", tsHourBack: "-2", tsSecondBack: "-7230", tzDay: "0",
            strings: "2", stringAndDate: "2"));
    }

    [Fact]
    public async Task Sqlite()
    {
        var connectionString = $"Data Source=bifrost_datediff_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync();
        var answers = await Answers(new BifrostQL.Sqlite.SqliteDbConnFactory(connectionString), "TEXT", "TEXT");

        answers.Should().Equal(Expected(
            tsDay: "0", tsDayBack: "0", tsHourBack: "-2", tsSecondBack: "-7230", tzDay: "0",
            strings: "2", stringAndDate: "2"));
    }

    private static string[] Expected(string tsDay, string tsDayBack, string tsHourBack, string tsSecondBack,
        string tzDay, string strings, string stringAndDate, string tsToDateHour = "-25") => new[]
    {
        "date to date, days = 2",
        "date to date back, days = -2",
        "date to date, hours = 48",
        $"timestamp to timestamp, days = {tsDay}",
        $"timestamp to timestamp back, days = {tsDayBack}",
        "timestamp to timestamp, hours = 2",
        $"timestamp to timestamp back, hours = {tsHourBack}",
        "timestamp to timestamp, seconds = 7230",
        $"timestamp to timestamp back, seconds = {tsSecondBack}",
        $"timestamptz to timestamptz, days = {tzDay}",
        "timestamptz to timestamptz, hours = 23",
        "date to timestamp, hours = 25",
        $"timestamp to date, hours = {tsToDateHour}",
        "date to null, days = null",
        "null to date, days = null",
        "DateTime to date, days = 2",
        "date to DateTime, days = -2",
        "DateTime to DateTime, days = 2",
        $"string to string, days = {strings}",
        $"string to date, days = {stringAndDate}",
        "second of timestamp = 30",
        "second of timestamptz = 45",
    };

    private static async Task<List<string>> Answers(IDbConnFactory factory, string timestampType, string zonedType)
    {
        await Exec(factory, $"CREATE TABLE spans (id INT PRIMARY KEY, d_a DATE, d_b DATE, d_n DATE, d_dst DATE, " +
            $"ts_a {timestampType} NULL, ts_b {timestampType} NULL, ts_dst {timestampType} NULL, " +
            $"tz_a {zonedType} NULL, tz_b {zonedType} NULL)");
        // tz_a to tz_b is one New York calendar day that lasts 23 hours.
        await Exec(factory, "INSERT INTO spans (id, d_a, d_b, d_n, d_dst, ts_a, ts_b, ts_dst, tz_a, tz_b) VALUES " +
            "(1, '2020-12-31', '2021-01-02', NULL, '2026-03-08', '2020-12-31 23:00:00', '2021-01-01 01:00:30.750', " +
            "'2026-03-08 00:00:00', '2026-03-08 00:00:00-05:00', '2026-03-09 00:00:45.500-04:00')");

        var early = new DateTime(2020, 12, 31);
        var late = new DateTime(2021, 1, 2);
        return await Run(factory,
            ("date to date, days", b => b.DateDiff(DateUnit.Day, b.Col("d_a"), b.Col("d_b"))),
            ("date to date back, days", b => b.DateDiff(DateUnit.Day, b.Col("d_b"), b.Col("d_a"))),
            ("date to date, hours", b => b.DateDiff(DateUnit.Hour, b.Col("d_a"), b.Col("d_b"))),
            ("timestamp to timestamp, days", b => b.DateDiff(DateUnit.Day, b.Col("ts_a"), b.Col("ts_b"))),
            ("timestamp to timestamp back, days", b => b.DateDiff(DateUnit.Day, b.Col("ts_b"), b.Col("ts_a"))),
            ("timestamp to timestamp, hours", b => b.DateDiff(DateUnit.Hour, b.Col("ts_a"), b.Col("ts_b"))),
            ("timestamp to timestamp back, hours", b => b.DateDiff(DateUnit.Hour, b.Col("ts_b"), b.Col("ts_a"))),
            ("timestamp to timestamp, seconds", b => b.DateDiff(DateUnit.Second, b.Col("ts_a"), b.Col("ts_b"))),
            ("timestamp to timestamp back, seconds", b => b.DateDiff(DateUnit.Second, b.Col("ts_b"), b.Col("ts_a"))),
            ("timestamptz to timestamptz, days", b => b.DateDiff(DateUnit.Day, b.Col("tz_a"), b.Col("tz_b"))),
            ("timestamptz to timestamptz, hours", b => b.DateDiff(DateUnit.Hour, b.Col("tz_a"), b.Col("tz_b"))),
            ("date to timestamp, hours", b => b.DateDiff(DateUnit.Hour, b.Col("d_a"), b.Col("ts_b"))),
            ("timestamp to date, hours", b => b.DateDiff(DateUnit.Hour, b.Col("ts_b"), b.Col("d_a"))),
            ("date to null, days", b => b.DateDiff(DateUnit.Day, b.Col("d_a"), b.Col("d_n"))),
            ("null to date, days", b => b.DateDiff(DateUnit.Day, b.Col("d_n"), b.Col("d_b"))),
            ("DateTime to date, days", b => b.DateDiff(DateUnit.Day, b.Param(early), b.Col("d_b"))),
            ("date to DateTime, days", b => b.DateDiff(DateUnit.Day, b.Col("d_b"), b.Param(early))),
            ("DateTime to DateTime, days", b => b.DateDiff(DateUnit.Day, b.Param(early), b.Param(late))),
            ("string to string, days", b => b.DateDiff(DateUnit.Day, b.Lit("2020-12-31"), b.Lit("2021-01-02"))),
            ("string to date, days", b => b.DateDiff(DateUnit.Day, b.Lit("2020-12-31"), b.Col("d_b"))),
            ("second of timestamp", b => b.DatePart(DateUnit.Second, b.Col("ts_b"))),
            ("second of timestamptz", b => b.DatePart(DateUnit.Second, b.Col("tz_b"))));
    }

    /// <summary>Lowers each expression, runs it, and returns <c>name = answer</c> lines.</summary>
    private static async Task<List<string>> Run(IDbConnFactory factory,
        params (string Name, Func<SqlExprBuilder, Expr> Build)[] cases)
    {
        var model = await new DbModelLoader(factory, new MetadataLoader(Array.Empty<string>())).LoadAsync();
        var table = model.GetTableFromDbName("spans");
        var answers = new List<string>();
        foreach (var (name, build) in cases)
        {
            var parameters = new SqlParameterCollection();
            var sql = factory.Dialect.LowerExpression(build(SqlExprBuilder.For(table)).Node, table, parameters);

            await using var connection = factory.GetConnection();
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {sql} FROM spans WHERE id = 1";
            foreach (var parameter in parameters.Parameters)
            {
                var bound = command.CreateParameter();
                bound.ParameterName = parameter.Name;
                bound.Value = parameter.Value ?? DBNull.Value;
                command.Parameters.Add(bound);
            }

            var output = TestContext.Current.TestOutputHelper;
            try
            {
                var value = await command.ExecuteScalarAsync();
                var answer = value is null or DBNull
                    ? "null"
                    : Convert.ToDecimal(value, CultureInfo.InvariantCulture).ToString("0.######", CultureInfo.InvariantCulture);
                output?.WriteLine($"ANSWER {factory.Dialect.GetType().Name} | {name} | {answer} | {value?.GetType().Name} {value} | {sql}");
                answers.Add($"{name} = {answer}");
            }
            catch (DbException ex)
            {
                output?.WriteLine($"ANSWER {factory.Dialect.GetType().Name} | {name} | error {ex.SqlState} | {ex.Message.ReplaceLineEndings(" ")} | {sql}");
                answers.Add($"{name} = error {ex.SqlState}");
            }
        }

        return answers;
    }

    private static async Task Exec(IDbConnFactory factory, string sql)
    {
        await using var connection = factory.GetConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
