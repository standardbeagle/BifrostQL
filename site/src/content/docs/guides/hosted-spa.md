---
title: "Host a SPA and BifrostQL GraphQL API in One ASP.NET App"
description: "Serve a Vite single-page app and same-origin BifrostQL GraphQL API from one ASP.NET Core host using UseBifrostSpa, dev proxying, cache headers, and nginx."
---

BifrostQL can host a single-page application (SPA) and a GraphQL API from a
single ASP.NET process. The SPA calls a same-origin `/graphql` endpoint, so
there is no CORS configuration to manage, no second service to deploy, and
cookies, HSTS, and forwarded headers apply to one origin.

A complete, runnable example lives in [`samples/HostedSpa`](https://github.com/standardbeagle/BifrostQL/tree/main/samples/HostedSpa).

## Wiring up the host

`UseBifrostSpa` serves static SPA assets and adds an `index.html` route fallback
so client-side routes (for example `/widgets/42`) resolve to the SPA instead of
returning 404. Call it **after** `UseBifrostQL` so the GraphQL endpoint is
registered first and is not shadowed by the SPA fallback.

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddBifrostQL(options =>
    options.BindStandardConfig(builder.Configuration));

var app = builder.Build();

// GraphQL endpoint first so the SPA fallback does not shadow it.
app.UseBifrostQL();

// Static SPA assets + index.html route fallback.
app.UseBifrostSpa();

await app.RunAsync();
```

By default `UseBifrostSpa` serves assets from the host's web root (`wwwroot`) and
excludes `/graphql`, `/api`, and `/health` from the `index.html` fallback. Any
other request that does not match a static file receives `index.html` with
status `200` and `Content-Type: text/html` — including missing asset paths such
as `/assets/missing.js` and non-`GET` requests. If `index.html` is absent from
the asset directory, the fallback responds with `404`.

Add the prefix of every server route that runs after `UseBifrostSpa` (such as
`/workflows` or `/error`) to `ExcludedPathPrefixes` so the SPA fallback does not
capture it. That covers endpoints registered with minimal API `Map*` calls,
which run at the end of the middleware pipeline. Middleware mounted before
`UseBifrostSpa`, such as `UseBifrostLocalAuth()` and `UseBifrostAppMetadata()`,
answers first and needs no exclusion:

```csharp
// The GraphQL playground lives at /playground in this sample.
app.UseBifrostSpa(spa => spa.AddExcludedPathPrefix("/playground"));
```

When authentication is enabled on `UseBifrostQL()`, the default
`BifrostAuthGateScope.AllRoutes` gates every route that follows it, including
the SPA. If your SPA renders its own sign-in screen (for example using
`UseBifrostLocalAuth()` under `/auth`), pass
`app.UseBifrostQL(BifrostAuthGateScope.BifrostRoutes)` so only the GraphQL
endpoint and the playground are gated; every other host route must then carry
its own authorization. `samples/HostedSpa/Program.cs` instead runs with
`BifrostQL:DisableAuth` set to `true`, signs members in through
`UseBifrostLocalAuth()`, and lets policy metadata decide what each caller sees. With no
login gate, an action without a bracket is open to everyone, so the sample names a grant
that every login holds (`read[signed-in]`) on all tables but `widgets`.

### `BifrostSpaOptions`

```csharp
public static IApplicationBuilder UseBifrostSpa(
    this IApplicationBuilder app,
    Action<BifrostSpaOptions>? configure = null)
```

| Member | Type | Default | Purpose |
|--------|------|---------|---------|
| `AssetDirectory` | `string?` | `null` (host web root `wwwroot`) | Directory holding the built SPA assets (the folder containing `index.html`). |
| `ExcludedPathPrefixes` | `IReadOnlyCollection<string>` | `/graphql`, `/api`, `/health` | Path prefixes that bypass the SPA `index.html` fallback. |
| `AddExcludedPathPrefix(string prefix)` | `BifrostSpaOptions` | — | Appends a prefix to `ExcludedPathPrefixes` and returns the options instance for chaining. |

Prefix matching is case-insensitive and respects path-segment boundaries, so
`/api` excludes `/api/health` but not `/apixyz`. A prefix of `/` matches only
the exact root path `/`.

`UseBifrostSpa` validates its configuration at startup:

- `DirectoryNotFoundException` — `AssetDirectory` is set to a directory that does not exist.
- `InvalidOperationException` — `AssetDirectory` is null or empty and the host has no `WebRootFileProvider`.
- `ArgumentException` — `AddExcludedPathPrefix` is called with a null, empty, or whitespace prefix.

## Local development: Vite dev server proxy

In development, Vite serves the SPA with hot module reload and proxies `/graphql`
to the ASP.NET host so requests stay same-origin:

```ts
// vite.config.ts
import { defineConfig } from 'vite';

export default defineConfig({
  build: {
    // Build output goes straight into the ASP.NET host's wwwroot.
    outDir: '../wwwroot',
    emptyOutDir: true,
  },
  server: {
    proxy: {
      // Vite dev server proxies /graphql to the ASP.NET host.
      '/graphql': 'http://localhost:5000',
    },
  },
});
```

`samples/HostedSpa/spa/vite.config.ts` also proxies `/_app-metadata` and `/auth`
to `http://localhost:5000` so app-metadata overlays and local cookie auth work
through the Vite dev server.

Run both processes side by side. The sample SPA uses pnpm `workspace:*`
dependencies, so install from the repository root with pnpm:

```bash
# Terminal 1 — the ASP.NET host (serves /graphql).
dotnet run --project samples/HostedSpa --framework net10.0

# Terminal 2 — the Vite dev server (serves the SPA with hot reload).
pnpm install
pnpm --sort --filter "membership-manager-spa^..." build   # workspace deps first
pnpm --dir samples/HostedSpa/spa dev
```

In a standalone SPA outside the BifrostQL workspace, run your own package
manager's install and dev scripts directly.

Open the Vite dev server URL (typically `http://localhost:5173`). The SPA loads
from Vite; its `/graphql` calls are proxied to the host on port 5000. In this
workflow `UseBifrostSpa` is not serving the SPA — Vite is — but the host still
serves `/graphql`.

If the host listens on a different port, pass `--urls` or set `ASPNETCORE_URLS`
when running the host and update the proxy target in `vite.config.ts` to match.

## Production: static hosting with `UseBifrostSpa`

In production there is no Vite dev server. You build the SPA to static assets and
let `UseBifrostSpa` serve them from the same process as GraphQL. Any bundler
that produces static files with an `index.html` entry point works with
`UseBifrostSpa`.

### 1. Build the SPA

```bash
pnpm install
pnpm --sort --filter "membership-manager-spa..." build   # workspace deps, then the SPA
```

With the `vite.config.ts` above, this writes the built assets into the host's
`wwwroot`, which `Microsoft.NET.Sdk.Web` includes automatically in
`dotnet publish` output. If you build into a different directory, copy that
directory into your publish output and point `AssetDirectory` at it:

```csharp
app.UseBifrostSpa(spa =>
{
    spa.AssetDirectory = Path.Combine(builder.Environment.ContentRootPath, "spa-dist");
});
```

`UseBifrostSpa` throws `DirectoryNotFoundException` at startup if
`AssetDirectory` is set to a directory that does not exist, so a missing build
fails fast rather than serving 404s.

### 2. Production-safe host configuration

Keep `app.UseDeveloperExceptionPage()` behind the development check, place
`UseForwardedHeaders` first when behind a reverse proxy, and map and exclude any
error route you pass to `UseExceptionHandler`:

```csharp
using Microsoft.AspNetCore.HttpOverrides;

var app = builder.Build();

// Reconstruct scheme and client IP before HTTPS redirection, HSTS, or auth run.
app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
});

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    // Generic error response — never leak stack traces in production.
    app.UseExceptionHandler("/error");

    // Send HSTS so browsers pin HTTPS for this host.
    app.UseHsts();
}

// Redirect any plain-HTTP request to HTTPS.
app.UseHttpsRedirection();

app.UseBifrostQL();
app.Map("/error", () => Results.Problem());
app.UseBifrostSpa(spa => spa.AddExcludedPathPrefix("/error"));

await app.RunAsync();
```

### 3. Static file cache headers

By default Vite emits content-hashed asset filenames (for example
`index-a1b2c3d4.js`), so those files can be cached immutably while `index.html`
must not be cached because it references the current hashed assets.

`UseBifrostSpa` registers its own `UseDefaultFiles`, `UseStaticFiles`, and
`index.html` fallback (which serves `index.html` via `SendFileAsync` with no
`Cache-Control` header) and does not expose an `OnPrepareResponse` hook. To set
cache headers on both `/` and client-side fallback routes, add a response-header
middleware plus `UseDefaultFiles` and `UseStaticFiles` after `UseBifrostQL()`
and before `UseBifrostSpa()`:

```csharp
using Microsoft.Extensions.FileProviders;

// Place after app.UseBifrostQL() and before app.UseBifrostSpa().
var spaRoot = Path.Combine(builder.Environment.ContentRootPath, "wwwroot");
var spaFiles = new PhysicalFileProvider(spaRoot);

app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        if (context.Response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true)
        {
            context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
        }
        return Task.CompletedTask;
    });
    await next();
});

app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = spaFiles });
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = spaFiles,
    OnPrepareResponse = ctx =>
    {
        if (!ctx.File.Name.Equals("index.html", StringComparison.OrdinalIgnoreCase))
        {
            // Only safe when your bundler emits content-hashed filenames.
            ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        }
    },
});

app.UseBifrostSpa(spa => spa.AssetDirectory = spaRoot);
```

Enable `immutable` caching only when hashed asset filenames are active.
`samples/HostedSpa/spa/vite.config.ts` disables filename hashes via
`rollupOptions.output` (`assets/index.js`, `assets/[name].js`); remove that override before
applying long-lived `immutable` caching in production, or browsers will keep
stale JavaScript after a deploy.

### 4. HTTPS

Terminate TLS either at the ASP.NET host (Kestrel with a certificate) or at a
reverse proxy in front of it. In both cases:

- Keep `app.UseHttpsRedirection()` and `app.UseHsts()` (production branch above)
  so plain-HTTP requests are upgraded and browsers pin HTTPS.
- If TLS terminates at a reverse proxy, the host sees plain HTTP — see the
  forwarded-headers configuration below so redirects and HSTS still behave.

### 5. Reverse proxy

A reverse proxy (nginx, Apache, IIS, YARP, a cloud load balancer) commonly sits
in front of the host for TLS termination, compression, and load balancing.
Because the SPA and `/graphql` are the same origin and same process, the proxy
only needs a single upstream — no path-based split between an API service and a
static-site service.

Keep `UseForwardedHeaders` at the start of the pipeline (as shown in step 2) —
before `UseHttpsRedirection`, `UseHsts`, `UseBifrostQL`, and `UseBifrostSpa` —
so downstream middleware sees the reconstructed scheme and client IP. By default
ASP.NET Core only accepts forwarded headers from loopback proxies (`127.0.0.1`
and `::1`); when your reverse proxy runs on another host or container network,
add its address to `KnownProxies` or its subnet to `KnownNetworks` /
`KnownIPNetworks`, or `X-Forwarded-Proto` and `X-Forwarded-For` will be ignored.

An nginx server block proxying everything to the host:

```nginx
server {
    listen 443 ssl;
    server_name app.example.com;

    ssl_certificate     /etc/ssl/app.example.com.crt;
    ssl_certificate_key /etc/ssl/app.example.com.key;

    location / {
        proxy_pass         http://127.0.0.1:5000;
        proxy_set_header   Host              $host;
        proxy_set_header   X-Real-IP         $remote_addr;
        proxy_set_header   X-Forwarded-For   $proxy_add_x_forwarded_for;
        proxy_set_header   X-Forwarded-Proto $scheme;
    }
}

server {
    # Redirect plain HTTP to HTTPS.
    listen 80;
    server_name app.example.com;
    return 301 https://$host$request_uri;
}
```

### 6. Verify the running host

Confirm that the root path, deep client-side routes, and `/graphql` all answer
as expected:

```bash
# Root serves the SPA HTML (HTTP 200, text/html).
curl -i http://localhost:5000/

# Deep client-side route falls back to index.html (HTTP 200, text/html).
curl -i http://localhost:5000/dashboard/orders/42

# GraphQL endpoint returns JSON on the same host (HTTP 200, application/json).
curl -i -X POST http://localhost:5000/graphql \
  -H "Content-Type: application/json" \
  -d '{"query":"{ widgets { data { id name color } } }"}'
```

Common issues:

- **404 on `/` or client-side routes** — `index.html` is missing from `wwwroot`
  or `AssetDirectory`.
- **A server route returns HTML** — the route prefix (such as `/workflows` or
  `/error`) was not added via `AddExcludedPathPrefix`, or a GraphQL endpoint at
  a path other than `/graphql` is not excluded and `UseBifrostSpa()` was called
  before `UseBifrostQL()`.
- **Stale JavaScript after deploy** — `index.html` is being cached, or
  `immutable` caching was enabled while filename hashing is disabled in Vite.

## Server policy

`@bifrostql/app-shell` and `@bifrostql/react` are **experimental** client
packages (expect their APIs to change). They read the server's authorization
discovery fields (`_grants` and `_dbSchema` — see
[Ask first](/BifrostQL/guides/authorization/#ask-first)) so UI controls match
what the server enforces.

Use `usePolicy(tableGraphQlName?)` from `@bifrostql/app-shell` for
server-resolved affordances. `grants` mirrors `_grants`; with a table named,
`can`, `readable` and `writable` mirror that table's `_dbSchema` projection
(`allowedActions` and per-column flags). While the answer loads, and on a
failed request, every helper returns `false`.

The answer is cached per session identity (`useSession().identity.id`) and
does not go stale on its own: signing in, signing out or switching users
fetches it again, and `refresh()` fetches it again for the same user, for
example after a grant is changed server-side. Hosts that do not use the app
shell's session call `usePolicy(table, { identity })` from `@bifrostql/react`
with their own identity.

`ProtectedRoute` gates on `requiredGrants` against `_grants`, and
`FieldControl` with a `table` prop is read-only unless the column is
`writable` — neither consults session claims:

```tsx
import { FieldControl, ProtectedRoute, usePolicy } from '@bifrostql/app-shell';

function PaymentEditor({ amountCents, onAmountChange, onLoginRedirect }: {
  amountCents: number;
  onAmountChange: (value: unknown) => void;
  onLoginRedirect: () => void;
}) {
  const { can } = usePolicy('dues_payments');

  return (
    <ProtectedRoute requiredGrants="dues.manage" onUnauthenticated={onLoginRedirect}>
      <FieldControl
        name="amount_cents"
        table="dues_payments"
        value={amountCents}
        onChange={onAmountChange}
      />
      {can('create') && <button type="submit">Record payment</button>}
    </ProtectedRoute>
  );
}
```

## See also

- [`samples/HostedSpa`](https://github.com/standardbeagle/BifrostQL/tree/main/samples/HostedSpa) — a complete runnable example.
- [Configuration reference](/BifrostQL/reference/configuration/) — BifrostQL host configuration options.
- [Host options reference](/BifrostQL/reference/host-options/) — registration methods and options defaults.
- [Authentication](/BifrostQL/guides/authentication/) — securing the GraphQL endpoint.
- [Authorization policies](/BifrostQL/guides/authorization/) — server-enforced grants and `_dbSchema` / `_grants` discovery.
- [React hooks and components](/BifrostQL/guides/react-hooks/) — `@bifrostql/react` hooks and `BifrostTable`.
