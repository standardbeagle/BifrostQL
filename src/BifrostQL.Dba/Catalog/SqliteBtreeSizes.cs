using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace BifrostQL.Dba.Catalog;

/// <summary>
/// Per-btree sizes for a SQLite build without the <c>dbstat</c> virtual table (the bundled
/// <c>e_sqlite3</c> has none): reads the database file (and the committed frames of its
/// <c>-wal</c>) read-only and walks each btree from its root page, the way <c>dbstat</c> does.
/// Reserved is the btree's pages (overflow pages included); used is reserved minus each
/// page's free bytes (the gap, the freeblocks and the fragmented bytes). The file is read
/// outside the connection's transaction, so a write in flight can make a number one commit
/// stale; it is a size, not an audit.
/// </summary>
internal static class SqliteBtreeSizes
{
    /// <summary>The largest file the walk reads; past it the tree says sizes need dbstat.</summary>
    public const long MaxFileBytes = 1L << 30;

    private const uint WalMagicLe = 0x377f0682, WalMagicBe = 0x377f0683;

    private static readonly Dictionary<string, (DateTime Db, long DbLength, DateTime Wal, long WalLength, IReadOnlyDictionary<long, (long Reserved, long Used)> Sizes)> Cache = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>
    /// Sizes keyed by root page, for the given roots; null when the file is absent, too large,
    /// or not a SQLite database file this walk understands.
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

        await Gate.WaitAsync(ct);
        try
        {
            if (Cache.TryGetValue(path, out var hit) && hit.Db == db.LastWriteTimeUtc && hit.DbLength == db.Length
                && hit.Wal == walStamp.Item1 && hit.WalLength == walStamp.Item2 && roots.All(hit.Sizes.ContainsKey))
                return hit.Sizes;
        }
        finally
        {
            Gate.Release();
        }

        IReadOnlyDictionary<long, (long Reserved, long Used)>? sizes;
        try
        {
            sizes = await WalkAsync(path, wal.Exists ? wal.FullName : null, roots, ct);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        if (sizes is null)
            return null;

        await Gate.WaitAsync(ct);
        try
        {
            if (Cache.Count > 16)
                Cache.Clear();
            Cache[path] = (db.LastWriteTimeUtc, db.Length, walStamp.Item1, walStamp.Item2, sizes);
        }
        finally
        {
            Gate.Release();
        }
        return sizes;
    }

    private static async Task<IReadOnlyDictionary<long, (long Reserved, long Used)>?> WalkAsync(string path, string? walPath, IReadOnlyCollection<long> roots, CancellationToken ct)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
        var header = new byte[100];
        if (await RandomAccess.ReadAsync(file, header, 0, ct) < 100 || !header.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8))
            return null;
        var pageSize = (int)BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(16));
        if (pageSize == 1)
            pageSize = 65536;
        if (pageSize < 512 || (pageSize & (pageSize - 1)) != 0)
            return null;
        var usable = pageSize - header[20];
        long pageCount = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(28));
        var fileLength = RandomAccess.GetLength(file);
        if (pageCount == 0)
            pageCount = fileLength / pageSize;

        var walFrames = new Dictionary<long, long>();
        SafeFileHandle? walFile = null;
        try
        {
            if (walPath is not null)
            {
                walFile = File.OpenHandle(walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
                var committed = await ReadWalAsync(walFile, pageSize, walFrames, ct);
                if (committed > 0)
                    pageCount = committed;
            }

            var reader = new PageReader(file, walFile, walFrames, pageSize, fileLength);
            var result = new Dictionary<long, (long, long)>();
            foreach (var root in roots.Distinct())
            {
                if (root < 1 || root > pageCount)
                    continue;
                result[root] = await MeasureTreeAsync(reader, root, pageCount, usable, ct);
            }
            return result;
        }
        finally
        {
            walFile?.Dispose();
        }
    }

    /// <summary>Maps each page to its last committed WAL frame; returns the database size in pages at that commit (0 for none).</summary>
    private static async Task<long> ReadWalAsync(SafeFileHandle wal, int pageSize, Dictionary<long, long> frames, CancellationToken ct)
    {
        var header = new byte[32];
        if (await RandomAccess.ReadAsync(wal, header, 0, ct) < 32)
            return 0;
        var magic = BinaryPrimitives.ReadUInt32BigEndian(header);
        if ((magic != WalMagicLe && magic != WalMagicBe) || BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8)) != (uint)pageSize)
            return 0;
        var salt1 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(16));
        var salt2 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(20));
        var length = RandomAccess.GetLength(wal);
        var frameSize = 24L + pageSize;
        var pending = new Dictionary<long, long>();
        long committedSize = 0;
        var frame = new byte[24];
        for (long offset = 32; offset + frameSize <= length; offset += frameSize)
        {
            if (await RandomAccess.ReadAsync(wal, frame, offset, ct) < 24)
                break;
            if (BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(8)) != salt1 || BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(12)) != salt2)
                break;
            pending[BinaryPrimitives.ReadUInt32BigEndian(frame)] = offset + 24;
            var dbSize = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(4));
            if (dbSize != 0)
            {
                foreach (var (page, at) in pending)
                    frames[page] = at;
                pending.Clear();
                committedSize = dbSize;
            }
        }
        return committedSize;
    }

    private sealed class PageReader(SafeFileHandle file, SafeFileHandle? wal, Dictionary<long, long> walFrames, int pageSize, long fileLength)
    {
        public async Task<byte[]> ReadAsync(long page, CancellationToken ct)
        {
            var buffer = new byte[pageSize];
            if (wal is not null && walFrames.TryGetValue(page, out var at))
                await RandomAccess.ReadAsync(wal, buffer, at, ct);
            else if ((page - 1) * pageSize < fileLength)
                await RandomAccess.ReadAsync(file, buffer, (page - 1) * pageSize, ct);
            return buffer;
        }
    }

    private static async Task<(long Reserved, long Used)> MeasureTreeAsync(PageReader reader, long root, long pageCount, int usable, CancellationToken ct)
    {
        long reserved = 0, used = 0;
        var seen = new HashSet<long>();
        var stack = new Stack<long>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var pageNo = stack.Pop();
            if (pageNo < 1 || pageNo > pageCount || !seen.Add(pageNo))
                continue;
            var page = await reader.ReadAsync(pageNo, ct);
            var hdr = pageNo == 1 ? 100 : 0;
            var type = page[hdr];
            if (type is not (2 or 5 or 10 or 13))
                continue;
            var interior = type is 2 or 5;
            var headerSize = interior ? 12 : 8;
            var cells = BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(hdr + 3));
            int content = BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(hdr + 5));
            if (content == 0)
                content = 65536;
            long free = Math.Max(0, content - (hdr + headerSize + 2 * cells)) + page[hdr + 7] + (page.Length - usable);
            int freeblock = BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(hdr + 1));
            for (var guard = 0; freeblock != 0 && freeblock + 4 <= usable && guard < 10_000; guard++)
            {
                free += BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(freeblock + 2));
                freeblock = BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(freeblock));
            }
            reserved += page.Length;
            used += Math.Max(0, page.Length - free);
            if (interior)
                stack.Push(BinaryPrimitives.ReadUInt32BigEndian(page.AsSpan(hdr + 8)));

            for (var c = 0; c < cells; c++)
            {
                int at = BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(hdr + headerSize + 2 * c));
                if (at < 4 || at >= usable)
                    continue;
                if (interior)
                {
                    stack.Push(BinaryPrimitives.ReadUInt32BigEndian(page.AsSpan(at)));
                    if (type == 5)
                        continue;
                    at += 4;
                }
                var payload = Varint(page, ref at);
                if (type == 13)
                    Varint(page, ref at);
                var (local, spills) = Local(payload, usable, type == 13);
                if (!spills || at + local + 4 > usable)
                    continue;
                var remaining = payload - local;
                long overflow = BinaryPrimitives.ReadUInt32BigEndian(page.AsSpan(at + (int)local));
                for (var guard = 0; overflow != 0 && remaining > 0 && guard < 1_000_000; guard++)
                {
                    if (overflow > pageCount || !seen.Add(overflow))
                        break;
                    var o = await reader.ReadAsync(overflow, ct);
                    var chunk = Math.Min(remaining, usable - 4);
                    reserved += o.Length;
                    used += 4 + chunk;
                    remaining -= chunk;
                    overflow = BinaryPrimitives.ReadUInt32BigEndian(o);
                }
            }
        }
        return (reserved, used);
    }

    /// <summary>The payload bytes stored on the page, and whether the rest spills to overflow pages (SQLite file format, 1.6).</summary>
    internal static (long Local, bool Spills) Local(long payload, int usable, bool tableLeaf)
    {
        long x = tableLeaf ? usable - 35 : ((usable - 12) * 64 / 255) - 23;
        if (payload <= x)
            return (payload, false);
        long m = ((usable - 12) * 32 / 255) - 23;
        var k = m + ((payload - m) % (usable - 4));
        return (k <= x ? k : m, true);
    }

    private static long Varint(byte[] page, ref int at)
    {
        long value = 0;
        for (var i = 0; i < 9 && at < page.Length; i++)
        {
            var b = page[at++];
            if (i == 8)
                return (value << 8) | b;
            value = (value << 7) | (long)(b & 0x7f);
            if ((b & 0x80) == 0)
                return value;
        }
        return value;
    }
}
