using System;
using System.Globalization;
using System.Linq;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Approval;

namespace BifrostQL.Core.Modules.Deferred;

/// <summary>
/// Parsed per-table reversible-deferred-effects configuration. A table without
/// <c>deferrable</c> returns <see cref="None"/> even if it carries partial deferred
/// metadata: only the explicit marker may opt a table into the undo contract.
/// </summary>
public sealed class DeferredConfig
{
    /// <summary>The no-deferred-effects sentinel for tables that have not opted in.</summary>
    public static readonly DeferredConfig None = new(undoWindow: null, DeferredEventHold.None, review: null);

    private DeferredConfig(TimeSpan? undoWindow, DeferredEventHold eventHold, DeferredReview? review)
    {
        UndoWindow = undoWindow;
        EventHold = eventHold;
        Review = review;
    }

    /// <summary>Whether the table explicitly permits reversible deferred effects.</summary>
    public bool IsDeferrable => UndoWindow.HasValue;

    /// <summary>The explicitly configured interval during which a change can be reversed.</summary>
    public TimeSpan? UndoWindow { get; }

    /// <summary>Whether outbound events remain held until the change becomes final.</summary>
    public bool HoldEvents => EventHold != DeferredEventHold.None;
    public DeferredEventHold EventHold { get; }

    /// <summary>Who may approve or reject a held change. Non-null exactly when <see cref="EventHold"/> is until-approved.</summary>
    internal DeferredReview? Review { get; }

    /// <summary>
    /// Whether a held change set over <paramref name="tables"/> ends by review: true when any of
    /// them is until-approved, since one transaction is approved or rejected whole. The timed
    /// release skips exactly these sets and the review queue shows exactly these, so every held
    /// set has a way to end.
    /// </summary>
    internal static bool AwaitsReview(IEnumerable<IDbTable> tables) => tables.Any(table => FromTable(table).Review is not null);

    /// <summary>
    /// True when <paramref name="table"/> is the reverse-delta store
    /// (<see cref="MetadataKeys.Deferred.ChangeSetDelta.Table"/>) of a model with at least one
    /// deferrable table, hidden or not. Its rows hold full before/after images of every deferrable table's rows,
    /// across tenants and outside those tables' policies, so no API read may reach it: the
    /// deferred-effects hook and the undo, release and review engines read it with direct SQL.
    /// <see cref="FilterTransformersWrap"/> refuses every read, the read twin of the write refusal
    /// in <c>TableMutationPipeline.GuardNotHistoryTarget</c>. In a model with no
    /// deferrable table <see cref="EngineTables"/> decides what is served of the store.
    /// </summary>
    internal static bool IsDeltaStore(IDbModel model, IDbTable table)
    {
        if (!string.Equals(table.DbName, MetadataKeys.Deferred.ChangeSetDelta.Table, StringComparison.OrdinalIgnoreCase)
            || ModelTableReference.Find(model, MetadataKeys.Deferred.ChangeSetDelta.Table) is not { } store
            || !string.Equals(store.TableSchema, table.TableSchema, StringComparison.OrdinalIgnoreCase))
            return false;
        return UsesUndo(model.Tables.Concat(model.HiddenTables));
    }

    /// <summary>Whether any of a model's <paramref name="tables"/>, hidden or not, is deferrable. Metadata that does not parse counts.</summary>
    internal static bool UsesUndo(IEnumerable<IDbTable> tables) => tables.Any(table =>
    {
        try { return FromTable(table).IsDeferrable; }
        catch (InvalidOperationException) { return true; } // unparseable: fail closed
    });

    /// <summary>
    /// Parses one table's deferred-effects metadata. A marked table requires an explicit,
    /// positive <c>undo-window</c>; there is deliberately no default window.
    /// </summary>
    public static DeferredConfig FromTable(IDbTable table)
    {
        ArgumentNullException.ThrowIfNull(table);

        var marker = table.GetMetadataValue(MetadataKeys.Deferred.Deferrable);
        if (string.IsNullOrWhiteSpace(marker))
            return None;

        if (!string.Equals(marker.Trim(), MetadataKeys.Deferred.Enabled, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"'{MetadataKeys.Deferred.Deferrable}' on '{table.TableSchema}.{table.DbName}' must be '{MetadataKeys.Deferred.Enabled}'.");

        var undoWindow = ParseDuration(table, table.GetMetadataValue(MetadataKeys.Deferred.UndoWindow));
        var holdEvents = ParseHoldEvents(table.GetMetadataValue(MetadataKeys.Deferred.HoldEvents), table);
        return new DeferredConfig(undoWindow, holdEvents,
            holdEvents == DeferredEventHold.UntilApproved ? ParseReview(table) : null);
    }

    private static TimeSpan ParseDuration(IDbTable table, string? raw)
    {
        var token = raw?.Trim();
        if (string.IsNullOrEmpty(token) || token.Length < 2)
            throw InvalidDuration(table, raw ?? string.Empty, "a duration is required");

        var unit = char.ToLowerInvariant(token[^1]);
        if (!int.TryParse(token[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value <= 0)
            throw InvalidDuration(table, token, "the magnitude must be a positive integer");

        try
        {
            return unit switch
            {
                'd' => TimeSpan.FromDays(value),
                'h' => TimeSpan.FromHours(value),
                _ => throw InvalidDuration(table, token, $"'{token[^1]}' is not a recognized unit"),
            };
        }
        catch (Exception exception) when (exception is OverflowException or ArgumentOutOfRangeException)
        {
            throw InvalidDuration(table, token, "the window is too large to represent");
        }
    }

    private static DeferredEventHold ParseHoldEvents(string? raw, IDbTable table)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return DeferredEventHold.None;

        if (string.Equals(raw.Trim(), MetadataKeys.Deferred.Enabled, StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw.Trim(), MetadataKeys.Deferred.HoldUntilWindow, StringComparison.OrdinalIgnoreCase))
            return DeferredEventHold.UntilWindow;
        if (string.Equals(raw.Trim(), MetadataKeys.Deferred.HoldUntilApproved, StringComparison.OrdinalIgnoreCase))
            return DeferredEventHold.UntilApproved;

        throw new InvalidOperationException(
            $"'{MetadataKeys.Deferred.HoldEvents}' on '{table.TableSchema}.{table.DbName}' must be 'until-window' or 'until-approved' when present.");
    }

    // The review queue authorizes approve and reject against the table's approver role. Without
    // one, every approve and reject is refused, so the held events could never be released:
    // refuse the config at load instead (there is no default approver role).
    private static DeferredReview ParseReview(IDbTable table)
    {
        var approverRole = ApprovalConfig.ParseApproverRole(table)
            ?? throw new InvalidOperationException(
                $"'{MetadataKeys.Deferred.HoldEvents}: {MetadataKeys.Deferred.HoldUntilApproved}' on " +
                $"'{table.TableSchema}.{table.DbName}' requires an '{MetadataKeys.Approval.ApproverRole}': " +
                "without one no reviewer can approve or reject the held change.");
        return new DeferredReview(approverRole, ApprovalConfig.ParseSelfApprove(table));
    }

    private static InvalidOperationException InvalidDuration(IDbTable table, string token, string detail) =>
        new(
            $"'{MetadataKeys.Deferred.UndoWindow}' on '{table.TableSchema}.{table.DbName}' has an invalid duration '{token}': {detail}. " +
            "Use a positive integer followed by 'd' (days) or 'h' (hours), e.g. '90d' or '12h'.");
}

/// <summary>The reviewer rule of an <c>until-approved</c> hold: the grant a reviewer needs, and whether the requester may review.</summary>
internal sealed record DeferredReview(string ApproverRole, bool SelfApprove);

public enum DeferredEventHold { None, UntilWindow, UntilApproved }
