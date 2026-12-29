using FluentAssertions;
using Xunit;

namespace BifrostQL.Integration.Test.TestDatabaseInfrastructure;

/// <summary>
/// Under the real xunit runner, the registered <see cref="OutcomeTrackingTestFramework"/> gives
/// code the scope it runs in: a test body is in its test, a class fixture in its class and a
/// collection fixture in its collection. A database's keep/drop decision rests on this.
/// </summary>
[Collection(ScopeCollection.Name)]
public sealed class OutcomeTrackingFrameworkScopeTests : IClassFixture<OutcomeTrackingFrameworkScopeTests.ClassScopeProbe>, IAsyncLifetime
{
    private readonly ClassScopeProbe _classProbe;
    private readonly CollectionScopeProbe _collectionProbe;
    private TestScope? _initializeScope;

    public OutcomeTrackingFrameworkScopeTests(ClassScopeProbe classProbe, CollectionScopeProbe collectionProbe)
    {
        _classProbe = classProbe;
        _collectionProbe = collectionProbe;
    }

    public ValueTask InitializeAsync()
    {
        _initializeScope = TestOutcomeTracker.Active!.CurrentScope;
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public void TheFrameworkIsRegistered()
        => TestOutcomeTracker.Active.Should().NotBeNull("TestFramework.cs registers OutcomeTrackingTestFramework");

    [Fact]
    public async Task ATestBody_RunsInItsOwnTestScope()
    {
        await Task.Yield();
        var scope = TestOutcomeTracker.Active!.CurrentScope;

        scope.Kind.Should().Be(TestScopeKind.Test);
        scope.DisplayName.Should().Contain(nameof(ATestBody_RunsInItsOwnTestScope));
        scope.TestKey.Should().Be(TestContext.Current.Test!.UniqueID);
        scope.ClassKey.Should().Be(TestContext.Current.TestClass!.UniqueID);
        _initializeScope.Should().Be(scope, "IAsyncLifetime.InitializeAsync runs inside the test's scope");
    }

    [Fact]
    public void AClassFixture_IsBuiltInItsClassScope()
    {
        _classProbe.Scope.Kind.Should().Be(TestScopeKind.Class);
        _classProbe.Scope.ClassKey.Should().Be(TestOutcomeTracker.Active!.CurrentScope.ClassKey);
        _classProbe.Scope.TestKey.Should().BeNull();
    }

    [Fact]
    public void ACollectionFixture_IsBuiltInItsCollectionScope()
    {
        _collectionProbe.Scope.Kind.Should().Be(TestScopeKind.Collection);
        _collectionProbe.Scope.CollectionKey.Should().Be(TestOutcomeTracker.Active!.CurrentScope.CollectionKey);
        _collectionProbe.Scope.ClassKey.Should().BeNull();
    }

    public sealed class ClassScopeProbe
    {
        public TestScope Scope { get; } = TestOutcomeTracker.Active!.CurrentScope;
    }
}

public sealed class CollectionScopeProbe
{
    public TestScope Scope { get; } = TestOutcomeTracker.Active!.CurrentScope;
}

[CollectionDefinition(Name)]
public sealed class ScopeCollection : ICollectionFixture<CollectionScopeProbe>
{
    public const string Name = "OutcomeTrackingFrameworkScope";
}
