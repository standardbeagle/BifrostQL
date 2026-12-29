using Xunit;
using Xunit.Sdk;
using Xunit.v3;

namespace BifrostQL.TestDb;

/// <summary>What a test database's lifetime is bound to: the decision to keep or drop it asks
/// whether anything in this scope failed.</summary>
public enum TestScopeKind
{
    /// <summary>Created outside any test, class or collection (assembly-wide).</summary>
    Assembly,
    /// <summary>Created while a collection fixture was being built.</summary>
    Collection,
    /// <summary>Created while a class fixture was being built.</summary>
    Class,
    /// <summary>Created by one test: its class constructor, InitializeAsync or body.</summary>
    Test,
}

/// <summary>The scope a database was created in.</summary>
public sealed record TestScope(TestScopeKind Kind, string? CollectionKey, string? ClassKey, string? TestKey, string DisplayName)
{
    public static readonly TestScope Assembly = new(TestScopeKind.Assembly, null, null, null, "the test assembly");
}

/// <summary>
/// Knows which tests failed, and decides for each <see cref="TestDatabase"/> whether to keep it
/// (something in its scope failed, or <c>BIFROST_KEEP_TEST_DBS=1</c>) or drop it.
/// <para>
/// xunit gives fixtures no outcome, so <see cref="OutcomeTrackingTestFramework"/> routes every
/// execution message through <see cref="Observe"/>. Which collection, class or test a database
/// is created in comes from <see cref="TestContext.Current"/>, which xunit sets before it builds
/// their fixtures and instances. A class or collection fixture is disposed after every test in it
/// has reported, so its database is decided at dispose. A test's own database is disposed before
/// the test's result is queued, so its decision waits for that test's <see cref="ITestFinished"/>.
/// </para>
/// </summary>
public sealed class TestOutcomeTracker
{
    /// <summary>The tracker of the running test assembly, set by <see cref="OutcomeTrackingTestFramework"/>.</summary>
    public static TestOutcomeTracker? Active { get; internal set; }

    private readonly Func<TestScope> _scope;
    private readonly object _gate = new();
    private readonly HashSet<string> _failedTests = new(StringComparer.Ordinal);
    private readonly HashSet<string> _finishedTests = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failedClasses = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failedCollections = new(StringComparer.Ordinal);
    private readonly List<TestDatabase> _live = new();
    private readonly Dictionary<string, List<TestDatabase>> _awaitingResult = new(StringComparer.Ordinal);
    private readonly List<Task> _deferredDrops = new();
    private readonly List<Exception> _errors = new();
    private readonly Func<bool> _keepAll;
    private bool _anyFailure;

    public TestOutcomeTracker(Func<bool>? keepAll = null, Func<TestScope>? scope = null)
    {
        _scope = scope ?? RunningScope;
        _keepAll = keepAll ?? (() => Environment.GetEnvironmentVariable(TestDatabases.KeepVariable) == "1");
    }

    /// <summary>The scope of the code running now.</summary>
    public TestScope CurrentScope => _scope();

    private static TestScope RunningScope()
    {
        var context = TestContext.Current;
        if (context.TestCollection is not { } collection)
            return TestScope.Assembly;
        if (context.TestClass is not { } testClass)
            return new TestScope(TestScopeKind.Collection, collection.UniqueID, null, null, collection.TestCollectionDisplayName);
        return context.Test is { } test
            ? new TestScope(TestScopeKind.Test, collection.UniqueID, testClass.UniqueID, test.UniqueID, test.TestDisplayName)
            : new TestScope(TestScopeKind.Class, collection.UniqueID, testClass.UniqueID, null, testClass.TestClassName);
    }

    /// <summary>
    /// Records <paramref name="message"/> and returns the message to forward: a failed test's
    /// output gains the names of the databases kept for it.
    /// </summary>
    public IMessageSinkMessage Observe(IMessageSinkMessage message)
    {
        switch (message)
        {
            case ITestFailed m:
                RecordFailure(m, m.TestClassUniqueID, m.TestUniqueID);
                return WithKeptDatabases(m);
            case ITestCleanupFailure m:
                RecordFailure(m, m.TestClassUniqueID, m.TestUniqueID);
                break;
            // A test case's and a test method's clean-up failure is a class message too.
            case ITestClassMessage m and IErrorMetadata:
                RecordFailure(m, m.TestClassUniqueID, null);
                break;
            case ITestCollectionCleanupFailure m:
                RecordFailure(m, null, null);
                break;
            case IErrorMessage:
                lock (_gate) _anyFailure = true;
                break;
            case ITestFinished m:
                OnTestFinished(m.TestUniqueID);
                break;
        }
        return message;
    }

    internal void Register(TestDatabase database)
    {
        lock (_gate) _live.Add(database);
    }

    /// <summary>
    /// The database's owner is done with it. Drops it now when its scope passed, keeps it when
    /// something failed, or defers the decision until its test reports.
    /// </summary>
    internal async Task ReleaseAsync(TestDatabase database)
    {
        lock (_gate)
        {
            if (!_live.Remove(database))
                return;
            var test = database.Scope.TestKey;
            if (database.Scope.Kind == TestScopeKind.Test && test is not null && !_finishedTests.Contains(test))
            {
                if (!_awaitingResult.TryGetValue(test, out var list))
                    _awaitingResult[test] = list = new List<TestDatabase>();
                list.Add(database);
                return;
            }
        }
        if (ShouldKeep(database, out var reason))
        {
            Kept(database, reason);
            return;
        }
        await TestDatabaseDrop.DropAsync(database.Engine, database.MasterConnectionString, database.Name);
    }

    /// <summary>Errors that belong to no single test (sweep and deferred-drop failures).</summary>
    internal void ReportError(Exception error)
    {
        lock (_gate) _errors.Add(error);
    }

    /// <summary>
    /// End of the assembly: decides every database still undecided (never disposed, or waiting
    /// for a result that never came), waits for the deferred drops, and returns every error.
    /// </summary>
    public async Task<IReadOnlyList<Exception>> FinishAsync()
    {
        List<TestDatabase> undisposed;
        List<TestDatabase> orphaned;
        lock (_gate)
        {
            undisposed = _live.ToList();
            _live.Clear();
            orphaned = _awaitingResult.Values.SelectMany(l => l).ToList();
            _awaitingResult.Clear();
        }
        foreach (var database in orphaned)
            Kept(database, $"{database.Scope.DisplayName} never reported a result");
        foreach (var database in undisposed)
        {
            if (ShouldKeep(database, out var reason))
                Kept(database, reason + " (it was never disposed)");
            else
                Defer(database);
        }

        Task[] drops;
        lock (_gate) drops = _deferredDrops.ToArray();
        try
        {
            await Task.WhenAll(drops);
        }
        catch
        {
            // each failure is already in _errors
        }
        lock (_gate) return _errors.ToList();
    }

    private void OnTestFinished(string test)
    {
        List<TestDatabase>? waiting;
        lock (_gate)
        {
            _finishedTests.Add(test);
            _awaitingResult.Remove(test, out waiting);
        }
        if (waiting is null)
            return;
        foreach (var database in waiting)
        {
            if (ShouldKeep(database, out var reason))
                Kept(database, reason);
            else
                Defer(database);
        }
    }

    private void Defer(TestDatabase database)
    {
        // ITestFinished is queued on the test's own flow; the drop runs off it and
        // FinishAsync waits for it.
        var drop = Task.Run(async () =>
        {
            try
            {
                await TestDatabaseDrop.DropAsync(database.Engine, database.MasterConnectionString, database.Name);
            }
            catch (Exception error)
            {
                // The runner prints a cleanup failure's type only, so the log is where its cause is.
                TestDatabaseLog.Write($"FAILED to drop {database.Engine} database {database.Name} after {database.Scope.DisplayName} passed: {error.Message}");
                ReportError(new InvalidOperationException(
                    $"Dropping test database {database.Name} ({database.Engine}) after {database.Scope.DisplayName} passed failed.", error));
                throw;
            }
        });
        lock (_gate) _deferredDrops.Add(drop);
    }

    /// <summary>Whether <paramref name="database"/> must be kept, and why.</summary>
    public bool ShouldKeep(TestDatabase database, out string reason)
    {
        if (_keepAll())
        {
            reason = $"{TestDatabases.KeepVariable}=1";
            return true;
        }
        var scope = database.Scope;
        lock (_gate)
        {
            var failed = scope.Kind switch
            {
                TestScopeKind.Test => scope.TestKey is not null && _failedTests.Contains(scope.TestKey),
                TestScopeKind.Class => scope.ClassKey is not null && _failedClasses.Contains(scope.ClassKey),
                TestScopeKind.Collection => scope.CollectionKey is not null && _failedCollections.Contains(scope.CollectionKey),
                _ => _anyFailure,
            };
            reason = failed ? $"{scope.DisplayName} failed" : "";
            return failed;
        }
    }

    private void Kept(TestDatabase database, string reason)
        => TestDatabaseLog.Write($"kept {database.Engine} database {database.Name}: {reason}");

    private void RecordFailure(ITestCollectionMessage message, string? testClass, string? test)
    {
        lock (_gate)
        {
            _anyFailure = true;
            _failedCollections.Add(message.TestCollectionUniqueID);
            if (testClass is not null)
                _failedClasses.Add(testClass);
            if (test is not null)
                _failedTests.Add(test);
        }
    }

    private IMessageSinkMessage WithKeptDatabases(ITestFailed failed)
    {
        var test = failed.TestUniqueID;
        List<TestDatabase> covering;
        lock (_gate)
        {
            covering = _live
                .Concat(_awaitingResult.TryGetValue(test, out var waiting) ? waiting : Enumerable.Empty<TestDatabase>())
                .Where(db => db.Scope.Kind switch
                {
                    TestScopeKind.Test => db.Scope.TestKey == test,
                    TestScopeKind.Class => db.Scope.ClassKey == failed.TestClassUniqueID,
                    TestScopeKind.Collection => db.Scope.CollectionKey == failed.TestCollectionUniqueID,
                    _ => true,
                })
                .ToList();
        }
        if (covering.Count == 0)
            return failed;
        var note = "Test databases kept for debugging (dropped by a later run after "
            + $"{StaleDatabasePolicy.HardLimitVariable}, default 24h):"
            + string.Concat(covering.Select(db => $"{Environment.NewLine}  {db.Engine}: {db.Name}"));
        var output = string.IsNullOrEmpty(failed.Output) ? note + Environment.NewLine : failed.Output + Environment.NewLine + note + Environment.NewLine;
        return new TestFailed
        {
            AssemblyUniqueID = failed.AssemblyUniqueID,
            TestCollectionUniqueID = failed.TestCollectionUniqueID,
            TestClassUniqueID = failed.TestClassUniqueID,
            TestMethodUniqueID = failed.TestMethodUniqueID,
            TestCaseUniqueID = failed.TestCaseUniqueID,
            TestUniqueID = failed.TestUniqueID,
            Cause = failed.Cause,
            ExecutionTime = failed.ExecutionTime,
            FinishTime = failed.FinishTime,
            Output = output,
            Warnings = failed.Warnings,
            ExceptionTypes = failed.ExceptionTypes,
            Messages = failed.Messages,
            StackTraces = failed.StackTraces,
            ExceptionParentIndices = failed.ExceptionParentIndices,
        };
    }
}
