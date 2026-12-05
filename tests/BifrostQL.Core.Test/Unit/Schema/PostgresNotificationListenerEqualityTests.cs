using BifrostQL.Ngsql;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Schema;

/// <summary>
/// The schema reload listener keeps a running LISTEN across a reload only when the reloaded
/// model's listener equals the running one. Every load builds a new connection factory, and with
/// it a new <see cref="PostgresNotificationListener"/>, so equality is by connection string: the
/// same database keeps the listen, another database (a desktop connection switch) restarts it.
/// </summary>
public sealed class PostgresNotificationListenerEqualityTests
{
    private const string DatabaseA = "Host=localhost;Database=a;Username=u;Password=p";
    private const string DatabaseB = "Host=localhost;Database=b;Username=u;Password=p";

    [Fact]
    public void Listeners_built_for_the_same_database_are_equal()
    {
        var first = new PostgresDbConnFactory(DatabaseA).NotificationListener;
        var second = new PostgresDbConnFactory(DatabaseA).NotificationListener;

        first.Should().NotBeSameAs(second);
        first!.Equals(second).Should().BeTrue();
        first.GetHashCode().Should().Be(second!.GetHashCode());
    }

    [Fact]
    public void Listeners_for_different_databases_are_not_equal()
    {
        var a = new PostgresDbConnFactory(DatabaseA).NotificationListener;
        var b = new PostgresDbConnFactory(DatabaseB).NotificationListener;

        a!.Equals(b).Should().BeFalse();
    }
}
