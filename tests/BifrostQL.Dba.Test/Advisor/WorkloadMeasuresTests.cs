using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Recording;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.Advisor;

/// <summary>
/// MySQL's statement history reports rows examined and "no index used" per run; a recording's
/// families carry them to the advisor (summed over the runs that reported them), and a family no
/// engine measured carries nulls rather than zeros.
/// </summary>
public sealed class WorkloadMeasuresTests
{
    [Fact]
    public void A_family_sums_rows_examined_over_its_measured_runs_and_keeps_no_index_used()
    {
        var fp = DbaFingerprint.Of("SELECT total FROM orders WHERE status = ?");
        var events = new[]
        {
            new DbaCapturedStatement(1, "t", "server", 900, "SELECT total FROM orders WHERE status = 'paid'", false, Fingerprint: fp, RowsExamined: 20_000, NoIndexUsed: true),
            new DbaCapturedStatement(2, "t", "server", 800, "SELECT total FROM orders WHERE status = 'open'", false, Fingerprint: fp, RowsExamined: 19_000, NoIndexUsed: false),
            new DbaCapturedStatement(3, "t", "console", 700, "SELECT total FROM orders WHERE status = 'open'", false, Fingerprint: fp),
            new DbaCapturedStatement(4, "t", "console", 100, "SELECT 1 FROM customers", false),
        };
        var recording = new DbaRecordingPollResponse(events, [], 4, DbaRecordingState.Stopped, DbaStopReason.User, 0, []);

        var families = DbaWorkloadSource.Group(recording);

        var orders = families.Single(f => f.Fingerprint == fp);
        orders.Executions.Should().Be(3);
        orders.RowsExamined.Should().Be(39_000);
        orders.SampledExecutions.Should().Be(2, "only two runs reported rows examined");
        orders.NoIndexUsed.Should().BeTrue("one run used no index");
        var unmeasured = families.Single(f => f.Fingerprint != fp);
        unmeasured.RowsExamined.Should().BeNull();
        unmeasured.NoIndexUsed.Should().BeNull();
        unmeasured.SampledExecutions.Should().Be(0);
    }
}
