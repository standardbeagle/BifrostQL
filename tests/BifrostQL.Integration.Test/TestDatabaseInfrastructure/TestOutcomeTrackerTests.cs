using FluentAssertions;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace BifrostQL.Integration.Test.TestDatabaseInfrastructure;

/// <summary>
/// Keep-on-failure versus drop-on-success, driven through a <see cref="TestOutcomeTracker"/> the
/// way <see cref="OutcomeTrackingTestFramework"/> drives it: the runner's Starting messages set
/// the scope, a database is created and disposed inside it, and the result messages decide. Each
/// fact checks the server for the database afterwards.
/// </summary>
public sealed class TestOutcomeTrackerTests
{
    public static IEnumerable<object[]> Engines => Enum.GetValues<TestEngine>().Select(e => new object[] { e });

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task PassedTest_DropsItsDatabase_OnlyOnceTheTestHasFinished(TestEngine engine)
    {
        Skip.IfNot(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        var tracker = new TestOutcomeTracker(keepAll: () => false);
        var test = Fake.Test("Passes");
        Fake.Start(tracker, test);

        var db = await TestDatabases.CreateAsync(tracker, engine, "tracker pass", null);
        db.Scope.Kind.Should().Be(TestScopeKind.Test);
        await db.DisposeAsync();
        (await ExistsAsync(db)).Should().BeTrue("a test's own database is disposed before the test reports, so the drop waits");

        tracker.Observe(new TestPassed(test, 0, ""));
        tracker.Observe(new TestFinished(test, 0, ""));
        (await tracker.FinishAsync()).Should().BeEmpty();

        (await ExistsAsync(db)).Should().BeFalse();
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task FailedTest_KeepsItsDatabase_AndNamesItInTheFailureOutput(TestEngine engine)
    {
        Skip.IfNot(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        var tracker = new TestOutcomeTracker(keepAll: () => false);
        var test = Fake.Test("Fails");
        Fake.Start(tracker, test);

        var db = await TestDatabases.CreateAsync(tracker, engine, "tracker fail", null);
        try
        {
            await db.DisposeAsync();
            var forwarded = tracker.Observe(new TestFailed(test, 0, "own output", new InvalidOperationException("boom")));
            tracker.Observe(new TestFinished(test, 0, ""));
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

    [SkippableFact]
    public async Task ClassFixtureDatabase_IsKept_WhenAnyTestInTheClassFailed()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        var tracker = new TestOutcomeTracker(keepAll: () => false);
        var passing = Fake.Test("Passes");
        var failing = Fake.Test("Fails", passing.TestCase.TestMethod.TestClass);
        Fake.StartClass(tracker, passing.TestCase.TestMethod.TestClass);

        var db = await TestDatabases.CreateAsync(tracker, TestEngine.Postgres, "tracker class", null);
        try
        {
            db.Scope.Kind.Should().Be(TestScopeKind.Class);
            await Fake.Run(tracker, passing, failed: false);
            var forwarded = await Fake.Run(tracker, failing, failed: true);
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
    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task ClassFixtureDatabase_IsDroppedAtDispose_WhenEveryTestInTheClassPassed(TestEngine engine)
    {
        Skip.IfNot(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        var tracker = new TestOutcomeTracker(keepAll: () => false);
        var test = Fake.Test("Passes");
        Fake.StartClass(tracker, test.TestCase.TestMethod.TestClass);
        var db = await TestDatabases.CreateAsync(tracker, engine, "tracker class", null);
        await db.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY)"); // leaves a pooled connection on it
        await Fake.Run(tracker, test, failed: false);
        // A failure in another class of the same collection does not keep this class's database.
        await Fake.Run(tracker, Fake.Test("OtherClassFails", classType: typeof(OtherFakeTests)), failed: true);
        (await ExistsAsync(db)).Should().BeTrue();

        await db.DisposeAsync();

        (await ExistsAsync(db)).Should().BeFalse();
    }

    [SkippableFact]
    public async Task KeepVariable_KeepsAPassingTestsDatabase()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        var tracker = new TestOutcomeTracker(keepAll: () => true);
        var test = Fake.Test("Passes");
        Fake.Start(tracker, test);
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

    [SkippableFact]
    public async Task NeverDisposedDatabase_IsDecidedWhenTheAssemblyFinishes()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        var tracker = new TestOutcomeTracker(keepAll: () => false);
        var passing = Fake.Test("Passes");
        Fake.Start(tracker, passing);
        var dropped = await TestDatabases.CreateAsync(tracker, TestEngine.Postgres, "tracker leak pass", null);
        Fake.Finish(tracker, passing, failed: false);

        var failing = Fake.Test("Fails");
        Fake.Start(tracker, failing);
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
    [SkippableFact]
    public async Task A_drop_that_fails_is_an_error_and_its_cause_is_logged()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        var tracker = new TestOutcomeTracker(keepAll: () => false);
        var test = Fake.Test("Passes");
        Fake.Start(tracker, test);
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

    /// <summary>Real xunit test objects and messages for a fake class in a fake collection.</summary>
    private static class Fake
    {
        private static readonly ITestAssembly Assembly = new TestAssembly(Reflector.Wrap(typeof(Fake).Assembly));
        private static readonly ITestCollection Collection = new TestCollection(Assembly, null, "fake collection");

        public static ITest Test(string method, ITestClass? testClass = null, Type? classType = null)
        {
            testClass ??= new TestClass(Collection, Reflector.Wrap(classType ?? typeof(FakeTests)));
            var testMethod = new TestMethod(testClass, Reflector.Wrap(typeof(FakeTests).GetMethod(nameof(FakeTests.Method))!));
            var testCase = new XunitTestCase(new NullMessageSink(), TestMethodDisplay.ClassAndMethod, TestMethodDisplayOptions.None, testMethod);
            return new XunitTest(testCase, method);
        }

        public static void StartClass(TestOutcomeTracker tracker, ITestClass testClass)
        {
            tracker.Observe(new TestCollectionStarting(Array.Empty<ITestCase>(), testClass.TestCollection));
            tracker.Observe(new TestClassStarting(Array.Empty<ITestCase>(), testClass));
        }

        public static void Start(TestOutcomeTracker tracker, ITest test)
        {
            StartClass(tracker, test.TestCase.TestMethod.TestClass);
            tracker.Observe(new TestStarting(test));
        }

        public static void Finish(TestOutcomeTracker tracker, ITest test, bool failed)
        {
            tracker.Observe(failed ? new TestFailed(test, 0, "", new InvalidOperationException("boom")) : new TestPassed(test, 0, ""));
            tracker.Observe(new TestFinished(test, 0, ""));
        }

        /// <summary>Runs <paramref name="test"/> as a sibling flow (its scope does not leak out), returning the forwarded result.</summary>
        public static Task<IMessageSinkMessage> Run(TestOutcomeTracker tracker, ITest test, bool failed)
            => Task.Run(() =>
            {
                tracker.Observe(new TestStarting(test));
                var result = tracker.Observe(failed ? new TestFailed(test, 0, "", new InvalidOperationException("boom")) : new TestPassed(test, 0, ""));
                tracker.Observe(new TestFinished(test, 0, ""));
                return result;
            });
    }

    private sealed class FakeTests
    {
        public void Method() { }
    }

    private sealed class OtherFakeTests
    {
    }
}
