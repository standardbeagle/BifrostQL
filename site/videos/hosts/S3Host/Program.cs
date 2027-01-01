using BifrostQL.Aws;
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer,
    cs => new SqlServerDbConnFactory(cs));
AwsStorageRegistration.Register();

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddBifrostQL(options =>
    options.BindStandardConfig(builder.Configuration));

var app = builder.Build();
app.UseBifrostQL(BifrostAuthGateScope.BifrostRoutes);
app.UseBifrostSpa();
await app.RunAsync();
