using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.Recording;

/// <summary>
/// Reads an Extended Events ring_buffer (<c>&lt;RingBufferTarget&gt;</c>) into captured statements:
/// only events whose <c>event_sequence</c> is past the cursor (the ring keeps old events, so each
/// poll sees them again), duration/cpu in microseconds, reads, writes, rows, the statement text
/// (<c>batch_text</c> or <c>statement</c>) and the session, database, user and app actions.
/// <see cref="Result.Lost"/> estimates events a full ring overwrote before a poll read them;
/// <see cref="Result.ServerDropped"/> is the target's own <c>droppedCount</c>. DTDs are refused.
/// </summary>
public static class XeRingBufferParser
{
    public sealed record Result(IReadOnlyList<DbaCapturedStatement> Events, long LastSequence, long Lost, long ServerDropped);

    private static readonly XmlReaderSettings Settings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreWhitespace = true,
    };

    /// <param name="xml">The target_data text.</param>
    /// <param name="afterSequence">The last event_sequence already read (0 at start).</param>
    /// <param name="clockOffset">Local clock minus the server's, added to each event's timestamp.</param>
    /// <param name="ringCapacity">The target's max_events_limit (a full ring may have overwritten unread events).</param>
    public static Result Parse(string xml, long afterSequence, TimeSpan clockOffset, int ringCapacity = SqlServerXeSql.RingBufferEvents)
    {
        XDocument doc;
        using (var reader = XmlReader.Create(new StringReader(xml), Settings))
            doc = XDocument.Load(reader);
        var root = doc.Root ?? throw new FormatException("The ring buffer is empty.");
        var serverDropped = ReadLong(root.Attribute("droppedCount")?.Value) ?? 0;

        var picked = new List<(long Seq, DbaCapturedStatement Statement)>();
        foreach (var ev in root.Elements("event"))
        {
            var seq = ReadLong(Action(ev, "event_sequence"));
            if (seq is not { } s || s <= afterSequence)
                continue;
            var name = ev.Attribute("name")?.Value;
            var text = Data(ev, name == "rpc_completed" ? "statement" : "batch_text") ?? Data(ev, "statement") ?? Data(ev, "batch_text") ?? "";
            var at = DateTimeOffset.TryParse(ev.Attribute("timestamp")?.Value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var stamp)
                ? stamp + clockOffset
                : DateTimeOffset.UtcNow;
            var result = DataText(ev, "result");
            string? error = result is null || string.Equals(result, "OK", StringComparison.OrdinalIgnoreCase) ? null : result;

            picked.Add((s, new DbaCapturedStatement(
                0,
                at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                "server",
                ReadLong(Data(ev, "duration")) ?? 0,
                text,
                false,
                CpuUs: ReadLong(Data(ev, "cpu_time")),
                LogicalReads: ReadLong(Data(ev, "logical_reads")),
                PhysicalReads: ReadLong(Data(ev, "physical_reads")),
                Writes: ReadLong(Data(ev, "writes")),
                Rows: ReadLong(Data(ev, "row_count")),
                Database: Action(ev, "database_name"),
                User: Action(ev, "username"),
                App: Action(ev, "client_app_name"),
                SessionId: Action(ev, "session_id"),
                Error: error,
                Sampled: false)));
        }
        picked.Sort((a, b) => a.Seq.CompareTo(b.Seq));

        // The ring keeps the newest events. When it is full and its oldest retained event is past
        // the cursor, the ones in between were overwritten before this poll read them.
        var inBuffer = root.Elements("event").Count();
        long lost = 0;
        if (afterSequence > 0 && ringCapacity > 0 && inBuffer >= ringCapacity && picked.Count > 0 && picked[0].Seq > afterSequence + 1)
            lost = picked[0].Seq - afterSequence - 1;
        var last = picked.Count > 0 ? picked[^1].Seq : afterSequence;
        return new Result(picked.Select(p => p.Statement).ToArray(), last, lost, serverDropped);
    }

    private static string? Data(XElement ev, string name) =>
        ev.Elements("data").FirstOrDefault(d => (string?)d.Attribute("name") == name)?.Element("value")?.Value;

    /// <summary>A map field's text (<c>result</c>: OK / Error / Abort), else its value.</summary>
    private static string? DataText(XElement ev, string name)
    {
        var d = ev.Elements("data").FirstOrDefault(x => (string?)x.Attribute("name") == name);
        return d?.Element("text")?.Value is { Length: > 0 } t ? t : d?.Element("value")?.Value;
    }

    private static string? Action(XElement ev, string name) =>
        ev.Elements("action").FirstOrDefault(a => (string?)a.Attribute("name") == name)?.Element("value")?.Value;

    private static long? ReadLong(string? value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v :
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? (long)d : null;
}
