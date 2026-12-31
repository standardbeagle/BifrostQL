using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Validation;
using BifrostQL.Core.QueryModel;

namespace BifrostQL.Core.Modules;

/// <summary>
/// Binary columns travel as base64 text: reads write a <c>byte[]</c> as base64, and server
/// validation measures a binary value by its decoded base64 length. Writes now decode a base64
/// string bound for a binary column (<c>binary</c>, <c>varbinary</c>, <c>image</c>,
/// <c>bytea</c>, the MySQL blobs) into the bytes it names before it reaches the database.
/// <para>Without this the text itself went to the engine. SQL Server refused it (no implicit
/// nvarchar to varbinary), MySQL refused a <c>binary(n)</c> value as too long, and PostgreSQL
/// stored the base64 characters' ASCII as the bytea value. A string that is not base64 (a
/// PostgreSQL <c>\x..</c> hex literal) is left for the engine to read, as before. Runs once in
/// <see cref="MutationTransformersWrap.TransformAsync"/>, the seam every executing write
/// shares.</para>
/// </summary>
internal static class BinaryInputDecoder
{
    /// <summary>
    /// Replaces each base64 string bound for a binary column with its bytes, in place. A row
    /// version (<see cref="ITypeMapper.IsRowVersion"/>) is one too: a delete compares it, and SQL
    /// Server converts no text to <c>rowversion</c>.
    /// </summary>
    public static void Decode(IDbTable table, Dictionary<string, object?> data, ITypeMapper types)
    {
        List<(string Key, byte[] Bytes)>? decoded = null;
        foreach (var (key, value) in data)
        {
            if (value is not string text
                || !table.ColumnLookup.TryGetValue(key, out var column)
                || !(ValidationRules.IsBinaryType(column.DataType) || types.IsRowVersion(column.DataType)))
                continue;
            if (TryDecode(text, out var bytes))
                (decoded ??= new()).Add((key, bytes));
        }
        if (decoded is null)
            return;
        foreach (var (key, bytes) in decoded)
            data[key] = bytes;
    }

    /// <summary>
    /// A filter or key value compared with a binary column, a row version
    /// (<see cref="ISqlDialect.IsRowVersion"/>) included: a base64 string (or each base64
    /// string of an <c>_in</c>/<c>_between</c> list) becomes the bytes it names, so the comparison
    /// is with the stored bytes. Anything else, and every value for a non-binary column, is
    /// returned as it was.
    /// </summary>
    public static object? DecodeFilterValue(string? columnType, object? value, ISqlDialect dialect)
    {
        if (!ValidationRules.IsBinaryType(columnType) && (columnType is null || !dialect.IsRowVersion(columnType)))
            return value;
        return value switch
        {
            string text => TryDecode(text, out var bytes) ? bytes : text,
            IEnumerable<object?> list => list.Select(v => v is string t && TryDecode(t, out var b) ? b : v).ToList(),
            _ => value,
        };
    }

    private static bool TryDecode(string text, out byte[] bytes)
    {
        var buffer = new byte[(text.Length / 4 + 1) * 3];
        if (Convert.TryFromBase64String(text, buffer, out var length))
        {
            bytes = buffer.AsSpan(0, length).ToArray();
            return true;
        }
        bytes = [];
        return false;
    }
}
