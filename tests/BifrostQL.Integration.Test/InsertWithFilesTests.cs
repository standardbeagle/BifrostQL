using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Storage;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BifrostQL.Integration.Test;

/// <summary>
/// X-34: <c>&lt;table&gt;(insertWithFiles: …)</c> creates a row whose file column is NOT NULL, as a
/// caller who may create and read but not update, in one mutation. Over the production registrar,
/// on PostgreSQL and SQLite, with files in a real folder. Every refusal compares the rows and the
/// stored files before and after it.
///
/// <para>Fixture: accounts <c>acme</c> and <c>globex</c>, an invoice each, and attachments bound to
/// an invoice of their own account by a composite foreign key, and to a kind by one the database
/// checks at COMMIT. An
/// <c>accounting</c> caller may create and delete attachments; nobody may update one.</para>
/// </summary>
public sealed class InsertWithFilesTests
{
    private const string Sqlite = "sqlite";
    private const string Postgres = "postgres";
    private const int MaxSize = 1000;

    private static readonly byte[] Brief = Encoding.UTF8.GetBytes("%PDF-1.7 brief é \0 \x01");

    private const string Insert =
        "mutation($row: invoice_attachments_insert_with_files!) { invoice_attachments(insertWithFiles: $row) }";

    private static Dictionary<string, object?> Row(
        int invoice = 1, string? name = "Brief", byte[]? content = null, string? filename = "brief.pdf", string? contentType = "application/pdf")
        => new()
        {
            ["invoice_id"] = invoice,
            ["name"] = name,
            ["file"] = FileOf(content, filename, contentType),
        };

    private static Dictionary<string, object?> FileOf(
        byte[]? content = null, string? filename = "brief.pdf", string? contentType = "application/pdf")
        => new()
        {
            ["content"] = Convert.ToBase64String(content ?? Brief),
            ["filename"] = filename,
            ["contentType"] = contentType,
        };

    // ---- the create --------------------------------------------------------------------------

    [SkippableTheory]
    [InlineData(Sqlite)]
    [InlineData(Postgres)]
    public async Task ACallerWhoMayOnlyCreate_InsertsTheRowWithItsFile_AndReadsBackTheBytes(string engine)
    {
        await using var host = await Host.StartAsync(engine);

        var reply = await host.PostAsync(Insert, Accounting, new { row = Row() });

        // The answer is the new row's key, as a plain insert's is.
        var id = Ok(reply).GetProperty("invoice_attachments").GetInt32();
        var row = (await host.RowsAsync("SELECT * FROM invoice_attachments")).Should().ContainSingle().Subject;
        row["id"].Should().Be(id.ToString(CultureInfo.InvariantCulture));
        row["account_id"].Should().Be("acme", "the tenant is stamped as on any insert");
        row["name"].Should().Be("Brief");
        row["created_by"].Should().Be("ann", "the audit actor is who uploaded");
        var pointer = FileMetadata.FromJson(row["file"]!)!;
        pointer.OriginalName.Should().Be("brief.pdf");
        pointer.ContentType.Should().Be("application/pdf");
        pointer.Size.Should().Be(Brief.Length);

        var (path, bytes) = host.Files().Should().ContainSingle().Subject;
        path.Should().Be(pointer.FileKey);
        bytes.Should().Equal(Brief);

        var download = Ok(await host.PostAsync(
            $"{{ _fileDownload(table: \"invoice_attachments\", column: \"file\", recordId: \"{id}\") {{ fileKey originalName size }} }}", Accounting));
        download.GetProperty("_fileDownload").GetProperty("fileKey").GetString().Should().Be(pointer.FileKey);

        // One insert to the trail and one to the outbox, each with the finished row.
        var trail = (await host.RowsAsync("SELECT op, actor, after FROM __history")).Should().ContainSingle().Subject;
        trail["op"].Should().Be("insert");
        trail["actor"].Should().Be("ann");
        trail["after"].Should().Contain(pointer.FileKey);
        (await host.RowsAsync("SELECT op FROM __outbox")).Should().ContainSingle().Which["op"].Should().Be("insert");
    }

    [SkippableTheory]
    [InlineData(Sqlite)]
    [InlineData(Postgres)]
    public async Task NothingIsVisibleToASecondConnection_WhileTheFileIsStored(string engine)
    {
        await using var host = await Host.StartAsync(engine);
        long? seen = null;
        host.Hook.OnStored = async () => seen = await host.CountAsync("invoice_attachments");

        Ok(await host.PostAsync(Insert, Accounting, new { row = Row() }));

        seen.Should().Be(0, "the bytes are already stored and the row is not committed");
        (await host.CountAsync("invoice_attachments")).Should().Be(1);
    }

    [SkippableTheory]
    [InlineData(Sqlite, null)]
    [InlineData(Postgres, null)]
    [InlineData(Sqlite, "key-1")]
    [InlineData(Postgres, "key-1")]
    public async Task NoTransactionIsOpen_WhileTheFileIsStored(string engine, string? idempotencyKey)
    {
        await using var host = await Host.StartAsync(engine);
        long? open = null;
        host.Hook.OnStored = async () =>
        {
            if (engine == Postgres)
                open = long.Parse((await host.RowsAsync(
                    "SELECT COUNT(*) AS n FROM pg_stat_activity WHERE datname = current_database() AND state LIKE 'idle in transaction%'"))
                    .Single()["n"]!, CultureInfo.InvariantCulture);
            else
            {
                // SQLite allows one writer: this fails at once while another transaction holds it.
                await host.ExecAsync("PRAGMA busy_timeout = 0; UPDATE invoices SET number = 'A-2' WHERE id = 1;", timeoutSeconds: 1);
                open = 0;
            }
        };

        Ok(await host.PostAsync(Insert, Accounting, new { row = Row() }, idempotencyKey));

        open.Should().Be(0);
    }

    [SkippableTheory]
    [InlineData(Sqlite)]
    [InlineData(Postgres)]
    public async Task UpdateStaysDenied_ByEveryForm(string engine)
    {
        await using var host = await Host.StartAsync(engine);
        var id = Ok(await host.PostAsync(Insert, Accounting, new { row = Row() })).GetProperty("invoice_attachments").GetInt32();
        var before = await host.SnapshotAsync();

        Refused(await host.PostAsync($"mutation {{ invoice_attachments(update: {{ id: {id}, name: \"x\" }}) }}", Accounting), BifrostExecutionError.AccessDeniedCode);
        Refused(await host.PostAsync(
            "mutation($f: Upload!) { _fileUpload(table: \"invoice_attachments\", column: \"file\", recordId: \"" + id +
            "\", file: $f, filename: \"b.pdf\", contentType: \"application/pdf\") { success } }",
            Accounting, new { f = Convert.ToBase64String(Brief) }), BifrostExecutionError.AccessDeniedCode);

        (await host.SnapshotAsync()).Should().Be(before);
    }

    [Fact]
    public async Task AHostileFilename_IsTheOriginalNameOnly_AndNeverPartOfTheKey()
    {
        await using var host = await Host.StartAsync(Sqlite);
        const string hostile = "../../globex/secret.p\\..\\df";

        Ok(await host.PostAsync(Insert, Accounting, new { row = Row(filename: hostile) }));

        var pointer = FileMetadata.FromJson((await host.RowsAsync("SELECT file FROM invoice_attachments")).Single()["file"]!)!;
        pointer.OriginalName.Should().Be(hostile);
        pointer.FileKey.Should().MatchRegex("^invoice_attachments/file/[0-9a-f]{32}_[0-9]{17}_[0-9a-f]{8}$");
        host.Files().Should().ContainSingle().Which.Path.Should().Be(pointer.FileKey);
    }

    [Fact]
    public async Task TheSchemaHasNoWayToSendAKey()
    {
        await using var host = await Host.StartAsync(Sqlite);
        var before = await host.SnapshotAsync();
        var asText = Row();
        asText["file"] = new FileMetadata { FileKey = "invoice_attachments/file/existing.pdf", Size = 1 }.ToJson();
        Refused(await host.PostAsync(Insert, Accounting, new { row = asText }));

        foreach (var field in new[] { "fileKey", "key", "path", "bucket" })
        {
            var withKey = Row();
            ((Dictionary<string, object?>)withKey["file"]!)[field] = "invoice_attachments/file/existing.pdf";
            Refused(await host.PostAsync(Insert, Accounting, new { row = withKey }));
        }

        (await host.SnapshotAsync()).Should().Be(before);
    }

    // ---- refusals: rows and files are as they were -----------------------------------------------

    public static IEnumerable<object[]> Refusals()
    {
        foreach (var engine in new[] { Sqlite, Postgres })
        {
            foreach (var refusal in new[]
                     {
                         "denied create", "another account", "another account's invoice", "missing file", "null file", "empty file",
                         "no name", "invalid name", "oversized", "content type", "no content type", "constraint", "constraint at commit",
                         "storage failure", "half-stored file", "second file oversized", "second file's content type",
                     })
                yield return new object[] { engine, refusal };
        }
    }

    [SkippableTheory]
    [MemberData(nameof(Refusals))]
    public async Task ARefusedInsert_LeavesNoRowAndOnlyTheFilesThatWereThere(string engine, string refusal)
    {
        await using var host = await Host.StartAsync(engine);
        // A row, and so a file, of the same name is already there.
        Ok(await host.PostAsync(Insert, Accounting, new { row = Row() }));
        var before = await host.SnapshotAsync();
        var stores = host.Hook.Stores;

        var caller = Accounting;
        var row = Row(name: "Second");
        string? code = null;
        var reachesStorage = false;
        switch (refusal)
        {
            case "denied create":
                (caller, code) = (Member, BifrostExecutionError.AccessDeniedCode);
                break;
            case "another account":
                // The tenant column is the server's: a caller naming another account's is stamped
                // with their own, so the invoice is another account's.
                row["account_id"] = "globex";
                row["invoice_id"] = 2;
                code = BifrostExecutionError.AccessDeniedCode;
                break;
            case "another account's invoice":
                row["invoice_id"] = 2;
                code = BifrostExecutionError.AccessDeniedCode;
                break;
            case "constraint at commit":
                // A deferred foreign key: the row is written, and the COMMIT is what fails.
                row["kind_id"] = 99;
                (code, reachesStorage) = (BifrostExecutionError.ForeignKeyViolationCode, true);
                break;
            case "missing file":
                row.Remove("file");
                break;
            case "null file":
                row["file"] = null;
                break;
            case "empty file":
                ((Dictionary<string, object?>)row["file"]!)["content"] = "";
                break;
            case "no name":
                row.Remove("name");
                break;
            case "invalid name":
                row["name"] = new string('x', 41);
                break;
            case "oversized":
                (row, code) = (Row(name: "Second", content: new byte[MaxSize + 1]), FileStorageErrors.FileTooLargeCode);
                break;
            case "content type":
                (row, code) = (Row(name: "Second", contentType: "text/html"), FileStorageErrors.ContentTypeNotAllowedCode);
                break;
            case "no content type":
                (row, code) = (Row(name: "Second", contentType: null), FileStorageErrors.ContentTypeRequiredCode);
                break;
            case "constraint":
                (row, code, reachesStorage) = (Row(), BifrostExecutionError.ConflictCode, true);
                break;
            case "storage failure":
                (host.Hook.FailBeforeStore, code, reachesStorage) = (true, FileStorageErrors.StorageFailedCode, true);
                break;
            case "second file oversized":
                (row["cover"], code) = (FileOf(content: new byte[MaxSize + 1]), FileStorageErrors.FileTooLargeCode);
                break;
            case "second file's content type":
                (row["cover"], code) = (FileOf(contentType: "text/html"), FileStorageErrors.ContentTypeNotAllowedCode);
                break;
            case "half-stored file":
                (host.Hook.FailAfterStore, code, reachesStorage) = (true, FileStorageErrors.StorageFailedCode, true);
                break;
        }

        var error = Refused(await host.PostAsync(Insert, caller, new { row }), code);

        (await host.SnapshotAsync()).Should().Be(before);
        (host.Hook.Stores - stores).Should().Be(reachesStorage ? 1 : 0,
            "a write the chain, the schema or the limits refuse never reaches storage");
        error.GetRawText().Should().NotContain(Hook.FailureText, "a provider's own text is the server's");
    }

    [Fact]
    public async Task AnAnonymousCaller_IsRefused_AndStoresNothing()
    {
        await using var host = await Host.StartAsync(Sqlite);
        var before = await host.SnapshotAsync();

        Refused(await host.PostAsync(Insert, null, new { row = Row() }));

        host.Hook.Stores.Should().Be(0);
        (await host.SnapshotAsync()).Should().Be(before);
    }

    [Fact]
    public async Task ACleanupThatFails_StillAnswersTheOriginalRefusal()
    {
        await using var host = await Host.StartAsync(Sqlite);
        Ok(await host.PostAsync(Insert, Accounting, new { row = Row() }));
        host.Hook.FailDelete = true;

        Refused(await host.PostAsync(Insert, Accounting, new { row = Row() }), BifrostExecutionError.ConflictCode);

        (await host.CountAsync("invoice_attachments")).Should().Be(1);
    }

    // ---- the write's neighbours ---------------------------------------------------------------

    [SkippableTheory]
    [InlineData(Sqlite)]
    [InlineData(Postgres)]
    public async Task ARowATriggerDrops_IsRefused_AndItsFileRemoved(string engine)
    {
        await using var host = await Host.StartAsync(engine, extraDdl: engine == Sqlite
            ? "CREATE TRIGGER drop_it BEFORE INSERT ON invoice_attachments WHEN NEW.name = 'dropped' BEGIN SELECT RAISE(IGNORE); END;"
            : "CREATE FUNCTION drop_it() RETURNS trigger LANGUAGE plpgsql AS $t$ BEGIN IF NEW.name = 'dropped' THEN RETURN NULL; END IF; RETURN NEW; END $t$;" +
              "CREATE TRIGGER drop_it BEFORE INSERT ON invoice_attachments FOR EACH ROW EXECUTE FUNCTION drop_it();");
        var before = await host.SnapshotAsync();

        Refused(await host.PostAsync(Insert, Accounting, new { row = Row(name: "dropped") }));

        host.Hook.Stores.Should().Be(1);
        (await host.SnapshotAsync()).Should().Be(before);
    }

    [Fact]
    public async Task OnAnApprovalGatedTable_TheFileIsKeptForThePendingChange()
    {
        await using var host = await Host.StartAsync(Sqlite);

        Refused(await host.PostAsync(
            "mutation($row: gated_docs_insert_with_files!) { gated_docs(insertWithFiles: $row) }", Accounting,
            new { row = new { file = new { content = Convert.ToBase64String(Brief), filename = "g.pdf" } } }),
            ApprovalInterceptMutationHook.PendingApprovalCode);

        (await host.CountAsync("gated_docs")).Should().Be(0);
        var payload = (await host.RowsAsync("SELECT intended_payload FROM pending_changes")).Single()["intended_payload"];
        var stored = host.Files().Should().ContainSingle().Subject.Path;
        payload.Should().Contain(stored);

        // The approval replays the queued row, the file reference it holds included.
        var id = (await host.RowsAsync("SELECT id FROM pending_changes")).Single()["id"];
        Ok(await host.PostAsync($"mutation {{ approve(pendingChangeId: {id}) }}", new Caller("boss", "manager", "acme")));
        (await host.RowsAsync("SELECT file FROM gated_docs")).Single()["file"].Should().Contain(stored);
    }

    [SkippableTheory]
    [InlineData(Sqlite)]
    [InlineData(Postgres)]
    public async Task ARetryWithTheSameIdempotencyKey_AnswersTheFirstRow_AndStoresNothingMore(string engine)
    {
        await using var host = await Host.StartAsync(engine);

        // A first attempt that fails as it commits records nothing and leaves nothing.
        var failing = Row();
        failing["kind_id"] = 99;
        var before = await host.SnapshotAsync();
        Refused(await host.PostAsync(Insert, Accounting, new { row = failing }, "key-1"), BifrostExecutionError.ForeignKeyViolationCode);
        (await host.SnapshotAsync()).Should().Be(before);

        var first = Ok(await host.PostAsync(Insert, Accounting, new { row = Row() }, "key-1")).GetRawText();
        var after = await host.SnapshotAsync();
        var stores = host.Hook.Stores;

        Ok(await host.PostAsync(Insert, Accounting, new { row = Row() }, "key-1")).GetRawText().Should().Be(first);
        (await host.SnapshotAsync()).Should().Be(after);

        Refused(await host.PostAsync(Insert, Accounting, new { row = Row(content: Encoding.UTF8.GetBytes("other")) }, "key-1"),
            "OPERATION_ID_REUSED");
        (await host.SnapshotAsync()).Should().Be(after);
        host.Hook.Stores.Should().Be(stores, "a recorded id is answered before anything is stored");
    }

    [SkippableTheory]
    [InlineData(Sqlite)]
    [InlineData(Postgres)]
    public async Task ARequestThatLosesTheIdempotencyKeyWhileItStores_AnswersTheWinner_AndRemovesItsOwnFile(string engine)
    {
        await using var host = await Host.StartAsync(engine);
        string? winner = null;
        host.Hook.OnStored = async () =>
        {
            host.Hook.OnStored = null;
            winner = Ok(await host.PostAsync(Insert, Accounting, new { row = Row() }, "key-1")).GetRawText();
        };

        var loser = Ok(await host.PostAsync(Insert, Accounting, new { row = Row() }, "key-1")).GetRawText();

        loser.Should().Be(winner);
        host.Hook.Stores.Should().Be(2);
        var row = (await host.RowsAsync("SELECT file FROM invoice_attachments")).Should().ContainSingle().Subject;
        host.Files().Should().ContainSingle().Which.Path.Should().Be(FileMetadata.FromJson(row["file"]!)!.FileKey);
    }

    // ---- harness ------------------------------------------------------------------------------

    private sealed record Caller(string User, string Role, string Tenant = "acme");

    private static readonly Caller Accounting = new("ann", "accounting");
    private static readonly Caller Member = new("mel", "member");

    private static JsonElement Ok(JsonDocument reply)
    {
        PostgresGraphQlHost.AssertNoErrors(reply);
        return reply.RootElement.GetProperty("data");
    }

    private static JsonElement Refused(JsonDocument reply, string? code = null)
    {
        var error = PostgresGraphQlHost.FirstError(reply);
        if (code is not null)
            error.GetProperty("extensions").GetProperty("code").GetString().Should().Be(code, reply.RootElement.GetRawText());
        return error;
    }

    /// <summary>What one test's storage does around the real folder; found by its bucket path.</summary>
    private sealed class Hook
    {
        public const string FailureText = "disk sector 7 unreadable";
        public int Stores;
        public bool FailBeforeStore, FailAfterStore, FailDelete;
        public Func<Task>? OnStored;
    }

    /// <summary>The real local provider, with a seam for a test to look in or fail at.</summary>
    private sealed class HookedLocalProvider : IStorageProvider
    {
        public static readonly ConcurrentDictionary<string, Hook> Hooks = new();
        private readonly LocalStorageProvider _local = new();

        public string ProviderType => "hooked-local";

        public async Task<string> UploadAsync(StorageBucketConfig bucket, string key, byte[] content, string? contentType = null, CancellationToken cancellationToken = default)
        {
            var hook = Hooks[bucket.BucketName];
            hook.Stores++;
            if (hook.FailBeforeStore) throw new IOException(Hook.FailureText);
            var stored = await _local.UploadAsync(bucket, key, content, contentType, cancellationToken);
            if (hook.FailAfterStore) throw new IOException(Hook.FailureText);
            if (hook.OnStored is { } onStored) await onStored();
            return stored;
        }

        public Task<byte[]> DownloadAsync(StorageBucketConfig bucket, string key, CancellationToken cancellationToken = default)
            => _local.DownloadAsync(bucket, key, cancellationToken);

        public Task DeleteAsync(StorageBucketConfig bucket, string key, CancellationToken cancellationToken = default)
            => Hooks[bucket.BucketName].FailDelete ? throw new IOException(Hook.FailureText) : _local.DeleteAsync(bucket, key, cancellationToken);

        public Task<bool> ExistsAsync(StorageBucketConfig bucket, string key, CancellationToken cancellationToken = default)
            => _local.ExistsAsync(bucket, key, cancellationToken);

        public Task<string> GetPresignedUrlAsync(StorageBucketConfig bucket, string key, int expirationMinutes = 15, bool forUpload = false)
            => _local.GetPresignedUrlAsync(bucket, key, expirationMinutes, forUpload);
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly TestDatabase? _database;
        private readonly string? _sqlitePath;
        private readonly string _bucket;
        private readonly Func<DbConnection> _connect;
        private IHost _host = null!;
        private HttpClient _client = null!;

        public Hook Hook { get; } = new();

        private Host(TestDatabase? database, string? sqlitePath, Func<DbConnection> connect)
        {
            _database = database;
            _sqlitePath = sqlitePath;
            _connect = connect;
            _bucket = Path.Combine(Path.GetTempPath(), $"bifrost-x34-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_bucket);
            HookedLocalProvider.Hooks[_bucket] = Hook;
        }

        public static async Task<Host> StartAsync(string engine, string extraDdl = "")
        {
            StorageProviderRegistry.Register("hooked-local", () => new HookedLocalProvider());
            Host host;
            string connectionString;
            if (engine == Postgres)
            {
                Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
                var database = await TestDatabases.CreateAsync(TestEngine.Postgres, "insert_files");
                connectionString = database.ConnectionString;
                DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
                host = new Host(database, null, database.CreateConnection);
            }
            else
            {
                var path = Path.Combine(Path.GetTempPath(), $"bifrost-x34-{Guid.NewGuid():N}.db");
                connectionString = $"Data Source={path};Foreign Keys=True";
                DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
                host = new Host(null, path, () => new SqliteConnection(connectionString));
                // A reader on a second connection is not blocked by the open write.
                await host.ExecAsync("PRAGMA journal_mode = WAL;");
            }
            await host.ExecAsync(Ddl(engine) + extraDdl);
            await host.StartServerAsync(engine, connectionString);
            return host;
        }

        private static string Ddl(string engine)
        {
            var key = engine == Postgres ? "serial PRIMARY KEY" : "INTEGER PRIMARY KEY";
            var json = engine == Postgres ? "jsonb" : "TEXT";
            var time = engine == Postgres ? "timestamptz" : "TEXT";
            var flag = engine == Postgres ? "boolean NOT NULL DEFAULT false" : "INTEGER NOT NULL DEFAULT 0";
            return $"""
                CREATE TABLE invoices (id {key}, account_id text NOT NULL, number text NOT NULL, UNIQUE (account_id, id));
                CREATE TABLE kinds (id {key}, name text NOT NULL);
                CREATE TABLE invoice_attachments (
                    id {key}, account_id text NOT NULL, invoice_id int NOT NULL, name text NOT NULL, file text NOT NULL,
                    cover text NULL, kind_id int NULL REFERENCES kinds (id) DEFERRABLE INITIALLY DEFERRED,
                    created_by text NULL, UNIQUE (invoice_id, name),
                    FOREIGN KEY (account_id, invoice_id) REFERENCES invoices (account_id, id) DEFERRABLE INITIALLY DEFERRED);
                INSERT INTO invoices (id, account_id, number) VALUES (1, 'acme', 'A-1'), (2, 'globex', 'G-1');
                CREATE TABLE gated_docs (id {key}, file text NOT NULL);
                CREATE TABLE pending_changes (
                    id {key}, "table" text NOT NULL, op text NOT NULL, intended_payload text NOT NULL, requester text NULL,
                    tenant text NULL, requester_context text NULL, "state" text NOT NULL, approver text NULL,
                    decided_at text NULL, reason text NULL);
                CREATE TABLE __history (
                    id {key}, entity text NOT NULL, entity_id {json} NOT NULL, op text NOT NULL, actor text NULL,
                    account_id text NULL,
                    changed_at {time} NOT NULL, before {json} NULL, after {json} NULL, changed_columns {json} NULL);
                CREATE TABLE __outbox (
                    id {key}, aggregate text NOT NULL, op text NOT NULL, payload text NOT NULL, tenant text NULL,
                    created_at {time} NOT NULL DEFAULT CURRENT_TIMESTAMP, dispatched_at {time} NULL,
                    attempts int NOT NULL DEFAULT 0, dead {flag});
                CREATE TABLE operation_ids (
                    tenant text NOT NULL, caller text NOT NULL, operation_id text NOT NULL, field_name text NOT NULL,
                    table_name text NOT NULL, action text NOT NULL, target_key text NOT NULL, input_hash text NOT NULL,
                    result text NULL, created_at {time} NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    PRIMARY KEY (tenant, caller, operation_id, field_name));
                """;
        }

        private static string[] Metadata(string schema, string bucket) => new[]
        {
            $":root {{ storage: `bucket:{bucket};provider:hooked-local;maxsize:5000`; user-audit-key: user_id; " +
            $"history-table: {schema}.__history; outbox-table: {schema}.__outbox; operation-id-store: {schema}.operation_ids; " +
            "mutation-forms: insert, update, delete }",
            $"{schema}.operation_ids {{ visibility: hidden }}",
            $"{schema}.invoices {{ tenant-filter: account_id }}",
            $"{schema}.invoice_attachments {{ tenant-filter: account_id; policy-actions: read, create[accounting], delete[accounting]; " +
            "history: enabled; emit-events: insert; event-payload: changed; operation-id: optional }",
            $"{schema}.invoice_attachments.name {{ maxlength: 40 }}",
            $"{schema}.invoice_attachments.created_by {{ populate: created-by }}",
            $"{schema}.invoice_attachments.file {{ file: `type:document;maxSize:{MaxSize};accept:application/pdf` }}",
            $"{schema}.invoice_attachments.cover {{ file: `type:document;maxSize:{MaxSize};accept:application/pdf` }}",
            $"{schema}.gated_docs {{ approval: enabled; approver-role: manager }}",
            $"{schema}.gated_docs.file {{ file: document }}",
            $"{schema}.pending_changes {{ state-column: state; initial-state: pending; states: pending, approved, rejected, expired; " +
            "transitions: pending->approved|pending->rejected|pending->expired }",
        };

        private async Task StartServerAsync(string engine, string connectionString)
        {
            var settings = new Dictionary<string, string?> { ["Bifrost:DisableAuth"] = "true", ["Bifrost:Path"] = "/graphql" };
            var metadata = Metadata(engine == Postgres ? "public" : "main", _bucket);
            for (var i = 0; i < metadata.Length; i++)
                settings[$"Bifrost:Metadata:{i}"] = metadata[i];
            var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var logs = new CapturingLoggerProvider();
            _host = await new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddSingleton<ILoggerProvider>(logs);
                    services.AddBifrostQL(options => options
                        .BindConfiguration(config.GetSection("Bifrost"))
                        .BindConnectionString(connectionString)
                        .BindProvider(engine));
                });
                web.Configure(app =>
                {
                    app.Use((context, next) =>
                    {
                        if (context.Request.Headers.TryGetValue("X-Test-User", out var user))
                            context.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                            {
                                new Claim(ClaimTypes.NameIdentifier, user.ToString()),
                                new Claim(ClaimTypes.Role, context.Request.Headers["X-Test-Role"].ToString()),
                                new Claim(LocalAuthClaims.Tenant, context.Request.Headers["X-Test-Tenant"].ToString()),
                            }, "test"));
                        return next(context);
                    });
                    app.UseBifrostQL();
                });
            }).StartAsync();
            _client = _host.GetTestClient();
            // A model refused at load answers every request with one fixed text; only the log names
            // the problem, and a test that expects a refusal would otherwise pass on it.
            var ready = await PostAsync("{ __typename }", null);
            ready.RootElement.TryGetProperty("errors", out _).Should().BeFalse(
                string.Join(Environment.NewLine, logs.Lines.Select(l => l.Message)));
        }

        public async Task<JsonDocument> PostAsync(string query, Caller? caller, object? variables = null, string? idempotencyKey = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql");
            request.Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            if (caller is not null)
            {
                request.Headers.Add("X-Test-User", caller.User);
                request.Headers.Add("X-Test-Role", caller.Role);
                request.Headers.Add("X-Test-Tenant", caller.Tenant);
            }
            if (idempotencyKey is not null)
                request.Headers.Add("Idempotency-Key", idempotencyKey);
            using var response = await _client.SendAsync(request);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        }

        public async Task ExecAsync(string sql, int timeoutSeconds = 30)
        {
            await using var conn = _connect();
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = timeoutSeconds;
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<List<Dictionary<string, string?>>> RowsAsync(string sql)
        {
            await using var conn = _connect();
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await using var reader = await cmd.ExecuteReaderAsync();
            var rows = new List<Dictionary<string, string?>>();
            while (await reader.ReadAsync())
                rows.Add(Enumerable.Range(0, reader.FieldCount).ToDictionary(
                    reader.GetName, i => reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture)));
            return rows;
        }

        public async Task<long> CountAsync(string table)
            => long.Parse((await RowsAsync($"SELECT COUNT(*) AS n FROM {table}")).Single()["n"]!, CultureInfo.InvariantCulture);

        /// <summary>Every stored file: its key and bytes.</summary>
        public List<(string Path, byte[] Bytes)> Files()
            => Directory.EnumerateFiles(_bucket, "*", SearchOption.AllDirectories)
                .Select(p => (Path.GetRelativePath(_bucket, p).Replace('\\', '/'), File.ReadAllBytes(p)))
                .OrderBy(f => f.Item1, StringComparer.Ordinal).ToList();

        /// <summary>Every row a write could have left, in every table it writes, and every stored file.</summary>
        public async Task<string> SnapshotAsync()
        {
            var tables = new Dictionary<string, object?>();
            foreach (var table in new[] { "invoices", "invoice_attachments", "__history", "__outbox", "operation_ids" })
                tables[table] = await RowsAsync($"SELECT * FROM {table}");
            tables["files"] = Files().Select(f => f.Path + "=" + Convert.ToBase64String(f.Bytes));
            return JsonSerializer.Serialize(tables);
        }

        public async ValueTask DisposeAsync()
        {
            _client?.Dispose();
            if (_host is not null)
            {
                await _host.StopAsync();
                _host.Dispose();
            }
            HookedLocalProvider.Hooks.TryRemove(_bucket, out _);
            Directory.Delete(_bucket, recursive: true);
            if (_database is not null)
                await _database.DisposeAsync();
            if (_sqlitePath is not null)
            {
                SqliteConnection.ClearAllPools();
                foreach (var file in new[] { _sqlitePath, _sqlitePath + "-wal", _sqlitePath + "-shm" })
                    File.Delete(file);
            }
        }
    }
}
