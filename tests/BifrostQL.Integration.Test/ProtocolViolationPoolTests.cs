using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Npgsql;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A connection pooler in front of PostgreSQL may end its idle clients with <c>FATAL 08P01</c>.
/// Npgsql drops the whole pool on some fatal errors but not on this one, so every other pooled
/// connection is dead too when the first one shows it.
/// </summary>
[Collection(DeadPooledConnectionCollection.Name)]
public sealed class ProtocolViolationPoolTests
{
    private const int PooledConnections = 4;

    [SkippableTheory]
    [InlineData("""notes(insert: { id: 9, title: "new" })""")]
    [InlineData("""notes(upsert: { id: 9, title: "new" })""")]
    [InlineData("""notes(save: { id: 9, _op: insert, title: "new" })""")]
    [InlineData("""notes_batch(actions: [{ insert: { id: 9, title: "new" } }, { insert: { id: 10, title: "b" } }, { insert: { id: 11, title: "c" } }])""")]
    public async Task The_first_write_succeeds_when_every_pooled_connection_was_ended(string mutation)
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        var master = new NpgsqlConnectionStringBuilder(PostgresGraphQlHost.Master);
        await using var proxy = new EndingProxy(master.Host!, master.Port);
        var server = "";
        await using var host = await PostgresGraphQlHost.StartAsync(
            "protocol_violation", "CREATE TABLE notes (id INT PRIMARY KEY, title TEXT NOT NULL)",
            new[] { "*.notes { bulk-batch-threshold: 3 }" },
            serverConnection: b =>
            {
                b.Host = "127.0.0.1";
                b.Port = proxy.Port;
                b.SslMode = SslMode.Disable;
                b.GssEncryptionMode = GssEncryptionMode.Disable;
                server = b.ConnectionString;
            });
        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync("{ notes { data { id } } }"));
        var open = new List<NpgsqlConnection>();
        for (var i = 0; i < PooledConnections; i++)
        {
            var conn = new NpgsqlConnection(server);
            await conn.OpenAsync();
            open.Add(conn);
        }
        foreach (var conn in open)
            await conn.DisposeAsync();

        (await proxy.EndClientsAsync()).Should().BeGreaterThanOrEqualTo(PooledConnections, "the pool must hold what is ended");

        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync($"mutation {{ {mutation} }}"));
        (await host.CountAsync("SELECT count(*) FROM notes WHERE id = 9 AND title = 'new'")).Should().Be(1);
    }

    /// <summary>Forwards bytes both ways until told to end its clients as a pooler does.</summary>
    private sealed class EndingProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentDictionary<TcpClient, TcpClient> _links = new();
        private readonly string _host;
        private readonly int _port;
        private readonly Task _accepting;

        public EndingProxy(string host, int port)
        {
            (_host, _port) = (host, port);
            _listener.Start();
            _accepting = AcceptAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public async Task<int> EndClientsAsync()
        {
            var ended = 0;
            foreach (var client in _links.Keys)
            {
                if (!_links.TryRemove(client, out var server))
                    continue;
                await client.GetStream().WriteAsync(FatalProtocolViolation());
                client.Client.Shutdown(SocketShutdown.Send);
                server.Dispose();
                ended++;
            }
            return ended;
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            await _accepting;
            foreach (var (client, server) in _links)
            {
                client.Dispose();
                server.Dispose();
            }
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync();
                    var server = new TcpClient();
                    await server.ConnectAsync(_host, _port);
                    _links[client] = server;
                    _ = PumpAsync(client, server, client);
                    _ = PumpAsync(server, client, client);
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                // The listener was stopped.
            }
        }

        private async Task PumpAsync(TcpClient from, TcpClient to, TcpClient key)
        {
            try
            {
                await from.GetStream().CopyToAsync(to.GetStream());
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
            {
                // One side is gone, which ends the link below.
            }
            // A link EndClientsAsync took is ended by it: closing the client here could drop its FATAL.
            if (_links.TryRemove(key, out _))
            {
                from.Dispose();
                to.Dispose();
            }
        }

        private static byte[] FatalProtocolViolation()
        {
            var body = Encoding.ASCII.GetBytes("SFATAL\0VFATAL\0C08P01\0Mserver conn crashed?\0\0");
            var message = new byte[body.Length + 5];
            message[0] = (byte)'E';
            BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(1), body.Length + 4);
            body.CopyTo(message, 5);
            return message;
        }
    }
}
