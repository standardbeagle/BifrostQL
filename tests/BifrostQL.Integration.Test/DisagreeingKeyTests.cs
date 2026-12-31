using System.Text.Json;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// An update or delete whose <c>_primaryKey</c> and key fields name two rows is refused; one that says the
/// same key twice, however it is spelled, or says it once, is made.
/// </summary>
public abstract class DisagreeingKeyTests : IAsyncLifetime
{
    private const string Message =
        "The key in _primaryKey and the key fields in the input name different rows, so nothing was changed. " +
        "Send the key once, or the same values in both.";

    private readonly TestEngine? _engine;
    private OrdersHost _host = null!;

    protected DisagreeingKeyTests(TestEngine? engine) => _engine = engine;

    public async ValueTask InitializeAsync()
    {
        if (_engine is not { } engine || TestDatabases.IsConfigured(engine))
            _host = await OrdersHost.StartAsync(_engine, "disagreeing_key");
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
            await _host.DisposeAsync();
    }

    [Theory]
    [InlineData("""orders(update: { id: 1, status: "paid" }, _primaryKey: ["2"])""")]
    [InlineData("""orders(update: { id: 0, status: "paid" }, _primaryKey: ["2"])""")]
    [InlineData("""item_notes(delete: { id: 1 }, _primaryKey: ["2"])""")]
    [InlineData("""slots(update: { site: "us", bin: 1, slot: 1, quantity: 99 }, _primaryKey: ["us", "0", "1"])""")]
    [InlineData("""slots(delete: { site: "us", bin: 1, slot: 1 }, _primaryKey: ["eu", "1", "1"])""")]
    [InlineData("""slots(delete: { site: "us", bin: 1, slot: 1 }, _primaryKey: ["us", "1", "0"])""")]
    public async Task TwoKeys_AreRefused(string mutation)
    {
        Skip();
        var before = await _host.StoredAsync();

        using var answer = JsonDocument.Parse(await _host.AnswerAsync(mutation));

        var error = answer.RootElement.GetProperty("errors")[0];
        error.GetProperty("message").GetString().Should().Be(Message);
        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be("INVALID_VALUE");
        (await _host.StoredAsync()).Should().Be(before);
    }

    [Theory]
    [InlineData("""orders(update: { id: 1, status: "paid" }, _primaryKey: ["1"])""", "1", "SELECT id FROM orders WHERE status = 'paid'", "1")]
    [InlineData("""orders(update: { id: 1, status: "paid" }, _primaryKey: ["01"])""", "1", "SELECT id FROM orders WHERE status = 'paid'", "1")]
    [InlineData("""orders(update: { id: 0, status: "paid" }, _primaryKey: ["0"])""", "0", "SELECT id FROM orders WHERE status = 'paid'", "0")]
    [InlineData("""slots(update: { site: "us", bin: 1, slot: 0, quantity: 99 }, _primaryKey: ["us", "1", "0"])""", "1", "SELECT slot FROM slots WHERE quantity = 99", "0")]
    [InlineData("""slots(delete: { site: "us", bin: 1, slot: 0 }, _primaryKey: ["us", "1", "0"])""", "1", "SELECT slot FROM slots WHERE site = 'us' AND bin = 1", "1")]
    public async Task OneKeySentTwice_IsMade(string mutation, string answered, string sql, string row)
    {
        Skip();

        using var answer = JsonDocument.Parse(await _host.AnswerAsync(mutation));

        answer.RootElement.TryGetProperty("errors", out var errors).Should().BeFalse(errors.ToString());
        answer.RootElement.GetProperty("data").EnumerateObject().Single().Value.GetRawText().Should().Be(answered);
        (await _host.RowsAsync(sql)).Should().Equal(row);
    }

    private void Skip() => Assert.SkipWhen(_host is null, _engine is { } engine ? TestDatabases.NotConfiguredReason(engine) : "");
}

public sealed class SqliteDisagreeingKeyTests() : DisagreeingKeyTests(null);

public sealed class SqlServerDisagreeingKeyTests() : DisagreeingKeyTests(TestEngine.SqlServer);

public sealed class PostgresDisagreeingKeyTests() : DisagreeingKeyTests(TestEngine.Postgres);
