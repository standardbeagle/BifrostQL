---
title: "Host a SPA and BifrostQL GraphQL API in One ASP.NET App"
description: "Serve a single-page app and a same-origin BifrostQL GraphQL API from one ASP.NET Core host with UseBifrostSpa, Vite dev proxying, cache headers, and nginx."
---

`UseBifrostQL` answers `/graphql` and `UseBifrostSpa` serves the built single-page application (SPA) in one ASP.NET Core app, so the browser makes same-origin calls and needs no CORS (cross-origin resource sharing). Here you wire up a minimal host, develop with a Vite dev server, prepare production hosting with cache headers and nginx, and hide UI controls a user may not use.

To run a complete app from this repository right away, jump to [Runnable sample: `samples/HostedSpa`](#runnable-sample-sampleshostedspa). If your frontend already deploys to a separate host or CDN, skip `UseBifrostSpa` and run BifrostQL as a standalone API with [Authentication](/BifrostQL/guides/authentication/).

## Wire up a minimal host

You need the .NET SDK and a SQL Server database. Your own database works fine; only the `customers` check in step 4 uses the sample shop schema ([shop.sql](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql)). For PostgreSQL, MySQL, or SQLite, swap in that engine's dialect package (the package for one database engine) and its `Register` call from [Connect a Database](/BifrostQL/getting-started/connect-a-database/).

### 1. Create the project and web root

BifrostQL separates the server from dialect packages, so install both `BifrostQL.Server` and `BifrostQL.SqlServer`:

```bash
dotnet new web -n ShopSpaHost
cd ShopSpaHost
dotnet add package BifrostQL.Server
dotnet add package BifrostQL.SqlServer
```

`UseBifrostSpa` serves from the host's `wwwroot` folder by default. If you haven't built a frontend yet, create `wwwroot/index.html` with a stub page so you can verify the host right away:

```html
<!doctype html>
<title>Shop</title>
<div id="root">Shop SPA</div>
```

### 2. Configure `appsettings.json`

By default BifrostQL serves GraphiQL (the browser query page) at `/`. If you leave `BifrostQL:Playground` unset, `GET /` returns GraphiQL instead of your SPA, deep client-side routes still fall back to `index.html`, and `UseBifrostSpa` logs a warning at startup. Move the playground to `/playground` so your app owns `/`.

Replace `appsettings.json` with your connection details:

```json
{
  "ConnectionStrings": {
    "bifrost": "Server=localhost;Database=shop;User Id=sa;Password=xxx;TrustServerCertificate=True"
  },
  "BifrostQL": {
    "Playground": "/playground",
    "DisableAuth": true
  }
}
```

Update `Server`, `Database`, `User Id`, and `Password` to match your SQL Server instance, and drop `TrustServerCertificate=True` once you use a trusted certificate.

`"DisableAuth": true` turns off BifrostQL's own token gate for every caller and is for local development only. Before deploying, remove `DisableAuth` and configure JWT tokens or another auth mode by following [Authentication](/BifrostQL/guides/authentication/). Without `DisableAuth` and without a `JwtSettings` section, startup throws `"GraphQL auth is enabled and JwtSettings is missing from config"`.

### 3. Register the dialect and middleware in `Program.cs`

Dialect packages don't register themselves, so `DbConnFactoryResolver.Register` supplies the SQL Server connection factory. Call `UseBifrostQL()` before `UseBifrostSpa()` so `/playground` answers before the fallback (`/graphql` is excluded by default anyway). `UseBifrostSpa()` is terminal, so call it once, last in the pipeline, with all of its options in that single call.

Replace `Program.cs`:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddBifrostQL(options =>
    options.BindStandardConfig(builder.Configuration));

var app = builder.Build();

app.UseBifrostQL();
app.UseBifrostSpa();

await app.RunAsync();
```

### 4. Run and verify

`dotnet new web` writes a launch profile with a random port, so pin port 5000 to match the Vite proxy later:

```bash
dotnet run --urls http://localhost:5000
```

Verify the root path, a deep client-side route, and `/graphql` on the same host (swap `customers` for any table if you're using your own database):

```bash
# Root
curl -i http://localhost:5000/

# Deep client-side route
curl -i http://localhost:5000/dashboard/orders/42

# Same-origin GraphQL
curl -i -X POST http://localhost:5000/graphql \
  -H "Content-Type: application/json" \
  -d '{"query":"{ customers { total } }"}'
```

`/` and `/dashboard/orders/42` both return HTTP `200` with `Content-Type: text/html` and your stub `index.html`, `/playground` opens GraphiQL, and `POST /graphql` returns `{"data":{"customers":{"total":3}}}` on the shop database.

If something fails at this step, check these common causes:

- **Startup throws `InvalidOperationException` naming `wwwroot`**: The default web root folder doesn't exist yet. Create `wwwroot` with an `index.html` file, or point `AssetDirectory` at your built SPA folder.
- **`/` or deep routes return `404`**: The `wwwroot` directory exists so the host starts, while `index.html` is absent from it. Add `index.html` to `wwwroot`.
- **`GET /` returns GraphiQL instead of the SPA**: `BifrostQL:Playground` is still on its `/` default, and `UseBifrostSpa` logs a warning at startup. Set `"Playground": "/playground"` in `appsettings.json` and restart.
- **`POST /graphql` returns `"Database connection failed."`**: Check the terminal log. If it reports `No factory registered for provider 'SqlServer'`, add the `DbConnFactoryResolver.Register` call to `Program.cs`. Otherwise check your SQL Server address, login, and certificate settings.

## Routing, exclusions, and authentication

When a request reaches `UseBifrostSpa`, the middleware handles paths according to four rules:

- **`GET` and `HEAD` requests for existing static files** in `wwwroot` (or `AssetDirectory`) return those files directly.
- **Requests under excluded prefixes** (`/graphql`, `/api`, `/health`, `/hooks`, plus any you add) skip the fallback and pass through to the rest of the pipeline, returning `404` if nothing handles them.
- **All other unmatched requests** receive `index.html` with HTTP `200` and `Content-Type: text/html`, including missing asset paths like `/assets/missing.js` and non-`GET` requests.
- **Requests hitting the fallback without an `index.html`** receive `404`.

Middleware mounted before `UseBifrostSpa()` handles its own routes first and needs no exclusion. That covers `UseBifrostQL()`, local cookie sign-in with `UseBifrostLocalAuth()` under `/auth`, and client UI metadata with `UseBifrostAppMetadata()` under `/_app-metadata`. Exclude any server route that runs after `UseBifrostSpa()` with `AddExcludedPathPrefix` so the fallback doesn't answer it with HTML. That includes minimal API `Map*` endpoints such as `Map("/error", ...)` or your own custom routes like `/workflows`: ASP.NET Core runs mapped endpoints at the end of the pipeline, after the fallback, even when the `Map*` call stands above `UseBifrostSpa()` in `Program.cs`. Replace the call from step 3 with:

```csharp
app.UseBifrostSpa(spa => spa.AddExcludedPathPrefix("/workflows"));
```

Prefix matching is case-insensitive and respects path-segment boundaries, so `/api` excludes `/api/health` and `/API/x`, while `/apixyz` still falls through to `index.html`. A prefix of `/` matches only the exact root path `/`. If a server route returns HTML, verify that you registered its prefix with `AddExcludedPathPrefix` and that `UseBifrostQL()` runs before `UseBifrostSpa()`.

When authentication is enabled on `UseBifrostQL()`, the default `BifrostAuthGateScope.AllRoutes` gates every route that follows it, so anonymous requests to `/`, deep routes, static assets, `/playground`, and `/graphql` all receive `401`. If your SPA renders its own sign-in screen, pass `BifrostAuthGateScope.BifrostRoutes` and replace the middleware calls from step 3 with:

```csharp
app.UseBifrostQL(BifrostAuthGateScope.BifrostRoutes);
app.UseBifrostSpa();
```

If you use `UseBifrostLocalAuth()` for cookie sign-in under `/auth`, mount it after `UseBifrostQL()` and before `UseBifrostSpa()`, as in `samples/HostedSpa`. With `BifrostRoutes`, only the GraphQL endpoint and the playground require authentication up front; SPA routes and static assets remain reachable anonymously, and every other server route you add must enforce its own authorization.

## Local development with the Vite dev server

If you don't have a frontend yet, scaffold a Vite project in a `client` folder beside `Program.cs` by running this command from `ShopSpaHost`:

```bash
npm create vite@latest client -- --template react-ts
```

In `client/vite.config.ts`, setting `build.outDir` to `../wwwroot` writes production builds straight into the host's web root, and `emptyOutDir: true` clears `wwwroot` first (which deletes the stub `index.html` from step 1). In development, Vite serves the SPA with hot module reload and proxies backend routes to the ASP.NET host so browser calls stay same-origin. Proxy `/graphql` at minimum, and add `/auth` and `/_app-metadata` too when your host mounts `UseBifrostLocalAuth()` or `UseBifrostAppMetadata()`:

```ts
// client/vite.config.ts
import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

export default defineConfig({
  plugins: [react()],
  build: {
    // Build output goes straight into ShopSpaHost/wwwroot.
    outDir: '../wwwroot',
    emptyOutDir: true,
  },
  server: {
    proxy: {
      '/graphql': 'http://localhost:5000',
      // Uncomment when your host mounts UseBifrostLocalAuth() or UseBifrostAppMetadata().
      // '/auth': 'http://localhost:5000',
      // '/_app-metadata': 'http://localhost:5000',
    },
  },
});
```

Run the ASP.NET host on port 5000 from `ShopSpaHost` in one terminal, then install packages and start Vite from `ShopSpaHost/client` in another (for example `npm install && npm run dev` or `pnpm install && pnpm dev`). Open the Vite URL (typically `http://localhost:5173`). Vite serves the SPA and proxies `/graphql` to port 5000; `UseBifrostSpa` doesn't serve the frontend during this workflow, though the host still serves `/graphql`.

To see the same-origin call work in the browser, put this line in `client/src/App.tsx` (or run it in the browser console, swapping `customers` for a table of your own if needed):

```ts
fetch('/graphql', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ query: '{ customers { total } }' }) }).then((r) => r.json()).then(console.log);
```

On the shop database, the console prints `{ data: { customers: { total: 3 } } }` with no CORS headers needed. If the host listens on a different port, pass `--urls` or set `ASPNETCORE_URLS` when starting it and update the proxy target in `vite.config.ts` to match.

## Production hosting

In production there's no Vite dev server. You build static files once and let `UseBifrostSpa` serve them alongside `/graphql` from the same process. Any bundler that emits static assets with an `index.html` entry point works.

### Build output and `AssetDirectory`

`dotnet publish` doesn't build the frontend. Run both commands from `ShopSpaHost`; without the first one, the stub page in `wwwroot` is what gets published:

```bash
npm run build --prefix client
dotnet publish -c Release
```

The result lands in `bin/Release/<framework>/publish`. With `outDir: '../wwwroot'` in `client/vite.config.ts`, `Microsoft.NET.Sdk.Web` includes `wwwroot` automatically in `dotnet publish` output. If your build writes to a different folder, copy that folder into your publish output and replace the call from step 3 with:

```csharp
app.UseBifrostSpa(spa =>
{
    spa.AssetDirectory = Path.Combine(builder.Environment.ContentRootPath, "spa-dist");
});
```

A missing `AssetDirectory` fails immediately at startup instead of serving 404s; the exception types are in the [reference table](#reference-usebifrostspa-and-bifrostspaoptions).

### Forwarded headers, error handling, and HTTPS

Terminate TLS either at Kestrel with a certificate or at a reverse proxy (such as nginx, Apache, IIS, YARP, or a cloud load balancer) in front of the host. Keep `UseForwardedHeaders` at the start of the pipeline so `UseHttpsRedirection`, `UseHsts`, `UseBifrostQL`, and `UseBifrostSpa` see the reconstructed scheme and client IP. Use `UseDeveloperExceptionPage()` in development, map production exceptions to `/error`, and exclude `/error` from `UseBifrostSpa` because mapped endpoints execute after the fallback even though `Map("/error", ...)` appears above it.

Add this `using` directive at the top of `Program.cs`:

```csharp
using Microsoft.AspNetCore.HttpOverrides;
```

Then replace everything from `var app = builder.Build();` down with this pipeline. Carry over your `AssetDirectory` setting and any prefixes you excluded earlier into its `UseBifrostSpa` call:

```csharp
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
    // Generic error response; never leak stack traces in production.
    app.UseExceptionHandler("/error");

    // Send HSTS so browsers pin HTTPS for this host.
    app.UseHsts();
}

// Redirect plain HTTP to HTTPS when the app knows its HTTPS port.
app.UseHttpsRedirection();

app.UseBifrostQL(BifrostAuthGateScope.BifrostRoutes);
app.Map("/error", () => Results.Problem());
app.UseBifrostSpa(spa => spa.AddExcludedPathPrefix("/error"));

await app.RunAsync();
```

Before deploying, remove `"DisableAuth": true` from `appsettings.json` and configure your auth provider; nothing removes it for you. Once auth is on, passing `BifrostAuthGateScope.BifrostRoutes` keeps the SPA and its sign-in page reachable anonymously while `/graphql` and `/playground` still require authentication.

By default ASP.NET Core only trusts forwarded headers from loopback proxies (`127.0.0.1` and `::1`). When your reverse proxy runs on another host or container network, add its address to `KnownProxies` or its subnet to `KnownIPNetworks` (`KnownNetworks` is the older name), or ASP.NET Core ignores `X-Forwarded-Proto` and `X-Forwarded-For`.

`UseHttpsRedirection()` redirects only when the app knows its HTTPS port (from its own HTTPS address or `ASPNETCORE_HTTPS_PORT`); without one it logs a warning and answers over HTTP, and behind the nginx example below nginx does the redirect.

### Static file cache headers

Vite writes content-hashed asset filenames (such as `/assets/index-a1b2c3d4.js`) into `/assets` by default, so browsers can cache files under `/assets` immutably as long as your bundler keeps filename hashing enabled. `index.html` must never be cached because it references the current hashed filenames, and unhashed root files such as `favicon.ico` or a service worker receive no `Cache-Control` header here.

`UseBifrostSpa` registers its own `UseDefaultFiles`, `UseStaticFiles`, and `index.html` fallback (which sends `index.html` with no `Cache-Control` header) and doesn't expose an `OnPrepareResponse` hook. To set cache headers on `/`, `/assets`, and client-side fallback routes, add this `using` directive at the top of `Program.cs`:

```csharp
using Microsoft.Extensions.FileProviders;
```

Then replace the `app.UseBifrostSpa(...)` line in the production pipeline above with this block. If you set `AssetDirectory` to `"spa-dist"` earlier, use `"spa-dist"` in `spaRoot` instead of `"wwwroot"`:

```csharp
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
        if (ctx.Context.Request.Path.StartsWithSegments("/assets", StringComparison.OrdinalIgnoreCase))
        {
            // Only safe when your bundler writes content-hashed filenames into /assets.
            ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        }
    },
});

app.UseBifrostSpa(spa =>
{
    spa.AssetDirectory = spaRoot;
    spa.AddExcludedPathPrefix("/error");
});
```

`samples/HostedSpa/spa/vite.config.ts` disables filename hashes via `rollupOptions.output` (`assets/index.js` and `assets/[name].js`), so remove that override before applying this block to the sample. If browsers keep serving stale JavaScript after a deploy, either `index.html` is being cached or `immutable` caching is active on unhashed filenames.

### Reverse proxy with nginx

Because the SPA and `/graphql` share one origin and process, your reverse proxy needs only a single upstream with no path split between an API service and a static-site service. Use this nginx configuration as a starting point and adjust the server name, TLS paths, and upstream address for your environment:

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

## Hide controls a user may not use

Instead of duplicating authorization rules in frontend code, query BifrostQL's `_grants` and `_dbSchema` discovery fields (see [Ask first](/BifrostQL/guides/authorization/#ask-first)) with `@bifrostql/react` (requires `react`, `react-dom`, and `@tanstack/react-query` as peer dependencies):

```bash
npm install @bifrostql/react
```

Inside a `BifrostProvider`, `usePolicy(table, { identity })` exposes table and column permission checks, where `identity` is any value that names the signed-in user, such as the user id (see [React Hooks and Tables](/BifrostQL/guides/react-hooks/) for the full list of returned members):

```tsx
import { usePolicy } from '@bifrostql/react';

function OrderActions({ userId }: { userId: string | null }) {
  const { can, writable, refresh } = usePolicy('orders', { identity: userId });

  return (
    <div>
      <input name="status" readOnly={!writable('status')} />
      {can('create') && <button type="submit">Create order</button>}
      <button type="button" onClick={() => void refresh()}>
        Refresh permissions
      </button>
    </div>
  );
}
```

While permissions are loading, on error, or for a table the server doesn't expose, every check returns `false`, so the create button stays hidden and the `status` field stays visible but read-only. A permission answer is cached per `identity`, so going back to an `identity` that was asked before reuses the earlier answer; call `refresh()` to ask again. Hiding a control is a convenience; the server enforces the rule.

## Runnable sample: `samples/HostedSpa`

[`samples/HostedSpa`](https://github.com/standardbeagle/BifrostQL/tree/main/samples/HostedSpa) is a complete Membership Manager app hosted in one ASP.NET process with prebuilt assets already in `samples/HostedSpa/wwwroot`. It moves the playground to `/playground`, serves client UI metadata via `UseBifrostAppMetadata()`, and controls table access with policy metadata. It also sets `BifrostQL:DisableAuth` to `true` to turn off BifrostQL's own token gate, leaving `UseBifrostLocalAuth()` (mounted after `UseBifrostQL()` and before `UseBifrostSpa()`) to handle cookie sign-in so the two don't conflict.

Because `DisableAuth` is `true`, `/graphql` has no login gate of its own, so a policy action without brackets such as `policy-actions: read` is open to everyone, signed in or not. To require a sign-in on the other tables, `Program.cs` gives each login the `signed-in` grant, and every action the policy opens on every table except `widgets` names a grant (such as `read[signed-in]`, `create[signed-in]`, and `delete[events.manage]`). As a result, a caller without a login can read `widgets` (Sprocket, Gear, and Cog) and nothing else. Asking for `members` without signing in is refused with `"Access denied by authorization policy."` (error code `ACCESS_DENIED`). If you copy this sample, every action that needs a sign-in must name a grant in brackets, on each table: `read`, `create`, `update`, and `delete` alike. Brackets belong to an action, so with `read[signed-in],create`, anyone can still create.

The sample targets multiple frameworks, so pass `--framework` to start the host from the repository root. Because it has no `launchSettings.json`, ASP.NET Core listens on `http://localhost:5000` by default, matching the proxy target in `spa/vite.config.ts` for `/graphql`, `/_app-metadata`, and `/auth`:

```bash
dotnet run --project samples/HostedSpa --framework net10.0
```

Open `http://localhost:5000/` in a browser to see the `"Sign in to Membership Manager"` form with username and password inputs, a **Sign in** button, and **First-run setup**. Deep client-side routes such as `/dashboard/orders/42` serve the same SPA, and `/playground` opens GraphiQL.

You only need pnpm if you want to edit the frontend. Because the sample SPA uses pnpm `workspace:*` dependencies, run Vite from the repository root for hot module reload:

```bash
pnpm install
pnpm --sort --filter "membership-manager-spa^..." build
pnpm --dir samples/HostedSpa/spa dev
```

To rebuild the static assets into `samples/HostedSpa/wwwroot` instead of running the dev server, run `pnpm --sort --filter "membership-manager-spa..." build`.

## Reference: `UseBifrostSpa` and `BifrostSpaOptions`

```csharp
public static IApplicationBuilder UseBifrostSpa(
    this IApplicationBuilder app,
    Action<BifrostSpaOptions>? configure = null)
```

| Member | Default | Behavior |
| --- | --- | --- |
| `AssetDirectory` | `null` (host `wwwroot`) | `UseBifrostSpa` serves built SPA files and `index.html` from this folder instead of `wwwroot`. |
| `ExcludedPathPrefixes` | `/graphql`, `/api`, `/health`, `/hooks` | Requests under these prefixes bypass the `index.html` fallback; the property is settable if you want to replace the defaults. |
| `AddExcludedPathPrefix(string prefix)` | None | This method appends another server prefix without replacing the defaults and returns the options instance for chaining. |

`UseBifrostSpa` validates its configuration at startup:

| Exception | Cause |
| --- | --- |
| `InvalidOperationException` | The host has no `wwwroot` folder and `AssetDirectory` is unset; the message names the missing folder. |
| `DirectoryNotFoundException` | The folder named in `AssetDirectory` doesn't exist. |
| `ArgumentException` | Passing a null, empty, or whitespace prefix to `AddExcludedPathPrefix` throws `"Prefix must not be empty."` |

## Related

- [`samples/HostedSpa`](https://github.com/standardbeagle/BifrostQL/tree/main/samples/HostedSpa): The Membership Manager app combines `UseBifrostSpa`, local cookie sign-in, app metadata, and policy-driven queries in one host.
- [Configuration reference](/BifrostQL/reference/configuration/): Look up `Playground`, `DisableAuth`, and every other `BifrostQL` appsettings key when you tune `appsettings.json`.
- [Host options reference](/BifrostQL/reference/host-options/): Registration methods and middleware defaults live here once you move beyond `BindStandardConfig`.
- [Authentication](/BifrostQL/guides/authentication/): Configure JWT bearer tokens and auth gates here.
- [Authorization policies](/BifrostQL/guides/authorization/): Server-enforced grants, row scoping, and `_grants` / `_dbSchema` discovery are covered in detail here.
- [React Hooks and Tables](/BifrostQL/guides/react-hooks/): Wire up `BifrostProvider`, `@bifrostql/react` hooks, and `BifrostTable` in your frontend here.
