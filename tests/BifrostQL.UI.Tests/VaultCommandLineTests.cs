using System.CommandLine;
using BifrostQL.UI.Vault;
using FluentAssertions;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// The <c>--vault</c> option is declared once on the root command and read by every
/// vault subcommand. Option order must not matter: <c>vault add x --vault p</c> was
/// refused with "Unrecognized command or argument" while <c>--vault p vault add x</c>
/// worked, and the headless banner points users at the first form.
/// </summary>
[Collection(ConsoleCollection.Name)]
public sealed class VaultCommandLineTests : IDisposable
{
    private readonly string _dir = Path.Join(
        Path.GetTempPath(), "bifrost-vault-cli-test-" + Guid.NewGuid().ToString("N"));

    private string VaultPath => Path.Join(_dir, "vault.json.enc");

    public VaultCommandLineTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        // Nothing here holds a file open once a test ends, so a failed delete is a real fault.
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    // The same shape Program.cs builds: the option on the root, the vault command under it.
    private static RootCommand BuildRoot()
    {
        var vaultPath = VaultCommands.CreateVaultPathOption();
        var root = new RootCommand("test") { vaultPath };
        root.Add(VaultCommands.CreateVaultCommand(vaultPath));
        return root;
    }

    [Theory]
    [InlineData(true)]  // vault add name --vault <path> ...
    [InlineData(false)] // --vault <path> vault add name ...
    public async Task VaultAdd_AcceptsVaultPathBeforeOrAfterTheSubcommand(bool vaultAfterSubcommand)
    {
        string[] add = ["vault", "add", "cli-entry", "--provider", "sqlite", "--host", "/tmp/app.db"];
        string[] args = vaultAfterSubcommand
            ? [.. add, "--vault", VaultPath]
            : ["--vault", VaultPath, .. add];

        var parse = BuildRoot().Parse(args);
        parse.Errors.Select(e => e.Message).Should().BeEmpty();

        var exit = await parse.InvokeAsync();

        exit.Should().Be(0);
        var vault = await VaultStore.Load(VaultPath);
        vault.Servers.Should().ContainSingle(s => s.Name == "cli-entry");
    }

    private async Task<(int Exit, string Out, string Error)> Run(params string[] args)
    {
        var (stdout, stderr) = (Console.Out, Console.Error);
        using var output = new StringWriter();
        using var error = new StringWriter();
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            var exit = await BuildRoot().Parse([.. args, "--vault", VaultPath]).InvokeAsync();
            return (exit, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
    }

    private Task Save(string password) => VaultStore.Save(
        new VaultData { Servers = [new VaultServer("db", "sqlserver", "h", 1433, "app", "sa", password, null, null, [])] },
        VaultPath);

    [Theory]
    [InlineData("remove")]
    [InlineData("export")]
    public async Task A_server_that_is_not_in_the_vault_fails_the_command(string sub)
    {
        await Save("hunter2");

        var (exit, _, error) = await Run("vault", sub, "missing");

        exit.Should().Be(1);
        error.Should().Contain("'missing' not found");
    }

    [Theory]
    [InlineData("export", "--format", "json")]
    [InlineData("export", "--format", "env")]
    [InlineData("list", "--json")]
    public async Task Output_that_carries_passwords_is_announced_on_stderr_only(params string[] sub)
    {
        await Save("hunter2");

        var (exit, output, error) = await Run(["vault", .. sub]);

        exit.Should().Be(0);
        output.Should().Contain("hunter2").And.NotContain("Warning");
        error.Should().Contain("passwords in plain text");
    }

    [Theory]
    [InlineData("list")]
    [InlineData("remove", "x")]
    [InlineData("export")]
    public void EveryVaultSubcommand_ReadsTheVaultPathAfterTheSubcommand(string sub, string? arg = null)
    {
        string[] args = arg is null
            ? ["vault", sub, "--vault", VaultPath]
            : ["vault", sub, arg, "--vault", VaultPath];

        var parse = BuildRoot().Parse(args);

        parse.Errors.Select(e => e.Message).Should().BeEmpty();
        parse.GetValue<string?>("--vault").Should().Be(VaultPath);
    }
}

/// <summary>Tests that swap the process-wide console writers run alone.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConsoleCollection
{
    public const string Name = "Console";
}
