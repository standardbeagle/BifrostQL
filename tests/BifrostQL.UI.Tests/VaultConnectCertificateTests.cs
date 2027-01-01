using System.Net.Http;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.SqlServer;
using BifrostQL.TestDb;
using BifrostQL.UI.Vault;
using BifrostQL.UI.Web;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// A saved SQL Server with a self-signed certificate (the test container's) is refused by the
/// probe, whose message was SqlClient's "pre-login handshake ... error: 35". The connect has to
/// say the certificate was not trusted and name the setting, and still refuse.
/// </summary>
public sealed class VaultConnectCertificateTests
{
    [Fact]
    public async Task An_untrusted_certificate_is_named_with_its_setting_and_binds_nothing()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        var server = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("BIFROST_TEST_SQLSERVER"));
        var endpoint = server.DataSource.Split(',');
        var directory = Directory.CreateTempSubdirectory("bifrost-vault-cert-");
        try
        {
            var state = new ConnectionState { VaultPath = Path.Join(directory.FullName, "vault.enc") };
            await VaultStore.Save(new VaultData
            {
                Servers = [new VaultServer("strict", "sqlserver", endpoint[0], endpoint.Length > 1 ? int.Parse(endpoint[1]) : 1433, "master", server.UserID, server.Password, null, null, [])],
            }, state.VaultPath);
            await using var tunnel = new SshTunnelManager();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            await using var app = builder.Build();
            app.MapVaultEndpoints(state, tunnel);
            await app.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

            using var content = new StringContent(JsonSerializer.Serialize(new { name = "strict" }), Encoding.UTF8, "application/json");
            var response = await client.PostAsync("/api/vault/connect", content);
            var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString();

            error.Should().Contain("certificate was not trusted")
                .And.Contain("Trust Server Certificate").And.Contain("--trust-server-certificate");
            state.Active.Should().BeNull("validation is not weakened");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Listing_databases_names_an_untrusted_certificate_too()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        var strict = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("BIFROST_TEST_SQLSERVER"))
        {
            TrustServerCertificate = false,
            Encrypt = SqlConnectionEncryptOption.Mandatory,
        };
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapConnectionEndpoints(new ConnectionState());
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var content = new StringContent(JsonSerializer.Serialize(new { connectionString = strict.ConnectionString, provider = "sqlserver" }), Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/databases", content);
        var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString();

        error.Should().Contain("certificate was not trusted").And.Contain("Trust Server Certificate")
            .And.NotContain("pre-login handshake");
    }
}
