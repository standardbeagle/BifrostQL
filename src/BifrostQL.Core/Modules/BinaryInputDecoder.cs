using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Validation;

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
    /// <summary>Replaces each base64 string bound for a binary column with its bytes, in place.</summary>
    public static void Decode(IDbTable table, Dictionary<string, object?> data)
    {
        List<(string Key, byte[] Bytes)>? decoded = null;
        foreach (var (key, value) in data)
        {
            if (value is not string text
                || !table.ColumnLookup.TryGetValue(key, out var column)
                || !ValidationRules.IsBinaryType(column.DataType))
                continue;
            var buffer = new byte[(text.Length / 4 + 1) * 3];
            if (Convert.TryFromBase64String(text, buffer, out var length))
                (decoded ??= new()).Add((key, buffer.AsSpan(0, length).ToArray()));
        }
        if (decoded is null)
            return;
        foreach (var (key, bytes) in decoded)
            data[key] = bytes;
    }
}
