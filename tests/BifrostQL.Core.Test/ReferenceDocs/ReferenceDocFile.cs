using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace BifrostQL.Core.Test.ReferenceDocs;

/// <summary>
/// A consumer reference page under <c>site/src/content/docs</c> whose marked regions are
/// generated from code. Prose outside the markers is hand-written; text between
/// <c>&lt;!-- generated:begin NAME --&gt;</c> and <c>&lt;!-- generated:end NAME --&gt;</c> is
/// owned by a test and compared byte-for-byte.
///
/// <para>Run with <c>BIFROST_UPDATE_REFERENCE=1</c> to rewrite the regions instead of
/// failing (see <see cref="UpdateVariable"/>). The drift message says the same, so a
/// contributor who changes a generated surface sees the one command to run.</para>
/// </summary>
internal sealed partial class ReferenceDocFile
{
    /// <summary>Environment variable that switches the reference tests from compare to rewrite.</summary>
    public const string UpdateVariable = "BIFROST_UPDATE_REFERENCE";

    /// <summary>xUnit trait value every reference-page test carries.</summary>
    public const string Category = "ReferenceDocs";

    private readonly string _path;
    private string _text;
    private readonly List<string> _drift = new();

    private ReferenceDocFile(string path)
    {
        _path = path;
        _text = File.ReadAllText(path).ReplaceLineEndings("\n");
    }

    /// <summary>Opens a page by its path under <c>site/src/content/docs</c>, e.g. <c>reference/graphql-api.md</c>.</summary>
    public static ReferenceDocFile Open(string pagePath) =>
        new(Path.Combine(RepoRoot(), "site", "src", "content", "docs", pagePath));

    public static bool Updating =>
        Environment.GetEnvironmentVariable(UpdateVariable) is "1" or "true";

    /// <summary>Hand-written text of the page (for tests that check prose against code).</summary>
    public string Text => _text;

    /// <summary>Replaces (update mode) or compares (default) one generated region.</summary>
    public void Region(string name, string generated)
    {
        var begin = $"<!-- generated:begin {name} -->";
        var end = $"<!-- generated:end {name} -->";
        var start = _text.IndexOf(begin, StringComparison.Ordinal);
        var stop = _text.IndexOf(end, StringComparison.Ordinal);
        if (start < 0 || stop < start)
            throw new InvalidOperationException($"{_path}: missing '{begin}' … '{end}' markers.");

        var body = "\n" + generated.ReplaceLineEndings("\n").Trim('\n') + "\n";
        var current = _text.Substring(start + begin.Length, stop - start - begin.Length);
        if (current == body)
            return;

        if (Updating)
            _text = _text[..(start + begin.Length)] + body + _text[stop..];
        else
            _drift.Add(name);
    }

    /// <summary>Writes the page in update mode; otherwise fails naming every drifted region.</summary>
    public void Complete()
    {
        if (Updating)
        {
            File.WriteAllText(_path, _text);
            return;
        }

        if (_drift.Count > 0)
            throw new Xunit.Sdk.XunitException(
                $"{Path.GetRelativePath(RepoRoot(), _path)} is out of date with the code in region(s): "
                + string.Join(", ", _drift)
                + $". Regenerate with: {UpdateVariable}=1 dotnet test tests/BifrostQL.Core.Test --filter Category={Category}"
                + " and commit the page.");
    }

    public static string RepoRoot([CallerFilePath] string here = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(here)!);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BifrostQL.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("BifrostQL.sln not found above " + here);
    }

    /// <summary>Escapes a value for a markdown table cell.</summary>
    public static string Cell(string? value) =>
        string.IsNullOrEmpty(value) ? "" : WhitespaceRun().Replace(value, " ").Replace("|", "\\|").Trim();

    /// <summary>Renders a markdown table.</summary>
    public static string Table(IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<string>> rows)
    {
        var sb = new StringBuilder();
        sb.Append("| ").AppendJoin(" | ", headers).Append(" |\n");
        sb.Append('|').AppendJoin("|", headers.Select(_ => "---")).Append("|\n");
        foreach (var row in rows)
            sb.Append("| ").AppendJoin(" | ", row.Select(Cell)).Append(" |\n");
        return sb.ToString();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRun();
}
