using ModelContextProtocol.Client;

namespace BifrostQL.Mcp.Test
{
    /// <summary>
    /// For tests that send one probe to several tools: a tool refuses an argument its input schema does
    /// not declare, so each tool gets only the part of the probe it takes.
    /// </summary>
    internal static class McpProbeArguments
    {
        public static async Task<Dictionary<string, object?>> TakenByAsync(
            this McpClient client, string toolName, Dictionary<string, object?> probe)
        {
            var schema = (await client.ListToolsAsync()).Single(tool => tool.Name == toolName).JsonSchema;
            var properties = schema.GetProperty("properties");
            return probe.Where(argument => properties.TryGetProperty(argument.Key, out _))
                .ToDictionary(argument => argument.Key, argument => argument.Value);
        }
    }
}
