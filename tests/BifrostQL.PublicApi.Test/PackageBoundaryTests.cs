using System.Reflection;
using Xunit;

namespace BifrostQL.PublicApi.Test;

/// <summary>
/// What every app that installs BifrostQL.Server gets is Core and Server. A client library for a
/// feature many apps never use belongs in that feature's own package.
/// </summary>
public sealed class PackageBoundaryTests
{
    private static readonly string[] OwnPackageOnly = ["Anthropic", "NATS.", "Grpc."];

    [Theory]
    [InlineData("BifrostQL.Abstractions")]
    [InlineData("BifrostQL.Core")]
    [InlineData("BifrostQL.Server")]
    public void ThePackagesEveryAppGets_ReferenceNoOptionalClient(string package)
    {
        var references = References(package);

        Assert.DoesNotContain(references, name => OwnPackageOnly.Any(name.StartsWith));
    }

    /// <summary>The names above are the ones the packages really reference.</summary>
    [Theory]
    [InlineData("BifrostQL.Anthropic", "Anthropic")]
    [InlineData("BifrostQL.Nats", "NATS.")]
    [InlineData("BifrostQL.Grpc", "Grpc.")]
    public void TheOwnPackage_ReferencesItsClient(string package, string client)
    {
        Assert.Contains(References(package), name => name.StartsWith(client, StringComparison.Ordinal));
    }

    private static string[] References(string package) =>
        [.. Assembly.Load(package).GetReferencedAssemblies().Select(reference => reference.Name!)];
}
