using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using BifrostQL.UI.Web;
using FluentAssertions;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// Org Model and Membership Manager ship sample data only. Asking for their "Full
/// dataset" used to run the DDL, skip the missing seed and report "Quickstart database
/// created successfully" over an empty database. The endpoint now refuses a size the
/// schema has no seed for, before it creates anything.
/// </summary>
public sealed class QuickstartDataSizeTests : IAsyncLifetime
{
    private WebApplication? _app;
    private HttpClient _client = null!;
    private readonly ConnectionState _state = new();

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.MapConnectionEndpoints(_state);
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("org-model")]
    [InlineData("membership-manager")]
    public async Task FullDataset_ForASampleOnlySchema_IsRefusedBeforeAnythingIsCreated(string schema)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { schema, dataSize = "full" }), Encoding.UTF8, "application/json");
        var response = await _client.PostAsync("/api/database/create-quickstart", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString();
        error.Should().Be($"The {schema} quickstart has no full dataset. Choose: sample.");
        _state.Active.Should().BeNull();
    }

    [Fact]
    public void SeedSizes_FollowTheEmbeddedSeedFiles()
    {
        QuickstartSchemas.SeedSizesFor("org-model").Should().Equal("sample");
        QuickstartSchemas.SeedSizesFor("membership-manager").Should().Equal("sample");
        // Control: a schema that ships both sizes offers both.
        QuickstartSchemas.SeedSizesFor("blog").Should().Equal("sample", "full");
        foreach (var schema in QuickstartSchemas.SchemaNames)
            QuickstartSchemas.SeedSizesFor(schema).Should().Contain("sample", $"{schema} must at least ship sample data");
    }
}
