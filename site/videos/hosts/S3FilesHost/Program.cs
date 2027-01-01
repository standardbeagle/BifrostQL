using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.Server.S3;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer,
    cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// The S3 section of appsettings.json turns the endpoint, and its writes, on.
builder.Services.AddBifrostQL(o => o
    .BindStandardConfig(config)
    .AddS3Endpoint(s3 => config.GetSection("S3").Bind(s3)));
builder.Services.AddSingleton<IS3AccessKeyStore, RegionKeyStore>();

var app = builder.Build();
app.UseBifrostS3();
app.UseBifrostQL();
await app.RunAsync();
