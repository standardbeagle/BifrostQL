using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;

namespace BifrostQL.Core.Resolvers;

/// <summary>
/// The capability that lets a <see cref="MutationIntent"/> write a <c>visibility: hidden</c>
/// column. Without it the mutation intent seam refuses a write that names one, with the policy
/// column-write denial, because a hidden column is not part of any published shape: GraphQL
/// input types, <c>_dbSchema</c> and the adapters' read projection all leave it out.
///
/// <para><b>Why a capability, not a bool.</b> Every protocol adapter, MCP tool and host caller
/// writes through the same executor, so a public bool would let any of them write a hidden
/// column by setting it. This type has no public constructor and no public instance: a value
/// comes only from BifrostQL.Core's own engine writers, which replay or rewrite stored row data
/// that legitimately holds hidden columns (the crypto re-encryption sweep, the deferred undo
/// engine, the approval replay), and from the first-party assemblies on Core's
/// <c>InternalsVisibleTo</c> list. Same shape as <see cref="HiddenTableAccess"/>, which also
/// implies this capability for the hidden table it opens.</para>
/// </summary>
public sealed class HiddenColumnWrite
{
    internal static readonly HiddenColumnWrite Granted = new();

    private HiddenColumnWrite() { }

    /// <summary>
    /// Refuses <paramref name="data"/> when it names a hidden column of <paramref name="table"/>
    /// (by database or GraphQL name). The wire text is the policy column-write denial: it names
    /// no column, and answers like the pipeline's own write denial (invariant 9).
    /// </summary>
    internal static void Refuse(IDbTable table, IEnumerable<string> data, string? endpoint, string site)
    {
        foreach (var name in data)
        {
            if (string.IsNullOrWhiteSpace(name))
                continue;
            if (!table.ColumnLookup.TryGetValue(name, out var column)
                && !table.GraphQlLookup.TryGetValue(name, out column))
                continue;
            if (column.CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden))
                throw BifrostErrorSink.Sanitized(
                    PolicyMutationTransformer.ColumnWriteDeniedMessage,
                    $"Mutation intent on endpoint '{endpoint}' writes hidden column '{table.DbName}.{column.DbName}'.",
                    site,
                    BifrostExecutionError.AccessDeniedCode);
        }
    }
}
