using BifrostQL.UI;
using FluentAssertions;
using System.Collections.ObjectModel;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// Unit tests for SshTunnelManager — tests the state machine, argument building,
/// WP-CLI JSON parsing, and port allocation without requiring an actual SSH server.
/// </summary>
public sealed class SshTunnelManagerTests : IAsyncLifetime
{
    private readonly SshTunnelManager _manager = new();

    [Fact]
    public void IsActive_InitiallyFalse()
    {
        _manager.IsActive.Should().BeFalse();
    }

    [Fact]
    public void LocalPort_InitiallyNull()
    {
        _manager.LocalPort.Should().BeNull();
    }

    [Fact]
    public void GetStatus_ReturnsInactiveInitially()
    {
        var status = _manager.GetStatus();
        status.Should().NotBeNull();
    }

    [Fact]
    public async Task StopAsync_WhenNotStarted_DoesNotThrow()
    {
        await _manager.StopAsync();
        _manager.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task StartAsync_WithInvalidHost_ThrowsWithMessage()
    {
        var config = new SshTunnelConfig(
            "nonexistent.invalid.host.example", 22, "user", null, "localhost", 5432);

        var act = () => _manager.StartAsync(config);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .Where(e => e.Message.Contains("SSH tunnel failed"));
    }

    // Another program can take the local port before ssh binds it. It answers a connection
    // to that port, so an ssh that never got anywhere was reported as a running tunnel.
    [Fact]
    public async Task StartAsync_WhenAnotherProgramListensOnThePort_DoesNotReportATunnel()
    {
        using var stranger = new TcpListener(IPAddress.Loopback, 0);
        stranger.Start();
        var port = ((IPEndPoint)stranger.LocalEndpoint).Port;
        await using var manager = new SshTunnelManager(() => port);
        var config = new SshTunnelConfig(
            "nonexistent.invalid.host.example", 22, "user", null, "localhost", 5432);

        var act = () => manager.StartAsync(config);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .Where(e => e.Message.Contains("SSH tunnel failed") && !e.Message.Contains("debug1"));
        manager.IsActive.Should().BeFalse();
        manager.LocalPort.Should().BeNull();
    }

    // The lines are what OpenSSH 10.2 writes; only the first two come after the bind.
    [Theory]
    [InlineData("debug1: Entering interactive session.", true)]
    [InlineData("debug1: mux_client_request_session: master session id: 3", true)]
    [InlineData("debug1: Local forwarding listening on 127.0.0.1 port 22922.", false)]
    [InlineData("bind [127.0.0.1]:22922: Address already in use", false)]
    [InlineData("Authenticated to 127.0.0.1 ([127.0.0.1]:22922) using \"publickey\".", false)]
    public void IsForwardUp_OnlyAfterSshHasBoundThePort(string line, bool up)
    {
        SshTunnelManager.IsForwardUp(line).Should().Be(up);
    }

    [Fact]
    public async Task StartAsync_WithBadPort_ThrowsWithMessage()
    {
        var config = new SshTunnelConfig(
            "localhost", 99999, "user", null, "localhost", 5432);

        var act = () => _manager.StartAsync(config);

        await act.Should().ThrowAsync<InvalidOperationException>();
        _manager.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task DiscoverWordPressAsync_WithInvalidHost_Throws()
    {
        var sshConfig = new SshTunnelConfig(
            "nonexistent.invalid.host.example", 22, "user", null, "localhost", 3306);
        var wpConfig = new WpDiscoverConfig(null, null);

        var act = () => _manager.DiscoverWordPressAsync(sshConfig, wpConfig);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public void AddSshTunnelArguments_PreservesIdentityFileWithSpacesAsSingleArgument()
    {
        var config = new SshTunnelConfig(
            "db.example.com", 2222, "deploy", "/home/me/.ssh/key with spaces.pem", "127.0.0.1", 5432);
        var args = new Collection<string>();
        var method = typeof(SshTunnelManager).GetMethod("AddSshTunnelArguments",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

        method.Should().NotBeNull();
        method!.Invoke(null, [args, config, 15432]);

        args.Should().ContainInOrder("-i", "/home/me/.ssh/key with spaces.pem");
        args.Should().Contain("127.0.0.1:15432:127.0.0.1:5432");
        args.Should().Contain("deploy@db.example.com");
    }

    [Fact]
    public void ShellEscape_EscapesSingleQuotes()
    {
        var method = typeof(SshTunnelManager).GetMethod("ShellEscape",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

        method.Should().NotBeNull();
        var escaped = (string)method!.Invoke(null, ["wp'cli"])!;

        escaped.Should().Be("'wp'\\''cli'");
    }

    [Fact]
    public async Task DisposeAsync_WhenNotStarted_DoesNotThrow()
    {
        await using var manager = new SshTunnelManager();
        await manager.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_CalledTwice_DoesNotThrow()
    {
        var manager = new SshTunnelManager();
        await manager.DisposeAsync();
        var act = async () => await manager.DisposeAsync();
        await act.Should().NotThrowAsync();
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await _manager.DisposeAsync();
}

/// <summary>
/// Tests for WP-CLI JSON parsing logic via reflection.
/// Exercises the ParseWpConfigOutput private method indirectly through DiscoverWordPressAsync
/// error paths, and directly tests expected JSON structures.
/// </summary>
public sealed class WpConfigParsingTests
{
    [Fact]
    public void ParseWpConfig_ValidJson_ExtractsCredentials()
    {
        // Test the JSON format wp-cli returns
        var json = """
        [
            {"name": "DB_NAME", "value": "wordpress_db"},
            {"name": "DB_USER", "value": "wp_user"},
            {"name": "DB_PASSWORD", "value": "s3cret"},
            {"name": "DB_HOST", "value": "localhost"},
            {"name": "DB_CHARSET", "value": "utf8mb4"},
            {"name": "table_prefix", "value": "wp_"}
        ]
        """;

        var method = typeof(SshTunnelManager).GetMethod("ParseWpConfigOutput",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        method.Should().NotBeNull("ParseWpConfigOutput should exist as a private static method");

        var result = (WpCredentials)method!.Invoke(null, [json])!;
        result.DbName.Should().Be("wordpress_db");
        result.DbUser.Should().Be("wp_user");
        result.DbPassword.Should().Be("s3cret");
        result.DbHost.Should().Be("localhost");
    }

    [Fact]
    public void ParseWpConfig_WithHostPort_ExtractsFullHost()
    {
        var json = """
        [
            {"name": "DB_NAME", "value": "wp"},
            {"name": "DB_USER", "value": "root"},
            {"name": "DB_PASSWORD", "value": "pass"},
            {"name": "DB_HOST", "value": "db.server.com:3307"}
        ]
        """;

        var method = typeof(SshTunnelManager).GetMethod("ParseWpConfigOutput",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

        var result = (WpCredentials)method.Invoke(null, [json])!;
        result.DbHost.Should().Be("db.server.com:3307");
    }

    [Fact]
    public void ParseWpConfig_MissingDbName_Throws()
    {
        var json = """
        [
            {"name": "DB_USER", "value": "root"},
            {"name": "DB_PASSWORD", "value": "pass"},
            {"name": "DB_HOST", "value": "localhost"}
        ]
        """;

        var method = typeof(SshTunnelManager).GetMethod("ParseWpConfigOutput",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

        var act = () => method.Invoke(null, [json]);
        act.Should().Throw<System.Reflection.TargetInvocationException>()
            .WithInnerException<InvalidOperationException>()
            .WithMessage("*DB_NAME*");
    }

    [Fact]
    public void ParseWpConfig_EmptyPassword_ReturnsEmptyString()
    {
        var json = """
        [
            {"name": "DB_NAME", "value": "wp"},
            {"name": "DB_USER", "value": "root"},
            {"name": "DB_PASSWORD", "value": ""},
            {"name": "DB_HOST", "value": "localhost"}
        ]
        """;

        var method = typeof(SshTunnelManager).GetMethod("ParseWpConfigOutput",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

        var result = (WpCredentials)method.Invoke(null, [json])!;
        result.DbPassword.Should().BeEmpty();
    }

    [Fact]
    public void ParseWpConfig_MissingHost_DefaultsToLocalhost()
    {
        var json = """
        [
            {"name": "DB_NAME", "value": "wp"},
            {"name": "DB_USER", "value": "root"},
            {"name": "DB_PASSWORD", "value": "pass"}
        ]
        """;

        var method = typeof(SshTunnelManager).GetMethod("ParseWpConfigOutput",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

        var result = (WpCredentials)method.Invoke(null, [json])!;
        result.DbHost.Should().Be("localhost");
    }

    [Fact]
    public void ParseWpConfig_InvalidJson_Throws()
    {
        var method = typeof(SshTunnelManager).GetMethod("ParseWpConfigOutput",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

        var act = () => method.Invoke(null, ["not json at all"]);
        act.Should().Throw<System.Reflection.TargetInvocationException>();
    }

    [Fact]
    public void ParseWpConfig_NotArray_Throws()
    {
        var method = typeof(SshTunnelManager).GetMethod("ParseWpConfigOutput",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

        var act = () => method.Invoke(null, ["""{"name": "DB_NAME"}"""]);
        act.Should().Throw<System.Reflection.TargetInvocationException>()
            .WithInnerException<InvalidOperationException>()
            .WithMessage("*format*");
    }

    // wp config list output carries DB_PASSWORD. A PHP notice after the array
    // (or before it) makes it unparseable, and the parse errors used to echo the
    // first 100/200 characters of that output, password and all, into a message
    // that /api/vault/connect returned to the renderer.
    [Theory]
    [InlineData("""[{"name":"DB_PASSWORD","value":"hunter2"},{"name":"DB_NAME","value":"wp"}] PHP Notice: x""")]
    [InlineData("""PHP Notice: x [{"name":"DB_PASSWORD","value":"hunter2"}]""")]
    public void ParseWpConfig_UnparseableOutput_NeverEchoesIt(string output)
    {
        var method = typeof(SshTunnelManager).GetMethod("ParseWpConfigOutput",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

        var act = () => method.Invoke(null, [output]);

        var thrown = act.Should().Throw<System.Reflection.TargetInvocationException>().Which.InnerException;
        thrown.Should().BeOfType<InvalidOperationException>();
        thrown!.Message.Should().Contain("WP-CLI").And.NotContain("hunter2").And.NotContain("DB_PASSWORD");
    }
}
