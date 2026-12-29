using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Xunit;

namespace BifrostQL.Integration.Test.Scenarios.TypeMuseum;

/// <summary>
/// Builds one engine's museum once per test class: database, schema, host, and the exhibits
/// written through GraphQL. A value the GraphQL insert refuses is written with direct SQL instead, so the read facts still see every
/// value; the refusals are kept in <see cref="WriteFailures"/> for the write fact to assert.
/// </summary>
public abstract class MuseumFixture<TEngine> : IAsyncLifetime where TEngine : MuseumEngine, new()
{
    public TEngine Engine { get; } = new();
    public string ConnectionString { get; private set; } = "";
    public MuseumHost Host { get; private set; } = null!;
    public MuseumGraphQl GraphQl { get; private set; } = null!;
    public bool Ready { get; private set; }

    /// <summary>(row, column) → why the GraphQL write did not store it.</summary>
    public Dictionary<(int Row, string Column), string> WriteFailures { get; } = new();

    /// <summary>(row, column) values GraphQL has no wire spelling for, written by SQL by design.</summary>
    public HashSet<(int Row, string Column)> Unsendable { get; } = new();

    public async ValueTask InitializeAsync()
    {
        if (!Engine.Available) return;
        ConnectionString = await Engine.CreateDatabaseAsync();
        foreach (var statement in Engine.TablesDdl())
            await ExecAsync(statement);

        Host = await MuseumHost.StartAsync(Engine, ConnectionString);
        GraphQl = new MuseumGraphQl(Host);
        await WriteExhibitsAsync();
        await WriteKeysAsync();
        await WriteLedgerAsync();
        Ready = true;
    }

    public async ValueTask DisposeAsync()
    {
        GraphQl?.Dispose();
        if (Host is not null) await Host.DisposeAsync();
        await Engine.DropDatabaseAsync();
    }

    /// <summary>
    /// A bound value. A <see cref="DateTime"/> binds as DateTime2 (DbType.DateTime would be
    /// SqlClient's datetime, which overflows before 1753 and rounds to 1/300 s).
    /// </summary>
    private static System.Data.Common.DbParameter Parameter(System.Data.Common.DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        if (value is DateTime && cmd is Microsoft.Data.SqlClient.SqlCommand)
            p.DbType = System.Data.DbType.DateTime2;
        return p;
    }

    public async Task ExecAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var conn = Engine.Connect(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.Add(Parameter(cmd, name, value));
        }
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<List<object?[]>> QueryAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var conn = Engine.Connect(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.Add(Parameter(cmd, name, value));
        }
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        while (await reader.ReadAsync())
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    // ---- writes through GraphQL ---------------------------------------------------------------

    private async Task WriteExhibitsAsync()
    {
        for (var row = 0; row < Exhibits.Rows; row++)
        {
            var values = new Dictionary<string, object?> { ["id"] = row };
            foreach (var column in Engine.Columns.Where(c => c.Writable))
            {
                var value = column.Values![row];
                if (!MuseumValues.TryToGraphQl(value, column.Kind, out var wire))
                {
                    Unsendable.Add((row, column.Name));
                    continue;
                }
                values[column.Name] = wire;
            }

            var reply = await GraphQl.PostAsync("mutation ($v: Insert_artifacts!) { artifacts(insert: $v) }", new { v = values });
            if (!HasErrors(reply, out _))
                continue;

            // The whole row was refused: store the key alone, then each column on its own, so a
            // refusal names exactly the values it could not carry.
            await GraphQl.DataAsync("mutation ($v: Insert_artifacts!) { artifacts(insert: $v) }", new { v = new Dictionary<string, object?> { ["id"] = row } });
            foreach (var (name, wire) in values.Where(v => v.Key != "id"))
            {
                var update = await GraphQl.PostAsync("mutation ($v: Update_artifacts!) { artifacts(update: $v) }",
                    new { v = new Dictionary<string, object?> { ["id"] = row, [name] = wire } });
                if (HasErrors(update, out var message))
                    WriteFailures[(row, name)] = message;
            }
        }

        // Whatever GraphQL could not store goes in by SQL, so every read fact sees the full museum.
        foreach (var (row, column) in WriteFailures.Keys.Concat(Unsendable).ToList())
        {
            var spec = Engine.Columns.Single(c => c.Name == column);
            await ExecAsync($"UPDATE {Engine.Q("artifacts")} SET {Engine.Q(column)} = {MuseumValues.ParamSql(Engine, spec, "@p")} WHERE {Engine.Q("id")} = {row}",
                ("@p", MuseumValues.ToAdo(Engine, spec.Values![row], spec.Kind)));
        }
    }

    private async Task WriteKeysAsync()
    {
        foreach (var table in Engine.KeyTables)
        {
            for (var i = 0; i < table.Keys.Length; i++)
            {
                var values = new Dictionary<string, object?> { ["label"] = $"{table.Name}#{i}" };
                for (var p = 0; p < table.Parts.Length; p++)
                {
                    MuseumValues.TryToGraphQl(table.Keys[i][p], table.Parts[p].Kind, out var wire);
                    values[table.Parts[p].Column] = wire;
                }
                var reply = await GraphQl.PostAsync($"mutation ($v: Insert_{table.Name}!) {{ {table.Name}(insert: $v) }}", new { v = values });
                if (HasErrors(reply, out var message))
                {
                    WriteFailures[(i, table.Name)] = message;
                    var cols = string.Join(", ", table.Parts.Select(p => Engine.Q(p.Column)).Append(Engine.Q("label")));
                    var args = string.Join(", ", table.Parts.Select((p, n) => MuseumValues.ParamSql(Engine, new MuseumColumn(p.Column, p.Ddl, p.Kind, null), $"@p{n}")).Append("@label"));
                    var parameters = table.Parts.Select((p, n) => ($"@p{n}", MuseumValues.ToAdo(Engine, table.Keys[i][n], p.Kind)))
                        .Append(("@label", (object?)$"{table.Name}#{i}")).ToArray();
                    await ExecAsync($"INSERT INTO {Engine.Q(table.Name)} ({cols}) VALUES ({args})", parameters);
                }
            }
        }
    }

    private async Task WriteLedgerAsync()
    {
        foreach (var id in new[] { 1, 2, 3 })
            await WriteLedgerRowAsync(id);
    }

    private async Task WriteLedgerRowAsync(int id)
    {
        var values = new Dictionary<string, object?> { ["id"] = id };
        foreach (var (column, _, kind, before, _) in Engine.LedgerColumns)
        {
            MuseumValues.TryToGraphQl(before, kind, out var wire);
            values[column] = wire;
        }
        var reply = await GraphQl.PostAsync("mutation ($v: Insert_ledger!) { ledger(insert: $v) }", new { v = values });
        if (!HasErrors(reply, out var message))
            return;
        WriteFailures[(id, "ledger")] = message;
        // The undo facts still need the row: store it by SQL, one column at a time.
        await ExecAsync($"INSERT INTO {Engine.Q("ledger")} ({Engine.Q("id")}) VALUES ({id})");
        foreach (var (column, ddl, kind, before, _) in Engine.LedgerColumns)
            await ExecAsync($"UPDATE {Engine.Q("ledger")} SET {Engine.Q(column)} = {MuseumValues.ParamSql(Engine, new MuseumColumn(column, ddl, kind, null), "@p")} WHERE {Engine.Q("id")} = {id}",
                ("@p", MuseumValues.ToAdo(Engine, before, kind)));
    }

    public static bool HasErrors(JsonElement reply, out string message)
    {
        if (reply.TryGetProperty("errors", out var errors) && errors.GetArrayLength() > 0)
        {
            message = MuseumGraphQl.Shorten(errors.ToString());
            return true;
        }
        message = "";
        return false;
    }
}

public sealed class SqlServerMuseumFixture : MuseumFixture<SqlServerMuseum>;
public sealed class PostgresMuseumFixture : MuseumFixture<PostgresMuseum>;
public sealed class MySqlMuseumFixture : MuseumFixture<MySqlMuseum>;
public sealed class SqliteMuseumFixture : MuseumFixture<SqliteMuseum>;

/// <summary>How seed values travel: as GraphQL variables, as ADO parameters, and in SQL text.</summary>
public static class MuseumValues
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>The JSON a GraphQL client sends for <paramref name="value"/>. False when JSON has no spelling for it.</summary>
    public static bool TryToGraphQl(object? value, Kind kind, out object? wire)
    {
        wire = value switch
        {
            null => null,
            // JSON has no number for the IEEE specials: every door spells them as these strings.
            double d when double.IsNaN(d) => "NaN",
            double d when double.IsInfinity(d) => d > 0 ? "Infinity" : "-Infinity",
            float f when float.IsNaN(f) => "NaN",
            float f when float.IsInfinity(f) => f > 0 ? "Infinity" : "-Infinity",
            byte[] b => Convert.ToBase64String(b),
            DateOnly d => d.ToString("yyyy-MM-dd", Inv),
            TimeSpan t => t.ToString(@"hh\:mm\:ss\.fffffff", Inv),
            DateTime dt => dt.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", Inv),
            DateTimeOffset dto => dto.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffffzzz", Inv),
            Guid g => g.ToString("D"),
            decimal m => JsonDocument.Parse(m.ToString(Inv)).RootElement.Clone(),
            // "-0" is a JSON/GraphQL integer and coerces to +0; "-0.0" is the float negative zero.
            double d => JsonDocument.Parse(d == 0 && double.IsNegative(d) ? "-0.0" : d.ToString("R", Inv)).RootElement.Clone(),
            float f => JsonDocument.Parse(f == 0 && float.IsNegative(f) ? "-0.0" : f.ToString("R", Inv)).RootElement.Clone(),
            _ => value,
        };
        if (ReferenceEquals(wire, Unsendable)) { wire = null; return false; }
        return true;
    }

    private static readonly object Unsendable = new();

    /// <summary>An ADO parameter value the engine's provider binds to the column type.</summary>
    public static object? ToAdo(MuseumEngine engine, object? value, Kind kind) => (engine, value) switch
    {
        (_, null) => DBNull.Value,
        // Temporal values travel to Postgres as text cast to the column type (ParamSql): Npgsql
        // would bind DateTime.MinValue as -infinity, not as year 0001.
        (PostgresMuseum, DateTimeOffset dto) => dto.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", Inv),
        (PostgresMuseum, DateTime dt) => dt.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", Inv),
        (PostgresMuseum, DateOnly d) => d.ToString("yyyy-MM-dd", Inv),
        (PostgresMuseum, TimeSpan t) when kind == Kind.Time => t,
        // SQLite compares DATETIME as text. A GraphQL write stores the client's spelling with
        // its fraction trimmed, so the oracle names the instant in that spelling.
        (SqliteMuseum, DateTime dt) => dt.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", Inv),
        (SqliteMuseum, DateOnly d) => d.ToString("yyyy-MM-dd", Inv),
        (SqliteMuseum, Guid g) => g.ToString("D"),
        (SqliteMuseum, decimal m) => m.ToString(Inv),
        (MySqlMuseum, Guid g) => g.ToString("D"),
        _ => value,
    };

    /// <summary>The placeholder in SQL text, with the cast Postgres needs for text-shaped exotic types.</summary>
    public static string ParamSql(MuseumEngine engine, MuseumColumn column, string name)
    {
        if (engine is PostgresMuseum && column.Kind is Kind.Opaque or Kind.Json or Kind.Date or Kind.DateTime or Kind.DateTimeOffset)
            return $"CAST({name} AS {column.Ddl.Replace(" NULL", "")})";
        // A NULL parameter is typed nvarchar, which SQL Server will not convert to binary implicitly.
        if (engine is SqlServerMuseum && column.Kind is Kind.Bytes)
            return $"CAST({name} AS VARBINARY(MAX))";
        // Compare in the column's own type: a datetime2 or float(53) parameter would widen the
        // datetime / real column instead (datetime .003 is really .00333..., real 1.17549435E-38
        // is not the double 1.17549435E-38).
        if (engine is SqlServerMuseum && column.Kind is Kind.DateTime or Kind.Single)
            return $"CAST({name} AS {column.Ddl.Replace(" NULL", "")})";
        return name;
    }
}
