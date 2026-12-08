using System.Data.Common;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;

namespace BifrostQL.Integration.Test.SchemaReaders;

/// <summary>
/// G-05: a login holding only some grants was offered Add, Edit and Delete on every table and
/// learned otherwise on Save. The model load now asks the engine what the connected login may
/// write (HAS_PERMS_BY_NAME, has_*_privilege, information_schema's privilege tables, SQLite's
/// read-only open), and <c>_dbSchema.allowedActions</c> leaves out each write it lacks. Each
/// engine gets one login over four tables: SELECT only, SELECT + INSERT, SELECT + UPDATE +
/// DELETE, and every privilege, so each write is shown to drop out on its own. The model the
/// owning login loads is the control: it offers every write on the same tables.
/// </summary>
public sealed class LoginTableGrantsTests
{
    private const string Password = "G05-grants-Pw1!";
    private static readonly string Suffix = Guid.NewGuid().ToString("N")[..8];

    private static readonly (string Table, TableWriteGrants Grants, string[] Actions)[] Expected =
    {
        ("g_ro", TableWriteGrants.None, new[] { "read" }),
        ("g_ins", TableWriteGrants.Insert, new[] { "read", "create" }),
        ("g_upd_del", TableWriteGrants.Update | TableWriteGrants.Delete, new[] { "read", "update", "delete" }),
        ("g_all", TableWriteGrants.All, new[] { "read", "create", "update", "delete" }),
    };

    private static async Task Exec(string connectionString, DbProviderFactory provider, params string[] statements)
    {
        await using var connection = provider.CreateConnection()!;
        connection.ConnectionString = connectionString;
        await connection.OpenAsync();
        foreach (var sql in statements)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
    }

    private static Task<IDbModel> LoadAsync(IDbConnFactory factory) =>
        new DbModelLoader(factory, new MetadataLoader(Array.Empty<string>())).LoadAsync();

    private static Dictionary<string, string?[]> AllowedActions(IDbModel model)
    {
        var result = new MetaSchemaResolver(model).ResolveAsync(new SchemaContext()).AsTask().GetAwaiter().GetResult();
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        return doc.RootElement.EnumerateArray().ToDictionary(
            t => t.GetProperty("dbName").GetString()!,
            t => t.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()).ToArray());
    }

    private static void ShouldOfferOnlyTheGrantedWrites(IDbModel limited)
    {
        var actions = AllowedActions(limited);
        foreach (var (table, grants, expected) in Expected)
        {
            limited.Tables.Single(t => t.DbName == table).LoginGrants.Should().Be(grants, table);
            actions[table].Should().Equal(expected, table);
        }
    }

    private static void ShouldOfferEveryWrite(IDbModel owner)
    {
        var actions = AllowedActions(owner);
        foreach (var (table, _, _) in Expected)
        {
            owner.Tables.Single(t => t.DbName == table).LoginGrants.Should().Be(TableWriteGrants.All, table);
            actions[table].Should().Equal(new[] { "read", "create", "update", "delete" }, table);
        }
    }

    private static string[] CreateTables(string textType) => Expected
        .Select(e => $"CREATE TABLE {e.Table} (id INT PRIMARY KEY, name {textType})")
        .ToArray();

    [SkippableFact]
    public async Task SqlServer_login_is_offered_only_the_writes_it_was_granted()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        var master = TestDatabases.MasterConnectionString(TestEngine.SqlServer)!;
        var login = $"g05_ro_{Suffix}";
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "login grants");
        var provider = SqlClientFactory.Instance;
        await Exec(db.ConnectionString, provider, CreateTables("NVARCHAR(20)"));
        // Logins are server-wide: dropped below whatever the outcome.
        await Exec(master, provider, $"CREATE LOGIN {login} WITH PASSWORD = '{Password}', CHECK_POLICY = OFF");
        try
        {
            await Exec(db.ConnectionString, provider,
                $"CREATE USER {login} FOR LOGIN {login}",
                $"GRANT SELECT ON g_ro TO {login}",
                $"GRANT SELECT, INSERT ON g_ins TO {login}",
                $"GRANT SELECT, UPDATE, DELETE ON g_upd_del TO {login}",
                $"GRANT SELECT, INSERT, UPDATE, DELETE ON g_all TO {login}");
            var limited = new SqlConnectionStringBuilder(db.ConnectionString)
            {
                UserID = login, Password = Password, IntegratedSecurity = false, Pooling = false,
            }.ConnectionString;

            ShouldOfferOnlyTheGrantedWrites(await LoadAsync(new SqlServerDbConnFactory(limited)));
            ShouldOfferEveryWrite(await LoadAsync(new SqlServerDbConnFactory(db.ConnectionString)));
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await Exec(master, provider, $"DROP LOGIN {login}");
        }
    }

    [SkippableFact]
    public async Task Postgres_role_is_offered_only_the_writes_it_was_granted()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        var master = TestDatabases.MasterConnectionString(TestEngine.Postgres)!;
        var role = $"g05_ro_{Suffix}";
        await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "login grants");
        var provider = NpgsqlFactory.Instance;
        await Exec(db.ConnectionString, provider, CreateTables("TEXT"));
        await Exec(db.ConnectionString, provider, "CREATE TABLE g_col (id INT PRIMARY KEY, name TEXT, note TEXT)");
        // Roles are cluster-wide: dropped below whatever the outcome.
        await Exec(master, provider, $"CREATE ROLE {role} LOGIN PASSWORD '{Password}'");
        try
        {
            await Exec(db.ConnectionString, provider,
                $"GRANT USAGE ON SCHEMA public TO {role}",
                $"GRANT SELECT ON g_ro TO {role}",
                $"GRANT SELECT, INSERT ON g_ins TO {role}",
                $"GRANT SELECT, UPDATE, DELETE ON g_upd_del TO {role}",
                $"GRANT SELECT, INSERT, UPDATE, DELETE ON g_all TO {role}",
                // A column grant: the login can still edit note, so the table takes edits.
                $"GRANT SELECT, UPDATE (note) ON g_col TO {role}");
            var limited = new NpgsqlConnectionStringBuilder(db.ConnectionString)
            {
                Username = role, Password = Password, Pooling = false,
            }.ConnectionString;

            var model = await LoadAsync(new PostgresDbConnFactory(limited));
            ShouldOfferOnlyTheGrantedWrites(model);
            model.Tables.Single(t => t.DbName == "g_col").LoginGrants.Should().Be(TableWriteGrants.Update);
            AllowedActions(model)["g_col"].Should().Equal("read", "update");
            ShouldOfferEveryWrite(await LoadAsync(new PostgresDbConnFactory(db.ConnectionString)));
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await Exec(db.ConnectionString, provider, $"DROP OWNED BY {role}");
            await Exec(master, provider, $"DROP ROLE {role}");
        }
    }

    [SkippableFact]
    public async Task MySql_user_is_offered_only_the_writes_it_was_granted()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        var user = $"g05_ro_{Suffix}";
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "login grants");
        var provider = MySqlConnectorFactory.Instance;
        var database = new MySqlConnectionStringBuilder(db.ConnectionString).Database;
        await Exec(db.ConnectionString, provider, CreateTables("VARCHAR(20)"));
        await Exec(db.ConnectionString, provider, "CREATE TABLE g_col (id INT PRIMARY KEY, name VARCHAR(20), note VARCHAR(20))");
        // Users are server-wide: dropped below whatever the outcome.
        await Exec(db.ConnectionString, provider, $"CREATE USER '{user}'@'%' IDENTIFIED BY '{Password}'");
        try
        {
            await Exec(db.ConnectionString, provider,
                $"GRANT SELECT ON `{database}`.`g_ro` TO '{user}'@'%'",
                $"GRANT SELECT, INSERT ON `{database}`.`g_ins` TO '{user}'@'%'",
                $"GRANT SELECT, UPDATE, DELETE ON `{database}`.`g_upd_del` TO '{user}'@'%'",
                $"GRANT SELECT, INSERT, UPDATE, DELETE ON `{database}`.`g_all` TO '{user}'@'%'",
                // A column grant: the login can still edit note, so the table takes edits.
                $"GRANT SELECT (id, name, note), UPDATE (note) ON `{database}`.`g_col` TO '{user}'@'%'");
            var limited = new MySqlConnectionStringBuilder(db.ConnectionString)
            {
                UserID = user, Password = Password, Pooling = false,
            }.ConnectionString;

            var model = await LoadAsync(new MySqlDbConnFactory(limited));
            ShouldOfferOnlyTheGrantedWrites(model);
            model.Tables.Single(t => t.DbName == "g_col").LoginGrants.Should().Be(TableWriteGrants.Update);
            ShouldOfferEveryWrite(await LoadAsync(new MySqlDbConnFactory(db.ConnectionString)));
        }
        finally
        {
            await Exec(db.ConnectionString, provider, $"DROP USER '{user}'@'%'");
        }
    }

    [SkippableFact]
    public async Task Sqlite_read_only_file_is_offered_reads_only()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bifrost-g05-{Suffix}.db");
        try
        {
            await Exec($"Data Source={path};Pooling=False", SqliteFactory.Instance, CreateTables("TEXT"));
            ShouldOfferEveryWrite(await LoadAsync(new SqliteDbConnFactory($"Data Source={path};Pooling=False")));

            // Write-protected by the file system, opened with the default read-write mode:
            // SQLite falls back to a read-only open without a word.
            File.SetAttributes(path, FileAttributes.ReadOnly);
            Skip.If(CanStillWrite(path), "this process writes read-only files (root), so the file system cannot make the database read-only");
            var model = await LoadAsync(new SqliteDbConnFactory($"Data Source={path};Pooling=False"));

            model.Tables.Select(t => t.LoginGrants).Should().OnlyContain(g => g == TableWriteGrants.None);
            AllowedActions(model).Values.Should().OnlyContain(a => a.SequenceEqual(new[] { "read" }));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
        }
    }

    private static bool CanStillWrite(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private sealed class SchemaContext : IBifrostFieldContext
    {
        public string FieldName => "_dbSchema";
        public string? FieldAlias => null;
        public object? Source => null;
        public IReadOnlyList<object> Path => Array.Empty<object>();
        public IDictionary<string, object?> UserContext { get; } = new Dictionary<string, object?>();
        public IServiceProvider? RequestServices => null;
        public bool HasSubFields => true;
        public object Document => null!;
        public object Operation => null!;
        public object Variables => null!;
        public IDictionary<string, object?> InputExtensions => new Dictionary<string, object?>();
        public CancellationToken CancellationToken => CancellationToken.None;
        public bool HasArgument(string name) => false;
        public T? GetArgument<T>(string name) => default;
    }
}
