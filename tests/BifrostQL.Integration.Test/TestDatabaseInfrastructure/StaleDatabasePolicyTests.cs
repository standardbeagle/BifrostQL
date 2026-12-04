using System.Diagnostics;
using BifrostQL.TestDb;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Integration.Test.TestDatabaseInfrastructure;

public sealed class StaleDatabasePolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
    private static readonly StaleDatabasePolicy Policy = new()
    {
        Grace = TimeSpan.FromMinutes(10),
        HardLimit = TimeSpan.FromHours(24),
        LegacyGrace = TimeSpan.FromMinutes(60),
    };

    private const int Pid = 4242;
    private static readonly Func<int, DateTime, bool> Alive = (_, _) => true;
    private static readonly Func<int, DateTime, bool> Dead = (_, _) => false;

    private static string Ours(TimeSpan age, string? host = null)
        => new TestDatabaseName(Now - age, host ?? TestDatabaseName.ThisHost, Pid, 1, "purpose").ToString();

    [Fact]
    public void LiveOwner_IsKept_UpToTheHardLimit()
    {
        Policy.Decide(Ours(TimeSpan.FromHours(23)), TestEngine.Postgres, Now, null, Alive).Drop.Should().BeFalse();
    }

    [Fact]
    public void DeadOwner_InsideTheGracePeriod_IsKept()
    {
        Policy.Decide(Ours(TimeSpan.FromMinutes(9)), TestEngine.Postgres, Now, null, Dead).Drop.Should().BeFalse();
    }

    [Fact]
    public void DeadOwner_PastTheGracePeriod_IsDropped()
    {
        Policy.Decide(Ours(TimeSpan.FromMinutes(10)), TestEngine.Postgres, Now, null, Dead).Drop.Should().BeTrue();
    }

    [Fact]
    public void LiveOwner_PastTheHardLimit_IsDropped()
    {
        Policy.Decide(Ours(TimeSpan.FromHours(24)), TestEngine.Postgres, Now, null, Alive).Drop.Should().BeTrue();
    }

    [Fact]
    public void AnotherMachine_IsJudgedOnlyByTheHardLimit()
    {
        var probed = false;
        bool Probe(int pid, DateTime created) { probed = true; return false; }

        Policy.Decide(Ours(TimeSpan.FromHours(2), host: "000000"), TestEngine.Postgres, Now, null, Probe).Drop.Should().BeFalse();
        probed.Should().BeFalse("a pid from another machine says nothing about a process here");
        Policy.Decide(Ours(TimeSpan.FromHours(25), host: "000000"), TestEngine.Postgres, Now, null, Probe).Drop.Should().BeTrue();
    }

    [Fact]
    public void TheProbe_GetsTheOwnerPidAndCreationTime()
    {
        (int Pid, DateTime Created)? asked = null;
        Policy.Decide(Ours(TimeSpan.FromMinutes(30)), TestEngine.Postgres, Now, null, (pid, created) => { asked = (pid, created); return true; });

        asked.Should().Be((Pid, Now - TimeSpan.FromMinutes(30)));
    }

    [Theory]
    [InlineData("bifrost_ci")]
    [InlineData("postgres")]
    [InlineData("master")]
    [InlineData("msdb")]
    [InlineData("information_schema")]
    [InlineData("someone_else_0123456789abcdef0123456789abcdef")]
    [InlineData("bft_not_a_real_name")]
    public void ForeignAndUnprefixedNames_AreNeverDropped(string name)
    {
        foreach (var engine in Enum.GetValues<TestEngine>())
            Policy.Decide(name, engine, Now, TimeSpan.FromDays(400), Dead).Drop.Should().BeFalse();
    }

    [Fact]
    public void Legacy_IsDroppedOnlyPastTheLegacyGrace_AndOnlyWhenTheServerKnowsItsAge()
    {
        const string legacy = "bifrost_test_0123456789abcdef0123456789abcdef";

        Policy.Decide(legacy, TestEngine.Postgres, Now, null, Dead).Drop.Should().BeFalse();
        Policy.Decide(legacy, TestEngine.Postgres, Now, TimeSpan.FromMinutes(59), Dead).Drop.Should().BeFalse();
        Policy.Decide(legacy, TestEngine.Postgres, Now, TimeSpan.FromMinutes(60), Dead).Drop.Should().BeTrue();
    }

    [Fact]
    public void IsOwnerAlive_ThisProcess_IsAlive()
        => StaleDatabasePolicy.IsOwnerAlive(Environment.ProcessId, DateTime.UtcNow).Should().BeTrue();

    [Fact]
    public void IsOwnerAlive_AProcessThatStartedAfterTheDatabase_IsAReusedPid()
    {
        var started = Process.GetCurrentProcess().StartTime.ToUniversalTime();
        StaleDatabasePolicy.IsOwnerAlive(Environment.ProcessId, started.AddHours(-1)).Should().BeFalse();
    }

    [Fact]
    public void IsOwnerAlive_NoSuchProcess_IsDead()
        => StaleDatabasePolicy.IsOwnerAlive(int.MaxValue, DateTime.UtcNow).Should().BeFalse();

    [Fact]
    public void FromEnvironment_DefaultsMatchTheDocumentedLimits()
    {
        // The variables are unset in the test environments; an override is read the same way.
        if (Environment.GetEnvironmentVariable(StaleDatabasePolicy.GraceVariable) is not null
            || Environment.GetEnvironmentVariable(StaleDatabasePolicy.HardLimitVariable) is not null
            || Environment.GetEnvironmentVariable(StaleDatabasePolicy.LegacyGraceVariable) is not null)
            return;
        var policy = StaleDatabasePolicy.FromEnvironment();
        policy.Grace.Should().Be(TimeSpan.FromMinutes(10));
        policy.HardLimit.Should().Be(TimeSpan.FromHours(24));
        policy.LegacyGrace.Should().Be(TimeSpan.FromMinutes(60));
    }
}
