using BifrostQL.Core.Resolvers;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Ddl;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;
using BifrostQL.Server.Logging;

namespace BifrostQL.Dba.Maintenance;

/// <summary>
/// What the maintenance renderers share (spec 2b, 3.3): the "not on this engine" answer, the
/// lookup-miss refusal, the time class from a size, and the plan record. Statement text is built
/// by each engine's pure <c>Render</c> from catalog-resolved names only, quoted with the dialect.
/// </summary>
public static class MaintenanceDdl
{
    public const string MissingObjectMessage = "This object no longer exists. Refresh the tree.";

    /// <summary>A maintenance action this engine does not have (an explanation card, not an error).</summary>
    public static DbaSection<DbaDdlPlan> NotOnThisEngine(string action, string offered) =>
        DbaSection<DbaDdlPlan>.Missing(DbaUnavailable.NotApplicable(DbaFeatures.Maintenance,
            $"{Verb(action)} is not a maintenance action on this database engine; it offers {offered}."));

    public static Exception Missing(DbaNodeRef node) =>
        BifrostErrorSink.LookupMiss(MissingObjectMessage,
            $"dba-ddl-preview: target {LogText.Escape(node.Id)} did not resolve.", "DbaMaintenanceDdl");

    /// <summary>A rough time class from the bytes the statements rewrite.</summary>
    public static string BuildClass(long? bytes) => bytes switch
    {
        null => "unknown",
        < 256L * 1024 * 1024 => "seconds",
        < 16L * 1024 * 1024 * 1024 => "minutes",
        _ => "hours",
    };

    public static DbaSection<DbaDdlPlan> Plan(
        string action, IReadOnlyList<string> statements, bool runsInTransaction, IReadOnlyList<string> warnings,
        string? cannotApplyReason, long? sizeBytes) =>
        DbaSection<DbaDdlPlan>.Ok(new DbaDdlPlan(
            action, statements, runsInTransaction, warnings.Distinct(StringComparer.Ordinal).ToList(),
            cannotApplyReason is null, cannotApplyReason, new DbaDdlEstimate(sizeBytes, BuildClass(sizeBytes))));

    public static string Verb(string action) => IndexHealth.IndexHealthAssembler.Verb(action);

    /// <summary>Requires a target list (the bridge caps it); a maintenance action needs at least one.</summary>
    public static void RequireTargets(DbaDdlPreviewRequest request)
    {
        if (request.Targets.Count == 0)
            throw new ArgumentException("dba-ddl-preview: name at least one target.");
    }

    public static DbaNodeId Parse(DbaNodeRef node, Core.Model.BifrostDbProvider engine) => DbaNodeRefCodec.Parse(node, engine);
}
