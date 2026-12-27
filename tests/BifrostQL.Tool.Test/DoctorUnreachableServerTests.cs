using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using BifrostQL.Tool.Commands;
using Xunit;

namespace BifrostQL.Tool.Test;

/// <summary>
/// A server that cannot be reached gets its own diagnosis. SqlClient reports a refused port and an
/// unknown host under other numbers than a timeout, and both used to get the generic advice.
/// </summary>
public sealed class DoctorUnreachableServerTests
{
    [Fact]
    public async Task RefusedPort_IsReportedAsAnUnreachableServer()
    {
        // Bound but not listening: the port is ours for the whole test and refuses every connection.
        using var refusing = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        refusing.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        await AssertUnreachable($"127.0.0.1,{((IPEndPoint)refusing.LocalEndPoint!).Port}");
    }

    [Fact]
    public Task UnknownHost_IsReportedAsAnUnreachableServer() => AssertUnreachable("no-such-host.invalid");

    private static async Task AssertUnreachable(string server)
    {
        var writer = new StringWriter();
        var config = ToolConfig.Parse(new[]
        {
            "doctor", "--json", "--connection-string",
            $"Server={server};Database=appdb;User Id=app;Password=unused;Connect Timeout=10;TrustServerCertificate=true",
        });

        await new CommandRouter().Register(new DoctorCommand())
            .ExecuteAsync(config, new OutputFormatter(writer, jsonMode: true, supportsAnsi: false))
            .WaitAsync(TimeSpan.FromSeconds(60));

        var titles = JsonDocument.Parse(writer.ToString()).RootElement.GetProperty("issues").EnumerateArray()
            .Select(i => i.GetProperty("title").GetString());
        Assert.Contains("Cannot Connect to Server", titles);
    }
}
