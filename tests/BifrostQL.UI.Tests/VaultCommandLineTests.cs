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
