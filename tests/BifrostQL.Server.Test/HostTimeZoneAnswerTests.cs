using System.Globalization;
using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Feeds;
using BifrostQL.Server.Ldap;
using BifrostQL.Server.Pgwire;
using BifrostQL.Server.S3;
using BifrostQL.Server.Test.Feeds;
using BifrostQL.Server.Test.Ldap;
using BifrostQL.Server.Test.Pgwire;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// The zone the host runs in never changes what a front door answers. A column with no zone
/// (<c>datetime2</c>) arrives as a <see cref="DateTime"/> of unspecified kind; <c>ToUniversalTime</c>
/// reads that as the host's local time, so an LDAP entry written at 09:00 was published as
/// 15:00Z from a host in Chicago while a filter on 09:00Z still matched it. Each fact sets the
/// host's zone itself, so none depends on the machine.
/// </summary>
[Collection(HostTimeZoneCollection.Name)]
public sealed class HostTimeZoneAnswerTests
{
    private static readonly DateTime NineOClock = new(2026, 3, 1, 9, 0, 0, DateTimeKind.Unspecified);

    // ---- LDAP ----------------------------------------------------------------

    private static LdapEntryTarget Tickets(string dataType) =>
        LdapDirectoryIndex.Build(LdapModelBuilder.Create()
                .WithTable("tickets", t => t
                    .WithColumn("id", "int", isPrimaryKey: true)
                    .WithColumn("name", "nvarchar")
                    .WithColumn("opened_at", dataType)
                    .WithMetadata(MetadataKeys.Ldap.ObjectClass, "ticket")
                    .WithMetadata(MetadataKeys.Ldap.DnTemplate, "cn={name},ou=tickets")
                    .WithMetadata(MetadataKeys.Ldap.Attributes, "cn=name,openedAt=opened_at"))
                .Build())!
            .Targets.Single(t => t.Table.DbName == "tickets");

    private static string Rendered(string dataType, object value)
        => LdapFilterCompiler.RenderValue(Tickets(dataType).Table.ColumnLookup["opened_at"], value);

    public static TheoryData<string, object> StoredNineOClock() => new()
    {
        // SQL Server datetime2 and datetime, MySQL datetime.
        { "datetime2", NineOClock },
        { "datetime2", DateTime.SpecifyKind(NineOClock, DateTimeKind.Utc) },
        // SQL Server datetimeoffset.
        { "datetimeoffset", new DateTimeOffset(NineOClock, TimeSpan.Zero) },
        { "datetimeoffset", new DateTimeOffset(NineOClock.AddHours(5), TimeSpan.FromHours(5)) },
        // The dialects that read temporal columns as text (PostgreSQL, SQLite).
        { "timestamptz", "2026-03-01 09:00:00+00" },
        { "timestamptz", "2026-03-01 03:00:00-06" },
        { "datetime", "2026-03-01 09:00:00" },
    };

    [Theory]
    [MemberData(nameof(StoredNineOClock))]
    public void Ldap_publishes_the_time_its_own_filter_matches(string dataType, object stored)
    {
        using var zone = HostTimeZone.Chicago();
        var target = Tickets(dataType);

        var published = Rendered(dataType, stored);

        published.Should().Be("20260301090000Z");
        var row = new Dictionary<string, object?> { ["id"] = 1, ["name"] = "t", ["opened_at"] = stored };
        LdapMatch Match(string time) => LdapFilterEvaluator.Evaluate(
            new LdapFilter.Comparison(LdapProtocol.FilterEqualityMatch, "openedAt", Encoding.UTF8.GetBytes(time)), target, row);
        Match(published).Should().Be(LdapMatch.True, "a client can search for the value it was given");
        Match("20260301150000Z").Should().Be(LdapMatch.False, "that is another instant");
    }

    [Fact]
    public void Ldap_converts_a_time_marked_as_local()
    {
        using var zone = HostTimeZone.Chicago();

        Rendered("datetime2", new DateTime(2026, 3, 1, 3, 0, 0, DateTimeKind.Local)).Should().Be("20260301090000Z");
    }

    // ---- feeds ---------------------------------------------------------------

    [Fact]
    public async Task Feed_text_and_item_ids_do_not_follow_the_host_zone()
    {
        using var zone = HostTimeZone.Chicago();
        var table = FeedTableFixture.PostsWithTitleTemplate("At {published_at}");

        async Task<FeedItem> ItemFor(object id)
        {
            var row = new Dictionary<string, object?>
            {
                ["id"] = id, ["published_at"] = NineOClock, ["title"] = "T", ["body"] = "B", ["slug"] = "s",
            };
            var document = await new FeedReadPlanner(new OneRow(row)).BuildAsync(
                table, new FeedRequest(null, null), new Dictionary<string, object?>(),
                new FeedOptions { MaxItems = 10, DefaultItems = 5, Title = "F", Link = "https://example.test/f", Description = "d", Author = "a" });
            return document.Items.Single();
        }

        var item = await ItemFor(NineOClock);

        item.Timestamp.Should().Be(new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc));
        item.Title.Should().Be("At 2026-03-01T09:00:00.0000000Z", "the text names the instant the item is dated with");
        // A key column with no zone: the id is the one a host in UTC gives.
        item.Guid.Should().Be((await ItemFor(DateTime.SpecifyKind(NineOClock, DateTimeKind.Utc))).Guid);
    }

    private sealed class OneRow(IReadOnlyDictionary<string, object?> row) : IQueryIntentExecutor
    {
        public Task<IDbModel> GetModelAsync(string? endpoint = null) => throw new NotSupportedException();

        public Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default)
            => Task.FromResult(new QueryIntentResult { Rows = new[] { row }, Sql = string.Empty });
    }

    // ---- S3 ------------------------------------------------------------------

    [Fact]
    public void S3_last_modified_reads_a_time_without_a_zone_as_utc()
    {
        using var zone = HostTimeZone.Chicago();

        S3ListXml.CopyObjectResult("e", NineOClock)
            .Should().Contain("<LastModified>2026-03-01T09:00:00.000Z</LastModified>");
    }

    [Fact]
    public void S3_date_conditions_compare_the_instant_of_a_local_time()
    {
        // System.Text.Json reads a pointer's "2026-03-01T14:00:00+05:00" as a local DateTime.
        using var zone = HostTimeZone.Chicago();
        var stored = new DateTime(2026, 3, 1, 3, 0, 0, DateTimeKind.Local);
        string At(int hour) => new DateTimeOffset(2026, 3, 1, hour, 0, 0, TimeSpan.Zero).ToString("R", CultureInfo.InvariantCulture);
        S3PreconditionOutcome Since(int hour) => S3ConditionalRequest.Evaluate(null, null, At(hour), null, "e", stored);

        Since(8).Should().Be(S3PreconditionOutcome.Proceed, "the object changed at 09:00Z");
        Since(9).Should().Be(S3PreconditionOutcome.NotModified);
    }

    // ---- pgwire --------------------------------------------------------------

    [Theory]
    [InlineData("2026-03-01 09:00:00")]
    // PostgreSQL ignores a zone written on a value for `timestamp`.
    [InlineData("2026-03-01 09:00:00Z")]
    [InlineData("2026-03-01 09:00:00+05")]
    public async Task Pgwire_binds_a_timestamp_parameter_as_written(string text)
    {
        using var zone = HostTimeZone.Chicago();
        var executor = PgWireTestHarness.UsersExecutor(Array.Empty<IReadOnlyDictionary<string, object?>>(), out var captured);
        await using var harness = new PgWireTestHarness(executor);
        var client = (await harness.OpenSessionAsync()).Client;

        await client.SendParseAsync("", "SELECT id FROM users WHERE name = $1", PgTypeMap.OidTimestamp);
        await client.SendBindAsync("", "", text);
        await client.SendExecuteAsync("");
        await client.SendSyncAsync();
        var result = await client.ReadExtendedUntilReadyAsync().WaitAsync(TimeSpan.FromSeconds(20));

        result.HasError.Should().BeFalse();
        PgWireTestHarness.CollectFilterValues(captured.Intent!.Query.Filter)
            .OfType<DateTime>().Should().Equal(NineOClock);
    }
}
