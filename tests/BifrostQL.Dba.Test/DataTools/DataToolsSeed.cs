using BifrostQL.Core.Model;
using BifrostQL.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Dba.Test.DataTools;

/// <summary>
/// Slice G's additions to the standard DBA fixture (spec "G tests"): 300 generated tables (every
/// 25th has a <c>contact_email</c>), an orphan behind an FK-less, name-inferred link
/// (<c>sales.product_id = 17</c>, no product 17: the Larkspur case), a duplicated email in
/// <c>contacts</c>, a soft-deleted row and a hidden column in <c>notes</c>, a tenant table, and a
/// PNG, a truncated JPEG and a PDF in <c>files</c>. <see cref="Rules"/> is the metadata that
/// makes <c>notes</c> soft-deleting and its <c>secret</c> hidden.
/// </summary>
public static class DataToolsSeed
{
    public const int GeneratedTables = 300;
    public const int EmailEvery = 25;
    public const string DuplicateEmail = "dup@example.com";
    public const int OrphanProductId = 17;

    /// <summary>A 1x1 PNG, complete (ends with IEND).</summary>
    public const string PngHex = "89504E470D0A1A0A0000000D49484452000000010000000108060000001F15C4890000000D4944415478DA63F8CFC0F01F0005000201A3E0D9C50000000049454E44AE426082";

    /// <summary>A JPEG cut off before its end-of-image marker (FFD9).</summary>
    public const string TruncatedJpegHex = "FFD8FFE000104A46494600010100000100010000FFDB004300080606070605080707070909080A0C140D0C0B0B0C1912130F";

    /// <summary>A minimal one-page PDF with its %%EOF trailer.</summary>
    public const string PdfHex =
        "255044462D312E340A312030206F626A3C3C2F547970652F436174616C6F672F50616765732032203020523E3E656E646F626A0A" +
        "322030206F626A3C3C2F547970652F50616765732F4B6964735B33203020525D2F436F756E7420313E3E656E646F626A0A" +
        "332030206F626A3C3C2F547970652F506167652F506172656E742032203020522F4D65646961426F785B302030203230302032303" +
        "05D3E3E656E646F626A0A747261696C65723C3C2F526F6F742031203020523E3E0A2525454F460A";

    public static readonly string[] Rules =
    [
        "*.notes { soft-delete: deleted_at }",
        "*.notes.secret { visibility: hidden }",
        "*.notes.body { label: Note text }",
        "*.tenant_docs { tenant-filter: tenant_id }",
    ];

    public static async Task SeedAsync(DbaTestDb db)
    {
        foreach (var sql in Statements(db.Engine))
            await db.ExecuteAsync(sql);
    }

    /// <summary>The schema the engine puts the fixture's tables in.</summary>
    public static string Schema(DbaTestDb db) => db.Engine switch
    {
        BifrostDbProvider.SqlServer => "dbo",
        BifrostDbProvider.PostgreSql => "public",
        BifrostDbProvider.MySql => db.Name,
        _ => "main",
    };

    public static IEnumerable<string> Statements(BifrostDbProvider engine)
    {
        var (text, stamp, blob) = engine switch
        {
            BifrostDbProvider.SqlServer => ("nvarchar(100)", "datetime2", "varbinary(max)"),
            BifrostDbProvider.PostgreSql => ("varchar(100)", "timestamp", "bytea"),
            BifrostDbProvider.MySql => ("varchar(100)", "datetime", "longblob"),
            _ => ("TEXT", "TEXT", "BLOB"),
        };
        string Hex(string hex) => engine switch
        {
            BifrostDbProvider.SqlServer => "0x" + hex,
            BifrostDbProvider.PostgreSql => $"decode('{hex}', 'hex')",
            _ => $"X'{hex}'",
        };

        for (var i = 0; i < GeneratedTables; i++)
        {
            var email = i % EmailEvery == 0 ? $", contact_email {text} NULL" : "";
            yield return $"CREATE TABLE gen_t{i:D3} (id int NOT NULL PRIMARY KEY, title {text} NULL{email})";
        }

        yield return $"CREATE TABLE products (id int NOT NULL PRIMARY KEY, name {text} NOT NULL)";
        yield return "INSERT INTO products (id, name) VALUES (1, 'Anchor'), (2, 'Buoy'), (3, 'Cleat')";
        yield return "CREATE TABLE sales (id int NOT NULL PRIMARY KEY, product_id int NULL, qty int NOT NULL)";
        yield return $"INSERT INTO sales (id, product_id, qty) VALUES (1, 1, 2), (2, 2, 1), (3, {OrphanProductId}, 5), (4, {OrphanProductId}, 1), (5, NULL, 1)";

        yield return $"CREATE TABLE contacts (id int NOT NULL PRIMARY KEY, email {text} NULL)";
        yield return $"INSERT INTO contacts (id, email) VALUES (1, 'a@example.com'), (2, '{DuplicateEmail}'), (3, 'b@example.com'), (4, '{DuplicateEmail}'), (5, NULL), (6, NULL)";

        yield return $"CREATE TABLE notes (id int NOT NULL PRIMARY KEY, body {text} NOT NULL, secret {text} NULL, deleted_at {stamp} NULL)";
        yield return "INSERT INTO notes (id, body, secret, deleted_at) VALUES (1, 'kept', 's1', NULL), (2, 'gone', 's2', '2026-12-01 10:00:00'), (3, 'kept too', NULL, NULL)";

        // Two more "secret" columns after the hidden notes.secret in catalog order: a limit-1
        // search that drops the hidden one still has a match past its window.
        yield return $"CREATE TABLE vault_a (id int NOT NULL PRIMARY KEY, secret_code {text} NULL)";
        yield return $"CREATE TABLE vault_b (id int NOT NULL PRIMARY KEY, secret_code {text} NULL)";
        yield return $"CREATE TABLE tenant_docs (id int NOT NULL PRIMARY KEY, tenant_id int NOT NULL, title {text} NOT NULL)";
        yield return "INSERT INTO tenant_docs (id, tenant_id, title) VALUES (1, 1, 'one'), (2, 2, 'two')";

        yield return $"CREATE TABLE files (id int NOT NULL PRIMARY KEY, mime_type {text} NOT NULL, data {blob} NULL)";
        yield return $"INSERT INTO files (id, mime_type, data) VALUES (1, 'image/png', {Hex(PngHex)}), (2, 'image/jpeg', {Hex(TruncatedJpegHex)}), (3, 'application/pdf', {Hex(PdfHex)}), (4, 'image/png', NULL)";
    }

    /// <summary>The model BifrostQL builds over the database with <see cref="Rules"/>, as the desktop host loads it.</summary>
    public static async Task<IDbModel> ModelAsync(DbaTestDb db, IReadOnlyCollection<string>? rules = null)
    {
        var factory = DbConnFactoryResolver.Create(db.ConnectionString, db.Engine);
        var loader = new DbModelLoader(factory, new MetadataLoader(rules ?? Rules));
        var read = await loader.ReadAsync();
        return loader.BuildModel(read, new MetadataLoader(rules ?? Rules));
    }

    /// <summary>
    /// The desktop host's BifrostQL services over the database (auth off, the soft-delete and
    /// tenant transformers on, <see cref="Rules"/> as the metadata), without HTTP.
    /// </summary>
    public static ServiceProvider Host(DbaTestDb db)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BifrostQL:DisableAuth"] = "true",
            ["BifrostQL:Path"] = "/graphql",
        };
        for (var i = 0; i < Rules.Length; i++)
            settings[$"BifrostQL:Metadata:{i}"] = Rules[i];
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddBifrostQL(o => o
            .BindConnectionString(db.ConnectionString)
            .BindProvider(db.Engine.ToString().ToLowerInvariant())
            .BindConfiguration(config.GetSection("BifrostQL"))
            .AddFilterTransformers(new IFilterTransformer[] { new SoftDeleteFilterTransformer(), new TenantFilterTransformer() }));
        return services.BuildServiceProvider();
    }

    public static Task<IDbModel> HostModelAsync(ServiceProvider host) =>
        host.GetRequiredService<IQueryIntentExecutor>().GetModelAsync();
}
