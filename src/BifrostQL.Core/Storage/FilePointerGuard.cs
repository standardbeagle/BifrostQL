using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Storage;

/// <summary>
/// A pointer the engine replays from a row image it captured itself (an approved change, an undo,
/// a re-encryption), so it is written as it was stored.
/// </summary>
internal sealed record StoredFilePointer(object Value);

/// <summary>
/// A file column's value names an object in storage, and every reader of the column (download, blob
/// serving, S3, delete) acts on the object it names. So a caller may not choose it: a file column
/// takes a value only from the server, or the value the same row already holds.
///
/// <para>The server's values are told apart by their CLR type, <see cref="FileMetadata"/> or
/// <see cref="StoredFilePointer"/>. No wire format produces either, so neither can be sent.</para>
///
/// <para><see cref="MutationTransformersWrap"/> runs this on every write, so no write path and no
/// host transformer list is without it.</para>
/// </summary>
internal static partial class FilePointerGuard
{
    /// <summary>Marks the file columns of a captured row image as the engine's own (<see cref="StoredFilePointer"/>).</summary>
    public static void TrustStored(IDbTable table, IDictionary<string, object?> image)
    {
        foreach (var column in table.Columns)
            if (image.TryGetValue(column.ColumnName, out var value) && value is not null)
                image[column.ColumnName] = AsStored(table, column, value);
    }

    /// <summary>One value of <see cref="TrustStored"/>; a column that holds no file keeps its plain value.</summary>
    public static object AsStored(IDbTable table, ColumnDto column, object value)
        => IsFileColumn(table, column) ? new StoredFilePointer(value) : value;

    /// <summary>
    /// Replaces the server's pointers in <paramref name="data"/> (database-named) with the text to
    /// store, and returns the columns whose value the caller chose and may not have, to be judged by
    /// <see cref="JudgeAsync"/>.
    /// </summary>
    public static IReadOnlyDictionary<string, object>? TakeCallerPointers(
        IDbTable table, MutationType mutationType, Dictionary<string, object?> data)
    {
        Dictionary<string, object>? sent = null;
        // By column, not by key: a name the model does not resolve may still reach the column.
        foreach (var column in table.Columns)
        {
            if (!data.TryGetValue(column.ColumnName, out var value) || value is null)
                continue;
            switch (value)
            {
                case FileMetadata made:
                    data[column.ColumnName] = made.ToJson();
                    continue;
                case StoredFilePointer stored:
                    data[column.ColumnName] = stored.Value;
                    continue;
            }
            // A delete's values are its predicate; it stores none of them.
            if (mutationType == MutationType.Delete || !IsFileColumn(table, column) || TakesCallerPointers(column))
                continue;
            if (IsOwnFileColumn(column) ? string.IsNullOrWhiteSpace(Text(value)) : !MayReadAsPointer(Text(value)))
                continue;
            (sent ??= new(StringComparer.OrdinalIgnoreCase))[column.ColumnName] = value;
        }
        return sent;
    }

    /// <summary>
    /// Whether the row this update names already holds every value in <paramref name="sent"/>: a
    /// client that saves a whole row sends its pointer back. The row is read and locked in the
    /// write's transaction under <paramref name="scope"/>, everything the chain narrowed the write
    /// to, so a row the caller cannot reach answers as one that does not exist. What is written is
    /// the stored value, not the caller's spelling of it.
    /// </summary>
    public static async ValueTask<(string Message, string Code)?> JudgeAsync(
        IDbTable table, MutationType mutationType, IReadOnlyDictionary<string, object> sent,
        Dictionary<string, object?> data, TableFilter? scope, bool conflictOnNoRows, MutationTransformContext context)
    {
        if (mutationType == MutationType.Update && context.Connection is { } connection && context.Dialect is { } dialect
            && KeyedRowProbe.FullKey(table, data) is { } key)
        {
            var row = await MutationCommandExecutor.LoadRowByKey(
                connection, context.Transaction, dialect, table, sent.Keys.ToList(), key,
                forUpdate: true, context.CancellationToken, scope);
            // The concurrency token moved: the row's file may have too, and reloading answers both.
            if (row is null && conflictOnNoRows)
                return (MutationCommandExecutor.ConcurrencyConflictMessage, BifrostExecutionError.ConflictCode);
            if (row is not null && sent.All(s => IsSame(s.Value, row.GetValueOrDefault(s.Key))))
            {
                foreach (var column in sent.Keys)
                    if (data.TryGetValue(column, out var value) && value is not null && Text(value) != Text(row[column]!))
                        data[column] = row[column];
                return null;
            }
        }
        var field = table.Columns.First(c => sent.ContainsKey(c.ColumnName)).GraphQlName;
        return ($"'{field}' holds a file, so it takes the file itself ('insertWithFiles' or '_fileUpload'), " +
                "not a reference to a stored one. A reference is accepted only unchanged, on the row that already holds it.",
            FileStorageErrors.FileReferenceNotAllowedCode);
    }

    private static bool IsFileColumn(IDbTable table, ColumnDto column)
        => IsOwnFileColumn(column) || FileStorageService.HasBucket(table.GetMetadataValue(MetadataKeys.Storage.Config));

    /// <summary>
    /// Whether the column itself is tagged. A table's <c>storage</c> alone makes every column of it
    /// a possible file column, ordinary text included, so those refuse only what may be a pointer.
    /// </summary>
    private static bool IsOwnFileColumn(ColumnDto column)
        => !string.IsNullOrWhiteSpace(column.GetMetadataValue(MetadataKeys.FileStorage.File))
            || FileStorageService.HasBucket(column.GetMetadataValue(MetadataKeys.Storage.Config));

    private static bool TakesCallerPointers(ColumnDto column)
        => column.CompareMetadata(MetadataKeys.FileStorage.PointerInput, MetadataKeys.FileStorage.PointerInputCaller);

    /// <summary>
    /// Whether the text could be read back as a pointer. Wider than <see cref="FileMetadata.FromJson"/>
    /// on purpose: the database may cut the text short, fold wide letters or reorder a JSON value's
    /// keys, so it looks for the one name a pointer cannot do without, however it is spelled.
    /// </summary>
    private static bool MayReadAsPointer(string text)
    {
        var unescaped = UnicodeEscape().Replace(text, m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
        // A lone surrogate cannot be normalized, and no letter of the name needs one.
        var letters = new string(unescaped.Where(c => !char.IsSurrogate(c)).ToArray());
        var folded = letters.Normalize(NormalizationForm.FormKC);
        return folded.Contains('{') && folded.Contains(nameof(FileMetadata.FileKey), StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"\\u([0-9a-fA-F]{4})")]
    private static partial Regex UnicodeEscape();

    /// <summary>Equal text, or equal JSON: a <c>jsonb</c> column and a JSON scalar both respell a value.</summary>
    private static bool IsSame(object sent, object? stored)
    {
        if (stored is null)
            return false;
        var (left, right) = (Text(sent), Text(stored));
        if (left == right)
            return true;
        try
        {
            return JsonNode.Parse(left) is { } a && JsonNode.Parse(right) is { } b && JsonNode.DeepEquals(a, b);
        }
        // Not JSON, or an object that names a key twice.
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return false;
        }
    }

    private static string Text(object value)
        => value as string ?? (value is JsonElement or JsonNode ? value.ToString()! : JsonSerializer.Serialize(value));
}
