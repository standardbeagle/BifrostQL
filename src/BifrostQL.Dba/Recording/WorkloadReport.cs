using BifrostQL.Core.Resolvers;

namespace BifrostQL.Dba.Recording;

/// <summary>What the console and builder handlers report about a statement they ran (spec 2e).</summary>
public static class WorkloadReport
{
    /// <summary>A failed statement's error text: the driver's message stays out (it can quote the caller's SQL or the server's name).</summary>
    public const string Failed = "The statement failed.";

    /// <summary>Rows returned, or rows affected for a statement that returns none.</summary>
    public static long Rows(RawSqlResult result) => result.Columns.Count > 0 ? result.Rows.Count : result.RowsAffected;
}
