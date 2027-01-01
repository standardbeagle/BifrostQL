using BifrostQL.Core.Model;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.Server.Auth;

DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql,
    cs => new PostgresDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddBifrostLocalAuth(
    builder.Configuration.GetConnectionString("bifrost")!,
    options => options.RequireMfa = false);
builder.Services.AddBifrostQL(options =>
    options.BindStandardConfig(builder.Configuration));

var app = builder.Build();
app.UseAuthentication();
app.UseBifrostLocalAuth();   // /auth/login and /auth/session, ahead of the login gate
app.UseBifrostQL();          // the login gate, /graphql and what the settings turn on

var page = Path.Combine(app.Environment.ContentRootPath, "wwwroot", "integrations.html");
app.MapGet("/settings/integrations", () => Results.File(page, "text/html; charset=utf-8"));
await app.RunAsync();
