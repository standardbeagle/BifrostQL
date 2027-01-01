using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.SqlServer;
DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer,
    cs => new SqlServerDbConnFactory(cs));
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddBifrostQL(options =>
    options.BindStandardConfig(builder.Configuration));
var app = builder.Build();
app.UseBifrostQL();    // your SQL schema at /graphql
app.UseBifrostSpa();   // the pages in wwwroot
await app.RunAsync();
