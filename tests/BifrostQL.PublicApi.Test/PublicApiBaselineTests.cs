using System.Reflection;
using System.Runtime.CompilerServices;
using PublicApiGenerator;
using Xunit;

namespace BifrostQL.PublicApi.Test;

/// <summary>
/// Compares the public API of every library package with its approved text in <c>Approved/</c>,
/// so a pull request shows each public type or member it adds, changes or removes.
///
/// <para>Run with <c>BIFROST_UPDATE_PUBLIC_API=1</c> to rewrite the approved text after an
/// intended change. The text is the same on every target framework: a member that exists on one
/// framework only fails the other rounds of the release tier.</para>
/// </summary>
public sealed class PublicApiBaselineTests
{
    private const string UpdateVariable = "BIFROST_UPDATE_PUBLIC_API";

    // Not listed: BifrostQL.Tool, a command-line tool without an API, and the apps.
    private static readonly string[] Packages =
    [
        "BifrostQL.Abstractions",
        "BifrostQL.Anthropic",
        "BifrostQL.Aws",
        "BifrostQL.Core",
        "BifrostQL.Grpc",
        "BifrostQL.Mcp",
        "BifrostQL.MySql",
        "BifrostQL.Nats",
        "BifrostQL.Ngsql",
        "BifrostQL.Oidc",
        "BifrostQL.Server",
        "BifrostQL.Sqlite",
        "BifrostQL.SqlServer",
    ];

    public static TheoryData<string> PackageNames => new(Packages);

    [Theory]
    [MemberData(nameof(PackageNames))]
    public void PublicApi_MatchesTheApprovedText(string package)
    {
        var actual = Assembly.Load(package).GeneratePublicApi(new ApiGeneratorOptions
        {
            // Assembly attributes hold the version and the target framework, not the API.
            IncludeAssemblyAttributes = false,
        }).ReplaceLineEndings("\n").TrimEnd('\n') + "\n";
        var path = Path.Combine(ApprovedDirectory(), package + ".txt");

        if (Environment.GetEnvironmentVariable(UpdateVariable) is "1" or "true")
        {
            File.WriteAllText(path, actual);
            return;
        }

        Assert.True(File.Exists(path), $"{package} has no approved API text. {HowToUpdate}");
        var difference = Difference(File.ReadAllText(path).ReplaceLineEndings("\n"), actual);
        Assert.True(difference.Length == 0,
            $"The public API of {package} changed. {HowToUpdate}\n{difference}");
    }

    [Fact]
    public void EveryLibraryPackage_HasABaseline()
    {
        var packable = Directory
            .EnumerateFiles(Path.Combine(ApprovedDirectory(), "..", "..", "..", "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(project =>
            {
                var text = File.ReadAllText(project);
                return text.Contains("<PackageId>", StringComparison.Ordinal)
                    && !text.Contains("<PackAsTool>true</PackAsTool>", StringComparison.OrdinalIgnoreCase);
            })
            .Select(project => Path.GetFileNameWithoutExtension(project)!)
            .Order(StringComparer.Ordinal);

        Assert.Equal(packable, Packages.Order(StringComparer.Ordinal));
    }

    private const string HowToUpdate =
        "If that is intended, run: " + UpdateVariable
        + "=1 dotnet test tests/BifrostQL.PublicApi.Test, commit the changed files in Approved/"
        + " and name the change in CHANGELOG.md.";

    /// <summary>The lines only one side has, each with the type it belongs to.</summary>
    private static string Difference(string approved, string actual)
    {
        var before = Qualified(approved);
        var after = Qualified(actual);
        var lines = before.Except(after).Select(line => "- " + line)
            .Concat(after.Except(before).Select(line => "+ " + line))
            .ToList();
        // Same lines in another order or number: still a difference, without a line to name.
        if (lines.Count == 0 && approved != actual)
            lines.Add("(the same members in another order or number)");
        return string.Join("\n", lines.Take(60));
    }

    private static List<string> Qualified(string api)
    {
        var scopes = new List<(int Indent, string Name)>();
        var result = new List<string>();
        foreach (var line in api.Split('\n'))
        {
            var text = line.Trim();
            if (text.Length == 0 || text is "{" or "}")
                continue;
            var indent = line.Length - line.TrimStart().Length;
            scopes.RemoveAll(scope => scope.Indent >= indent);
            result.Add(string.Join(" > ", scopes.Select(scope => scope.Name).Append(text)));
            if (!text.StartsWith('['))
                scopes.Add((indent, text));
        }
        return result;
    }

    private static string ApprovedDirectory([CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(here)!, "Approved");
}
