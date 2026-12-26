using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using FluentAssertions;
using NSubstitute;
using Xunit;

namespace BifrostQL.Core.Test.Resolvers;

/// <summary>
/// A pool hands out an idle connection without checking it. A write whose connection proves dead
/// while its transaction is being started begins once more on another one, before any of its work
/// has run. Once the work has started nothing is run again, so no write, hook or file can happen
/// twice. The real servers' side is in <c>DeadPooledConnectionWriteTests</c>.
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class WriteOnADeadPooledConnectionTests
{
    private readonly List<FakeConnection> _drawn = new();
    private readonly IDbConnFactory _factory = Substitute.For<IDbConnFactory>();
    private int _workRuns;

    [Theory]
    [InlineData("57P01")] // admin_shutdown: pg_terminate_backend, a restart
    [InlineData("08006")] // connection_failure
    [InlineData("57P05")] // idle_session_timeout: known only by the connection being closed
    [InlineData(null)]    // SqlClient and MySqlConnector report a dead link with no SQLSTATE
    public async Task A_connection_dead_at_BEGIN_is_replaced_once_and_the_work_runs_once(string? sqlState)
    {
        using var log = new ErrorSinkCapture();

        await WriteAsync(MySqlDialect.Instance,
            new FakeConnection { OnBegin = c => c.Die(new FakeDbException(sqlState)) },
            new FakeConnection());

        _workRuns.Should().Be(1);
        _drawn.Should().HaveCount(2);
        _drawn[0].WasDisposed.Should().BeTrue();
        _drawn[1].Committed.Should().BeTrue();
        _factory.Received(1).ClearPool(_drawn[0]);
        log.Warnings.Should().ContainSingle().Which.Should().Contain("new connection");
    }

    /// <summary>
    /// Npgsql sends BEGIN with the first command, so its BeginTransaction succeeds on a dead
    /// connection. The dialect's own statement makes the round trip, so the work never starts there.
    /// </summary>
    [Fact]
    public async Task On_PostgreSQL_the_connection_is_proved_before_the_work_starts()
    {
        await WriteAsync(PostgresDialect.Instance,
            new FakeConnection { OnExecute = c => c.Die(new FakeDbException("57P01")) },
            new FakeConnection());

        _workRuns.Should().Be(1);
        _drawn.Should().HaveCount(2);
        _drawn[1].Committed.Should().BeTrue();
        _drawn[1].Executed.Should().ContainSingle("one statement, in the write's own transaction");
    }

    [Fact]
    public async Task A_second_dead_connection_ends_the_write()
    {
        var act = () => WriteAsync(MySqlDialect.Instance,
            new FakeConnection { OnBegin = c => c.Die(new FakeDbException("57P01")) },
            new FakeConnection { OnBegin = c => c.Die(new FakeDbException("57P01")) },
            new FakeConnection());

        (await act.Should().ThrowAsync<BifrostExecutionError>()).Which.ErrorCode.Should().Be(BifrostExecutionError.DatabaseErrorCode);
        _drawn.Should().HaveCount(2).And.OnlyContain(c => c.WasDisposed);
        _workRuns.Should().Be(0);
    }

    [Fact]
    public async Task A_connection_that_breaks_inside_the_work_is_not_replaced()
    {
        var act = () => WriteAsync(PostgresDialect.Instance,
            work: conn => ((FakeConnection)conn).Die(new FakeDbException("57P01")),
            new FakeConnection(), new FakeConnection());

        await act.Should().ThrowAsync<BifrostExecutionError>();
        _workRuns.Should().Be(1, "a hook of the first run may already have acted outside the database");
        _drawn.Should().ContainSingle();
    }

    [Fact]
    public async Task A_connection_that_breaks_during_COMMIT_is_not_replaced()
    {
        var act = () => WriteAsync(PostgresDialect.Instance,
            new FakeConnection { OnCommit = c => c.Die(new FakeDbException("57P01")) }, new FakeConnection());

        await act.Should().ThrowAsync<BifrostExecutionError>();
        _workRuns.Should().Be(1, "the commit may have happened");
        _drawn.Should().ContainSingle();
    }

    [Theory]
    [InlineData("40001")]
    [InlineData("23505")]
    [InlineData("25006")]
    [InlineData(null)] // a driver error that says nothing, on a connection still open
    public async Task A_refusal_on_a_live_connection_is_not_retried(string? sqlState)
    {
        var act = () => WriteAsync(MySqlDialect.Instance,
            new FakeConnection { OnBegin = _ => throw new FakeDbException(sqlState) }, new FakeConnection());

        await act.Should().ThrowAsync<BifrostExecutionError>();
        _drawn.Should().ContainSingle();
        _workRuns.Should().Be(0);
    }

    public static readonly TheoryData<Exception> Timeouts = new()
    {
        new TimeoutException(),                              // Npgsql, MySqlConnector
        new System.ComponentModel.Win32Exception(258),       // SqlClient: WAIT_TIMEOUT
    };

    [Theory]
    [MemberData(nameof(Timeouts))]
    public async Task A_timeout_is_not_retried_even_when_the_driver_closed_the_connection(Exception timeout)
    {
        var act = () => WriteAsync(MySqlDialect.Instance,
            new FakeConnection { OnBegin = c => c.Die(new FakeDbException(null, timeout)) }, new FakeConnection());

        await act.Should().ThrowAsync<BifrostExecutionError>();
        _drawn.Should().ContainSingle("the server is slow, not gone: a second wait helps nobody");
    }

    [Fact]
    public async Task A_connection_that_cannot_be_opened_is_not_retried()
    {
        var act = () => WriteAsync(MySqlDialect.Instance,
            new FakeConnection { OnOpen = _ => throw new FakeDbException("57P03") }, new FakeConnection());

        await act.Should().ThrowAsync<BifrostExecutionError>();
        _drawn.Should().ContainSingle("the database is down now; that is no leftover of a past fault");
    }

    [Fact]
    public async Task A_cancelled_write_is_not_retried()
    {
        using var abort = new CancellationTokenSource();
        var act = () => WriteAsync(MySqlDialect.Instance, abort.Token,
            new FakeConnection
            {
                OnBegin = c =>
                {
                    abort.Cancel();
                    c.Die(new FakeDbException("57P01"));
                },
            }, new FakeConnection());

        await act.Should().ThrowAsync<Exception>();
        _drawn.Should().ContainSingle();
        _workRuns.Should().Be(0);
    }

    private Task WriteAsync(ISqlDialect dialect, params FakeConnection[] pool)
        => WriteAsync(dialect, _ => { }, CancellationToken.None, pool);

    private Task WriteAsync(ISqlDialect dialect, Action<DbConnection> work, params FakeConnection[] pool)
        => WriteAsync(dialect, work, CancellationToken.None, pool);

    private Task WriteAsync(ISqlDialect dialect, CancellationToken abort, params FakeConnection[] pool)
        => WriteAsync(dialect, _ => { }, abort, pool);

    private Task WriteAsync(ISqlDialect dialect, Action<DbConnection> work, CancellationToken abort, FakeConnection[] pool)
    {
        _factory.Dialect.Returns(dialect);
        _factory.GetConnection().Returns(_ =>
        {
            var next = pool[_drawn.Count];
            _drawn.Add(next);
            return next;
        });
        return MutationCommandExecutor.RunInTransactionAsync(_factory, (conn, _) =>
        {
            _workRuns++;
            work(conn);
            return Task.CompletedTask;
        }, abort);
    }

    private sealed class FakeDbException(string? sqlState, Exception? inner = null) : DbException("driver text", inner)
    {
        public override string? SqlState => sqlState;
    }

    /// <summary>A pooled connection that opens without a round trip and can die at any later step.</summary>
    private sealed class FakeConnection : DbConnection
    {
        private ConnectionState _state = ConnectionState.Closed;

        public Action<FakeConnection>? OnOpen { get; init; }
        public Action<FakeConnection>? OnBegin { get; init; }
        public Action<FakeConnection>? OnExecute { get; init; }
        public Action<FakeConnection>? OnCommit { get; init; }
        public List<string> Executed { get; } = new();
        public bool Committed { get; set; }
        public bool WasDisposed { get; private set; }

        /// <summary>Fails as a driver does on a dead link: the error, and the connection closed.</summary>
        [DoesNotReturn]
        public void Die(Exception error)
        {
            _state = ConnectionState.Closed;
            throw error;
        }

        [AllowNull] public override string ConnectionString { get; set; } = "";
        public override string Database => "";
        public override string DataSource => "";
        public override string ServerVersion => "";
        public override ConnectionState State => _state;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() => _state = ConnectionState.Closed;

        public override void Open()
        {
            OnOpen?.Invoke(this);
            _state = ConnectionState.Open;
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        {
            OnBegin?.Invoke(this);
            return new FakeTransaction(this);
        }

        protected override DbCommand CreateDbCommand()
        {
            var command = Substitute.For<DbCommand>();
            command.ExecuteNonQueryAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            {
                OnExecute?.Invoke(this);
                Executed.Add(command.CommandText);
                return Task.FromResult(-1);
            });
            return command;
        }

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            Close();
        }
    }

    private sealed class FakeTransaction(FakeConnection connection) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        protected override DbConnection DbConnection => connection;
        public override void Rollback() { }

        public override void Commit()
        {
            connection.OnCommit?.Invoke(connection);
            connection.Committed = true;
        }
    }
}
