using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Model;
using BifrostQL.MySql;
using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using MySqlConnector;

namespace BifrostQL.Integration.Test.SchemaReaders;

/// <summary>
/// The writes a view takes are read with the login's own eyes. A login that holds only DML grants
/// sees less of the catalog than the owner, and what it cannot see must not become a write it is
/// refused: <see cref="IDbTable.LoginGrants"/> does not only hide buttons, <c>_canCreate</c> and
/// the file upload target refuse on it.
/// </summary>
public sealed class LoginViewGrantsTests
{
    private const string Password = "V1ew-grants-Pw1!";
    private static readonly string Suffix = Guid.NewGuid().ToString("N")[..8];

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

    private static TableWriteGrants? Grants(IDbModel model, string name) => model.Tables.Single(t => t.DbName == name).LoginGrants;

    [Fact]
    public async Task SqlServer_login_with_only_dml_grants_is_not_refused_what_a_trigger_takes()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        var master = TestDatabases.MasterConnectionString(TestEngine.SqlServer)!;
        var login = $"v_dml_{Suffix}";
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "view login grants");
        var provider = SqlClientFactory.Instance;
        await Exec(db.ConnectionString, provider,
            "CREATE TABLE items (id INT PRIMARY KEY, name NVARCHAR(20))",
            "CREATE VIEW totals AS SELECT name, COUNT(*) AS qty FROM items GROUP BY name",
            "CREATE VIEW bare_totals AS SELECT name, COUNT(*) AS qty FROM items GROUP BY name",
            "CREATE VIEW insert_totals AS SELECT name, COUNT(*) AS qty FROM items GROUP BY name",
            "CREATE TRIGGER insert_totals_insert ON insert_totals INSTEAD OF INSERT AS INSERT INTO items (id, name) SELECT 2, name FROM inserted",
            "CREATE TRIGGER totals_insert ON totals INSTEAD OF INSERT AS INSERT INTO items (id, name) SELECT 1, name FROM inserted",
            "CREATE TRIGGER totals_update ON totals INSTEAD OF UPDATE AS UPDATE items SET name = name",
            "CREATE TRIGGER totals_delete ON totals INSTEAD OF DELETE AS DELETE FROM items WHERE name IN (SELECT name FROM deleted)");
        await Exec(master, provider, $"CREATE LOGIN {login} WITH PASSWORD = '{Password}', CHECK_POLICY = OFF");
        try
        {
            await Exec(db.ConnectionString, provider,
                $"CREATE USER {login} FOR LOGIN {login}",
                $"GRANT SELECT, INSERT, UPDATE, DELETE ON totals TO {login}",
                $"GRANT SELECT, INSERT, UPDATE, DELETE ON bare_totals TO {login}",
                $"GRANT SELECT, INSERT, UPDATE, DELETE ON insert_totals TO {login}");
            var limited = new SqlConnectionStringBuilder(db.ConnectionString)
            {
                UserID = login, Password = Password, IntegratedSecurity = false, Pooling = false,
            }.ConnectionString;

            // The control: the login really can write through the view.
            await Exec(limited, provider,
                "INSERT INTO totals (name, qty) VALUES (N'a', 1)",
                "UPDATE totals SET name = N'b'",
                "DELETE FROM totals WHERE name = N'a'");

            var model = await LoadAsync(new SqlServerDbConnFactory(limited));

            Grants(model, "totals").Should().Be(TableWriteGrants.All);
            // And it is answered like the owner about the views it cannot write.
            Grants(model, "bare_totals").Should().Be(TableWriteGrants.None);
            Grants(model, "insert_totals").Should().Be(TableWriteGrants.Insert);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await Exec(master, provider, $"DROP LOGIN {login}");
        }
    }

    [Fact]
    public async Task MySql_session_with_an_active_role_reports_only_read_only_views()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        var user = $"v_role_{Suffix}";
        var role = $"v_writer_{Suffix}";
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "view login grants");
        var provider = MySqlConnectorFactory.Instance;
        var database = new MySqlConnectionStringBuilder(db.ConnectionString).Database;
        await Exec(db.ConnectionString, provider,
            "CREATE TABLE items (id INT PRIMARY KEY, name VARCHAR(20))",
            "CREATE VIEW totals AS SELECT name, COUNT(*) AS qty FROM items GROUP BY name");
        // Users and roles are server-wide: dropped below whatever the outcome.
        await Exec(db.ConnectionString, provider, $"CREATE ROLE '{role}'", $"CREATE USER '{user}'@'%' IDENTIFIED BY '{Password}'");
        try
        {
            await Exec(db.ConnectionString, provider,
                $"GRANT SELECT, INSERT, UPDATE, DELETE ON `{database}`.* TO '{role}'",
                $"GRANT '{role}' TO '{user}'@'%'",
                $"SET DEFAULT ROLE '{role}' TO '{user}'@'%'");
            var limited = new MySqlConnectionStringBuilder(db.ConnectionString)
            {
                UserID = user, Password = Password, Pooling = false,
            }.ConnectionString;

            var model = await LoadAsync(new MySqlDbConnFactory(limited));

            Grants(model, "items").Should().BeNull("a role's grants are not in the privilege views, so they are unknown");
            Grants(model, "totals").Should().Be(TableWriteGrants.None);
        }
        finally
        {
            await Exec(db.ConnectionString, provider, $"DROP USER '{user}'@'%'", $"DROP ROLE '{role}'");
        }
    }
}
