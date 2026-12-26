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
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using BifrostQL.TestDb;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace BifrostQL.Integration.Test;

/// <summary>
/// Direct transfers (<c>file: upload:direct</c>) over the production registrar: files go to the store
/// by upload target, rows are written with the token, and downloads come from signed addresses.
/// Against a folder on disk and against MinIO, with SQLite in-process and the other engines where the
/// store table's SQL is what is tested. The clock is the test's, so expiry and the sweep need no wait.
/// </summary>
public sealed class DirectTransferTests
{
    private const string Local = "local";
    private const string S3 = "s3";
    private const int Declared = 1000;

    // The bucket's prefix. Stores below take and list the keys pointers and records hold, without it.
    private const string Prefix = "files";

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
    public async Task A25MiBFile_GoesStraightToTheStore_AndLandsInOneRow(string store)
    {
        await using var host = await Host.StartAsync(store);
        var bytes = Content(25 * 1024 * 1024);

        var target = await host.TargetAsync(Ann, For(size: bytes.Length));
        target.Method.Should().Be("PUT");
        target.Headers.Should().Equal(new Dictionary<string, string> { ["Content-Type"] = "application/pdf" });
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
    public async Task InlineContent_IsRefused_OnADirectColumn(string store)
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
            error.Code.Should().Be("FILE_UPLOAD_DIRECT_REQUIRED");
            error.Message.Should().Be("This file is sent straight to storage: ask for an upload target first.");
        }
        (await host.SnapshotAsync()).Should().Be(before);
    }

    [SkippableTheory]
    [InlineData(Local, "reused")]
    [InlineData(S3, "reused")]
    [InlineData(Local, "expired")]
    [InlineData(S3, "expired")]
    [InlineData(Local, "caller")]
    [InlineData(S3, "caller")]
    [InlineData(Local, "tenant")]
    [InlineData(S3, "tenant")]
    [InlineData(Local, "column")]
    [InlineData(S3, "column")]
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
    [InlineData(Local, -1)]
    [InlineData(S3, -1)]
    [InlineData(Local, 5_000_000)]
    public async Task ABodyOfAnotherSize_IsRefusedByTheStore(string store, int difference)
    {
        await using var host = await Host.StartAsync(store);
        var target = await host.TargetAsync(Ann, For());

        (await host.PutAsync(target, Content(Declared + difference))).IsSuccessStatusCode.Should().BeFalse();
        if (store == Local)
            (await host.PutAsync(target, Content(Declared + difference), chunked: true)).StatusCode.Should().Be(
                HttpStatusCode.BadRequest, "what arrives is counted, not what is declared");

        (await host.Bucket.FilesAsync()).Should().BeEmpty();
        Error(await host.PostAsync(InsertQuery, Ann, Row(target.Token))).Code.Should().Be("FILE_UPLOAD_INCOMPLETE");
    }

    [SkippableTheory]
    [InlineData(Local)]
    [InlineData(S3)]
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
    public async Task AnotherContentType_IsRefusedByTheStore(string store)
    {
        await using var host = await Host.StartAsync(store);
        var target = await host.TargetAsync(Ann, For());

        (await host.PutAsync(target, Pdf, contentType: "text/html")).IsSuccessStatusCode.Should().BeFalse();

        (await host.Bucket.FilesAsync()).Should().BeEmpty();
    }

    [SkippableFact]
    public async Task ASentFile_CannotChange_AfterItsRowIsWritten()
    {
        await using var host = await Host.StartAsync(S3);
        var target = await host.SendAsync(Ann, Pdf);
        Ok(await host.PostAsync(InsertQuery, Ann, Row(target.Token)));
        var key = FileMetadata.FromJson((await host.RowsAsync("SELECT * FROM docs")).Single()["file"]!)!.FileKey;

        // The signed address still works until it expires; it does not reach the row's file.
        (await host.PutAsync(target, Content(Declared).Reverse().ToArray())).IsSuccessStatusCode.Should().BeTrue();

        (await host.Bucket.FilesAsync())[key].Should().Equal(Pdf);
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
        (await RefusedAsync(Ann, For(table: "inline_docs"))).Should().Be("FILE_DIRECT_TRANSFER_UNAVAILABLE");
        await RefusedAsync(Ann, For(table: "locked_docs"));

        (await host.CountAsync("uploads")).Should().Be(0);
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

    [SkippableFact]
    public async Task TheUploadRoute_AnswersEverythingElse_WithOne404()
    {
        await using var host = await Host.StartAsync(Local);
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
    }

    // ---- the sweep -----------------------------------------------------------------------------

    [SkippableTheory]
    [InlineData("sqlite", Local)]
    [InlineData("sqlite", S3)]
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
        var staged = (await host.Bucket.FilesAsync()).Keys.Single(k => k.StartsWith("staged/", StringComparison.Ordinal));
        await host.Bucket.PutAsync($"{staged["staged/".Length..]}/{new string('a', 32)}", Pdf);
        // And one that died after it: the staged object of a used token, and a losing write's copy.
        var folder = kept[..kept.LastIndexOf('/')];
        await host.Bucket.PutAsync("staged/" + folder, Pdf);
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
        if (store == Local)
            shown.NoSniff.Should().BeTrue("a presigned address cannot add the header");
    }

    [SkippableTheory]
    [InlineData(Local, "text/html")]
    [InlineData(S3, "text/html")]
    [InlineData(Local, "image/svg+xml")]
    [InlineData(S3, "image/svg+xml")]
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
    [InlineData(Local)]
    [InlineData(S3)]
    public async Task ACallerWhoCannotReadTheRow_GetsNull(string store)
    {
        await using var host = await Host.StartAsync(store);
        await host.AddDocAsync(Ann, Pdf);

        var reply = Ok(await host.PostAsync(DownloadQuery("1", "ATTACHMENT", "file"), AnnElsewhere));

        reply.GetProperty("_fileDownload").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [SkippableFact]
    public async Task ALocalAddress_ServesWithoutASession_UntilItExpiresOrIsChanged()
    {
        await using var host = await Host.StartAsync(Local);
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

    private static string DownloadQuery(string id, string disposition, string column)
        => $"{{ _fileDownload(table: \"docs\", column: \"{column}\", recordId: \"{id}\", disposition: {disposition}) {{ accessUrl }} }}";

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

    private sealed class LocalBucket : IBucket
    {
        private readonly string _root = Directory.CreateTempSubdirectory("bifrost-direct-").FullName;
        private string Under => Path.Combine(_root, Prefix);

        public string Metadata => $"bucket:{_root};prefix:{Prefix};provider:local";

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

    private sealed class MinioBucket : IBucket
    {
        private readonly AmazonS3Client _client;
        private readonly string _endpoint;
        private readonly string _name = $"direct-{Guid.NewGuid():N}";

        private MinioBucket(string endpoint)
        {
            _endpoint = endpoint;
            _client = new AmazonS3Client(new AmazonS3Config { ServiceURL = endpoint, ForcePathStyle = true });
        }

        public static async Task<MinioBucket> CreateAsync()
        {
            var endpoint = Environment.GetEnvironmentVariable(LocalTestServices.MinioVariable);
            Skip.If(string.IsNullOrEmpty(endpoint), $"{LocalTestServices.MinioVariable} environment variable not set");
            // The provider reads its credentials from the SDK's default chain, as a deployment's does.
            Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", "bifrost_ci");
            Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", "bifrost_ci_test");
            Environment.SetEnvironmentVariable("AWS_REGION", "us-east-1");
            AwsStorageRegistration.Register();
            var bucket = new MinioBucket(endpoint!);
            await bucket._client.PutBucketAsync(bucket._name);
            return bucket;
        }

        public string Metadata => $"bucket:{_name};prefix:{Prefix};provider:s3;endpoint:{_endpoint};pathstyle:true";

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

        public async ValueTask DisposeAsync()
        {
            foreach (var key in (await FilesAsync()).Keys)
                await _client.DeleteObjectAsync(_name, $"{Prefix}/{key}");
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
        private IHost _host = null!;

        public IBucket Bucket { get; }
        public FakeTimeProvider Clock { get; } = new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        public Logs Logs { get; } = new();
        public HttpClient Client { get; private set; } = null!;

        private Host(string engine, string connectionString, TestDatabase? database, string? sqlitePath, IBucket bucket, bool ownsStores = true)
        {
            _engine = engine;
            _connectionString = connectionString;
            _database = database;
            _sqlitePath = sqlitePath;
            _ownsStores = ownsStores;
            Bucket = bucket;
        }

        public static async Task<Host> StartAsync(string store, string engine = "sqlite")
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
                database = await TestDatabases.CreateAsync(kind, "direct_transfer");
            }
            else
                path = Path.Combine(Path.GetTempPath(), $"bifrost-direct-{Guid.NewGuid():N}.db");
            IBucket bucket = store == S3 ? await MinioBucket.CreateAsync() : new LocalBucket();
            var host = new Host(engine, database?.ConnectionString ?? $"Data Source={path}", database, path, bucket);
            if (engine == "sqlite")
                await host.ExecAsync("PRAGMA journal_mode = WAL;");
            await host.ExecAsync(Ddl(engine));
            await host.StartServerAsync();
            return host;
        }

        /// <summary>Another server over the same database and store.</summary>
        public async Task<Host> SecondAsync()
        {
            var second = new Host(_engine, _connectionString, _database, null, Bucket, ownsStores: false);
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
            const string direct = "type:document;maxSize:31457280;upload:direct";
            string[] metadata =
            [
                $":root {{ storage: `{Bucket.Metadata};maxsize:31457280`; file-upload-store: {schema}.uploads }}",
                $"{schema}.uploads {{ visibility: hidden }}",
                $"{schema}.docs {{ tenant-filter: account_id; policy-actions: read, create[clerk], update[clerk] }}",
                $"{schema}.docs.file {{ file: `{direct};accept:application/pdf` }}",
                $"{schema}.docs.cover {{ file: `{direct};accept:application/pdf` }}",
                $"{schema}.docs.any {{ file: `{direct}` }}",
                $"{schema}.other_docs.file {{ file: `{direct}` }}",
                $"{schema}.inline_docs.file {{ file: document }}",
                $"{schema}.locked_docs {{ policy-actions: read }}",
                $"{schema}.locked_docs.file {{ file: `{direct}` }}",
            ];
            var settings = new Dictionary<string, string?> { ["Bifrost:DisableAuth"] = "true", ["Bifrost:Path"] = "/graphql" };
            for (var i = 0; i < metadata.Length; i++)
                settings[$"Bifrost:Metadata:{i}"] = metadata[i];
            var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            _host = await new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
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
                            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                            [
                                new Claim(ClaimTypes.NameIdentifier, user.ToString()),
                                new Claim(ClaimTypes.Role, context.Request.Headers["X-Test-Role"].ToString()),
                                new Claim(LocalAuthClaims.Tenant, context.Request.Headers["X-Test-Tenant"].ToString()),
                            ], "test"));
                        return next(context);
                    });
                    app.UseBifrostQL();
                });
            }).StartAsync();
            Client = _host.GetTestClient();
            (await PostAsync("{ __typename }", null)).RootElement.TryGetProperty("errors", out _).Should().BeFalse(
                string.Join(Environment.NewLine, Logs.Lines));
        }

        public async Task<JsonDocument> PostAsync(string query, Caller? caller, object? variables = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8, "application/json"),
            };
            if (caller is not null)
            {
                request.Headers.Add("X-Test-User", caller.User);
                request.Headers.Add("X-Test-Role", caller.Role);
                request.Headers.Add("X-Test-Tenant", caller.Tenant);
            }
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
            return await (target.Url.StartsWith("http", StringComparison.Ordinal) ? Direct : Client).SendAsync(request);
        }

        /// <summary>Asks for a target and sends it the bytes.</summary>
        public async Task<Target> SendAsync(
            Caller caller, byte[] bytes, string? name = "brief.pdf", string column = "file", string type = "application/pdf", string? id = null)
        {
            var target = await TargetAsync(caller, For(column: column, name: name, type: type, size: bytes.Length, id: id));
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

        public async Task<string> AddressAsync(Caller caller, string id, string disposition, string column = "file")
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
