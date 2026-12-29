using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// An equality filter on an encrypted column with a <c>blind-index</c> sibling finds its rows
/// through both GraphQL entry points: the HTTP mount and <see cref="IBifrostEngine"/>. Their
/// shared setup built its own query transformer without the host's key manager, so the
/// blind-index rewrite could not run and every such filter was refused as access denied.
/// Driven through the production registrar (<c>AddBifrostQL</c>), which composes the key manager.
/// </summary>
public sealed class BlindIndexGraphQlFilterTests : IAsyncLifetime
{
    private string _dbPath = null!;
    private IHost _host = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"blind-index-filter-{Guid.NewGuid():N}.db");
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE secrets (id INTEGER PRIMARY KEY, ssn TEXT NULL, ssn_bidx TEXT NULL);";
            await cmd.ExecuteNonQueryAsync();
        }

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Metadata:0"] = "main.secrets.ssn { encrypt: aes-256-gcm; key-ref: config:pii; blind-index: ssn_bidx }",
        }).Build();

        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddSingleton<IRootKeyProvider>(
                    new ConfigRootKeyProvider(RandomNumberGenerator.GetBytes(FieldCipher.KeySize)));
                services.AddSingleton<IDataEncryptionKeyStore>(new InMemoryDataEncryptionKeyStore());
                services.AddBifrostEngine();
                services.AddBifrostQL(o => o
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString($"Data Source={_dbPath}")
                    .BindProvider("sqlite"));
            });
            web.Configure(app => app.UseBifrostQL());
        }).StartAsync();
        _client = _host.GetTestClient();

        foreach (var ssn in new[] { "111-11-1111", "222-22-2222", "333-33-3333" })
            await PostAsync($"mutation {{ secrets(insert: {{ ssn: \"{ssn}\" }}) }}");
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
    }

    private async Task<JsonElement> PostAsync(string query)
    {
        var response = await _client.PostAsync("/graphql", new StringContent(
            JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json"));
        var text = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        doc.RootElement.TryGetProperty("errors", out _).Should().BeFalse(text);
        return doc.RootElement.GetProperty("data").Clone();
    }

    public static TheoryData<string, int[]> Filters => new()
    {
        { "{ _eq: \"222-22-2222\" }", new[] { 2 } },
        { "{ _in: [\"111-11-1111\", \"333-33-3333\"] }", new[] { 1, 3 } },
        { "{ _eq: \"999-99-9999\" }", Array.Empty<int>() },
    };

    private static string Read(string filter)
        => $"{{ secrets(filter: {{ ssn: {filter} }}, sort: [id_asc]) {{ data {{ id }} }} }}";

    private static int[] Ids(JsonElement data)
        => data.GetProperty("secrets").GetProperty("data").EnumerateArray()
            .Select(row => row.GetProperty("id").GetInt32()).ToArray();

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task HttpMount_FilterOnBlindIndexedColumn_FindsTheMatchingRows(string filter, int[] expected)
    {
        await AssertStoredEncryptedAsync();

        Ids(await PostAsync(Read(filter))).Should().Equal(expected);
    }

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task Engine_FilterOnBlindIndexedColumn_FindsTheMatchingRows(string filter, int[] expected)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var engine = scope.ServiceProvider.GetRequiredService<IBifrostEngine>();

        var result = await engine.ExecuteAsync(
            new BifrostRequest { Query = Read(filter), RequestServices = scope.ServiceProvider }, "/graphql");

        result.Errors.Should().BeEmpty();
        await using var body = new MemoryStream();
        await new GraphQLFrontend(scope.ServiceProvider.GetRequiredService<GraphQL.IGraphQLSerializer>())
            .SerializeAsync(body, result, CancellationToken.None);
        using var doc = JsonDocument.Parse(body.ToArray());
        Ids(doc.RootElement.GetProperty("data")).Should().Equal(expected);
    }

    /// <summary>The rows hold ciphertext, so a match can only have come through the blind index.</summary>
    private async Task AssertStoredEncryptedAsync()
    {
        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM secrets WHERE ssn NOT LIKE '%-%-%' AND length(ssn_bidx) = 64";
        Convert.ToInt32(await cmd.ExecuteScalarAsync()).Should().Be(3);
    }
}
