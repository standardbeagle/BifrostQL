using System.Net;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.UI.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace BifrostQL.Dba.Test.PlanTests;

/// <summary>
/// The HTTP bridge mirror over one test database, as E2E and the desktop shell reach it: the
/// real <c>DbaBridgeHandlers</c> (statement guard, execute confirmation, classification) in front
/// of the real providers.
/// </summary>
public sealed class BridgeHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly HttpClient _client;

    private BridgeHost(WebApplication app, HttpClient client)
    {
        _app = app;
        _client = client;
    }

    public static async Task<BridgeHost> StartAsync(string connectionString, BifrostDbProvider engine)
    {
        var state = new ConnectionState();
        state.SetInitial(connectionString, engine);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        HttpBridgeEndpoint.Map(app, state);
        await app.StartAsync();
        return new BridgeHost(app, new HttpClient { BaseAddress = new Uri(app.Urls.Single()) });
    }

    public async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(string kind, object payload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/_bridge/{kind}")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Bifrost-Bridge", "1");
        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
