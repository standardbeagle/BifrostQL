using System.Text.Json;
using BifrostQL.UI.NativeBridge;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.UI.Web
{
    /// <summary>
    /// Maps the opt-in loopback HTTP transport for the desktop bridge
    /// (<c>--enable-http-bridge</c>). See <see cref="HttpBridgeHost"/> for why this is
    /// a testing affordance and not a product surface.
    ///
    /// <para>Two routes: <c>GET /_bridge</c> is the probe the client uses to decide
    /// whether the desktop-only panes are reachable, and <c>POST /_bridge/{kind}</c>
    /// invokes a handler with the request body as its payload.</para>
    /// </summary>
    public static class HttpBridgeEndpoint
    {
        /// <summary>Preflight-forcing header every bridge POST must carry.</summary>
        public const string BridgeHeaderName = "X-Bifrost-Bridge";
        public const string BridgeHeaderValue = "1";

        public static void Map(WebApplication app, ConnectionState state)
        {
            var logger = app.Services.GetService<ILoggerFactory>()?.CreateLogger("BifrostQL.UI.HttpBridge");
            var bridge = new HttpBridgeHost(logger);

            // The vault and save-file handlers are deliberately absent: they drive
            // native windows (credential prompts, the OS save dialog), which do not
            // exist headless — and the vault ones additionally mutate stored secrets.
            new RawSqlBridgeHandler(state, app.Services.GetService<BifrostQL.Dba.IDbaWorkloadSink>(), logger).Register(bridge);
            new VisualQueryBridgeHandlers(state, app.Services).Register(bridge);
            // The host's one DbaServices (BifrostUiWebHost), so both transports share recordings,
            // preview tokens and the capability cache; a bare test app gets its own.
            var dba = app.Services.GetService<DbaServices>() ?? DbaServices.Create(state);
            new SchemaDdlBridgeHandler(state, app.Services, dba).Register(bridge);
            new MetadataBridgeHandlers(state, app.Services).Register(bridge);
            new DbaBridgeHandlers(state, dba).Register(bridge);
            new DataToolsBridgeHandlers(state, dba, app.Services).Register(bridge);

            app.MapGet(HttpBridgeHost.RoutePrefix, () => Results.Ok(new { enabled = true }));

            app.MapPost($"{HttpBridgeHost.RoutePrefix}/{{kind}}", async (
                string kind, HttpRequest request, CancellationToken cancellationToken) =>
            {
                // CSRF guard: a cross-origin no-cors POST can send text/plain but
                // can never set a custom header — the header forces a preflight this
                // host never grants. Both are required before the body is touched.
                if (!request.Headers.TryGetValue(BridgeHeaderName, out var marker) || marker != BridgeHeaderValue)
                    return Results.Json(
                        new { message = $"Missing {BridgeHeaderName} header." },
                        statusCode: StatusCodes.Status403Forbidden);
                // Every POST, whatever its framing: gating this on ContentLength > 0 let a
                // chunked body (no Content-Length) skip both the check and the parse.
                if (!string.Equals(request.ContentType?.Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase))
                    return Results.Json(
                        new { message = "Content-Type must be application/json." },
                        statusCode: StatusCodes.Status415UnsupportedMediaType);

                JsonElement payload = default;
                if (request.ContentLength is not 0)
                {
                    try
                    {
                        using var doc = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
                        payload = doc.RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        return Results.BadRequest(new { message = "Body must be JSON." });
                    }
                }

                var (found, result, error) = await bridge.InvokeAsync(kind, payload, cancellationToken);
                if (!found)
                    return Results.NotFound(new { message = $"No handler registered for kind '{kind}'." });
                // The message is already scrubbed by the dispatcher — a driver exception
                // can carry the connection string, and this transport is over a socket. A
                // statement the database refused is the caller's error (400), with where it
                // went wrong; only a fault on this side is a 500.
                // The envelope options the webview transport writes with, so both answer one
                // wire form (a NaN cell as "NaN", not a 500).
                if (error is null)
                    return Results.Json(new { result }, BridgeDispatcher.JsonOptions);
                return Results.Json(error.ToPayload(), statusCode: error.ClientCaused
                    ? StatusCodes.Status400BadRequest
                    : StatusCodes.Status500InternalServerError);
            });
        }
    }
}
