using System.Diagnostics;
using System.Collections.ObjectModel;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace BifrostQL.UI;

public record SshTunnelConfig(
    string SshHost,
    int SshPort,
    string SshUsername,
    string? IdentityFile,
    string RemoteHost,
    int RemotePort);

public record WpDiscoverConfig(string? WpPath, string? WpRoot);

public record WpCredentials(string DbName, string DbUser, string DbPassword, string DbHost);

/// <summary>
/// The one SSH tunnel vault connect drives. Its owner is the process boundary
/// (an <c>ssh</c> child process), so vault-connect tests substitute it.
/// </summary>
public interface ISshTunnel
{
    /// <summary>Starts a tunnel (stopping any previous one) and returns its local port.</summary>
    Task<int> StartAsync(SshTunnelConfig config, CancellationToken ct = default);
    /// <summary>Stops the tunnel; a no-op when none is running.</summary>
    Task StopAsync();
    Task<WpCredentials> DiscoverWordPressAsync(SshTunnelConfig sshConfig, WpDiscoverConfig wpConfig, CancellationToken ct = default);
}

/// <summary>
/// Manages an SSH tunnel by spawning the system <c>ssh</c> binary with <c>-L</c> local port forwarding.
/// Uses the system SSH agent, config, and known_hosts automatically.
/// </summary>
public sealed class SshTunnelManager : ISshTunnel, IAsyncDisposable
{
    private Process? _process;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Func<int> _findFreePort;

    public SshTunnelManager() : this(FindFreePort) { }

    /// <summary>Lets a test choose the local port, for example one that is already taken.</summary>
    internal SshTunnelManager(Func<int> findFreePort) => _findFreePort = findFreePort;

    public bool IsActive => _process is { HasExited: false };
    public int? LocalPort { get; private set; }
    public string? SshHost { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>
    /// Starts an SSH tunnel. Finds a free local port, spawns ssh -L, and waits
    /// until that ssh reports that its forward is up.
    /// </summary>
    public async Task<int> StartAsync(SshTunnelConfig config, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            // Tear down any existing tunnel
            await StopInternalAsync();

            // FindFreePort picks a port by binding 0, then releases it before ssh -L
            // claims it — a TOCTOU window in which another process can grab the port.
            // ssh (ExitOnForwardFailure=yes) then exits with a bind/"Address already in
            // use" error. Since a fresh FindFreePort call almost always hands back a
            // different port, retry once on a detected port conflict before giving up.
            const int maxAttempts = 2;
            for (var attempt = 1; ; attempt++)
            {
                var localPort = _findFreePort();
                var psi = new ProcessStartInfo("ssh")
                {
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                AddSshTunnelArguments(psi.ArgumentList, config, localPort);

                _process = Process.Start(psi)
                    ?? throw new InvalidOperationException("Failed to start ssh process");

                var (ready, stderr) = await WaitForTunnelAsync(_process, ct);
                if (ready)
                {
                    LocalPort = localPort;
                    SshHost = config.SshHost;
                    LastError = null;
                    return localPort;
                }

                await StopInternalAsync();

                if (IsLocalPortConflict(stderr) && attempt < maxAttempts)
                {
                    // Local port was snatched between FindFreePort and ssh -L; try a
                    // fresh port. Only local-forward bind failures are retried — a
                    // genuine auth/host failure would just fail again more slowly.
                    continue;
                }

                LastError = IsLocalPortConflict(stderr)
                    ? $"Local port {localPort} was taken before the SSH tunnel could bind it " +
                      $"(retried {attempt} time(s)). Retry the connection. Detail: {stderr.Trim()}"
                    : string.IsNullOrWhiteSpace(stderr)
                        ? "SSH tunnel failed to start within timeout"
                        : stderr.Trim();
                throw new InvalidOperationException($"SSH tunnel failed: {LastError}");
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lock.WaitAsync();
        try
        {
            await StopInternalAsync();
        }
        finally
        {
            _lock.Release();
        }
    }

    public object GetStatus() => new
    {
        isActive = IsActive,
        localPort = LocalPort,
        sshHost = SshHost,
        error = LastError,
    };

    /// <summary>
    /// Discovers WordPress database credentials by running wp-cli over SSH.
    /// Does not require an active tunnel — opens its own SSH connection.
    /// </summary>
    public async Task<WpCredentials> DiscoverWordPressAsync(
        SshTunnelConfig sshConfig, WpDiscoverConfig wpConfig, CancellationToken ct = default)
    {
        var wpPath = ShellEscape(wpConfig.WpPath ?? "wp");
        var wpCmd = $"{wpPath} config list --fields=name,value --format=json";
        if (!string.IsNullOrWhiteSpace(wpConfig.WpRoot))
            wpCmd = $"{wpPath} --path={ShellEscape(wpConfig.WpRoot)} config list --fields=name,value --format=json";

        var (exitCode, stdout, stderr) = await RunSshCommandAsync(sshConfig, wpCmd, ct);

        if (exitCode != 0)
        {
            var msg = string.IsNullOrWhiteSpace(stderr) ? $"wp-cli exited with code {exitCode}" : stderr.Trim();
            throw new InvalidOperationException($"WP-CLI failed: {msg}");
        }

        return ParseWpConfigOutput(stdout);
    }

    private async Task<(int exitCode, string stdout, string stderr)> RunSshCommandAsync(
        SshTunnelConfig config, string command, CancellationToken ct)
    {
        var args = new List<string>
        {
            "-o", "BatchMode=yes",
            "-o", "StrictHostKeyChecking=accept-new",
            "-o", "ConnectTimeout=10",
            "-p", config.SshPort.ToString(),
        };

        if (!string.IsNullOrWhiteSpace(config.IdentityFile))
        {
            args.AddRange(new[] { "-i", config.IdentityFile });
        }

        args.Add($"{config.SshUsername}@{config.SshHost}");
        args.Add(command);

        var psi = new ProcessStartInfo("ssh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start ssh process");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        await proc.WaitForExitAsync(ct);

        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }

    private static WpCredentials ParseWpConfigOutput(string json)
    {
        // wp config list --format=json returns:
        // [{"name":"DB_NAME","value":"wp_db"},{"name":"DB_USER","value":"root"}, ...]
        
        // Trim whitespace and check for empty output
        var trimmed = json?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(trimmed))
            throw new InvalidOperationException("WP-CLI returned empty output");
        
        // Check if output starts with [ (expected JSON array). Anything else
        // is the wrong format even if it parses as JSON (e.g. a bare object).
        // Neither parse error quotes the output: it is `wp config list`, so it carries
        // DB_PASSWORD, and these messages reach the vault-connect response.
        if (!trimmed.StartsWith("["))
            throw new InvalidOperationException($"WP-CLI returned wrong format (expected a JSON array; got {trimmed.Length} characters starting with something else)");
        
        JsonElement entries;
        try
        {
            entries = JsonSerializer.Deserialize<JsonElement>(trimmed);
        }
        catch (JsonException ex)
        {
            // JsonException text names a position, never the value there.
            throw new InvalidOperationException($"Failed to parse WP-CLI JSON output ({trimmed.Length} characters): {ex.Message}");
        }
        
        if (entries.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Unexpected wp-cli output format: expected JSON array");

        string? dbName = null, dbUser = null, dbPassword = null, dbHost = null;

        foreach (var entry in entries.EnumerateArray())
        {
            var name = entry.GetProperty("name").GetString();
            var value = entry.GetProperty("value").GetString() ?? "";

            switch (name)
            {
                case "DB_NAME": dbName = value; break;
                case "DB_USER": dbUser = value; break;
                case "DB_PASSWORD": dbPassword = value; break;
                case "DB_HOST": dbHost = value; break;
            }
        }

        return new WpCredentials(
            DbName: dbName ?? throw new InvalidOperationException("DB_NAME not found in wp-cli output"),
            DbUser: dbUser ?? throw new InvalidOperationException("DB_USER not found in wp-cli output"),
            DbPassword: dbPassword ?? "",
            DbHost: dbHost ?? "localhost");
    }

    private static void AddSshTunnelArguments(Collection<string> args, SshTunnelConfig config, int localPort)
    {
        args.Add("-N");
        args.Add("-o");
        args.Add("BatchMode=yes");
        args.Add("-o");
        args.Add("StrictHostKeyChecking=accept-new");
        args.Add("-o");
        args.Add("ExitOnForwardFailure=yes");
        args.Add("-o");
        args.Add("LogLevel=DEBUG1"); // the level of the lines IsForwardUp reads
        args.Add("-o");
        args.Add("ServerAliveInterval=30");
        args.Add("-o");
        args.Add("ServerAliveCountMax=3");
        args.Add("-p");
        args.Add(config.SshPort.ToString());

        if (!string.IsNullOrWhiteSpace(config.IdentityFile))
        {
            args.Add("-i");
            args.Add(config.IdentityFile);
        }

        args.Add("-L");
        args.Add($"127.0.0.1:{localPort}:{config.RemoteHost}:{config.RemotePort}");
        args.Add($"{config.SshUsername}@{config.SshHost}");
    }

    private static int FindFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>
    /// Detects an ssh local-forward bind failure (the chosen local port was taken
    /// between <see cref="FindFreePort"/> and <c>ssh -L</c>). With
    /// ExitOnForwardFailure=yes, ssh emits messages like
    /// "bind [127.0.0.1]:PORT: Address already in use" / "cannot listen to port".
    /// </summary>
    private static bool IsLocalPortConflict(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return false;
        return stderr.Contains("Address already in use", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("cannot listen to port", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("bind: ", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Waits up to 6 seconds for this ssh to report its forward, and returns what ssh said
    /// besides debug lines. A connection to the local port would prove nothing: another
    /// program that took the port answers it too. ssh's stderr is read until ssh ends, so
    /// its debug output can't fill the pipe.
    /// </summary>
    private static async Task<(bool Ready, string Stderr)> WaitForTunnelAsync(Process ssh, CancellationToken ct)
    {
        var up = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderr = new StringBuilder();
        ssh.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null || up.Task.IsCompleted) return;
            if (IsForwardUp(e.Data))
                up.TrySetResult();
            else if (!e.Data.StartsWith("debug", StringComparison.Ordinal))
                lock (stderr) stderr.AppendLine(e.Data);
        };
        ssh.BeginErrorReadLine();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            // The exit wait ends after the last stderr line has been handled.
            await Task.WhenAny(up.Task, ssh.WaitForExitAsync(deadline.Token));
        }
        finally
        {
            await deadline.CancelAsync();
        }
        ct.ThrowIfCancellationRequested();

        lock (stderr)
            return (up.Task.IsCompleted && !ssh.HasExited, stderr.ToString());
    }

    /// <summary>
    /// True for the ssh debug line that follows a successful local forward: with
    /// ExitOnForwardFailure=yes, ssh ends before it when the bind fails. The second line is
    /// the one of an ssh that hands its forward to a running ControlMaster connection.
    /// "Local forwarding listening on" is no proof: ssh writes it before it binds.
    /// </summary>
    internal static bool IsForwardUp(string line) =>
        line.StartsWith("debug1:", StringComparison.Ordinal)
        && (line.Contains("Entering interactive session", StringComparison.Ordinal)
            || line.Contains("master session id:", StringComparison.Ordinal));

    private async Task StopInternalAsync()
    {
        if (_process is null) return;
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        catch { /* best effort */ }
        finally
        {
            _process.Dispose();
            _process = null;
            LocalPort = null;
            SshHost = null;
        }
    }

    private static string ShellEscape(string value)
    {
        // Single-quote escaping for shell arguments
        return "'" + value.Replace("'", "'\\''") + "'";
    }

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _lock.WaitAsync();
        try
        {
            await StopInternalAsync();
        }
        finally
        {
            _lock.Release();
            _lock.Dispose();
        }
    }
}
