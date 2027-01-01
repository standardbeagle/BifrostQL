---
title: "Build a Custom BifrostQL Protocol Adapter in .NET"
description: "Build a custom non-GraphQL front door for BifrostQL with IProtocolAdapter, intent executors, Kestrel TCP hosting, and the conformance test kit."
---

Say your warehouse runs barcode scanners over a plain line protocol, or you have an old service with its own wire format. Either way, it needs rows from SQL Server, and you want the same tenant filters, column policies, and mutation rules GraphQL already enforces.

A custom protocol adapter lets you plug that wire into BifrostQL while sending every read, write, and caller identity through the shared pipeline. If your client already speaks [Postgres](/BifrostQL/guides/pgwire/), [Redis](/BifrostQL/guides/resp/), [LDAP](/BifrostQL/guides/ldap/), [gRPC](/BifrostQL/guides/grpc/), [OData](/BifrostQL/guides/odata/), [S3](/BifrostQL/guides/s3/), [MCP](/BifrostQL/guides/mcp-server/), or feeds, save yourself the build and use that shipped door instead. You can see how those doors fit together in [Protocol Adapters: One Shared Query Pipeline](/BifrostQL/concepts/protocol-adapters/).

Your adapter stays focused: it owns only its wire and codec. Reads go through `IQueryIntentExecutor`, writes go through `IMutationIntentExecutor`, and login identity goes through `IBifrostAuthContextFactory`. Instead of building GraphQL text, your door hands the engine an intent, which is a structured request carrying the table, columns, filter, and identity. Keep `SqlExecutionManager`, `DbConnection`, and raw SQL text out of your adapter, and make that boundary a hard rule in code review.

## Build a warehouse scanner adapter

Let's build a small TCP door for those warehouse scanners. We'll use the SQL Server [shop database](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql), where `orders` holds five rows: orders 1, 3, and 4 belong to `west`, and orders 2 and 5 belong to `east`. Each scanner belongs to one region, sends its key on the first line, and then sends one order ID per line.

Start from the [quickstart](/BifrostQL/getting-started/) host, which already references `BifrostQL.Server` and your dialect package (`BifrostQL.SqlServer` here) with implicit usings. We'll add three files to it; everything below was verified on .NET 10.

Every adapter implements `IProtocolAdapter` in `BifrostQL.Server`, so let's look at that contract first:

```csharp
public interface IProtocolAdapter
{
    /// Begins accepting protocol requests. Called once by the host during
    /// startup; a thrown exception aborts host startup.
    Task StartAsync(CancellationToken cancellationToken);

    /// Stops accepting protocol requests and drains in-flight work. Called
    /// once by the host during graceful shutdown.
    Task StopAsync(CancellationToken cancellationToken);
}
```

BifrostQL registers each adapter as a DI singleton inside its own `IHostedService`, so constructor injection works and the host drives startup and shutdown for you. Notice there's no `HttpContext` parameter here, because identity arrives on your wire. If a bind, certificate, or dependency check fails in `StartAsync`, let it throw so host startup stops cleanly instead of leaving a dead port behind.

### Write the adapter

First, we need the bridge between your wire and BifrostQL. Add `MinimalProtocolAdapter.cs` to turn each login into a BifrostQL identity and run query and mutation intents:

```csharp
using System.Security.Claims;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

public sealed class MinimalProtocolAdapter : IProtocolAdapter
{
    private readonly IQueryIntentExecutor _queries;
    private readonly IMutationIntentExecutor _mutations;
    private readonly IBifrostAuthContextFactory _authFactory;
    private readonly IServiceProvider _services;
    private volatile bool _running;

    public MinimalProtocolAdapter(
        IQueryIntentExecutor queries,
        IMutationIntentExecutor mutations,
        IBifrostAuthContextFactory authFactory,
        IServiceProvider services)
    {
        _queries = queries;
        _mutations = mutations;
        _authFactory = authFactory;
        _services = services;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _running = true;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _running = false;
        return Task.CompletedTask;
    }

    public async Task<QueryIntentResult> ReadAsync(
        string? schema,
        string tableName,
        IReadOnlyList<string> columns,
        IReadOnlyDictionary<string, object?>? filter,
        ClaimsPrincipal? principal,
        string? endpoint = null,
        CancellationToken cancellationToken = default)
    {
        if (!_running)
            throw new InvalidOperationException("Adapter is not running.");

        var userContext = await ProjectIdentityAsync(principal, cancellationToken);
        var model = await _queries.GetModelAsync(endpoint, userContext);

        IDbTable? table;
        var found = schema is not null
            ? model.TryGetTableFromDbName(schema, tableName, out table)
            : model.TryGetTableFromDbName(tableName, out table);
        if (!found || table is null)
            throw BifrostErrorSink.LookupMiss(
                "The requested table was not found.",
                $"Table lookup miss: '{schema}.{tableName}'.",
                nameof(MinimalProtocolAdapter));

        var query = new GqlObjectQuery
        {
            DbTable = table,
            SchemaName = table.TableSchema,
            TableName = table.DbName,
            GraphQlName = table.GraphQlName,
            Path = table.GraphQlName,
        };
        foreach (var column in columns)
            query.ScalarColumns.Add(new GqlObjectColumn(column));
        if (filter is not null)
            query.Filter = TableFilter.FromObject(
                filter.ToDictionary(kv => kv.Key, kv => kv.Value), table);

        return await _queries.ExecuteAsync(new QueryIntent
        {
            Query = query,
            UserContext = userContext,
            Endpoint = endpoint,
        }, cancellationToken);
    }

    public async Task<MutationIntentResult> WriteAsync(
        string table,
        MutationIntentAction action,
        IReadOnlyDictionary<string, object?> data,
        IReadOnlyList<object?>? primaryKey,
        ClaimsPrincipal? principal,
        string? endpoint = null,
        CancellationToken cancellationToken = default)
    {
        if (!_running)
            throw new InvalidOperationException("Adapter is not running.");

        var userContext = await ProjectIdentityAsync(principal, cancellationToken);
        return await _mutations.ExecuteAsync(new MutationIntent
        {
            Table = table,
            Action = action,
            Data = data,
            PrimaryKey = primaryKey,
            UserContext = userContext,
            Endpoint = endpoint,
        }, cancellationToken);
    }

    private async Task<IDictionary<string, object?>> ProjectIdentityAsync(
        ClaimsPrincipal? principal,
        CancellationToken cancellationToken)
    {
        await using var scope = _services.CreateAsyncScope();
        var carrier = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        if (principal is not null)
            carrier.User = principal;
        return await _authFactory.CreateUserContextAsync(
            carrier, scope.ServiceProvider, cancellationToken);
    }
}
```

One catch to watch for: passing a `null` principal produces an empty context. Tenant transformers refuse an empty context on tenant-filtered tables like `orders`, yet tables without tenant or identity rules (such as `customers`) stay readable. Unless anonymous reads are intentional, a real door has to reject unauthenticated callers itself. We'll do that next in `ScannerConnectionHandler`, before `ReadAsync` ever runs.

### Add the scanner connection handler

Now let's write the TCP side that talks to the scanners. Add `ScannerConnectionHandler.cs` to read line-delimited TCP traffic, verify scanner keys against SHA-256 hashes in configuration, enforce connection and timeout bounds, and call `MinimalProtocolAdapter`:

```csharp
using System.Buffers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Resolvers;
using Microsoft.AspNetCore.Connections;

// The wire: the first line is the scanner's key, every later line an order number.
// Each line gets one line back.
public sealed class ScannerConnectionHandler(
    MinimalProtocolAdapter adapter,
    IConfiguration configuration,
    ILogger<ScannerConnectionHandler> logger) : ConnectionHandler
{
    private const int MaxConnections = 100;
    private const int MaxLineBytes = 256;
    private static readonly TimeSpan LoginDeadline = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _slots = new(MaxConnections);

    public override async Task OnConnectedAsync(ConnectionContext connection)
    {
        if (!_slots.Wait(0))
            return; // over the cap: closed before a byte is read
        try
        {
            // One deadline for the whole login, however slowly the bytes arrive.
            var key = await ReadLineAsync(connection, LoginDeadline);
            var principal = key is null ? null : FindScanner(key);
            if (principal is null)
            {
                await WriteLineAsync(connection, "refused");
                return;
            }

            await WriteLineAsync(connection, "ok");
            while (await ReadLineAsync(connection, IdleTimeout) is { } line)
                await WriteLineAsync(connection, await AnswerAsync(line, principal, connection.ConnectionClosed));
        }
        catch (Exception ex) when (ex is OperationCanceledException or ConnectionResetException)
        {
            // A deadline passed or the scanner went away: just close.
        }
        finally
        {
            _slots.Release();
        }
    }

    private async Task<string> AnswerAsync(string line, ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        if (!int.TryParse(line, out var id))
            return "send an order number";
        try
        {
            var result = await adapter.ReadAsync(
                "dbo", "orders", ["id", "status"],
                new Dictionary<string, object?> { ["id"] = new Dictionary<string, object?> { ["_eq"] = id } },
                principal, cancellationToken: cancellationToken);
            return result.Rows.Count == 0 ? "not found" : JsonSerializer.Serialize(result.Rows[0]);
        }
        catch (BifrostExecutionError ex) when (ex.ErrorCode == BifrostExecutionError.AccessDeniedCode)
        {
            return "not allowed";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Scanner read failed");
            return "server error"; // never ex.Message: it can name tables and columns
        }
    }

    // Scanners:0:Name, Scanners:0:Region, Scanners:0:KeySha256 (the hash, never the key itself)
    private ClaimsPrincipal? FindScanner(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        foreach (var scanner in configuration.GetSection("Scanners").GetChildren())
        {
            if (CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(scanner["KeySha256"]!)))
                return new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, scanner["Name"]!),
                    new Claim("bifrost:tenant", scanner["Region"]!),
                ], authenticationType: "scanner-key"));
        }
        return null;
    }

    private static async Task<string?> ReadLineAsync(ConnectionContext connection, TimeSpan timeout)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed);
        deadline.CancelAfter(timeout);
        var input = connection.Transport.Input;
        while (true)
        {
            var read = await input.ReadAsync(deadline.Token);
            var buffer = read.Buffer;
            if (buffer.PositionOf((byte)'\n') is { } end && buffer.Slice(0, end).Length <= MaxLineBytes)
            {
                var line = Encoding.UTF8.GetString(buffer.Slice(0, end)).TrimEnd('\r');
                input.AdvanceTo(buffer.GetPosition(1, end));
                return line;
            }
            input.AdvanceTo(buffer.Start, buffer.End);
            if (read.IsCompleted || buffer.Length > MaxLineBytes)
                return null; // closed, or a line that is too long
        }
    }

    private static async Task WriteLineAsync(ConnectionContext connection, string line)
    {
        using var deadline = new CancellationTokenSource(WriteTimeout);
        await connection.Transport.Output.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), deadline.Token);
    }
}
```

### Configure, wire up, and try it

With both classes in place, let's configure the host and watch tenant isolation work over raw TCP.

First, we want to keep plaintext scanner keys out of configuration, so hash both keys. Because `sha256sum` prints the hash followed by `  -`, copy only the 64 hex characters:

```bash
printf %s 'west-scanner-key' | sha256sum
printf %s 'east-scanner-key' | sha256sum
```

Put your [quickstart](/BifrostQL/getting-started/) shop connection string, the tenant rule, and both 64-character hex hashes in `appsettings.json`:

```json
{
  "ConnectionStrings": {
    "bifrost": "<the quickstart's connection string>"
  },
  "BifrostQL": {
    "DisableAuth": true,
    "Metadata": ["dbo.orders { tenant-filter: region }"]
  },
  "Scanners": [
    { "Name": "west-dock", "Region": "west", "KeySha256": "<hash>" },
    { "Name": "east-dock", "Region": "east", "KeySha256": "<hash>" }
  ]
}
```

That metadata line names the table first and puts the rule in braces. It tells BifrostQL to compare the `region` column on `dbo.orders` against each caller's `bifrost:tenant` claim (see [Metadata Keys](/BifrostQL/reference/metadata-keys/) for the rest). `"DisableAuth": true` turns off sign-in for GraphQL in this local try while the scanner port checks its own keys.

Next, register the SQL Server factory, the adapter, and both Kestrel ports in `Program.cs`:

```csharp
using System.Net;
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.SqlServer;
using Microsoft.AspNetCore.Connections;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddBifrostQL(o => o
    .BindStandardConfig(builder.Configuration)
    .AddProtocolAdapter<MinimalProtocolAdapter>());

builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.Listen(IPAddress.Loopback, 5540);
    kestrel.Listen(IPAddress.Loopback, 5541, listen =>
        listen.UseConnectionHandler<ScannerConnectionHandler>());
});

var app = builder.Build();
app.UseBifrostQL();
await app.RunAsync();
```

Start the host with `dotnet run`. GraphQL stays reachable at `http://127.0.0.1:5540/graphql`, and the scanner port binds `127.0.0.1:5541`. Keep this sample on your own machine as written: it sends the scanner key unencrypted (add TLS anywhere else) and puts no limit on failed logins, which a real adapter needs.

Let's try it out. Connect with `nc 127.0.0.1 5541`. In the transcripts below, `>` marks what you type and `<` marks what comes back, without sending those signs on the wire. Sign in as the `west` scanner and ask for orders 1, 2, and 3:

```text
> west-scanner-key
< ok
> 1
< {"id":1,"status":"open"}
> 2
< not found
> 3
< {"id":3,"status":"shipped"}
```

That's `west`'s view: you get orders 1 and 3, and `not found` for order 2 because it belongs to `east`. Now connect again as the `east` scanner and ask for the same three IDs:

```text
> east-scanner-key
< ok
> 1
< not found
> 2
< {"id":2,"status":"shipped"}
> 3
< not found
```

The answers flip. Because another region's order and a missing order both return `not found`, a scanner can't probe other regions by guessing IDs.

You can test the connection guardrails while you're connected too. A wrong key returns `refused` and closes, while `1 OR 1=1` returns `send an order number` and stays open. A line over 256 bytes gets `refused` and closes before sign-in, and closes without a reply after sign-in. A peer that never finishes its first line closes after 30 seconds without an answer, and at 100 open scanners, the 101st closes unread until a slot frees up.

### Multiple databases

What if your host serves more than one database? Register your adapter on `AddBifrostEndpoints` instead. Calling `AddProtocolAdapter<T>()` is additive and idempotent per type on both `BifrostSetupOptions` and `BifrostMultiDbOptions`, so calling it twice for the same type won't register it twice:

```csharp
builder.Services.AddBifrostEndpoints(o =>
{
    o.AddEndpoint(e => { e.ConnectionString = "..."; e.Path = "/graphql"; });
    o.AddEndpoint(e => { e.ConnectionString = "..."; e.Path = "/reporting"; });
    o.AddProtocolAdapter<MinimalProtocolAdapter>();
});
```

With one endpoint registered, `Endpoint = null` picks it automatically. With several, every intent has to set `Endpoint` (such as `"/reporting"`). Omitting it throws `Multiple BifrostQL endpoints are registered; the intent's Endpoint is required.`, and an unknown path throws `Unknown BifrostQL endpoint '<path>'.` with no fallback.

If you want to see the smallest example without any networking code, check `EchoProtocolAdapter` in `tests/BifrostQL.Server.Test/ProtocolAdapterTests.cs`.

## Identity: the auth-context factory

Now that the scanner works end to end, let's unpack the four building blocks you'll carry into a real adapter, starting with caller identity.

`MinimalProtocolAdapter` turns every `ClaimsPrincipal` into the caller's BifrostQL identity through `IBifrostAuthContextFactory` in `BifrostQL.Server`. HTTP GraphQL and binary WebSocket share the same factory, so fail-closed rules (including rejecting unmapped OIDC issuers) behave identically on your wire.

You might wonder why `ProjectIdentityAsync` opens an `AsyncServiceScope` and builds a `DefaultHttpContext` on every call. Adapters are singletons, while `AddBifrostGrantResolver` registers `IGrantResolver` as scoped. Creating a scope per login or request and passing its `ServiceProvider` to both `DefaultHttpContext.RequestServices` and `CreateUserContextAsync` keeps scoped grant resolvers and OIDC claim mappers passing DI scope validation. There is no real HTTP request involved; `DefaultHttpContext` is only the carrier.

Always `await CreateUserContextAsync`. While an `IGrantResolver` is registered, synchronous `CreateUserContext` throws `InvalidOperationException` for authenticated callers instead of blocking a thread. In our scanner above, the handler sends `ok` once the key matches and works out the caller's BifrostQL identity on each read. If your door builds identity during login instead, treat any factory throw as a refused login. Either way, let the factory own the mapping: never map claims yourself or write tenant or user keys into `UserContext`.

<details>
<summary>IBifrostEngine frontends and WireContext</summary>

`IBifrostEngine` frontends, such as binary WebSocket, pass non-identity wire values in `BifrostRequest.WireContext`. After resolving the model, the engine merges `WireContext` with identity so identity keys win. Keys belonging to identity (roles, tenant, permissions, audit, and principal) are never taken from the wire even when identity lacks them. `QueryIntent` and `MutationIntent` carry only `UserContext`.

</details>

## Reads: the query intent API

Next up are reads. `IQueryIntentExecutor` in `BifrostQL.Core.Resolvers` gives you `GetModelAsync`, `ExecuteAsync`, and `ExecutePivotAsync` for pivots, running a `GqlObjectQuery` straight through the engine without GraphQL parsing.

Always pass the caller's `userContext` to `GetModelAsync(endpoint, userContext)`. That way, a caller with a profile (a named set of rules and modules configured on the host) gets the right model; omitting it fails closed with `The request's profile is not available.`

When you look up a table, use `TryGetTableFromDbName(schema, dbName, out table)` if your wire carries a schema; the single-argument overload returns `false` on both misses and ambiguous bare names. Pair `TryGetTableFromDbName` or `TryGetTableByFullGraphQlName` with `BifrostErrorSink.LookupMiss` instead of the throwing overloads. That logs the raw name server-side while callers receive `"The requested table was not found."` One small detail for filters: copy any `IReadOnlyDictionary<string, object?>` into a concrete `Dictionary<string, object?>` before passing it to `TableFilter.FromObject`.

Our scanner only fetches one row by ID, so it skips paging and sorting. To add paging, sorting, or totals inside `MinimalProtocolAdapter.ReadAsync`, set these properties on `query`:

```csharp
var query = new GqlObjectQuery
{
    DbTable = table,
    SchemaName = table.TableSchema,
    TableName = table.DbName,
    GraphQlName = table.GraphQlName,
    Path = table.GraphQlName,
    Limit = 25,
    Offset = 0,
    Sort = ["status_desc"],
    IncludeResult = true,
};
```

`GqlObjectQuery.ResolveRowWindow` enforces those limits and sorting rules right in SQL:

- **`Limit`** defaults to `GqlObjectQuery.DefaultRowWindow`, which is `100`, when `null`. Values above `max-query-rows` (default `10,000`, read via `GqlObjectQuery.MaxQueryRows(model)`) or negative values like `-1` clamp to that ceiling, and `0` returns an empty set.
- **`Sort`** expects `_asc` or `_desc` tokens like `"status_desc"`, and paged reads append primary keys ascending as a tie-break. A bad token throws `Unsupported sort token 'status'; expected suffix '_asc' or '_desc'.`

When `ExecuteAsync` returns, `QueryIntentResult` gives you `Rows` as coerced dictionaries, `TotalCount` when `IncludeResult` is `true` (which adds a `SELECT COUNT(*)` query), and parameterized `Sql` with placeholders. For a read of `west`'s `orders` with no `Limit` set, `Sql` looks like this:

```sql
SELECT [id] [id],[region] [region],[status] [status]
FROM [dbo].[orders]
WHERE [orders].[region] = @p0
ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY;
```

You can see the tenant predicate (`@p0`) and the default 100-row window right in the query. Security and data-integrity transformers and column read guards (priority below `200`) run on every read and write. Modules at priority `200` and above stay off unless a profile turns them on.

## Writes: the mutation intent API

If your adapter needs writes too, inject `IMutationIntentExecutor` from `BifrostQL.Core.Resolvers` like `MinimalProtocolAdapter.WriteAsync` does. Read-only adapters can leave it out.

Set `MutationIntent.Table` to `schema.name` or a unique bare name. Unknown or ambiguous names throw `The mutation intent names a table that is not part of the endpoint's model.` Writes blocked by tenant or policy checks fail with `ACCESS_DENIED` (`Access denied by authorization policy.` on a read-only table).

Here is how the three write actions behave on `dbo.orders` with the west-region caller:

- **Insert** puts the new row in `Data` and requires `PrimaryKey` to be `null` (passing `[99]` throws `MutationIntent.PrimaryKey is not valid for an insert into 'orders'; put key values in Data or use Update.`). Even if `west` inserts `{ customer_id: 1, region: "east", status: "open" }`, BifrostQL overwrites `region` to `west` and returns `Value = 6`, `AffectedRows = 1`.
- **Update** puts the columns to change in `Data` and selects the row with positional `PrimaryKey`. Updating order `1` as `west` returns `Value = 1`, `AffectedRows = 1`. Updating east order `2` as `west` returns `Value = 2`, `AffectedRows = 0` because tenant isolation turns cross-tenant writes into no-ops.
- **Delete** puts predicate columns in `Data` overlaid by `PrimaryKey`. Deleting east order `2` as `west` returns `Value = 0`, `AffectedRows = 0`.

Look at that cross-tenant update result again: `Value` came back `2` even though zero rows changed. Always check `MutationIntentResult.AffectedRows` instead of `Value` to know whether a write changed a row. Single-key updates put the primary key in `Value` (so key `2` looks nonzero on zero affected rows and key `0` looks empty), while deletes return the affected count.

If your wire carries an idempotency token, such as gRPC `idempotency-key` or MCP `operation_id`, copy it into `MutationIntent.OperationId` to share replay with GraphQL [operation IDs](/BifrostQL/guides/mutations/#operation-ids). To pass module arguments, put them in `MutationIntent.ModuleArguments`, keyed by the module's server-side key. For example, `SoftDeleteModuleApi.HardDeleteKey` (`"hard_delete"`, in `BifrostQL.Core.Modules`) asks for a real delete on a soft-delete table; it only works where the table sets `soft-delete-hard-role` and only for a caller with that role.

### Batch writes

When your wire sends multiple writes for one table and needs them in a single transaction, call `ExecuteBatchAsync` with a `MutationBatchIntent`:

```csharp
var batchResult = await _mutations.ExecuteBatchAsync(new MutationBatchIntent
{
    Table = "dbo.orders",
    Actions =
    [
        new MutationBatchAction(MutationIntentAction.Insert, new Dictionary<string, object?> { ["customer_id"] = 3, ["status"] = "open" }),
        new MutationBatchAction(MutationIntentAction.Update, new Dictionary<string, object?> { ["id"] = 3, ["status"] = "open" }),
    ],
    UserContext = userContext,
    Endpoint = endpoint,
}, cancellationToken);
// batchResult.TotalAffected is 2 for a west-region caller.
```

The table's `batch-max-size` setting (default `100`) caps batch length. Batches accept `Insert`, `Update`, and `Delete`; passing `Restore` throws `Unsupported mutation intent action 'Restore'.` before anything runs. `MutationBatchIntent` resolves `Table` as a client name, accepts `ModuleArguments`, and records no operation ID.

For concurrency tokens, composite keys, trigger-dropped inserts, and batch duplicate-key or [set-based fast path](/BifrostQL/reference/bulk-batch-performance/) behavior, see [Mutations](/BifrostQL/guides/mutations/#batch-mutations).

## Hosting a raw TCP protocol

If you're building an HTTP front door, mount it as ASP.NET Core middleware on the existing pipeline. For a raw TCP protocol like our scanner, host it on Kestrel's connection middleware instead of a bare `Socket` loop. That lets Kestrel handle accept, backpressure, and shutdown draining while `StartAsync` and `StopAsync` manage protocol state.

Watch out for one Kestrel gotcha. Calling `kestrel.Listen(...)` in `ConfigureKestrel` overrides `--urls`, `ASPNETCORE_URLS`, and `launchSettings.json`. Kestrel logs `Overriding address(es) '...'. Binding to endpoints defined via IConfiguration and/or UseKestrel() instead.` and leaves HTTP and GraphQL unbound while the process stays up. Keep HTTP bound with another `Listen` in the same block (as `Program.cs` does on `5540`) or declare it in `appsettings.json`, which stays additive alongside `Listen`:

```json
{
  "Kestrel": {
    "Endpoints": {
      "Http": {
        "Url": "http://127.0.0.1:5540"
      }
    }
  }
}
```

Our scanner sample fixes its listen address to loopback on your machine. In a real adapter, take the address from a `BindAddress` option that starts at `IPAddress.Loopback` (matching `PgWireOptions`, `RespWireOptions`, `LdapWireOptions`, and `GrpcWireOptions`) so widening with `ListenAnyIP` stays the operator's choice. Turn on `AdapterDeclaresItsOwnListener` in the conformance kit below so a test catches an unbound HTTP port right away.

Any port reachable by unauthenticated peers needs three bounds in its connection handler. BifrostQL's built-in doors use internal helpers, so external adapters implement these directly:

- **Admission cap at accept**: `_slots.Wait(0)` in `OnConnectedAsync` reserves a slot before reading bytes, starting TLS, or authenticating, releases it in `finally`, and closes over-cap peers before handshake work begins.
- **Pre-auth deadline**: `ReadLineAsync(connection, LoginDeadline)` limits reading the scanner key to 30 seconds while `WriteLineAsync` enforces its own 30-second write limit. For a multi-step handshake, arm one cumulative deadline at accept, never reset it on unauthenticated traffic, and retire it only after login succeeds.
- **Idle and write timeouts**: `ReadLineAsync(connection, IdleTimeout)` and `WriteLineAsync` bound idle time after login (where the protocol allows) and per-write stalls so slow readers can't hold slots forever.

Need TLS on a custom listener? Call `listen.UseHttps(certificate)` before `listen.UseConnectionHandler<...>()` in `ConfigureKestrel`. Note the ordering trade-off: that puts a handler-level cap after the TLS handshake. To refuse over-cap peers before the handshake starts, count connections in a `listen.Use(...)` middleware placed before `UseHttps`, as the shipped Redis and LDAP doors do.

## Error mapping

So what should you send back when an operation fails? Route every exception through one central funnel and never put raw `Exception.Message` on a non-GraphQL wire, because it can leak tables, columns, or driver details. Match `BifrostExecutionError.ErrorCode` (`BifrostQL.Core.Resolvers`), emit fixed text, and log the full exception server-side, the way `ScannerConnectionHandler.AnswerAsync` does.

Keep probing in mind when a table is missing. In our scanner sample, the table name is fixed in code, so a missing table is a setup fault and answers `"server error"`; the sample applies the anti-probing rule to rows instead, returning `"not found"` for both missing orders and another region's orders. If your adapter takes table names from callers, a missing table and a closed table must get the same wire answer so callers can't probe hidden tables. Because a table lookup miss carries no `ErrorCode`, handle that miss beside `ACCESS_DENIED` so both end in `"not allowed"`.

The table below covers errors on tables the caller may know about. Note the retry column: `SCHEMA_RELOADED` is always safe to send again, and a read that timed out can be sent again too, while a write that timed out may have gone through.

| `ErrorCode` (and constant) | What happened | What to send | Safe to retry? |
|---|---|---|---|
| `ACCESS_DENIED` (`BifrostExecutionError.AccessDeniedCode`) | The caller lacks tenant or policy access. | Send a fixed denial (`"not allowed"`). | No. |
| `NOT_FOUND` (`BifrostExecutionError.NotFoundCode`) | The target doesn't exist or sits out of scope. | Send a fixed not-found reply. | No. |
| `PERMISSION_DENIED` (`BifrostExecutionError.PermissionDeniedCode`) | The database login lacks the SQL privilege (pgwire `42501`, gRPC `PERMISSION_DENIED`). | Send a fixed permission denial. | No (terminal). |
| `PENDING_APPROVAL` | The write is waiting for approval. | Send a fixed pending-approval reply. | No. |
| `OPERATION_ID_REQUIRED`, `OPERATION_ID_REUSED`, `OPERATION_ID_UNSUPPORTED`, `OPERATION_ID_ANONYMOUS` | An operation-ID rule refused the write. | Send fixed text naming the code, with no table name. | No. |
| `INVALID_VALUE` (`BifrostExecutionError.InvalidValueCode`), `INVALID_FILTER_OPERATOR` | A value failed conversion or a filter operator isn't valid. | Ask for a valid value or filter. | No. |
| `CHECK_VIOLATION`, `VALIDATION_FAILED`, `FOREIGN_KEY_VIOLATION` (`BifrostExecutionError.ForeignKeyViolationCode`), `EXCLUSION_VIOLATION` (`BifrostExecutionError.ExclusionViolationCode`) | A constraint or validation rule rejected the write. | Ask for corrected data. | No. |
| `COLUMN_READ_ONLY`, `TOKEN_READ_ONLY`, `NO_UPDATE_COLUMNS` (`MutationArgumentBinder.NoUpdateColumnsCode`), `PARTIAL_PRIMARY_KEY` (`MutationArgumentBinder.PartialPrimaryKeyCode`) | The write touched a read-only column or token, updated nothing the caller may set, or missed part of a composite key. | Ask for corrected write fields. | No. |
| `CONFLICT` (`BifrostExecutionError.ConflictCode`), `SAVE_CONFLICT` | A key collided, a save conflicted, or a concurrency token was stale. | Tell the caller to reload first. | No; reload first. |
| `STATEMENT_TIMEOUT` (`BifrostExecutionError.StatementTimeoutCode`) | The database or driver cancelled the statement at its time limit. | Send a fixed timeout reply. | Reads only; a timed-out write may have gone through. |
| `SCHEMA_RELOADED` | The host reloaded its cached schema mid-request. | Send a fixed retry reply. | Yes. |
| `CONNECTION_FAILED`, `SCHEMA_ERROR`, `QUERY_ERROR`, `DATABASE_ERROR` (`BifrostExecutionError.DatabaseErrorCode`), `null`, or any other exception | An internal fault occurred, or a refusal had no code (bad sort token, `PrimaryKey` on insert, unsupported batch action, or a fixed table missing in setup; map caller-supplied unknown tables beside `ACCESS_DENIED`). | Log the exception and send `"server error"`. | No. |

## Proving safety: the conformance kit

Before you put a new door in front of real data, you want proof that it enforces every rule GraphQL enforces. Derive from `ProtocolAdapterConformanceTests` in `tests/BifrostQL.AdapterConformance` in the BifrostQL repository instead of writing a separate security suite. It isn't on NuGet (`IsPackable` is `false`), so external projects reference or copy the project directly. It uses xUnit v3, FluentAssertions, `Microsoft.AspNetCore.TestHost`, `BifrostQL.Server`, and `BifrostQL.Sqlite`.

A passing run proves the invariants for the flags you enable: security transformers run, SQL is parameterized, policy read guards hold, missing identity fails closed, profiled reads and writes stay safe, and write-capable adapters run the mutation chain. That covers filter-as-oracle checks, where a caller guesses a hidden column's value by filtering on it and watching which rows return. The profile checks accept any refusal that doesn't reveal the protected value, so an adapter that refuses every caller with a profile passes them too.

The base class owns the in-memory SQLite fixture, security rules (`tenant-filter`, `soft-delete`, `policy-read-deny`), test host, and SQL-capture observer. Your subclass supplies only the wire translation:

- **`RegisterAdapter(BifrostMultiDbOptions)`** registers your adapter with `AddProtocolAdapter<T>()`.
- **`ExecuteReadAsync(ConformanceReadRequest)`** encodes the request in your wire format, sends it through your real request path, decodes the rows, and lets rejections throw with wire text so fail-closed checks work.
- **`AdapterSupportsMutations` and `ExecuteMutationAsync(ConformanceMutationRequest)`** stay required for any write-capable adapter; leave `AdapterSupportsMutations` at `false` only for read-only adapters.

See `EchoProtocolAdapterConformanceTests` in `tests/BifrostQL.Server.Test/EchoProtocolAdapterConformanceTests.cs` for a working derivation.

<details>
<summary>Optional fixture hooks</summary>

- `ConfigureAdapterServices(IServiceCollection)` registers extra DI services such as `AddBifrostEngine()` or a test auth scheme.
- `ConfigureAdapterPipeline(IApplicationBuilder)` mounts HTTP middleware for HTTP front doors; it's empty by default.
- `MetadataRules` adds per-table opt-ins to `orders` and `documents` while keeping tenant, soft-delete, and policy rules.
- `DeniedColumnSelection` defaults to `Reject` (`documents` denies `body` under `policy-actions: read`); set `Omit` only if your wire omits denied columns by construction, like LDAP.
- `ExpectedRejectionFragment` (plus `ExpectedSelectRejectionFragment`, `ExpectedFilterRejectionFragment`, and `ExpectedWriteRejectionFragment`) adapts expected wire text for sanitized errors while keeping throw checks.

</details>

One thing to watch in your test output: when an opt-in flag is off, its tests return early and report **passed** rather than skipped. Only the operation-ID checks report **skipped** (with a reason) when `AdapterSupportsOperationIdRefusal` is on without `AdapterCarriesOperationId`, or when `AdapterSupportsUnrecordableWrite` or `AdapterAdmitsAnonymousWrites` is off. For our scanner sample's `MinimalProtocolAdapter`, turning on `AdapterSupportsMutations` covers its write path. Match every flag below to your wire so a green run covers every surface you expose:

| Flag (default) | Override | When to set it and what it checks |
|---|---|---|
| `AdapterSupportsMutations` (`false`) | `ExecuteMutationAsync` | Turn on for any write surface. It checks insert tenant pinning, cross-tenant update and delete no-ops, soft-delete rewrites, and missing-identity parity. |
| `AdapterSupportsInserts` (`true`) | *(none)* | Turn off when writes only update and delete, like RESP; it omits insert checks while keeping update and delete checks. |
| `AdapterSendsColumnFilters` (`true`) | *(none)* | Turn off only if your wire can't send column filters; it runs column-filter policy and filter-as-oracle checks. |
| `AdapterDeclaresItsOwnListener` (`false`) | *(none)* | Turn on when your adapter binds its own Kestrel listener; it checks that configured HTTP URLs still bind beside it. |
| `AdapterSupportsTableExistenceProbe` (`false`) | `ProbeTableReadAsync` (`ReadDeniedTableRule`) | Turn on when your adapter answers reads by table name; it checks read-denied `vault` and missing `ghost` return identical responses. |
| `AdapterSupportsAuthRateLimit` (`false`) | `AuthAttemptBudget`, `AttemptAuthAsync` | Turn on when your handshake limits pre-auth attempts; it checks over-cap refusals happen before lookup with identical text for known and unknown accounts. |
| `AdapterSupportsFrameLimit` (`false`) | `ProbeFrameLimitAsync` | Turn on when your decoder caps one top-level frame's byte length; it checks refusal before reading payload and reset per frame. |
| `AdapterSupportsMalformedFrameProbe` (`false`) | `ProbeMalformedFrameAsync` (`ProbeAsync`) | Turn on when your connection handler decodes unauthenticated bytes; it sends malformed frames and checks no exception escapes or hangs. |
| `AdapterSupportsTlsAdmissionProbe` (`false`) | `ProbeTlsAdmissionAsync` | Turn on when your adapter terminates TLS on its own listener; it binds a real port at a 1-connection cap so middleware order closes a second peer before TLS completes. |
| `AdapterSupportsContinuationTokens` (`false`) | `ReplayContinuationAsync` | Turn on when paged reads use opaque MAC'd tokens; it checks forged, tampered, expired, or cross-scope tokens are refused explicitly with identical text and never restart. |
| `AdapterSupportsOperationIdRefusal` (`false`) | *(none; `OperationIdLedgerRule`)* | Turn on alongside `AdapterSupportsMutations`; it checks missing IDs on `operation-id: required` tables return `OPERATION_ID_REQUIRED` with no table name and write nothing. |
| `AdapterCarriesOperationId` (`false`) | Forward `ConformanceMutationRequest.OperationId` | Turn on with `AdapterSupportsOperationIdRefusal` when your wire carries an operation ID; it checks replay and `OPERATION_ID_REUSED` / `OPERATION_ID_ANONYMOUS` without table names. |
| `AdapterAdmitsAnonymousWrites` (`true`) | *(none)* | Leave on when unauthenticated writes reach the pipeline; turn off if rejected earlier (like gRPC `UNAUTHENTICATED`). |
| `AdapterSupportsUnrecordableWrite` (`AdapterCarriesOperationId`) | `ExecuteUnrecordableMutationAsync` | Leave on if a write shape can't record an ID (like GraphQL `sync:`); turn off if every write records one (like gRPC and MCP). |

## Related

- [Protocol Adapters: One Shared Query Pipeline](/BifrostQL/concepts/protocol-adapters/): explains how front doors share the intent pipeline and security boundaries.
- [Postgres Wire Protocol Emulation](/BifrostQL/guides/pgwire/): walks through a production read-only TCP adapter built on these APIs.
- [Redis Wire Protocol for SQL Rows](/BifrostQL/guides/resp/): covers a key-addressed TCP adapter with opt-in writes.
- [OData v4 Endpoint for SQL Tables](/BifrostQL/guides/odata/): shows an HTTP-hosted read-only front door.
- [Authentication: Local Login, MFA, OIDC, and JWT](/BifrostQL/guides/authentication/): shows how to configure identity providers and grant resolvers for `IBifrostAuthContextFactory`.
