using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.Server.Feeds;
using BifrostQL.SqlServer;
using Microsoft.AspNetCore.HttpLogging;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer,
    cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

builder.Services.AddBifrostQL(o => o.BindStandardConfig(config));

builder.Services.AddSingleton<IFeedCredentialStore>(new FeedTokens(config.GetSection("FeedTokens")));
builder.Services.AddBifrostFeeds(new FeedOptions
{
    Title = "Shop products",
    Link = "https://shop.example/",
    Author = "Shop",
    Description = "New in the shop",
});

// One log entry per request, without the query string: a reader's token is in
// it. A header not listed here is logged as [Redacted].
builder.Services.AddHttpLogging(o =>
{
    o.LoggingFields = HttpLoggingFields.RequestMethod | HttpLoggingFields.RequestPath | HttpLoggingFields.RequestHeaders | HttpLoggingFields.ResponseStatusCode;
    o.RequestHeaders.Clear();
    o.RequestHeaders.Add("User-Agent");
    o.RequestHeaders.Add("If-None-Match");
    o.RequestHeaders.Add("If-Modified-Since");
    o.CombineLogs = true;
});

var app = builder.Build();
app.UseHttpLogging();
app.UseBifrostFeeds();
app.UseBifrostQL();
await app.RunAsync();
