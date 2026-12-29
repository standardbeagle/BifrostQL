---
title: "Upgrading to 0.5"
description: "Move a BifrostQL host from 0.4 to 0.5: add the packages for Claude, NATS, gRPC and OIDC sign-in, target .NET 10 or 11, and recompile."
---

BifrostQL 0.5 takes four features out of `BifrostQL.Core` and `BifrostQL.Server`, so an app installs
their client libraries only when it uses them. It also drops .NET 9.

An app that uses none of the four targets .NET 10 or 11, recompiles, and checks the
[database drivers](#database-drivers).

This page covers what 0.5 itself changes. From a version before 0.4.61 you also get the changes of the
versions between, listed in the [changelog](/BifrostQL/reference/changelog/). The one to plan for: every host
now registers ASP.NET Core Data Protection, which seals the addresses of file downloads. Several hosts
behind one address must [share its keys](/BifrostQL/guides/file-storage/#set-up-the-host-and-the-store).

## Steps

1. Target `net10.0` or `net11.0`. The packages no longer hold a `net9.0` build.
2. Set every `BifrostQL.*` package to the same 0.5 version. Each requires exactly its
   own version of the others. NuGet stops on a mixed set with NU1107, but only warns with NU1608 when
   your project names both packages itself. To make that an error too, add
   `<WarningsAsErrors>$(WarningsAsErrors);NU1608</WarningsAsErrors>` to the project.
3. Add the package and the call for each feature the app uses, from the table below.
4. Rebuild. Types moved between assemblies, so a library compiled against 0.4 does not run on 0.5.
5. Start the app once with its production settings. Settings that ask for a missing package stop the
   app at startup, with an error that names the package and the call.

## What to add

| Your app uses | Package | Call |
|---|---|---|
| `UseBifrostChat` with the built-in Claude provider | `BifrostQL.Anthropic` | `builder.Services.AddBifrostAnthropic()` |
| `Cdc:NatsUrl` | `BifrostQL.Nats` | `builder.Services.AddBifrostNats()` |
| `AddBifrostGrpc` and `MapBifrostGrpcAsync` | `BifrostQL.Grpc` | none; the calls and their namespace are the same |
| `JwtSettings:ClientId` (provider login) or `JwtSettings:Bearer` (bearer tokens) | `BifrostQL.Oidc` | `options.AddOidc()` |

`AddOidc()` goes on the same options as the rest of the configuration:

```csharp
builder.Services.AddBifrostQL(options => options
    .AddOidc()
    .BindStandardConfig(builder.Configuration));
```

`AddBifrostEndpoints` takes the same call.

These need no new package:

- local accounts (`AddBifrostLocalAuth`)
- claim mappers (`AddBifrostOidcClaimMappers`, `JwtSettings:Mapper`)
- an app that calls `AddAuthentication().AddJwtBearer(...)` itself
- your own `IChatCompletionService` or `IEventSink`
- webhook and Postmark delivery

## Without the package

| Setting or call | What happens |
|---|---|
| `JwtSettings:ClientId` or `JwtSettings:Bearer`, auth on | The app does not start. The error names `BifrostQL.Oidc`. |
| `Cdc:NatsUrl` | The app does not start. The error names `BifrostQL.Nats`. |
| `UseBifrostChat` with no completion service registered | The app does not start. The error names `BifrostQL.Anthropic`. |
| `AddBifrostGrpc` | The app does not compile. |

## Libraries that no longer come along

An app that used one of these without referencing it got it through BifrostQL. Add the reference
yourself if the build now misses a type:

- `Anthropic`
- `NATS.Client.JetStream` and `NATS.Client.Core`
- `Grpc.AspNetCore.Server` and `Grpc.Reflection`
- `Microsoft.AspNetCore.Authentication.JwtBearer`, for example for your own `AddJwtBearer`
  (add `Microsoft.Bcl.Cryptography` 10.0.16 as well: on its own it brings 10.0.2, which NuGet audit reports)
- `Microsoft.AspNetCore.Authentication.OpenIdConnect`
- the `Microsoft.IdentityModel.*` packages

## Database drivers

BifrostQL 0.5 moves to new major versions of two drivers. The points most likely to matter:

**PostgreSQL, [Npgsql 11](https://www.npgsql.org/doc/release-notes/11.0.html):**

- Multiplexing is gone. Remove `Multiplexing` and `Write Coalescing Buffer Threshold Bytes` from the
  connection string, even when multiplexing was off.
- `Npgsql.DependencyInjection` is part of Npgsql now. Remove a separate reference to it.

**SQL Server, [Microsoft.Data.SqlClient 8](https://github.com/dotnet/SqlClient/tree/main/release-notes/8.0):**

- `MultiSubnetFailover` is on by default for TCP. A server you reach only through the Named Pipes
  fallback needs the `np:` prefix or `MultiSubnetFailover=false`.
- Waiting for a pooled connection counts against `Connect Timeout`, so an app under load can time out
  sooner. Raise the timeout if it does.
- SQL Server 2005 is no longer supported.

## Changed claim names

BifrostQL reads both the short and the long name of a claim, such as `email` and
`http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress`. It now keeps that list itself.
An app that adds entries to `JwtSecurityTokenHandler.DefaultInboundClaimTypeMap` or
`JsonWebTokenHandler.DefaultInboundClaimTypeMap` has to name such a claim in an `OidcClaimMapping`.
The standard entries work as before.

## Your own `oauth2` login

An app that registers its own `AddOpenIdConnect("oauth2", ...)`, without `JwtSettings:ClientId`, and sets
`JwtSettings:RetainRequestUrl: true` calls `options.AddOidc()` too. BifrostQL then knows the provider's
callback path and does not keep it as the address to return to.

## Our own builds

| Build | Includes |
|---|---|
| Docker image (`BifrostQL.Host`) | Claude, NATS, OIDC |
| Desktop app (`bifrostui`) | Claude |
| `bifrost` command-line tool | NATS |
| Project template | none of the four |

## Newly published

`BifrostQL.Mcp` (the MCP server) and `BifrostQL.Aws` (S3 file storage) are on NuGet from this
version on. An app that referenced them from source can use the packages instead.
