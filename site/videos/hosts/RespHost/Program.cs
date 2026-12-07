using System.Security.Cryptography.X509Certificates;
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.Server.Resp;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer,
    cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddBifrostQL(options =>
    options.BindStandardConfig(builder.Configuration));

// The same tables over the Redis wire: loopback only, TLS, AUTH required.
var resp = builder.Configuration.GetSection("Resp");
builder.Services.AddBifrostResp(o =>
{
    o.Port = resp.GetValue<int>("Port");
    o.ServerCertificate = X509CertificateLoader.LoadPkcs12FromFile(
        resp["CertificatePath"]!, resp["CertificatePassword"]);
});
builder.Services.AddSingleton<IRespCredentialStore>(
    new ConfigRespCredentialStore(resp.GetSection("Logins")));

var app = builder.Build();
app.UseBifrostQL();
await app.RunAsync();
