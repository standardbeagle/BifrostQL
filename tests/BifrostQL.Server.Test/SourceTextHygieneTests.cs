using System.Runtime.CompilerServices;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// No C# source file carries a raw control byte such as NUL. One in a string literal made
/// <c>LocalUserStore.cs</c> read as binary to git, grep and diff, so its changes stopped showing
/// in reviews. Write such characters as escapes (<c>"\0"</c>).
/// </summary>
public sealed class SourceTextHygieneTests
{
    [Fact]
    public void SourceFiles_ContainNoRawNulBytes()
    {
        var src = Path.Combine(LocateRepoRoot(), "src");
        var files = Directory.GetFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                     && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .ToList();

        // Positive anchor: the scan reaches the file the incident was in.
        files.Should().Contain(f => f.EndsWith($"Auth{Path.DirectorySeparatorChar}LocalUserStore.cs"));

        var offenders = files.Where(f => File.ReadAllBytes(f).Contains((byte)0))
            .Select(f => Path.GetRelativePath(src, f))
            .ToList();

        offenders.Should().BeEmpty("a raw NUL byte makes git and grep treat the file as binary");
    }

    private static string LocateRepoRoot([CallerFilePath] string callerFilePath = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(callerFilePath)!, "..", ".."));
}
