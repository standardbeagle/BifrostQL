using System.Diagnostics;
using System.Net.Sockets;

namespace BifrostQL.TestDb;

/// <summary>
/// Brings up the docker-compose.test.yml databases a local test run needs, on demand. The fleet's runners stop a
/// service nobody is using (operator decision 2026-12-06: everything shuts down when active work is done), and
/// <c>restart: "no"</c> keeps a reboot from starting them for nobody, so a bare <c>dotnet test</c> (a worktrack
/// command step, fleet-run, an IDE) can no longer count on them being up. Before the first test of an assembly
/// that registers <see cref="OutcomeTrackingTestFramework"/>, every engine whose <c>BIFROST_TEST_*</c> string
/// points at this machine and does not answer is started with <c>docker compose up -d --wait</c>; one that answers
/// is left alone (an <c>up</c> could recreate it under another worktree's run), but the run waits until it takes a
/// login: docker opens the port as soon as the container starts, seconds before the server inside can answer.
/// <para>
/// Never in CI (<c>CI</c> or <c>GITHUB_ACTIONS</c> set: CI runs its own service containers) and never when
/// <c>BIFROST_TEST_SERVICES=off</c>. A failure to start is reported and the run goes on: the tests that need the
/// engine then fail or skip as they would with it down.
/// </para>
/// </summary>
public static class LocalTestServices
{
    public const string ComposeFile = "docker-compose.test.yml";
    public const string SwitchVariable = "BIFROST_TEST_SERVICES";

    /// <summary>The address of the S3-compatible store (<c>http://host:port</c>); its credentials are the compose file's.</summary>
    public const string MinioVariable = "BIFROST_TEST_MINIO";

    /// <summary>How long one <c>up --wait</c> may take: SQL Server's first start on a cold runner is the slowest.</summary>
    public static readonly TimeSpan UpTimeout = TimeSpan.FromMinutes(4);

    /// <summary>How long an engine whose port is open may take to accept a login.</summary>
    public static readonly TimeSpan ReadyTimeout = TimeSpan.FromMinutes(1);

    /// <summary>The compose service that serves <paramref name="engine"/> in <see cref="ComposeFile"/>.</summary>
    public static string ServiceOf(TestEngine engine) => engine switch
    {
        TestEngine.SqlServer => "sqlserver",
        TestEngine.Postgres => "postgres",
        TestEngine.MySql => "mysql",
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, null),
    };

    /// <summary>
    /// The compose services to start: one per engine, and the S3-compatible store, configured on a loopback address whose port does not answer
    /// (<paramref name="answers"/>). Empty in CI or when switched off.
    /// </summary>
    public static IReadOnlyList<string> Needed(Func<string, string?> environment, Func<int, bool> answers)
    {
        if (Off(environment)) return [];
        var services = LocalEngines(environment).Where(e => !answers(e.Port)).Select(e => ServiceOf(e.Engine)).ToList();
        if (Uri.TryCreate(environment(MinioVariable), UriKind.Absolute, out var minio) && minio.IsLoopback && !answers(minio.Port))
            services.Add("minio");
        return services;
    }

    /// <summary>The engines configured on this machine whose port is open, so nothing starts them. Empty in CI or when switched off.</summary>
    public static IReadOnlyList<TestEngine> AlreadyUp(Func<string, string?> environment, Func<int, bool> answers)
        => Off(environment) ? [] : LocalEngines(environment).Where(e => answers(e.Port)).Select(e => e.Engine).ToList();

    private static bool Off(Func<string, string?> environment)
        => environment("CI") is { Length: > 0 } || environment("GITHUB_ACTIONS") is { Length: > 0 }
            || string.Equals(environment(SwitchVariable), "off", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<(TestEngine Engine, int Port)> LocalEngines(Func<string, string?> environment)
    {
        foreach (var engine in Enum.GetValues<TestEngine>())
            if (environment(TestDatabases.EnvironmentVariable(engine)) is { Length: > 0 } cs && LoopbackPort(engine, cs) is { } port)
                yield return (engine, port);
    }

    /// <summary>
    /// Calls <paramref name="open"/> until it succeeds (null) or <paramref name="timeout"/> has passed (its last error).
    /// </summary>
    public static async Task<Exception?> WaitUntilOpensAsync(Func<Task> open, TimeSpan timeout, TimeSpan pause)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await open();
                return null;
            }
            catch (Exception error)
            {
                if (clock.Elapsed + pause >= timeout) return error;
            }
            await Task.Delay(pause);
        }
    }

    /// <summary>The port of a connection string whose server is this machine, or null for any other server.</summary>
    public static int? LoopbackPort(TestEngine engine, string connectionString)
    {
        string? host = null, port = null;
        foreach (var part in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part[..eq].Trim().ToLowerInvariant();
            var value = part[(eq + 1)..].Trim();
            if (key is "server" or "host" or "data source" or "address") host = value;
            else if (key == "port") port = value;
        }
        if (host is null) return null;
        if (host.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) host = host[4..];
        // SQL Server names its port after a comma: Server=127.0.0.1,51433.
        var comma = host.IndexOf(',');
        if (comma >= 0)
        {
            port ??= host[(comma + 1)..];
            host = host[..comma];
        }
        if (host is not ("127.0.0.1" or "localhost" or "::1" or "[::1]")) return null;
        var fallback = engine switch { TestEngine.SqlServer => 1433, TestEngine.Postgres => 5432, _ => 3306 };
        return port is null ? fallback : int.TryParse(port, out var p) ? p : null;
    }

    /// <summary>Whether something accepts a TCP connection on this machine's <paramref name="port"/> within a second.</summary>
    public static bool Answers(int port)
    {
        using var client = new TcpClient();
        try
        {
            return client.ConnectAsync("127.0.0.1", port).Wait(TimeSpan.FromSeconds(1)) && client.Connected;
        }
        catch (AggregateException)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>The <see cref="ComposeFile"/> at or above <paramref name="start"/>, or null.</summary>
    public static string? FindComposeFile(string start)
    {
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, ComposeFile);
            if (File.Exists(file)) return file;
        }
        return null;
    }

    private static readonly SemaphoreSlim Once = new(1, 1);
    private static bool _done;

    /// <summary>Starts what <see cref="Needed"/> names, once per process; each line it says goes to <paramref name="say"/>.</summary>
    public static async Task EnsureUpAsync(Action<string> say)
    {
        await Once.WaitAsync();
        try
        {
            if (_done) return;
            _done = true;
            // One look at each port decides both lists, so an engine is either started or waited for.
            var open = new Dictionary<int, bool>();
            bool Open(int port) => open.TryGetValue(port, out var known) ? known : open[port] = Answers(port);
            var services = Needed(Environment.GetEnvironmentVariable, Open);
            await Task.WhenAll(AlreadyUp(Environment.GetEnvironmentVariable, Open).Select(engine => WaitUntilReadyAsync(engine, say)));
            if (services.Count == 0) return;
            if (FindComposeFile(AppContext.BaseDirectory) is not { } file)
            {
                say($"BifrostQL.TestDb: {string.Join(", ", services)} not answering and no {ComposeFile} above {AppContext.BaseDirectory}; not started");
                return;
            }
            say($"BifrostQL.TestDb: starting {string.Join(", ", services)} ({file})");
            await StartAsync(services, args => RunAsync("docker", ["compose", "-f", file, .. args]), say);
        }
        finally
        {
            Once.Release();
        }
    }

    /// <summary>
    /// Starts each service on its own and waits until each is healthy. One <c>up</c> for all of them gives up on the
    /// rest when one cannot start (its port is taken, say), and the tests of a database nothing is wrong with then fail.
    /// The starts run one after another, because the first creates the network they share; the waits run together.
    /// </summary>
    public static async Task StartAsync(IReadOnlyList<string> services,
        Func<IReadOnlyList<string>, Task<(int Code, string Output)>> compose, Action<string> say)
    {
        var started = new List<string>();
        foreach (var service in services)
            if (Report(service, await compose(["up", "-d", service]), say))
                started.Add(service);
        await Task.WhenAll(started.Select(async service =>
        {
            if (Report(service, await compose(["up", "-d", "--wait", "--wait-timeout", ((int)UpTimeout.TotalSeconds).ToString(), service]), say))
                say($"BifrostQL.TestDb: {service} up");
        }));
    }

    private static bool Report(string service, (int Code, string Output) result, Action<string> say)
    {
        if (result.Code != 0)
            say($"BifrostQL.TestDb: docker compose up exited {result.Code}; the tests that need {service} will fail or skip: {result.Output}");
        return result.Code == 0;
    }

    private static async Task WaitUntilReadyAsync(TestEngine engine, Action<string> say)
    {
        var error = await WaitUntilOpensAsync(async () =>
        {
            await using var conn = TestDatabases.OpenMasterUnpooled(engine);
            await conn.OpenAsync();
        }, ReadyTimeout, TimeSpan.FromMilliseconds(250));
        if (error is not null)
            say($"BifrostQL.TestDb: {ServiceOf(engine)} has its port open but took no login for {ReadyTimeout.TotalSeconds:0} s: {error.Message}");
    }

    private static async Task<(int Code, string Output)> RunAsync(string program, IReadOnlyList<string> args)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        Process process;
        try
        {
            process = Process.Start(start)!;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            return (-1, $"{program}: {e.Message}");
        }
        using (process)
        {
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var deadline = new CancellationTokenSource(UpTimeout + TimeSpan.FromSeconds(30));
            try
            {
                await process.WaitForExitAsync(deadline.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                return (-1, $"timed out after {UpTimeout + TimeSpan.FromSeconds(30)}");
            }
            var text = (await stdout + await stderr).Trim();
            return (process.ExitCode, text.Length > 2000 ? text[^2000..] : text);
        }
    }
}
