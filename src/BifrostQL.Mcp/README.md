# BifrostQL.Mcp

A Model Context Protocol (MCP) server for BifrostQL, so AI agents can read a database's schema and
rows under the same policies as every other client.

```csharp
builder.Services.AddBifrostMcpHttp(new McpAuthOptions
{
    Mode = McpAuthMode.Bearer,
    ValidateBearerToken = token => MyJwt.Validate(token), // your check; null refuses the caller
});

app.MapBifrostMcp("/mcp");
```

Without a `Mode` the server refuses every caller.

Guide: <https://standardbeagle.github.io/BifrostQL/guides/mcp-server/>
