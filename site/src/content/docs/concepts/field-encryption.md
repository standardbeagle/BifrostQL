---
title: "AES-256-GCM Column Encryption and Blind Indexes"
description: "Encrypt SQL columns at rest with BifrostQL AES-256-GCM envelope encryption, role-based unmasking and masking, and HMAC blind-index equality search."
---

Database column encryption at rest lets BifrostQL protect sensitive columns and
reveal them only to authorized roles, masking or redacting the value for everyone
else.

## Key hierarchy (envelope encryption)

Encryption uses a two-level key hierarchy so keys can rotate without re-encrypting
data:

```
root key (KMS or config)      ← wraps DEKs; never encrypts field data directly
   └─ data-encryption key (DEK, one per key-ref)   ← encrypts field values
        └─ blind-index key (HKDF-derived from the DEK)   ← keyed hash for search
```

- The **root key** is 32 bytes, supplied by an `IRootKeyProvider`
  (`ConfigRootKeyProvider` reads a base64 secret injected at deploy; a custom
  implementation can back onto a KMS or HSM). It only ever wraps (encrypts) DEKs.
- A **DEK** is a random 32-byte key, generated on first use of a `key-ref`,
  stored **wrapped** (AES-256-GCM, with the key-ref bound as AAD) so the plaintext
  DEK never touches disk. Rotating the root key re-wraps DEKs; it does not touch
  the encrypted data.
- The **blind-index key** is HKDF-SHA-256-derived from the DEK, so the
  deterministic search key is separate from the key that encrypts the data.

## Algorithm

Field values are encrypted with **AES-256-GCM** (authenticated encryption). Each
value gets a fresh random 12-byte nonce, so equal plaintexts produce different
ciphertext — there is no equality oracle in the stored ciphertext.

### Cell binding (AAD)

GCM authenticates *Additional Authenticated Data* without encrypting it. Each
field's AAD binds the ciphertext to its **column** (length-prefixed
`schema`, `table`, `column`). Because the AAD is authenticated, a ciphertext
cannot be relocated to another column or table — decryption fails — closing
the "paste an admin's encrypted SSN into another column" attack.

The binding is column-scoped, not per-row: the primary key is not known at
encrypt time for a database-generated key (encryption runs before the INSERT that
mints the id), so binding to it would make write and read asymmetric.

The stored envelope is a base64 string whose leading byte is the envelope format
byte (not the key version):

| Format byte | Layout (before base64) | Raw overhead | Used for |
|---|---|---|---|
| `1` (`FormatLegacy`) | `[1][nonce:12][tag:16][ciphertext:n]` | 29 bytes + UTF-8 plaintext | Pre-rotation rows; decrypts under DEK version 1 |
| `2` (`FormatVersioned`) | `[2][keyVersion:4 LE][nonce:12][tag:16][ciphertext:n]` | 33 bytes + UTF-8 plaintext | All new writes; embeds the 4-byte little-endian DEK version |

All new writes produce format `2`, and readers accept both formats by inspecting
the format byte first. Because the format byte, key version, nonce (IV), and tag
travel with the ciphertext in one column, no separate IV or version columns are
needed. Size the database text column for the base64 output: `4 * ceil((n + 33) / 3)`
characters for an `n`-byte UTF-8 plaintext (for example, an 11-byte SSN encodes
to 60 characters).

## Encrypting on write

Encryption happens in a mutation transformer (priority 40, security band): it runs
after tenant/policy pinning and before soft-delete, so plaintext is confined to
the security band and every downstream transformer and the SQL layer see only
ciphertext. On INSERT/UPDATE it replaces each marked column's plaintext with the
envelope and fills the `blind-index` sibling column.

If a column is marked `encrypt` but no key manager is configured, the write is
**refused** (fail-closed) rather than storing plaintext. Wire the key manager by
registering an `IRootKeyProvider` (e.g. `ConfigRootKeyProvider`) and an
`IDataEncryptionKeyStore` in DI; BifrostQL composes the `EnvelopeKeyManager` from
them.

Generate a 32-byte base64 root key and store it in your secret manager or
environment:

```bash
openssl rand -base64 32
```

Register the root-key provider and a durable DEK store in `Program.cs`:

```csharp
using BifrostQL.Core.Crypto;

builder.Services.AddSingleton<IRootKeyProvider>(
    ConfigRootKeyProvider.FromBase64(builder.Configuration["Encryption:RootKey"]!));
builder.Services.AddSingleton<IDataEncryptionKeyStore>(
    new FileDataEncryptionKeyStore("/var/lib/bifrost/keys"));
```

`IDataEncryptionKeyStore` is asynchronous (`LoadAsync` / `StoreAsync`), so a store
backed by a table or a KMS awaits its round trip instead of blocking a request thread.
A read request loads the DEK versions it needs before it projects rows, then decrypts
each row from the in-process cache. A DEK version that another process minted is
picked up within about a second;
until then, a value written under it reads as redacted.

:::danger
The `InMemoryDataEncryptionKeyStore` loses its wrapped DEKs on restart, which makes
all data encrypted under them **permanently unreadable**. Use it only for tests or
throwaway dev. Production must register a durable `IDataEncryptionKeyStore` (such
as `FileDataEncryptionKeyStore`, or a custom store backed by a database table or
KMS). BifrostQL does not auto-register an in-memory store.
:::

Encryption runs early (priority 40) and server-side validation runs late (199), so the
encrypt transformer checks an encrypted column's declared rules (`required`, `pattern`,
`min-length`/`max-length`, `min`/`max`/`step`, `input-type`) against the plaintext the
caller sent, before it encrypts it. The `server-validation` opt-outs apply as usual.
The late validator then skips those declared rules for the column, because it only sees
the ciphertext. A custom `IMutationTransformer` that runs after priority 40 still sees
ciphertext.

## Reading: decrypt or mask

On read, a caller holding the column's `unmask-role` (or the model's `policy-admin-role`) receives
the decrypted plaintext; every other caller receives the masked value per the
column's `mask` mode (`redact`, `last4`, `email`). The raw ciphertext is never
returned — if decryption is impossible (no key manager, wrong key, tampered value)
the projector redacts, so a misconfiguration hides the value rather than leaking
ciphertext. `last4`/`email` masking decrypts server-side to derive the masked form;
only the masked value leaves the process.

`NULL` values always return `null` regardless of role or mask mode. Decrypt
failures return `••••••` and log a warning once per column per read.

| Mask mode | Sample plaintext | Returned value | Edge cases |
|---|---|---|---|
| `redact` (default) | `123-45-6789` | `••••••` | Fixed six-bullet token; does not decrypt |
| `last4` | `123-45-6789` | `••••6789` | Values of 4 characters or fewer (e.g. `1234`) return `••••••` so short plaintexts are not exposed in full |
| `email` | `ann@example.com` | `a••••@example.com` | Values with no `@` after the first character return `••••••` |

Given a `customers` table with `ssn` configured with `mask: last4` and
`unmask-role: compliance`:

```graphql
query {
  customers {
    data {
      id
      ssn
    }
  }
}
```

A caller holding the `compliance` role (or `policy-admin-role`) receives the
plaintext:

```json
{
  "data": {
    "customers": {
      "data": [
        { "id": 1, "ssn": "123-45-6789" }
      ]
    }
  }
}
```

A caller without that role receives the masked value:

```json
{
  "data": {
    "customers": {
      "data": [
        { "id": 1, "ssn": "••••6789" }
      ]
    }
  }
}
```

## No plaintext oracle

An encrypted column may be **selected** for output (it is decrypted or masked as
above) but the ciphertext itself is never usable as a predicate. A
non-deterministic ciphertext used in a WHERE clause would be either useless or an
information oracle — a filter that changes the result set leaks whether a guessed
value matches. Sorts and aggregates on an encrypted column are therefore rejected,
and so is any filter that a blind index cannot serve.

## Searching encrypted columns

Equality search runs through a **blind index**: a sibling column holding a
deterministic keyed hash (HMAC-SHA-256 under the blind-index key) of the
plaintext. The hash is one-way, so the sibling column never exposes plaintext.
Because equal plaintexts in the same column produce the same hash, anyone with
direct database access to the table can observe equality and frequency across
rows. Folding `(schema, table, column)` into the HKDF derivation gives each
column its own index key, preventing cross-column correlation even when two
columns share a `key-ref`.

When a filter names an encrypted column that
declares a `blind-index` sibling, BifrostQL rewrites the predicate onto the
sibling column before the query runs, hashing each supplied value with the same
derivation used on write. The rewrite walks nested `and` / `or` groups and joined
single-link filters, so a blind-index equality works wherever a normal filter does.
Tokens are computed from the value as written, with no case or whitespace
normalization.

Blind-index shadow columns are hidden from GraphQL object types, filter inputs,
sort enums, and mutation inputs. Programmatic or adapter calls that select,
filter, sort, aggregate, or write a blind-index column directly are rejected
(direct reads and filters fail with `ACCESS_DENIED`). A `policy-read-deny` on the
encrypted source column also blocks routed `_eq` and `_in` filters.

The blind-index token is a 64-character lowercase hex string (`HMAC-SHA-256`).
Define the sibling column as `CHAR(64)` or `VARCHAR(64)` (nullable when the
encrypted column is nullable) and index it for lookups:

```sql
CREATE TABLE dbo.customers (
    id INT PRIMARY KEY,
    ssn NVARCHAR(256) NULL,
    ssn_bidx CHAR(64) NULL
);

CREATE INDEX IX_customers_ssn_bidx ON dbo.customers (ssn_bidx);
```

Two operators are routed:

| Operator | Behavior |
|---|---|
| `_eq` (non-null value) | Rewritten to `_eq` on the blind-index column. |
| `_in` | Rewritten to `_in` on the blind-index column, one token per value. |

```graphql
query {
  customers(filter: { ssn: { _eq: "123-45-6789" } }) {
    data {
      id
      ssn
    }
  }
}
```

Everything else is refused. `_contains`, ranges, `_eq: null`, sorts, aggregates,
an encrypted column with no `blind-index` sibling, and a configuration whose key
manager or `key-ref` is missing all fail closed with an `ACCESS_DENIED` error
rather than falling through to the raw column.

For example, a `_contains` filter on `ssn`:

```graphql
query {
  customers(filter: { ssn: { _contains: "6789" } }) {
    data {
      id
      ssn
    }
  }
}
```

returns:

```json
{
  "errors": [
    {
      "message": "A requested column may not be used in a filter, sort, or aggregate.",
      "extensions": {
        "code": "ACCESS_DENIED"
      }
    }
  ]
}
```

## Metadata

Configure encryption at the column level:

```text
dbo.customers.ssn {
  encrypt: aes-256-gcm;
  key-ref: config:pii;
  mask: last4;
  unmask-role: compliance;
  blind-index: ssn_bidx
}
```

| Key | Meaning |
|-----|---------|
| `encrypt` | Algorithm; enables encryption. The only supported value is `aes-256-gcm`. |
| `key-ref` | Which DEK, as `provider:id` (`config:pii`; `kms:` is accepted by validation for custom `IRootKeyProvider` implementations). Required. The id must not end in `v` followed by a number of 2 or more (`config:piiv2`): DEK version 2 of `config:pii` is stored under that name, so the two would share a key. |
| `mask` | What non-unmask-role callers see: `redact` (default), `last4`, `email`. |
| `unmask-role` | Role that may read plaintext. Absent ⇒ only the model's `policy-admin-role`, and nobody when the model names none. |
| `blind-index` | Sibling column holding the deterministic 64-character hex hash for equality search. Must exist on the same table and must be nullable when the encrypted source column is nullable. |

Misconfiguration fails fast at model load: an unsupported algorithm, a missing or
malformed `key-ref` (or one that is another key-ref's version slot), an unknown
`mask` mode, a `blind-index` naming a non-existent column, a `NOT NULL`
`blind-index` column whose encrypted source is nullable, or any encryption key
set on a column without `encrypt`.

## Key rotation

- **Root key rotation** re-wraps each DEK under the new root key — no field data is
  touched.
- **DEK rotation** re-encrypts the affected columns (read with the old DEK, write
  with the new). The versioned ciphertext envelope carries its key version, so old
  and new DEKs serve reads side by side for the length of the rollout.

For the rotation procedure and the online re-encryption sweep, see
[rotating field-encryption keys](/BifrostQL/guides/field-encryption/).

### Migrating existing plaintext rows

If you enable `encrypt` on a column that already holds plaintext rows, reads
redact those rows (`••••••`) and log a warning because the stored text is not a
valid ciphertext envelope. `CryptoReEncryptionSweep` only re-encrypts values
already stored in a format `1` or format `2` envelope and throws on unencrypted
plaintext. To migrate existing data, read the plaintext rows directly (before
enabling `encrypt` or outside the BifrostQL read path) and write each row back
through GraphQL or `IMutationIntentExecutor` with encryption enabled so
`EncryptOnWriteMutationTransformer` writes the ciphertext envelope and
blind-index token.

## Current limits

- **No built-in KMS provider.** `ConfigRootKeyProvider` is the only shipped
  `IRootKeyProvider`. `kms:` is accepted by `key-ref` validation, but backing
  onto a KMS or HSM requires a custom `IRootKeyProvider` (and, if needed, a
  custom `IDataEncryptionKeyStore`).
- **Column-scoped AAD only.** Ciphertext is authenticated against
  `(schema, table, column)` rather than the row primary key.
- **Equality search only.** Blind-index routing supports only non-null `_eq` and
  `_in` on exact values; substring, prefix, range, `_eq: null`, sort, and
  aggregate queries on encrypted columns are rejected.
- **No built-in root-key rotation API.** `EnvelopeKeyManager.RotateAsync` rotates
  DEKs only; re-wrapping stored DEKs under a new root key is implemented directly
  against your `IDataEncryptionKeyStore`.
