using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace BifrostQL.Core.Test.Resolvers;

/// <summary>
/// The driver's row count is wrong on SQL Server under NOCOUNT or a trigger that writes (#206), so
/// code takes a write's count from <c>CountedWrite</c> and not from <c>ExecuteNonQueryAsync</c>.
/// </summary>
public sealed class CountedWriteSourceScanTests
{
    // Taken as a value: returned, assigned, compared or passed on. A bare "await x.ExecuteNonQueryAsync();" is not.
    private static readonly Regex TakenCount = new(
        @"(?:\breturn|=>|[=(,&|?:!])\s*(?:await\s+)?[\w.!]+\.ExecuteNonQuery(?:Async)?\(|\.RecordsAffected\b",
        RegexOptions.Compiled);

    // Each file that may, and why.
    private static readonly string[] Allowed =
    {
        "BifrostQL.Core/Resolvers/CountedWrite.cs", // the seam: every dialect but SQL Server
        "BifrostQL.Core/Resolvers/MutationCommandExecutor.cs", // an insert's own reader, on those dialects
        "BifrostQL.Core/Resolvers/RawSqlExecutor.cs", // reports a person's own SQL as the driver does
        "BifrostQL.Core/Resolvers/ResolverBase.cs", // a host's own SQL, any number of statements
        "BifrostQL.Core/Resolvers/BulkBatch/StagedBulkBatchExecutorBase.cs", // PostgreSQL, MySQL and SQLite only
        "BifrostQL.Server/Hooks/HookDatabase.cs", // PostgreSQL only
    };

    [Fact]
    public void Only_the_counted_write_takes_the_count_the_driver_reports()
    {
        var source = LocateSource();
        var files = new[] { "BifrostQL.Core", "BifrostQL.Server" }
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(source, project), "*.cs", SearchOption.AllDirectories))
            .Select(path => (Path: Path.GetRelativePath(source, path).Replace(Path.DirectorySeparatorChar, '/'), Text: File.ReadAllText(path)))
            .Where(file => !file.Path.Contains("/obj/", StringComparison.Ordinal) && !file.Path.Contains("/bin/", StringComparison.Ordinal))
            .Where(file => TakenCount.IsMatch(Regex.Replace(file.Text, @"//[^\n]*", "")))
            .Select(file => file.Path);

        files.Should().BeEquivalentTo(Allowed);
    }

    private static string LocateSource([CallerFilePath] string callerFilePath = "")
    {
        for (var dir = new DirectoryInfo(Path.GetDirectoryName(callerFilePath)!); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "BifrostQL.Core")))
                return Path.Combine(dir.FullName, "src");
        throw new DirectoryNotFoundException("src");
    }
}
