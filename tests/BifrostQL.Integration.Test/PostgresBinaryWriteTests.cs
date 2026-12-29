using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A binary column travels as base64 (server validation measures a bytea value by its decoded
/// base64 length). The write bound the base64 text itself, and PostgreSQL stored the text's ASCII
/// as the bytea value: writing "AP8=" (bytes 00 FF) stored 41 50 38 3D, with no error. Found by
/// the TypeMuseum scenario.
/// </summary>
public sealed class PostgresBinaryWriteTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE TABLE exhibits (id INT PRIMARY KEY, blob BYTEA NULL, name TEXT NULL);
        INSERT INTO exhibits (id, name) VALUES (2, 'later');
        """;

    private PostgresGraphQlHost? _host;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("binary_write", Ddl, []);
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [Fact]
    public async Task Base64Input_StoresTheBytesItNames_OnInsertAndUpdate()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var everyByte = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();

        // A text column beside it keeps a base64-looking string as text.
        using (var insert = await _host!.PostAsync($$"""mutation { exhibits(insert: { id: 1, blob: "{{Convert.ToBase64String(everyByte)}}", name: "AP8=" }) }"""))
            PostgresGraphQlHost.AssertNoErrors(insert);
        using (var update = await _host.PostAsync("""mutation { exhibits(update: { id: 2, blob: "AP8=" }) }"""))
            PostgresGraphQlHost.AssertNoErrors(update);

        var rows = await _host.RowsAsync("SELECT id, encode(blob, 'hex') AS hex, name FROM exhibits ORDER BY id");
        rows[0]["hex"].Should().Be(Convert.ToHexString(everyByte).ToLowerInvariant());
        rows[0]["name"].Should().Be("AP8=");
        rows[1]["hex"].Should().Be("00ff");
    }

    [Fact]
    public async Task HexLiteralInput_StillStoresItsBytes()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        // Control: the \x hex form PostgreSQL reads (and BifrostQL's bytea read spells) is not
        // base64, so it still reaches the engine as text and is parsed there.
        using (var insert = await _host!.PostAsync("""mutation { exhibits(insert: { id: 3, blob: "\\x00ff" }) }"""))
            PostgresGraphQlHost.AssertNoErrors(insert);

        (await _host.RowsAsync("SELECT encode(blob, 'hex') AS hex FROM exhibits WHERE id = 3"))[0]["hex"].Should().Be("00ff");
    }
}
