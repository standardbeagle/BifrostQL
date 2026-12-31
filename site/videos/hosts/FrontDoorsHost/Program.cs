using System.Security.Cryptography.X509Certificates;
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.Server.OData;
using BifrostQL.Server.Pgwire;
using BifrostQL.Server.Resp;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer,
    cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
var certificate = X509CertificateLoader.LoadPkcs12FromFile(
    config["Certificate:Path"]!, config["Certificate:Password"]);

builder.Services.AddBifrostQL(o => o.BindStandardConfig(config));
builder.Services.AddBifrostPgwire(o => { o.Port = config.GetValue<int>("PgPort"); o.ServerCertificate = certificate; });
builder.Services.AddBifrostResp(o => { o.Port = config.GetValue<int>("RedisPort"); o.ServerCertificate = certificate; });

// One list of logins answers for every front door.
var logins = new Logins(config.GetSection("Logins"));
builder.Services.AddSingleton<IPgCredentialStore>(logins);
builder.Services.AddSingleton<IRespCredentialStore>(logins);
builder.Services.AddSingleton<IODataBasicCredentialStore>(logins);

var app = builder.Build();
app.UseBifrostQL();
await app.RunAsync();
