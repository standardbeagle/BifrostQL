using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using BifrostQL.Core.Test.Unit.Auth;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Model;

/// <summary>
/// A test registers into the process-wide <c>DbConnFactoryResolver</c> only what the hosts'
/// Program.cs files register there: the provider's own dialect factory. Every test class in a
/// test assembly shares that registry, and xUnit runs the classes in parallel, so a fake put
/// there replaces the provider for whichever tests run after it.
/// <c>ConnectionEndpointsScrubbingTests</c> registered a MySQL fake, and
/// <c>HttpBridgeSqlErrorTests.MySql_syntax_error_is_400</c> got the fake's throw as a 500 in a
/// full run while passing alone. A fake goes through the code under test's own seam, or into a
/// private <c>DbConnFactoryRegistry</c>.
/// </summary>
public sealed class GlobalFactoryRegistrationSourceScanTests
{
    private static readonly Regex RegisterCall = new(@"\bDbConnFactoryResolver\s*\.\s*Register\s*\(", RegexOptions.Compiled);

    private static readonly Dictionary<string, string> DialectFactory = new(StringComparer.Ordinal)
    {
        ["SqlServer"] = "SqlServerDbConnFactory",
        ["PostgreSql"] = "PostgresDbConnFactory",
        ["MySql"] = "MySqlDbConnFactory",
        ["Sqlite"] = "SqliteDbConnFactory",
    };

    [Fact]
    public void Tests_register_only_the_dialect_factory_into_the_process_wide_resolver()
    {
        var calls = TestFiles()
            .SelectMany(file => RegisterCall.Matches(file.Text).Select(match =>
            {
                var arguments = UserContextCopySourceScanTests.Arguments(file.Text, match.Index + match.Length);
                var text = arguments is null ? "<unclosed>" : string.Join(", ", arguments);
                return (Where: $"{file.Path}:{Line(file.Text, match.Index)} ({text})", Arguments: arguments);
            }))
            .ToList();

        calls.Count(call => call.Arguments is not null && IsDialectRegistration(call.Arguments)).Should().BeGreaterThan(10,
            "the hosts' own registrations are the anchor; a scan that sees none is vacuous");
        calls.Where(call => call.Arguments is null || !IsDialectRegistration(call.Arguments))
            .Select(call => call.Where)
            .Should().BeEmpty("a fake factory in the process-wide registry replaces the provider for every test that runs after it");
    }

    [Theory]
    [InlineData("DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MarkerFactory(cs));")]
    [InlineData("DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => mockFactory);")]
    [InlineData("DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new SqliteDbConnFactory(cs));")]
    [InlineData("DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(other));")]
    [InlineData("DbConnFactoryResolver.Register(BifrostDbProvider.MySql,\n    cs => new MarkerFactory(cs));")]
    [InlineData("DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MarkerFactory(cs)")]
    [InlineData("var s = \"//\"; DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MarkerFactory(cs));")]
    [InlineData("BifrostQL.Core.Model.DbConnFactoryResolver.Register(BifrostQL.Core.Model.BifrostDbProvider.Sqlite, cs => new Fake(cs));")]
    public void Pattern_flags_a_fake_registration(string offender)
        => Offenders(UserContextCopySourceScanTests.StripComments(offender)).Should().NotBeEmpty();

    [Theory]
    [InlineData("DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));")]
    [InlineData("DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, connectionString => new PostgresDbConnFactory(connectionString));")]
    [InlineData("BifrostQL.Core.Model.DbConnFactoryResolver.Register(BifrostQL.Core.Model.BifrostDbProvider.Sqlite,\n    cs => new BifrostQL.Sqlite.SqliteDbConnFactory(cs));")]
    [InlineData("// DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MarkerFactory(cs));")]
    [InlineData("var s = \"DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MarkerFactory(cs))\";")]
    [InlineData("registry.Register(BifrostDbProvider.MySql, cs => new MarkerFactory(cs));")]
    public void Pattern_admits_dialect_registrations_comments_literals_and_private_registries(string source)
        => Offenders(UserContextCopySourceScanTests.StripComments(source)).Should().BeEmpty();

    private static List<string> Offenders(string text)
        => RegisterCall.Matches(text)
            .Select(match => UserContextCopySourceScanTests.Arguments(text, match.Index + match.Length))
            .Where(arguments => arguments is null || !IsDialectRegistration(arguments))
            .Select(arguments => arguments is null ? "<unclosed>" : string.Join(", ", arguments))
            .ToList();

    private static bool IsDialectRegistration(IReadOnlyList<string> arguments)
    {
        if (arguments.Count != 2) return false;
        var provider = Regex.Match(arguments[0], @"^(?:[\w.]+\.)?BifrostDbProvider\.(\w+)$");
        if (!provider.Success || !DialectFactory.TryGetValue(provider.Groups[1].Value, out var factory)) return false;
        var creator = Regex.Match(arguments[1], @"^(\w+) => new (?:[\w.]+\.)?(\w+)\((\w+)\)$");
        return creator.Success
            && creator.Groups[2].Value == factory
            && creator.Groups[1].Value == creator.Groups[3].Value;
    }

    private static int Line(string text, int index) => text[..index].Count(c => c == '\n') + 1;

    private static List<(string Path, string Text)> TestFiles([CallerFilePath] string callerFilePath = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(callerFilePath)!);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "tests", "BifrostQL.Core.Test")))
            dir = dir.Parent;
        dir.Should().NotBeNull();
        var testsRoot = Path.Combine(dir!.FullName, "tests");
        var sep = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(testsRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{sep}obj{sep}") && !path.Contains($"{sep}bin{sep}")
                        && !path.EndsWith(nameof(GlobalFactoryRegistrationSourceScanTests) + ".cs", StringComparison.Ordinal))
            .Select(path => (Path: Path.GetRelativePath(testsRoot, path).Replace(sep, '/'),
                             Text: UserContextCopySourceScanTests.StripComments(File.ReadAllText(path))))
            .ToList();
    }
}
