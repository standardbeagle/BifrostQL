using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.Modules.Retention;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Testing;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A purge replaces the history entries of the row it removed and of no other: an entry belongs to the row when
/// the tracked table takes its key for the row's, whatever collation or JSON type the history table stores it under.
/// A clear takes the values out of the same entries and leaves the others.
/// </summary>
public abstract class HistoryTrailKeyDialectTestBase : IAsyncLifetime
{
    private const string EndpointPath = "/graphql";
    private const string Purged = "ttl: 1d after expires_at";
    private const string Cleared = "clear-columns: name; clear-after: 1d after expires_at";
    private static readonly DateTime Now = new(2050, 6, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime LongAgo = new(2000, 1, 1);
    private static readonly DateTime Later = new(2100, 1, 1);

    private readonly PathCache<Inputs> _endpoints = new();
    private bool _created;
    private ServiceProvider? _services;
    private IDbConnFactory _connections = null!;
    private IDbModel _model = null!;
    private IMutationIntentExecutor _mutations = null!;

    protected abstract bool Available { get; }
    protected abstract string Schema { get; }
    protected abstract string Text { get; }
    protected abstract string ShortText { get; }
    protected abstract string Time { get; }
    protected abstract string Identity { get; }
    protected abstract string Binary { get; }
    /// <summary>A key type that tells letter cases apart.</summary>
    protected abstract string ExactKey { get; }
    /// <summary>Key types that do not.</summary>
    protected abstract string[] LooseKeys { get; }
    /// <summary>A variable-length key type that tells a trailing space apart, where the engine has one.</summary>
    protected virtual string SpacedKey => ExactKey;
    /// <summary>Whether <see cref="SpacedKey"/> does.</summary>
    protected virtual bool SpacesCount => true;
    /// <summary>A fixed-length key type of ten characters that tells letter cases apart.</summary>
    protected virtual string FixedKey => "CHAR(10)";
    /// <summary>Whether trailing spaces in a CHAR column are padding.</summary>
    protected virtual bool CharPads => true;
    /// <summary>The <c>entity_id</c> type of the documented history table.</summary>
    protected abstract string DocumentedEntityId { get; }
    /// <summary>An <c>entity_id</c> type that does not tell letter cases apart.</summary>
    protected abstract string LooseEntityId { get; }
    /// <summary>The engine's JSON type, which stores its own spelling of the text.</summary>
    protected virtual string? JsonEntityId => null;
    protected virtual string Quoted(string name) => $"\"{name}\"";

    protected abstract Task<IDbConnFactory> CreateDatabaseAsync();
    protected abstract Task DropDatabaseAsync();

    public async ValueTask InitializeAsync()
    {
        if (!Available) return;
        _created = true;
        _connections = await CreateDatabaseAsync();
        string History(string name, string entityId)
            => $"CREATE TABLE {name} (id {Identity}, entity {ShortText} NOT NULL, entity_id {entityId} NOT NULL, op {ShortText} NOT NULL, actor {ShortText} NULL, changed_at {Time} NOT NULL, {Quoted("before")} {Text} NULL, {Quoted("after")} {Text} NULL, changed_columns {Text} NULL, tenant_id {ShortText} NULL)";
        string Keyed(string name, string key)
            => $"CREATE TABLE {name} (code {key} NOT NULL PRIMARY KEY, tenant_id {ShortText} NULL, name {ShortText} NOT NULL, expires_at {Time} NOT NULL)";

        var ddl = new List<string>
        {
            History("trail", DocumentedEntityId), History("loose_trail", LooseEntityId), History("json_trail", JsonEntityId ?? DocumentedEntityId),
            Keyed("parts", ExactKey), Keyed("codes", ExactKey), Keyed("loosely_kept", ExactKey), Keyed("json_kept", ExactKey),
            $"CREATE TABLE tags (code {FixedKey} NOT NULL PRIMARY KEY, name {ShortText} NOT NULL, expires_at {Time} NOT NULL)",
            $"CREATE TABLE json_tags (code {FixedKey} NOT NULL PRIMARY KEY, name {ShortText} NOT NULL, expires_at {Time} NOT NULL)",
            $"CREATE TABLE words (code {SpacedKey} NOT NULL PRIMARY KEY, name {ShortText} NOT NULL, expires_at {Time} NOT NULL)",
            $"CREATE TABLE shelf_tags (code {FixedKey} NOT NULL, shelf {SpacedKey} NOT NULL, name {ShortText} NOT NULL, expires_at {Time} NOT NULL, PRIMARY KEY (code, shelf))",
            $"CREATE TABLE items (id INT NOT NULL PRIMARY KEY, tenant_id {ShortText} NULL, name {ShortText} NOT NULL, expires_at {Time} NOT NULL)",
            $"CREATE TABLE digests (code {Binary} NOT NULL PRIMARY KEY, name {ShortText} NOT NULL, expires_at {Time} NOT NULL)",
            $"CREATE TABLE families (id INT NOT NULL PRIMARY KEY, expires_at {Time} NOT NULL)",
            $"CREATE TABLE kin (code {ExactKey} NOT NULL PRIMARY KEY, family_id INT NOT NULL, tenant_id {ShortText} NULL, name {ShortText} NOT NULL, FOREIGN KEY (family_id) REFERENCES families(id) ON DELETE CASCADE)",
            $"CREATE TABLE json_kin (code {ExactKey} NOT NULL PRIMARY KEY, family_id INT NOT NULL, name {ShortText} NOT NULL, FOREIGN KEY (family_id) REFERENCES families(id) ON DELETE CASCADE)",
        };
        ddl.AddRange(LooseKeys.Select((key, i) => Keyed($"loose{i}", key)));
        ddl.Add(History("exact_trail", ExactKey));
        ddl.Add(Keyed("padded", "CHAR(10)"));
        ddl.AddRange(LooseKeys.Select((key, i) => Keyed($"spelled{i}", key)));
        foreach (var statement in ddl)
            await ExecAsync(statement);

        _model = await LoadAsync(Purged);
        _endpoints.AddLoader(EndpointPath, () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = _model, ["dbSchema"] = DbSchema.FromModel(_model), ["connFactory"] = _connections,
        })));

        var history = new HistoryMutationHook();
        var cascades = new CascadeErasureHook(history);
        _services = new ServiceCollection()
            .AddSingleton(new BeforeCommitMutationHooks(new IBeforeCommitMutationHook[] { history, cascades }))
            .AddSingleton(new InTransactionMutationHooks(new IInTransactionMutationHook[] { history, cascades }))
            .BuildServiceProvider();
        _mutations = new MutationIntentExecutor(_endpoints, new MutationTransformersWrap
        {
            Transformers = [new TenantMutationTransformer(), new SoftDeleteMutationTransformer()],
        }, _services);
    }

    /// <summary>Loads the model; <paramref name="rule"/> says what happens to an expired row of each table.</summary>
    private Task<IDbModel> LoadAsync(string rule)
    {
        var tracked = $"{rule}; history: enabled";
        return new DbModelLoader(_connections, new MetadataLoader(new[]
        {
            $"{Schema}.parts {{ {tracked}; tenant-filter: tenant_id }}",
            $"{Schema}.codes {{ {tracked} }}",
            $"{Schema}.loosely_kept {{ {tracked}; history-table: {Schema}.loose_trail }}",
            $"{Schema}.json_kept {{ {tracked}; history-table: {Schema}.json_trail }}",
            $"{Schema}.tags {{ {tracked} }}",
            $"{Schema}.json_tags {{ {tracked}; history-table: {Schema}.json_trail }}",
            $"{Schema}.words {{ {tracked} }}",
            $"{Schema}.padded {{ {tracked}; history-table: {Schema}.exact_trail }}",
            $"{Schema}.shelf_tags {{ {tracked} }}",
            $"{Schema}.items {{ {tracked}; tenant-filter: tenant_id }}",
            $"{Schema}.digests {{ {tracked}; history-table: {Schema}.loose_trail }}",
            $"{Schema}.families {{ {Purged} }}",
            $"{Schema}.json_kin {{ history: enabled; history-table: {Schema}.json_trail }}",
            $"{Schema}.kin {{ history: enabled; tenant-filter: tenant_id; history-table: {Schema}.loose_trail }}",
            $":root {{ history-table: {Schema}.trail }}",
        }.Concat(LooseKeys.Select((_, i) => $"{Schema}.loose{i} {{ {tracked}; history-table: {Schema}.loose_trail }}"))
            .Concat(LooseKeys.Select((_, i) => $"{Schema}.spelled{i} {{ {tracked}; history-table: {Schema}.exact_trail }}")).ToArray())).LoadAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_services is not null)
            await _services.DisposeAsync();
        if (_created)
            await DropDatabaseAsync();
    }

    [Theory]
    [InlineData("parts", "trail", "M1", "m1")]
    [InlineData("parts", "trail", "jose", "jos\u00e9")]
    [InlineData("parts", "trail", "\u00c9va", "\u00e9va")]
    [InlineData("codes", "trail", "M1", "m1")]
    [InlineData("codes", "trail", "jose", "jos\u00e9")]
    [InlineData("codes", "trail", "\u00c9va", "\u00e9va")]
    [InlineData("loosely_kept", "loose_trail", "M1", "m1")]
    [InlineData("loosely_kept", "loose_trail", "jose", "jos\u00e9")]
    [InlineData("json_kept", "json_trail", "M1", "m1")]
    [InlineData("json_kept", "json_trail", "jose", "jos\u00e9")]
    public async Task APurge_KeepsTheEntriesOfARowWhoseKeyOnlyLooksAlike(string table, string trail, string purged, string other)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertAsync(table, "zenith", other, "bob", Later);
        await RenameAsync(table, "zenith", other, "bobby");
        await InsertAsync(table, "acme", purged, "ann", LongAgo);
        await RenameAsync(table, "acme", purged, "annie");

        await PurgeAsync(1);

        (await CountAsync(table, "1=1")).Should().Be(1, "control: the other row is still there");
        (await CountAsync(trail, Holds("ann"))).Should().Be(0, "the purged row's values are gone");
        (await CountAsync(trail, "op = 'erase'")).Should().Be(1);
        (await CountAsync(trail, Holds("bob"))).Should().Be(2, "the other row keeps its entries");
    }

    [Fact]
    public async Task APurge_KeepsTheEntriesOfAKeyWithATrailingSpace()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        // Some engines take the two for one key, so the first row is gone before the second comes.
        await InsertAsync("parts", "zenith", "M1 ", "bob", Later);
        await WriteAsync(MutationIntentAction.Delete, "parts", "zenith", new(), "M1 ");
        await InsertAsync("parts", "acme", "M1", "ann", LongAgo);

        await PurgeAsync(1);

        (await CountAsync("trail", Holds("ann"))).Should().Be(0);
        (await CountAsync("trail", Holds("bob"))).Should().Be(2);
    }

    [Fact]
    public async Task APurge_KeepsTheEntriesOfABinaryKeyWhoseTextDiffersInLetterCaseOnly()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        // AAAA and aaaa in base64.
        await InsertAsync("digests", null, new byte[] { 0x69, 0xA6, 0x9A }, "bob", Later);
        await InsertAsync("digests", null, new byte[] { 0, 0, 0 }, "ann", LongAgo);

        await PurgeAsync(1);

        (await CountAsync("loose_trail", Holds("ann"))).Should().Be(0);
        (await CountAsync("loose_trail", Holds("bob"))).Should().Be(1);
    }

    [Fact]
    public async Task APurge_ErasesEntriesThatSpellTheRowsKeyOtherwise()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        for (var i = 0; i < LooseKeys.Length; i++)
        {
            await InsertAsync($"loose{i}", null, "M1", "ann", LongAgo);
            await RenameAsync($"loose{i}", null, "m1", "annie");
            await RespellLastAsync("loose_trail", Key("m1"));
            await InsertAsync($"loose{i}", null, "M2", "bob", Later);
        }
        (await CountAsync("loose_trail", "1=1")).Should().Be(3 * LooseKeys.Length);

        await PurgeAsync(LooseKeys.Length);

        (await CountAsync("loose_trail", Holds("ann"))).Should().Be(0, "the tracked table takes both spellings for one key");
        (await CountAsync("loose_trail", "op = 'erase'")).Should().Be(LooseKeys.Length);
        (await CountAsync("loose_trail", Holds("bob"))).Should().Be(LooseKeys.Length);
    }

    [Fact]
    public async Task AWrite_RecordsTheKeyAsTheRowHoldsIt()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        for (var i = 0; i < LooseKeys.Length; i++)
        {
            await InsertAsync($"spelled{i}", null, "M1", "ann", Later);
            await RenameAsync($"spelled{i}", null, "m1", "annie");
            await WriteAsync(MutationIntentAction.Delete, $"spelled{i}", null, new(), "m1");

            (await EntityIdsAsync($"spelled{i}")).Should().Equal(Key("M1"), Key("M1"), Key("M1"));
        }
    }

    [Fact]
    public async Task APurge_FindsWhatACallerWroteUnderAnotherSpelling()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        for (var i = 0; i < LooseKeys.Length; i++)
        {
            await InsertAsync($"spelled{i}", null, "M1", "ann", LongAgo);
            await RenameAsync($"spelled{i}", null, "m1", "annie");
        }

        await PurgeAsync(LooseKeys.Length);

        (await CountAsync("exact_trail", Holds("ann"))).Should().Be(0);
        (await CountAsync("exact_trail", "op = 'erase'")).Should().Be(LooseKeys.Length);
    }

    [Fact]
    public async Task APurge_FindsTheEntriesOfAFixedLengthKey()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertAsync("padded", null, "M1", "ann", LongAgo);
        await RenameAsync("padded", null, "M1", "annie");
        (await EntityIdsAsync("padded")).Distinct().Should().ContainSingle("the trail has one name for the row");

        await PurgeAsync(1);

        (await CountAsync("exact_trail", Holds("ann"))).Should().Be(0);
        (await CountAsync("exact_trail", "op = 'erase'")).Should().Be(1);
    }

    [Fact]
    public async Task AClear_FindsWhatACallerWroteUnderAnotherSpelling()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        _model = await LoadAsync(Cleared);
        for (var i = 0; i < LooseKeys.Length; i++)
        {
            await InsertAsync($"spelled{i}", null, "M1", "ann", LongAgo);
            await RenameAsync($"spelled{i}", null, "m1", "annie");
        }

        await ClearAsync(LooseKeys.Length);

        (await CountAsync("exact_trail", Holds("ann"))).Should().Be(0);
        for (var i = 0; i < LooseKeys.Length; i++)
            (await EntityIdsAsync($"spelled{i}")).Should().Equal(Key("M1"), Key("M1"), Key("M1"));
        await ClearAsync(0);
    }

    /// <summary>An entry recorded earlier under another spelling is not rewritten: it stays as it was, next to the new ones.</summary>
    [Fact]
    public async Task AWrite_LeavesAnEarlierEntryUnderItsOwnSpelling()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertAsync("spelled0", null, "M1", "ann", LongAgo);
        await RespellLastAsync("exact_trail", Key("m1"));

        await RenameAsync("spelled0", null, "m1", "annie");
        (await EntityIdsAsync("spelled0")).Should().Equal(Key("m1"), Key("M1"));

        await PurgeAsync(1);

        (await EntityIdsAsync("spelled0")).Should().Equal([Key("m1"), Key("M1")], "the purge replaces the entries under the row's own spelling");
        (await CountAsync("exact_trail", Holds("annie"))).Should().Be(0);
    }

    [Theory]
    [InlineData("parts", "M7")]
    [InlineData("items", 7)]
    public async Task APurge_KeepsTheEntriesOfAnEarlierRowUnderTheSameKey(string table, object key)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertAsync(table, "zenith", key, "bob", Later);
        await WriteAsync(MutationIntentAction.Delete, table, "zenith", new(), key);
        await InsertAsync(table, "acme", key, "ann", LongAgo);
        await RenameAsync(table, "acme", key, "annie");

        await PurgeAsync(1);

        (await CountAsync("trail", Holds("ann"))).Should().Be(0);
        (await CountAsync("trail", "op = 'erase' AND tenant_id = 'acme'")).Should().Be(1);
        (await CountAsync("trail", $"({Holds("bob")}) AND tenant_id = 'zenith'")).Should().Be(2);
    }

    [Fact]
    public async Task APurge_KeepsAnEntryWithoutAScopeValue()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertAsync("items", "acme", 7, "old", LongAgo);
        await ExecAsync("UPDATE trail SET tenant_id = NULL");
        await RenameAsync("items", "acme", 7, "ann");
        await ExecAsync($"UPDATE trail SET {Quoted("before")} = NULL WHERE tenant_id IS NOT NULL");

        await PurgeAsync(1);

        (await CountAsync("trail", Holds("ann"))).Should().Be(0);
        (await CountAsync("trail", $"({Holds("old")}) AND tenant_id IS NULL")).Should().Be(1);
    }

    [Fact]
    public async Task APurge_TellsTheRowsOfACascadeFromThoseThatStay()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO families (id, expires_at) VALUES (1, '2000-01-01 00:00:00'), (2, '2100-01-01 00:00:00')");
        foreach (var (code, family, tenant) in new[]
                 {
                     ("m1", 2, "zenith"), ("m2", 2, "acme"), ("m3", 2, "acme"), ("M1", 1, "acme"), ("M2", 1, "acme"), ("M3", 1, "zenith"),
                 })
            await WriteAsync(MutationIntentAction.Insert, "kin", tenant,
                new() { ["code"] = code, ["family_id"] = family, ["tenant_id"] = tenant, ["name"] = family == 1 ? "ann" : "bob" });

        await PurgeAsync(1);

        (await CountAsync("kin", "1=1")).Should().Be(3, "control: three rows went with their family");
        (await CountAsync("loose_trail", Holds("ann"))).Should().Be(0);
        (await CountAsync("loose_trail", "op = 'erase' AND tenant_id = 'acme'")).Should().Be(2);
        (await CountAsync("loose_trail", "op = 'erase' AND tenant_id = 'zenith'")).Should().Be(1);
        (await CountAsync("loose_trail", Holds("bob"))).Should().Be(3);
    }

    [Fact]
    public async Task APurge_ErasesTheRowsOfACascadeFromAJsonTrail()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO families (id, expires_at) VALUES (1, '2000-01-01 00:00:00'), (2, '2100-01-01 00:00:00')");
        foreach (var (code, family) in new[] { ("m1", 2), ("M1", 1), ("M2", 1) })
            await WriteAsync(MutationIntentAction.Insert, "json_kin", null,
                new() { ["code"] = code, ["family_id"] = family, ["name"] = family == 1 ? "ann" : "bob" });

        await PurgeAsync(1);

        (await CountAsync("json_trail", Holds("ann"))).Should().Be(0);
        (await CountAsync("json_trail", "op = 'erase'")).Should().Be(2);
        (await CountAsync("json_trail", Holds("bob"))).Should().Be(1);
    }

    [Theory]
    [InlineData("parts", "trail", "M1", "m1")]
    [InlineData("parts", "trail", "jose", "jos\u00e9")]
    [InlineData("parts", "trail", "\u00c9va", "\u00e9va")]
    [InlineData("codes", "trail", "M1", "m1")]
    [InlineData("codes", "trail", "jose", "jos\u00e9")]
    [InlineData("codes", "trail", "\u00c9va", "\u00e9va")]
    [InlineData("loosely_kept", "loose_trail", "M1", "m1")]
    [InlineData("loosely_kept", "loose_trail", "jose", "jos\u00e9")]
    [InlineData("json_kept", "json_trail", "M1", "m1")]
    [InlineData("json_kept", "json_trail", "jose", "jos\u00e9")]
    public async Task AClear_LeavesTheEntriesOfARowWhoseKeyOnlyLooksAlike(string table, string trail, string cleared, string other)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        _model = await LoadAsync(Cleared);
        await InsertAsync(table, "zenith", other, "bob", Later);
        await RenameAsync(table, "zenith", other, "bobby");
        await InsertAsync(table, "acme", cleared, "ann", LongAgo);
        await RenameAsync(table, "acme", cleared, "annie");

        await ClearAsync(1);

        (await CountAsync(table, "name = 'bobby'")).Should().Be(1, "control: the other row is still there");
        (await CountAsync(trail, Holds("ann"))).Should().Be(0);
        (await CountAsync(trail, "op = 'clear'")).Should().Be(1);
        (await CountAsync(trail, Holds("bob"))).Should().Be(2, "the other row keeps its entries");
        await ClearAsync(0);
    }

    [Fact]
    public async Task AClear_LeavesTheEntriesOfAnotherTenantsKeyWithATrailingSpace()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        _model = await LoadAsync(Cleared);
        // Some engines take the two for one key, so the first row is gone before the second comes.
        await InsertAsync("parts", "zenith", "M1 ", "bob", Later);
        await WriteAsync(MutationIntentAction.Delete, "parts", "zenith", new(), "M1 ");
        await InsertAsync("parts", "acme", "M1", "ann", LongAgo);

        await ClearAsync(1);

        (await CountAsync("trail", Holds("ann"))).Should().Be(0);
        (await CountAsync("trail", Holds("bob"))).Should().Be(2);
        await ClearAsync(0);
    }

    [Fact]
    public async Task AClear_LeavesTheEntriesOfABinaryKeyWhoseTextDiffersInLetterCaseOnly()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        _model = await LoadAsync(Cleared);
        // AAAA and aaaa in base64.
        await InsertAsync("digests", null, new byte[] { 0x69, 0xA6, 0x9A }, "bob", Later);
        await InsertAsync("digests", null, new byte[] { 0, 0, 0 }, "ann", LongAgo);

        await ClearAsync(1);

        (await CountAsync("loose_trail", Holds("ann"))).Should().Be(0);
        (await CountAsync("loose_trail", Holds("bob"))).Should().Be(1);
        await ClearAsync(0);
    }

    [Fact]
    public async Task AClear_ReachesEntriesThatSpellTheRowsKeyOtherwise()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        _model = await LoadAsync(Cleared);
        for (var i = 0; i < LooseKeys.Length; i++)
        {
            await InsertAsync($"loose{i}", null, "M1", "ann", LongAgo);
            await RenameAsync($"loose{i}", null, "m1", "annie");
            await RespellLastAsync("loose_trail", Key("m1"));
            await InsertAsync($"loose{i}", null, "M2", "bob", Later);
            // Emptied by hand, so that only the entries make the row due.
            await ExecAsync($"UPDATE loose{i} SET name = '' WHERE code = 'M1'");
        }

        await ClearAsync(LooseKeys.Length);

        (await CountAsync("loose_trail", Holds("ann"))).Should().Be(0, "the tracked table takes both spellings for one key");
        (await CountAsync("loose_trail", Holds("bob"))).Should().Be(LooseKeys.Length);
        await ClearAsync(0);
    }

    [Theory]
    [InlineData("parts", "M7")]
    [InlineData("items", 7)]
    public async Task AClear_LeavesTheEntriesOfAnEarlierRowUnderTheSameKey(string table, object key)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        _model = await LoadAsync(Cleared);
        await InsertAsync(table, "zenith", key, "bob", Later);
        await WriteAsync(MutationIntentAction.Delete, table, "zenith", new(), key);
        await InsertAsync(table, "acme", key, "ann", LongAgo);
        await RenameAsync(table, "acme", key, "annie");

        await ClearAsync(1);

        (await CountAsync("trail", Holds("ann"))).Should().Be(0);
        (await CountAsync("trail", "op = 'clear' AND tenant_id = 'acme'")).Should().Be(1);
        (await CountAsync("trail", $"({Holds("bob")}) AND tenant_id = 'zenith'")).Should().Be(2);
        await ClearAsync(0);
    }

    [Fact]
    public async Task AClear_LeavesAnEntryWithoutAScopeValue_UntilItIsFilledIn()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        _model = await LoadAsync(Cleared);
        await InsertAsync("items", "acme", 7, "old", LongAgo);
        await ExecAsync("UPDATE trail SET tenant_id = NULL");
        await RenameAsync("items", "acme", 7, "ann");

        await ClearAsync(1);

        (await CountAsync("trail", Holds("ann"))).Should().Be(0);
        (await CountAsync("trail", $"({Holds("old")}) AND tenant_id IS NULL")).Should().Be(1);
        await ClearAsync(0);

        await ExecAsync("UPDATE trail SET tenant_id = 'acme' WHERE tenant_id IS NULL");
        await ClearAsync(1);
        (await CountAsync("trail", Holds("old"))).Should().Be(0);
        await ClearAsync(0);
    }

    [Fact]
    public async Task AnUpdateByABase64Key_RecordsTheRow()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertAsync("digests", null, new byte[] { 0, 0, 0 }, "ann", Later);

        await RenameAsync("digests", null, "AAAA", "bob");

        (await CountAsync("loose_trail", "op = 'update'")).Should().Be(1);
        (await CountAsync("loose_trail", Holds("ann"))).Should().Be(2, "the update records what the row held");
    }

    [Theory]
    [InlineData("tags", "trail", "M1")]
    [InlineData("tags", "trail", "M123456789")]
    [InlineData("json_tags", "json_trail", "M1")]
    public async Task AClear_ReachesTheEntriesOfAFixedLengthKey(string table, string trail, string key)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        _model = await LoadAsync(Cleared);
        await InsertAsync(table, null, "m1", "bob", Later);
        await RespellLastAsync(trail, Key("m1"));
        await InsertAsync(table, null, key, "ann", LongAgo);
        await RespellLastAsync(trail, Key(key));
        if (CharPads)
        {
            await RenameAsync(table, null, key.PadRight(10), "annika");
            await RespellLastAsync(trail, Key(key.PadRight(10)));
        }
        // Emptied by hand, so that only the entries make the row due.
        await ExecAsync($"UPDATE {table} SET name = '' WHERE name <> 'bob'");

        await ClearAsync(1);

        (await CountAsync(trail, Holds("ann"))).Should().Be(0);
        (await CountAsync(trail, Holds("bob"))).Should().Be(1);
        await ClearAsync(0);
    }

    [Theory]
    [InlineData("A", "A ")]
    [InlineData("A ", "A")]
    public async Task AClear_ReachesTheEntriesOfAKeyWithOneFixedLengthPart(string shelf, string otherShelf)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        _model = await LoadAsync(Cleared);
        async Task AddAsync(string on, string name, DateTime expires)
        {
            await WriteAsync(MutationIntentAction.Insert, "shelf_tags", null,
                new() { ["code"] = "M1", ["shelf"] = on, ["name"] = name, ["expires_at"] = expires });
            await RespellLastAsync("trail", Key("M1", on));
        }
        await AddAsync(SpacesCount ? otherShelf : "B", "bob", Later);
        await AddAsync(shelf, "ann", LongAgo);

        await ClearAsync(1);

        (await CountAsync("trail", Holds("ann"))).Should().Be(0);
        (await CountAsync("trail", Holds("bob"))).Should().Be(1);
        await ClearAsync(0);
    }

    [Theory]
    [InlineData("tags", "trail", "M1")]
    [InlineData("tags", "trail", "M123456789")]
    [InlineData("json_tags", "json_trail", "M1")]
    public async Task APurge_ErasesTheEntriesOfAFixedLengthKey(string table, string trail, string key)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertAsync(table, null, "m1", "bob", Later);
        await RespellLastAsync(trail, Key("m1"));
        await InsertAsync(table, null, "M12", "bob", Later);
        await RespellLastAsync(trail, Key("M12"));
        await InsertAsync(table, null, key, "ann", LongAgo);
        await RespellLastAsync(trail, Key(key));
        await RenameAsync(table, null, key, "annie");
        await RespellLastAsync(trail, Key(key));
        if (CharPads)
        {
            await RenameAsync(table, null, key.PadRight(10), "annika");
            await RespellLastAsync(trail, Key(key.PadRight(10)));
        }

        await PurgeAsync(1);

        (await CountAsync(trail, Holds("ann"))).Should().Be(0);
        (await CountAsync(trail, "op = 'erase'")).Should().Be(1);
        (await CountAsync(trail, Holds("bob"))).Should().Be(2);
    }

    [Theory]
    [InlineData("M1", "M1 ")]
    [InlineData("M1 ", "M1")]
    public async Task APurge_TellsTrailingSpacesApart_WhereTheKeyColumnDoes(string purged, string other)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        Assert.SkipUnless(SpacesCount, "no such key type");
        // Without padding a CHAR key is such a key too.
        foreach (var table in CharPads ? new[] { "words" } : ["words", "tags"])
        {
            await InsertAsync(table, null, other, "bob", Later);
            await InsertAsync(table, null, purged, "ann", LongAgo);
        }

        await PurgeAsync(CharPads ? 1 : 2);

        (await CountAsync("trail", Holds("ann"))).Should().Be(0);
        (await CountAsync("trail", Holds("bob"))).Should().Be(CharPads ? 1 : 2);
    }

    [Theory]
    [InlineData("A", "A ")]
    [InlineData("A ", "A")]
    public async Task APurge_ErasesTheEntriesOfAKeyWithOneFixedLengthPart(string shelf, string otherShelf)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        async Task AddAsync(string code, string on, string name, DateTime expires)
        {
            await WriteAsync(MutationIntentAction.Insert, "shelf_tags", null,
                new() { ["code"] = code, ["shelf"] = on, ["name"] = name, ["expires_at"] = expires });
            await RespellLastAsync("trail", Key(code, on));
        }
        await AddAsync("M1", SpacesCount ? otherShelf : "B", "bob", Later);
        await AddAsync("M2", shelf, "bob", Later);
        await AddAsync("M1", shelf, "ann", LongAgo);

        await PurgeAsync(1);

        (await CountAsync("trail", Holds("ann"))).Should().Be(0);
        (await CountAsync("trail", "op = 'erase'")).Should().Be(1);
        (await CountAsync("trail", Holds("bob"))).Should().Be(2);
    }

    /// <summary>Gives the newest entry the caller's spelling of the key, as an earlier version recorded it.</summary>
    private async Task RespellLastAsync(string trail, string entityId)
    {
        var id = Convert.ToInt64(await ScalarAsync($"SELECT MAX(id) FROM {trail}"));
        await ExecAsync($"UPDATE {trail} SET entity_id = '{entityId}' WHERE id = {id}");
    }

    private static string Key(string code, string shelf) => $"{{\"code\":\"{code}\",\"shelf\":\"{shelf}\"}}";

    private static string Key(string code) => $"{{\"code\":\"{code}\"}}";

    private async Task<List<string>> EntityIdsAsync(string table)
    {
        await using var connection = _connections.GetConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT entity_id FROM exact_trail WHERE entity = '{Schema}.{table}' ORDER BY id";
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<string>();
        while (await reader.ReadAsync())
            ids.Add(reader.GetString(0));
        return ids;
    }

    private string Holds(string name) => $"{Quoted("before")} LIKE '%{name}%' OR {Quoted("after")} LIKE '%{name}%'";

    private Task InsertAsync(string table, string? tenant, object key, string name, DateTime expires)
    {
        var row = new Dictionary<string, object?> { [table == "items" ? "id" : "code"] = key, ["name"] = name, ["expires_at"] = expires };
        if (tenant is not null)
            row["tenant_id"] = tenant;
        return WriteAsync(MutationIntentAction.Insert, table, tenant, row);
    }

    private Task RenameAsync(string table, string? tenant, object key, string name)
        => WriteAsync(MutationIntentAction.Update, table, tenant, new() { ["name"] = name }, key);

    private async Task WriteAsync(MutationIntentAction action, string table, string? tenant, Dictionary<string, object?> data, object? key = null)
        => (await _mutations.ExecuteAsync(new MutationIntent
        {
            Table = table, Action = action, Data = data, PrimaryKey = key is null ? null : new[] { key },
            UserContext = new Dictionary<string, object?> { ["tenant_id"] = tenant },
        })).AffectedRows.Should().Be(1);

    private async Task PurgeAsync(int rows) => (await PassAsync()).RowsPurged.Should().Be(rows);

    private async Task ClearAsync(int rows) => (await PassAsync()).RowsCleared.Should().Be(rows);

    private async Task<RetentionPurgeOutcome> PassAsync()
    {
        var log = new FakeLogger();
        var reader = new QueryIntentExecutor(_endpoints, new QueryTransformerService(new FilterTransformersWrap
        {
            Transformers = [new TenantFilterTransformer()],
        }));
        var engine = new RetentionPurgeEngine(reader, _mutations, _endpoints, clock: () => Now, logger: log);
        var outcome = await engine.PurgeOnceAsync(_model, _connections, EndpointPath, CancellationToken.None);
        outcome.Should().BeEquivalentTo(new { RowsFailed = 0, SweepsFailed = 0 },
            string.Join("; ", log.Collector.GetSnapshot().Select(entry => entry.Exception?.ToString().Replace('{', '(').Replace('}', ')'))));
        return outcome;
    }

    private async Task<long> CountAsync(string table, string where)
        => Convert.ToInt64(await ScalarAsync($"SELECT COUNT(*) FROM {table} WHERE {where}"));

    protected async Task ExecAsync(string sql) => await ScalarAsync(sql);

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = _connections.GetConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }
}

public sealed class SqliteHistoryTrailKeyDialectTests : HistoryTrailKeyDialectTestBase
{
    private readonly string _connectionString = $"Data Source=bifrost_trail_key_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection? _keepAlive;

    protected override bool Available => true;
    protected override string Schema => "main";
    protected override string Text => "TEXT";
    protected override string ShortText => "TEXT";
    protected override string Time => "DATETIME";
    protected override string Identity => "INTEGER PRIMARY KEY";
    protected override string Binary => "BLOB";
    protected override string ExactKey => "TEXT";
    protected override string FixedKey => "CHAR";
    protected override bool CharPads => false;
    protected override string[] LooseKeys => ["TEXT COLLATE NOCASE"];
    protected override string DocumentedEntityId => "TEXT";
    protected override string LooseEntityId => "TEXT COLLATE NOCASE";

    protected override async Task<IDbConnFactory> CreateDatabaseAsync()
    {
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync();
        return new SqliteDbConnFactory(_connectionString);
    }

    protected override async Task DropDatabaseAsync()
    {
        if (_keepAlive is not null)
            await _keepAlive.DisposeAsync();
    }
}

public sealed class PostgresHistoryTrailKeyDialectTests : HistoryTrailKeyDialectTestBase
{
    private TestDatabase? _db;

    protected override bool Available => TestDatabases.IsConfigured(TestEngine.Postgres);
    protected override string Schema => "public";
    protected override string Text => "TEXT";
    protected override string ShortText => "TEXT";
    protected override string Time => "TIMESTAMP";
    protected override string Identity => "INT GENERATED ALWAYS AS IDENTITY PRIMARY KEY";
    protected override string Binary => "BYTEA";
    protected override string ExactKey => "TEXT";
    protected override string[] LooseKeys => ["TEXT COLLATE ignore_case", "CITEXT"];
    protected override string DocumentedEntityId => "JSONB";
    protected override string LooseEntityId => "TEXT COLLATE ignore_case";
    protected override string JsonEntityId => "JSONB";

    protected override async Task<IDbConnFactory> CreateDatabaseAsync()
    {
        _db = await TestDatabases.CreateAsync(TestEngine.Postgres, "trail_key");
        await using var connection = new Npgsql.NpgsqlConnection(_db.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE EXTENSION citext; CREATE COLLATION ignore_case (provider = icu, locale = 'und-u-ks-level2', deterministic = false)";
        await command.ExecuteNonQueryAsync();
        await connection.ReloadTypesAsync();
        return new BifrostQL.Ngsql.PostgresDbConnFactory(_db.ConnectionString);
    }

    protected override async Task DropDatabaseAsync()
    {
        if (_db is not null)
            await _db.DisposeAsync();
    }
}

public sealed class SqlServerHistoryTrailKeyDialectTests : HistoryTrailKeyDialectTestBase
{
    private TestDatabase? _db;

    protected override bool Available => TestDatabases.IsConfigured(TestEngine.SqlServer);
    protected override string Schema => "dbo";
    protected override string Text => "NVARCHAR(MAX)";
    protected override string ShortText => "NVARCHAR(200)";
    protected override string Time => "DATETIME2";
    protected override string Identity => "INT IDENTITY(1,1) PRIMARY KEY";
    protected override string Binary => "VARBINARY(20)";
    protected override string ExactKey => "NVARCHAR(50) COLLATE Latin1_General_CS_AS";
    protected override bool SpacesCount => false;
    protected override string FixedKey => "CHAR(10) COLLATE Latin1_General_CS_AS";
    protected override string[] LooseKeys => ["NVARCHAR(50)", "VARCHAR(50) COLLATE Latin1_General_CI_AS"];
    protected override string DocumentedEntityId => "NVARCHAR(256)";
    protected override string LooseEntityId => "NVARCHAR(256) COLLATE Latin1_General_CI_AI";

    protected override async Task<IDbConnFactory> CreateDatabaseAsync()
    {
        _db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "trail_key");
        return new BifrostQL.SqlServer.SqlServerDbConnFactory(_db.ConnectionString);
    }

    protected override async Task DropDatabaseAsync()
    {
        if (_db is not null)
            await _db.DisposeAsync();
    }
}

public sealed class MySqlHistoryTrailKeyDialectTests : HistoryTrailKeyDialectTestBase
{
    private TestDatabase? _db;

    protected override bool Available => TestDatabases.IsConfigured(TestEngine.MySql);
    protected override string Schema => _db!.Name;
    protected override string Text => "LONGTEXT";
    protected override string ShortText => "VARCHAR(200)";
    protected override string Time => "DATETIME(6)";
    protected override string Identity => "INT AUTO_INCREMENT PRIMARY KEY";
    protected override string Binary => "VARBINARY(20)";
    protected override string ExactKey => "VARCHAR(50) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
    protected override string SpacedKey => "VARCHAR(50) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin";
    // Of the exact collations the one under which a padded key names the row.
    protected override string FixedKey => "CHAR(10) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
    protected override string[] LooseKeys =>
        ["VARCHAR(50) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci", "VARCHAR(50) CHARACTER SET latin1 COLLATE latin1_swedish_ci"];
    protected override string DocumentedEntityId => "VARCHAR(512)";
    protected override string LooseEntityId => "VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci";
    protected override string JsonEntityId => "JSON";
    protected override string Quoted(string name) => $"`{name}`";

    protected override async Task<IDbConnFactory> CreateDatabaseAsync()
    {
        _db = await TestDatabases.CreateAsync(TestEngine.MySql, "trail_key");
        return new BifrostQL.MySql.MySqlDbConnFactory(_db.ConnectionString);
    }

    protected override async Task DropDatabaseAsync()
    {
        if (_db is not null)
            await _db.DisposeAsync();
    }
}
