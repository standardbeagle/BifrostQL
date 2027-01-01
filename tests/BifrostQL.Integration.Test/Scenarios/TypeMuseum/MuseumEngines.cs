using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using Microsoft.Data.Sqlite;
using static BifrostQL.Integration.Test.Scenarios.TypeMuseum.Exhibits;

namespace BifrostQL.Integration.Test.Scenarios.TypeMuseum;

/// <summary>
/// One storage engine's museum: the <c>artifacts</c> table holding every native type the engine
/// offers, the key tables (one per key type plus composite keys mixing types), the deferred-undo
/// <c>ledger</c> and its store tables, and the direct-SQL oracle connection.
/// </summary>
public abstract class MuseumEngine
{
    public abstract string Name { get; }
    public abstract string Provider { get; }
    public abstract bool Available { get; }
    public abstract string SkipReason { get; }
    public abstract string Schema { get; }
    public abstract IReadOnlyList<MuseumColumn> Columns { get; }
    public abstract IReadOnlyList<KeyTable> KeyTables { get; }

    /// <summary>The ledger's undoable columns (name, DDL, kind) and the before/after values an update swaps.</summary>
    public abstract IReadOnlyList<(string Column, string Ddl, Kind Kind, object Before, object After)> LedgerColumns { get; }

    public abstract string Q(string identifier);
    public abstract Task<string> CreateDatabaseAsync();
    public abstract Task DropDatabaseAsync();
    public abstract DbConnection Connect(string connectionString);
    public abstract void RegisterFactory();

    /// <summary>DDL beyond the generated tables: extensions/types first, store tables, the undo trap.</summary>
    public abstract IEnumerable<string> PreludeDdl { get; }
    public abstract IEnumerable<string> StoreDdl { get; }

    /// <summary>A trigger on the ledger that refuses an UPDATE of a row whose id <c>undo_trap</c> holds.</summary>
    public abstract IEnumerable<string> TrapDdl { get; }

    /// <summary>The BifrostQL bugs this engine's museum exposes (see <see cref="KnownBug"/>).</summary>
    public virtual IReadOnlyList<KnownBug> KnownBugs => [];

    /// <summary>
    /// A <c>nonfinite</c> table (id, v, label) whose v holds the IEEE specials the engine stores,
    /// seeded in SQL (no GraphQL input can spell them). Empty when the engine stores none.
    /// </summary>
    public virtual IEnumerable<string> NonFiniteDdl => [];

    /// <summary>The <c>nonfinite</c> rows: id, v and label.</summary>
    public virtual IReadOnlyList<(int Id, double? V, string Label)> NonFiniteRows => [];

    /// <summary>
    /// The oracle's text equality: what <c>_eq</c> on a text column promises. Every character
    /// counts, so on SQL Server, whose default collation weighs no emoji (<c>'' = '😀😀'</c> is
    /// true there), the oracle compares under the version-100 <c>_SC</c> collation with the
    /// default's sensitivity, as BifrostQL does for text that holds such a character.
    /// </summary>
    public virtual string TextEquality(string column, string parameter) => $"{column} = {parameter}";

    public abstract string IntType { get; }
    public abstract string LabelType { get; }

    /// <summary>The literal a SQL statement uses for "five minutes and more ago", to age an undo claim.</summary>
    public abstract string AgedClaimSql { get; }

    public IEnumerable<string> TablesDdl()
    {
        foreach (var statement in PreludeDdl) yield return statement;
        var cols = string.Join(",\n  ", Columns.Select(c => $"{Q(c.Name)} {c.Ddl}"));
        yield return $"CREATE TABLE {Q("artifacts")} (\n  {Q("id")} {IntType} NOT NULL PRIMARY KEY,\n  {cols}\n)";
        foreach (var table in KeyTables)
        {
            var parts = string.Join(", ", table.Parts.Select(p => $"{Q(p.Column)} {p.Ddl} NOT NULL"));
            var pk = string.Join(", ", table.Parts.Select(p => Q(p.Column)));
            yield return $"CREATE TABLE {Q(table.Name)} ({parts}, {Q("label")} {LabelType} NOT NULL, PRIMARY KEY ({pk}))";
        }
        var ledger = string.Join(", ", LedgerColumns.Select(c => $"{Q(c.Column)} {c.Ddl} NULL"));
        yield return $"CREATE TABLE {Q("ledger")} ({Q("id")} {IntType} NOT NULL PRIMARY KEY, {ledger}, {Q("version")} {IntType} NOT NULL DEFAULT 1)";
        yield return $"CREATE TABLE {Q("undo_trap")} ({Q("id")} {IntType} NOT NULL PRIMARY KEY)";
        foreach (var statement in StoreDdl) yield return statement;
        foreach (var statement in TrapDdl) yield return statement;
        foreach (var statement in NonFiniteDdl) yield return statement;
    }

    public string[] Metadata() =>
    [
        $"{Schema}.ledger {{ deferrable: enabled; undo-window: 1h; concurrency-token: version; history: enabled }}",
        $"{Schema}.change_sets {{ policy-actions: read }}",
        $":root {{ history-table: {Schema}.undo_history }}",
    ];

    public static IEnumerable<MuseumEngine> All()
    {
        yield return new SqlServerMuseum();
        yield return new PostgresMuseum();
        yield return new MySqlMuseum();
        yield return new SqliteMuseum();
    }

    public override string ToString() => Name;
}

public abstract class ServerMuseum : MuseumEngine
{
    private TestDatabase? _db;
    protected string DatabaseName => _db?.Name ?? throw new InvalidOperationException("database not created");
    protected abstract TestEngine Engine { get; }
    public override bool Available => TestDatabases.IsConfigured(Engine);
    public override string SkipReason => TestDatabases.NotConfiguredReason(Engine);

    public override async Task<string> CreateDatabaseAsync()
    {
        _db = await TestDatabases.CreateAsync(Engine, "type_museum");
        return _db.ConnectionString;
    }

    public override async Task DropDatabaseAsync()
    {
        if (_db is not null) await _db.DisposeAsync();
    }
}

public sealed partial class SqlServerMuseum : ServerMuseum
{
    protected override TestEngine Engine => TestEngine.SqlServer;
    public override string Name => "sqlserver";
    public override string Provider => "sqlserver";
    public override string Schema => "dbo";
    public override string IntType => "INT";
    public override string LabelType => "NVARCHAR(100)";
    public override string Q(string identifier) => $"[{identifier}]";
    public override string TextEquality(string column, string parameter) => $"{column} COLLATE Latin1_General_100_CI_AS_SC = {parameter}";
    public override DbConnection Connect(string cs) => new Microsoft.Data.SqlClient.SqlConnection(cs);
    public override void RegisterFactory() => DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
    public override string AgedClaimSql => "DATEADD(MINUTE, -10, SYSUTCDATETIME())";

    public override IReadOnlyList<MuseumColumn> Columns { get; } =
    [
        new("c_tinyint", "TINYINT NULL", Kind.Int, [(byte)0, (byte)255, (byte)0, null, (byte)42]),
        new("c_smallint", "SMALLINT NULL", Kind.Int, [short.MinValue, short.MaxValue, (short)0, null, (short)-1]),
        new("c_int", "INT NULL", Kind.Int, [int.MinValue, int.MaxValue, 0, null, -1]),
        new("c_bigint", "BIGINT NULL", Kind.Int, [long.MinValue, long.MaxValue, 0L, null, 9007199254740993L]),
        new("c_dec", "DECIMAL(38,10) NULL", Kind.Decimal, [-999999999999999999.9999999999m, 999999999999999999.9999999999m, 0m, null, 0.0000000001m]),
        new("c_money", "MONEY NULL", Kind.Decimal, [-922337203685477.5808m, 922337203685477.5807m, 0m, null, 0.0001m]),
        new("c_smallmoney", "SMALLMONEY NULL", Kind.Decimal, [-214748.3648m, 214748.3647m, 0m, null, 1.5m]),
        new("c_float", "FLOAT NULL", Kind.Double, [double.MinValue, double.MaxValue, -0.0d, null, double.Epsilon]),
        new("c_real", "REAL NULL", Kind.Single, [float.MinValue, float.MaxValue, -0.0f, null, 1.17549435E-38f]),
        new("c_bit", "BIT NULL", Kind.Bool, [false, true, false, null, true]),
        new("c_char", "CHAR(5) NULL", Kind.Text, ["", "ZZZZZ", "0", null, "a b"], ExactWriteCheck: false),
        new("c_varchar", "VARCHAR(50) NULL", Kind.Text, ["", new string('Z', 50), " ", null, "tab\tq'\"\\ <&>"]),
        new("c_nvarchar", "NVARCHAR(100) NULL", Kind.Text, ["", "max ☃", "0", null, Emoji]),
        new("c_nvarchar_sur", "NVARCHAR(20) NULL", Kind.Text, [SurrogateAdjacent, " ", "", null, "😀😀"]),
        new("c_nvarcharmax", "NVARCHAR(MAX) NULL", Kind.Text, ["", "x", "\n", null, LongText]),
        new("c_varcharmax", "VARCHAR(MAX) NULL", Kind.Text, ["", "y", "0", null, new string('q', 70_000)]),
        new("c_binary", "BINARY(4) NULL", Kind.Bytes, [new byte[4], new byte[] { 255, 255, 255, 255 }, new byte[4], null, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }]),
        new("c_varbinary", "VARBINARY(300) NULL", Kind.Bytes, [Array.Empty<byte>(), Ff300, new byte[] { 0 }, null, EveryByte]),
        new("c_varbinarymax", "VARBINARY(MAX) NULL", Kind.Bytes, [Array.Empty<byte>(), new byte[] { 1 }, new byte[] { 0 }, null, LongBytes]),
        new("c_date", "DATE NULL", Kind.Date, [D("0001-01-01"), D("9999-12-31"), D("1970-01-01"), null, D("2024-02-29")]),
        new("c_time", "TIME(7) NULL", Kind.Time, [T("00:00:00"), T("23:59:59.9999999"), T("00:00:00"), null, T("12:34:56.1234567")]),
        new("c_datetime", "DATETIME NULL", Kind.DateTime, [Dt("1753-01-01T00:00:00"), Dt("9999-12-31T23:59:59.997"), Dt("1900-01-01T00:00:00"), null, Dt("2024-11-03T01:30:00.003")]),
        new("c_datetime2", "DATETIME2(7) NULL", Kind.DateTime, [Dt("0001-01-01T00:00:00"), Dt("9999-12-31T23:59:59.9999999"), Dt("1970-01-01T00:00:00"), null, Dt("2024-03-10T02:30:00.0000001")]),
        new("c_smalldatetime", "SMALLDATETIME NULL", Kind.DateTime, [Dt("1900-01-01T00:00:00"), Dt("2079-06-06T23:59:00"), Dt("1970-01-01T00:00:00"), null, Dt("2024-03-10T02:30:00")]),
        new("c_dto", "DATETIMEOFFSET(7) NULL", Kind.DateTimeOffset, [Dto("0001-01-01T00:00:00-14:00"), Dto("9999-12-31T23:59:59.9999999+14:00"), Dto("1970-01-01T00:00:00+00:00"), null, Dto("2024-03-31T02:30:00.1234567+01:00")]),
        new("c_guid", "UNIQUEIDENTIFIER NULL", Kind.Guid, [G("00000000-0000-0000-0000-000000000000"), G("ffffffff-ffff-ffff-ffff-ffffffffffff"), G("00000000-0000-0000-0000-000000000001"), null, G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0")]),
        new("c_xml", "XML NULL", Kind.Opaque, ["<a/>", "<m n=\"☃\">x &amp; y</m>", "<z>0</z>", null, "<e>\U0001F3DB</e>"], ExactWriteCheck: false),
        new("c_json", "NVARCHAR(MAX) NULL", Kind.Text, ["{}", "{\"a\":[1,2,{\"b\":null}]}", "0", null, "{\"emoji\":\"\U0001F3DB\"}"]),
        new("c_rowversion", "ROWVERSION", Kind.Bytes, null),
        new("c_computed", "AS (CAST([c_smallint] AS INT) * 2) PERSISTED", Kind.Int, null),
    ];

    public override IReadOnlyList<KeyTable> KeyTables { get; } =
    [
        new("k_int", [new("k", "INT", Kind.Int)], [[0], [int.MinValue], [int.MaxValue], [-1]]),
        new("k_bigint", [new("k", "BIGINT", Kind.Int)], [[0L], [long.MinValue], [long.MaxValue]]),
        new("k_tinyint", [new("k", "TINYINT", Kind.Int)], [[(byte)0], [(byte)255]]),
        new("k_nvarchar", [new("k", "NVARCHAR(100)", Kind.Text)], [[""], ["a"], [Emoji], ["with space"], ["0"]]),
        new("k_guid", [new("k", "UNIQUEIDENTIFIER", Kind.Guid)], [[G("00000000-0000-0000-0000-000000000000")], [G("ffffffff-ffff-ffff-ffff-ffffffffffff")], [G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0")]]),
        new("k_datetime2", [new("k", "DATETIME2(7)", Kind.DateTime)], [[Dt("0001-01-01T00:00:00")], [Dt("9999-12-31T23:59:59.9999999")], [Dt("2024-03-10T02:30:00.0000001")]]),
        new("k_dto", [new("k", "DATETIMEOFFSET(7)", Kind.DateTimeOffset)], [[Dto("2024-03-31T02:30:00.1234567+01:00")], [Dto("1970-01-01T00:00:00+00:00")]]),
        new("k_date", [new("k", "DATE", Kind.Date)], [[D("0001-01-01")], [D("9999-12-31")]]),
        new("k_decimal", [new("k", "DECIMAL(18,4)", Kind.Decimal)], [[0m], [-1.5m], [99999999999999.9999m]]),
        new("k_varbinary", [new("k", "VARBINARY(16)", Kind.Bytes)], [[new byte[] { 0 }], [new byte[] { 0xDE, 0xAD }]]),
        new("k_uuid_dt", [new("u", "UNIQUEIDENTIFIER", Kind.Guid), new("d", "DATETIME2(7)", Kind.DateTime)],
            [[G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0"), Dt("2024-03-10T02:30:00.0000001")], [G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0"), Dt("2024-03-10T02:30:00.0000002")], [G("00000000-0000-0000-0000-000000000000"), Dt("0001-01-01T00:00:00")]]),
        new("k_dec_str", [new("d", "DECIMAL(18,4)", Kind.Decimal), new("s", "NVARCHAR(40)", Kind.Text)],
            [[0m, ""], [0m, "a"], [-1.5m, Emoji], [1.25m, "x y"]]),
    ];

    public override IReadOnlyList<(string, string, Kind, object, object)> LedgerColumns { get; } =
    [
        ("l_dt2", "DATETIME2(7)", Kind.DateTime, Dt("2024-03-10T02:30:00.0000001"), Dt("9999-12-31T23:59:59.9999999")),
        ("l_dec", "DECIMAL(38,10)", Kind.Decimal, 999999999999999999.9999999999m, -0.0000000001m),
        ("l_uuid", "UNIQUEIDENTIFIER", Kind.Guid, G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0"), G("ffffffff-ffff-ffff-ffff-fffffffffffe")),
        ("l_tstz", "DATETIMEOFFSET(7)", Kind.DateTimeOffset, Dto("2024-03-31T02:30:00.1234567+01:00"), Dto("2024-10-27T02:30:00.7654321+02:00")),
        ("l_bytes", "VARBINARY(300)", Kind.Bytes, EveryByte, new byte[] { 0, 0, 0 }),
    ];

    public override IEnumerable<string> PreludeDdl => [];

    public override IEnumerable<string> StoreDdl =>
    [
        "CREATE TABLE undo_history (id INT IDENTITY PRIMARY KEY, entity NVARCHAR(200) NOT NULL, entity_id NVARCHAR(400) NOT NULL, op NVARCHAR(20) NOT NULL, actor NVARCHAR(200) NULL, changed_at DATETIME2 NOT NULL, before NVARCHAR(MAX) NULL, after NVARCHAR(MAX) NULL, changed_columns NVARCHAR(MAX) NULL)",
        "CREATE TABLE change_sets (id BIGINT IDENTITY(1,1) PRIMARY KEY, state NVARCHAR(32) NOT NULL, undo_window_expires_at DATETIME2 NOT NULL, requester NVARCHAR(256) NULL, tenant NVARCHAR(128) NULL, tables NVARCHAR(MAX) NOT NULL, created_at DATETIME2 NOT NULL, applied_at DATETIME2 NULL, reversed_at DATETIME2 NULL)",
        "CREATE TABLE change_set_deltas (id BIGINT IDENTITY(1,1) PRIMARY KEY, change_set_id BIGINT NOT NULL REFERENCES change_sets (id), [table] NVARCHAR(256) NOT NULL, pk NVARCHAR(MAX) NOT NULL, op NVARCHAR(16) NOT NULL, inverse_op NVARCHAR(16) NOT NULL, before_image NVARCHAR(MAX) NULL, after_image NVARCHAR(MAX) NULL, created_at DATETIME2 NOT NULL)",
    ];

    public override IEnumerable<string> TrapDdl =>
    [
        """
        CREATE TRIGGER ledger_trap ON ledger AFTER UPDATE AS
        BEGIN
            IF EXISTS (SELECT 1 FROM undo_trap t JOIN inserted i ON i.id = t.id) THROW 50001, 'museum undo trap', 1;
        END
        """,
    ];
}

public sealed partial class PostgresMuseum : ServerMuseum
{
    protected override TestEngine Engine => TestEngine.Postgres;
    public override string Name => "postgres";
    public override string Provider => "postgres";
    public override string Schema => "public";
    public override string IntType => "INT";
    public override string LabelType => "TEXT";

    public override IEnumerable<string> NonFiniteDdl =>
    [
        "CREATE TABLE nonfinite (id INT NOT NULL PRIMARY KEY, v DOUBLE PRECISION NULL, label TEXT NOT NULL)",
        "INSERT INTO nonfinite VALUES (0, '-Infinity', 'neg'), (1, 'Infinity', 'pos'), (2, 'NaN', 'nan'), (3, 1.5, 'finite')",
    ];

    public override IReadOnlyList<(int Id, double? V, string Label)> NonFiniteRows =>
        [(0, double.NegativeInfinity, "neg"), (1, double.PositiveInfinity, "pos"), (2, double.NaN, "nan"), (3, 1.5, "finite")];
    public override string Q(string identifier) => $"\"{identifier}\"";
    public override DbConnection Connect(string cs) => new Npgsql.NpgsqlConnection(cs);
    public override void RegisterFactory() => DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
    public override string AgedClaimSql => "now() - interval '10 minutes'";

    public override IReadOnlyList<MuseumColumn> Columns { get; } =
    [
        new("c_smallint", "SMALLINT NULL", Kind.Int, [short.MinValue, short.MaxValue, (short)0, null, (short)-1]),
        new("c_int", "INTEGER NULL", Kind.Int, [int.MinValue, int.MaxValue, 0, null, -1]),
        new("c_bigint", "BIGINT NULL", Kind.Int, [long.MinValue, long.MaxValue, 0L, null, 9007199254740993L]),
        new("c_serial", "SERIAL", Kind.Int, null),
        new("c_dec", "NUMERIC(38,10) NULL", Kind.Decimal, [-999999999999999999.9999999999m, 999999999999999999.9999999999m, 0m, null, 0.0000000001m]),
        new("c_numeric", "NUMERIC NULL", Kind.Decimal, [-79228162514264337593543950335m, 79228162514264337593543950335m, 0m, null, 0.0000000000000000000000000001m]),
        new("c_float8", "DOUBLE PRECISION NULL", Kind.Double, [double.MinValue, double.MaxValue, -0.0d, null, double.Epsilon]),
        new("c_float4", "REAL NULL", Kind.Single, [float.MinValue, float.MaxValue, -0.0f, null, 1.17549435E-38f]),
        new("c_bool", "BOOLEAN NULL", Kind.Bool, [false, true, false, null, true]),
        new("c_char", "CHAR(5) NULL", Kind.Text, ["", "ZZZZZ", "0", null, "a b"], ExactWriteCheck: false),
        new("c_varchar", "VARCHAR(50) NULL", Kind.Text, ["", new string('Z', 50), " ", null, "tab\tq'\"\\ <&>"]),
        new("c_text", "TEXT NULL", Kind.Text, ["", "max ☃", "0", null, Emoji]),
        new("c_text_sur", "TEXT NULL", Kind.Text, [SurrogateAdjacent, " ", "", null, "😀😀"]),
        new("c_textlong", "TEXT NULL", Kind.Text, ["", "x", "\n", null, LongText]),
        new("c_citext", "CITEXT NULL", Kind.Text, ["", "Museum", "İstanbul", null, "STRASSE"]),
        new("c_bytea", "BYTEA NULL", Kind.Bytes, [Array.Empty<byte>(), Ff300, new byte[] { 0 }, null, EveryByte]),
        new("c_bytealong", "BYTEA NULL", Kind.Bytes, [Array.Empty<byte>(), new byte[] { 1 }, new byte[] { 0 }, null, LongBytes]),
        new("c_date", "DATE NULL", Kind.Date, [D("0001-01-01"), D("9999-12-31"), D("1970-01-01"), null, D("2024-02-29")]),
        new("c_time", "TIME(6) NULL", Kind.Time, [T("00:00:00"), T("23:59:59.999999"), T("00:00:00"), null, T("12:34:56.123456")]),
        new("c_timestamp", "TIMESTAMP(6) NULL", Kind.DateTime, [Dt("0001-01-01T00:00:00"), Dt("9999-12-31T23:59:59.999999"), Dt("1970-01-01T00:00:00"), null, Dt("2024-03-10T02:30:00.000001")]),
        new("c_tstz", "TIMESTAMPTZ(6) NULL", Kind.DateTimeOffset, [Dto("0001-01-01T00:00:00+00:00"), Dto("9999-12-31T23:59:59.999999+00:00"), Dto("1970-01-01T00:00:00+00:00"), null, Dto("2024-03-31T02:30:00.123456+01:00")]),
        new("c_interval", "INTERVAL NULL", Kind.Opaque, ["-178000000 years", "178000000 years", "00:00:00", null, "1 year 2 mons 3 days 04:05:06.789"], ExactWriteCheck: false),
        new("c_uuid", "UUID NULL", Kind.Guid, [G("00000000-0000-0000-0000-000000000000"), G("ffffffff-ffff-ffff-ffff-ffffffffffff"), G("00000000-0000-0000-0000-000000000001"), null, G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0")]),
        new("c_json", "JSON NULL", Kind.Json, ["{}", "{\"a\":[1,2,{\"b\":null}]}", "0", null, "{\"emoji\":\"\U0001F3DB\",\"big\":12345678901234567890}"]),
        new("c_jsonb", "JSONB NULL", Kind.Json, ["{}", "{\"z\":1,\"a\":[true,false]}", "[]", null, "{\"emoji\":\"\U0001F3DB\",\"n\":1.10}"]),
        new("c_xml", "XML NULL", Kind.Opaque, ["<a/>", "<m n=\"☃\">x &amp; y</m>", "<z>0</z>", null, "<e>\U0001F3DB</e>"], ExactWriteCheck: false),
        new("c_intarr", "INTEGER[] NULL", Kind.Opaque, ["{}", "{2147483647,-2147483648}", "{0}", null, "{1,NULL,3}"], ExactWriteCheck: false),
        new("c_textarr", "TEXT[] NULL", Kind.Opaque, ["{}", "{\"a,b\",\"c\\\"d\"}", "{\"\"}", null, "{\U0001F3DB}"], ExactWriteCheck: false),
        new("c_mood", "museum_mood NULL", Kind.Opaque, ["calm", "ecstatic", "calm", null, "café"]),
        new("c_point", "POINT NULL", Kind.Opaque, ["(0,0)", "(1.5,-2.25)", "(0,0)", null, "(-180,90)"], ExactWriteCheck: false),
        new("c_generated", "INTEGER GENERATED ALWAYS AS (c_smallint * 2) STORED", Kind.Int, null),
    ];

    public override IReadOnlyList<KeyTable> KeyTables { get; } =
    [
        new("k_int", [new("k", "INTEGER", Kind.Int)], [[0], [int.MinValue], [int.MaxValue], [-1]]),
        new("k_bigint", [new("k", "BIGINT", Kind.Int)], [[0L], [long.MinValue], [long.MaxValue]]),
        new("k_smallint", [new("k", "SMALLINT", Kind.Int)], [[(short)0], [short.MinValue]]),
        new("k_text", [new("k", "TEXT", Kind.Text)], [[""], ["a"], [Emoji], ["with space"], ["0"]]),
        new("k_uuid", [new("k", "UUID", Kind.Guid)], [[G("00000000-0000-0000-0000-000000000000")], [G("ffffffff-ffff-ffff-ffff-ffffffffffff")], [G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0")]]),
        new("k_timestamp", [new("k", "TIMESTAMP(6)", Kind.DateTime)], [[Dt("0001-01-01T00:00:00")], [Dt("9999-12-31T23:59:59.999999")], [Dt("2024-03-10T02:30:00.000001")]]),
        new("k_tstz", [new("k", "TIMESTAMPTZ(6)", Kind.DateTimeOffset)], [[Dto("2024-03-31T02:30:00.123456+01:00")], [Dto("1970-01-01T00:00:00+00:00")]]),
        new("k_date", [new("k", "DATE", Kind.Date)], [[D("0001-01-01")], [D("9999-12-31")]]),
        new("k_decimal", [new("k", "NUMERIC(18,4)", Kind.Decimal)], [[0m], [-1.5m], [99999999999999.9999m]]),
        new("k_bytea", [new("k", "BYTEA", Kind.Bytes)], [[new byte[] { 0 }], [new byte[] { 0xDE, 0xAD }]]),
        new("k_uuid_dt", [new("u", "UUID", Kind.Guid), new("d", "TIMESTAMP(6)", Kind.DateTime)],
            [[G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0"), Dt("2024-03-10T02:30:00.000001")], [G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0"), Dt("2024-03-10T02:30:00.000002")], [G("00000000-0000-0000-0000-000000000000"), Dt("0001-01-01T00:00:00")]]),
        new("k_dec_str", [new("d", "NUMERIC(18,4)", Kind.Decimal), new("s", "TEXT", Kind.Text)],
            [[0m, ""], [0m, "a"], [-1.5m, Emoji], [1.25m, "x y"]]),
    ];

    public override IReadOnlyList<(string, string, Kind, object, object)> LedgerColumns { get; } =
    [
        ("l_dt2", "TIMESTAMP(6)", Kind.DateTime, Dt("2024-03-10T02:30:00.000001"), Dt("9999-12-31T23:59:59.999999")),
        ("l_dec", "NUMERIC(38,10)", Kind.Decimal, 999999999999999999.9999999999m, -0.0000000001m),
        ("l_uuid", "UUID", Kind.Guid, G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0"), G("ffffffff-ffff-ffff-ffff-fffffffffffe")),
        ("l_tstz", "TIMESTAMPTZ(6)", Kind.DateTimeOffset, Dto("2024-03-31T02:30:00.123456+01:00"), Dto("2024-10-27T02:30:00.654321+02:00")),
        ("l_bytes", "BYTEA", Kind.Bytes, EveryByte, new byte[] { 0, 0, 0 }),
    ];

    public override IEnumerable<string> PreludeDdl =>
    [
        "CREATE EXTENSION IF NOT EXISTS citext",
        "CREATE TYPE museum_mood AS ENUM ('calm', 'ecstatic', 'café')",
    ];

    public override IEnumerable<string> StoreDdl =>
    [
        "CREATE TABLE undo_history (id SERIAL PRIMARY KEY, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT, changed_at TIMESTAMPTZ NOT NULL, before TEXT, after TEXT, changed_columns TEXT)",
        "CREATE TABLE change_sets (id BIGINT GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, state TEXT NOT NULL, undo_window_expires_at TIMESTAMPTZ NOT NULL, requester TEXT, tenant TEXT, tables TEXT NOT NULL, created_at TIMESTAMPTZ NOT NULL, applied_at TIMESTAMPTZ, reversed_at TIMESTAMPTZ)",
        "CREATE TABLE change_set_deltas (id BIGINT GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, change_set_id BIGINT NOT NULL REFERENCES change_sets (id), \"table\" TEXT NOT NULL, pk TEXT NOT NULL, op TEXT NOT NULL, inverse_op TEXT NOT NULL, before_image TEXT, after_image TEXT, created_at TIMESTAMPTZ NOT NULL)",
    ];

    public override IEnumerable<string> TrapDdl =>
    [
        """
        CREATE FUNCTION ledger_trap() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            IF EXISTS (SELECT 1 FROM undo_trap WHERE id = NEW.id) THEN RAISE EXCEPTION 'museum undo trap' USING ERRCODE = 'P0001'; END IF;
            RETURN NEW;
        END $$
        """,
        "CREATE TRIGGER ledger_trap BEFORE UPDATE ON ledger FOR EACH ROW EXECUTE FUNCTION ledger_trap()",
    ];
}

public sealed partial class MySqlMuseum : ServerMuseum
{
    protected override TestEngine Engine => TestEngine.MySql;
    public override string Name => "mysql";
    public override string Provider => "mysql";
    public override string Schema => DatabaseName;
    public override string IntType => "INT";
    public override string LabelType => "VARCHAR(100) CHARACTER SET utf8mb4";
    public override string Q(string identifier) => $"`{identifier}`";
    public override DbConnection Connect(string cs) => new MySqlConnector.MySqlConnection(cs);
    public override void RegisterFactory() => DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
    public override string AgedClaimSql => "UTC_TIMESTAMP(6) - INTERVAL 10 MINUTE";

    public override IReadOnlyList<MuseumColumn> Columns { get; } =
    [
        new("c_tinyint", "TINYINT NULL", Kind.Int, [(sbyte)-128, (sbyte)127, (sbyte)0, null, (sbyte)-1]),
        new("c_tinyint_u", "TINYINT UNSIGNED NULL", Kind.Int, [(byte)0, (byte)255, (byte)0, null, (byte)42]),
        new("c_smallint", "SMALLINT NULL", Kind.Int, [short.MinValue, short.MaxValue, (short)0, null, (short)-1]),
        new("c_smallint_u", "SMALLINT UNSIGNED NULL", Kind.Int, [(ushort)0, ushort.MaxValue, (ushort)0, null, (ushort)42]),
        new("c_mediumint", "MEDIUMINT NULL", Kind.Int, [-8388608, 8388607, 0, null, -1]),
        new("c_int", "INT NULL", Kind.Int, [int.MinValue, int.MaxValue, 0, null, -1]),
        new("c_int_u", "INT UNSIGNED NULL", Kind.Int, [0u, uint.MaxValue, 0u, null, 42u]),
        new("c_bigint", "BIGINT NULL", Kind.Int, [long.MinValue, long.MaxValue, 0L, null, 9007199254740993L]),
        new("c_bigint_u", "BIGINT UNSIGNED NULL", Kind.Int, [0UL, ulong.MaxValue, 0UL, null, 9223372036854775808UL]),
        new("c_dec", "DECIMAL(38,10) NULL", Kind.Decimal, [-999999999999999999.9999999999m, 999999999999999999.9999999999m, 0m, null, 0.0000000001m]),
        new("c_float", "FLOAT NULL", Kind.Single, [-3.40282e+38f, 3.40282e+38f, -0.0f, null, 1.17549435E-38f]),
        new("c_double", "DOUBLE NULL", Kind.Double, [double.MinValue, double.MaxValue, -0.0d, null, double.Epsilon]),
        new("c_bool", "BOOLEAN NULL", Kind.Bool, [false, true, false, null, true]),
        new("c_bit", "BIT(1) NULL", Kind.Bool, [false, true, false, null, true]),
        new("c_char", "CHAR(5) CHARACTER SET utf8mb4 NULL", Kind.Text, ["", "ZZZZZ", "0", null, "a b"], ExactWriteCheck: false),
        new("c_varchar", "VARCHAR(50) CHARACTER SET utf8mb4 NULL", Kind.Text, ["", new string('Z', 50), " ", null, "tab\tq'\"\\ <&>"]),
        new("c_text", "TEXT CHARACTER SET utf8mb4 NULL", Kind.Text, ["", "max ☃", "0", null, Emoji]),
        new("c_text_sur", "VARCHAR(20) CHARACTER SET utf8mb4 NULL", Kind.Text, [SurrogateAdjacent, " ", "", null, "😀😀"]),
        new("c_longtext", "LONGTEXT CHARACTER SET utf8mb4 NULL", Kind.Text, ["", "x", "\n", null, LongText]),
        new("c_binary", "BINARY(4) NULL", Kind.Bytes, [new byte[4], new byte[] { 255, 255, 255, 255 }, new byte[4], null, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }]),
        new("c_varbinary", "VARBINARY(300) NULL", Kind.Bytes, [Array.Empty<byte>(), Ff300, new byte[] { 0 }, null, EveryByte]),
        new("c_blob", "BLOB NULL", Kind.Bytes, [Array.Empty<byte>(), new byte[] { 1 }, new byte[] { 0 }, null, EveryByte]),
        new("c_longblob", "LONGBLOB NULL", Kind.Bytes, [Array.Empty<byte>(), new byte[] { 1 }, new byte[] { 0 }, null, LongBytes]),
        new("c_date", "DATE NULL", Kind.Date, [D("1000-01-01"), D("9999-12-31"), D("1970-01-01"), null, D("2024-02-29")]),
        new("c_time", "TIME(6) NULL", Kind.Time, [T("00:00:00"), T("23:59:59.999999"), T("00:00:00"), null, T("12:34:56.123456")]),
        new("c_datetime", "DATETIME(6) NULL", Kind.DateTime, [Dt("1000-01-01T00:00:00"), Dt("9999-12-31T23:59:59.999999"), Dt("1970-01-01T00:00:00"), null, Dt("2024-03-10T02:30:00.000001")]),
        new("c_timestamp", "TIMESTAMP(6) NULL", Kind.DateTime, [Dt("1970-01-01T00:00:01"), Dt("2038-01-19T03:14:07.999999"), Dt("2000-01-01T00:00:00"), null, Dt("2024-03-10T02:30:00.000001")]),
        new("c_year", "YEAR NULL", Kind.Int, ["1901", "2155", "2000", null, "2024"]),
        new("c_uuid", "CHAR(36) NULL", Kind.Guid, [G("00000000-0000-0000-0000-000000000000"), G("ffffffff-ffff-ffff-ffff-ffffffffffff"), G("00000000-0000-0000-0000-000000000001"), null, G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0")]),
        new("c_json", "JSON NULL", Kind.Json, ["{}", "{\"a\":[1,2,{\"b\":null}]}", "0", null, "{\"emoji\":\"\U0001F3DB\",\"n\":1.10}"]),
        new("c_enum", "ENUM('calm','ecstatic','café') CHARACTER SET utf8mb4 NULL", Kind.Text, ["calm", "ecstatic", "calm", null, "café"]),
        new("c_set", "SET('x','y','z') NULL", Kind.Text, ["", "x,y,z", "x", null, "y,z"]),
        new("c_generated", "INT GENERATED ALWAYS AS (c_smallint * 2) STORED", Kind.Int, null),
    ];

    public override IReadOnlyList<KeyTable> KeyTables { get; } =
    [
        new("k_int", [new("k", "INT", Kind.Int)], [[0], [int.MinValue], [int.MaxValue], [-1]]),
        new("k_bigint", [new("k", "BIGINT", Kind.Int)], [[0L], [long.MinValue], [long.MaxValue]]),
        new("k_bigint_u", [new("k", "BIGINT UNSIGNED", Kind.Int)], [[0UL], [ulong.MaxValue]]),
        new("k_varchar", [new("k", "VARCHAR(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin", Kind.Text)], [[""], ["a"], [Emoji], ["with space"], ["0"]]),
        new("k_uuid", [new("k", "CHAR(36)", Kind.Guid)], [[G("00000000-0000-0000-0000-000000000000")], [G("ffffffff-ffff-ffff-ffff-ffffffffffff")], [G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0")]]),
        new("k_datetime", [new("k", "DATETIME(6)", Kind.DateTime)], [[Dt("1000-01-01T00:00:00")], [Dt("9999-12-31T23:59:59.999999")], [Dt("2024-03-10T02:30:00.000001")]]),
        new("k_date", [new("k", "DATE", Kind.Date)], [[D("1000-01-01")], [D("9999-12-31")]]),
        new("k_decimal", [new("k", "DECIMAL(18,4)", Kind.Decimal)], [[0m], [-1.5m], [99999999999999.9999m]]),
        new("k_varbinary", [new("k", "VARBINARY(16)", Kind.Bytes)], [[new byte[] { 0 }], [new byte[] { 0xDE, 0xAD }]]),
        new("k_uuid_dt", [new("u", "CHAR(36)", Kind.Guid), new("d", "DATETIME(6)", Kind.DateTime)],
            [[G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0"), Dt("2024-03-10T02:30:00.000001")], [G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0"), Dt("2024-03-10T02:30:00.000002")], [G("00000000-0000-0000-0000-000000000000"), Dt("1000-01-01T00:00:00")]]),
        new("k_dec_str", [new("d", "DECIMAL(18,4)", Kind.Decimal), new("s", "VARCHAR(40) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin", Kind.Text)],
            [[0m, ""], [0m, "a"], [-1.5m, Emoji], [1.25m, "x y"]]),
    ];

    public override IReadOnlyList<(string, string, Kind, object, object)> LedgerColumns { get; } =
    [
        ("l_dt2", "DATETIME(6)", Kind.DateTime, Dt("2024-03-10T02:30:00.000001"), Dt("9999-12-31T23:59:59.999999")),
        ("l_dec", "DECIMAL(38,10)", Kind.Decimal, 999999999999999999.9999999999m, -0.0000000001m),
        ("l_uuid", "CHAR(36)", Kind.Guid, G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0"), G("ffffffff-ffff-ffff-ffff-fffffffffffe")),
        ("l_tstz", "TIMESTAMP(6)", Kind.DateTime, Dt("2024-03-31T02:30:00.123456"), Dt("2024-10-27T02:30:00.654321")),
        ("l_bytes", "VARBINARY(300)", Kind.Bytes, EveryByte, new byte[] { 0, 0, 0 }),
    ];

    public override IEnumerable<string> PreludeDdl => [];

    public override IEnumerable<string> StoreDdl =>
    [
        "CREATE TABLE undo_history (id INT AUTO_INCREMENT PRIMARY KEY, entity VARCHAR(200) NOT NULL, entity_id VARCHAR(400) NOT NULL, op VARCHAR(20) NOT NULL, actor VARCHAR(200) NULL, changed_at DATETIME(6) NOT NULL, `before` LONGTEXT NULL, `after` LONGTEXT NULL, changed_columns LONGTEXT NULL)",
        "CREATE TABLE change_sets (id BIGINT AUTO_INCREMENT PRIMARY KEY, state VARCHAR(32) NOT NULL, undo_window_expires_at DATETIME(6) NOT NULL, requester VARCHAR(256) NULL, tenant VARCHAR(128) NULL, tables LONGTEXT NOT NULL, created_at DATETIME(6) NOT NULL, applied_at DATETIME(6) NULL, reversed_at DATETIME(6) NULL)",
        "CREATE TABLE change_set_deltas (id BIGINT AUTO_INCREMENT PRIMARY KEY, change_set_id BIGINT NOT NULL, `table` VARCHAR(256) NOT NULL, pk LONGTEXT NOT NULL, op VARCHAR(16) NOT NULL, inverse_op VARCHAR(16) NOT NULL, before_image LONGTEXT NULL, after_image LONGTEXT NULL, created_at DATETIME(6) NOT NULL, FOREIGN KEY (change_set_id) REFERENCES change_sets (id))",
    ];

    public override IEnumerable<string> TrapDdl =>
    [
        """
        CREATE TRIGGER ledger_trap BEFORE UPDATE ON ledger FOR EACH ROW
        BEGIN
            IF EXISTS (SELECT 1 FROM undo_trap WHERE id = NEW.id) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'museum undo trap'; END IF;
        END
        """,
    ];
}

public sealed partial class SqliteMuseum : MuseumEngine
{
    private string? _path;
    public override string Name => "sqlite";
    public override string Provider => "sqlite";
    public override bool Available => true;
    public override string SkipReason => "";
    public override string Schema => "main";
    // INT, not INTEGER: an INTEGER PRIMARY KEY is the rowid alias, which BifrostQL treats as identity.
    public override string IntType => "INT";
    public override string LabelType => "TEXT";

    // SQLite stores the infinities (9e999 overflows to them) but turns NaN into NULL.
    public override IEnumerable<string> NonFiniteDdl =>
    [
        "CREATE TABLE nonfinite (id INT NOT NULL PRIMARY KEY, v REAL NULL, label TEXT NOT NULL)",
        "INSERT INTO nonfinite VALUES (0, -9e999, 'neg'), (1, 9e999, 'pos'), (3, 1.5, 'finite')",
    ];

    public override IReadOnlyList<(int Id, double? V, string Label)> NonFiniteRows =>
        [(0, double.NegativeInfinity, "neg"), (1, double.PositiveInfinity, "pos"), (3, 1.5, "finite")];
    public override string Q(string identifier) => $"\"{identifier}\"";
    public override DbConnection Connect(string cs) => new SqliteConnection(cs);
    public override void RegisterFactory() => DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
    // The claim is compared as text, so age it in the form Microsoft.Data.Sqlite writes a
    // whole-second DateTimeOffset: "yyyy-MM-dd HH:mm:ss+00:00".
    public override string AgedClaimSql => "strftime('%Y-%m-%d %H:%M:%S+00:00', 'now', '-10 minutes')";

    public override Task<string> CreateDatabaseAsync()
    {
        _path = Path.Combine(Path.GetTempPath(), $"type-museum-{Guid.NewGuid():N}.db");
        return Task.FromResult($"Data Source={_path}");
    }

    public override Task DropDatabaseAsync()
    {
        SqliteConnection.ClearAllPools();
        if (_path is not null && File.Exists(_path)) File.Delete(_path);
        return Task.CompletedTask;
    }

    public override IReadOnlyList<MuseumColumn> Columns { get; } =
    [
        new("c_int", "INT NULL", Kind.Int, [int.MinValue, int.MaxValue, 0, null, -1]),
        new("c_bigint", "BIGINT NULL", Kind.Int, [long.MinValue, long.MaxValue, 0L, null, 9007199254740993L]),
        new("c_dec", "DECIMAL(18,4) NULL", Kind.Decimal, [-99999999999999.9999m, 99999999999999.9999m, 0m, null, 0.0001m], ExactWriteCheck: false),
        // SQLite stores an integral REAL as an integer, so -0.0 comes back as 0: no negative zero here.
        new("c_real", "REAL NULL", Kind.Double, [double.MinValue, double.MaxValue, 0.0d, null, double.Epsilon]),
        new("c_bool", "BOOLEAN NULL", Kind.Bool, [false, true, false, null, true]),
        new("c_text", "TEXT NULL", Kind.Text, ["", "max ☃", "0", null, Emoji]),
        new("c_text_sur", "TEXT NULL", Kind.Text, [SurrogateAdjacent, " ", "", null, "😀😀"]),
        new("c_varchar", "VARCHAR(50) NULL", Kind.Text, ["", new string('Z', 50), " ", null, "tab\tq'\"\\ <&>"]),
        new("c_textlong", "TEXT NULL", Kind.Text, ["", "x", "\n", null, LongText]),
        new("c_blob", "BLOB NULL", Kind.Bytes, [Array.Empty<byte>(), Ff300, new byte[] { 0 }, null, EveryByte]),
        new("c_bloblong", "BLOB NULL", Kind.Bytes, [Array.Empty<byte>(), new byte[] { 1 }, new byte[] { 0 }, null, LongBytes]),
        new("c_date", "DATE NULL", Kind.Date, [D("0001-01-01"), D("9999-12-31"), D("1970-01-01"), null, D("2024-02-29")]),
        new("c_datetime", "DATETIME NULL", Kind.DateTime, [Dt("0001-01-01T00:00:00"), Dt("9999-12-31T23:59:59.9999999"), Dt("1970-01-01T00:00:00"), null, Dt("2024-03-10T02:30:00.0000001")]),
        new("c_uuid", "UUID NULL", Kind.Guid, [G("00000000-0000-0000-0000-000000000000"), G("ffffffff-ffff-ffff-ffff-ffffffffffff"), G("00000000-0000-0000-0000-000000000001"), null, G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0")]),
        new("c_json", "JSON NULL", Kind.Json, ["{}", "{\"a\":[1,2,{\"b\":null}]}", "0", null, "{\"emoji\":\"\U0001F3DB\"}"]),
        new("c_generated", "INTEGER GENERATED ALWAYS AS (c_int / 2) STORED", Kind.Int, null),
    ];

    public override IReadOnlyList<KeyTable> KeyTables { get; } =
    [
        new("k_int", [new("k", "BIGINT", Kind.Int)], [[0L], [long.MinValue], [long.MaxValue], [-1L]]),
        new("k_text", [new("k", "TEXT", Kind.Text)], [[""], ["a"], [Emoji], ["with space"], ["0"]]),
        new("k_uuid", [new("k", "UUID", Kind.Guid)], [[G("00000000-0000-0000-0000-000000000000")], [G("ffffffff-ffff-ffff-ffff-ffffffffffff")], [G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0")]]),
        new("k_datetime", [new("k", "DATETIME", Kind.DateTime)], [[Dt("0001-01-01T00:00:00")], [Dt("9999-12-31T23:59:59.9999999")], [Dt("2024-03-10T02:30:00.0000001")]]),
        new("k_blob", [new("k", "BLOB", Kind.Bytes)], [[new byte[] { 0 }], [new byte[] { 0xDE, 0xAD }]]),
        new("k_uuid_dt", [new("u", "UUID", Kind.Guid), new("d", "DATETIME", Kind.DateTime)],
            [[G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0"), Dt("2024-03-10T02:30:00.0000001")], [G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0"), Dt("2024-03-10T02:30:00.0000002")], [G("00000000-0000-0000-0000-000000000000"), Dt("0001-01-01T00:00:00")]]),
        new("k_dec_str", [new("d", "DECIMAL(18,4)", Kind.Decimal), new("s", "TEXT", Kind.Text)],
            [[0m, ""], [0m, "a"], [-1.5m, Emoji], [1.25m, "x y"]]),
    ];

    public override IReadOnlyList<(string, string, Kind, object, object)> LedgerColumns { get; } =
    [
        ("l_dt2", "DATETIME", Kind.DateTime, Dt("2024-03-10T02:30:00.0000001"), Dt("9999-12-31T23:59:59.9999999")),
        // SQLite has no decimal storage: NUMERIC affinity keeps a fractional value as an IEEE
        // double, so the ledger uses a value a double carries exactly through its shortest text.
        ("l_dec", "DECIMAL(18,4)", Kind.Decimal, 1234567.8901m, -0.0001m),
        ("l_uuid", "UUID", Kind.Guid, G("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0"), G("ffffffff-ffff-ffff-ffff-fffffffffffe")),
        ("l_tstz", "DATETIME", Kind.DateTime, Dt("2024-03-31T02:30:00.1234567"), Dt("2024-10-27T02:30:00.7654321")),
        ("l_bytes", "BLOB", Kind.Bytes, EveryByte, new byte[] { 0, 0, 0 }),
    ];

    public override IEnumerable<string> PreludeDdl => [];

    public override IEnumerable<string> StoreDdl =>
    [
        "CREATE TABLE undo_history (id INTEGER PRIMARY KEY AUTOINCREMENT, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT, changed_at TEXT NOT NULL, before TEXT, after TEXT, changed_columns TEXT)",
        "CREATE TABLE change_sets (id INTEGER PRIMARY KEY AUTOINCREMENT, state TEXT NOT NULL, undo_window_expires_at TEXT NOT NULL, requester TEXT, tenant TEXT, tables TEXT NOT NULL, created_at TEXT NOT NULL, applied_at TEXT, reversed_at TEXT)",
        "CREATE TABLE change_set_deltas (id INTEGER PRIMARY KEY AUTOINCREMENT, change_set_id INTEGER NOT NULL REFERENCES change_sets (id), \"table\" TEXT NOT NULL, pk TEXT NOT NULL, op TEXT NOT NULL, inverse_op TEXT NOT NULL, before_image TEXT, after_image TEXT, created_at TEXT NOT NULL)",
    ];

    public override IEnumerable<string> TrapDdl =>
    [
        """
        CREATE TRIGGER ledger_trap BEFORE UPDATE ON ledger
        WHEN EXISTS (SELECT 1 FROM undo_trap WHERE id = NEW.id)
        BEGIN
            -- A runtime fault (SQLITE_ERROR "integer overflow"), not RAISE(): RAISE reports a
            -- constraint failure, which an undo rightly reads as a conflict, not an interruption.
            SELECT abs(-9223372036854775807 - 1);
        END
        """,
    ];
}
