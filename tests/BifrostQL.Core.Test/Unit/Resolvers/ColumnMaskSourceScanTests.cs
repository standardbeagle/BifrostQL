using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace BifrostQL.Core.Test.Resolvers;

/// <summary>
/// A masked column passes <c>AssertReadable</c>; only the projection makes its value null. A
/// surface that asserts and then hands out the value it read itself leaks it, as
/// <c>_fileDownload</c> did. These scans fail a new surface that repeats either half.
/// </summary>
public sealed class ColumnMaskSourceScanTests
{
    private static readonly Regex Comment = new(@"//.*$", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex ReadsGuards = new(@"OfType<IColumn(?:Read|Filter)Guard>", RegexOptions.Compiled);
    private static readonly Regex Asserts = new(@"\.AssertReadable\(", RegexOptions.Compiled);
    private static readonly Regex AppliesMask = new(@"\.(?:ProjectValue\(|ProjectRow\(|ReadRowsAsync\(|MaskedColumns\b)", RegexOptions.Compiled);

    /// <summary>Files that hand their chain to another file, which projects the values.</summary>
    private static readonly Dictionary<string, string[]> ProjectedElsewhere = new()
    {
        ["BifrostQL.Core/Modules/Eav/EavMetaRead.cs"] = new[]
        {
            "BifrostQL.Core/Modules/Eav/EavMetaProvider.cs",
        },
    };

    [Fact]
    public void Every_surface_that_asserts_readability_also_applies_the_mask()
    {
        var sources = Sources();
        var asserting = sources.Where(s => Asserts.IsMatch(s.Value)).Select(s => s.Key).ToList();

        asserting.Should().Contain("BifrostQL.Core/Resolvers/FileDownloadResolver.cs", "a scan that matches nothing is vacuous");
        asserting.Where(path => !ProjectedElsewhere.GetValueOrDefault(path, new[] { path }).All(p => AppliesMask.IsMatch(sources[p])))
            .Should().BeEmpty("AssertReadable passes a masked column; return its value through TableReadChain.ProjectValue or ReadRowsAsync");
    }

    [Fact]
    public void Only_the_read_chain_and_the_query_transformer_ask_the_column_guards()
        => Sources().Where(s => ReadsGuards.IsMatch(s.Value)).Select(s => s.Key).Should().BeEquivalentTo(new[]
        {
            "BifrostQL.Core/Modules/QueryTransformerService.cs",
            "BifrostQL.Core/Modules/TableReadChain.cs",
        }, "a hand-written guard loop forgets the masked columns; use TableReadChain");

    private static Dictionary<string, string> Sources()
    {
        var root = LocateSourceRoot();
        return Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Select(path => (Path: Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'), Full: path))
            .Where(f => !f.Path.Contains("/obj/", StringComparison.Ordinal)
                && !f.Path.Contains("/bin/", StringComparison.Ordinal)
                && !f.Path.Contains("/node_modules/", StringComparison.Ordinal))
            .ToDictionary(f => f.Path, f => Comment.Replace(File.ReadAllText(f.Full), string.Empty));
    }

    private static string LocateSourceRoot([CallerFilePath] string callerFilePath = "")
    {
        for (var dir = new DirectoryInfo(Path.GetDirectoryName(callerFilePath)!); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Join(dir.FullName, "src");
            if (Directory.Exists(Path.Join(candidate, "BifrostQL.Core")))
                return candidate;
        }
        throw new DirectoryNotFoundException("The repository's src directory was not found above this test.");
    }
}
