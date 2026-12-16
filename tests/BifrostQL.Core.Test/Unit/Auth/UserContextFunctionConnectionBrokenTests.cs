using System.Data.Common;
using BifrostQL.Core.Auth;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Auth;

/// <summary>
/// Which driver errors the user-context call retries once on a new connection
/// (<see cref="UserContextFunction.IsConnectionBroken"/>): a connection the server killed or a
/// link that dropped, never a statement the database refused.
/// </summary>
public sealed class UserContextFunctionConnectionBrokenTests
{
    private sealed class FakeDbException(string? sqlState, Exception? inner = null) : DbException("driver error", inner)
    {
        public override string? SqlState => sqlState;
    }

    [Theory]
    [InlineData("57P01")] // admin_shutdown: pg_terminate_backend, a restart
    [InlineData("57P02")] // crash_shutdown
    [InlineData("57P03")] // cannot_connect_now
    [InlineData("08006")] // connection_failure
    [InlineData("08003")] // connection_does_not_exist
    public void A_broken_connection_is_retried(string sqlState)
    {
        UserContextFunction.IsConnectionBroken(new FakeDbException(sqlState)).Should().BeTrue();
        UserContextFunction.IsConnectionBroken(new InvalidOperationException("wrapped", new FakeDbException(sqlState)))
            .Should().BeTrue("the chain is read, so a wrapper does not hide it");
    }

    [Fact]
    public void A_dead_socket_with_no_sqlstate_is_retried()
    {
        UserContextFunction.IsConnectionBroken(new FakeDbException(null, new IOException("Unable to read data")))
            .Should().BeTrue();
        UserContextFunction.IsConnectionBroken(new FakeDbException(null, new System.Net.Sockets.SocketException()))
            .Should().BeTrue();
    }

    [Theory]
    [InlineData("42883")] // undefined_function: a misconfiguration, not a passing fault
    [InlineData("57014")] // query_canceled
    [InlineData("40P01")] // deadlock_detected
    [InlineData("23505")]
    public void A_statement_the_database_refused_is_not_retried(string sqlState)
    {
        UserContextFunction.IsConnectionBroken(new FakeDbException(sqlState)).Should().BeFalse();
    }

    [Fact]
    public void Nothing_but_a_driver_error_is_retried()
    {
        UserContextFunction.IsConnectionBroken(new IOException("no driver")).Should().BeFalse();
        UserContextFunction.IsConnectionBroken(new TimeoutException()).Should().BeFalse();
        UserContextFunction.IsConnectionBroken(null).Should().BeFalse();
    }
}
