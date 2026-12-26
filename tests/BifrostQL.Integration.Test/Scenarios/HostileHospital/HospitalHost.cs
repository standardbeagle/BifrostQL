using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Mcp;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Grpc;
using BifrostQL.Server.OData;
using BifrostQL.Server.Pgwire;
using BifrostQL.Server.Resp;
using BifrostQL.Sqlite;
using BifrostQL.Tests.Shared;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace BifrostQL.Integration.Test.Scenarios.HostileHospital;

/// <summary>
/// The scenario's identity provider: HS256 bearer tokens for the web front doors, and the same
/// claims behind the pgwire and RESP logins (which authenticate with a password, not a token).
/// <para>On SQL Server and PostgreSQL the database is the authority: honest tokens carry only
/// <c>sub</c> and <c>email</c>, and <c>hospital_ctx</c> loads tenant, ward and roles. The
/// attacker's token there LIES, claiming hospital 1 and ward 20; the function must override it.
/// On MySQL and SQLite the token carries tenant, ward and roles itself.</para>
/// </summary>
internal static class HospitalIdentity
{
    public const string Issuer = "https://idp.hostile-hospital.test";
    public const string Audience = "hostile-hospital-ehr";
    public const string SigningKey = "hostile-hospital-signing-key-0123456789abcdef";
    public const string Password = "correct horse battery staple";

    private static IEnumerable<(string Type, string Value)> ClaimPairs(HospitalCaller caller, bool databaseIsAuthority)
    {
        yield return ("sub", caller.Subject);
        yield return ("email", caller.Email);
        yield return ("email_verified", "true");
        if (databaseIsAuthority)
        {
            if (caller == HospitalCaller.Attacker)
            {
                // Forged: the token says St. Paranoia, ward 20. hospital_ctx says Mercy Malice, ward 10.
                yield return (LocalAuthClaims.Tenant, HospitalWorld.Paranoia.ToString());
                yield return ("ward_id", "20");
            }
            yield break;
        }
        yield return (LocalAuthClaims.Tenant, caller.HospitalId.ToString());
        if (caller.WardId is { } ward)
            yield return ("ward_id", ward.ToString());
        foreach (var role in caller.Roles)
            yield return ("role", role);
    }

    public static string Token(HospitalCaller caller, bool databaseIsAuthority)
    {
        var claims = new Dictionary<string, object>();
        foreach (var group in ClaimPairs(caller, databaseIsAuthority).GroupBy(c => c.Type))
            claims[group.Key] = group.Count() == 1 ? group.Single().Value : group.Select(g => g.Value).ToArray();
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            Claims = claims,
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)), SecurityAlgorithms.HmacSha256),
        });
    }

    /// <summary>The principal a password login maps to: the inbound-mapped form of the token's claims.</summary>
    public static ClaimsPrincipal Principal(HospitalCaller caller, bool databaseIsAuthority, string authenticationType)
    {
        var claims = ClaimPairs(caller, databaseIsAuthority).Select(c => c.Type switch
        {
            "sub" => new Claim(ClaimTypes.NameIdentifier, c.Value),
            "email" => new Claim(ClaimTypes.Email, c.Value),
            "role" => new Claim(ClaimTypes.Role, c.Value),
            _ => new Claim(c.Type, c.Value),
        });
        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType));
    }

    public static X509Certificate2 SelfSignedCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }
}

/// <summary>pgwire logins: user name = the caller's key, one shared password, the caller's claims.</summary>
internal sealed class HospitalPgCredentials : IPgCredentialStore
{
    private readonly Dictionary<string, PgLogin> _logins;

    public HospitalPgCredentials(bool databaseIsAuthority)
    {
        var verifier = PgScramVerifier.Derive(HospitalIdentity.Password);
        _logins = HospitalCaller.All.ToDictionary(c => c.Key,
            c => new PgLogin(verifier, HospitalIdentity.Principal(c, databaseIsAuthority, "pgwire")), StringComparer.Ordinal);
    }

    public Task<PgLogin?> FindAsync(string username, CancellationToken cancellationToken)
        => Task.FromResult(_logins.TryGetValue(username, out var login) ? login : null);
}

/// <summary>RESP logins, same identities as <see cref="HospitalPgCredentials"/>.</summary>
internal sealed class HospitalRespCredentials : IRespCredentialStore
{
    private readonly Dictionary<string, RespLogin> _logins;

    public HospitalRespCredentials(bool databaseIsAuthority)
    {
        var hasher = new PasswordHasher<string>();
        _logins = HospitalCaller.All.ToDictionary(c => c.Key,
            c => new RespLogin(hasher.HashPassword(c.Key, HospitalIdentity.Password),
                HospitalIdentity.Principal(c, databaseIsAuthority, "resp")), StringComparer.Ordinal);
    }

    public Task<RespLogin?> FindAsync(string username, CancellationToken cancellationToken)
        => Task.FromResult(_logins.TryGetValue(username, out var login) ? login : null);
}

/// <summary>
/// One running HostileHospital deployment: a scratch database seeded from <see cref="HospitalWorld"/>
/// behind the production registrar on a real Kestrel host, with every front door the scenario attacks
/// mounted at once: GraphQL (bearer JWT), OData, MCP over Streamable HTTP, gRPC (h2c), pgwire (TLS +
/// SCRAM) and RESP (TLS + AUTH), writes enabled on every door that has them.
/// </summary>
internal sealed class HospitalHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly TestDatabase? _database;
    private readonly SqliteConnection? _sqliteKeepAlive;
    private readonly string? _sqlitePath;

    private HospitalHost(WebApplication app, HospitalSchema schema, string connectionString, TestDatabase? database,
        SqliteConnection? keepAlive, string? sqlitePath, int httpPort, int grpcPort, int pgPort, int respPort)
    {
        _app = app;
        Schema = schema;
        ConnectionString = connectionString;
        _database = database;
        _sqliteKeepAlive = keepAlive;
        _sqlitePath = sqlitePath;
        HttpPort = httpPort;
        GrpcPort = grpcPort;
        PgPort = pgPort;
        RespPort = respPort;
    }

    public HospitalSchema Schema { get; }
    public HospitalEngine Engine => Schema.Engine;
    public string ConnectionString { get; }
    public int HttpPort { get; }
    public int GrpcPort { get; }
    public int PgPort { get; }
    public int RespPort { get; }
    public IServiceProvider Services => _app.Services;
    public bool DatabaseIsAuthority => Schema.HasUserContextFunction;
    public Uri HttpBase => new($"http://127.0.0.1:{HttpPort}");

    public string Token(HospitalCaller caller) => HospitalIdentity.Token(caller, DatabaseIsAuthority);

    public static bool Available(HospitalEngine engine) => engine switch
    {
        HospitalEngine.SqlServer => TestDatabases.IsConfigured(TestEngine.SqlServer),
        HospitalEngine.Postgres => TestDatabases.IsConfigured(TestEngine.Postgres),
        HospitalEngine.MySql => TestDatabases.IsConfigured(TestEngine.MySql),
        _ => true,
    };

    public static string SkipReason(HospitalEngine engine) => engine switch
    {
        HospitalEngine.SqlServer => TestDatabases.NotConfiguredReason(TestEngine.SqlServer),
        HospitalEngine.Postgres => TestDatabases.NotConfiguredReason(TestEngine.Postgres),
        HospitalEngine.MySql => TestDatabases.NotConfiguredReason(TestEngine.MySql),
        _ => "",
    };

    public static async Task<HospitalHost> StartAsync(HospitalEngine engine, string purpose,
        Func<HospitalSchema, string[]>? metadata = null)
    {
        RegisterFactories();
        TestDatabase? database = null;
        SqliteConnection? keepAlive = null;
        string? sqlitePath = null;
        string connectionString;
        string provider;
        switch (engine)
        {
            case HospitalEngine.SqlServer:
                database = await TestDatabases.CreateAsync(TestEngine.SqlServer, "hostile_hospital_" + purpose);
                connectionString = database.ConnectionString;
                provider = "sqlserver";
                break;
            case HospitalEngine.Postgres:
                database = await TestDatabases.CreateAsync(TestEngine.Postgres, "hostile_hospital_" + purpose);
                connectionString = database.ConnectionString;
                provider = "postgres";
                break;
            case HospitalEngine.MySql:
                database = await TestDatabases.CreateAsync(TestEngine.MySql, "hostile_hospital_" + purpose);
                connectionString = database.ConnectionString;
                provider = "mysql";
                break;
            default:
                sqlitePath = Path.Combine(Path.GetTempPath(), $"hostile_hospital_{purpose}_{Guid.NewGuid():N}.db");
                connectionString = $"Data Source={sqlitePath};Foreign Keys=True";
                keepAlive = new SqliteConnection(connectionString);
                await keepAlive.OpenAsync();
                provider = "sqlite";
                break;
        }

        var schema = HospitalSchema.For(engine, database?.Name);
        try
        {
            await using (var conn = Open(engine, connectionString))
            {
                await conn.OpenAsync();
                foreach (var statement in schema.Ddl().Concat(schema.Seed()))
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = statement;
                    await cmd.ExecuteNonQueryAsync();
                }
            }

            var (app, ports) = await LoopbackPort.StartWithRetryAsync(async () =>
            {
                var probed = ProbeFour();
                var built = Build(schema, connectionString, provider, probed, metadata?.Invoke(schema));
                try
                {
                    await built.StartAsync();
                }
                catch
                {
                    await built.DisposeAsync();
                    throw;
                }
                return (built, probed);
            });
            return new HospitalHost(app, schema, connectionString, database, keepAlive, sqlitePath,
                ports.Http, ports.Grpc, ports.Pg, ports.Resp);
        }
        catch
        {
            if (keepAlive is not null) await keepAlive.DisposeAsync();
            if (database is not null) await database.DisposeAsync();
            throw;
        }
    }

    private static (int Http, int Grpc, int Pg, int Resp) ProbeFour()
    {
        var (a, b) = LoopbackPort.ProbePair();
        int c, d;
        do { (c, d) = LoopbackPort.ProbePair(); } while (c == a || c == b || d == a || d == b);
        return (a, b, c, d);
    }

    private static void RegisterFactories()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
    }

    /// <summary>
    /// The production wiring, written the way a host's Program.cs would be: configuration-bound
    /// <c>AddBifrostQL</c> with a <c>JwtSettings:Bearer</c> section, then each front door's own
    /// registration, mounted after <c>UseBifrostQL</c>.
    /// </summary>
    internal static WebApplication Build(HospitalSchema schema, string connectionString, string provider,
        (int Http, int Grpc, int Pg, int Resp) ports, IReadOnlyList<string>? metadataOverride = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        var settings = new Dictionary<string, string?>
        {
            ["BifrostQL:Path"] = "/graphql",
            ["BifrostQL:Provider"] = provider,
            ["ConnectionStrings:bifrost"] = connectionString,
            // The interactive OIDC login is never challenged by these API callers; its settings only have to exist.
            ["JwtSettings:Authority"] = HospitalIdentity.Issuer,
            ["JwtSettings:ClientId"] = "hostile-hospital-ui",
            ["JwtSettings:ClientSecret"] = "unused",
            ["JwtSettings:Bearer:Issuer"] = HospitalIdentity.Issuer,
            ["JwtSettings:Bearer:Audience"] = HospitalIdentity.Audience,
            ["JwtSettings:Bearer:SigningKey"] = HospitalIdentity.SigningKey,
        };
        var metadata = metadataOverride ?? schema.Metadata();
        for (var i = 0; i < metadata.Count; i++)
            settings[$"BifrostQL:Metadata:{i}"] = metadata[i];
        builder.Configuration.AddInMemoryCollection(settings);

        var databaseIsAuthority = schema.HasUserContextFunction;
        var certificate = HospitalIdentity.SelfSignedCertificate();

        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, ports.Http));
        builder.Services.AddBifrostQL(o => o
            .AddOidc()
            .BindStandardConfig(builder.Configuration)
            .AddODataEndpoint(od =>
            {
                od.ContinuationTokenSecret = "hostile-hospital-odata-continuation-secret-0123";
                od.DefaultPageSize = 5;
                od.MaxPageSize = 5;
            }));

        builder.Services.AddBifrostGrpc(o =>
        {
            o.Port = ports.Grpc;
            o.EnableWrites = true;
            o.ListPageSize = 4;
            o.PageTokenSecret = "hostile-hospital-grpc-page-token-secret-0123456789";
        });
        builder.Services.AddBifrostPgwire(o =>
        {
            o.Port = ports.Pg;
            o.ServerCertificate = certificate;
        });
        builder.Services.AddSingleton<IPgCredentialStore>(new HospitalPgCredentials(databaseIsAuthority));
        builder.Services.AddBifrostResp(o =>
        {
            o.Port = ports.Resp;
            o.ServerCertificate = certificate;
            o.EnableWrites = true;
            o.MaxAuthAttemptsPerAccount = 1000;
        });
        builder.Services.AddSingleton<IRespCredentialStore>(new HospitalRespCredentials(databaseIsAuthority));

        IServiceProvider? root = null;
        builder.Services.AddAuthorization();
        builder.Services.AddBifrostMcpHttp(new McpAuthOptions
        {
            Mode = McpAuthMode.Bearer,
            EnableWrites = true,
            // The /mcp route is authorized against the JWT scheme, so the request's principal is
            // the validated token: hand it over rather than validating a second time.
            ValidateBearerToken = _ =>
            {
                var user = root?.GetService<IHttpContextAccessor>()?.HttpContext?.User;
                return user?.Identity?.IsAuthenticated == true ? user : null;
            },
        });

        var app = builder.Build();
        root = app.Services;
        app.UseRouting();
        app.UseBifrostQL();
        app.UseBifrostOData();
        app.UseAuthorization();
        app.MapBifrostMcp("/mcp").RequireAuthorization(new AuthorizeAttribute
        {
            AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme,
        });
        app.MapBifrostGrpcAsync().GetAwaiter().GetResult();
        return app;
    }

    // ------------------------------------------------------------------ direct database access (the oracle's side door)

    public async Task<object?> ScalarAsync(string sql)
    {
        await using var conn = Open(Engine, ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var value = await cmd.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    public async Task<long> CountAsync(string logicalTable, string where)
        => Convert.ToInt64(await ScalarAsync($"SELECT COUNT(*) FROM {Schema.Sql(logicalTable)} WHERE {where}"));

    public async Task<List<Dictionary<string, object?>>> RowsAsync(string sql)
    {
        await using var conn = Open(Engine, ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    public Task ExecAsync(string sql) => ExecAsync(Engine, ConnectionString, sql);

    private static System.Data.Common.DbConnection Open(HospitalEngine engine, string cs) => engine switch
    {
        HospitalEngine.SqlServer => new Microsoft.Data.SqlClient.SqlConnection(cs),
        HospitalEngine.Postgres => new Npgsql.NpgsqlConnection(cs),
        HospitalEngine.MySql => new MySqlConnector.MySqlConnection(cs),
        _ => new SqliteConnection(cs),
    };

    private static async Task ExecAsync(HospitalEngine engine, string cs, string sql)
    {
        await using var conn = Open(engine, cs);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        if (_sqliteKeepAlive is not null)
        {
            await _sqliteKeepAlive.DisposeAsync();
            SqliteConnection.ClearAllPools();
        }
        if (_sqlitePath is not null)
            foreach (var f in new[] { _sqlitePath, _sqlitePath + "-wal", _sqlitePath + "-shm" })
                if (File.Exists(f)) File.Delete(f);
        if (_database is not null)
            await _database.DisposeAsync();
    }
}
