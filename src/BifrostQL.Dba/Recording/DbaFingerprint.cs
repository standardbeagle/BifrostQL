using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Safety;

namespace BifrostQL.Dba.Recording;

/// <summary>
/// The normalized identity of a statement (spec 2e): comments dropped, string, number and
/// dollar-quoted literals and every parameter marker (<c>@p0</c>, <c>$1</c>, <c>?</c>) turned
/// into <c>?</c>, identifier quoting (<c>[x]</c>, <c>"x"</c>, <c>`x`</c>) removed, value lists
/// folded to <c>(?)</c>, whitespace collapsed and the text lower-cased. So the SQL BifrostQL built
/// with <c>@p0</c>, the same statement the server reports with <c>$1</c> or with the literal
/// substituted, and a SQL Server <c>exec sp_executesql N'...'</c> wrapper all share one
/// fingerprint. Pure and allocation-light; the text is never logged.
/// </summary>
public static partial class DbaFingerprint
{
    /// <summary>Statements longer than this are fingerprinted on their first part only.</summary>
    public const int MaxNormalizedChars = 16 * 1024;

    /// <summary><c>f:</c> plus 16 hex chars of SHA-256 over <see cref="Normalize"/>.</summary>
    public static string Of(string sql)
    {
        var normalized = Normalize(sql);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(normalized), hash);
        return "f:" + Convert.ToHexStringLower(hash[..8]);
    }

    /// <summary>
    /// The fingerprints a batch can be matched by: the whole batch first, then each statement in
    /// it (BifrostQL sends one batch per GraphQL query; Postgres and MySQL report its statements
    /// one by one).
    /// </summary>
    public static IReadOnlyList<string> OfBatch(string sql, BifrostDbProvider engine)
    {
        var whole = Of(sql);
        IReadOnlyList<string> parts;
        try
        {
            parts = DbaStatementGuard.Split(Unwrap(sql), engine);
        }
        catch (ArgumentException)
        {
            return [whole];
        }
        if (parts.Count <= 1)
            return [whole];
        var all = new List<string>(parts.Count + 1) { whole };
        foreach (var part in parts)
        {
            var f = Of(part);
            if (!all.Contains(f))
                all.Add(f);
        }
        return all;
    }

    /// <summary>The text a fingerprint is computed over (see the type summary).</summary>
    public static string Normalize(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        var text = Unwrap(sql);
        var sb = new StringBuilder(Math.Min(text.Length, MaxNormalizedChars));
        var i = 0;
        while (i < text.Length && sb.Length < MaxNormalizedChars)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';

            if (c == '-' && next == '-')
            {
                while (i < text.Length && text[i] != '\n') i++;
                Space(sb);
                continue;
            }
            if (c == '/' && next == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 2;
                Space(sb);
                continue;
            }
            if (c == '\'')
            {
                DropLiteralPrefix(sb);
                i = SkipQuoted(text, i, '\'');
                Emit(sb, '?');
                continue;
            }
            if (c == '"' || c == '`')
            {
                var end = SkipQuoted(text, i, c);
                AppendLower(sb, text.AsSpan(i + 1, Math.Max(0, end - i - 2)));
                i = end;
                continue;
            }
            if (c == '[')
            {
                var end = text.IndexOf(']', i + 1);
                end = end < 0 ? text.Length : end + 1;
                AppendLower(sb, text.AsSpan(i + 1, Math.Max(0, end - i - 2)));
                i = end;
                continue;
            }
            if (c == '$')
            {
                // $1 parameter, or a $tag$ ... $tag$ dollar-quoted literal.
                var j = i + 1;
                if (j < text.Length && char.IsAsciiDigit(text[j]))
                {
                    while (j < text.Length && char.IsAsciiDigit(text[j])) j++;
                    Emit(sb, '?');
                    i = j;
                    continue;
                }
                while (j < text.Length && (char.IsAsciiLetterOrDigit(text[j]) || text[j] == '_')) j++;
                if (j < text.Length && text[j] == '$')
                {
                    var tag = text.Substring(i, j - i + 1);
                    var close = text.IndexOf(tag, j + 1, StringComparison.Ordinal);
                    i = close < 0 ? text.Length : close + tag.Length;
                    Emit(sb, '?');
                    continue;
                }
            }
            if (c == '@' && next != '@' && (char.IsAsciiLetterOrDigit(next) || next == '_'))
            {
                var j = i + 1;
                while (j < text.Length && (char.IsAsciiLetterOrDigit(text[j]) || text[j] == '_')) j++;
                Emit(sb, '?');
                i = j;
                continue;
            }
            if (c == '@' && next == '@')
            {
                // A system variable: part of the statement's shape.
                var j = i + 2;
                while (j < text.Length && (char.IsAsciiLetterOrDigit(text[j]) || text[j] == '_' || text[j] == '.')) j++;
                AppendLower(sb, text.AsSpan(i, j - i));
                i = j;
                continue;
            }
            if (char.IsAsciiDigit(c) && !PrevIsWordChar(sb))
            {
                var j = i;
                if (c == '0' && (next == 'x' || next == 'X'))
                {
                    j += 2;
                    while (j < text.Length && char.IsAsciiHexDigit(text[j])) j++;
                }
                else
                {
                    while (j < text.Length && (char.IsAsciiDigit(text[j]) || text[j] == '.')) j++;
                    if (j < text.Length && (text[j] == 'e' || text[j] == 'E'))
                    {
                        var k = j + 1;
                        if (k < text.Length && (text[k] == '+' || text[k] == '-')) k++;
                        if (k < text.Length && char.IsAsciiDigit(text[k]))
                        {
                            j = k;
                            while (j < text.Length && char.IsAsciiDigit(text[j])) j++;
                        }
                    }
                }
                Emit(sb, '?');
                i = j;
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                Space(sb);
                i++;
                continue;
            }
            if (c is '(' or ')' or ',' or '=' or '<' or '>' or ';')
            {
                TrimSpace(sb);
                sb.Append(c);
                i++;
                continue;
            }
            sb.Append(char.ToLowerInvariant(c));
            i++;
        }

        var result = sb.ToString().Trim().TrimEnd(';').Trim();
        // Fold value lists: IN (?,?,?) and VALUES (?,?),(?,?) keep one shape however long.
        result = ValueList().Replace(result, "(?)");
        result = RepeatedRows().Replace(result, "(?)");
        return result;
    }

    /// <summary>The statement inside a SQL Server <c>exec sp_executesql N'...'</c> RPC, else the text itself.</summary>
    public static string Unwrap(string sql)
    {
        var m = SpExecuteSql().Match(sql);
        if (!m.Success)
            return sql;
        var start = m.Index + m.Length;
        var sb = new StringBuilder();
        for (var i = start; i < sql.Length; i++)
        {
            if (sql[i] == '\'')
            {
                if (i + 1 < sql.Length && sql[i + 1] == '\'')
                {
                    sb.Append('\'');
                    i++;
                    continue;
                }
                return sb.ToString();
            }
            sb.Append(sql[i]);
        }
        return sql;
    }

    private static int SkipQuoted(string text, int start, char quote)
    {
        var i = start + 1;
        while (i < text.Length)
        {
            if (text[i] == quote)
            {
                if (i + 1 < text.Length && text[i + 1] == quote)
                {
                    i += 2;
                    continue;
                }
                return i + 1;
            }
            if (text[i] == '\\' && quote != '"' && i + 1 < text.Length)
            {
                i += 2;
                continue;
            }
            i++;
        }
        return text.Length;
    }

    /// <summary>N'..', E'..', X'..', B'..': the prefix letter belongs to the literal.</summary>
    private static void DropLiteralPrefix(StringBuilder sb)
    {
        if (sb.Length == 0)
            return;
        var last = sb[^1];
        if (last is not ('n' or 'e' or 'x' or 'b'))
            return;
        if (sb.Length == 1 || !IsWordChar(sb[^2]))
            sb.Length--;
    }

    private static bool PrevIsWordChar(StringBuilder sb) => sb.Length > 0 && IsWordChar(sb[^1]) && sb[^1] != '?';

    private static bool IsWordChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '$' || c == '#';

    private static void Emit(StringBuilder sb, char c) => sb.Append(c);

    private static void AppendLower(StringBuilder sb, ReadOnlySpan<char> s)
    {
        foreach (var ch in s)
            sb.Append(char.ToLowerInvariant(ch));
    }

    private static void Space(StringBuilder sb)
    {
        if (sb.Length > 0 && sb[^1] is not (' ' or '(' or ',' or '=' or '<' or '>' or ';'))
            sb.Append(' ');
    }

    private static void TrimSpace(StringBuilder sb)
    {
        while (sb.Length > 0 && sb[^1] == ' ')
            sb.Length--;
    }

    [GeneratedRegex(@"\(\?(?:,\?)+\)")]
    private static partial Regex ValueList();

    [GeneratedRegex(@"\(\?\)(?:,\(\?\))+")]
    private static partial Regex RepeatedRows();

    [GeneratedRegex(@"^\s*exec(?:ute)?\s+(?:sys\.)?sp_executesql\s+N?'", RegexOptions.IgnoreCase)]
    private static partial Regex SpExecuteSql();
}
