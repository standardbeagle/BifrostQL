using System.Runtime.CompilerServices;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;

namespace BifrostQL.Core.Modules.StateAudit;

/// <summary>
/// The parsed <c>state-audit</c> configuration of one state-machine table: whether a transition's
/// audit row is written in the write's own transaction, where, and into which columns. The
/// transition check, the writer, the after-commit observer and <see cref="ModelConfigValidator"/>
/// all read it here, so a table that loads is a table the writer can write for.
/// </summary>
public sealed class StateAuditConfig
{
    /// <summary>The table does not write its audit row in the transaction.</summary>
    public static readonly StateAuditConfig AfterCommit = new(false, string.Empty, new Dictionary<string, string>());

    private static readonly IReadOnlyDictionary<string, string> DefaultColumns = ParseColumns(MetadataKeys.StateMachine.DefaultAuditColumns);

    private static readonly ConditionalWeakTable<IDbTable, StateAuditConfig> ByTable = new();

    private readonly string _targetName;

    private StateAuditConfig(bool inTransaction, string targetName, IReadOnlyDictionary<string, string> columns)
    {
        InTransaction = inTransaction;
        _targetName = targetName;
        Columns = columns;
    }

    /// <summary>True when a transition commits only together with its audit row.</summary>
    public bool InTransaction { get; }

    /// <summary>The audit table's name as configured.</summary>
    public string TargetName => _targetName;

    /// <summary>Audit field (<see cref="MetadataKeys.StateMachine.AuditField"/>) to audit-table column.</summary>
    public IReadOnlyDictionary<string, string> Columns { get; }

    /// <summary>The column a caller's transition reason is stored in; null when none is declared.</summary>
    public string? ReasonColumn => Columns.GetValueOrDefault(MetadataKeys.StateMachine.AuditField.Reason);

    /// <summary>
    /// The configuration of <paramref name="table"/>, with <c>:root</c>'s values already stamped
    /// on it at load; <see cref="AfterCommit"/> for a table with no state machine. Throws
    /// <see cref="InvalidOperationException"/> for a mode or a column list it cannot read.
    /// </summary>
    public static StateAuditConfig For(IDbTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        return ByTable.GetValue(table, Parse);
    }

    /// <summary>
    /// The audit table in <paramref name="model"/>, a hidden table included (its rows are the
    /// engine's to write whoever may read them); null when the model has no such table.
    /// </summary>
    public IDbTable? FindTarget(IDbModel model)
        => ModelTableReference.Find(model, _targetName) ?? ModelTableReference.Find(model.HiddenTables, _targetName);

    /// <summary>Reads a <c>state-audit</c> value: true for <c>in-transaction</c>. Absent means after commit.</summary>
    public static bool ParseMode(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        null or MetadataKeys.StateMachine.AuditAfterCommit => false,
        MetadataKeys.StateMachine.AuditInTransaction => true,
        _ => throw new InvalidOperationException(
            $"must be '{MetadataKeys.StateMachine.AuditAfterCommit}' or '{MetadataKeys.StateMachine.AuditInTransaction}'"),
    };

    private static StateAuditConfig Parse(IDbTable table)
    {
        if (!ParseMode(table.GetMetadataValue(MetadataKeys.StateMachine.Audit))
            || StateMachineConfigCollector.FromTable(table) is null)
            return AfterCommit;

        var target = table.GetMetadataValue(MetadataKeys.StateMachine.AuditTable) ?? MetadataKeys.StateMachine.DefaultAuditTable;
        if (string.IsNullOrWhiteSpace(target))
            throw new InvalidOperationException($"'{MetadataKeys.StateMachine.AuditTable}' is empty");
        var columns = table.GetMetadataValue(MetadataKeys.StateMachine.AuditColumns);
        return new StateAuditConfig(true, target.Trim(), columns is null ? DefaultColumns : ParseColumns(columns));
    }

    /// <summary>Parses a <c>field=column, field=column</c> list. Each field and each column appears once.</summary>
    internal static IReadOnlyDictionary<string, string> ParseColumns(string raw)
    {
        var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = entry.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
                throw new InvalidOperationException($"'{entry}' is not 'field=column'");
            var field = MetadataKeys.StateMachine.AuditField.All
                .FirstOrDefault(f => string.Equals(f, parts[0], StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException(
                    $"'{parts[0]}' is not an audit field; use one of {string.Join(", ", MetadataKeys.StateMachine.AuditField.All)}");
            if (columns.Values.Contains(parts[1], StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"column '{parts[1]}' is listed more than once");
            if (!columns.TryAdd(field, parts[1]))
                throw new InvalidOperationException($"field '{field}' is listed more than once");
        }
        return columns.Count > 0
            ? columns
            : throw new InvalidOperationException($"'{MetadataKeys.StateMachine.AuditColumns}' names no column");
    }
}
