using BifrostQL.Core.Model;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Storage;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Core.Test.Integration.Sqlite;

/// <summary>
/// Metadata the consumer docs promise, loaded through the real loader and validator:
/// <list type="bullet">
/// <item>a model-wide <c>:root { storage }</c> default bucket was refused at load as an unknown
/// model key, although the file-storage guide's first example declares one;</item>
/// <item><c>storage</c> and <c>file</c> values were only parsed on the first upload, so a typo'd
/// cap loaded fine (and an unknown <c>file</c> key was silently dropped);</item>
/// <item><c>generic-table: true</c> published <c>_table</c> while the resolver treated only
/// <c>enabled</c> as on, so the field refused every table;</item>
/// <item><c>raw-sql</c>, <c>batch-duplicate-policy</c> and an empty <c>approval:</c> loaded with a
/// value nothing understood (the last one with its writes ungated).</item>
/// </list>
/// </summary>
public sealed class StorageAndGenericTableMetadataTests : IAsyncLifetime
{
    private readonly string _connString =
        $"Data Source=storage_generic_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await using var cmd = new SqliteCommand(
            "CREATE TABLE docs (id INTEGER PRIMARY KEY, title TEXT NOT NULL, body TEXT NULL)", _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private Task<IDbModel> LoadAsync(params string[] rules)
        => new DbModelLoader(new SqliteDbConnFactory(_connString), new MetadataLoader(rules)).LoadAsync();

    [Fact]
    public async Task RootStorage_Loads_AndIsTheBucketForAFileColumnOnATableWithoutStorage()
    {
        var model = await LoadAsync(
            ":root { storage: `bucket:root-bucket;provider:local` }",
            "main.docs.body { file: type:document }");

        var docs = model.GetTableFromDbName("main", "docs");
        var service = new FileStorageService();

        service.GetBucketConfig(docs, docs.ColumnLookup["body"], model)!.BucketName.Should().Be("root-bucket");
        service.IsFileStorageColumn(docs, docs.ColumnLookup["body"], model).Should().BeTrue(
            "control: the file-tagged column is a file column");
        service.IsFileStorageColumn(docs, docs.ColumnLookup["title"], model).Should().BeFalse(
            "a model-wide default bucket says where file columns store, it does not make every column one");
    }

    [Theory]
    [InlineData("main.docs { storage: `bucket:b;maxsizee:10` }", "maxsizee")]
    [InlineData("main.docs.body { storage: `bucket:b;mimetypess:image/png` }", "mimetypess")]
    [InlineData(":root { storage: `bucket:b;regon:us-east-1` }", "regon")]
    [InlineData("main.docs.body { file: `type:image;maxsise:10` }", "maxsise")]
    public async Task MisspelledStorageOrFileKey_RefusesModelLoad(string rule, string misspelled)
    {
        // The value is backtick-quoted: a bare ';' would end the metadata property, and the
        // misspelled key would be refused as an unknown metadata key instead of by the parser.
        var act = () => LoadAsync(rule);

        var thrown = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        thrown.Should().Contain(misspelled);
        thrown.Should().Contain("config key", "the storage/file parser refused it, not the metadata-key allow-list");
    }

    [Fact]
    public async Task FilePointerInput_TakesOnlyItsOneValue()
    {
        await LoadAsync("main.docs.body { file: document; file-pointer-input: caller }");
        (await FluentActions.Awaiting(() => LoadAsync("main.docs.body { file: document; file-pointer-input: anyone }"))
            .Should().ThrowAsync<InvalidOperationException>()).WithMessage("*the only value is 'caller'*");
    }

    [Fact]
    public async Task CorrectlySpelledStorageAndFileValues_Load()
    {
        var act = () => LoadAsync(
            ":root { storage: `bucket:b;region:us-east-1` }",
            "main.docs { storage: `bucket:b;maxsize:10` }",
            "main.docs.body { file: `type:image;maxsize:10` }");

        await act.Should().NotThrowAsync("control: the misspelled cases differ only in the key");
    }

    [Fact]
    public async Task BareFileMarker_StillLoads()
    {
        var model = await LoadAsync("main.docs.body { file: json }");

        var docs = model.GetTableFromDbName("main", "docs");
        new FileStorageService().IsFileStorageColumn(docs, docs.ColumnLookup["body"], model).Should().BeTrue();
    }

    [Theory]
    [InlineData("enabled")]
    [InlineData("true")]
    [InlineData("on")]
    public async Task GenericTableOnSwitch_PublishesTheField_AndEnablesTheResolver(string token)
    {
        var model = await LoadAsync($":root {{ generic-table: {token} }}");

        var schema = DbSchema.FromModel(model);
        schema.Initialize();

        schema.Query.Fields.Select(f => f.Name).Should().Contain("_table", "control: the field is published");
        GenericTableConfig.FromModel(model).Enabled.Should().BeTrue(
            "the resolver behind a published _table must not refuse every table");
    }

    [Fact]
    public async Task GenericTableNonSwitchValue_RefusesModelLoad()
    {
        var act = () => LoadAsync(":root { generic-table: maybe }");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("generic-table");
    }

    [Fact]
    public async Task RawSqlNonSwitchValue_RefusesModelLoad()
    {
        // A typo ("enabeld") used to leave _rawQuery off with no error.
        var act = () => LoadAsync(":root { raw-sql: enabeld }");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("raw-sql");
    }

    [Theory]
    [InlineData("enabled", true)]
    [InlineData("true", true)]
    [InlineData("off", false)]
    public async Task RawSqlSwitchValue_Loads_AndSetsTheField(string token, bool published)
    {
        var model = await LoadAsync($":root {{ raw-sql: {token} }}");

        var schema = DbSchema.FromModel(model);
        schema.Initialize();

        schema.Query.Fields.Select(f => f.Name).Contains("_rawQuery").Should().Be(published);
    }

    [Fact]
    public async Task BatchDuplicatePolicyTypo_RefusesModelLoad()
    {
        // Used to load, then throw a raw InvalidOperationException on the first batch with a repeated key.
        var act = () => LoadAsync("main.docs { batch-duplicate-policy: rejct }");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("batch-duplicate-policy").And.Contain("rejct");
    }

    [Theory]
    [InlineData("reject")]
    [InlineData("last-wins")]
    public async Task BatchDuplicatePolicy_Loads(string policy)
    {
        var act = () => LoadAsync($"main.docs {{ batch-duplicate-policy: {policy} }}");

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task EmptyApprovalValue_RefusesModelLoad()
    {
        // Used to load as "no approval gate", applying the table's writes ungated.
        var act = () => LoadAsync("main.docs { approval: ; approver-role: reviewer }");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("'approval'").And.Contain("empty");
    }

    [Fact]
    public async Task ApprovalEnabled_Loads()
    {
        var act = () => LoadAsync("main.docs { approval: enabled; approver-role: reviewer }");

        await act.Should().NotThrowAsync();
    }
}
