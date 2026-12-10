using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Dba.Probe;

/// <summary>
/// SQLite: library version, the dbstat virtual table (a build option), and whether the database
/// can be changed: <c>Mode=ReadOnly</c> in the connection string, or a file the process cannot
/// open for writing (spec 1.4, 3.7). Nothing server-side exists, so the server-statistics
/// features are explained as not applicable rather than missing.
/// </summary>
public sealed class SqliteProbe : IDbaProbe
{
    /// <summary>The read-only reason; E2E asserts it as Apply's accessible description.</summary>
    public const string ReadOnlyReason = "This database is open read-only.";

    /// <summary>
    /// Space without the dbstat virtual table (the bundled <c>e_sqlite3</c> has none): object
    /// sizes come from reading the database file and its committed WAL frames
    /// (<see cref="Catalog.SqliteBtreeSizes"/>), which an in-memory database or a file over the
    /// walk's limit cannot give.
    /// </summary>
    public const string NoDbStatSentence =
        "This SQLite build has no dbstat; object sizes are read from the database file and its WAL, up to 1 GB. In-memory databases and larger files show file totals only.";

    public const string NoServerStatistics = "SQLite keeps no server statistics; this view uses what bifrostui ran.";

    public async Task<DbaCapabilities> ProbeAsync(DbaSession session, CancellationToken ct)
    {
        var b = new DbaProbeBuilder(BifrostDbProvider.Sqlite);
        await using var conn = await session.OpenAsync(ct);
        await using (var cmd = session.Command(conn, "SELECT sqlite_version()"))
            b.Version = (string)(await cmd.ExecuteScalarAsync(ct))!;
        b.MajorVersion = DbaProbeBuilder.Major(b.Version);
        b.Edition = "SQLite";

        var dbstat = await b.TryAsync(session, conn, "SELECT 1 FROM dbstat LIMIT 1", ct);
        b.Flag(DbaCapabilityFlags.DbStat, dbstat);

        if (IsReadOnly(session.ConnectionString))
        {
            b.CanWriteDdl = DbaWriteAbility.No;
            b.ReadOnlyReason = ReadOnlyReason;
        }
        else
        {
            b.CanWriteDdl = DbaWriteAbility.Yes;
        }

        if (!dbstat)
        {
            b.Partial(DbaFeatures.Space, DbaReasonCode.BuildOption, NoDbStatSentence);
        }
        b.Partial(DbaFeatures.IndexUsage, DbaReasonCode.NotApplicable, NoServerStatistics);
        b.Partial(DbaFeatures.TopQueries, DbaReasonCode.NotApplicable, NoServerStatistics);
        b.Missing(DbaFeatures.QueryStore, DbaReasonCode.NotApplicable, "Query Store is a SQL Server feature.");
        b.Missing(DbaFeatures.ActualPlans, DbaReasonCode.NotApplicable, "SQLite has no actual plans; Explain shows the query plan.");
        b.Partial(DbaFeatures.Monitor, DbaReasonCode.NotApplicable, "Not applicable: SQLite runs inside bifrostui. File sizes still show.");
        b.Partial(DbaFeatures.Advisor, DbaReasonCode.NotApplicable, "SQLite makes no index suggestions of its own; workload advice still works.");
        b.ServerCaptureMissing(DbaReasonCode.NotApplicable, "SQLite runs inside bifrostui, so only bifrostui's own statements are recorded.");
        return b.Build();
    }

    /// <summary>
    /// <c>Mode=ReadOnly</c>, or a file this process cannot open for writing. Opening the file
    /// for write (shared, nothing written) answers what the OS will allow without touching data.
    /// </summary>
    internal static bool IsReadOnly(string connectionString)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (builder.Mode == SqliteOpenMode.ReadOnly)
            return true;
        var path = builder.DataSource;
        if (string.IsNullOrEmpty(path) || path == ":memory:" || builder.Mode == SqliteOpenMode.Memory || !File.Exists(path))
            return false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch (IOException)
        {
            // A sharing violation says nothing about write permission; the database will decide.
            return false;
        }
    }
}
