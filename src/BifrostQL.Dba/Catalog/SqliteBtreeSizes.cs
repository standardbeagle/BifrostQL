using BifrostQL.Dba.IndexHealth;

namespace BifrostQL.Dba.Catalog;

/// <summary>
/// Per-btree sizes for the Explorer on a SQLite build without the <c>dbstat</c> virtual table
/// (the bundled <c>e_sqlite3</c> has none), measured by <see cref="SqliteBTreeReader"/>, the one
/// file reader Index health uses too. Reserved is the btree's pages, overflow pages included;
/// used is reserved minus each b-tree page's free bytes (overflow pages count as used). The
/// file is read outside the connection's transaction, so a number can be one commit stale.
/// Results are cached per file until it or its log changes, since every tree level asks.
/// </summary>
internal static class SqliteBtreeSizes
{
    /// <summary>The largest file the walk reads; past it the tree says sizes need dbstat.</summary>
    public const long MaxFileBytes = 1L << 30;

    private static readonly Dictionary<string, (DateTime Db, long DbLength, DateTime Wal, long WalLength, IReadOnlyDictionary<long, (long Reserved, long Used)> Sizes)> Cache = new(StringComparer.Ordinal);
    private static readonly Lock Gate = new();

    /// <summary>
    /// Sizes keyed by root page, for the given roots; null when the file is absent, too large or
    /// not a plain SQLite file. A tree that does not parse (changed under the walk) is left out.
    /// </summary>
    public static async Task<IReadOnlyDictionary<long, (long Reserved, long Used)>?> MeasureAsync(string? path, IReadOnlyCollection<long> roots, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return null;
        var db = new FileInfo(path);
        if (db.Length > MaxFileBytes)
            return null;
        var wal = new FileInfo(path + "-wal");
        var walStamp = wal.Exists ? (wal.LastWriteTimeUtc, wal.Length) : (DateTime.MinValue, 0L);
        lock (Gate)
        {
            if (Cache.TryGetValue(path, out var hit) && hit.Db == db.LastWriteTimeUtc && hit.DbLength == db.Length
                && hit.Wal == walStamp.Item1 && hit.WalLength == walStamp.Item2 && roots.All(hit.Sizes.ContainsKey))
                return hit.Sizes;
        }

        using var reader = await SqliteBTreeReader.TryOpenAsync(path, ct);
        if (reader is null)
            return null;
        var sizes = new Dictionary<long, (long Reserved, long Used)>();
        foreach (var root in roots.Distinct())
        {
            var measure = new SqliteIndexHealth.PageMeasure();
            try
            {
                await reader.WalkAsync(root, measure, ct);
            }
            catch (InvalidDataException)
            {
                continue;
            }
            sizes[root] = (measure.Bytes, measure.Used + (measure.Bytes - measure.Measured));
        }

        lock (Gate)
        {
            if (Cache.Count > 16)
                Cache.Clear();
            Cache[path] = (db.LastWriteTimeUtc, db.Length, walStamp.Item1, walStamp.Item2, sizes);
        }
        return sizes;
    }
}
