using BifrostQL.Dba.Recording;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.Recording;

/// <summary>
/// The ring_buffer XML of an Extended Events session as SQL Server returns it: fields and actions
/// map onto a captured statement, each poll reads only events past the last event_sequence (the
/// ring repeats old ones), a full ring that skipped the cursor reports loss, and DTDs are refused.
/// </summary>
public sealed class XeRingBufferParserTests
{
    private static string Event(long seq, string name, string text, long duration = 1500, string result = "OK", string ts = "2026-12-09T10:00:01.123Z") => $"""
        <event name="{name}" package="sqlserver" timestamp="{ts}">
          <data name="cpu_time"><type name="uint64" package="package0"></type><value>900</value></data>
          <data name="duration"><type name="uint64" package="package0"></type><value>{duration}</value></data>
          <data name="physical_reads"><value>2</value></data>
          <data name="logical_reads"><value>412</value></data>
          <data name="writes"><value>1</value></data>
          <data name="result"><value>{(result == "OK" ? 0 : 2)}</value><text>{result}</text></data>
          <data name="row_count"><value>17</value></data>
          <data name="{(name == "rpc_completed" ? "statement" : "batch_text")}"><value>{System.Security.SecurityElement.Escape(text)}</value></data>
          <action name="event_sequence" package="package0"><value>{seq}</value></action>
          <action name="session_id" package="sqlserver"><value>57</value></action>
          <action name="database_name" package="sqlserver"><value>shop</value></action>
          <action name="username" package="sqlserver"><value>app_user</value></action>
          <action name="client_app_name" package="sqlserver"><value>web</value></action>
        </event>
        """;

    private static string Ring(int dropped, params string[] events) =>
        $"""<RingBufferTarget truncated="0" processingTime="0" totalEventsProcessed="{events.Length}" eventCount="{events.Length}" droppedCount="{dropped}" memoryUsed="1000">{string.Concat(events)}</RingBufferTarget>""";

    [Fact]
    public void Fields_and_actions_map_onto_the_statement()
    {
        var xml = Ring(0,
            Event(3, "rpc_completed", "exec sp_executesql N'SELECT 1 WHERE @p0 < 2',N'@p0 int',@p0=1"),
            Event(4, "sql_batch_completed", "/* dba-rec-x */ SELECT * FROM orders", duration: 82_000, result: "Error"));

        var r = XeRingBufferParser.Parse(xml, 0, TimeSpan.Zero);

        r.LastSequence.Should().Be(4);
        r.Events.Should().HaveCount(2);
        var rpc = r.Events[0];
        rpc.Source.Should().Be("server");
        rpc.Text.Should().StartWith("exec sp_executesql N'SELECT 1");
        rpc.DurationUs.Should().Be(1500);
        rpc.CpuUs.Should().Be(900);
        rpc.LogicalReads.Should().Be(412);
        rpc.PhysicalReads.Should().Be(2);
        rpc.Writes.Should().Be(1);
        rpc.Rows.Should().Be(17);
        rpc.Database.Should().Be("shop");
        rpc.User.Should().Be("app_user");
        rpc.App.Should().Be("web");
        rpc.SessionId.Should().Be("57");
        rpc.Error.Should().BeNull();
        rpc.At.Should().Be("2026-12-09T10:00:01.1230000Z");
        var batch = r.Events[1];
        batch.Text.Should().Be("/* dba-rec-x */ SELECT * FROM orders");
        batch.DurationUs.Should().Be(82_000);
        batch.Error.Should().Be("Error");
    }

    [Fact]
    public void Events_at_or_before_the_cursor_are_not_read_again()
    {
        var xml = Ring(0, Event(7, "sql_batch_completed", "SELECT 7"), Event(8, "sql_batch_completed", "SELECT 8"), Event(9, "sql_batch_completed", "SELECT 9"));
        var r = XeRingBufferParser.Parse(xml, 8, TimeSpan.Zero);
        r.Events.Select(e => e.Text).Should().Equal("SELECT 9");
        r.LastSequence.Should().Be(9);
        XeRingBufferParser.Parse(xml, 9, TimeSpan.Zero).Events.Should().BeEmpty();
        XeRingBufferParser.Parse(xml, 9, TimeSpan.Zero).LastSequence.Should().Be(9, "an empty poll keeps the cursor");
    }

    [Fact]
    public void Out_of_order_events_come_back_in_sequence_order()
    {
        var xml = Ring(0, Event(12, "sql_batch_completed", "SELECT 12"), Event(11, "sql_batch_completed", "SELECT 11"));
        XeRingBufferParser.Parse(xml, 10, TimeSpan.Zero).Events.Select(e => e.Text).Should().Equal("SELECT 11", "SELECT 12");
    }

    [Fact]
    public void A_full_ring_past_the_cursor_reports_loss_and_the_target_reports_its_drops()
    {
        var xml = Ring(3, Event(20, "sql_batch_completed", "SELECT 20"), Event(21, "sql_batch_completed", "SELECT 21"));
        var full = XeRingBufferParser.Parse(xml, 10, TimeSpan.Zero, ringCapacity: 2);
        full.Lost.Should().Be(9, "events 11..19 were overwritten");
        full.ServerDropped.Should().Be(3);

        XeRingBufferParser.Parse(xml, 10, TimeSpan.Zero, ringCapacity: 100).Lost.Should().Be(0, "a ring that is not full kept everything");
        XeRingBufferParser.Parse(xml, 19, TimeSpan.Zero, ringCapacity: 2).Lost.Should().Be(0, "nothing between the cursor and the oldest event");
    }

    [Fact]
    public void The_clock_offset_moves_timestamps_onto_the_local_clock()
    {
        var xml = Ring(0, Event(1, "sql_batch_completed", "SELECT 1", ts: "2026-12-09T10:00:00Z"));
        XeRingBufferParser.Parse(xml, 0, TimeSpan.FromSeconds(3)).Events[0].At.Should().Be("2026-12-09T10:00:03.0000000Z");
    }

    [Fact]
    public void A_document_with_a_DTD_is_refused()
    {
        const string xml = """<!DOCTYPE r [<!ENTITY x "boom">]><RingBufferTarget droppedCount="0">&x;</RingBufferTarget>""";
        var act = () => XeRingBufferParser.Parse(xml, 0, TimeSpan.Zero);
        act.Should().Throw<System.Xml.XmlException>();
    }
}
