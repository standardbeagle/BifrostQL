using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace BifrostQL.Core.Test.ReferenceDocs;

/// <summary>
/// Reads the compiler's XML documentation file shipped next to an assembly (the libraries set
/// <c>GenerateDocumentationFile</c>) and renders a member's <c>&lt;summary&gt;</c> as one line of
/// markdown, so the reference pages carry the same text IntelliSense shows.
/// </summary>
internal static partial class XmlDocs
{
    private static readonly Dictionary<Assembly, Dictionary<string, XElement>> Cache = new();

    public static string? Summary(FieldInfo field) => Summary(field.DeclaringType!.Assembly, "F:" + Id(field.DeclaringType!) + "." + field.Name);

    public static string? Summary(PropertyInfo property) => Summary(property.DeclaringType!.Assembly, "P:" + Id(property.DeclaringType!) + "." + property.Name);

    public static string? Summary(Type type) => Summary(type.Assembly, "T:" + Id(type));

    /// <summary>
    /// A method's summary. Matches the compiler's member id by name and parameter count
    /// (overloads with the same count are told apart by their parameter type names).
    /// </summary>
    public static string? Summary(MethodInfo method)
    {
        var prefix = "M:" + Id(method.DeclaringType!) + "." + method.Name;
        var parameters = method.GetParameters();
        var members = Load(method.DeclaringType!.Assembly);
        var candidates = members.Keys
            .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
            .Where(k =>
            {
                var rest = k[prefix.Length..];
                if (rest.StartsWith("``", StringComparison.Ordinal))
                    rest = rest[(rest.IndexOf('(') is var p and >= 0 ? p : rest.Length)..];
                if (rest.Length == 0)
                    return parameters.Length == 0;
                return rest[0] == '(' && SplitParameters(rest[1..^1]).Count == parameters.Length;
            })
            .ToList();
        if (candidates.Count > 1)
            candidates = candidates.Where(k => parameters.All(p => k.Contains(p.ParameterType.Name.Split('`')[0], StringComparison.Ordinal))).ToList();
        return candidates.Count == 1 && members[candidates[0]].Element("summary") is { } summary ? Render(summary) : null;
    }

    private static List<string> SplitParameters(string list)
    {
        var result = new List<string>();
        if (list.Length == 0)
            return result;
        int depth = 0, start = 0;
        for (var i = 0; i < list.Length; i++)
        {
            if (list[i] is '{' or '[') depth++;
            else if (list[i] is '}' or ']') depth--;
            else if (list[i] == ',' && depth == 0)
            {
                result.Add(list[start..i]);
                start = i + 1;
            }
        }
        result.Add(list[start..]);
        return result;
    }

    private static string Id(Type type) => (type.FullName ?? type.Name).Replace('+', '.');

    private static string? Summary(Assembly assembly, string memberId)
    {
        var members = Load(assembly);
        if (!members.TryGetValue(memberId, out var member))
            return null;
        var summary = member.Element("summary");
        return summary is null ? null : Render(summary);
    }

    private static Dictionary<string, XElement> Load(Assembly assembly)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(assembly, out var members))
                return members;

            var path = Path.ChangeExtension(assembly.Location, ".xml");
            if (!File.Exists(path))
                throw new InvalidOperationException(
                    $"No XML documentation file at {path}. The library must set GenerateDocumentationFile.");

            members = XDocument.Load(path).Root!.Element("members")!.Elements("member")
                .ToDictionary(m => (string)m.Attribute("name")!, StringComparer.Ordinal);
            Cache[assembly] = members;
            return members;
        }
    }

    /// <summary>First paragraph of a summary, as inline markdown.</summary>
    private static string Render(XElement summary)
    {
        var sb = new StringBuilder();
        foreach (var node in summary.Nodes())
        {
            if (node is XElement { Name.LocalName: "para" } && sb.ToString().Trim().Length > 0)
                break; // first paragraph only: the rest is maintainer detail
            Append(sb, node);
        }
        return Whitespace().Replace(sb.ToString(), " ").Trim();
    }

    private static void Append(StringBuilder sb, XNode node)
    {
        switch (node)
        {
            case XText text:
                sb.Append(text.Value);
                break;
            case XElement { Name.LocalName: "c" } c:
                sb.Append('`').Append(c.Value).Append('`');
                break;
            case XElement { Name.LocalName: "see" or "seealso" } see when see.Value.Length == 0 && ConstantValue((string?)see.Attribute("cref")) is { } constant:
                sb.Append('`').Append(constant).Append('`');
                break;
            case XElement { Name.LocalName: "see" or "seealso" } see:
                var label = see.Value.Length > 0
                    ? see.Value
                    : ShortName((string?)see.Attribute("cref") ?? (string?)see.Attribute("langword") ?? (string?)see.Attribute("href") ?? "");
                sb.Append('`').Append(label).Append('`');
                break;
            case XElement { Name.LocalName: "paramref" or "typeparamref" } p:
                sb.Append('`').Append((string?)p.Attribute("name")).Append('`');
                break;
            case XElement element:
                foreach (var child in element.Nodes())
                    Append(sb, child);
                sb.Append(' ');
                break;
        }
    }

    /// <summary>
    /// The value of a BifrostQL <c>const string</c> a <c>cref="F:…"</c> names (a metadata key, an
    /// environment variable, a value token), so the page shows what a consumer writes rather than
    /// the constant's name.
    /// </summary>
    private static string? ConstantValue(string? cref)
    {
        if (cref is null || !cref.StartsWith("F:BifrostQL.", StringComparison.Ordinal))
            return null;
        var path = cref[2..];
        var dot = path.LastIndexOf('.');
        var typeName = path[..dot];
        var assemblies = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => a.GetName().Name?.StartsWith("BifrostQL.", StringComparison.Ordinal) == true)
            .ToList();
        // Nested types use '+' in reflection names: try each split point from the right.
        while (true)
        {
            var type = assemblies.Select(a => a.GetType(typeName)).FirstOrDefault(t => t is not null);
            if (type is not null)
                return type.GetField(path[(dot + 1)..]) is { IsLiteral: true } f && f.GetRawConstantValue() is string v ? v : null;
            var nest = typeName.LastIndexOf('.');
            if (nest < 0)
                return null;
            typeName = typeName[..nest] + "+" + typeName[(nest + 1)..];
        }
    }

    /// <summary><c>T:BifrostQL.Core.Model.Foo.Bar(System.String)</c> → <c>Foo.Bar</c>.</summary>
    private static string ShortName(string cref)
    {
        var name = cref.Length > 2 && cref[1] == ':' ? cref[2..] : cref;
        var paren = name.IndexOf('(');
        if (paren >= 0)
            name = name[..paren];
        name = Regex.Replace(name, @"``?\d+", "");
        var parts = name.Split('.');
        return parts.Length >= 2 ? parts[^2] + "." + parts[^1] : name;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
