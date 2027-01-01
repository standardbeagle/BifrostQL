using System.Security.Claims;
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.Server.Prometheus;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer,
    cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

builder.Services.AddBifrostQL(o => o.BindStandardConfig(config));

// Every scrape runs as this one login.
var scraper = new ClaimsPrincipal(new ClaimsIdentity(
    [new Claim(ClaimTypes.NameIdentifier, "prometheus")],
    authenticationType: "scrape"));

builder.Services.AddBifrostPrometheus(p =>
{
    p.Security = new()
    {
        BusinessMetricsEnabled = true,
        ScrapeCredential = config["ScrapeSecret"],
        ServiceIdentity = scraper,
    };
    p.Exposition = new() { CacheTtl = TimeSpan.FromSeconds(4) };
});

var app = builder.Build();
app.UseBifrostPrometheus();
app.UseBifrostQL();
await app.RunAsync();
