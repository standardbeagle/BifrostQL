using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.SqlServer;
using Microsoft.Data.SqlClient;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddScoped(_ => new SqlConnection(builder.Configuration.GetConnectionString("bifrost")));
builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));

var app = builder.Build();
app.MapGet("/api/orders", HandWritten.WithCustomers);
app.MapGet("/api/orders-with-items", HandWritten.WithItems);
app.UseBifrostQL();
await app.RunAsync();
