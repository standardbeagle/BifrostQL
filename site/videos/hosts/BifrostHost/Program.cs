using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer,
    cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddBifrostQL(options =>
    options.BindStandardConfig(builder.Configuration)
        .AddOidc());

var app = builder.Build();
app.UseBifrostQL();
await app.RunAsync();
