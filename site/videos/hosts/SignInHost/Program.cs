using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer,
    cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

builder.Services.AddSingleton<IRootKeyProvider>(
    ConfigRootKeyProvider.FromBase64(config["Bifrost:RootKey"]!));
builder.Services.AddSingleton<IDataEncryptionKeyStore>(
    new FileDataEncryptionKeyStore(config["Bifrost:KeyDirectory"]!));

builder.Services.AddBifrostLocalAuth(config.GetConnectionString("bifrost")!, options =>
{
    options.MfaKeyRef = "config:mfa";
    options.MfaIssuer = "Shop";
});
builder.Services.AddBifrostQL(options => options.BindStandardConfig(config));

var app = builder.Build();
app.UseAuthentication();
app.UseBifrostLocalAuth();

// Nobody reaches /graphql without a finished sign-in.
app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments("/graphql"), graphql => graphql.Use(async (ctx, next) =>
{
    if (ctx.User.Identity?.IsAuthenticated == true) await next();
    else ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
}));

app.UseBifrostQL();
await app.RunAsync();
