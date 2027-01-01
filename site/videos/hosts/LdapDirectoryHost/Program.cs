using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.Server.Ldap;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer,
    cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

builder.Services.AddBifrostQL(o => o.BindStandardConfig(config));
builder.Services.AddBifrostLdap(o =>
{
    o.Port = config.GetValue<int>("LdapPort");
    o.LdapsPort = config.GetValue<int>("LdapsPort");
    o.TlsCertificatePath = config["Certificate:Path"];
    o.TlsCertificatePassword = config["Certificate:Password"];
    o.MemberOfEnabled = true; // Grafana reads a person's groups from memberOf
});

// Who may sign in, and how a password is checked: the host's own code.
builder.Services.AddSingleton<ILdapCredentialStore, StaffCredentialStore>();
builder.Services.AddSingleton<ILdapPasswordHasher, StaffPasswordHasher>();

var app = builder.Build();
app.UseBifrostQL();
await app.RunAsync();
