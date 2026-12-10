using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace BifrostQL.Dba.IndexHealth;

/// <summary>
/// Reads a SQLite database file's b-trees page by page, the way the <c>dbstat</c> virtual table
/// does, for builds without dbstat (the bundled <c>e_sqlite3</c> has none). Each tree is walked
/// from its root page (<c>sqlite_master.rootpage</c>) depth first, so leaves come in key order.
/// Every b-tree page reports its free bytes (unallocated gap, freeblock chain, fragmented bytes);
/// overflow pages are counted from each cell's payload size without being read.
/// <para>
/// The file is opened read-only and shared, so the database stays open for everyone else. The
/// reader trusts nothing it reads: every offset is bounds-checked, a page is visited once, and a
/// malformed page stops that tree's walk with <see cref="InvalidDataException"/>. In WAL mode
/// the log's committed frames overlay the file (the newest frame of each page up to the last
/// commit wins, and that commit's size is the page count), so pages not yet checkpointed are
/// read where SQLite itself would read them; frames of a transaction still being written are
/// ignored.
/// </para>
/// </summary>
internal sealed class SqliteBTreeReader : IDisposable
{
    private static ReadOnlySpan<byte> Magic => "SQLite format 3\0"u8;

    private readonly SafeFileHandle _file;
    private readonly SafeFileHandle? _wal;
    private readonly IReadOnlyDictionary<long, long> _walFrames;
    private readonly byte[] _page;

    public int PageSize { get; }
    public int Usable { get; }
    public long PageCount { get; }

    /// <summary>Pages the reader takes from the write-ahead log instead of the file.</summary>
    public int WalPages => _walFrames.Count;

    private SqliteBTreeReader(SafeFileHandle file, SafeFileHandle? wal, IReadOnlyDictionary<long, long> walFrames, int pageSize, int reserved, long pageCount)
    {
        _file = file;
        _wal = wal;
        _walFrames = walFrames;
        PageSize = pageSize;
        Usable = pageSize - reserved;
        PageCount = pageCount;
        _page = new byte[pageSize];
    }

    /// <summary>Opens <paramref name="path"/>; null when it is not a plain SQLite file (encrypted, missing, empty).</summary>
    public static async Task<SqliteBTreeReader?> TryOpenAsync(string path, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return null;
        var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
        try
        {
            var buffer = new byte[100];
            var read = await RandomAccess.ReadAsync(file, buffer, 0, ct);
            ReadOnlySpan<byte> header = buffer;
            if (read < 100 || !header[..16].SequenceEqual(Magic))
            {
                file.Dispose();
                return null;
            }
            var raw = BinaryPrimitives.ReadUInt16BigEndian(header[16..]);
            var pageSize = raw == 1 ? 65536 : raw;
            int reserved = header[20];
            if (pageSize < 512 || (pageSize & (pageSize - 1)) != 0 || pageSize - reserved < 480)
            {
                file.Dispose();
                return null;
            }
            // The in-header size is valid only when the version-valid-for number matches the change counter.
            var inHeader = BinaryPrimitives.ReadUInt32BigEndian(header[28..]);
            var valid = BinaryPrimitives.ReadUInt32BigEndian(header[24..]) == BinaryPrimitives.ReadUInt32BigEndian(header[92..]);
            var byLength = RandomAccess.GetLength(file) / pageSize;
            var pageCount = valid && inHeader > 0 ? Math.Min(inHeader, byLength) : byLength;
            var (wal, frames, committed) = await OpenWalAsync(path + "-wal", pageSize, ct);
            return new SqliteBTreeReader(file, wal, frames, pageSize, reserved, committed > 0 ? committed : pageCount);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The log's committed frames: for each page, the offset of its newest frame at or before the
    /// last commit frame, and the database size in pages that commit recorded (0 for no log or no
    /// commit). Frames stop at the first whose salts differ from the header's (a log restarted
    /// over older frames).
    /// </summary>
    private static async Task<(SafeFileHandle? Wal, IReadOnlyDictionary<long, long> Frames, long Committed)> OpenWalAsync(string path, int pageSize, CancellationToken ct)
    {
        var none = (default(SafeFileHandle), (IReadOnlyDictionary<long, long>)new Dictionary<long, long>(), 0L);
        if (!File.Exists(path))
            return none;
        var wal = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
        try
        {
            var header = new byte[32];
            if (await RandomAccess.ReadAsync(wal, header, 0, ct) < 32
                || BinaryPrimitives.ReadUInt32BigEndian(header) is not (0x377f0682 or 0x377f0683)
                || BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8)) != (uint)pageSize)
            {
                wal.Dispose();
                return none;
            }
            var salt1 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(16));
            var salt2 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(20));
            var length = RandomAccess.GetLength(wal);
            var frames = new Dictionary<long, long>();
            var pending = new Dictionary<long, long>();
            long committed = 0;
            var frame = new byte[24];
            for (long offset = 32; offset + 24 + pageSize <= length; offset += 24 + pageSize)
            {
                if (await RandomAccess.ReadAsync(wal, frame, offset, ct) < 24
                    || BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(8)) != salt1
                    || BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(12)) != salt2)
                    break;
                pending[BinaryPrimitives.ReadUInt32BigEndian(frame)] = offset + 24;
                var size = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(4));
                if (size == 0)
                    continue;
                foreach (var (page, at) in pending)
                    frames[page] = at;
                pending.Clear();
                committed = size;
            }
            if (frames.Count == 0)
            {
                wal.Dispose();
                return none;
            }
            return (wal, frames, committed);
        }
        catch
        {
            wal.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Walks the b-tree rooted at <paramref name="root"/> and adds every page to
    /// <paramref name="measure"/>: interior and leaf pages in key order, then the overflow pages.
    /// </summary>
    public async Task WalkAsync(long root, SqliteIndexHealth.PageMeasure measure, CancellationToken ct)
    {
        var visited = new HashSet<long>();
        long overflow = 0;
        var stack = new Stack<(long Page, int Depth)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (page, depth) = stack.Pop();
            if (page < 1 || page > PageCount || depth > 64 || !visited.Add(page))
                throw new InvalidDataException($"b-tree page {page} is out of range or repeated.");
            var read = _wal is not null && _walFrames.TryGetValue(page, out var at)
                ? await RandomAccess.ReadAsync(_wal, _page, at, ct)
                : await RandomAccess.ReadAsync(_file, _page, (page - 1) * PageSize, ct);
            if (read < PageSize)
                throw new InvalidDataException($"page {page} is past the end of the file.");
            var (children, spilled) = ParsePage(page, measure);
            overflow += spilled;
            // Pushed right to left so the leftmost child is walked first: leaves come in key order.
            for (var i = children.Count - 1; i >= 0; i--)
                stack.Push((children[i], depth + 1));
        }
        for (long i = 0; i < overflow; i++)
            measure.Add(0, "overflow", 0, PageSize);
    }

    private (List<long> Children, long Overflow) ParsePage(long page, SqliteIndexHealth.PageMeasure measure)
    {
        long overflow = 0;
        var at = page == 1 ? 100 : 0;
        var type = _page[at];
        var interior = type is 2 or 5;
        var leaf = type is 10 or 13;
        if (!interior && !leaf)
            throw new InvalidDataException($"page {page} is not a b-tree page.");
        var headerSize = interior ? 12 : 8;
        int cells = U16(at + 3);
        var contentStart = U16(at + 5) is var c && c == 0 ? 65536 : c;
        var pointers = at + headerSize;
        if (pointers + 2 * cells > Usable || contentStart > Usable)
            throw new InvalidDataException($"page {page} has a malformed header.");

        long free = Math.Max(0, contentStart - (pointers + 2 * cells)) + _page[at + 7];
        var freeblock = U16(at + 1);
        for (var hops = 0; freeblock != 0; hops++)
        {
            if (freeblock + 4 > Usable || hops > Usable / 4)
                throw new InvalidDataException($"page {page} has a malformed freeblock chain.");
            free += U16(freeblock + 2);
            freeblock = U16(freeblock);
        }
        measure.Add(page, interior ? "internal" : "leaf", free + (PageSize - Usable), PageSize);

        var children = new List<long>(interior ? cells + 1 : 0);
        for (var i = 0; i < cells; i++)
        {
            int cell = U16(pointers + 2 * i);
            if (cell < pointers + 2 * cells || cell >= Usable)
                throw new InvalidDataException($"page {page} has a cell outside the page.");
            if (interior)
            {
                children.Add(BinaryPrimitives.ReadUInt32BigEndian(_page.AsSpan(cell)));
                cell += 4;
            }
            if (type == 5)
                continue; // table interior cells carry a rowid only
            var payload = Varint(ref cell);
            overflow += OverflowPages(payload, type == 13);
        }
        if (interior)
            children.Add(BinaryPrimitives.ReadUInt32BigEndian(_page.AsSpan(at + 8)));
        return (children, overflow);
    }

    /// <summary>Overflow pages a cell's payload spills into (file format 1.6, "Cell Payload Overflow Pages").</summary>
    internal long OverflowPages(long payload, bool tableLeaf)
    {
        long u = Usable;
        var maxLocal = tableLeaf ? u - 35 : (u - 12) * 64 / 255 - 23;
        if (payload <= maxLocal)
            return 0;
        var minLocal = (u - 12) * 32 / 255 - 23;
        var k = minLocal + (payload - minLocal) % (u - 4);
        var local = k <= maxLocal ? k : minLocal;
        return (payload - local + (u - 5)) / (u - 4);
    }

    private int U16(int offset)
    {
        if (offset + 2 > _page.Length)
            throw new InvalidDataException("offset past the page.");
        return BinaryPrimitives.ReadUInt16BigEndian(_page.AsSpan(offset));
    }

    private long Varint(ref int offset)
    {
        long value = 0;
        for (var i = 0; i < 9; i++)
        {
            if (offset >= _page.Length)
                throw new InvalidDataException("varint past the page.");
            var b = _page[offset++];
            if (i == 8)
                return (value << 8) | b;
            value = (value << 7) | (long)(b & 0x7f);
            if ((b & 0x80) == 0)
                return value;
        }
        return value;
    }

    public void Dispose()
    {
        _file.Dispose();
        _wal?.Dispose();
    }
}
