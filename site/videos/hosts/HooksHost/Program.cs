using BifrostQL.Core.Model;
using BifrostQL.Ngsql;
using BifrostQL.Server;

DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql,
    cs => new PostgresDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddBifrostQL(options =>
    options.BindStandardConfig(builder.Configuration));

var app = builder.Build();
app.UseBifrostQL();
await app.RunAsync();
