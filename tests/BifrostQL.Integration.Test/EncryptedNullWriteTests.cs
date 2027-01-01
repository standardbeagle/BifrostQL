using System.Text.Json;
using BifrostQL.Core.Crypto;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Integration.Test;

/// <summary>
/// An encrypted column and its <c>blind-index</c> column are written together: a value fills both and
/// a null empties both, whichever mutation form carries the write.
/// </summary>
public abstract class EncryptedNullWriteTestsBase : IAsyncLifetime
{
    protected static readonly string[] Ddl =
    {
        "CREATE TABLE people (id INT NOT NULL PRIMARY KEY, name VARCHAR(50) NOT NULL, ssn VARCHAR(400) NULL, ssn_bidx VARCHAR(100) NULL)",
    };

    protected static string[] Metadata(string schema) => new[]
    {
        // Two or more actions take the set-based path, one action the per-row path.
        $"{schema}.people {{ filtered-update: enabled; bulk-batch-threshold: 2 }}",
        $"{schema}.people.ssn {{ encrypt: aes-256-gcm; key-ref: config:pii; blind-index: ssn_bidx }}",
    };

    protected static void AddKeys(IServiceCollection services)
    {
        var rootKey = Enumerable.Range(1, FieldCipher.KeySize).Select(i => (byte)i).ToArray();
        services.AddSingleton<IRootKeyProvider>(new ConfigRootKeyProvider(rootKey));
        services.AddSingleton<IDataEncryptionKeyStore>(new InMemoryDataEncryptionKeyStore());
    }

    public abstract ValueTask InitializeAsync();
    public abstract ValueTask DisposeAsync();
    protected abstract void SkipUnlessConfigured();
    protected abstract Task<JsonDocument> PostAsync(string query);
    protected abstract Task<long> CountAsync(string where);

    private async Task WriteAsync(string arguments, string field = "people")
        => PostgresGraphQlHost.AssertNoErrors(await PostAsync($"mutation {{ {field}({arguments}) }}"));

    private async Task SeedAsync()
    {
        for (var id = 1; id <= 3; id++)
            await WriteAsync($$"""insert: { id: {{id}}, name: "p{{id}}", ssn: "000-00-000{{id}}" }""");
        (await CountAsync("ssn IS NOT NULL AND ssn_bidx IS NOT NULL")).Should().Be(3, "a value fills both columns");
    }

    [Theory]
    [InlineData("people", "update: { id: 1, ssn: null }")]
    [InlineData("people", "upsert: { id: 1, name: \"p1\", ssn: null }")]
    [InlineData("people", "sync: { id: 1, name: \"p1\", ssn: null }")]
    [InlineData("people", "save: { id: 1, name: \"p1\", ssn: null }")]
    [InlineData("people", "updateWhere: { set: { ssn: null }, where: { id: { _eq: 1 } } }")]
    [InlineData("people_batch", "actions: [{ update: { id: 1, ssn: null } }]")]
    public async Task Null_EmptiesBothColumns_OfTheWrittenRowOnly(string field, string arguments)
    {
        SkipUnlessConfigured();
        await SeedAsync();

        await WriteAsync(arguments, field);

        (await CountAsync("id = 1 AND ssn IS NULL AND ssn_bidx IS NULL")).Should().Be(1);
        (await CountAsync("id <> 1 AND ssn IS NOT NULL AND ssn_bidx IS NOT NULL")).Should().Be(2);
    }

    [Fact]
    public async Task SetBasedBatch_NullsAndValuesTogether_KeepEachRowsColumnsInStep()
    {
        SkipUnlessConfigured();
        await SeedAsync();

        await WriteAsync(
            """actions: [{ update: { id: 1, ssn: null } }, { update: { id: 2, ssn: "000-00-0009" } }, { update: { id: 3, ssn: null } }]""",
            "people_batch");

        (await CountAsync("id IN (1, 3) AND ssn IS NULL AND ssn_bidx IS NULL")).Should().Be(2);
        (await CountAsync("id = 2 AND ssn IS NOT NULL AND ssn_bidx IS NOT NULL")).Should().Be(1);
    }

    [Fact]
    public async Task Insert_WithNull_LeavesBothColumnsEmpty()
    {
        SkipUnlessConfigured();

        await WriteAsync("""insert: { id: 1, name: "p1", ssn: null }""");

        (await CountAsync("id = 1 AND ssn IS NULL AND ssn_bidx IS NULL")).Should().Be(1);
    }

    [Fact]
    public async Task Update_OfAnotherColumn_KeepsBothColumns()
    {
        SkipUnlessConfigured();
        await SeedAsync();

        await WriteAsync("""update: { id: 1, name: "renamed" }""");

        (await CountAsync("name = 'renamed' AND ssn IS NOT NULL AND ssn_bidx IS NOT NULL")).Should().Be(1);
    }
}

public sealed class PostgresEncryptedNullWriteTests : EncryptedNullWriteTestsBase
{
    private PostgresGraphQlHost? _host;

    public override async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("encrypted_null", string.Join(";", Ddl), Metadata("public"), AddKeys);
    }

    public override async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    protected override void SkipUnlessConfigured() => Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
    protected override Task<JsonDocument> PostAsync(string query) => _host!.PostAsync(query);
    protected override Task<long> CountAsync(string where) => _host!.CountAsync($"SELECT count(*) FROM people WHERE {where}");
}

public sealed class SqlServerEncryptedNullWriteTests : EncryptedNullWriteTestsBase
{
    private SqlServerGraphQlHost? _host;

    public override async ValueTask InitializeAsync()
    {
        if (!SqlServerGraphQlHost.IsConfigured) return;
        _host = await SqlServerGraphQlHost.StartAsync("encrypted_null", Ddl, Metadata("dbo"), services: AddKeys);
    }

    public override async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    protected override void SkipUnlessConfigured() => Assert.SkipWhen(_host is null, SqlServerGraphQlHost.SkipReason);
    protected override Task<JsonDocument> PostAsync(string query) => _host!.PostAsync(query);
    protected override async Task<long> CountAsync(string where)
        => Convert.ToInt64(await _host!.ScalarAsync($"SELECT COUNT(*) FROM people WHERE {where}"));
}

public sealed class MySqlEncryptedNullWriteTests : EncryptedNullWriteTestsBase
{
    private MySqlGraphQlHost? _host;

    public override async ValueTask InitializeAsync()
    {
        if (!MySqlGraphQlHost.IsConfigured) return;
        _host = await MySqlGraphQlHost.StartAsync("encrypted_null", Ddl, Metadata, AddKeys);
    }

    public override async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    protected override void SkipUnlessConfigured() => Assert.SkipWhen(_host is null, MySqlGraphQlHost.SkipReason);
    protected override Task<JsonDocument> PostAsync(string query) => _host!.PostAsync(query);
    protected override async Task<long> CountAsync(string where)
        => Convert.ToInt64(await _host!.ScalarAsync($"SELECT COUNT(*) FROM people WHERE {where}"));
}
