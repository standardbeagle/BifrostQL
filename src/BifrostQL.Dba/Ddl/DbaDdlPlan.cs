using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.Ddl;

/// <summary>
/// Statements a renderer built from catalog-resolved names, escaped with the dialect, invariant
/// numbers and constants only (spec 3.3). Stored under a preview token; apply runs exactly these.
/// <paramref name="RunsInTransaction"/> false runs each statement on its own (CONCURRENTLY,
/// VACUUM, OPTIMIZE). <paramref name="InvalidOnCancel"/> names the index a cancelled Postgres
/// <c>CREATE INDEX CONCURRENTLY</c> leaves INVALID.
/// </summary>
public sealed record DbaDdlPlan(
    string Action,
    IReadOnlyList<string> Statements,
    bool RunsInTransaction,
    IReadOnlyList<string> Warnings,
    bool CanApply,
    string? CannotApplyReason,
    DbaDdlEstimate Estimate,
    DbaNodeRef? InvalidOnCancel = null);
