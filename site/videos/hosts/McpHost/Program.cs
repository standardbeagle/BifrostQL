using BifrostQL.Core.Model;
using BifrostQL.Mcp;
using BifrostQL.Server;
using BifrostQL.SqlServer;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer,
    cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

builder.Services.AddBifrostQL(o => o.BindStandardConfig(config));
builder.Services.AddAuthorization();

// ASP.NET has already checked the token when the MCP server asks for its owner.
IServiceProvider? services = null;
builder.Services.AddBifrostMcpHttp(new McpAuthOptions
{
    Mode = McpAuthMode.Bearer,
    ValidateBearerToken = _ => services!.GetRequiredService<IHttpContextAccessor>().HttpContext?.User
        is { Identity.IsAuthenticated: true } user ? user : null,
    EnableWrites = config.GetValue("Mcp:EnableWrites", false),
});
if (config["Mcp:Tools"] is { } tools)
    builder.Services.AddBifrostMcpTools(tools);

var app = builder.Build();
services = app.Services;
app.UseBifrostQL();
app.UseAuthorization();
app.MapBifrostMcp("/mcp").RequireAuthorization(new AuthorizeAttribute
{
    AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme,
});
try
{
    await app.RunAsync();
    return 0;
}
catch (Exception e)
{
    // A refused start, such as a tool file that names a missing column, is an answer, not a crash.
    Console.Error.WriteLine(e.Message);
    return 1;
}
