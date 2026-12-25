using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers.BulkBatch;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Modules;

/// <summary>
/// One row's concurrency check while a batch is planned, for a statement its rows share. A filter
/// holds one version, so rows read at different versions could not share it. A whole-number token is
/// written one higher than the client read it, so the statement can compare each stored version with
/// the row's own staged value instead. <see cref="ConcurrencyMutationTransformer"/> hands the check
/// over (<see cref="TryTake"/>), and the plan builder puts it on the statement (<see cref="TryRender"/>).
/// </summary>
internal sealed class StagedVersionGuard
{
    // Types whose stored value is exactly the staged one, with the highest value they hold. Decimals
    // round on their way into the staging table, and a server may clamp what a type cannot hold.
    private static readonly Dictionary<string, long> Highest = new(StringComparer.Ordinal)
    {
        ["smallint"] = short.MaxValue,
        ["int"] = int.MaxValue,
        ["integer"] = int.MaxValue,
        ["bigint"] = long.MaxValue,
    };

    private string? _column;
    private long _next;

    /// <summary>
    /// Takes over the check that <paramref name="column"/> still holds <paramref name="clientVersion"/>.
    /// False when the staged value cannot stand for it: the caller then filters on the version itself.
    /// </summary>
    public bool TryTake(ColumnDto column, object clientVersion)
    {
        if (_column is not null || column.IsPrimaryKey
            || !Highest.TryGetValue(StringNormalizer.NormalizeType(column.DataType), out var highest)
            || clientVersion is not (byte or sbyte or short or ushort or int or uint or long))
            return false;
        var version = Convert.ToInt64(clientVersion);
        // An unsigned column has no value below zero to subtract to.
        if (version < 0 || version >= highest)
            return false;
        (_column, _next) = (column.ColumnName, version + 1);
        return true;
    }

    /// <summary>
    /// The check as a suffix of the shared statement's WHERE clause, the same text for every row, or
    /// empty when none was taken. False when the row is not staged with the value the check reads: a
    /// later transformer rewrote the token, and only the row's own statement can check it.
    /// </summary>
    public bool TryRender(ISqlDialect dialect, IReadOnlyDictionary<string, object?> staged, out string whereSuffix)
    {
        whereSuffix = "";
        if (_column is null)
            return true;
        if (!staged.TryGetValue(_column, out var value) || value is not long next || next != _next)
            return false;
        whereSuffix = $" AND (t.{dialect.EscapeIdentifier(_column)} = " +
                      $"s.{dialect.EscapeIdentifier(StagedBulkBatchExecutorBase.StagedColumn(_column))} - 1)";
        return true;
    }
}
