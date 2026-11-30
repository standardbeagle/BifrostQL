using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.ReferenceDocs;

/// <summary>
/// The consumer skills (<c>plugins/bifrostql</c>) and the generated reference pages send readers to
/// site pages. A link to a page that does not exist sends a consumer back to the source, so every
/// site link must resolve to a page under <c>site/src/content/docs</c>, every skill must carry valid
/// frontmatter, and every generated reference page must be in the sidebar.
/// </summary>
[Trait("Category", ReferenceDocFile.Category)]
public sealed partial class ConsumerLinkTests
{
    private static readonly string[] GeneratedPages =
        { "reference/graphql-api", "reference/graphql-sample-schema", "reference/metadata-keys", "reference/host-options" };

    private static string Root => ReferenceDocFile.RepoRoot();
    private static string DocsRoot => Path.Combine(Root, "site", "src", "content", "docs");

    [Fact]
    public void PluginSkills_HaveFrontmatter_AndLinkOnlyToExistingSitePages()
    {
        var skillsDir = Path.Combine(Root, "plugins", "bifrostql", "skills");
        var skills = Directory.GetFiles(skillsDir, "SKILL.md", SearchOption.AllDirectories);
        skills.Should().HaveCountGreaterThanOrEqualTo(3, "the plugin ships its skills");

        var problems = new List<string>();
        var links = 0;
        foreach (var file in skills.Append(Path.Combine(Root, "plugins", "bifrostql", "README.md")))
        {
            var text = File.ReadAllText(file);
            var rel = Path.GetRelativePath(Root, file);
            if (Path.GetFileName(file) == "SKILL.md")
            {
                var fm = Frontmatter().Match(text);
                if (!fm.Success)
                    problems.Add($"{rel}: no frontmatter");
                else
                {
                    var name = Field(fm.Value, "name");
                    var dir = Path.GetFileName(Path.GetDirectoryName(file)!);
                    if (name != dir)
                        problems.Add($"{rel}: name '{name}' differs from its directory '{dir}'");
                    if (string.IsNullOrWhiteSpace(Field(fm.Value, "description")))
                        problems.Add($"{rel}: empty description");
                }
            }

            foreach (Match m in SiteUrl().Matches(text))
            {
                links++;
                if (!PageExists(m.Groups["path"].Value))
                    problems.Add($"{rel}: {m.Value} has no page under site/src/content/docs");
            }
        }

        links.Should().BeGreaterThan(10, "the skills link to the site");
        problems.Should().BeEmpty();
    }

    [Fact]
    public void GeneratedReferencePages_LinkOnlyToExistingPages_AndAreInTheSidebar()
    {
        var sidebar = File.ReadAllText(Path.Combine(Root, "site", "astro.config.mjs"));
        var problems = new List<string>();
        var links = 0;
        foreach (var page in GeneratedPages)
        {
            if (!sidebar.Contains($"slug: '{page}'", StringComparison.Ordinal))
                problems.Add($"{page} is not in the site/astro.config.mjs sidebar");

            var text = File.ReadAllText(Path.Combine(DocsRoot, page + ".md"));
            foreach (Match m in RootRelativeLink().Matches(text))
            {
                links++;
                if (!PageExists(m.Groups["path"].Value))
                    problems.Add($"{page}: {m.Value} has no page");
            }
        }

        links.Should().BeGreaterThan(5, "the pages cross-link");
        problems.Should().BeEmpty();
    }

    private static bool PageExists(string path)
    {
        path = path.Trim('/');
        if (path.Length == 0)
            return File.Exists(Path.Combine(DocsRoot, "index.mdx")) || File.Exists(Path.Combine(DocsRoot, "index.md"));
        var basePath = Path.Combine(DocsRoot, path.Replace('/', Path.DirectorySeparatorChar));
        return new[] { basePath + ".md", basePath + ".mdx", Path.Combine(basePath, "index.md"), Path.Combine(basePath, "index.mdx") }
            .Any(File.Exists);
    }

    private static string Field(string frontmatter, string name)
    {
        var m = Regex.Match(frontmatter, $@"^{name}:\s*(.*)$", RegexOptions.Multiline);
        return m.Success ? m.Groups[1].Value.Trim().Trim('"') : "";
    }

    [GeneratedRegex(@"\A---\r?\n.*?\r?\n---\r?\n", RegexOptions.Singleline)]
    private static partial Regex Frontmatter();

    [GeneratedRegex(@"https://dev\.standardbeagle\.com/BifrostQL(?<path>/[a-z0-9/_-]*)?(?:#[a-z0-9-]*)?")]
    private static partial Regex SiteUrl();

    [GeneratedRegex(@"\]\(/BifrostQL(?<path>/[a-z0-9/_-]*)(?:#[a-z0-9-]*)?\)")]
    private static partial Regex RootRelativeLink();
}
