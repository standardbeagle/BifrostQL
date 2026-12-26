using System.Text.Json;
using BifrostQL.Tool.Commands;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Tool.Test;

/// <summary>
/// An option the parser doesn't know stays among the positional arguments, and the implicit serve
/// takes those for a server, a database or a file. So <c>bifrost --help</c> failed as an unknown file.
/// </summary>
public class HelpAndUnknownOptionTests
{
    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("help")]
    [InlineData("serve", "--help")]
    [InlineData("db.corp", "appdb", "-h")]
    public async Task Help_PrintsTheUsageAndSucceeds(params string[] args)
    {
        var (exit, text) = await RunAsync(json: false, args);

        exit.Should().Be(0);
        text.Should().Contain("Usage: bifrost <command> [options]").And.Contain("--help, -h")
            .And.NotContain("No connection configured");
    }

    [Fact]
    public async Task Help_InJsonMode_ListsTheCommands()
    {
        var (exit, text) = await RunAsync(json: true, "--help", "--json");

        exit.Should().Be(0);
        JsonDocument.Parse(text).RootElement.GetProperty("commands").GetArrayLength().Should().Be(1);
    }

    [Theory]
    [InlineData("--no-such-option", "--no-such-option")]
    [InlineData("--no-such-option", "serve", "--no-such-option")]
    [InlineData("--no-such-option", "db.corp", "--no-such-option")]
    [InlineData("--config", "--config")]
    public async Task UnknownOption_IsNamedAsAnOption(string option, params string[] args)
    {
        var (exit, text) = await RunAsync(json: false, args);

        exit.Should().Be(1);
        text.Should().Contain($"'{option}' is not a known option").And.NotContain("not a recognized file");
    }

    [Fact]
    public async Task MissingFile_IsStillNamedAsAFile()
    {
        var (exit, text) = await RunAsync(json: false, "no-such-file.json");

        exit.Should().Be(1);
        text.Should().Contain("'no-such-file.json' is not a recognized file.");
    }

    private static async Task<(int Exit, string Text)> RunAsync(bool json, params string[] args)
    {
        var writer = new StringWriter();
        var router = new CommandRouter().Register(new ServeCommand());
        var exit = await router.ExecuteAsync(ToolConfig.Parse(args), new OutputFormatter(writer, json, supportsAnsi: false));
        return (exit, writer.ToString());
    }
}
