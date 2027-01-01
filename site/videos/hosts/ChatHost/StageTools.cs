using System.Text.Json;
using BifrostQL.Core.Modules.Chat;
using BifrostQL.Core.Resolvers;

// GET /tools for the films: the tools this host offers the model, from the
// registry the chat endpoint itself uses. Not part of the app the films show.
internal static class StageTools
{
    public static void MapStageTools(this WebApplication app) => app.MapGet("/tools",
        async (ChatConnectorRegistry registry, IQueryIntentExecutor executor) =>
            registry.BuildToolSet(await executor.GetModelAsync()).Definitions.Select(tool => new
            {
                tool.Name,
                tool.Description,
                Schema = JsonSerializer.Deserialize<JsonElement>(tool.InputSchemaJson),
            }));
}
