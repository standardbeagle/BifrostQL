---
title: "GraphQL File Uploads to Local Disk and S3 in BifrostQL"
description: "Configure BifrostQL file columns to store uploads on local disk or AWS S3 while keeping JSON pointers in SQL rows with full policy and concurrency checks."
---

A file column stores an upload's metadata in the row and the bytes in a storage bucket.
Mark the column with `file` metadata, point the table at a bucket, and BifrostQL adds
upload, download, and delete operations to the schema. The bytes go to local disk by
default, or to a real S3 bucket with the `BifrostQL.Aws` package.

Here BifrostQL is the client of an object store. For the opposite direction — object-store
clients reading your file columns over the S3 wire — see
[S3-Compatible Object Storage over SQL](/BifrostQL/guides/s3/).

## Declare a bucket and a file column

Storage configuration lives in metadata rules, like every other BifrostQL table setting:

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { storage: `bucket:my-app-files;provider:local;maxSize:10485760` }",
      "dbo.users { storage: `bucket:uploads;prefix:avatars` }",
      "dbo.users.avatar { file: `type:image;maxSize:5242880;accept:image/*` }"
    ]
  }
}
```

A value with more than one setting is wrapped in backticks. The metadata parser ends a
property at a bare `;`, so without them `provider:local` would be read as a metadata key of
its own and refused at load.

A bucket config resolves from the column, then the table, then the model (`:root`), so a
table can override the model and a column can override its table.

### `storage` settings

Settings are semicolon-separated `key:value` pairs (keys are case-insensitive). An unknown
key, a malformed segment without `:`, or a missing `bucket` fails model load rather than
being ignored, so a typo in a size cap or MIME list cannot silently stop applying.

| Setting (alias) | Type | Default | Valid values / behavior |
|---|---|---|---|
| `bucket` (`bucketname`) | string | *required* | Local directory path or S3 bucket name. Omitting it fails model load. |
| `provider` (`providertype`) | string | `local` | Built-in `local`; register `BifrostQL.Aws` to enable `s3`. |
| `prefix` (`pathprefix`) | string | none | Path prefix prepended to every object key inside the bucket. |
| `region` | string | none | AWS region name (for example `us-east-1`). Ignored when `endpoint` is set. |
| `endpoint` (`endpointurl`) | string | none | Custom endpoint URL for S3-compatible services such as MinIO. |
| `pathstyle` (`usepathstyle`) | boolean switch | `false` | `true`/`false`, `on`/`off`, `yes`/`no`, `enabled`/`disabled`, `1`/`0`. Forces S3 path-style addressing. |
| `maxsize` (`maxfilesize`) | positive integer | `10485760` (10 MiB) | Maximum upload size in bytes. |
| `mimetypes` (`allowedmimetypes`) | comma-separated list | empty (all types allowed) | Exact MIME types (case-insensitive) or type wildcards ending in `/*` (such as `image/*`). When set, uploads without `contentType` are refused. |
| `maxurlexpiry` (`maxpresignedurlexpirationminutes`) | positive integer | `60` | Maximum presigned-URL lifetime in minutes that `_fileDownload` will mint. |

### `file` settings

A bare token such as `file: json` only marks the column. When `key:value` segments are
present, keys are case-insensitive and an unknown key fails model load. Only `maxSize` and
`accept` are enforced by the upload service and `upload` changes how files are sent; the remaining keys are parsed at load and
validated for type, with no current runtime effect on upload or download.

| Setting (alias) | Type | Default | Valid values / runtime status |
|---|---|---|---|
| `maxSize` (`maxfilesize`) | positive integer | none (uses bucket `maxsize`) | **Enforced at upload.** Maximum upload size in bytes. Where both the bucket and the column cap size, the smaller cap wins. |
| `accept` (`acceptmimetypes`) | comma-separated list | none (bucket `mimetypes` still applies) | **Enforced at upload.** Exact MIME types (case-insensitive) or `type/*` wildcards (such as `image/*`). When set, uploads without `contentType` are refused. |
| `upload` | `hosted`, `presigned` | none | The file is sent before the write that names it, and the column refuses it inline. `hosted`: through BifrostQL, whatever the store. `presigned`: an optimization that hands out signed addresses of the store. See [File transfers](#file-transfers). Any other value fails model load. |
| `type` (`filetype`) | string | none | **Not enforced at upload.** Parsed for HTML input hints (`image`, `document`, `video`, `audio`, `archive`). |
| `thumbnails` (`generatethumbnails`) | boolean switch | `false` | **No runtime effect.** Parsed and validated at load, but no current code path reads it or generates thumbnails. |
| `sizes` (`thumbnailsizes`) | comma-separated list | none | **No runtime effect.** Parsed at load, but no current code path reads it. |
| `public` (`publicaccess`) | boolean switch | `false` | **No runtime effect.** Parsed and validated at load, but no current code path reads it or bypasses authentication. |
| `path` (`custompath`) | string | none | **No runtime effect.** Parsed at load, but no current code path reads it; storage keys are always generated per upload. |

### Limits in `_dbSchema`

Every caller who is listed a file column in `_dbSchema` gets the limits an upload to it is
held to, so a picker can refuse what the server would before sending anything:

```graphql
{ _dbSchema(graphQlName: "users") { columns { graphQlName file { maxSize accept } } } }
```

```json
{ "graphQlName": "avatar", "file": { "maxSize": 5242880, "accept": ["image/*"] } }
```

`maxSize` is the smaller of the column's `maxSize` and its bucket's, in bytes. `accept` is the
column's `accept`, else the bucket's `mimetypes`, else `null` (any type); joined with `,` it is
an `<input type="file">` `accept` value. The upload checks the bucket's list too, so a column
list wider than its bucket's still meets the bucket's refusal. `file` is `null` on a column
that is not a file column. The raw `file` and `storage` metadata pairs stay admin-only.

A column counts as a file column when the column itself carries a `file` tag or its own
`storage`. A table's `storage` and a model-wide bucket only say where file columns store: they do
not turn other columns into one. (`file-storage` exists as a legacy marker and no current code path reads
it. Use `file`.)

## What the column holds

The column stores a JSON pointer, not the bytes:

```json
{
  "FileKey": "users/avatar/42_20260817142233123_9f3ac1b7.png",
  "OriginalName": "portrait.png",
  "ContentType": "image/png",
  "Size": 184320,
  "BucketName": "uploads",
  "ProviderType": "local",
  "UploadedAt": "2026-08-17T14:22:33.123Z",
  "ETag": "9f3ac1b7…",
  "CustomMetadata": null
}
```

The storage key is generated per upload from the table, column, record id, a timestamp,
and eight random hex characters. `BucketName` and `ProviderType` are informational — the
read path resolves the live bucket config from metadata, so moving a bucket does not
require rewriting stored pointers. The pointer never holds an access URL: a presigned
URL is a short-lived capability, and a stored one would be copied into every history,
CDC and audit row. `_fileDownload` mints the URL at read time.

### Only the server writes a pointer

Every reader of a file column acts on the object its pointer names: `_fileDownload` signs a
URL for it, the blob endpoint and the S3 front door serve it, `_fileDelete` deletes it. So a
caller may not choose the pointer. On every write path (insert, update, `updateWhere`, upsert,
`save`, `sync`, batch, delta, and the gRPC, RESP and MCP adapters) a file column takes:

- `null`, which clears it;
- the pointer the same row already holds, sent back unchanged, as a form that saves a whole row
  does. It is compared with the stored row inside the write's transaction, as text or as equal
  JSON. `updateWhere` names no one row, so it takes only `null`.

  Only a caller who can read the pointer may send it back. Where the row or the column is hidden
  from the caller or masked (`policy-read-deny`, `read-requires`), and on any column with
  `encrypt`, every pointer is refused, the right one too, so a write cannot be used to test a
  guess. Leave the column out of such a save; `null` still clears it.

Anything else is refused with `FILE_REFERENCE_NOT_ALLOWED`, including a pointer copied from
another row of the caller's own: two rows naming one object means deleting the file of one
destroys the other's. To give a row a file, send the file: `insertWithFiles`, `_fileUpload` or an S3 `PUT`. A
write that fails another check (policy, tenant, a stale concurrency token) answers that check's
error. The approval queue and deferred undo replay the pointers they recorded.

This holds for a column tagged `file` or with its own `storage`, and only such a column is ever
read as holding a file. When a view and its table both publish a file column, tag it on both:
each is judged by its own metadata.

Two ways remain for a host that sets pointers on purpose:

- **Host code** (a server operation, `IMutationIntentExecutor`) writes the `FileMetadata` object
  that `FileStorageService.UploadFileAsync` returned as the column's value, not its JSON text. No
  wire format produces that type, so no caller can send one.
- **`file-pointer-input: caller`** on a column accepts any text from every caller who may write
  it, for a migration or import that runs through the API. Such a caller can read and delete any
  object in the column's bucket whose key they know, in any tenant. Remove the key when the import is done.

Rows written with SQL are not affected.

### Upgrading to this check

**Tag file columns that relied on the table.** Before this check, a table's `storage` made every
column of the table a file column. Now each column that holds files needs its own tag, for example
`dbo.users.avatar { file: document }`; the bucket still comes from the table. Until it is
tagged, its files are not served, uploaded, deleted or listed. Nothing stored changes, and adding
the tag brings them back.

**Review what is already stored.** The check judges new writes. A pointer stored before the
upgrade keeps working, whoever wrote it, until you clear it. If callers could write a file column
through the API, look for:

- **A key held by more than one row.** Compare `FileKey` across every file column that shares a
  bucket, not only within one table.
- **A key that does not name its row.** `_fileUpload` and S3 `PUT` make keys of the form
  `<table>/<column>/<record id>_<timestamp>_<random>`, with characters a file name cannot hold
  replaced by `_`. List the rows whose key starts with another table, column or record id.
- **Pending changes.** An approval writes the pointer that was queued. Review
  the file values in changes queued before the upgrade before you approve them; reject one whose file you cannot account for.
  The same goes for a deferred change set that could still be undone.

A mismatch is a reason to look, not proof. These are legitimate:

- rows created with `insertWithFiles`, whose keys carry a random id in place of the record id
  (the table and column still match);
- rows copied, imported or split off with their pointers, which keep the original row's key;
- rows whose primary key, or whose table or column name, changed after the upload;
- keys your own code chose when it stored the file.

Confirm a suspect row with its history or its owner, then clear its pointer with an update to
`null` or with SQL. Do not use `_fileDelete`: it deletes the stored object, which may
be another row's file.

## The GraphQL surface

Three fields appear once the model (`:root`), a table, or a column declares `storage`, or
any column declares `file`:

```graphql
type database {
  _fileDownload(
    table: String!
    column: String!
    recordId: String!
    expirationMinutes: Int
    disposition: FileDisposition
  ): FileDownloadResult
}

type databaseInput {
  _fileUpload(
    table: String!
    column: String!
    recordId: String!
    file: Upload
    uploadToken: String
    filename: String
    contentType: String
    concurrencyToken: String
  ): FileUploadResult

  _fileUploadTarget(
    table: String!
    column: String!
    filename: String
    contentType: String
    size: Int!
    recordId: String
  ): FileUploadTarget!

  _fileDelete(
    table: String!
    column: String!
    recordId: String!
    concurrencyToken: String
  ): Boolean
}

type FileUploadResult {
  success: Boolean!
  fileKey: String
  originalName: String
  contentType: String
  size: Int
  uploadedAt: DateTime
}

type FileDownloadResult {
  fileKey: String
  originalName: String
  contentType: String
  size: Int
  accessUrl: String
  uploadedAt: DateTime
  expiresAt: DateTime
}
```

`_fileUpload` takes either `file` or `uploadToken`. `_fileUploadTarget`, `uploadToken` and
`disposition` belong to [file transfers](#file-transfers).

Pass `filename` and `contentType` on `_fileUpload` with a `file`. Without `filename`, `OriginalName` is
`null` and the generated storage key has no file extension. Without `contentType`, any
column or bucket that sets `accept` or `mimetypes` refuses the upload.

`uploadedAt` is the UTC time the object was stored, and `expiresAt` is the UTC time the
`accessUrl` stops working (now plus the clamped `expirationMinutes`). Both are `DateTime`
values, serialized as ISO 8601 strings.

```graphql
mutation Upload($f: Upload!) {
  _fileUpload(
    table: "users"
    column: "avatar"
    recordId: "42"
    file: $f
    filename: "portrait.png"
    contentType: "image/png"
  ) {
    success
    fileKey
    originalName
    contentType
    size
  }
}

query {
  _fileDownload(table: "users", column: "avatar", recordId: "42", expirationMinutes: 15) {
    fileKey
    originalName
    accessUrl
    contentType
    size
  }
}

mutation {
  _fileDelete(table: "users", column: "avatar", recordId: "42")
}
```

`Upload` carries the file's bytes as a base64-encoded string, inline or (better) in a JSON
variable: `{"query": "...", "variables": {"f": "iVBORw0KGgo..."}}`. The GraphQL endpoint accepts
`application/json` bodies only; the GraphQL multipart request format (`multipart/form-data` with
`operations`/`map`) is not supported, so a client library's file-upload mode will not work. The
whole request, base64 included (a third larger than the file), counts against the host's request body limit (Kestrel's default is 30,000,000 bytes).

Example HTTP upload using `curl`:

```bash
B64=$(base64 < portrait.png | tr -d '\n')

curl -sS http://localhost:5000/graphql \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $TOKEN" \
  -d "{
    \"query\": \"mutation Upload(\$f: Upload!) { _fileUpload(table: \\\"users\\\", column: \\\"avatar\\\", recordId: \\\"42\\\", file: \$f, filename: \\\"portrait.png\\\", contentType: \\\"image/png\\\") { success fileKey originalName contentType size } }\",
    \"variables\": { \"f\": \"$B64\" }
  }"
```

Sample responses for each operation:

```json
{
  "data": {
    "_fileUpload": {
      "success": true,
      "fileKey": "users/avatar/42_20260817142233123_9f3ac1b7.png",
      "originalName": "portrait.png",
      "contentType": "image/png",
      "size": 184320
    }
  }
}
```

```json
{
  "data": {
    "_fileDownload": {
      "fileKey": "users/avatar/42_20260817142233123_9f3ac1b7.png",
      "originalName": "portrait.png",
      "accessUrl": "local://avatars/users/avatar/42_20260817142233123_9f3ac1b7.png",
      "contentType": "image/png",
      "size": 184320
    }
  }
}
```

`_fileDownload` returns `null` when the column holds no file, when the read policy masks the
column for the caller (`read-requires`, or `policy-read-deny` with `deny-mode: null`), or when
the row does not exist or is hidden by tenant, soft-delete, or row-scope filters.

```json
{
  "data": {
    "_fileDelete": true
  }
}
```

`recordId` addresses one row. A composite primary key is passed as its key values joined
by `-`, in declared key order, and the count must match exactly.

### Create a row with its file

`_fileUpload` fills a file column on a row that exists, as an update. To create the row and its
file together, send the file inside the insert. It is the only way to create a row whose file
column is NOT NULL, and it needs `create` on the table, not `update`:

```graphql
mutation Attach($row: invoice_attachments_insert_with_files!) {
  invoice_attachments(insertWithFiles: $row)
}
```

```json
{
  "row": {
    "invoice_id": 17,
    "name": "Brief",
    "file": {
      "content": "JVBERi0xLjcK...",
      "filename": "brief.pdf",
      "contentType": "application/pdf"
    }
  }
}
```

It returns the new row's key, as `insert` does. `<table>_insert_with_files` has the fields of
`Insert_<table>`, with each file column typed `FileContentInput`:

```graphql
input FileContentInput {
  content: Upload
  uploadToken: String
  filename: String
  contentType: String
}
```

Send exactly one of `content` and `uploadToken` (a file already
[sent before the write](#file-transfers), which carries its own name and type).

- **Where it is offered.** On a table with a column that carries its own `file` tag or `storage`
  value, whenever the [`insert` form](/BifrostQL/guides/mutations/) is offered.
  It is a single-row form: `_batch`, `save`, `sync` and `delta` do not take it.
- **No key to send.** The input has no field for a storage key, path or bucket. The key is
  `<table>/<column>/<random>`; unlike an `_fileUpload` key it carries no file extension, because
  nothing the caller sent goes into it. `filename` is kept only as the pointer's `OriginalName`.
- **An ordinary insert otherwise.** Policy, tenant stamping, validation, write scope, audit
  stamps, approval, history, the outbox and
  [operation ids](/BifrostQL/guides/mutations/#operation-ids) apply as to `insert`. A retry with
  the same operation id and the same bytes returns the first row and stores nothing.
- **`insert` is unchanged.** It still takes the column as text.

From React, use [`buildInsertWithFilesMutation` and
`fileContent`](/BifrostQL/guides/react-hooks/#insert-a-row-with-its-file).

### Token-guarded tables

On a table declaring `concurrency-token`, both mutations must carry the token value the
row was read at, in the `concurrencyToken` argument:

```graphql
mutation {
  _fileDelete(table: "orders", column: "invoice", recordId: "42", concurrencyToken: "7")
}
```

A table mutation carries its token as the token column inside the `update` fieldset; the
file mutations have no fieldset, so it is a named argument instead. The guard itself is
the same one every write path runs: a stale token matches zero rows and fails with
`ErrorCode: CONFLICT`, leaving the stored object untouched (an upload's just-written blob
is removed). Omitting the token on a token table is rejected, and supplying one for a
table that declares none is rejected too, so a client never believes an unguarded write
was guarded. See [Mutations](/BifrostQL/guides/mutations/#optimistic-concurrency).

## How an upload stays safe

The upload path orders its steps so that no failure can destroy content. The pointer write
goes through the mutation pipeline, like every other write:

1. **Reachability.** The row is read through the query pipeline, so
   [tenant isolation](/BifrostQL/guides/modules/#tenant-isolation), soft delete, and
   [row and column authorization policies](/BifrostQL/guides/authorization/) decide whether
   the caller can see it at all. A caller who cannot is refused here, having uploaded
   nothing.
2. **Size and type checks**, against the smaller of the bucket and column caps and against
   the configured MIME allow-list. A configured allow-list with no supplied content type
   is refused.
3. **Upload to a fresh random key.** The upload API exposes no key parameter, so no caller
   can direct a write at a chosen address.
4. **Write the pointer** through the mutation pipeline:
   [authorization policies](/BifrostQL/guides/authorization/), validation,
   [tenant isolation](/BifrostQL/guides/modules/#tenant-isolation),
   [optimistic concurrency](/BifrostQL/guides/mutations/#optimistic-concurrency), audit
   stamps, [approval workflows](/BifrostQL/guides/approval-workflows/),
   [change history](/BifrostQL/guides/change-history/), and the
   [CDC outbox](/BifrostQL/guides/cdc-events/) all run inside one transaction. On failure,
   or when the update affects zero rows, the just-written blob is deleted and the call
   fails.

### How an insert with files stays safe

1. **The caller's policy** is checked first. A caller it refuses has stored nothing.
2. **Every file's size and type** are checked, as for an upload, so a bad second file never
   stores the first.
3. **The insert chain judges the row**: tenant, validation, policy and the rest of what an insert
   runs. Nothing is written yet.
4. **The bytes are stored** under new random keys. No transaction is open, so a slow bucket holds
   no database connection and no lock. Storing that takes over five minutes is refused with
   `FILE_STORAGE_FAILED`.
5. **The row is inserted** with its finished pointer, as an ordinary insert in one transaction.
   Every check runs again, with the write scope, the hooks and the database's own constraints,
   and this run decides. No other connection sees the row before it commits.

A refusal that only the insert itself can give (a constraint, the write scope, `policy-self-deny`,
a hook's veto) comes after the bytes were stored, and they are then removed.

When any step fails, the row is rolled back, the files this call stored are deleted, and the
caller gets the original refusal. Nothing else in the bucket is touched, because no other object
can have the call's random key. If the delete itself fails, the server logs the key that remains.

Two outcomes keep the file. A write an approval gate turned into a pending change keeps it for the
approver's replay, as below. And when the *commit* fails without the database saying it rolled the
write back (the connection broke, the request was cancelled), the server cannot know whether the
row exists: it keeps the file and logs its key, since a spare file can be removed later and a row whose file is gone cannot be repaired.

### Why uploads use random keys

Because the storage key is random rather than derived from the caller's arguments, the
compensating delete in step 4 can only remove the blob this call created. With a
deterministic key derived from the row's address, an unauthorized caller who can read the
row could overwrite its existing blob before the mutation pipeline rejected the write, and
the compensating delete would then remove that blob.

### Pending approvals and superseded blobs

One outcome is deliberately not compensated: on an
[approval-gated](/BifrostQL/guides/approval-workflows/) table the pipeline does not reject
the write, it enqueues it as a pending change (`PENDING_APPROVAL`) whose payload points at
the uploaded object. The object stays so the approver's replay has something to point at.
If that pending change is later rejected, the uploaded object remains in storage as
unreferenced residue for out-of-band garbage collection.

Re-uploading over a column that already holds a file also leaves the superseded blob in
storage: `_fileUpload` commits the new pointer without deleting the prior blob, leaving
superseded objects for out-of-band storage cleanup.

### Delete ordering and key safety

`_fileDelete` runs the mirror order: the pointer is cleared through the pipeline first,
and the object is removed only once that write has committed. The pipeline is the
authorization gate and may veto or defer, so removing the object before it ran would
destroy content the veto existed to protect. If the object delete then fails, the call
reports the storage key of the now-unreferenced object rather than swallowing it.

Storage keys are also checked for traversal. Both providers refuse a key with a `..` segment.
The local provider also refuses an absolute path or a key resolving outside the bucket and
prefix. The S3 provider does not refuse an absolute path: it removes leading `/` from the
key, so the object still lands inside the bucket.

## Local storage

The default provider writes under the bucket name as a filesystem path, with the bucket's
`prefix` and then the file key beneath it. With `bucket:uploads;prefix:avatars` and the
pointer key `users/avatar/42_20260817142233123_9f3ac1b7.png`, the file is written to:

```text
./uploads/avatars/users/avatar/42_20260817142233123_9f3ac1b7.png
```

Relative bucket names resolve against the host's working directory; use an absolute path
such as `/var/lib/myapp/uploads` in production. Downloads stream from a real `FileStream`
rather than buffering the whole file.

Presigned URLs from the local provider are opaque `local://<prefixed-key>` values (for
example `local://avatars/users/avatar/42_20260817142233123_9f3ac1b7.png`), which no browser
can fetch directly; the local provider deliberately does not hand out a filesystem path as
a URL. Give the browser the [blob endpoint's address](#serve-files-to-the-browser) instead.

### Serve files to the browser

`app.UseBifrostBlobs()` (mounted after `UseBifrostQL()`) serves a file column at
`/_blob/{table}/{column}?k.<key>=…`, whatever bucket it stores in:

```csharp
app.UseBifrostQL();
app.UseBifrostBlobs();
```

```html
<img src="/_blob/people/photo?k.id=42&v=people%2Fphoto%2F42_20261201_9f3ac1b7.png" alt="">
```

- **Who gets the bytes.** The endpoint reads the row's pointer through the same read
  pipeline `_fileDownload` runs: tenant filter, soft delete, row scope and the column's read
  policy. A caller who may read the row and the column gets the stored bytes; anyone else, a
  row with no file, a corrupt pointer, and a pointer whose object is gone all get the same
  `404 Not found.`, so the address is not an existence oracle.
- **Signed in by cookie.** An `<img>` sends no `Authorization` header, so the endpoint takes
  the application's login cookie, as the GraphQL endpoint does. Its sign-in requirement is
  the served endpoint's unless `BifrostBlobOptions.RequireAuth` overrides it.
- **Safe to render.** The content type is sniffed from the bytes, never taken from the
  pointer's `ContentType`: PNG, JPEG, GIF and WebP render inline, everything else is an
  attachment, and every answer carries `X-Content-Type-Options: nosniff` and
  `Cache-Control: private, no-store`. `Range` requests and `HEAD` work as for a binary
  column; a file over `MaxBlobBytes` (32 MiB by default) is a `413`.
- **A new address after a replacement.** The endpoint reads only the `k.` parameters, so
  add one more that changes with the file, such as `v=` the pointer's `FileKey` (a new key on
  every upload) or `ETag`. Without it the browser keeps showing the image it already has.

`BifrostBlobOptions.ServeFileColumns = false` turns this off and serves binary columns only.
See [Binary links](/BifrostQL/guides/workbench/content-and-attachments/#binary-links--the-second-encoding)
for the endpoint's options and status codes.

To serve files with a response of your own (a download disposition, another route), use
`FileObjectSeam`, which runs the caller through the same read pipeline before streaming bytes
(or enable the [S3-compatible endpoint](/BifrostQL/guides/s3/) for S3 clients):

```csharp
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Storage;
using BifrostQL.Server;

app.MapGet("/files/{table}/{column}/{recordId}", async (
    HttpContext httpContext,
    string table,
    string column,
    string recordId,
    IQueryIntentExecutor reads,
    IMutationIntentExecutor writes,
    CancellationToken ct) =>
{
    IDictionary<string, object?> userContext;
    try
    {
        userContext = await httpContext.GetBifrostUserContextAsync();
    }
    catch (BifrostIdentityRejectedException)
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    var seam = new FileObjectSeam(reads, writes);
    FileObjectSeam.ResolvedFileObject? file;
    try
    {
        file = await seam.ResolveAsync(table.ToLowerInvariant(), $"{column}/{recordId}", userContext, ct);
    }
    catch (BifrostExecutionError ex) when (ex.ErrorCode == BifrostExecutionError.NotFoundCode)
    {
        return Results.NotFound();
    }

    if (file is null)
        return Results.NotFound();

    httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
    httpContext.Response.Headers.ContentDisposition = "attachment";
    httpContext.Response.ContentType = file.ContentType ?? "application/octet-stream";
    httpContext.Response.ContentLength = file.ContentLength;
    await seam.CopyContentToAsync(file, httpContext.Response.Body, 0, file.ContentLength, ct);
    return Results.Empty;
}).RequireAuthorization();
```

For composite primary keys or keys containing characters outside `[A-Za-z0-9_-]`, build the
object key passed to `ResolveAsync` with `S3ObjectKeyMap.KeyFor(column, primaryKey)` so
each component is percent-encoded in declared key order.

## S3 as the backing store

Add the `BifrostQL.Aws` package and register the provider before building the host:

```csharp
using BifrostQL.Aws;

AwsStorageRegistration.Register();
```

That call adds `s3` to the provider registry. Buckets then select it in metadata:

```text
:root { storage: `bucket:my-app-files;provider:s3;region:us-east-1;prefix:uploads` }
```

All S3 settings come from the bucket config, so different tables can target different
buckets or regions. Set `endpoint` and `pathstyle` for an S3-compatible service such as
MinIO; leave them unset to use the region endpoint. Credentials come from the standard AWS
credential chain — BifrostQL configures none of its own, so instance roles, environment
variables, and profiles all work as they do for any AWS SDK client.

On a column without `upload`, `_fileDownload` without `disposition` returns a presigned GET URL of the store
itself, expiring in 15 minutes by default: the client learns the store's address and the bucket's name, and downloads from there. With
a `disposition` the address is one of BifrostQL's own, and on an [`upload:hosted`](#file-transfers) column it always is. The
caller's `expirationMinutes` can only narrow: it is clamped down to the bucket's
`maxurlexpiry` (default 60 minutes), and a non-positive value is rejected. `_fileUpload` returns no URL at all — fetch one with
`_fileDownload` after the upload.

## File transfers

By default a file's bytes travel inside the GraphQL request, base64-encoded, and the server
holds them all. With `upload:hosted` the browser sends them on their own to an address of BifrostQL, which streams them
into the store piece by piece and holds none of them. It is the same for every store (a local folder; S3, MinIO, R2 and
the like through `BifrostQL.Aws`): the client talks to one origin, and is told neither the store's address nor the bucket's name. The store
needs no CORS rules and may be closed to everyone but your servers.

[`upload:presigned`](#presigned-addresses-an-optimization) is an optimization of it for a column whose traffic is too much for your hosts.

### Turn it on

Create a table for pending uploads, hide it, and name it on `:root`:

```sql
CREATE TABLE file_uploads (
    token_hash    char(64)     NOT NULL PRIMARY KEY,
    tenant        varchar(100) NOT NULL,
    caller        varchar(100) NOT NULL,
    table_name    varchar(200) NOT NULL,
    column_name   varchar(200) NOT NULL,
    file_key      varchar(400) NOT NULL,
    size          bigint       NOT NULL,
    content_type  varchar(127) NOT NULL,
    original_name varchar(255) NULL,
    created_at    timestamptz  NOT NULL,
    expires_at    timestamptz  NOT NULL,
    used_at       timestamptz  NULL
);
CREATE INDEX ix_file_uploads_caller ON file_uploads (tenant, caller);
```

```text
:root { storage: `bucket:my-app-files;provider:s3;region:us-east-1`; file-upload-store: public.file_uploads }
public.file_uploads { visibility: hidden }
public.documents.file { file: `type:document;maxSize:26214400;accept:application/pdf;upload:hosted` }
```

Use `datetime2` on SQL Server, `datetime(6)` on MySQL and `TEXT` on SQLite for the three times,
and a Unicode type (`nvarchar`) for `original_name` on SQL Server. On MySQL the table must be InnoDB (the
default), since a token is used up in the transaction that writes the row. The index serves the count of a caller's targets. Model load fails when a column sets `upload` and this table is missing, visible to callers, short of
a column, or keyed by anything but `token_hash`.

### Send a file

1. **Ask for a target.** The caller must be allowed to create on the table, or with `recordId` to
   update that row, and to write the column. A caller who may not write the table gets `ACCESS_DENIED` and
   nothing else: not whether the column takes files, nor whether the row exists. The size and type are checked before anything is signed.

   ```graphql
   mutation {
     _fileUploadTarget(
       table: "documents", column: "file",
       filename: "brief.pdf", contentType: "application/pdf", size: 24117248
     ) { uploadUrl method headers uploadToken expiresAt }
   }
   ```

2. **Send the bytes** to `uploadUrl` with that `method` and all of those `headers`: a `PUT` with the
   `Content-Type`. The body must be exactly `size` bytes. No session or token goes with it.
   `uploadUrl` is a path on the GraphQL endpoint's origin (`/_upload/…`).

3. **Name the token in the write**, as `uploadToken` in place of the content:

   ```graphql
   mutation {
     documents(insertWithFiles: { title: "Brief", file: { uploadToken: "…" } })
   }
   ```

   or `_fileUpload(table: "documents", column: "file", recordId: "42", uploadToken: "…")` for a row
   that exists.

An address takes one file. Sending to it again before the write answers `412` and changes nothing. After the write
the row's file is out of its reach: the address answers `404`. So a leaked address
cannot swap a file that was sent. If the answer to your `PUT` was lost, ask for a new target and send again;
do not read a `412` as success, because the first file need not have been yours. While one request is sending, a second
to the same address gets `409`. A connection that breaks on either side, to the browser or to the store, leaves nothing stored: the same address takes the file again.

A target lives 15 minutes; a bucket's `maxurlexpiry` can shorten that. A request that starts in time may
finish: the address is checked when the `PUT` begins, the token when the write begins. A write that is refused
(a validation message, say) leaves the token usable until then, so the person can correct the form
without sending the file again.

A caller needs a user id, and may hold 100 unused targets at once, over all hosts. A target counts until its write uses
it or the clean-up has removed its file, about an hour after it expired, or later if the store refuses the removal. Past that the answer is `FILE_UPLOAD_LIMIT`. Requests
sent at the same moment by a caller close to the limit can all be refused; it is never exceeded.

When [operation ids](/BifrostQL/guides/mutations/#operation-ids) are switched on, both writes take one, in the `Idempotency-Key` header: a retry that lost its answer gets the first
one's result and not `FILE_UPLOAD_TOKEN_INVALID`. A table with `operation-id: required` needs one. Without them, look whether the write was made before you repeat it.

From React:

```tsx
const client = useBifrostClient();
const token = await uploadFile(client, 'documents', 'file', picked, {
  onProgress: ({ loaded, total }) => setShare(loaded / total),
  signal,
});
await client.mutate(buildInsertWithFilesMutation('documents'), {
  detail: { title: 'Brief', file: fileContentFromToken(token) },
});
```

### Open a file

Pass `disposition` to `_fileDownload`, and `accessUrl` is an address a browser can open without a
session, for `expirationMinutes`:

```graphql
{ _fileDownload(table: "documents", column: "file", recordId: "42", disposition: ATTACHMENT) { accessUrl expiresAt } }
```

- `ATTACHMENT` saves the file under its original name.
- `INLINE` shows it in place when its type is `image/png`, `image/jpeg`, `image/gif`, `image/webp` or
  `application/pdf`. Every other type is answered as an attachment of
  type `application/octet-stream`, so a stored HTML or SVG file never runs on your site.

The address is `/_blob?s=…`, sealed: any change to it, or its expiry, gives a 404. It answers `HEAD` and single `Range` requests, and asks the store for
that range only; it sends no `ETag` and is never cached. It works for any file column, whatever its `upload`, except that a `presigned` one answers the store's own address.
Without `disposition`, an `upload:hosted` column answers the address of `ATTACHMENT`; any other column answers what its provider makes: for S3
a [presigned URL](#s3-as-the-backing-store), as in earlier versions. A caller who
cannot read the row gets `null`, as without `disposition`. An address lasts seven days at most, whatever `maxurlexpiry` says. The address itself is the permission: whoever holds it
can open that one file until it expires, so keep `expirationMinutes` short.

### Set up the host and the store

- **Permissions.** The server's credentials need `s3:PutObject`, `s3:GetObject`, `s3:DeleteObject` and,
  for the clean-up, `s3:ListBucket`. Nobody else needs to reach the store. If its address is plain `http`, the files cross that network unencrypted.
- **One file per address** rests on the store honouring `If-None-Match: *` on a `PUT`. AWS S3 and MinIO do. On a store that ignores it,
  whoever holds an address can replace the file until the write; the size and the type stay fixed, and a file a row names never changes.
- **A lifecycle rule** that expires objects under `.bifrost-staging/` after a day (below the bucket's prefix, if you set one). The
  clean-up cannot find an upload that ends after it ran, nor a copy that the store finishes after the server gave up on it.
  The rule covers the uploads. A late copy is outside that folder and stays: a stray object of the declared size, which no row
  names. BifrostQL keeps nothing else under the name; if you do, move it first.
- **CORS.** When the site is on another origin than BifrostQL, call `app.UseCors(…)` before BifrostQL is mounted: its routes answer
  `OPTIONS` themselves, without CORS headers.
- **A proxy in front of BifrostQL** must let a body of the column's `maxSize` through to `/_upload/`, and should not buffer it.
- **Several hosts** behind one address must share their ASP.NET Core Data Protection keys, or one host's download address fails on
  another. That takes a common key store and the same `SetApplicationName` on each: without a name, the keys are bound to the folder the app runs from.
  With the local provider they must share the folder too.
- **Clocks.** Expiry is judged by each host's own clock, and the clean-up waits an hour past it. Keep the hosts synchronised, with each other
  and with the store, which refuses a request signed more than a few minutes off its own time.
- **Links.** The local provider leaves symbolic links out when it lists a folder, and no upload can make one. A link that
  you put in the storage folder yourself is followed when a key leads through it.
- **Before you point a column at another bucket,** stop asking for targets and wait until the upload store has no rows for
  the column. The clean-up looks for files in the bucket the column names now, so a row left over loses its file's trail. Time alone is not
  enough: the clean-up needs a running host that has loaded the endpoint, and a store that lets it delete.
- **Rows from before.** The column's stored value holds the file's `FileKey`, a name of BifrostQL's own without the bucket or its prefix, and callers who may read
  the column see it. It opens nothing. A file stored before the column was `hosted` also has the `BucketName` in its value; rewrite those values if the name is a secret.

### Presigned addresses: an optimization

`upload:presigned` in place of `upload:hosted` lets the browser send to and fetch from the store itself, by addresses the server signs. Nothing else
changes: the target, the token, the write and the React helper are the same, so a column can move either way. Use it only when a
measurement shows that the files are too much for your hosts. It works on S3 and stores like it; model load refuses it for the local provider. It gives up:

- **One API.** The client talks to a second address, which it and your site's content security policy must be able to reach, and is told the bucket's name and the keys in it.
- **A closed store.** `endpoint` must be one that browsers can reach, not a name only your servers resolve.
- **CORS on your terms.** The bucket itself must allow your site's origin to `PUT` with the `Content-Type` and `If-None-Match` headers (and to `GET`,
  if scripts read the files). The target's `headers` hold both; send them all.
- **BifrostQL's limits.** The store takes as many requests at once as come, for as long as they last, and only its own log shows them.
- **`nosniff` and the check of the bytes.** S3 cannot add `X-Content-Type-Options` or a content security policy to a presigned answer, and nothing compares
  an `INLINE` file with the type it claims. Unsafe types are served as opaque attachments; keep the bucket on an origin of its own all the same.
- **An address that ends with its write.** After the write a store still takes bytes at the upload's address until it expires, as a stray object under
  `.bifrost-staging/` that no row can name and the lifecycle rule removes.

### What keeps it safe

- **The token** is 256 random bits. The store table holds only a hash, and the address a file is sent to
  carries a different secret, so neither the table nor a proxy's log can be used to claim an upload.
- **It is used once.** The write marks the row used inside its own transaction, on the condition that it was
  not; of two writes at once, one is refused. The token's row is read back to see which, so this does not depend on the row count
  the database reports. The write of your own row does, as every mutation's: keep `SET NOCOUNT ON` off for BifrostQL's connections to SQL Server.
- **It fits one place**: the caller, tenant, table and column it was made for. Every other use gets one answer,
  `FILE_UPLOAD_TOKEN_INVALID`, whatever the reason.
- **Everything is checked again** when the token is used. Before the file is copied: the caller's policy, for a replacement
  that the caller sees the row, the column's current limits, and the size of the object the store holds. In the transaction, after the copy:
  write scope, validation, rules that depend on the row, and the concurrency token. A write refused there removes its copy.
- **A row never names what a browser can write.** The file is sent to `.bifrost-staging/<table>/<column>/<random>` and copied
  inside the store to `<table>/<column>/<random>/<random>` for the write, in at most five minutes. The copy is of the very object that was measured, and
  carries the declared type only when it is one of the `INLINE` types above, else `application/octet-stream`, so the
  store's own plain address runs nothing either.
- **A crash of the server loses nothing.** The copy is made before the transaction, and the token's row records which copy the write
  used, so the worst a crash leaves is a spare object. No committed row is without its file. For the local provider the copy is
  flushed to disk before the row is written, but the folder entry is the file system's to keep: after a power loss, one that does not journal
  can miss a file.
- **The clean-up** runs in the host every 10 minutes. One hour after a target expires it removes the staged object, every copy no row
  uses and the target's row. It first marks an unused token used, by the same conditional update a write makes, so any number of
  hosts can run it and it cannot remove a file a write is using. A host looks only at endpoints it has loaded, so after a
  restart an endpoint's old uploads wait for its first request.
- **BifrostQL's routes** (`/_upload/…`, `/_blob?s=…`) take no session. They run at most 32 uploads and
  64 downloads at once per host, and of those at most 8 and 32 for the addresses of one user of one tenant; past that the answer is `503` with
  `Retry-After`. (A download address asked for without a user id has only the host's limit.) Each may take 10 minutes (`408`), and an upload is cut off at its declared
  size. An address that is unknown, changed, used or expired is a plain `404`. A good one can also be told `400` (the body has another size; it
  does not say which was declared), `409`, `412` and `415` (another type than declared). A `503` also
  answers an upload address that no endpoint knows while one of them cannot be asked within five seconds. When the store fails or hangs the answer is a `500` or `408` that names
  nothing of it; a download that had begun is cut off, so it never passes for a whole file.
- **What `/_blob` shows in place** starts with the bytes of the type it claims; anything else is an attachment. Pictures come with
  `Content-Security-Policy: default-src 'none'; sandbox`. A PDF cannot: browsers do not open their viewer in a sandbox. Use `ATTACHMENT` if you do not
  want people's PDFs opened from your site's address.

## Virtual folder columns

`file-folder` publishes a storage prefix as a computed column, which lets a row expose the
objects filed under it:

```text
dbo.projects { file-folder: assets:JSON:local:folder=project-assets/{Id},depends=Id }
```

Each entry has four colon-separated segments: `fieldName:GraphQlType:provider:options` (a
three-segment form `fieldName:provider:options` defaults the GraphQL type to `JSON`).
Separate multiple virtual folder columns on one table with `;` and wrap the value in
backticks.

- `provider` is `local` (`file-folder-local`) or `s3` (`file-folder-s3`); both folder
  column providers are registered automatically, and `s3` also needs the `BifrostQL.Aws`
  storage provider registered (see [S3 as the backing store](#s3-as-the-backing-store)).
- `folder` is the path template rendered from the row using `{ColumnName}` placeholders
  (defaults to `fieldName` when omitted).
- `depends` lists further columns the folder depends on. The columns the `folder` template names are
  always loaded, listed or not. The folder column follows the column rules of all of them: it is
  null for a caller who gets null for one of them.
- `recursive` (boolean switch, default `false`) walks subfolders when enabled.
- Inline bucket overrides (`storage`, `bucket`, `prefix`, `region`, `endpoint`,
  `pathstyle`) override the table or `:root` `storage` bucket when present.

Query the virtual column like any other field on the table:

```graphql
query {
  projects(_primaryKey: ["42"]) {
    data {
      id
      assets
    }
  }
}
```

Entries come back as a JSON array sorted folders first, then by `Key`. Property names are
PascalCase:

```json
{
  "data": {
    "projects": {
      "data": [
        {
          "id": 42,
          "assets": [
            {
              "Name": "renders",
              "Key": "project-assets/42/renders",
              "IsFolder": true,
              "Size": null,
              "LastModified": "2026-08-17T14:20:00+00:00",
              "ContentType": null,
              "Url": "local://project-assets/42/renders"
            },
            {
              "Name": "spec.pdf",
              "Key": "project-assets/42/spec.pdf",
              "IsFolder": false,
              "Size": 245760,
              "LastModified": "2026-08-17T14:22:33+00:00",
              "ContentType": null,
              "Url": "local://project-assets/42/spec.pdf"
            }
          ]
        }
      ]
    }
  }
}
```

On the S3 provider, `Url` uses the `s3://<bucket>/<key>` form and folder entries leave
`LastModified` as `null`. On local disk, a folder that does not yet exist returns `[]`.

## Errors

Rows marked *(default GraphQL error)* carry `extensions.code` `BIFROST_EXECUTION_ERROR`.

| Condition | Code (`extensions.code`) | Message / behavior |
|---|---|---|
| Table unknown or ambiguous | *(default GraphQL error)* | `The requested table was not found.` |
| Column not found or not a file column | *(default GraphQL error)* | `Column '<column>' was not found on the requested table` or `Column '<column>' is not configured for file storage` |
| Composite `recordId` arity mismatch | *(default GraphQL error)* | `recordId '<id>' does not address a row of '<table>': its composite primary key expects <N> value(s) (<columns>) joined by '-', but received <M>.` |
| Invalid base64 in `file` | `INVALID_VALUE` (variable) or `ARGUMENTS_OF_CORRECT_TYPE` (inline literal) | `Variable '$f' is invalid. Unable to convert '<value>' to 'Upload'` for a variable; `Argument 'file' has invalid value. Expected type 'Upload', found "<value>".` for an inline literal |
| File exceeds effective `maxSize` | `FILE_TOO_LARGE` | `File size (<N> bytes) exceeds maximum allowed (<M> bytes)` |
| MIME type not in allow-list | `CONTENT_TYPE_NOT_ALLOWED` | `MIME type '<type>' is not allowed by the <storage bucket\|column> configuration. Allowed types: <list>` |
| Missing `contentType` when allow-list is set | `CONTENT_TYPE_REQUIRED` | `Content type is required by the <storage bucket\|column> configuration but was not provided.` |
| The storage provider failed during `insertWithFiles` | `FILE_STORAGE_FAILED` | `The file could not be stored, so nothing was written.` (the provider's own error is in the server log) |
| A write sets a file column to a pointer its row does not hold | `FILE_REFERENCE_NOT_ALLOWED` | `'<column>' holds a file, so it takes the file itself ('insertWithFiles' or '_fileUpload'), not a reference to a stored one. A reference is accepted only unchanged, on the row that already holds it.` |
| Bytes sent inline to a column with `upload` | `FILE_UPLOAD_TOKEN_REQUIRED` | `This file is sent before the write: ask for an upload target first.` |
| Upload token unknown, used, expired, or made for another caller, tenant, table or column | `FILE_UPLOAD_TOKEN_INVALID` | `This upload can no longer be used. Send the file again.` |
| The upload's file is not in the store, or is another size | `FILE_UPLOAD_INCOMPLETE` | `The file was not received in full. Send it again, then save.` |
| `_fileUploadTarget` by a caller with no user id | `FILE_UPLOAD_ANONYMOUS` | `Asking for an upload target needs a caller with a user id.` |
| The caller holds 100 unused targets | `FILE_UPLOAD_LIMIT` | `You have 100 uploads that no save has used. Save or wait for them to expire, then try again.` |
| The column, its provider or this host cannot make the address asked for | `FILE_TRANSFER_UNAVAILABLE` | Says which. |
| Empty `content` in `insertWithFiles` | *(default GraphQL error)* | `File content is required` |
| Record not found or not visible (`_fileUpload`, `_fileDelete`) | *(default GraphQL error)* | `Record not found or not accessible on the requested table.` (On `_fileDownload`, returns `null` when filtered out, empty or masked; throws `ACCESS_DENIED` when a policy denies the table or column.) |
| Stale `concurrencyToken` | `CONFLICT` | `The concurrency token no longer matches — the row was modified or removed since it was read. Reload and retry.` |
| Missing `concurrencyToken` on a token table | *(default GraphQL error)* | `The update must include the concurrency token column '<column>' (the version the row was read at).` |
| `concurrencyToken` supplied on a table without one | *(default GraphQL error)* | `Table '<schema>.<table>' does not use a concurrency token, so 'concurrencyToken' must not be supplied.` |
| Write diverted by approval gate | `PENDING_APPROVAL` | `Change to '<schema>.<table>' requires approval: it was submitted as a pending change (state 'pending') and is pending approval — it is not applied until approved.` |
| Non-positive `expirationMinutes` | *(default GraphQL error)* | `expirationMinutes must be a positive number of minutes; got <value>.` |
| Corrupt stored JSON pointer | *(default GraphQL error)* | `File metadata for '<table>.<column>' record '<id>' could not be parsed; …` |
| Key traversal or path outside bucket/prefix | `INVALID_STORAGE_KEY` | Local: `Storage key must not contain '..' path segments.`, `File key must be relative to the storage bucket.`, or `Storage key resolves outside the storage bucket.` S3: `S3 key must not contain parent directory traversal.` |
| Storage delete fails after pointer cleared | *(default GraphQL error)* | `The file pointer for '<table>.<column>' was cleared, but the backing object at storage key '<fileKey>' could not be deleted: it is now unreferenced residue and must be reclaimed manually.` |

## Related

- [S3-Compatible Object Storage over SQL](/BifrostQL/guides/s3/) — serving these same file
  columns to AWS CLI and rclone clients.
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/) — the checks the
  file mutations run, on the read that resolves the row and on the pipeline write.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/) — every built-in metadata
  key and the scopes model load accepts.
- [BifrostQL Configuration Reference](/BifrostQL/reference/configuration/) — `appsettings.json`
  options and metadata rule syntax.
