using System.Text.Json;
using FluentAssertions;

namespace BifrostQL.Integration.Test.Scenarios.TypeMuseum;

/// <summary>
/// For each filterable type: equality, both range directions, <c>_in</c>, the NULL check, and on
/// text the case-insensitive <c>_icontains</c>, through GraphQL and the matching OData
/// <c>$filter</c>. The expected rows come from the same predicate run as direct SQL with a typed
/// parameter (case-insensitive containment is computed in C#, ordinal-ignore-case on ASCII needles;
/// text equality is <see cref="MuseumEngine.TextEquality"/>, which counts every character).
/// </summary>
public abstract partial class TypeMuseumTests<TEngine>
{
    private IEnumerable<MuseumColumn> FilterableColumns => Engine.Columns.Where(c =>
        c.Writable && c.Kind is not (Kind.Bytes or Kind.Json or Kind.Opaque) && !KnownBad("filter").Contains(("*", c.Name)));

    private static object? Operand(MuseumColumn column, int row)
    {
        var value = column.Values![row];
        return value is double d && (double.IsNaN(d) || double.IsInfinity(d)) ? null
            : value is string s && s.Length > 200 ? null
            : value;
    }

    private async Task<string> OracleIdsAsync(string predicateSql, params (string, object?)[] parameters)
    {
        var rows = await Fixture.QueryAsync($"SELECT {Engine.Q("id")} FROM {Engine.Q("artifacts")} WHERE {predicateSql}", parameters);
        return string.Join(",", rows.Select(r => Convert.ToInt64(r[0])).OrderBy(x => x));
    }

    private async Task<string> GraphQlIdsAsync(string filter)
    {
        var reply = await Fixture.GraphQl.PostAsync($"{{ artifacts(filter: {{ {filter} }}, limit: 1000) {{ data {{ id }} }} }}");
        if (MuseumFixture<TEngine>.HasErrors(reply, out var error)) return "!error " + error;
        return string.Join(",", reply.GetProperty("data").GetProperty("artifacts").GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("id").GetInt64()).OrderBy(x => x));
    }

    private async Task<string> ODataIdsAsync(string filter)
    {
        var (status, body) = await Fixture.GraphQl.GetRawAsync($"/odata/artifacts?$select=id&$filter={Uri.EscapeDataString(filter)}");
        if (status != 200) return $"!{status} {MuseumGraphQl.Shorten(body)}";
        using var doc = JsonDocument.Parse(body);
        return string.Join(",", doc.RootElement.GetProperty("value").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).OrderBy(x => x));
    }

    private IEnumerable<(string Name, string GraphQl, string OData, Func<Task<string>> Oracle)> FilterCases(MuseumColumn c)
    {
        var col = Engine.Q(c.Name);
        var p = (object? v) => MuseumValues.ToAdo(Engine, v, c.Kind);
        var sql = (object? v) => MuseumValues.ParamSql(Engine, c, "@p");
        var equals = (string param) => c.Kind == Kind.Text ? Engine.TextEquality(col, param) : $"{col} = {param}";
        var eq = Operand(c, 4) ?? Operand(c, 1);
        var lo = Operand(c, 2);
        var hi = Operand(c, 1);
        var a = Operand(c, 0);
        if (eq is not null)
            yield return ("_eq", $"{c.Name}: {{ _eq: {GraphQlLiteral(eq, c.Kind)} }}", $"{c.Name} eq {ODataLiteral(eq)}",
                () => OracleIdsAsync(equals(sql(eq)), ("@p", p(eq))));
        if (lo is not null && c.Kind != Kind.Bool)
            yield return ("_gt", $"{c.Name}: {{ _gt: {GraphQlLiteral(lo, c.Kind)} }}", $"{c.Name} gt {ODataLiteral(lo)}",
                () => OracleIdsAsync($"{col} > {sql(lo)}", ("@p", p(lo))));
        if (hi is not null && c.Kind != Kind.Bool)
            yield return ("_lte", $"{c.Name}: {{ _lte: {GraphQlLiteral(hi, c.Kind)} }}", $"{c.Name} le {ODataLiteral(hi)}",
                () => OracleIdsAsync($"{col} <= {sql(hi)}", ("@p", p(hi))));
        if (a is not null && eq is not null)
            yield return ("_in", $"{c.Name}: {{ _in: [{GraphQlLiteral(a, c.Kind)}, {GraphQlLiteral(eq, c.Kind)}] }}", $"{c.Name} in ({ODataLiteral(a)}, {ODataLiteral(eq)})",
                () => OracleIdsAsync($"({equals(sql(a))} OR {equals(sql(eq).Replace("@p", "@q"))})", ("@p", p(a)), ("@q", p(eq))));
        yield return ("_null", $"{c.Name}: {{ _null: true }}", $"{c.Name} eq null", () => OracleIdsAsync($"{col} IS NULL"));
        if (c.Kind == Kind.Text && hi is string text && text.Length >= 2 && text[..2].All(char.IsAscii))
        {
            var needle = text[..2].ToUpperInvariant();
            var expected = string.Join(",", Enumerable.Range(0, Exhibits.Rows)
                .Where(r => c.Values![r] is string s && s.Contains(needle, StringComparison.OrdinalIgnoreCase)));
            yield return ("_icontains", $"{c.Name}: {{ _icontains: {GraphQlLiteral(needle, c.Kind)} }}", "", () => Task.FromResult(expected));
        }
    }

    [SkippableFact]
    public async Task EveryType_FiltersLikeTheOracle_ThroughGraphQlAndOData()
    {
        SkipUnlessReady();
        var problems = new List<string>();
        foreach (var column in FilterableColumns)
        {
            foreach (var (name, graphQl, odata, oracle) in FilterCases(column))
            {
                var expected = await oracle();
                if (!KnownBad("graphql-filter").Contains((column.Name, name)) && !KnownBad("graphql-filter").Contains((column.Name, "*")))
                {
                    var actual = await GraphQlIdsAsync(graphQl);
                    if (actual != expected) problems.Add($"graphql {column.Name} {name}: expected [{expected}] got [{actual}]");
                }
                if (odata.Length > 0 && !KnownBad("odata-filter").Contains((column.Name, name)) && !KnownBad("odata-filter").Contains((column.Name, "*")))
                {
                    var actual = await ODataIdsAsync(odata);
                    if (actual != expected) problems.Add($"odata {column.Name} `{odata}`: expected [{expected}] got [{actual}]");
                }
            }
        }
        problems.Should().BeEmpty(FrontDoors.Report(problems));
    }
}
