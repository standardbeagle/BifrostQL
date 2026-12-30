using System.Net;
using System.Net.Sockets;
using BifrostQL.TestDb;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Integration.Test.TestDatabaseInfrastructure;

/// <summary>Which local databases a run starts on demand (<see cref="LocalTestServices"/>), without starting any.</summary>
public sealed class LocalTestServicesTests
{
    private const string SqlServer = "Server=127.0.0.1,51433;Database=master;User Id=sa;Password=x";
    private const string Postgres = "Host=127.0.0.1;Port=55440;Database=bifrost_ci;Username=postgres;Password=x";
    private const string MySql = "Server=localhost;Port=53306;Database=bifrost_ci;User Id=root;Password=x";

    private static Func<string, string?> Env(params (string Key, string Value)[] vars)
        => key => vars.FirstOrDefault(v => v.Key == key).Value;

    private static readonly (string, string)[] AllThree =
        [("BIFROST_TEST_SQLSERVER", SqlServer), ("BIFROST_TEST_POSTGRES", Postgres), ("BIFROST_TEST_MYSQL", MySql)];

    [Fact]
    public void Every_configured_loopback_engine_that_does_not_answer_is_started()
        => LocalTestServices.Needed(Env(AllThree), _ => false).Should().Equal("sqlserver", "postgres", "mysql");

    [Fact]
    public void An_engine_that_answers_is_left_alone()
        => LocalTestServices.Needed(Env(AllThree), port => port == 55440).Should().Equal("sqlserver", "mysql");

    [Fact]
    public void An_engine_that_answers_is_waited_for_and_no_other()
    {
        LocalTestServices.AlreadyUp(Env(AllThree), port => port == 55440).Should().Equal(TestEngine.Postgres);
        LocalTestServices.AlreadyUp(Env([.. AllThree, ("CI", "true")]), _ => true).Should().BeEmpty();
    }

    [Fact]
    public async Task The_wait_ends_at_the_first_login_that_works()
    {
        var tries = 0;
        var error = await LocalTestServices.WaitUntilOpensAsync(
            () => ++tries < 3 ? throw new IOException("starting") : Task.CompletedTask, TimeSpan.FromMinutes(5), TimeSpan.FromMilliseconds(1));
        error.Should().BeNull();
        tries.Should().Be(3);
    }

    [Fact]
    public async Task A_server_that_never_takes_a_login_ends_the_wait_with_its_error()
        => (await LocalTestServices.WaitUntilOpensAsync(() => throw new IOException("refused"), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5)))
            .Should().BeOfType<IOException>().Which.Message.Should().Be("refused");

    [Fact]
    public void The_s3_store_is_started_when_configured_on_this_machine_and_silent()
    {
        LocalTestServices.Needed(Env(("BIFROST_TEST_MINIO", "http://127.0.0.1:59000")), _ => false).Should().Equal("minio");
        LocalTestServices.Needed(Env(("BIFROST_TEST_MINIO", "http://127.0.0.1:59000")), port => port == 59000).Should().BeEmpty();
        LocalTestServices.Needed(Env(("BIFROST_TEST_MINIO", "http://store.example:59000")), _ => false).Should().BeEmpty();
    }

    [Fact]
    public void An_unconfigured_or_remote_engine_is_never_started()
        => LocalTestServices.Needed(Env(("BIFROST_TEST_POSTGRES", "Host=db.example;Port=55440")), _ => false).Should().BeEmpty();

    [Theory]
    [InlineData("CI", "true")]
    [InlineData("GITHUB_ACTIONS", "true")]
    [InlineData("BIFROST_TEST_SERVICES", "off")]
    public void Nothing_is_started_in_ci_or_when_switched_off(string key, string value)
        => LocalTestServices.Needed(Env([.. AllThree, (key, value)]), _ => false).Should().BeEmpty();

    [Theory]
    [InlineData(TestEngine.SqlServer, SqlServer, 51433)]
    [InlineData(TestEngine.SqlServer, "Data Source=tcp:localhost;User Id=sa", 1433)]
    [InlineData(TestEngine.Postgres, Postgres, 55440)]
    [InlineData(TestEngine.Postgres, "Host=localhost;Database=x", 5432)]
    [InlineData(TestEngine.MySql, MySql, 53306)]
    [InlineData(TestEngine.MySql, "Server=10.0.0.5;Port=3306", null)]
    public void The_port_is_read_from_each_engines_connection_string(TestEngine engine, string cs, int? port)
        => LocalTestServices.LoopbackPort(engine, cs).Should().Be(port);

    [Fact]
    public void A_listening_port_answers_and_a_closed_one_does_not()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        LocalTestServices.Answers(port).Should().BeTrue();
        listener.Stop();
        LocalTestServices.Answers(port).Should().BeFalse();
    }

    [Fact]
    public async Task A_service_that_cannot_start_does_not_keep_the_others_down()
    {
        // Docker's own behaviour: an `up` that names a service whose port is taken fails, and the
        // other services of that call are left stopped or not waited for.
        var healthy = new List<string>();
        var said = new List<string>();
        await LocalTestServices.StartAsync(["mysql", "postgres", "minio"], args =>
        {
            if (args.Contains("mysql"))
                return Task.FromResult((1, "failed to bind host port 127.0.0.1:53306/tcp: address already in use"));
            if (args.Contains("--wait"))
                lock (healthy) healthy.Add(args[^1]);
            return Task.FromResult((0, ""));
        }, line => { lock (said) said.Add(line); });

        healthy.Should().BeEquivalentTo("postgres", "minio");
        said.Should().ContainSingle(l => l.Contains("address already in use")).Which.Should().Contain("need mysql will fail");
    }

    [Fact]
    public void The_compose_file_is_found_above_the_test_binaries_and_declares_every_service_without_a_restart_policy()
    {
        var file = LocalTestServices.FindComposeFile(AppContext.BaseDirectory);
        file.Should().NotBeNull();
        var text = File.ReadAllText(file!);
        foreach (var engine in Enum.GetValues<TestEngine>())
            text.Should().Contain($"\n  {LocalTestServices.ServiceOf(engine)}:");
        text.Should().NotContain("restart: unless-stopped").And.NotContain("restart: always");
    }
}
