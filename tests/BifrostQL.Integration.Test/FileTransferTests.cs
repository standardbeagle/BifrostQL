using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using BifrostQL.Aws;
using BifrostQL.Core.Model;
using BifrostQL.Core.Storage;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Transfers;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using BifrostQL.TestDb;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace BifrostQL.Integration.Test;

/// <summary>
/// Files apart from the write that names them (<c>file: upload</c>) over the production registrar: sent
/// to an upload target, written by token, read from an address that needs no session. Through the host
/// (<c>upload:hosted</c>) into a folder on disk and into MinIO, and by MinIO's own signed addresses
/// (<c>upload:presigned</c>), with SQLite in-process and the other engines where the
/// store table's SQL is what is tested. The clock is the test's, so expiry and the sweep need no wait.
/// </summary>
public sealed partial class FileTransferTests
{
    private const string Local = "local";
    private const string S3 = "s3";

    /// <summary>S3 again, with the columns' other setting.</summary>
    private const string Presigned = "s3-presigned";
    private const int Declared = 1000;

    // The bucket's prefix. Stores below take and list the keys pointers and records hold, without it.
    private const string Prefix = "files";

    /// <summary>Where uploads wait: the guide's lifecycle rule names it.</summary>
    private const string Staging = ".bifrost-staging/";

    private sealed record Caller(string User, string Role, string Tenant);

    private static readonly Caller Ann = new("ann", "clerk", "acme");
    private static readonly Caller Bob = new("bob", "clerk", "acme");
    private static readonly Caller AnnElsewhere = new("ann", "clerk", "globex");
    private static readonly Caller Reader = new("rita", "reader", "acme");

    private static readonly byte[] Pdf = Content(Declared);

    private static byte[] Content(int size)
    {
        var bytes = new byte[size];
        new Random(size).NextBytes(bytes);
        "%PDF-1.7"u8.CopyTo(bytes);
        return bytes;
    }

    private const string TargetQuery =
        "mutation($table: String!, $column: String!, $name: String, $type: String, $size: Int!, $id: String) { " +
        "_fileUploadTarget(table: $table, column: $column, filename: $name, contentType: $type, size: $size, recordId: $id) " +
        "{ uploadUrl method headers uploadToken expiresAt } }";

    private const string InsertQuery = "mutation($row: docs_insert_with_files!) { docs(insertWithFiles: $row) }";

    private const string ReplaceQuery =
        "mutation($id: String!, $token: String!) { _fileUpload(table: \"docs\", column: \"file\", recordId: $id, uploadToken: $token) { fileKey size } }";

    private static object Row(string token, string title = "Brief") => new { row = new { title, file = new { uploadToken = token } } };

    private static object For(
        string table = "docs", string column = "file", string? name = "brief.pdf", string? type = "application/pdf", int size = Declared, string? id = null)
        => new { table, column, name, type, size, id };

    // ---- upload --------------------------------------------------------------------------------

    [SkippableTheory]
    [InlineData(Local)]
    [InlineData(S3)]
    [InlineData(Presigned)]
    public async Task A25MiBFile_GoesToTheStore_AndLandsInOneRow(string store)
    {
        await using var host = await Host.StartAsync(store);
        var bytes = Content(25 * 1024 * 1024);

        var target = await host.TargetAsync(Ann, For(size: bytes.Length));
        target.Method.Should().Be("PUT");
        target.Headers.Should().Contain("Content-Type", "application/pdf");
        target.ExpiresAt.Should().Be(host.Clock.GetUtcNow().UtcDateTime.AddMinutes(15));
        (await host.PutAsync(target, bytes)).IsSuccessStatusCode.Should().BeTrue();
        Ok(await host.PostAsync(InsertQuery, Ann, Row(target.Token)));

        var row = (await host.RowsAsync("SELECT * FROM docs")).Should().ContainSingle().Subject;
        row["account_id"].Should().Be("acme");
        var pointer = FileMetadata.FromJson(row["file"]!)!;
        pointer.Size.Should().Be(bytes.Length);
        pointer.OriginalName.Should().Be("brief.pdf");
        pointer.ContentType.Should().Be("application/pdf");
        pointer.ETag.Should().NotBeNullOrEmpty();
        // The staged object is gone and what is left is the row's, byte for byte.
        var file = (await host.Bucket.FilesAsync()).Should().ContainSingle().Subject;
        file.Key.Should().Be(pointer.FileKey);
        SHA256.HashData(file.Value).Should().Equal(SHA256.HashData(bytes));

        var record = (await host.RowsAsync("SELECT * FROM uploads")).Should().ContainSingle().Subject;
        record["used_at"].Should().NotBeNull();
        record["file_key"].Should().Be(pointer.FileKey);
        record.Values.Should().NotContain(v => v != null && v.Contains(target.Token), "only a hash of the token is kept");
        target.Url.Should().NotContain(target.Token, "an address reaches logs a token must not");
        host.Logs.Lines.Should().NotContain(l => l.Contains(target.Token));
    }

    [SkippableTheory]
    [InlineData(Local)]
    [InlineData(S3)]
    [InlineData(Presigned)]
    public async Task Replacing_ARowsFile_ByToken(string store)
    {
        await using var host = await Host.StartAsync(store);
        await host.AddDocAsync(Ann, Pdf);

        var next = Content(500);
        var target = await host.SendAsync(Ann, next, id: "1");
        var result = Ok(await host.PostAsync(ReplaceQuery, Ann, new { id = "1", token = target.Token })).GetProperty("_fileUpload");

        result.GetProperty("size").GetInt64().Should().Be(500);
        var pointer = FileMetadata.FromJson((await host.RowsAsync("SELECT * FROM docs")).Single()["file"]!)!;
        pointer.FileKey.Should().Be(result.GetProperty("fileKey").GetString());
        (await host.Bucket.FilesAsync())[pointer.FileKey].Should().Equal(next);
    }

    [SkippableFact]
    public async Task ATokenReplace_OfARowTheCallerCannotReach_LeavesTheTokenUnused()
    {
        await using var host = await Host.StartAsync(Local);
        await host.ExecAsync("INSERT INTO docs (id, account_id, title, file) VALUES (7, 'globex', 'theirs', '{}')");
        var target = await host.SendAsync(Ann, Pdf);

        Error(await host.PostAsync(ReplaceQuery, Ann, new { id = "7", token = target.Token }));

        (await host.RowsAsync("SELECT * FROM docs WHERE id = 7")).Single()["file"].Should().Be("{}");
        Ok(await host.PostAsync(InsertQuery, Ann, Row(target.Token)));
    }

    [SkippableTheory]
    [InlineData(Local)]
    [InlineData(S3)]
    [InlineData(Presigned)]
    public async Task InlineContent_IsRefused_OnAColumnOfUploadsByToken(string store)
    {
        await using var host = await Host.StartAsync(store);
        await host.AddDocAsync(Ann, Pdf);
        var before = await host.SnapshotAsync();
        var content = Convert.ToBase64String(Pdf);

        var insert = Error(await host.PostAsync(InsertQuery, Ann, new { row = new { title = "x", file = new { content, contentType = "application/pdf" } } }));
        var replace = Error(await host.PostAsync(
            "mutation($f: Upload) { _fileUpload(table: \"docs\", column: \"file\", recordId: \"1\", file: $f, contentType: \"application/pdf\") { size } }",
            Ann, new { f = content }));

        foreach (var error in new[] { insert, replace })
        {
            error.Code.Should().Be("FILE_UPLOAD_TOKEN_REQUIRED");
            error.Message.Should().Be("This file is sent before the write: ask for an upload target first.");
        }
        (await host.SnapshotAsync()).Should().Be(before);
    }

    [SkippableTheory]
    [InlineData(Local, "reused")]
    [InlineData(S3, "reused")]
    [InlineData(Presigned, "reused")]
    [InlineData(Local, "expired")]
    [InlineData(S3, "expired")]
    [InlineData(Presigned, "expired")]
    [InlineData(Local, "caller")]
    [InlineData(S3, "caller")]
    [InlineData(Presigned, "caller")]
    [InlineData(Local, "tenant")]
    [InlineData(S3, "tenant")]
    [InlineData(Presigned, "tenant")]
    [InlineData(Local, "column")]
    [InlineData(S3, "column")]
    [InlineData(Presigned, "column")]
    [InlineData(Local, "table")]
    [InlineData(Local, "unknown")]
    [InlineData(Local, "malformed")]
    [InlineData(Local, "address")]
    public async Task ATokenThatDoesNotFit_IsRefusedAlike_AndTouchesNothing(string store, string why)
    {
        await using var host = await Host.StartAsync(store);
        var target = await host.SendAsync(Ann, Pdf);
        var (query, caller, token) = (InsertQuery, Ann, target.Token);
        object? variables = null;
        switch (why)
        {
            case "reused": Ok(await host.PostAsync(InsertQuery, Ann, Row(token))); break;
            case "expired": host.Clock.Advance(TimeSpan.FromMinutes(15)); break;
            case "caller": caller = Bob; break;
            case "tenant": caller = AnnElsewhere; break;
            case "column": variables = new { row = new { title = "x", cover = new { uploadToken = token } } }; break;
            case "table":
                (query, variables) = ("mutation($row: other_docs_insert_with_files!) { other_docs(insertWithFiles: $row) }",
                    new { row = new { file = new { uploadToken = token } } });
                break;
            case "unknown": token = new string('A', token.Length); break;
            case "malformed": token = "../../etc/passwd"; break;
            // Whoever reads the address in a log cannot use the upload.
            case "address": token = target.Url[(target.Url.LastIndexOf('/') + 1)..]; break;
        }
        var before = await host.SnapshotAsync();

        var error = Error(await host.PostAsync(query, caller, variables ?? Row(token, "again")));

        error.Code.Should().Be("FILE_UPLOAD_TOKEN_INVALID");
        error.Message.Should().Be("This upload can no longer be used. Send the file again.");
        (await host.SnapshotAsync()).Should().Be(before);
    }

    [SkippableTheory]
    [InlineData("sqlite", Local)]
    [InlineData("postgres", Local)]
    [InlineData("sqlserver", Local)]
    [InlineData("mysql", Local)]
    [InlineData("postgres", S3)]
    [InlineData("postgres", Presigned)]
    public async Task OneToken_InManyWritesAtOnce_MakesOneRow(string engine, string store)
    {
        await using var host = await Host.StartAsync(store, engine);
        var target = await host.SendAsync(Ann, Pdf);

        var replies = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            Task.Run(() => host.PostAsync(InsertQuery, Ann, Row(target.Token, $"title {i}")))));

        replies.Count(r => !r.RootElement.TryGetProperty("errors", out _)).Should().Be(1);
        var row = (await host.RowsAsync("SELECT * FROM docs")).Should().ContainSingle().Subject;
        (await host.Bucket.FilesAsync()).Keys.Should().Equal(
            [FileMetadata.FromJson(row["file"]!)!.FileKey], "each losing write removed the copy it made");
    }

    [SkippableTheory]
    [InlineData(Local)]
    [InlineData(S3)]
    [InlineData(Presigned)]
    public async Task ARefusedWrite_LeavesTheTokenForAnotherTry(string store)
    {
        await using var host = await Host.StartAsync(store);
        await host.AddDocAsync(Ann, Pdf, title: "Taken");
        var target = await host.SendAsync(Ann, Pdf);
        var before = await host.SnapshotAsync();

        Error(await host.PostAsync(InsertQuery, Ann, Row(target.Token, "Taken")));

        (await host.SnapshotAsync()).Should().Be(before, "the title is taken: no row, no use of the token, no copy left");
        Ok(await host.PostAsync(InsertQuery, Ann, Row(target.Token, "Free")));
    }

    [SkippableTheory]
    [InlineData(Local)]
    [InlineData(S3)]
    [InlineData(Presigned)]
    public async Task AFileThatNeverArrived_IsRefused(string store)
    {
        await using var host = await Host.StartAsync(store);
        var target = await host.TargetAsync(Ann, For());

        Error(await host.PostAsync(InsertQuery, Ann, Row(target.Token))).Code.Should().Be("FILE_UPLOAD_INCOMPLETE");

        (await host.CountAsync("docs")).Should().Be(0);
    }

    [SkippableTheory]
    [InlineData(Local, 1)]
    [InlineData(S3, 1)]
    [InlineData(Presigned, 1)]
    [InlineData(Local, -1)]
    [InlineData(S3, -1)]
    [InlineData(Presigned, -1)]
    [InlineData(Local, 5_000_000)]
    public async Task ABodyOfAnotherSize_IsRefusedByTheStore(string store, int difference)
    {
        await using var host = await Host.StartAsync(store);
        var target = await host.TargetAsync(Ann, For());

        (await host.PutAsync(target, Content(Declared + difference))).IsSuccessStatusCode.Should().BeFalse();
        if (store != Presigned)
        {
            var counted = await host.PutAsync(target, Content(Declared + difference), chunked: true);
            counted.StatusCode.Should().Be(HttpStatusCode.BadRequest, "what arrives is counted, not what is declared");
            (await counted.Content.ReadAsStringAsync()).Should().NotContain($"{Declared}", "a stranger with the address could then make a file that fits");
        }

        (await host.Bucket.FilesAsync()).Should().BeEmpty();
        Error(await host.PostAsync(InsertQuery, Ann, Row(target.Token))).Code.Should().Be("FILE_UPLOAD_INCOMPLETE");
    }

    [SkippableTheory]
    [InlineData(Local)]
    [InlineData(S3)]
    [InlineData(Presigned)]
    public async Task AnObjectLargerThanDeclared_IsRefusedAtTheWrite_WhateverPutItThere(string store)
    {
        await using var host = await Host.StartAsync(store);
        var target = await host.SendAsync(Ann, Pdf);
        await host.Bucket.PutAsync((await host.Bucket.FilesAsync()).Keys.Single(), Content(Declared + 1));
        var before = await host.SnapshotAsync();

        Error(await host.PostAsync(InsertQuery, Ann, Row(target.Token))).Code.Should().Be("FILE_UPLOAD_INCOMPLETE");

        (await host.SnapshotAsync()).Should().Be(before);
    }

    [SkippableTheory]
    [InlineData(Local)]
    [InlineData(S3)]
    [InlineData(Presigned)]
    public async Task AnotherContentType_IsRefusedByTheStore(string store)
    {
        await using var host = await Host.StartAsync(store);
        var target = await host.TargetAsync(Ann, For());

        (await host.PutAsync(target, Pdf, contentType: "text/html")).IsSuccessStatusCode.Should().BeFalse();

        (await host.Bucket.FilesAsync()).Should().BeEmpty();
    }

    [SkippableTheory]
    [InlineData(Local)]
    [InlineData(S3)]
    [InlineData(Presigned)]
    public async Task ASentFile_CannotChange_AfterItsRowIsWritten(string store)
    {
        await using var host = await Host.StartAsync(store);
        var target = await host.SendAsync(Ann, Pdf);
        Ok(await host.PostAsync(InsertQuery, Ann, Row(target.Token)));
        var key = FileMetadata.FromJson((await host.RowsAsync("SELECT * FROM docs")).Single()["file"]!)!.FileKey;

        // The store's own address still works until it expires; it does not reach the row's file.
        (await host.PutAsync(target, Content(Declared).Reverse().ToArray())).StatusCode.Should()
            .Be(store == Presigned ? HttpStatusCode.OK : HttpStatusCode.NotFound);

        (await host.Bucket.FilesAsync())[key].Should().Equal(Pdf);
    }

    [SkippableTheory]
    [InlineData(Local)]
    [InlineData(S3)]
    [InlineData(Presigned)]
    public async Task ASentFile_IsNotReplaced_BySendingToItsAddressAgain(string store)
    {
        await using var host = await Host.StartAsync(store);
        var target = await host.SendAsync(Ann, Pdf);

        var second = await host.PutAsync(target, Pdf.Reverse().ToArray());

        second.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed, "whoever finds the address in a log holds all it takes to send there");
        Ok(await host.PostAsync(InsertQuery, Ann, Row(target.Token)));
        (await host.Bucket.FilesAsync()).Should().ContainSingle().Which.Value.Should().Equal(Pdf);
    }

    [SkippableFact]
    public async Task AnAddressSentToWithoutItsCondition_ReplacesNothing()
    {
        await using var host = await Host.StartAsync(Presigned);
        var target = await host.SendAsync(Ann, Pdf);
        target.Headers.Should().ContainKey("If-None-Match");
        var bare = target with { Headers = new Dictionary<string, string> { ["Content-Type"] = target.Headers["Content-Type"] } };

        var second = await host.PutAsync(bare, Pdf.Reverse().ToArray());

        second.IsSuccessStatusCode.Should().BeFalse("the signature covers the condition, so leaving it out breaks the signature");
        Ok(await host.PostAsync(InsertQuery, Ann, Row(target.Token)));
        (await host.Bucket.FilesAsync()).Should().ContainSingle().Which.Value.Should().Equal(Pdf);
    }

    [SkippableFact]
    public async Task AReplaceThePolicyRefuses_CopiesNothing()
    {
        var store = new HeldProvider(afterMeasuring: true);
        store.Release.SetResult();
        await using var host = await Host.StartAsync(store.Name);
        await host.ExecAsync("INSERT INTO docs (id, account_id, title) VALUES (5, 'acme', 'mine')");
        var target = await host.SendAsync(Ann, Pdf, id: "5");

        Error(await host.PostAsync(ReplaceQuery, Ann with { Role = "reader" }, new { id = "5", token = target.Token })).Code.Should().Be("ACCESS_DENIED");

        store.Copies.Should().Be(0);
        Ok(await host.PostAsync(ReplaceQuery, Ann, new { id = "5", token = target.Token }));
    }

    // ---- operation ids -------------------------------------------------------------------------

    [SkippableTheory]
    [InlineData(false, false)] // the winner has removed the upload when this one measures it
    [InlineData(true, false)] // ... when this one copies it
    [InlineData(true, true)] // the winner has used the second file's token
    public async Task ARetryThatOverlapsTheWriteItRepeats_AnswersItsResult(bool measured, bool twoFiles)
    {
        var store = new HeldProvider(measured);
        await using var host = await Host.StartAsync(store.Name);
        var file = (await host.SendAsync(Ann, Pdf)).Token;
        var cover = twoFiles ? new { uploadToken = (await host.SendAsync(Ann, Pdf, column: "cover")).Token } : null;
        var variables = new { row = new { title = "Brief", file = new { uploadToken = file }, cover } };

        var retry = host.PostAsync(InsertQuery, Ann, variables, "op-1");
        await store.Reached.Task;
        var first = Ok(await host.PostAsync(InsertQuery, Ann, variables, "op-1")).GetProperty("docs").GetInt32();
        store.Release.SetResult();

        Ok(await retry).GetProperty("docs").GetInt32().Should().Be(first);
        (await host.CountAsync("docs")).Should().Be(1);
        (await host.Bucket.FilesAsync()).Should().HaveCount(twoFiles ? 2 : 1);
    }

    [SkippableFact]
    public async Task AnUploadThatIsMissing_IsStillRefused_UnderAnOperationId()
    {
        await using var host = await Host.StartAsync(Local);
        var target = await host.TargetAsync(Ann, For());

        Error(await host.PostAsync(InsertQuery, Ann, Row(target.Token), "op-1")).Code.Should().Be("FILE_UPLOAD_INCOMPLETE");

        (await host.CountAsync("operation_ids")).Should().Be(0);
        (await host.PutAsync(target, Pdf)).IsSuccessStatusCode.Should().BeTrue();
        Ok(await host.PostAsync(InsertQuery, Ann, Row(target.Token), "op-1"));
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    [InlineData("mysql")]
    public async Task AReplacement_OnATableThatRequiresOperationIds_IsRecordedAndReplayed(string engine)
    {
        const string replace =
            "mutation($id: String!, $token: String!) { _fileUpload(table: \"recorded_docs\", column: \"file\", recordId: $id, uploadToken: $token) " +
            "{ success fileKey originalName contentType size uploadedAt } }";
        await using var host = await Host.StartAsync(Local, engine);
        await host.ExecAsync("INSERT INTO recorded_docs (title) VALUES ('one'), ('two')");
        var target = await host.SendAsync(Ann, Pdf, id: "1", table: "recorded_docs");
        var variables = new { id = "1", token = target.Token };

        Error(await host.PostAsync(replace, Ann, variables)).Code.Should().Be("OPERATION_ID_REQUIRED");
        var first = Ok(await host.PostAsync(replace, Ann, variables, "op-1")).GetProperty("_fileUpload").GetRawText();
        var again = Ok(await host.PostAsync(replace, Ann, variables, "op-1")).GetProperty("_fileUpload").GetRawText();

        again.Should().Be(first);
        JsonDocument.Parse(first).RootElement.GetProperty("size").GetInt32().Should().Be(Pdf.Length);
        Error(await host.PostAsync(replace, Ann, new { id = "2", token = target.Token }, "op-1")).Code.Should().Be("OPERATION_ID_REUSED");
        var file = (await host.Bucket.FilesAsync()).Should().ContainSingle().Subject;
        var pointer = (await host.RowsAsync("SELECT * FROM recorded_docs WHERE id = 1")).Single()["file"]!;
        FileMetadata.FromJson(pointer)!.FileKey.Should().Be(file.Key);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReplacementRetryThatOverlaps_AnswersTheFirstsResult(bool measured)
    {
        var store = new HeldProvider(measured);
        await using var host = await Host.StartAsync(store.Name);
        await host.ExecAsync("INSERT INTO docs (id, account_id, title) VALUES (5, 'acme', 'mine')");
        var variables = new { id = "5", token = (await host.SendAsync(Ann, Pdf, id: "5")).Token };

        var retry = host.PostAsync(ReplaceQuery, Ann, variables, "op-1");
        await store.Reached.Task;
        var first = Ok(await host.PostAsync(ReplaceQuery, Ann, variables, "op-1")).GetRawText();
        store.Release.SetResult();

        Ok(await retry).GetRawText().Should().Be(first);
        (await host.Bucket.FilesAsync()).Should().ContainSingle();
    }

    [SkippableFact]
    public async Task AReplacementRetry_AnswersTheFirstsResult_WhenTheRowIsGoneBeforeItLooks()
    {
        await using var host = await Host.StartAsync(Local, "postgres");
        await host.ExecAsync("INSERT INTO docs (id, account_id, title) VALUES (5, 'acme', 'mine')");
        var variables = new { id = "5", token = (await host.SendAsync(Ann, Pdf, id: "5")).Token };
        var first = Ok(await host.PostAsync(ReplaceQuery, Ann, variables, "op-1")).GetRawText();
        // Played again so that the record appears, and the row goes, between the retry's look for a
        // record and its look for the row, which waits on this lock.
        await host.ExecAsync("CREATE TABLE saved_ids AS SELECT * FROM operation_ids");
        await host.ExecAsync("DELETE FROM operation_ids");
        await using var other = host.Connect();
        await other.OpenAsync();
        await using var transaction = await other.BeginTransactionAsync();
        await RunAsync("LOCK TABLE docs IN ACCESS EXCLUSIVE MODE");

        var retry = host.PostAsync(ReplaceQuery, Ann, variables, "op-1");
        await host.WaitAsync(async () => (await host.RowsAsync(
            "SELECT COUNT(*) AS n FROM pg_locks l JOIN pg_class c ON c.oid = l.relation WHERE c.relname = 'docs' AND NOT l.granted"))[0]["n"] == "1");
        await RunAsync("INSERT INTO operation_ids SELECT * FROM saved_ids");
        await RunAsync("DELETE FROM docs");
        await transaction.CommitAsync();

        Ok(await retry).GetRawText().Should().Be(first);

        async Task RunAsync(string sql)
        {
            await using var command = other.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
    }

    // ---- asking for a target -------------------------------------------------------------------

    [SkippableFact]
    public async Task ATarget_IsRefused_BeforeAnythingIsSigned()
    {
        await using var host = await Host.StartAsync(Local);
        await host.ExecAsync("INSERT INTO docs (id, account_id, title, file) VALUES (7, 'globex', 'theirs', '{}')");

        async Task<string?> RefusedAsync(Caller? caller, object variables)
            => Error(await host.PostAsync(TargetQuery, caller, variables)).Code;

        (await RefusedAsync(Ann, For(size: 40 * 1024 * 1024))).Should().Be("FILE_TOO_LARGE");
        (await RefusedAsync(Ann, For(type: "text/html"))).Should().Be("CONTENT_TYPE_NOT_ALLOWED");
        (await RefusedAsync(Reader, For())).Should().Be("ACCESS_DENIED");
        await RefusedAsync(null, For());
        await RefusedAsync(Ann, For(id: "7"));
        await RefusedAsync(Ann, For(id: "8"));
        await RefusedAsync(Ann, For(size: 0));
        await RefusedAsync(Ann, For(name: "a\r\nb"));
        await RefusedAsync(Ann, For(column: "any", type: "text/html\r\nX: y"));
        await RefusedAsync(Ann, For(column: "any", type: "text/html; charset=x"));
        await RefusedAsync(Ann, For(column: "title"));
        await RefusedAsync(Ann, For(column: "nope"));
        await RefusedAsync(Ann, For(table: "uploads"));
        (await RefusedAsync(Ann, For(table: "inline_docs"))).Should().Be("FILE_TRANSFER_UNAVAILABLE");
        await RefusedAsync(Ann, For(table: "locked_docs"));

        (await host.CountAsync("uploads")).Should().Be(0);
    }

    [SkippableFact]
    public async Task ACallerWhoMayNotWrite_LearnsNothingFromAsking()
    {
        await using var host = await Host.StartAsync(Local);
        await host.AddDocAsync(Ann, Pdf);

        foreach (var caller in new[] { Reader, new Caller("tess", "clerk", "") })
        {
            var answers = new HashSet<(string?, string)>();
            foreach (var variables in new[]
                     {
                         For(), For(id: "1"), For(id: "99"), For(id: "not-a-key"), For(column: "title"), For(column: "nope"),
                         For(type: "text/html"), For(size: 40 * 1024 * 1024),
                     })
                answers.Add(Error(await host.PostAsync(TargetQuery, caller, variables)));

            answers.Should().ContainSingle(caller.User).Which.Item1.Should().Be("ACCESS_DENIED");
        }
        (await host.CountAsync("uploads")).Should().Be(1);
    }

    [SkippableFact]
    public async Task ACaller_HoldsAtMostAHundredUnusedTargets()
    {
        await using var host = await Host.StartAsync(Local);
        for (var i = 0; i < 100; i++)
            await host.TargetAsync(Ann, For());

        Error(await host.PostAsync(TargetQuery, Ann, For())).Code.Should().Be("FILE_UPLOAD_LIMIT");
        await host.TargetAsync(Bob, For());
        host.Clock.Advance(TimeSpan.FromMinutes(15));
        Error(await host.PostAsync(TargetQuery, Ann, For())).Code.Should().Be(
            "FILE_UPLOAD_LIMIT", "an expired upload may still hold a file until the sweep removes it");
        await host.SweepUntilEmptyAsync();
        await host.TargetAsync(Ann, For());
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    [InlineData("mysql")]
    public async Task AnUploadCounts_UntilItsFileIsGone(string engine)
    {
        var store = new HeldProvider(afterMeasuring: false) { RefusesDeletes = true };
        store.Release.SetResult();
        await using var host = await Host.StartAsync(store.Name, engine);
        // A used one, whose record outlives its write, does not count.
        await host.AddDocAsync(Ann, Pdf);
        for (var i = 0; i < 100; i++)
            await host.TargetAsync(Ann, For());

        host.Clock.Advance(TimeSpan.FromHours(2));
        await host.WaitAsync(async () => (await host.RowsAsync("SELECT COUNT(*) AS n FROM uploads WHERE used_at IS NULL"))[0]["n"] == "0");
        Error(await host.PostAsync(TargetQuery, Ann, For())).Code.Should().Be(
            "FILE_UPLOAD_LIMIT", "the sweep has ended the tokens and cannot remove the files");

        store.RefusesDeletes = false;
        await host.SweepUntilEmptyAsync();
        await host.TargetAsync(Ann, For());
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    [InlineData("mysql")]
    public async Task ACallerAskingManyTimesAtOnce_OnTwoHosts_StillHoldsAtMostAHundred(string engine)
    {
        await using var host = await Host.StartAsync(Local, engine);
        await using var second = await host.SecondAsync();
        for (var i = 0; i < 99; i++)
            await host.TargetAsync(Ann, For());

        for (var round = 0; round < 5; round++)
        {
            var replies = await Task.WhenAll(Enumerable.Range(0, 16).Select(i =>
                Task.Run(() => (i % 2 == 0 ? host : second).PostAsync(TargetQuery, Ann, For()))));

            foreach (var refused in replies.Where(r => r.RootElement.TryGetProperty("errors", out _)))
                Error(refused).Code.Should().Be("FILE_UPLOAD_LIMIT");
            var made = replies.Count(r => !r.RootElement.TryGetProperty("errors", out _));
            made.Should().BeLessThanOrEqualTo(1);
            (await host.CountAsync("uploads")).Should().Be(99 + made, "a refused request leaves no record");
            if (made == 1)
                return;
        }
        // Requests that meet at the limit may all be refused; one alone is not.
        await host.TargetAsync(Ann, For());
    }

    [SkippableFact]
    public async Task TheName_NeverReachesTheStoresKey()
    {
        await using var host = await Host.StartAsync(Local);
        await host.AddDocAsync(Ann, Pdf, name: "../../../etc/passwd");

        var key = (await host.Bucket.FilesAsync()).Keys.Single();
        key.Should().MatchRegex("^docs/file/[0-9a-f]{32}/[0-9a-f]{32}$");
        var download = await host.DownloadAsync(Ann, "1", "ATTACHMENT");
        download.Disposition.Should().Be("attachment; filename*=UTF-8''passwd");
    }

    [SkippableFact]
    public async Task AWriteWithBothOrNeither_OrANameForAToken_IsRefused()
    {
        await using var host = await Host.StartAsync(Local);
        var token = (await host.SendAsync(Ann, Pdf)).Token;

        Error(await host.PostAsync(InsertQuery, Ann, new { row = new { title = "x", file = new { uploadToken = token, content = "AA==" } } }));
        Error(await host.PostAsync(InsertQuery, Ann, new { row = new { title = "x", file = new { } } }));
        Error(await host.PostAsync(InsertQuery, Ann, new { row = new { title = "x", file = new { uploadToken = token, filename = "y.pdf" } } }));

        (await host.CountAsync("docs")).Should().Be(0);
    }

    // ---- the upload route ----------------------------------------------------------------------

    [SkippableTheory]
    [InlineData(Local)]
    [InlineData(S3)]
    public async Task TheUploadRoute_AnswersEverythingElse_WithOne404(string store)
    {
        await using var host = await Host.StartAsync(store);
        var used = await host.SendAsync(Ann, Pdf);
        Ok(await host.PostAsync(InsertQuery, Ann, Row(used.Token)));
        var expired = await host.TargetAsync(Ann, For());
        host.Clock.Advance(TimeSpan.FromMinutes(15));
        var open = await host.TargetAsync(Ann, For());

        foreach (var url in new[] { used.Url, expired.Url, "/_upload/" + open.Token, "/_upload/" + new string('A', 43), "/_upload/x", "/_upload", open.Url + "/x" })
        {
            var reply = await host.PutAsync(open with { Url = url }, Pdf);
            reply.StatusCode.Should().Be(HttpStatusCode.NotFound, url);
            (await reply.Content.ReadAsStringAsync()).Should().Be("Not found.");
        }
        (await host.GetAsync(open.Url)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await host.PutAsync(open, Pdf)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await host.PutAsync(open, Pdf)).StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
    }

    // ---- the sweep -----------------------------------------------------------------------------

    [SkippableTheory]
    [InlineData("sqlite", Local)]
    [InlineData("sqlite", S3)]
    [InlineData("sqlite", Presigned)]
    [InlineData("postgres", Local)]
    [InlineData("sqlserver", Local)]
    [InlineData("mysql", Local)]
    public async Task TheSweep_RemovesWhatNoRowNames_AndKeepsWhatOneDoes(string engine, string store)
    {
        await using var host = await Host.StartAsync(store, engine);
        await host.AddDocAsync(Ann, Pdf);
        var kept = (await host.Bucket.FilesAsync()).Keys.Single();
        await host.SendAsync(Ann, Pdf);
        // What a host that died before its commit leaves: a copy, and the token unused.
        var staged = (await host.Bucket.FilesAsync()).Keys.Single(k => k.StartsWith(Staging, StringComparison.Ordinal));
        await host.Bucket.PutAsync($"{staged[Staging.Length..]}/{new string('a', 32)}", Pdf);
        // And one that died after it: the staged object of a used token, and a losing write's copy.
        var folder = kept[..kept.LastIndexOf('/')];
        await host.Bucket.PutAsync(Staging + folder, Pdf);
        await host.Bucket.PutAsync($"{folder}/{new string('b', 32)}", Pdf);
        // A file that is no upload's.
        await host.Bucket.PutAsync("docs/file/other", Pdf);

        host.Clock.Advance(TimeSpan.FromMinutes(70));
        await Task.Delay(500);
        (await host.CountAsync("uploads")).Should().Be(2, "an hour is left for requests that began in time");
        await host.SweepUntilEmptyAsync();

        (await host.Bucket.FilesAsync()).Keys.Should().BeEquivalentTo([kept, "docs/file/other"]);
        (await host.CountAsync("docs")).Should().Be(1);
    }

    [SkippableTheory]
    [InlineData(Local)]
    [InlineData(S3)]
    [InlineData(Presigned)]
    public async Task ATableCalledStaged_KeepsItsFilesUnderItsOwnName(string store)
    {
        await using var host = await Host.StartAsync(store);
        var target = await host.SendAsync(Ann, Pdf, column: "document", table: "staged");
        Ok(await host.PostAsync("mutation($row: staged_insert_with_files!) { staged(insertWithFiles: $row) }", Ann,
            new { row = new { document = new { uploadToken = target.Token } } }));
        async Task<string> NamedAsync() => FileMetadata.FromJson((await host.RowsAsync("SELECT * FROM staged")).Single()["document"]!)!.FileKey;

        await host.SweepUntilEmptyAsync();
        var inserted = await NamedAsync();
        (await host.Bucket.FilesAsync()).Keys.Should().Equal(inserted);
        inserted.Should().StartWith("staged/document/");

        var next = Content(500);
        target = await host.SendAsync(Ann, next, column: "document", id: "1", table: "staged");
        Ok(await host.PostAsync(
            "mutation($token: String!) { _fileUpload(table: \"staged\", column: \"document\", recordId: \"1\", uploadToken: $token) { size } }",
            Ann, new { token = target.Token }));
        await host.SweepUntilEmptyAsync();
        var replaced = await NamedAsync();
        (await host.Bucket.FilesAsync())[replaced].Should().Equal(next);
        // The file a replacement leaves behind is not the sweep's to remove.
        (await host.Bucket.FilesAsync()).Keys.Should().BeEquivalentTo([inserted, replaced]);
    }

    [SkippableFact]
    public async Task AStoreWhoseColumnsAreSpelledInAnotherCase_Works()
    {
        string[] columns = ["token_hash", "tenant", "caller", "table_name", "column_name", "file_key", "size", "content_type",
            "original_name", "created_at", "expires_at", "used_at"];
        await using var host = await Host.StartAsync(Local, "postgres", string.Join("\n", columns.Select(c =>
            $"ALTER TABLE uploads RENAME COLUMN {c} TO \"{c.ToUpperInvariant()}\";")));

        await host.AddDocAsync(Ann, Pdf);
        await host.SendAsync(Ann, Pdf);
        await host.SweepUntilEmptyAsync();

        (await host.Bucket.FilesAsync()).Should().ContainSingle();
    }

    [SkippableFact]
    public async Task ATriggerOnTheStore_NeitherLetsATokenBeUsedTwice_NorRefusesItsFirstUse()
    {
        // SQL Server adds a trigger's rows to the count a statement reports, and fires the trigger for
        // an update that matched nothing: that count says 2 for the claim that won and 1 for one that lost.
        await using var host = await Host.StartAsync(Local, "sqlserver", "CREATE TABLE upload_log (id int IDENTITY PRIMARY KEY, n int);");
        await host.ExecAsync("CREATE TRIGGER trg_upload_log ON uploads AFTER UPDATE AS INSERT INTO upload_log (n) VALUES (1)");
        var target = await host.SendAsync(Ann, Pdf);
        await host.SendAsync(Ann, Pdf);

        var replies = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            Task.Run(() => host.PostAsync(InsertQuery, Ann, Row(target.Token, $"title {i}")))));

        replies.Count(r => !r.RootElement.TryGetProperty("errors", out _)).Should().Be(1);
        (await host.CountAsync("docs")).Should().Be(1);
        await host.SweepUntilEmptyAsync();
        (await host.Bucket.FilesAsync()).Should().ContainSingle();
    }

    [SkippableFact]
    public async Task TwoHostsSweepingWhileAWriteRuns_KeepTheFileOfEveryRow()
    {
        await using var host = await Host.StartAsync(Local, "postgres");
        await using var second = await host.SecondAsync();
        var targets = new List<Target>();
        for (var i = 0; i < 12; i++)
            targets.Add(await host.SendAsync(Ann, Pdf));
        // Stretch the moment between a write's check of its token and its use past the token's life:
        // the writes wait on this lock in their transactions while the sweeps come round.
        await using var locker = host.Connect();
        await locker.OpenAsync();
        await using var transaction = await locker.BeginTransactionAsync();
        await using (var lockDocs = locker.CreateCommand())
        {
            lockDocs.Transaction = transaction;
            lockDocs.CommandText = "LOCK TABLE docs IN EXCLUSIVE MODE";
            await lockDocs.ExecuteNonQueryAsync();
        }
        var writes = targets.Take(6).Select((t, i) => host.PostAsync(InsertQuery, Ann, Row(t.Token, $"t{i}"))).ToList();
        await host.WaitAsync(async () => (await host.RowsAsync(
            "SELECT COUNT(*) AS n FROM pg_locks l JOIN pg_class c ON c.oid = l.relation WHERE c.relname = 'docs' AND NOT l.granted"))[0]["n"] == "6");

        host.Clock.Advance(TimeSpan.FromHours(2));
        second.Clock.Advance(TimeSpan.FromHours(2));
        await Task.Delay(1000);
        await transaction.CommitAsync();
        foreach (var write in writes)
            Ok(await write);
        await host.SweepUntilEmptyAsync(second);

        var named = (await host.RowsAsync("SELECT * FROM docs")).Select(r => FileMetadata.FromJson(r["file"]!)!.FileKey).ToList();
        named.Should().HaveCount(6);
        (await host.Bucket.FilesAsync()).Keys.Should().BeEquivalentTo(named);
    }

    // ---- download ------------------------------------------------------------------------------

    [SkippableTheory]
    [InlineData(Local)]
    [InlineData(S3)]
    [InlineData(Presigned)]
    public async Task ADownload_IsSavedUnderItsOriginalName_OrShownWhenItsTypeIsSafe(string store)
    {
        await using var host = await Host.StartAsync(store);
        await host.AddDocAsync(Ann, Pdf, name: "Müller \"Q3\".pdf");

        var saved = await host.DownloadAsync(Ann, "1", "ATTACHMENT");
        saved.Bytes.Should().Equal(Pdf);
        saved.Disposition.Should().Be("attachment; filename*=UTF-8''M%C3%BCller%20%22Q3%22.pdf");
        saved.ContentType.Should().Be("application/pdf");

        var shown = await host.DownloadAsync(Ann, "1", "INLINE");
        shown.Bytes.Should().Equal(Pdf);
        shown.Disposition.Should().StartWith("inline;");
        shown.ContentType.Should().Be("application/pdf");
        if (store != Presigned)
            shown.NoSniff.Should().BeTrue("a presigned address cannot add the header");
    }

    [SkippableTheory]
    [InlineData(Local, "text/html")]
    [InlineData(S3, "text/html")]
    [InlineData(Presigned, "text/html")]
    [InlineData(Local, "image/svg+xml")]
    [InlineData(S3, "image/svg+xml")]
    [InlineData(Presigned, "image/svg+xml")]
    public async Task ATypeThatCanRunScript_IsNeverShownInPlace(string store, string type)
    {
        await using var host = await Host.StartAsync(store);
        var html = "<script>alert(1)</script>"u8.ToArray();
        var target = await host.SendAsync(Ann, html, column: "any", type: type);
        await host.AddDocAsync(Ann, Pdf, any: target.Token);

        var reply = await host.DownloadAsync(Ann, "1", "INLINE", "any");

        reply.Disposition.Should().StartWith("attachment");
        reply.ContentType.Should().Be("application/octet-stream");
        reply.Bytes.Should().Equal(html);
    }

    [SkippableTheory]
    [InlineData("text/html", "application/octet-stream")]
    [InlineData("image/svg+xml", "application/octet-stream")]
    [InlineData("application/pdf", "application/pdf")]
    public async Task AStoresPlainAddress_ServesOnlyTypesThatRunNothing_AsThemselves(string type, string served)
    {
        await using var host = await Host.StartAsync(Presigned);
        var target = await host.SendAsync(Ann, Pdf, column: "any", type: type);
        await host.AddDocAsync(Ann, Pdf, any: target.Token);

        using var reply = await host.GetAsync(await host.AddressAsync(Ann, "1", null, "any"));

        reply.Content.Headers.ContentType!.ToString().Should().Be(served);
        FileMetadata.FromJson((await host.RowsAsync("SELECT * FROM docs")).Single()["any"]!)!.ContentType.Should().Be(type);
    }

    [SkippableTheory]
    [InlineData(Local)]
    [InlineData(S3)]
    public async Task AFileThatIsNotTheTypeItClaims_IsNotShownInPlace(string store)
    {
        await using var host = await Host.StartAsync(store);
        await host.AddDocAsync(Ann, "<script>alert(1)</script>"u8.ToArray());

        var reply = await host.DownloadAsync(Ann, "1", "INLINE");

        reply.Disposition.Should().StartWith("attachment");
        reply.ContentType.Should().Be("application/octet-stream");
    }

    [SkippableTheory]
    [InlineData(Local, "null")]
    [InlineData(Local, "ATTACHMENT")]
    [InlineData(S3, "null")]
    [InlineData(Presigned, "null")]
    [InlineData(S3, "ATTACHMENT")]
    [InlineData(Presigned, "ATTACHMENT")]
    public async Task ADownloadsExpiry_IsReadFromTheHostsClock(string store, string disposition)
    {
        await using var host = await Host.StartAsync(store);
        await host.AddDocAsync(Ann, Pdf);
        host.Clock.Advance(TimeSpan.FromHours(3));

        var file = Ok(await host.PostAsync(
            $"{{ _fileDownload(table: \"docs\", column: \"file\", recordId: \"1\", expirationMinutes: 7, disposition: {disposition}) {{ expiresAt accessUrl }} }}", Ann))
            .GetProperty("_fileDownload");

        var expiresAt = file.GetProperty("expiresAt").GetDateTime().ToUniversalTime();
        expiresAt.Should().Be(host.Clock.GetUtcNow().UtcDateTime.AddMinutes(7));
        if (store == Presigned)
            SignedExpiryOf(file.GetProperty("accessUrl").GetString()!).Should().BeCloseTo(expiresAt, TimeSpan.FromSeconds(2));
    }

    [SkippableFact]
    public async Task AnUploadAddress_ExpiresWhenItsTargetSays_WhateverTheHostsClock()
    {
        await using var host = await Host.StartAsync(Presigned);
        host.Clock.Advance(TimeSpan.FromHours(3));

        var target = await host.TargetAsync(Ann, For());

        SignedExpiryOf(target.Url).Should().BeCloseTo(target.ExpiresAt, TimeSpan.FromSeconds(2));
    }

    private static DateTime SignedExpiryOf(string url)
    {
        var query = new Uri(url).Query[1..].Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        return DateTime.ParseExact(query["X-Amz-Date"], "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal).AddSeconds(int.Parse(query["X-Amz-Expires"], CultureInfo.InvariantCulture));
    }

    [SkippableTheory]
    [InlineData(Local)]
    [InlineData(S3)]
    [InlineData(Presigned)]
    public async Task ACallerWhoCannotReadTheRow_GetsNull(string store)
    {
        await using var host = await Host.StartAsync(store);
        await host.AddDocAsync(Ann, Pdf);

        var reply = Ok(await host.PostAsync(DownloadQuery("1", "ATTACHMENT", "file"), AnnElsewhere));

        reply.GetProperty("_fileDownload").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [SkippableTheory]
    [InlineData(Local)]
    [InlineData(S3)]
    public async Task AHostsAddress_ServesWithoutASession_UntilItExpiresOrIsChanged(string store)
    {
        await using var host = await Host.StartAsync(store);
        await host.AddDocAsync(Ann, Pdf);
        var url = await host.AddressAsync(Ann, "1", "INLINE");

        var first = await host.GetAsync(url);
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        first.Headers.CacheControl!.NoStore.Should().BeTrue();
        using (var range = new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Range = new RangeHeaderValue(10, 19) } })
        {
            var part = await host.Client.SendAsync(range);
            part.StatusCode.Should().Be(HttpStatusCode.PartialContent);
            (await part.Content.ReadAsByteArrayAsync()).Should().Equal(Pdf[10..20]);
        }

        var seal = url.IndexOf("s=", StringComparison.Ordinal) + 2;
        for (var at = seal; at < url.Length; at += 29)
        {
            var changed = url[..at] + (url[at] == 'A' ? 'B' : 'A') + url[(at + 1)..];
            (await host.GetAsync(changed)).StatusCode.Should().Be(HttpStatusCode.NotFound, $"character {at} was changed");
        }
        (await host.GetAsync("/_blob?s=x")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        host.Clock.Advance(TimeSpan.FromMinutes(15));
        var late = await host.GetAsync(url);
        late.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await late.Content.ReadAsStringAsync()).Should().Be("Not found.");
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static string DownloadQuery(string id, string? disposition, string column)
        => $"{{ _fileDownload(table: \"docs\", column: \"{column}\", recordId: \"{id}\", disposition: {disposition ?? "null"}) {{ accessUrl }} }}";

    private static JsonElement Ok(JsonDocument reply)
    {
        reply.RootElement.TryGetProperty("errors", out var errors).Should().BeFalse(errors.ToString());
        return reply.RootElement.GetProperty("data");
    }

    private static (string? Code, string Message) Error(JsonDocument reply)
    {
        reply.RootElement.TryGetProperty("errors", out var errors).Should().BeTrue(reply.RootElement.ToString());
        var error = errors[0];
        return (error.TryGetProperty("extensions", out var extensions) && extensions.TryGetProperty("code", out var code) ? code.GetString() : null,
            error.GetProperty("message").GetString()!);
    }

    private sealed record Target(string Url, string Method, IReadOnlyDictionary<string, string> Headers, string Token, DateTime ExpiresAt);

    private sealed record Download(byte[] Bytes, string Disposition, string ContentType, bool NoSniff);

    private interface IBucket : IAsyncDisposable
    {
        string Metadata { get; }
        Task<SortedDictionary<string, byte[]>> FilesAsync();
        Task PutAsync(string key, byte[] bytes);
    }

    private sealed class LocalBucket(string provider) : IBucket
    {
        private readonly string _root = Directory.CreateTempSubdirectory("bifrost-transfer-").FullName;
        private string Under => Path.Combine(_root, Prefix);

        public string Metadata => $"bucket:{_root};prefix:{Prefix};provider:{provider}";

        public Task<SortedDictionary<string, byte[]>> FilesAsync()
            => Task.FromResult(new SortedDictionary<string, byte[]>((Directory.Exists(Under) ? Directory.EnumerateFiles(Under, "*", SearchOption.AllDirectories) : [])
                .ToDictionary(p => Path.GetRelativePath(Under, p).Replace('\\', '/'), File.ReadAllBytes), StringComparer.Ordinal));

        public Task PutAsync(string key, byte[] bytes)
        {
            var path = Path.Combine(Under, key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return File.WriteAllBytesAsync(path, bytes);
        }

        public ValueTask DisposeAsync()
        {
            Directory.Delete(_root, recursive: true);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// The local provider with one measurement held up: what another request does between a write's
    /// measuring of its upload and its copy happens there, every time.
    /// </summary>
    private sealed class HeldProvider : IHostedTransferProvider
    {
        private readonly LocalStorageProvider _inner = new();
        private readonly bool _afterMeasuring;
        private int _held;
        private int _copies;

        public int Copies => _copies;

        /// <summary>A store that keeps every file it is asked to remove.</summary>
        public volatile bool RefusesDeletes;

        public string Name { get; } = $"held-{Guid.NewGuid():N}";
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HeldProvider(bool afterMeasuring)
        {
            _afterMeasuring = afterMeasuring;
            StorageProviderRegistry.Register(Name, () => this);
        }

        public string ProviderType => Name;

        private async Task<StoredObject?> HoldAsync(Func<Task<StoredObject?>> measure)
        {
            if (Interlocked.Exchange(ref _held, 1) != 0)
                return await measure();
            var measured = _afterMeasuring ? await measure() : null;
            Reached.SetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(30));
            return _afterMeasuring ? measured : await measure();
        }

        public Task<StoredObject?> StatAsync(StorageBucketConfig b, string key, CancellationToken ct = default) => HoldAsync(() => _inner.StatAsync(b, key, ct));
        public Task<StoredObject> CopyAsync(StorageBucketConfig b, string from, StoredObject source, string to, string type, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _copies);
            return _inner.CopyAsync(b, from, source, to, type, ct);
        }

        public Task<ReceiveOutcome> ReceiveAsync(StorageBucketConfig b, string key, Stream content, long size, CancellationToken ct = default) => _inner.ReceiveAsync(b, key, content, size, ct);
        public Task DiscardPartialAsync(StorageBucketConfig b, string key, CancellationToken ct = default) => _inner.DiscardPartialAsync(b, key, ct);
        public Task<string> UploadAsync(StorageBucketConfig b, string key, byte[] content, string? type = null, CancellationToken ct = default) => _inner.UploadAsync(b, key, content, type, ct);
        public Task<byte[]> DownloadAsync(StorageBucketConfig b, string key, CancellationToken ct = default) => _inner.DownloadAsync(b, key, ct);
        public Task<Stream> OpenReadAsync(StorageBucketConfig b, string key, CancellationToken ct = default) => _inner.OpenReadAsync(b, key, ct);
        public Task DeleteAsync(StorageBucketConfig b, string key, CancellationToken ct = default)
            => RefusesDeletes ? throw new IOException("Read-only file system") : _inner.DeleteAsync(b, key, ct);
        public Task<bool> ExistsAsync(StorageBucketConfig b, string key, CancellationToken ct = default) => _inner.ExistsAsync(b, key, ct);
        public Task<string> GetPresignedUrlAsync(StorageBucketConfig b, string key, int minutes = 15, bool forUpload = false) => _inner.GetPresignedUrlAsync(b, key, minutes, forUpload);
        public Task<IReadOnlyList<FileFolderEntry>> ListFolderAsync(StorageBucketConfig b, string key, bool recursive = false, CancellationToken ct = default) => _inner.ListFolderAsync(b, key, recursive, ct);
    }

    private sealed class MinioBucket : IBucket
    {
        private readonly AmazonS3Client _client;
        private readonly string _servedAt;
        private readonly string _name = $"transfer-{Guid.NewGuid():N}";

        private MinioBucket(string endpoint, string? servedAt)
        {
            _servedAt = servedAt ?? endpoint;
            _client = new AmazonS3Client(new AmazonS3Config { ServiceURL = endpoint, ForcePathStyle = true });
        }

        /// <summary>Where the tests' MinIO is; skips the test when there is none.</summary>
        public static string Endpoint()
        {
            var endpoint = Environment.GetEnvironmentVariable(LocalTestServices.MinioVariable);
            Skip.If(string.IsNullOrEmpty(endpoint), $"{LocalTestServices.MinioVariable} environment variable not set");
            return endpoint!;
        }

        /// <summary><paramref name="servedAt"/> is where the server finds the store when not at its own address.</summary>
        public static async Task<MinioBucket> CreateAsync(string? servedAt)
        {
            var endpoint = Endpoint();
            // The provider reads its credentials from the SDK's default chain, as a deployment's does.
            Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", "bifrost_ci");
            Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", "bifrost_ci_test");
            Environment.SetEnvironmentVariable("AWS_REGION", "us-east-1");
            AwsStorageRegistration.Register();
            var bucket = new MinioBucket(endpoint, servedAt);
            await bucket._client.PutBucketAsync(bucket._name);
            return bucket;
        }

        public string Metadata => $"bucket:{_name};prefix:{Prefix};provider:s3;endpoint:{_servedAt};pathstyle:true";

        public string Name => _name;

        public async Task<SortedDictionary<string, byte[]>> FilesAsync()
        {
            var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
            var listing = await _client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = _name });
            foreach (var entry in listing.S3Objects ?? [])
            {
                using var reply = await _client.GetObjectAsync(_name, entry.Key);
                using var bytes = new MemoryStream();
                await reply.ResponseStream.CopyToAsync(bytes);
                files[entry.Key[(Prefix.Length + 1)..]] = bytes.ToArray();
            }
            return files;
        }

        public Task PutAsync(string key, byte[] bytes)
            => _client.PutObjectAsync(new PutObjectRequest { BucketName = _name, Key = $"{Prefix}/{key}", InputStream = new MemoryStream(bytes) });

        public async Task ClearAsync()
        {
            while ((await _client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = _name })).S3Objects is { Count: > 0 } left)
                foreach (var entry in left)
                    await _client.DeleteObjectAsync(_name, entry.Key);
        }

        public async ValueTask DisposeAsync()
        {
            await ClearAsync();
            await _client.DeleteBucketAsync(_name);
            _client.Dispose();
        }
    }

    private sealed class Logs : ILoggerProvider, ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();
        public IReadOnlyCollection<string> Lines => _lines;
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> format)
            => _lines.Enqueue($"{level}: {format(state, exception)} {exception}");
        public void Dispose() { }
    }

    private sealed class Host : IAsyncDisposable
    {
        private static readonly HttpClient Direct = new();

        private readonly string _engine;
        private readonly string _connectionString;
        private readonly TestDatabase? _database;
        private readonly string? _sqlitePath;
        private readonly bool _ownsStores;
        private readonly string _upload;
        private readonly Options _options;
        private IHost _host = null!;

        public IBucket Bucket { get; }
        public FakeTimeProvider Clock { get; } = new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        public Logs Logs { get; } = new();
        public HttpClient Client { get; private set; } = null!;

        /// <summary>
        /// <paramref name="Sockets"/> runs the server on a real connection instead of in memory,
        /// <paramref name="StoreAt"/> is where it finds MinIO, and <paramref name="Limits"/> replaces the routes'.
        /// </summary>
        public sealed record Options(bool Sockets = false, string? StoreAt = null, TransferLimits? Limits = null);

        private Host(
            string engine, string connectionString, TestDatabase? database, string? sqlitePath, IBucket bucket, string upload, Options options,
            bool ownsStores = true)
        {
            _upload = upload;
            _options = options;
            _engine = engine;
            _connectionString = connectionString;
            _database = database;
            _sqlitePath = sqlitePath;
            _ownsStores = ownsStores;
            Bucket = bucket;
        }

        /// <summary><paramref name="alter"/> changes the tables before the server reads them.</summary>
        public static async Task<Host> StartAsync(string store, string engine = "sqlite", string? alter = null, Options? options = null)
        {
            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
            DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
            DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
            TestDatabase? database = null;
            string? path = null;
            if (engine != "sqlite")
            {
                var kind = engine switch { "postgres" => TestEngine.Postgres, "sqlserver" => TestEngine.SqlServer, _ => TestEngine.MySql };
                Skip.IfNot(TestDatabases.IsConfigured(kind), TestDatabases.NotConfiguredReason(kind));
                database = await TestDatabases.CreateAsync(kind, "file_transfer");
            }
            else
                path = Path.Combine(Path.GetTempPath(), $"bifrost-transfer-{Guid.NewGuid():N}.db");
            IBucket bucket = store is S3 or Presigned ? await MinioBucket.CreateAsync(options?.StoreAt) : new LocalBucket(store);
            var host = new Host(engine, database?.ConnectionString ?? $"Data Source={path}", database, path, bucket,
                store == Presigned ? "presigned" : "hosted", options ?? new Options());
            if (engine == "sqlite")
                await host.ExecAsync("PRAGMA journal_mode = WAL;");
            await host.ExecAsync(Ddl(engine));
            if (alter is not null)
                await host.ExecAsync(alter);
            await host.StartServerAsync();
            return host;
        }

        /// <summary>Another server over the same database and store.</summary>
        public async Task<Host> SecondAsync()
        {
            var second = new Host(_engine, _connectionString, _database, null, Bucket, _upload, _options, ownsStores: false);
            await second.StartServerAsync();
            return second;
        }

        private static string Ddl(string engine)
        {
            var (key, time, text) = engine switch
            {
                "postgres" => ("serial PRIMARY KEY", "timestamptz", "text"),
                "sqlserver" => ("int IDENTITY PRIMARY KEY", "datetime2", "nvarchar(max)"),
                "mysql" => ("int AUTO_INCREMENT PRIMARY KEY", "datetime(6)", "text"),
                _ => ("INTEGER PRIMARY KEY", "TEXT", "TEXT"),
            };
            // Both are reserved words on some engine.
            var (file, any) = engine switch
            {
                "mysql" => ("`file`", "`any`"),
                "sqlserver" => ("[file]", "[any]"),
                _ => ("\"file\"", "\"any\""),
            };
            return $"""
                CREATE TABLE docs (
                    id {key}, account_id varchar(40) NOT NULL, title varchar(40) NOT NULL UNIQUE, {file} {text} NULL,
                    cover {text} NULL, {any} {text} NULL);
                CREATE TABLE other_docs (id {key}, {file} {text} NULL);
                CREATE TABLE inline_docs (id {key}, {file} {text} NULL);
                CREATE TABLE locked_docs (id {key}, {file} {text} NULL);
                CREATE TABLE recorded_docs (id {key}, title varchar(40) NULL, {file} {text} NULL);
                CREATE TABLE staged (id {key}, document {text} NULL);
                CREATE TABLE operation_ids (
                    tenant varchar(100) NOT NULL, caller varchar(100) NOT NULL, operation_id varchar(200) NOT NULL,
                    field_name varchar(128) NOT NULL, table_name varchar(200) NOT NULL, action varchar(40) NOT NULL,
                    target_key varchar(400) NOT NULL, input_hash varchar(64) NOT NULL, result {text} NULL, created_at {time} NOT NULL,
                    PRIMARY KEY (tenant, caller, operation_id, field_name));
                CREATE TABLE uploads (
                    token_hash char(64) PRIMARY KEY, tenant varchar(100) NOT NULL, caller varchar(100) NOT NULL,
                    table_name varchar(200) NOT NULL, column_name varchar(200) NOT NULL, file_key varchar(400) NOT NULL,
                    size bigint NOT NULL, content_type varchar(127) NOT NULL, original_name varchar(255) NULL,
                    created_at {time} NOT NULL, expires_at {time} NOT NULL, used_at {time} NULL);
                """;
        }

        private string Schema => _engine switch
        {
            "postgres" => "public",
            "sqlserver" => "dbo",
            "mysql" => _database!.Name,
            _ => "main",
        };

        private async Task StartServerAsync()
        {
            var schema = Schema;
            var byToken = $"type:document;maxSize:31457280;upload:{_upload}";
            string[] metadata =
            [
                $":root {{ storage: `{Bucket.Metadata};maxsize:31457280`; file-upload-store: {schema}.uploads; operation-id-store: {schema}.operation_ids }}",
                $"{schema}.uploads {{ visibility: hidden }}",
                $"{schema}.operation_ids {{ visibility: hidden }}",
                $"{schema}.docs {{ tenant-filter: account_id; policy-actions: read, create[clerk], update[clerk]; operation-id: optional }}",
                $"{schema}.recorded_docs {{ operation-id: required }}",
                $"{schema}.recorded_docs.file {{ file: `{byToken}` }}",
                $"{schema}.staged.document {{ file: `{byToken}` }}",
                $"{schema}.docs.file {{ file: `{byToken};accept:application/pdf` }}",
                $"{schema}.docs.cover {{ file: `{byToken};accept:application/pdf` }}",
                $"{schema}.docs.any {{ file: `{byToken}` }}",
                $"{schema}.other_docs.file {{ file: `{byToken}` }}",
                $"{schema}.inline_docs.file {{ file: document }}",
                $"{schema}.locked_docs {{ policy-actions: read }}",
                $"{schema}.locked_docs.file {{ file: `{byToken}` }}",
            ];
            var settings = new Dictionary<string, string?> { ["Bifrost:DisableAuth"] = "true", ["Bifrost:Path"] = "/graphql" };
            for (var i = 0; i < metadata.Length; i++)
                settings[$"Bifrost:Metadata:{i}"] = metadata[i];
            var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            _host = await new HostBuilder().ConfigureWebHost(web =>
            {
                if (_options.Sockets)
                    web.UseKestrel().UseUrls("http://127.0.0.1:0");
                else
                    web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
                    if (_options.Limits is { } limits)
                        services.AddSingleton(limits);
                    services.AddSingleton<TimeProvider>(Clock);
                    services.AddLogging(l => l.SetMinimumLevel(LogLevel.Debug).AddProvider(Logs));
                    services.AddBifrostQL(options => options
                        .BindConfiguration(config.GetSection("Bifrost"))
                        .BindConnectionString(_connectionString)
                        .BindProvider(_engine));
                });
                web.Configure(app =>
                {
                    app.Use((context, next) =>
                    {
                        if (context.Request.Headers.TryGetValue("X-Test-User", out var user))
                        {
                            var claims = new List<Claim>
                            {
                                new(ClaimTypes.NameIdentifier, user.ToString()),
                                new(ClaimTypes.Role, context.Request.Headers["X-Test-Role"].ToString()),
                            };
                            if (context.Request.Headers.TryGetValue("X-Test-Tenant", out var tenant))
                                claims.Add(new Claim(LocalAuthClaims.Tenant, tenant.ToString()));
                            context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
                        }
                        return next(context);
                    });
                    app.UseBifrostQL();
                });
            }).StartAsync();
            Client = _options.Sockets
                ? new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) })
                {
                    BaseAddress = new Uri(_host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()),
                    Timeout = Timeout.InfiniteTimeSpan,
                }
                : _host.GetTestClient();
            (await PostAsync("{ __typename }", null)).RootElement.TryGetProperty("errors", out _).Should().BeFalse(
                string.Join(Environment.NewLine, Logs.Lines));
        }

        public async Task<JsonDocument> PostAsync(string query, Caller? caller, object? variables = null, string? operationId = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8, "application/json"),
            };
            if (caller is not null)
            {
                request.Headers.Add("X-Test-User", caller.User);
                request.Headers.Add("X-Test-Role", caller.Role);
                if (caller.Tenant.Length > 0)
                    request.Headers.Add("X-Test-Tenant", caller.Tenant);
            }
            if (operationId is not null)
                request.Headers.Add("Idempotency-Key", operationId);
            using var response = await Client.SendAsync(request);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        }

        public async Task<Target> TargetAsync(Caller caller, object variables)
        {
            var target = Ok(await PostAsync(TargetQuery, caller, variables)).GetProperty("_fileUploadTarget");
            return new Target(
                target.GetProperty("uploadUrl").GetString()!, target.GetProperty("method").GetString()!,
                target.GetProperty("headers").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!),
                target.GetProperty("uploadToken").GetString()!, target.GetProperty("expiresAt").GetDateTime().ToUniversalTime());
        }

        public async Task<HttpResponseMessage> PutAsync(Target target, byte[] bytes, bool chunked = false, string? contentType = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, target.Url)
            {
                Content = chunked ? new StreamContent(new Unsized(bytes)) : new ByteArrayContent(bytes),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType ?? target.Headers["Content-Type"]);
            foreach (var (header, value) in target.Headers.Where(h => h.Key != "Content-Type"))
                request.Headers.TryAddWithoutValidation(header, value).Should().BeTrue();
            return await (target.Url.StartsWith("http", StringComparison.Ordinal) ? Direct : Client).SendAsync(request);
        }

        /// <summary>Asks for a target and sends it the bytes.</summary>
        public async Task<Target> SendAsync(
            Caller caller, byte[] bytes, string? name = "brief.pdf", string column = "file", string type = "application/pdf", string? id = null,
            string table = "docs")
        {
            var target = await TargetAsync(caller, For(table: table, column: column, name: name, type: type, size: bytes.Length, id: id));
            var reply = await PutAsync(target, bytes);
            reply.IsSuccessStatusCode.Should().BeTrue($"{reply.StatusCode}: {await reply.Content.ReadAsStringAsync()}");
            return target;
        }

        public async Task AddDocAsync(Caller caller, byte[] bytes, string? name = "brief.pdf", string title = "First", string? any = null)
        {
            var token = (await SendAsync(caller, bytes, name)).Token;
            var row = new Dictionary<string, object> { ["title"] = title, ["file"] = new { uploadToken = token } };
            if (any is not null)
                row["any"] = new { uploadToken = any };
            Ok(await PostAsync(InsertQuery, caller, new { row }));
        }

        public Task<HttpResponseMessage> GetAsync(string url)
            => (url.StartsWith("http", StringComparison.Ordinal) ? Direct : Client).GetAsync(url);

        public async Task<string> AddressAsync(Caller caller, string id, string? disposition, string column = "file")
            => Ok(await PostAsync(DownloadQuery(id, disposition, column), caller)).GetProperty("_fileDownload").GetProperty("accessUrl").GetString()!;

        /// <summary>Opens the row's download address as a browser with no session does.</summary>
        public async Task<Download> DownloadAsync(Caller caller, string id, string disposition, string column = "file")
        {
            using var reply = await GetAsync(await AddressAsync(caller, id, disposition, column));
            reply.StatusCode.Should().Be(HttpStatusCode.OK, await reply.Content.ReadAsStringAsync());
            return new Download(await reply.Content.ReadAsByteArrayAsync(),
                reply.Content.Headers.NonValidated["Content-Disposition"].ToString(),
                reply.Content.Headers.ContentType!.ToString(),
                reply.Headers.TryGetValues("X-Content-Type-Options", out var sniff) && sniff.Single() == "nosniff");
        }

        /// <summary>Lets the sweeps of this server (and <paramref name="other"/>) come round until no record is left.</summary>
        public Task SweepUntilEmptyAsync(Host? other = null) => WaitAsync(async () =>
        {
            Clock.Advance(TimeSpan.FromMinutes(10));
            other?.Clock.Advance(TimeSpan.FromMinutes(10));
            return await CountAsync("uploads") == 0;
        });

        public async Task WaitAsync(Func<Task<bool>> met)
        {
            for (var i = 0; i < 200; i++)
            {
                if (await met())
                    return;
                await Task.Delay(100);
            }
            throw new TimeoutException("Not met: " + string.Join(Environment.NewLine, Logs.Lines.Where(l => !l.StartsWith("Debug", StringComparison.Ordinal)).TakeLast(20)));
        }

        public DbConnection Connect() => _database?.CreateConnection() ?? new SqliteConnection(_connectionString);

        public async Task ExecAsync(string sql)
        {
            await using var conn = Connect();
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<List<Dictionary<string, string?>>> RowsAsync(string sql)
        {
            await using var conn = Connect();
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

        /// <summary>Every row and every stored file.</summary>
        public async Task<string> SnapshotAsync() => JsonSerializer.Serialize(new
        {
            docs = await RowsAsync("SELECT * FROM docs"),
            others = await RowsAsync("SELECT * FROM other_docs"),
            uploads = await RowsAsync("SELECT * FROM uploads ORDER BY token_hash"),
            files = (await Bucket.FilesAsync()).ToDictionary(f => f.Key, f => Convert.ToHexString(SHA256.HashData(f.Value))),
        });

        public async ValueTask DisposeAsync()
        {
            Client?.Dispose();
            if (_host is not null)
            {
                await _host.StopAsync();
                _host.Dispose();
            }
            if (!_ownsStores)
                return;
            await Bucket.DisposeAsync();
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

    /// <summary>A body that cannot tell its length, so it is sent chunked.</summary>
    private sealed class Unsized(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
    }
}
