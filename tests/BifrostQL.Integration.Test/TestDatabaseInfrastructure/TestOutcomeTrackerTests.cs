using FluentAssertions;
using Xunit;
using Xunit.Sdk;
using Xunit.v3;

namespace BifrostQL.Integration.Test.TestDatabaseInfrastructure;

/// <summary>
/// Keep-on-failure versus drop-on-success, driven through a <see cref="TestOutcomeTracker"/> the
/// way <see cref="OutcomeTrackingTestFramework"/> drives it: a database is created and
/// disposed inside a scope, and the result messages decide. Each
/// fact checks the server for the database afterwards.
/// </summary>
public sealed class TestOutcomeTrackerTests
{
    public static IEnumerable<object[]> Engines => Enum.GetValues<TestEngine>().Select(e => new object[] { e });

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task PassedTest_DropsItsDatabase_OnlyOnceTheTestHasFinished(TestEngine engine)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        var tracker = new TestOutcomeTracker(keepAll: () => false, scope: () => Fake.Scope);
        var test = Fake.Test("Passes");
        Fake.Start(test);

        var db = await TestDatabases.CreateAsync(tracker, engine, "tracker pass", null);
        db.Scope.Kind.Should().Be(TestScopeKind.Test);
        await db.DisposeAsync();
        (await ExistsAsync(db)).Should().BeTrue("a test's own database is disposed before the test reports, so the drop waits");

        Fake.Finish(tracker, test, failed: false);
        (await tracker.FinishAsync()).Should().BeEmpty();

        (await ExistsAsync(db)).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task FailedTest_KeepsItsDatabase_AndNamesItInTheFailureOutput(TestEngine engine)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        var tracker = new TestOutcomeTracker(keepAll: () => false, scope: () => Fake.Scope);
        var test = Fake.Test("Fails");
        Fake.Start(test);

        var db = await TestDatabases.CreateAsync(tracker, engine, "tracker fail", null);
        try
        {
            await db.DisposeAsync();
            var forwarded = Fake.Finish(tracker, test, failed: true, "own output");
            (await tracker.FinishAsync()).Should().BeEmpty();

            (await ExistsAsync(db)).Should().BeTrue("a failed test's database is kept for debugging");
            var failed = forwarded.Should().BeAssignableTo<ITestFailed>().Subject;
            failed.Output.Should().StartWith("own output").And.Contain(db.Name);
            failed.Messages.Should().ContainSingle().Which.Should().Contain("boom");
        }
        finally
        {
            await TestDatabaseDrop.DropAsync(engine, db.MasterConnectionString, db.Name);
        }
    }

    [Fact]
    public async Task ClassFixtureDatabase_IsKept_WhenAnyTestInTheClassFailed()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        var tracker = new TestOutcomeTracker(keepAll: () => false, scope: () => Fake.Scope);
        var passing = Fake.Test("Passes");
        var failing = Fake.Test("Fails");
        Fake.StartClass(passing);

        var db = await TestDatabases.CreateAsync(tracker, TestEngine.Postgres, "tracker class", null);
        try
        {
            db.Scope.Kind.Should().Be(TestScopeKind.Class);
            Fake.Finish(tracker, passing, failed: false);
            var forwarded = Fake.Finish(tracker, failing, failed: true);
            ((ITestFailed)forwarded).Output.Should().Contain(db.Name, "the class's live database covers each of its tests");

            await db.DisposeAsync();

            (await ExistsAsync(db)).Should().BeTrue();
            (await tracker.FinishAsync()).Should().BeEmpty();
            (await ExistsAsync(db)).Should().BeTrue();
        }
        finally
        {
            await TestDatabaseDrop.DropAsync(TestEngine.Postgres, db.MasterConnectionString, db.Name);
        }
    }

    /// <summary>
    /// Also pins the drop against a pooled connection still attached to the database: the
    /// SQL Server drop once failed with error 3702 inside a swallowed catch, leaking one
    /// database per test (formerly TestDatabaseLeakTests).
    /// </summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task ClassFixtureDatabase_IsDroppedAtDispose_WhenEveryTestInTheClassPassed(TestEngine engine)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        var tracker = new TestOutcomeTracker(keepAll: () => false, scope: () => Fake.Scope);
        var test = Fake.Test("Passes");
        Fake.StartClass(test);
        var db = await TestDatabases.CreateAsync(tracker, engine, "tracker class", null);
        await db.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY)"); // leaves a pooled connection on it
        Fake.Finish(tracker, test, failed: false);
        // A failure in another class of the same collection does not keep this class's database.
        Fake.Finish(tracker, Fake.Test("OtherClassFails", "OtherFakeTests"), failed: true);
        (await ExistsAsync(db)).Should().BeTrue();

        await db.DisposeAsync();

        (await ExistsAsync(db)).Should().BeFalse();
    }

    [Fact]
    public async Task KeepVariable_KeepsAPassingTestsDatabase()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        var tracker = new TestOutcomeTracker(keepAll: () => true, scope: () => Fake.Scope);
        var test = Fake.Test("Passes");
        Fake.Start(test);
        var db = await TestDatabases.CreateAsync(tracker, TestEngine.Postgres, "tracker keep", null);
        try
        {
            await db.DisposeAsync();
            Fake.Finish(tracker, test, failed: false);
            (await tracker.FinishAsync()).Should().BeEmpty();

            (await ExistsAsync(db)).Should().BeTrue();
        }
        finally
        {
            await TestDatabaseDrop.DropAsync(TestEngine.Postgres, db.MasterConnectionString, db.Name);
        }
    }

    [Fact]
    public async Task NeverDisposedDatabase_IsDecidedWhenTheAssemblyFinishes()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        var tracker = new TestOutcomeTracker(keepAll: () => false, scope: () => Fake.Scope);
        var passing = Fake.Test("Passes");
        Fake.Start(passing);
        var dropped = await TestDatabases.CreateAsync(tracker, TestEngine.Postgres, "tracker leak pass", null);
        Fake.Finish(tracker, passing, failed: false);

        var failing = Fake.Test("Fails");
        Fake.Start(failing);
        var kept = await TestDatabases.CreateAsync(tracker, TestEngine.Postgres, "tracker leak fail", null);
        Fake.Finish(tracker, failing, failed: true);
        try
        {
            (await tracker.FinishAsync()).Should().BeEmpty();

            (await ExistsAsync(dropped)).Should().BeFalse();
            (await ExistsAsync(kept)).Should().BeTrue();
        }
        finally
        {
            await TestDatabaseDrop.DropAsync(TestEngine.Postgres, kept.MasterConnectionString, kept.Name);
        }
    }

    /// <summary>The runner prints only the type of a cleanup failure, so the log has to say which drop failed and why.</summary>
    [Fact]
    public async Task A_drop_that_fails_is_an_error_and_its_cause_is_logged()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        var tracker = new TestOutcomeTracker(keepAll: () => false, scope: () => Fake.Scope);
        var test = Fake.Test("Passes");
        Fake.Start(test);
        var db = await TestDatabases.CreateAsync(tracker, TestEngine.Postgres, "tracker drop", null);
        await db.ExecuteAsync($"ALTER DATABASE \"{db.Name}\" IS_TEMPLATE true"); // PostgreSQL refuses to drop a template
        try
        {
            await db.DisposeAsync();
            Fake.Finish(tracker, test, failed: false);

            (await tracker.FinishAsync()).Should().ContainSingle().Which.Message.Should().Contain(db.Name);

            using var log = new StreamReader(new FileStream(TestDatabaseLog.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            (await log.ReadToEndAsync()).Should().MatchRegex($"FAILED to drop Postgres database {db.Name} .*template");
        }
        finally
        {
            await using (var conn = new Npgsql.NpgsqlConnection(db.MasterConnectionString))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $"ALTER DATABASE \"{db.Name}\" IS_TEMPLATE false";
                await cmd.ExecuteNonQueryAsync();
            }
            await TestDatabaseDrop.DropAsync(TestEngine.Postgres, db.MasterConnectionString, db.Name);
        }
    }

    private static async Task<bool> ExistsAsync(TestDatabase db)
        => (await StaleDatabaseSweep.ListAsync(db.Engine, db.MasterConnectionString)).Any(d => d.Name == db.Name);

    /// <summary>Tests of two fake classes in one fake collection, and the messages xunit sends about them.</summary>
    private static class Fake
    {
        private const string Collection = "fake collection";
        private static readonly AsyncLocal<TestScope?> Current = new();

        public static TestScope Scope => Current.Value ?? TestScope.Assembly;

        public static TestScope Test(string method, string testClass = "FakeTests")
            => new(TestScopeKind.Test, Collection, testClass, $"{testClass}.{method}", method);

        public static void StartClass(TestScope test)
            => Current.Value = test with { Kind = TestScopeKind.Class, TestKey = null, DisplayName = test.ClassKey! };

        public static void Start(TestScope test) => Current.Value = test;

        /// <summary>Reports <paramref name="test"/>'s result and end, and returns the result as forwarded.</summary>
        public static IMessageSinkMessage Finish(TestOutcomeTracker tracker, TestScope test, bool failed, string output = "")
        {
            var result = tracker.Observe(failed
                ? TestFailed.FromException(new InvalidOperationException("boom"), "assembly", Collection, test.ClassKey, null, test.TestKey!, test.TestKey!, 0, output, null)
                : new TestPassed
                {
                    AssemblyUniqueID = "assembly", TestCollectionUniqueID = Collection, TestClassUniqueID = test.ClassKey, TestMethodUniqueID = null,
                    TestCaseUniqueID = test.TestKey!, TestUniqueID = test.TestKey!, ExecutionTime = 0, FinishTime = DateTimeOffset.UtcNow, Output = output, Warnings = null,
                });
            tracker.Observe(new TestFinished
            {
                AssemblyUniqueID = "assembly", TestCollectionUniqueID = Collection, TestClassUniqueID = test.ClassKey, TestMethodUniqueID = null,
                TestCaseUniqueID = test.TestKey!, TestUniqueID = test.TestKey!, ExecutionTime = 0, FinishTime = DateTimeOffset.UtcNow, Output = output, Warnings = null,
                Attachments = new Dictionary<string, TestAttachment>(),
            });
            return result;
        }
    }
}
