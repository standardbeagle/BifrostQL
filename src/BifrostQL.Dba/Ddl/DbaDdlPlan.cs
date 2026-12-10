using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.Ddl;

/// <summary>
/// Statements a renderer built from catalog-resolved names, escaped with the dialect, invariant
/// numbers and constants only (spec 3.3). Stored under a preview token; apply runs exactly these.
/// <paramref name="RunsInTransaction"/> false runs each statement on its own (CONCURRENTLY,
/// VACUUM, OPTIMIZE). <paramref name="IndexBuild"/> names the index the plan builds, so apply can
/// report one a stopped build left behind (a cancelled Postgres <c>CREATE INDEX CONCURRENTLY</c>
/// leaves it INVALID).
/// </summary>
public sealed record DbaDdlPlan(
    string Action,
    IReadOnlyList<string> Statements,
    bool RunsInTransaction,
    IReadOnlyList<string> Warnings,
    bool CanApply,
    string? CannotApplyReason,
    DbaDdlEstimate Estimate,
    DbaIndexBuild? IndexBuild = null,
    int? SessionId = null);

/// <summary>The index a plan creates: its table (by ref) and its name, as the renderer generated it.</summary>
public sealed record DbaIndexBuild(DbaNodeRef Table, string IndexName);
