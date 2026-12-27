namespace BifrostQL.Server.Test;

/// <summary>
/// The C# files a source-scan guard over the server reads: <c>src/BifrostQL.Server</c> and the
/// packages that were part of it. A guard that lists only the first stops seeing a front door the
/// day it becomes its own package.
/// </summary>
internal static class ServerSources
{
    public static readonly string[] Projects = ["BifrostQL.Server", "BifrostQL.Grpc", "BifrostQL.Oidc"];

    public static string[] Files()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "BifrostQL.sln")))
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("the tests run inside the repository");
        return Projects
            .SelectMany(project => Directory.GetFiles(Path.Combine(root, "src", project), "*.cs", SearchOption.AllDirectories))
            .ToArray();
    }
}
