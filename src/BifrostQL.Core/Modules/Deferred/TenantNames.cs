using System.Data.Common;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using RowKey = BifrostQL.Core.Modules.Deferred.DeferredErasedRows.RowKey;

namespace BifrostQL.Core.Modules.Deferred;

/// <summary>
/// Names the tenant that a stored row held, so that equal names are one tenant to the row's table: a name is the
/// column's canonical value, and of two texts that its collation takes for one the first asked for names both.
/// </summary>
internal sealed class TenantNames(IDbModel model, ISqlDialect dialect)
{
    /// <summary>The name for every row of a table without a tenant column.</summary>
    public const string Unscoped = "";

    private const string NoTenant = "null";

    private readonly Dictionary<(IDbTable Table, string Folded), List<string>> _texts = new();

    /// <summary>
    /// The tenant value in a row's stored image, to be named with <see cref="OfAsync"/>. <c>Read</c> is false when the
    /// image does not say.
    /// </summary>
    public readonly record struct Stored(IDbTable? Table, ColumnDto? Column, bool Read, object? Value);

    public Stored In(IDbTable? table, string? image)
    {
        if (table is null || HistoryConfig.ResolveTenantScopeColumn(table) is not { } name)
            return new Stored(null, null, Read: true, null);
        var read = image is not null && table.ColumnLookup.ContainsKey(name)
            ? RowKey.CanonicalValuesOf(model, new[] { table.ColumnLookup[name] }, image)
            : null;
        return read is null ? default : new Stored(table, table.ColumnLookup[name], Read: true, read[name]);
    }

    /// <summary>The same for a row's tenant value as read from <paramref name="table"/>.</summary>
    public Stored Of(IDbTable table, object? value)
        => HistoryConfig.ResolveTenantScopeColumn(table) is not { } name ? In(null, null)
            : In(table, JsonSerializer.Serialize(new Dictionary<string, object?> { [name] = value }));

    /// <summary>The tenant's name; null when the image did not say.</summary>
    public async ValueTask<string?> OfAsync(DbConnection connection, DbTransaction? transaction, Stored stored, CancellationToken cancellationToken)
    {
        if (!stored.Read)
            return null;
        if (stored.Table is null)
            return Unscoped;
        if (stored.Value is not string text)
            return stored.Value is null ? NoTenant : $"={JsonSerializer.Serialize(stored.Value)}";

        var folded = RowKey.Fold(text);
        if (!_texts.TryGetValue((stored.Table, folded), out var known))
            _texts[(stored.Table, folded)] = known = new List<string>();
        if (known.Contains(text, StringComparer.Ordinal))
            return $"={text}";
        foreach (var other in known)
            if (await ColumnEquality.HoldsAsync(connection, transaction, dialect, stored.Table, stored.Column!, other, text, cancellationToken))
                return $"={other}";
        known.Add(text);
        return $"={text}";
    }
}
