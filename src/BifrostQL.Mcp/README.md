# BifrostQL.Mcp

Lets AI assistants such as Claude Code query your SQL database over the [Model Context Protocol](https://modelcontextprotocol.io) (MCP). It adds an `/mcp` route to an ASP.NET Core host that runs [BifrostQL](https://github.com/standardbeagle/BifrostQL), with read tools for the schema, rows, aggregates and search. Every call runs under the same tenant filters, hidden columns and access policies as the GraphQL API. Write tools are off until you turn them on.

## Install

```bash
dotnet add package BifrostQL.Mcp
dotnet add package BifrostQL.Sqlite   # or BifrostQL.SqlServer, BifrostQL.Ngsql, BifrostQL.MySql
```

`BifrostQL.Server` and `BifrostQL.Core` come with it. Keep every `BifrostQL.*` package on one version. Targets `net9.0`, `net10.0` and `net11.0`.

## Mount `/mcp` with sign-in

`Program.cs`:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Mcp;
using BifrostQL.Server;
using BifrostQL.Sqlite;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;

DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite,
    cs => new SqliteDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));
builder.Services.AddAuthorization();

// ASP.NET Core has already checked the token when the MCP server asks who it belongs to.
IServiceProvider? services = null;
builder.Services.AddBifrostMcpHttp(new McpAuthOptions
{
    Mode = McpAuthMode.Bearer,
    ValidateBearerToken = _ => services!.GetRequiredService<IHttpContextAccessor>().HttpContext?.User
        is { Identity.IsAuthenticated: true } user ? user : null,
});

var app = builder.Build();
services = app.Services;
app.UseBifrostQL();
app.UseAuthorization();
app.MapBifrostMcp("/mcp").RequireAuthorization(new AuthorizeAttribute
{
    AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme,
});
await app.RunAsync();
```

`appsettings.json`:

```json
{
  "ConnectionStrings": {
    "bifrost": "Data Source=shop.db"
  },
  "BifrostQL": {
    "Provider": "sqlite"
  },
  "JwtSettings": {
    "Bearer": {
      "Authority": "https://your-idp.example.com",
      "Audience": "your-api"
    }
  }
}
```

Connect Claude Code with a token from your identity provider:

```bash
claude mcp add --transport http bifrost https://your-host.example.com/mcp \
  --header "Authorization: Bearer $TOKEN"
```

## Sign-in is required by default

- `McpAuthOptions.Mode` starts at `FailClosed`, which refuses every tool call until you choose a mode.
- `RequireAuthorization` answers a request without a valid token with HTTP 401 before it reaches the MCP server. Keep it on the route.
- A signed-in caller can read every table that has no rule. Add tenant filters and policies before you connect real data.

The [MCP server guide](https://dev.standardbeagle.com/BifrostQL/guides/mcp-server/) covers rules, local test tokens, write tools and stdio. Source and issues: [GitHub](https://github.com/standardbeagle/BifrostQL). MIT license.
