using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server;
using BifrostQL.Server.Grpc;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
var builder = WebApplication.CreateBuilder(args);

// The saved field numbers. This file is committed with the code.
var manifestFile = Path.Combine(builder.Environment.ContentRootPath, "grpc-manifest.json");
var manifest = File.Exists(manifestFile)
    ? GrpcFieldNumberManifest.FromJson(await File.ReadAllTextAsync(manifestFile))
    : GrpcFieldNumberManifest.Empty();

builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));
builder.Services.AddBifrostGrpc(grpc =>
{
    grpc.Port = 5090;
    grpc.Manifest = manifest;
});

var app = builder.Build();
app.UseBifrostQL();

// dotnet run -- grpc-manifest: save the tables' field numbers, then stop.
if (args.Contains("grpc-manifest"))
{
    var tables = app.Services.GetRequiredService<IQueryIntentExecutor>();
    var model = await tables.GetModelAsync(null, new Dictionary<string, object?>());
    await File.WriteAllTextAsync(manifestFile, manifest.Reconcile(GrpcSchemaVisibility.ProjectAll(model)).ToJson());
    return;
}

await app.MapBifrostGrpcAsync();
await app.RunAsync();
