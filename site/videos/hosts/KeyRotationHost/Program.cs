using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Crypto;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Server;
using BifrostQL.SqlServer;
using GraphQL;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer,
    cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddBifrostQL(options =>
    options.BindStandardConfig(builder.Configuration));
builder.Services.AddAuthorization(options =>
    options.AddPolicy("key-admin", policy => policy.RequireRole("key-admin")));

var app = builder.Build();
app.UseBifrostQL();
app.UseAuthorization();

app.MapPost("/admin/keys/rotate", async (EnvelopeKeyManager keys) =>
{
    var before = await keys.GetCurrentVersionAsync("config:pii");
    var now = await keys.RotateAsync("config:pii");
    return Results.Ok(new { before, now });
}).RequireAuthorization("key-admin");

app.MapPost("/admin/keys/sweep", async (EnvelopeKeyManager keys, IMutationIntentExecutor writer,
    PathCache<Inputs> endpoints, CancellationToken ct) =>
{
    var endpoint = await endpoints.GetFirstValueAsync()
        ?? throw new InvalidOperationException("No BifrostQL endpoint is registered.");
    var customers = ((IDbModel)endpoint["model"]!).GetTableFromDbName("dbo", "customers");
    await using var conn = ((IDbConnFactory)endpoint["connFactory"]!).GetConnection();
    await conn.OpenAsync(ct);

    var sweep = new CryptoReEncryptionSweep(writer, keys);
    var batches = new List<object>();
    for (var (after, last) = (0, false); !last;)
    {
        // The stored values, straight from SQL: GraphQL would hand back plain text.
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        await using (var read = conn.CreateCommand())
        {
            read.CommandText = $"SELECT TOP 500 id, email FROM dbo.customers WHERE id > {after} ORDER BY id";
            await using var reader = await read.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                rows.Add(new Dictionary<string, object?> { ["id"] = after = reader.GetInt32(0), ["email"] = reader.GetString(1) });
        }
        last = rows.Count < 500;
        var done = await sweep.ReEncryptRowsAsync(customers, rows, new Dictionary<string, object?>(), cancellationToken: ct);
        batches.Add(new { scanned = done.RowsScanned, reEncrypted = done.RowsReEncrypted, affected = done.RowsAffected });
    }
    return Results.Ok(new { batches });
}).RequireAuthorization("key-admin");

await app.RunAsync();
