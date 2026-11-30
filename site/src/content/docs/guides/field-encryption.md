---
title: "Field Encryption, Key Rotation, and Blind Indexes"
description: "Rotate BifrostQL AES-256-GCM data-encryption keys with no read downtime using CryptoReEncryptionSweep, and search encrypted columns by blind index."
---

This guide covers key rotation and blind-index search for [field-level
encryption](/BifrostQL/concepts/field-encryption/). If you have not set up
encrypted columns yet, read the concept page first — this page assumes you
already have a `key-ref` with encrypted data.

Rotation is online: a rotated key-ref keeps serving reads for every existing
row while new writes move to the fresh key, and an operator-driven sweep
re-encrypts the older rows in place.

## The two kinds of rotation

| Rotation | What moves | Re-encrypt data? |
|----------|-----------|------------------|
| **Root-key** | Re-wraps every DEK under the new root key | No — field data is untouched |
| **DEK** | Mints a new data-encryption key version for a `key-ref` | Yes — via the online sweep |

Root-key rotation swaps the base secret the DEKs are wrapped with. Because
the root key only ever wraps DEKs (it never encrypts field values directly),
re-wrapping the DEKs is enough — the stored ciphertext does not change, and no
sweep is needed. BifrostQL ships no API for this. You write the procedure
against your key store: re-wrap each stored DEK under the new root, then swap
the `IRootKeyProvider` (see [compliance gaps](/BifrostQL/guides/compliance-controls/#gaps)).

The rest of this guide covers DEK rotation, where the key that encrypts
field values changes and existing rows must move to it, and blind-index
equality search across rotated keys.

## DEK rotation runbook

1. Confirm that `IRootKeyProvider` and a durable `IDataEncryptionKeyStore` (such as `FileDataEncryptionKeyStore`) are registered in DI so every DEK version survives process restarts.
2. Call `await keyManager.RotateAsync("config:pii")` from an operator-only admin endpoint or maintenance job to mint the next DEK version.
3. Verify the active version with `await keyManager.GetCurrentVersionAsync("config:pii")`. Other processes sharing the same key store detect the new version within 1 second on their next read warm-up.
4. Run `CryptoReEncryptionSweep.ReEncryptRowsAsync` in keyset-paged batches over raw ciphertext read directly from SQL. On a tenant-filtered table, run one sweep per tenant under that tenant's `userContext`. On a multi-endpoint host, pass the `endpoint` path.
5. Verify no rows remain on an older version by scanning the column directly from SQL and confirming `FieldCipher.PeekKeyVersion(envelope) == currentVersion` for every non-null value, or by re-running the sweep across the table and confirming `RowsReEncrypted == 0` on every batch.
6. Retain all prior DEK versions in `IDataEncryptionKeyStore`. Do not delete old DEK versions (see [Retaining prior DEK versions](#retaining-prior-dek-versions-and-error-behavior)).

## Key version travels with the ciphertext

Before rotation, a `key-ref` had exactly one DEK. To let a value written under an
old DEK stay decryptable after a new DEK becomes current, the key version is
embedded in the ciphertext envelope:

```text
Legacy format (pre-rotation writes):
  [format=1 (1 byte)][nonce (12 bytes)][tag (16 bytes)][ciphertext (n bytes)]

Versioned format (current writes):
  [format=2 (1 byte)][keyVersion (4 bytes, little-endian)][nonce (12 bytes)][tag (16 bytes)][ciphertext (n bytes)]
```

Text columns store the envelope as a base64 string. Call `FieldCipher.PeekKeyVersion(envelope)` on a stored value to inspect its key version (`null` for format `1`, or the integer version for format `2`).

The leading byte is the envelope format version, not the key version. Legacy
(format `1`) envelopes carry no key version and decrypt under the key-ref's
original DEK (version 1), so pre-rotation data stays readable.
Every new write uses the versioned format and stamps the current DEK version into
the four bytes after the format byte.

A read takes the key version from the envelope and decrypts with that DEK
version; it never tries candidate keys.

## Rotating a DEK

### Registering the key manager in DI

`AddBifrostQL` registers `EnvelopeKeyManager` lazily from your DI container's `IRootKeyProvider` and `IDataEncryptionKeyStore`. Register both singletons in `Program.cs`:

```csharp
using BifrostQL.Core.Crypto;

builder.Services.AddSingleton<IRootKeyProvider>(
    ConfigRootKeyProvider.FromBase64(builder.Configuration["Encryption:RootKey"]!));
builder.Services.AddSingleton<IDataEncryptionKeyStore>(
    new FileDataEncryptionKeyStore("/var/lib/bifrost/keys"));
```

BifrostQL never fabricates a root key or an in-memory key store. If either service is missing, DI resolves `EnvelopeKeyManager` as `null` and every surface fails closed:

- Writes to an encrypted column fail with `BifrostExecutionError` (`"Column '<schema>.<table>.<column>' is marked for encryption but no encryption key manager is configured; the write is refused to avoid storing plaintext."`).
- Reads redact encrypted values to `••••••` and never return raw ciphertext.
- Blind-index `_eq` and `_in` filters throw `BifrostExecutionError` with error code `ACCESS_DENIED`.

### Minting a new DEK version

BifrostQL does not ship a CLI subcommand or built-in HTTP endpoint for rotation. Trigger `RotateAsync` from your own host code (such as an operator-only admin endpoint or maintenance job) using the `EnvelopeKeyManager` resolved from DI:

```csharp
// Mint a new DEK version and make it current for new writes.
int newVersion = await keyManager.RotateAsync("config:pii");   // e.g. returns 2

int current = await keyManager.GetCurrentVersionAsync("config:pii");   // 2
byte[] v1 = await keyManager.GetDataKeyAsync("config:pii", 1);  // old DEK — still resolvable
byte[] v2 = await keyManager.GetDataKeyAsync("config:pii", 2);  // new DEK
```

After `RotateAsync`:

- New writes encrypt under the new version and stamp it into the envelope.
- Every prior version stays durably resolvable so already-written rows keep
  decrypting. Store multiple DEK versions in a durable
  `IDataEncryptionKeyStore` (e.g. `FileDataEncryptionKeyStore`) so they survive a
  restart and the whole sweep.
- The blind-index key does not change. It is HKDF-derived from version 1, so
  equality-search hashes stay stable across rotation and rows written under
  different DEK versions still hash-match.

`RotateAsync` is safe under a concurrent race: two rotations that compute the same
next version converge on one persisted DEK (first-writer-wins in the store),
never two divergent keys.

### Retaining prior DEK versions and error behavior

Do not delete prior DEK versions from `IDataEncryptionKeyStore`:

- Version 1 (the bare `key-ref` slot) must remain stored permanently for any column using a blind index, because the blind-index key is derived from version 1.
- Intermediate versions (`2` through `current - 1`) must remain stored so the sequence stays contiguous. `GetCurrentVersionAsync` probes upward from version 1 and stops at the first missing slot, so deleting version 2 when version 3 exists causes a restarted process to stop at version 1, fail to warm version 3, and redact version-3 reads.

Key-resolution exceptions to handle in operator jobs:

- `ArgumentOutOfRangeException`: thrown by `GetDataKeyAsync(keyRef, version)` when `version < 1`.
- `ArgumentException`: thrown when `keyRef` is blank or collides with another key-ref's version slot (for example `config:piiv2`).
- `CryptographicException`: thrown when a wrapped DEK is corrupt, cannot be unwrapped under the current `IRootKeyProvider`, or was not persisted by `IDataEncryptionKeyStore`, or when `FieldCipher.Decrypt` encounters a mismatched key, tampered ciphertext/AAD, or unencrypted plaintext.
- `InvalidOperationException`: thrown by `GetCachedBlindIndexKey` if `WarmAsync` / `PrepareAsync` was not called before a synchronous query rewrite.

On the GraphQL and intent read paths, `CryptoReadProjector` catches decryption and missing-version failures (including the up-to-1-second `VersionProbeInterval` window after another process rotates), logs once per column per read, and returns `••••••`.

## The online re-encryption sweep

Rotation alone leaves older rows readable but still on the old key. The
`CryptoReEncryptionSweep` moves them onto the current version. It is library
code an operator drives — no hosted service or production code path calls it,
so you supply the job runner that selects rows and invokes it.

### Method signature and result counters

```csharp
public Task<CryptoSweepResult> ReEncryptRowsAsync(
    IDbTable table,
    IEnumerable<IReadOnlyDictionary<string, object?>> rows,
    IDictionary<string, object?>? userContext = null,
    string? endpoint = null,
    CancellationToken cancellationToken = default)
```

On a single-endpoint host, `endpoint` can be `null`. On a multi-endpoint host, you must pass the registered endpoint path (for example `"/graphql"`); omitting it throws `BifrostExecutionError` (`"Multiple BifrostQL endpoints are registered; the intent's Endpoint is required."`).

| `CryptoSweepResult` property | Meaning |
|---|---|
| `RowsScanned` | Total rows examined from `rows`. |
| `RowsReEncrypted` | Rows with at least one stale encrypted value that were sent to `IMutationIntentExecutor` for re-encryption. |
| `RowsAffected` | Rows actually updated in the database (summed from `MutationIntentResult.AffectedRows`). Lower than `RowsReEncrypted` when a tenant/policy scope narrowed a write to zero rows or when another write updated the stored ciphertext after your SQL read. |

### Reading raw ciphertext and running a batched sweep

Read the sweep input rows directly from SQL using `IDbConnFactory.GetConnection()` (or your own database connection). Do not read rows through GraphQL or `IQueryIntentExecutor`: both pass encrypted columns through `CryptoReadProjector`, returning decrypted plaintext or masked text rather than the stored ciphertext envelope, and `FieldCipher.PeekKeyVersion` throws on non-envelope strings.

```csharp
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Crypto;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using GraphQL;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

static async Task SweepCustomersAsync(
    IServiceProvider services,
    ILogger logger,
    string? tenantId = null,
    string? endpoint = null,
    int batchSize = 500,
    CancellationToken ct = default)
{
    var keyManager = services.GetService<EnvelopeKeyManager>()
        ?? throw new InvalidOperationException(
            "Register IRootKeyProvider and IDataEncryptionKeyStore before running the sweep.");
    var writer = services.GetRequiredService<IMutationIntentExecutor>();
    var endpoints = services.GetRequiredService<PathCache<Inputs>>();

    var inputs = endpoint is null
        ? await endpoints.GetFirstValueAsync()
            ?? throw new InvalidOperationException("No BifrostQL endpoints are registered.")
        : await endpoints.GetValueAsync(endpoint.ToLowerInvariant());

    var model = (IDbModel)inputs["model"]!;
    var connFactory = (IDbConnFactory)inputs["connFactory"]!;
    var dialect = connFactory.Dialect;
    var table = model.GetTableFromDbName("dbo", "customers");

    // On a tenant-filtered table, pass the tenant claim so the mutation pipeline
    // scopes every update to this tenant. Omit tenantId for non-tenant tables.
    var userContext = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
    if (tenantId is not null)
        userContext[MetadataKeys.Auth.DefaultTenantContextKey] = tenantId;

    var sweep = new CryptoReEncryptionSweep(writer, keyManager);
    var tableRef = dialect.TableReference(table.TableSchema, table.DbName);
    var idCol = dialect.EscapeIdentifier("customer_id");
    var ssnCol = dialect.EscapeIdentifier("ssn");
    var pageSuffix = dialect.Pagination(new[] { idCol }, offset: null, limit: batchSize);

    object? afterId = null;
    int totalScanned = 0, totalReEncrypted = 0, totalAffected = 0;

    await using var conn = connFactory.GetConnection();
    await conn.OpenAsync(ct);

    while (true)
    {
        var batch = new List<IReadOnlyDictionary<string, object?>>(batchSize);
        await using (var cmd = conn.CreateCommand())
        {
            var conditions = new List<string>();
            if (tenantId is not null)
                conditions.Add($"{dialect.EscapeIdentifier("tenant_id")} = @tenantId");
            if (afterId is not null)
                conditions.Add($"{idCol} > @afterId");

            var where = conditions.Count > 0 ? " WHERE " + string.Join(" AND ", conditions) : string.Empty;
            cmd.CommandText = $"SELECT {idCol}, {ssnCol} FROM {tableRef}{where}{pageSuffix}";

            if (tenantId is not null)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = "@tenantId";
                p.Value = tenantId;
                cmd.Parameters.Add(p);
            }
            if (afterId is not null)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = "@afterId";
                p.Value = afterId;
                cmd.Parameters.Add(p);
            }

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                batch.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["customer_id"] = reader.GetValue(0),
                    ["ssn"] = await reader.IsDBNullAsync(1, ct) ? null : reader.GetString(1),
                });
            }
        }

        if (batch.Count == 0)
            break;

        afterId = batch[^1]["customer_id"];

        CryptoSweepResult result = await sweep.ReEncryptRowsAsync(
            table,
            batch,
            userContext,
            endpoint: endpoint,
            cancellationToken: ct);

        totalScanned += result.RowsScanned;
        totalReEncrypted += result.RowsReEncrypted;
        totalAffected += result.RowsAffected;

        logger.LogInformation(
            "Batch complete: scanned={Scanned} reEncrypted={ReEncrypted} affected={Affected}",
            result.RowsScanned, result.RowsReEncrypted, result.RowsAffected);

        if (batch.Count < batchSize)
            break;
    }

    logger.LogInformation(
        "Sweep finished: scanned={Scanned} reEncrypted={ReEncrypted} affected={Affected}",
        totalScanned, totalReEncrypted, totalAffected);
}
```

Sample output from a sweep over 642 rows where two rows were updated concurrently after the SQL read:

```text
Batch complete: scanned=500 reEncrypted=500 affected=498
Batch complete: scanned=142 reEncrypted=142 affected=142
Sweep finished: scanned=642 reEncrypted=642 affected=640
```

If `totalAffected < totalReEncrypted`, run the sweep again over a fresh read to pick up any row still on an older version.

For each row, the sweep:

1. Reads the stored ciphertext of each encrypted column and its embedded key
   version. A value already on the current version, or `NULL`, is left untouched
   — so the sweep is idempotent and safe to re-run over a half-swept table.
2. Decrypts the stale value version-directed (resolving the old DEK version
   named in the envelope).
3. Issues an Update through `IMutationIntentExecutor` carrying only the row's
   positional primary key plus the decrypted plaintext. The
   `EncryptOnWriteMutationTransformer` in the pipeline re-encrypts that plaintext
   under the current version. The update matches only while the column still
   holds the ciphertext step 1 read: a value someone wrote after your read is left
   alone (it counts in `RowsReEncrypted` but not in `RowsAffected`) rather than being
   overwritten with the old plaintext. Re-run the sweep over a fresh read to pick up
   any such row that is still on an old key.

The sweep has no batching, cursor, or checkpoint of its own: the caller
hands it the rows as an `IEnumerable`, and "resumable" means idempotent — a
re-run is safe, but nothing tracks progress for you. For a large table, select
and feed the rows in batches yourself.

### Failure handling mid-batch

Each stale row's update runs in its own `TableMutationPipeline` transaction, and `ReEncryptRowsAsync` does not catch per-row exceptions. If a row throws mid-batch (for example due to a missing primary-key column, a `CryptographicException` on malformed ciphertext, a database error, or cancellation), every row updated before the failure remains committed under the new DEK version, the failing row's transaction rolls back, and remaining rows in that batch are not processed. After resolving the failure, re-run the sweep; rows already on the current version are skipped automatically.

### Security properties of the sweep

- The re-encryption write goes through `TableMutationPipeline` like any other
  write, so tenant scoping, soft-delete, audit, and concurrency checks apply.
- The sweep supplies only the primary key, the new value, and the ciphertext it
  read. The ciphertext only narrows the update (it is ANDed onto the pipeline's
  own predicate); the sweep cannot widen it. The pipeline narrows the update
  from the supplied `userContext`, so an out-of-scope row matches zero rows. Run
  with no tenant context on a tenant-filtered table and the sweep re-encrypts
  nothing (fail-closed), never a global cross-tenant rewrite. To sweep a
  tenant-scoped table, run it per tenant under that tenant's context.
- `RowsAffected` comes from `MutationIntentResult.AffectedRows`, not from the
  update's return value (which is the primary key on a single-key table). A
  write that matches zero rows adds nothing to `RowsAffected`.

### Reads during the sweep

A half-re-encrypted table — some rows on the new DEK, some still on the old —
serves reads for both throughout. Each value carries its own key version, so the
read path resolves the right DEK per row. Ciphertext is never returned as
plaintext at any point in the rollout.

## What a denied role sees through a rotation

Rotation changes nothing about masking or the no-oracle guarantees. A caller
without the column's `unmask-role` (and not the model's `policy-admin-role`):

- Sees the masked value (`redact`, `last4`, or `email`) — never the plaintext
  and never the raw ciphertext, before, during, or after rotation.
- Cannot sort or aggregate on an encrypted column, and can filter it only by
  equality. `_eq` and `_in` are rewritten onto the column's blind index (see
  below); every other predicate is rejected. Filterability is identical for
  permitted and denied roles, so the rewrite reveals nothing about a row.
- Cannot observe the key version. The key version lives inside the ciphertext,
  which a denied role never receives (it gets the mask). Rotation does not change
  timing, error behavior, or filterability for a denied caller, so it opens no new
  side channel to distinguish an old-key row from a new-key row.

## Searching an encrypted column

Declare a blind index next to the encrypted column to make equality search work:

```text
dbo.customers.ssn {
  encrypt: aes-256-gcm;
  key-ref: kms:pii;
  mask: last4;
  unmask-role: compliance;
  blind-index: ssn_bidx
}
```

`blind-index` names a real column on the same table; model loading rejects a name that does
not exist, and rejects a NOT NULL blind-index column whose encrypted source is nullable (a
write that leaves the source NULL computes no token, so the insert could never satisfy the
constraint). The convention across the examples and tests is `<column>_bidx`.

The blind-index column is server-derived and not client-visible in either direction:

- **Writes**: it is omitted from every mutation input type, and the write path rejects a
  direct value for it — a client-supplied token would desync the index from the ciphertext
  or plant a forged one. Keep the column nullable and let the transformer maintain it.
- **Reads**: it is hidden from the GraphQL types, sort enums, and filter inputs, omitted
  from every schema/catalog listing (pgwire, MCP, and the other adapters share one
  projection), and the query path rejects selecting, filtering, sorting, or aggregating it
  directly. The token is a deterministic HMAC — readable tokens would let a caller
  correlate equal hidden values across the rows they can see. The server's own equality
  rewrite is the only sanctioned reference and continues to work.

A policy `read-deny` on the encrypted source column also denies `_eq`/`_in` on it:
the equality rewrite records the original column for the read guards, so routing the
predicate through the blind index cannot bypass a column-level read denial.

On write, the encrypt transformer stores the ciphertext in `ssn` and an HMAC-SHA-256 token
in `ssn_bidx`. On read, the query transformer rewrites the predicate before the column
guards run:

```graphql
{
  customers(filter: { ssn: { _eq: "123-45-6789" } }) {
    data { customerId ssn }
  }
}
```

A caller holding `unmask-role: compliance` (or `policy-admin-role`) receives the decrypted value:

```json
{
  "data": {
    "customers": {
      "data": [
        { "customerId": 1, "ssn": "123-45-6789" }
      ]
    }
  }
}
```

A caller without that role still gets the matching row through the blind index, with `ssn` masked under `mask: last4`:

```json
{
  "data": {
    "customers": {
      "data": [
        { "customerId": 1, "ssn": "••••6789" }
      ]
    }
  }
}
```

The generated SQL compares `ssn_bidx` against the token for that plaintext. The
ciphertext column never appears in the WHERE clause.

| Operator | Behavior |
|---|---|
| `_eq` with a value | Rewritten onto the blind-index column |
| `_in` | Every element tokenized, rewritten onto the blind-index column |
| `_eq: null` | Rejected (`ACCESS_DENIED`) — not rewritten onto the blind index, so the encrypted-column read guard rejects it |
| Everything else | Rejected: `_neq`, `_gt`, `_lt`, `_contains`, `_between`, and the rest |

Sorting and aggregating on an encrypted column stay rejected. An encrypted column with no
`blind-index` sibling rejects `_eq` too, so a partially configured table gives no partial
oracle. When the key manager or `key-ref` is missing, the rewrite refuses the query rather
than emitting a raw predicate.

Two properties follow from the key derivation:

- The blind-index key is HKDF-derived from the version-1 DEK with its own label, so it is
  a distinct key from the one that encrypts the value.
- It is pinned to version 1, so rotation never invalidates a blind index. Rows written
  under any DEK version still match the same search token.

Tokens are computed from the value as written, with no case or whitespace normalization.
Normalize on the way in when you want case-insensitive matching.

## Ciphertext storage across databases

The envelope is a random nonce, tag, and ciphertext plus the embedded key
version. The encrypt transformer writes it as base64 text, and the read path
decrypts that text, so declare encrypted columns with a text type (SQL Server
`NVARCHAR`, Postgres `TEXT`, MySQL `VARCHAR`, SQLite `TEXT`) sized for the base64
output as [Field-Level Encryption](/BifrostQL/concepts/field-encryption/) shows.
Binary column types (`VARBINARY`, `BYTEA`, `BLOB`) are not supported for encrypted
columns written through BifrostQL. A `pattern` / `min-length` validator on an encrypted column
checks the plaintext: the encrypt transformer runs the column's declared rules before
it encrypts the value.

## Related

- [Field-Level Encryption](/BifrostQL/concepts/field-encryption/) — key hierarchy, AES-256-GCM cell binding (AAD), masking modes, and migrating existing plaintext rows.
- [Compliance Controls](/BifrostQL/guides/compliance-controls/) — HIPAA, SOX, and PCI DSS control mapping and gaps (including root-key rotation).
- [Data Retention and Right to Erasure](/BifrostQL/guides/retention/) — pipeline-routed, per-tenant background sweeps and history tombstoning.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/) — full list of column, table, and model metadata keys accepted at model load.
- [Extending the Pipeline with C# Hooks](/BifrostQL/guides/extensibility/) — custom filter transformers, mutation transformers, and query observers.
