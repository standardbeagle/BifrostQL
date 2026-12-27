# BifrostQL.Oidc

OpenID Connect login and JWT bearer tokens for a BifrostQL server.

```csharp
builder.Services.AddBifrostQL(options => options
    .AddOidc()
    .BindStandardConfig(builder.Configuration));
```

The `JwtSettings` section decides what is registered:

- `JwtSettings:ClientId` turns on the provider login.
- `JwtSettings:Bearer` turns on bearer-token validation.

An app with either setting and without `AddOidc()` does not start. `AddBifrostEndpoints` takes the
same call.

Local accounts, claim mappers and an app that registers its own `AddJwtBearer` do not need this
package.

Guide: <https://standardbeagle.github.io/BifrostQL/guides/authentication/>
