using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace BifrostQL.Integration.Test.Scenarios.HostileHospital;

/// <summary>A RESP2 reply: simple string, error, integer, bulk string (null = nil) or array.</summary>
internal sealed record RespReply(char Kind, string? Text, long Integer, IReadOnlyList<RespReply>? Items)
{
    public bool IsError => Kind == '-';
    public bool IsNil => (Kind == '$' && Text is null) || (Kind == '*' && Items is null);
    public override string ToString() => Kind switch
    {
        '*' => Items is null ? "(nil array)" : "[" + string.Join(", ", Items) + "]",
        ':' => Integer.ToString(CultureInfo.InvariantCulture),
        _ => Text ?? "(nil)",
    };
}

/// <summary>
/// A minimal raw RESP2 client over TLS: the wire a redis-cli or any Redis library speaks, with no
/// client-side command model in the way, so every reply byte the server sends is visible.
/// </summary>
internal sealed class RespTestClient : IAsyncDisposable
{
    private readonly TcpClient _tcp;
    private readonly SslStream _ssl;
    private readonly BufferedStream _in;

    private RespTestClient(TcpClient tcp, SslStream ssl)
    {
        _tcp = tcp;
        _ssl = ssl;
        _in = new BufferedStream(ssl);
    }

    public static async Task<RespTestClient> ConnectAsync(int port, string? user, string? password)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", port);
        var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        await ssl.AuthenticateAsClientAsync("localhost");
        var client = new RespTestClient(tcp, ssl);
        if (user is not null)
        {
            var auth = await client.SendAsync("AUTH", user, password!);
            if (auth.IsError)
                throw new InvalidOperationException("RESP AUTH failed: " + auth.Text);
        }
        return client;
    }

    public async Task<RespReply> SendAsync(params string[] args)
    {
        var sb = new StringBuilder();
        sb.Append('*').Append(args.Length).Append("\r\n");
        foreach (var arg in args)
        {
            var bytes = Encoding.UTF8.GetByteCount(arg);
            sb.Append('$').Append(bytes).Append("\r\n").Append(arg).Append("\r\n");
        }
        var payload = Encoding.UTF8.GetBytes(sb.ToString());
        await _ssl.WriteAsync(payload);
        await _ssl.FlushAsync();
        return await ReadAsync();
    }

    private async Task<RespReply> ReadAsync()
    {
        var line = await ReadLineAsync();
        var kind = line[0];
        var rest = line[1..];
        switch (kind)
        {
            case '+':
            case '-':
                return new RespReply(kind, rest, 0, null);
            case ':':
                return new RespReply(kind, null, long.Parse(rest, CultureInfo.InvariantCulture), null);
            case '$':
            {
                var length = int.Parse(rest, CultureInfo.InvariantCulture);
                if (length < 0) return new RespReply('$', null, 0, null);
                var buffer = new byte[length + 2];
                var read = 0;
                while (read < buffer.Length)
                {
                    var n = await _in.ReadAsync(buffer.AsMemory(read));
                    if (n == 0) throw new EndOfStreamException();
                    read += n;
                }
                return new RespReply('$', Encoding.UTF8.GetString(buffer, 0, length), 0, null);
            }
            case '*':
            {
                var count = int.Parse(rest, CultureInfo.InvariantCulture);
                if (count < 0) return new RespReply('*', null, 0, null);
                var items = new List<RespReply>(count);
                for (var i = 0; i < count; i++)
                    items.Add(await ReadAsync());
                return new RespReply('*', null, 0, items);
            }
            default:
                throw new InvalidOperationException($"unexpected RESP2 reply type '{kind}' in '{line}'");
        }
    }

    private async Task<string> ReadLineAsync()
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            var n = await _in.ReadAsync(one);
            if (n == 0) throw new EndOfStreamException("RESP connection closed");
            if (one[0] == '\n' && bytes.Count > 0 && bytes[^1] == '\r')
            {
                bytes.RemoveAt(bytes.Count - 1);
                return Encoding.UTF8.GetString(bytes.ToArray());
            }
            bytes.Add(one[0]);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _ssl.DisposeAsync();
        _tcp.Dispose();
    }
}
