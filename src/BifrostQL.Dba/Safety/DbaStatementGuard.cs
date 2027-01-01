using BifrostQL.Core.Model;

namespace BifrostQL.Dba.Safety;

/// <summary>
/// Splits statement text the way the SQL console does (a C# port of
/// <c>frontend/src/lib/sql-statements.ts</c>; parity cases in <c>DbaStatementGuardTests</c>), so
/// Explain can refuse anything that is more than one statement (spec 3.3): explaining must never
/// run an extra statement, and Microsoft.Data.Sqlite and the MySQL driver both run every
/// statement in the command text.
///
/// <para>Strings (<c>'…'</c> with <c>''</c>; backslash escapes on MySQL and in Postgres
/// <c>E'…'</c>), quoted identifiers (<c>"…"</c>, SQL Server <c>[…]</c>, MySQL backticks),
/// Postgres dollar quotes (<c>$$…$$</c>, <c>$tag$…$tag$</c>), line comments (<c>--</c>, MySQL
/// <c>#</c>) and block comments (nesting on Postgres) are single tokens, so a <c>;</c> inside any
/// of them never splits. Block depth follows the TS splitter: <c>BEGIN</c> (unless it starts a
/// transaction) and <c>CASE</c> open, <c>END</c> closes except MySQL's <c>END IF/LOOP/WHILE/REPEAT</c>;
/// SQL Server <c>GO</c> alone on its line ends a batch and a T-SQL
/// <c>CREATE/ALTER PROCEDURE/FUNCTION/TRIGGER/VIEW</c> runs to the end of its batch. Unterminated
/// quotes and comments run to the end of the text (they cannot hide a separator from the server
/// either: the server rejects them).</para>
/// </summary>
public static class DbaStatementGuard
{
    public const string MoreThanOneMessage = "Explain one statement at a time.";
    public const string EmptyMessage = "Enter a statement to explain.";

    private enum Kind { Word, Quoted, Comment, Semicolon, Other }

    private readonly record struct Token(Kind Kind, string Upper, int From, int To);

    private static readonly HashSet<string> TransactionBeginFollowers = new(StringComparer.Ordinal)
    {
        "TRANSACTION", "TRAN", "WORK", "DEFERRED", "IMMEDIATE", "EXCLUSIVE", "DISTRIBUTED", "ISOLATION",
    };

    private static readonly HashSet<string> UncountedEndFollowers = new(StringComparer.Ordinal) { "IF", "LOOP", "WHILE", "REPEAT" };

    private static readonly HashSet<string> BatchScopedObjects = new(StringComparer.Ordinal) { "PROCEDURE", "PROC", "FUNCTION", "TRIGGER", "VIEW" };

    // Words that make a statement more than a read. A WITH or SELECT carrying one of these is
    // treated as a write for "Explain (run)" (spec 3.3): SELECT … INTO creates a table, FOR UPDATE
    // takes locks, a data-modifying CTE writes.
    private static readonly HashSet<string> WriteWords = new(StringComparer.Ordinal)
    {
        "INSERT", "UPDATE", "DELETE", "MERGE", "INTO", "CALL", "EXEC", "EXECUTE", "TRUNCATE", "DROP",
        "CREATE", "ALTER", "GRANT", "REVOKE", "LOCK", "REPLACE", "UPSERT", "COPY", "SET", "DO",
    };

    // Words that give a statement starting with SELECT or WITH an effect a cancel would undo.
    private static readonly HashSet<string> EffectWords = new(StringComparer.Ordinal)
    {
        "INSERT", "UPDATE", "DELETE", "MERGE", "INTO", "EXEC", "EXECUTE", "CREATE", "ALTER", "DROP", "TRUNCATE",
        "BEGIN", "COMMIT", "ROLLBACK", "SET",
    };

    /// <summary>The statements in <paramref name="text"/>, trailing <c>;</c> and whitespace stripped.</summary>
    public static IReadOnlyList<string> Split(string text, BifrostDbProvider engine)
    {
        ArgumentNullException.ThrowIfNull(text);
        var tokens = Tokenize(text, engine);
        var isMsSql = engine == BifrostDbProvider.SqlServer;
        var statements = new List<string>();

        int? start = null;
        var end = 0;
        var depth = 0;
        var batchScoped = false;
        var firstIndex = -1;

        Token? SignificantAfter(int i)
        {
            for (var j = i + 1; j < tokens.Count; j++)
                if (tokens[j].Kind != Kind.Comment) return tokens[j];
            return null;
        }

        void Flush()
        {
            if (start is { } s)
            {
                var statement = text[s..end].TrimEnd();
                if (statement.EndsWith(';')) statement = statement[..^1];
                statement = statement.Trim();
                if (statement.Length > 0) statements.Add(statement);
            }
            start = null;
            depth = 0;
            batchScoped = false;
            firstIndex = -1;
        }

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (isMsSql && IsGoSeparator(text, token))
            {
                Flush();
                continue;
            }
            if (start is null)
            {
                if (token.Kind is Kind.Comment or Kind.Semicolon) continue;
                start = token.From;
                firstIndex = i;
                if (isMsSql) batchScoped = IsBatchScopedCreate(tokens, i);
            }
            end = token.To;

            if (token.Kind == Kind.Semicolon)
            {
                if (depth == 0 && !batchScoped) Flush();
                continue;
            }
            if (token.Kind != Kind.Word || i < firstIndex) continue;

            switch (token.Upper)
            {
                case "BEGIN":
                {
                    var next = SignificantAfter(i);
                    var startsTransaction = next is null || next.Value.Kind == Kind.Semicolon
                        || (next.Value.Kind == Kind.Word && TransactionBeginFollowers.Contains(next.Value.Upper));
                    if (!startsTransaction) depth++;
                    break;
                }
                case "CASE":
                    depth++;
                    break;
                case "END":
                {
                    var next = SignificantAfter(i);
                    if (!(next is { Kind: Kind.Word } n && UncountedEndFollowers.Contains(n.Upper)))
                        depth = Math.Max(0, depth - 1);
                    break;
                }
            }
        }
        Flush();
        return statements;
    }

    /// <summary>
    /// The single statement in <paramref name="text"/>, or the client-caused refusal
    /// (<see cref="MoreThanOneMessage"/> / <see cref="EmptyMessage"/>).
    /// </summary>
    public static string RequireSingle(string text, BifrostDbProvider engine)
    {
        var statements = Split(text, engine);
        return statements.Count switch
        {
            0 => throw new ArgumentException(EmptyMessage),
            1 => statements[0],
            _ => throw new ArgumentException(MoreThanOneMessage),
        };
    }

    /// <summary>
    /// True when <paramref name="statement"/> (one statement) is a plain read: it starts with
    /// SELECT, WITH, TABLE or VALUES and carries no write word outside strings, quoted names and
    /// comments. Anything else needs the write confirmation before "Explain (run)" executes it.
    /// </summary>
    public static bool IsPlainRead(string statement, BifrostDbProvider engine)
    {
        var words = Words(statement, engine);
        if (words.Count == 0 || words[0] is not ("SELECT" or "WITH" or "TABLE" or "VALUES"))
            return false;
        return !words.Any(WriteWords.Contains);
    }

    /// <summary>
    /// True when <paramref name="statement"/> only reads: a SELECT, WITH, TABLE or VALUES with no
    /// word that writes, runs a procedure or ends a transaction. Such a statement can be cancelled
    /// partway, and cannot open a transaction. Looser than <see cref="IsPlainRead"/>, which also
    /// refuses words that are function names (<c>REPLACE</c>) because it guards a promise to the user.
    /// </summary>
    public static bool CanCancelPartway(string statement, BifrostDbProvider engine)
    {
        var words = Words(statement, engine);
        return words.FirstOrDefault() is "SELECT" or "WITH" or "TABLE" or "VALUES" && !words.Any(EffectWords.Contains);
    }

    /// <summary>
    /// How <paramref name="statement"/> moves the session's transaction: true when it opens one and
    /// leaves it open, false when it ends one, null when it does neither. A batch that holds both
    /// (T-SQL needs no <c>;</c> between statements) is null: only the database knows how it ended.
    /// </summary>
    public static bool? OpensTransaction(string statement, BifrostDbProvider engine)
    {
        var words = Words(statement, engine);
        if (words.Count == 0) return null;
        var opens = words[0] == "BEGIN" && (words.Count == 1 || TransactionBeginFollowers.Contains(words[1]))
            || words[0] == "START" && words.Count > 1 && words[1] == "TRANSACTION";
        if (opens) return EndsTransaction(words) ? null : true;
        return words[0] is "COMMIT" or "ROLLBACK" or "END" ? false : null;
    }

    /// <summary>
    /// True when a T-SQL batch carries a COMMIT or ROLLBACK of its own. "Explain (run)" promises to
    /// roll the statement back, and such a batch would end the transaction that does it. Both words
    /// are reserved in T-SQL; the other engines run a single statement, which cannot hold one.
    /// </summary>
    public static bool EndsItsOwnTransaction(string statement, BifrostDbProvider engine)
        => engine == BifrostDbProvider.SqlServer && EndsTransaction(Words(statement, engine));

    private static bool EndsTransaction(List<string> words) => words.Contains("COMMIT") || words.Contains("ROLLBACK");

    private static List<string> Words(string statement, BifrostDbProvider engine)
        => Tokenize(statement, engine).Where(t => t.Kind == Kind.Word).Select(t => t.Upper).ToList();

    private static bool IsGoSeparator(string source, Token token)
    {
        if (token.Kind != Kind.Word || token.Upper != "GO") return false;
        var lineStart = token.From == 0 ? 0 : source.LastIndexOf('\n', token.From - 1) + 1;
        var lineEndAt = source.IndexOf('\n', token.To);
        var lineEnd = lineEndAt == -1 ? source.Length : lineEndAt;
        if (source[lineStart..token.From].Trim().Length != 0) return false;
        var rest = source[token.To..lineEnd].Trim();
        return rest.All(char.IsAsciiDigit);
    }

    private static bool IsBatchScopedCreate(List<Token> tokens, int i)
    {
        var words = new List<string>(4);
        for (var j = i; j < tokens.Count && words.Count < 4; j++)
            if (tokens[j].Kind != Kind.Comment) words.Add(tokens[j].Upper);
        string At(int k) => k < words.Count ? words[k] : "";
        if (At(0) == "ALTER") return BatchScopedObjects.Contains(At(1));
        if (At(0) != "CREATE") return false;
        if (At(1) == "OR" && At(2) == "ALTER") return BatchScopedObjects.Contains(At(3));
        return BatchScopedObjects.Contains(At(1));
    }

    private static List<Token> Tokenize(string s, BifrostDbProvider engine)
    {
        var tokens = new List<Token>();
        var isMySql = engine == BifrostDbProvider.MySql;
        var isPg = engine == BifrostDbProvider.PostgreSql;
        var isMsSql = engine == BifrostDbProvider.SqlServer;
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            var from = i;
            if (char.IsWhiteSpace(c)) { i++; continue; }

            if ((c == '-' && At(s, i + 1) == '-') || (isMySql && c == '#'))
            {
                while (i < s.Length && s[i] != '\n') i++;
                tokens.Add(new Token(Kind.Comment, "", from, i));
                continue;
            }
            if (c == '/' && At(s, i + 1) == '*')
            {
                i += 2;
                var nest = 1;
                while (i < s.Length && nest > 0)
                {
                    if (s[i] == '*' && At(s, i + 1) == '/') { nest--; i += 2; }
                    else if (isPg && s[i] == '/' && At(s, i + 1) == '*') { nest++; i += 2; }
                    else i++;
                }
                tokens.Add(new Token(Kind.Comment, "", from, i));
                continue;
            }
            if (c == ';')
            {
                tokens.Add(new Token(Kind.Semicolon, ";", from, ++i));
                continue;
            }
            if (c == '\'')
            {
                var backslash = isMySql || (isPg && from > 0 && (s[from - 1] is 'E' or 'e') && !IsWordChar(At(s, from - 2)));
                i = SkipQuoted(s, i, '\'', backslash);
                tokens.Add(new Token(Kind.Quoted, "", from, i));
                continue;
            }
            if (c == '"')
            {
                i = SkipQuoted(s, i, '"', isMySql);
                tokens.Add(new Token(Kind.Quoted, "", from, i));
                continue;
            }
            if (c == '`' && isMySql)
            {
                i = SkipQuoted(s, i, '`', false);
                tokens.Add(new Token(Kind.Quoted, "", from, i));
                continue;
            }
            if (c == '[' && isMsSql)
            {
                i = SkipQuoted(s, i, ']', false);
                tokens.Add(new Token(Kind.Quoted, "", from, i));
                continue;
            }
            if (c == '$' && isPg && TryDollarTag(s, i, out var tag))
            {
                var close = s.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
                i = close < 0 ? s.Length : close + tag.Length;
                tokens.Add(new Token(Kind.Quoted, "", from, i));
                continue;
            }
            if (IsWordChar(c))
            {
                while (i < s.Length && IsWordChar(s[i])) i++;
                // A Postgres E'…' prefix is part of the string that follows.
                if (isPg && i - from == 1 && (c is 'E' or 'e') && At(s, i) == '\'')
                    continue;
                tokens.Add(new Token(Kind.Word, s[from..i].ToUpperInvariant(), from, i));
                continue;
            }
            tokens.Add(new Token(Kind.Other, c.ToString(), from, ++i));
        }
        return tokens;
    }

    private static char At(string s, int i) => i >= 0 && i < s.Length ? s[i] : '\0';

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>Index just past the quoted token starting at <paramref name="i"/> (or the end).</summary>
    private static int SkipQuoted(string s, int i, char close, bool backslash)
    {
        i++;
        while (i < s.Length)
        {
            if (backslash && s[i] == '\\') { i += 2; continue; }
            if (s[i] == close)
            {
                if (At(s, i + 1) == close) { i += 2; continue; }
                return i + 1;
            }
            i++;
        }
        return s.Length;
    }

    /// <summary><c>$$</c> or <c>$tag$</c> (tag = identifier, not starting with a digit) at <paramref name="i"/>.</summary>
    private static bool TryDollarTag(string s, int i, out string tag)
    {
        tag = "";
        // $1 is a parameter, not a quote.
        var j = i + 1;
        if (j < s.Length && char.IsAsciiDigit(s[j])) return false;
        while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] == '_')) j++;
        if (j >= s.Length || s[j] != '$') return false;
        tag = s[i..(j + 1)];
        return true;
    }
}
