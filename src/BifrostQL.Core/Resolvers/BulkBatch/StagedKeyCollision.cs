using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.QueryModel;
using static BifrostQL.Core.Resolvers.BulkBatch.StagedBulkBatchExecutorBase;

namespace BifrostQL.Core.Resolvers.BulkBatch
{
    /// <summary>
    /// Finds two staged rows of one op-group whose keys the DATABASE takes for the same key: two
    /// spellings under a collation that ignores case, accents or trailing spaces, <c>1.0</c> and
    /// <c>1.00</c> in a numeric column, two values the column rounds to one. Core compares keys as
    /// text and can't see these, and a joined UPDATE would write the target row once, with whichever
    /// staged row the engine picks, while every staged row counts as matched: a lost update with no
    /// error. The staging columns are clones of the target's, so grouping them compares keys as the
    /// join does. It runs as the last step of staging, before anything is written, and a hit throws
    /// <see cref="BulkBatchKeyCollisionException"/>, so the batch runs row by row in document order.
    /// </summary>
    public static class StagedKeyCollision
    {
        /// <summary>One query per distinct key-column set, over the update and delete groups that hold more than one row.</summary>
        public static IReadOnlyList<string> BuildSql(ISqlDialect dialect, string stagingName, BulkBatchPlan plan)
        {
            var rows = new Dictionary<int, int>(plan.Rows.CountBy(r => r.Group));
            return plan.Groups
                .Where(g => g.Op != BulkOpCode.Insert && g.KeyColumns.Count > 0 && rows.GetValueOrDefault(g.Id) > 1)
                .GroupBy(g => string.Join("\u0000", g.KeyColumns), StringComparer.OrdinalIgnoreCase)
                .Select(sameKeys =>
                {
                    var group = $"s.{dialect.EscapeIdentifier(GroupColumn)}";
                    var keys = string.Join(", ", sameKeys.First().KeyColumns.Select(c => $"s.{dialect.EscapeIdentifier(StagedColumn(c))}"));
                    return $"SELECT CASE WHEN EXISTS (SELECT 1 FROM {dialect.EscapeIdentifier(stagingName)} s " +
                           $"WHERE {group} IN ({string.Join(", ", sameKeys.Select(g => g.Id))}) " +
                           $"GROUP BY {group}, {keys} HAVING COUNT(*) > 1) THEN 1 ELSE 0 END;";
                })
                .ToList();
        }

        /// <summary>Throws <see cref="BulkBatchKeyCollisionException"/> when two staged rows of a group share a key.</summary>
        public static async Task RefuseAsync(
            DbConnection connection, DbTransaction? transaction, ISqlDialect dialect, string stagingName, BulkBatchPlan plan, CancellationToken ct)
        {
            foreach (var sql in BuildSql(dialect, stagingName, plan))
            {
                await using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = sql;
                if (Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) != 0)
                    throw new BulkBatchKeyCollisionException(plan);
            }
        }
    }

    /// <summary>
    /// Two staged rows name one target row, though their key values differ as text. Nothing was
    /// written; the per-row path applies them in document order. An expected outcome, not a fault.
    /// </summary>
    public sealed class BulkBatchKeyCollisionException : BulkBatchStagingException
    {
        public BulkBatchKeyCollisionException(BulkBatchPlan plan)
            : base($"Two actions of the batch for '{plan.TableSchema}.{plan.TableDbName}' have keys the database compares as equal.", null) { }
    }

    /// <summary>
    /// The target may drop an inserted row without an error, and a set-based statement does not say
    /// which one. Nothing was written; the per-row path counts each row. An expected outcome, not a fault.
    /// </summary>
    internal sealed class BulkBatchDropsRowsException : BulkBatchStagingException
    {
        public BulkBatchDropsRowsException(BulkBatchPlan plan)
            : base($"A unique index of '{plan.TableSchema}.{plan.TableDbName}' ignores duplicate rows.", null) { }
    }
}
