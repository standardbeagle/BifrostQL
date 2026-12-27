using System.Text.RegularExpressions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// docker-compose.test.yml's health checks: each probe is a <c>docker exec</c> of a database client
/// inside the container, whatever the container is doing. At a 5-second interval they kept the
/// idle test databases busy (beagle-ab, 2026-12-04: bifrost-pg 10%, bifrost-mssql 11.6% and
/// bifrost-mysql 9% of a core, every one of them empty). Readiness comes from the start interval,
/// so the steady interval only bounds how late a dead container is reported.
/// </summary>
public sealed partial class TestContainerHealthCheckTests
{
    private static readonly string[] Services = ["sqlserver", "postgres", "mysql", "minio"];

    [Fact]
    public void Every_test_database_is_probed_every_30_seconds_once_healthy_and_every_second_while_starting()
    {
        var compose = File.ReadAllText(ComposeFile());

        foreach (var service in Services)
        {
            var health = HealthCheckOf(compose, service);
            Assert.True(Setting(health, "interval") == "30s", $"{service}'s health interval is {Setting(health, "interval")}, not 30s");
            Assert.True(Setting(health, "start_interval") == "1s", $"{service} has no 1s start_interval, so `up --wait` would wait a whole interval");
            Assert.NotNull(Setting(health, "start_period"));
        }
    }

    /// <summary>
    /// Every test database runs with a memory cap (swap included), a CPU cap and the label that names
    /// its owner: build3, 2026-12-21, had all three running with none.
    /// </summary>
    [Fact]
    public void Every_test_database_is_limited_and_labelled()
    {
        var compose = File.ReadAllText(ComposeFile());
        foreach (var service in Services)
        {
            var block = ServiceBlock().Matches(compose).First(m => m.Groups["name"].Value == service).Value;
            var mem = Regex.Match(block, @"(?m)^    mem_limit: *(\S+)\s*$");
            Assert.True(mem.Success, $"{service} has no mem_limit");
            Assert.Matches($@"(?m)^    memswap_limit: *{Regex.Escape(mem.Groups[1].Value)}\s*$", block);
            Assert.Matches(@"(?m)^    cpus: *\d+(\.\d+)?\s*$", block);
            Assert.Matches(@"(?m)^    labels:\n      shared-test-service: BifrostQL\s*$", block);
        }
    }

    /// <summary>
    /// The Performance pane's Postgres facts (tests/BifrostQL.Dba.Test) read pg_stat_statements,
    /// which loads only at server start: the local container preloads it.
    /// </summary>
    [Fact]
    public void Postgres_preloads_pg_stat_statements_for_the_performance_pane()
    {
        var compose = File.ReadAllText(ComposeFile());
        var postgres = ServiceBlock().Matches(compose).First(m => m.Groups["name"].Value == "postgres").Value;
        var command = Regex.Match(postgres, @"(?ms)^    command: >-\n(?<flags>(?:^      .*\n)+)");
        Assert.True(command.Success, "postgres has no folded command block");
        var flags = command.Groups["flags"].Value;
        Assert.Matches(@"(?m)^      -c shared_preload_libraries=pg_stat_statements$", flags);
        Assert.Matches(@"(?m)^      -c compute_query_id=on$", flags);
        Assert.Matches(@"(?m)^      -c track_io_timing=on$", flags);
    }

    /// <summary>The <c>healthcheck:</c> block of <paramref name="service"/>: its indented lines, up to the next key at its own level.</summary>
    private static string HealthCheckOf(string compose, string service)
    {
        var block = ServiceBlock().Matches(compose).FirstOrDefault(m => m.Groups["name"].Value == service)
            ?? throw new Xunit.Sdk.XunitException($"docker-compose.test.yml has no service {service}");
        var at = block.Value.IndexOf("    healthcheck:", StringComparison.Ordinal);
        Assert.True(at >= 0, $"{service} has no healthcheck");
        return block.Value[at..];
    }

    private static string? Setting(string health, string key) =>
        Regex.Match(health, $@"(?m)^      {key}: *(\S+)\s*$") is { Success: true } m ? m.Groups[1].Value : null;

    // A service is a two-space-indented key under services:, up to the next one or the end.
    [GeneratedRegex(@"(?ms)^  (?<name>[a-z]+):\n.*?(?=^  [a-z]+:\n|\z)")]
    private static partial Regex ServiceBlock();

    private static string ComposeFile()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "docker-compose.test.yml");
            if (File.Exists(path)) return path;
        }
        throw new Xunit.Sdk.XunitException($"no docker-compose.test.yml above {AppContext.BaseDirectory}");
    }
}
