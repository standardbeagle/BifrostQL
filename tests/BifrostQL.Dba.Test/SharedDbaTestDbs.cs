using System.Collections.Concurrent;
using BifrostQL.Core.Model;
using Xunit;

namespace BifrostQL.Dba.Test;

/// <summary>
/// One seeded database per engine for a test class whose tests only read what was seeded: a class
/// fixture. Seeding costs seconds and the reads milliseconds. A test may add a table of its own;
/// one that changes or drops a seeded table, or counts what the server records about it, takes
/// its own <see cref="DbaTestDb.CreateAsync"/>.
/// </summary>
/// <typeparam name="T">What the tests need of it: the database, or a record that also holds its model.</typeparam>
public abstract class SharedDbaTestDbs<T> : IAsyncLifetime
{
    private readonly ConcurrentDictionary<BifrostDbProvider, Lazy<Task<T>>> _seeded = new();
    private readonly ConcurrentBag<DbaTestDb> _databases = [];

    // The class's flow, not the first test's: TestOutcomeTracker reads the scope from it, and a
    // database in a test's scope is dropped when that test ends.
    private readonly ExecutionContext _classScope = ExecutionContext.Capture()!;

    protected abstract string Purpose { get; }

    /// <summary>Adds the class's own tables and objects to the standard fixture.</summary>
    protected abstract Task<T> SeedAsync(DbaTestDb db);

    /// <summary>The engine's database, seeded by the first test that asks; skips when the engine is not configured.</summary>
    public Task<T> GetAsync(BifrostDbProvider engine)
    {
        Assert.SkipUnless(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? "" : DbaTestDb.NotConfiguredReason(engine));
        return _seeded.GetOrAdd(engine, e => new Lazy<Task<T>>(() => CreateInClassScope(e))).Value;
    }

    private Task<T> CreateInClassScope(BifrostDbProvider engine)
    {
        Task<T>? created = null;
        ExecutionContext.Run(_classScope, _ => created = CreateAsync(engine), null);
        return created!;
    }

    private async Task<T> CreateAsync(BifrostDbProvider engine)
    {
        var db = await DbaTestDb.CreateAsync(engine, Purpose);
        _databases.Add(db);
        return await SeedAsync(db);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var db in _databases)
            await db.DisposeAsync();
    }
}

/// <summary>The standard fixture and nothing more, one database per engine.</summary>
public sealed class StandardDbaTestDbs : SharedDbaTestDbs<DbaTestDb>
{
    protected override string Purpose => "dba-shared";

    protected override Task<DbaTestDb> SeedAsync(DbaTestDb db) => Task.FromResult(db);
}
