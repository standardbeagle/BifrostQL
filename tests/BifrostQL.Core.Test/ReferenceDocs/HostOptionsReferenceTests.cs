using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using BifrostQL.Server;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.ReferenceDocs;

/// <summary>
/// Generates <c>reference/host-options.md</c>: every public <c>*Options</c> class in the server
/// and MCP packages with each settable property's type, the default a new instance carries and
/// its doc summary, plus every public registration extension method. Discovery is by reflection,
/// so a new options class or property appears on the page (and fails CI until regenerated).
/// </summary>
[Trait("Category", ReferenceDocFile.Category)]
public sealed class HostOptionsReferenceTests
{
    private static readonly Assembly[] HostAssemblies =
    {
        typeof(BifrostSetupOptions).Assembly,
        typeof(BifrostQL.Mcp.McpAuthOptions).Assembly,
        typeof(BifrostAnthropicExtensions).Assembly,
        typeof(BifrostNatsExtensions).Assembly,
        typeof(BifrostOidcExtensions).Assembly,
        typeof(BifrostQL.Server.Grpc.BifrostGrpcExtensions).Assembly,
    };

    [Fact]
    public void HostOptionsPage_MatchesTheOptionsTypes()
    {
        var page = ReferenceDocFile.Open("reference/host-options.md");
        page.Region("registration-methods", RegistrationMethods());
        page.Region("options-classes", OptionsClasses());
        page.Complete();
    }

    private static string OptionsClasses()
    {
        var types = HostAssemblies.SelectMany(a => a.GetExportedTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false } && t.Name.EndsWith("Options", StringComparison.Ordinal)
                        && t.GetConstructor(Type.EmptyTypes) is not null)
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();
        types.Should().Contain(typeof(BifrostQL.Server.Pgwire.PgWireOptions), "discovery finds the front-door options");

        var sb = new StringBuilder();
        foreach (var type in types)
        {
            var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.SetMethod is { IsPublic: true } && p.GetIndexParameters().Length == 0)
                .OrderBy(p => p.MetadataToken)
                .ToList();
            if (properties.Count == 0)
                continue;

            var instance = Activator.CreateInstance(type)!;
            sb.Append("### `").Append(type.Name).Append("`\n\n");
            sb.Append("Namespace `").Append(type.Namespace).Append("`.");
            if (XmlDocs.Summary(type) is { Length: > 0 } summary)
                sb.Append(' ').Append(summary);
            sb.Append("\n\n");
            sb.Append(ReferenceDocFile.Table(
                new[] { "Property", "Type", "Default", "Description" },
                properties.Select(p => (IReadOnlyList<string>)new[]
                {
                    $"`{p.Name}`",
                    $"`{TypeName(p.PropertyType, p)}`",
                    Default(p.GetValue(instance)),
                    XmlDocs.Summary(p) ?? "",
                })));
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static string RegistrationMethods()
    {
        var methods = HostAssemblies.SelectMany(a => a.GetExportedTypes())
            .Where(t => t is { IsAbstract: true, IsSealed: true } && t.IsDefined(typeof(ExtensionAttribute), false))
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(m => m.IsDefined(typeof(ExtensionAttribute), false)
                        && (m.Name.StartsWith("Add", StringComparison.Ordinal) || m.Name.StartsWith("Use", StringComparison.Ordinal) || m.Name.StartsWith("Map", StringComparison.Ordinal)))
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .ThenBy(m => m.GetParameters().Length)
            .ToList();
        methods.Should().Contain(m => m.Name == "AddBifrostQL");

        return ReferenceDocFile.Table(
            new[] { "Method", "Extends", "Parameters", "Description" },
            methods.Select(m =>
            {
                var ps = m.GetParameters();
                return (IReadOnlyList<string>)new[]
                {
                    m.IsGenericMethodDefinition
                        ? $"`{m.Name}<{string.Join(", ", m.GetGenericArguments().Select(a => a.Name))}>`"
                        : $"`{m.Name}`",
                    $"`{TypeName(ps[0].ParameterType, null)}`",
                    string.Join(", ", ps.Skip(1).Select(p => $"`{TypeName(p.ParameterType, p)} {p.Name}`")),
                    XmlDocs.Summary(m) ?? "",
                };
            }));
    }

    private static string Default(object? value) => value switch
    {
        null => "—",
        string s => s.Length == 0 ? "`\"\"`" : $"`{s}`",
        bool b => b ? "`true`" : "`false`",
        TimeSpan t => $"`{Duration(t)}`",
        Enum e => $"`{e}`",
        IFormattable f => $"`{f.ToString(null, CultureInfo.InvariantCulture)}`",
        IEnumerable list => list.Cast<object?>().ToList() is { Count: 0 } ? "empty" : "`" + string.Join(", ", list.Cast<object?>().Select(Default)).Replace("`", "") + "`",
        _ => "(object)",
    };

    private static string Duration(TimeSpan t) =>
        t == Timeout.InfiniteTimeSpan ? "infinite"
        : t.TotalMilliseconds < 1000 ? $"{t.TotalMilliseconds:0} ms"
        : t.TotalSeconds < 60 ? $"{t.TotalSeconds:0.##} s"
        : t.TotalMinutes < 60 ? $"{t.TotalMinutes:0.##} min"
        : $"{t.TotalHours:0.##} h";

    private static string TypeName(Type type, object? member)
    {
        var nullable = Nullable.GetUnderlyingType(type);
        if (nullable is not null)
            return TypeName(nullable, null) + "?";

        var name = type switch
        {
            _ when type == typeof(string) => "string",
            _ when type == typeof(int) => "int",
            _ when type == typeof(long) => "long",
            _ when type == typeof(bool) => "bool",
            _ when type == typeof(double) => "double",
            _ when type == typeof(object) => "object",
            { IsArray: true } => TypeName(type.GetElementType()!, null) + "[]",
            { IsGenericType: true } => type.Name[..type.Name.IndexOf('`')] + "<" + string.Join(", ", type.GetGenericArguments().Select(a => TypeName(a, null))) + ">",
            _ => type.Name,
        };

        var annotated = member switch
        {
            PropertyInfo p => new NullabilityInfoContext().Create(p).ReadState,
            ParameterInfo p => new NullabilityInfoContext().Create(p).ReadState,
            _ => NullabilityState.Unknown,
        };
        return !type.IsValueType && annotated == NullabilityState.Nullable ? name + "?" : name;
    }
}
