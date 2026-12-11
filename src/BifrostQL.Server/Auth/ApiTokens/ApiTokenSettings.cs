using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace BifrostQL.Server.Auth.ApiTokens
{
    /// <summary>
    /// The root <c>ApiTokens</c> configuration section: opaque, revocable personal API tokens looked
    /// up in a table the application owns. <see cref="FromConfiguration"/> is the one parser and the
    /// validator; a section that cannot be served safely stops startup.
    /// <code>
    /// "ApiTokens": {
    ///   "Table": "public.api_tokens",          // required
    ///   "Prefix": "five_pat_",                 // required: every token starts with it
    ///   "People": { "SubjectColumn": "auth_subject", "EmailColumn": "email" },
    ///   "PersonContextKey": "person_id",
    ///   "Path": "/auth/api-tokens"
    /// }
    /// </code>
    /// </summary>
    internal sealed class ApiTokenSettings
    {
        /// <summary>The configuration section name, at the configuration root.</summary>
        public const string SectionName = "ApiTokens";

        /// <summary>The authentication scheme that validates the tokens.</summary>
        public const string Scheme = "BifrostApiToken";

        /// <summary>The policy scheme that sends a request bearing a token of this prefix to <see cref="Scheme"/>.</summary>
        public const string SelectorScheme = "BifrostApiTokenSelector";

        // A prefix is a plain identifier so it can never be confused with a JWT (three base64url
        // segments) or carry characters a header or a URL would mangle.
        private static readonly Regex PrefixPattern = new("^[A-Za-z][A-Za-z0-9_]{2,31}$", RegexOptions.CultureInvariant);
        private static readonly Regex NamePattern = new("^[A-Za-z_][A-Za-z0-9_]*(\\.[A-Za-z_][A-Za-z0-9_]*)?$", RegexOptions.CultureInvariant);
        private static readonly Regex ColumnPattern = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

        private ApiTokenSettings() { }

        /// <summary>The token table, <c>schema.name</c> or a name unique across schemas.</summary>
        public string Table { get; private init; } = null!;

        /// <summary>The prefix every token starts with; the selector routes on it.</summary>
        public string Prefix { get; private init; } = null!;

        /// <summary>The people table; null takes the table <c>person_id</c>'s foreign key names.</summary>
        public string? PeopleTable { get; private init; }

        /// <summary>The people table's key column; null takes its single primary key.</summary>
        public string? PeopleKey { get; private init; }

        /// <summary>The column holding the person's sign-in subject (what the user-context function is called with).</summary>
        public string SubjectColumn { get; private init; } = "auth_subject";

        /// <summary>The column holding the person's email (passed to the function, and the Basic username).</summary>
        public string EmailColumn { get; private init; } = "email";

        /// <summary>The user-context key the function returns the person's id under; checked against the token's person.</summary>
        public string PersonContextKey { get; private init; } = "person_id";

        /// <summary>The path of the mint endpoint (<c>POST</c>).</summary>
        public string Path { get; private init; } = "/auth/api-tokens";

        /// <summary>The GraphQL endpoint whose database holds the table; null selects the single endpoint.</summary>
        public string? Endpoint { get; private init; }

        /// <summary>Parses the root <c>ApiTokens</c> section, or returns null when it is absent.</summary>
        public static ApiTokenSettings? FromConfiguration(IConfiguration? configuration)
        {
            var section = configuration?.GetSection(SectionName);
            if (section is null || !section.Exists())
                return null;

            static string? Value(IConfiguration s, string key)
                => string.IsNullOrWhiteSpace(s[key]) ? null : s[key]!.Trim();

            var table = Value(section, "Table") ?? throw Invalid("ApiTokens:Table is required: the table the tokens are looked up in.");
            if (!NamePattern.IsMatch(table))
                throw Invalid($"ApiTokens:Table '{table}' is not a table name (name or schema.name).");
            var prefix = Value(section, "Prefix") ?? throw Invalid("ApiTokens:Prefix is required: every token starts with it.");
            if (!PrefixPattern.IsMatch(prefix))
                throw Invalid("ApiTokens:Prefix must be 3 to 32 letters, digits or underscores, starting with a letter.");
            // Every JWT starts "eyJ" (base64 of '{"'): such a prefix would send bearer JWTs here.
            if (prefix.StartsWith("eyJ", StringComparison.Ordinal))
                throw Invalid("ApiTokens:Prefix may not start with 'eyJ', which every JWT starts with.");

            var people = section.GetSection("People");
            var peopleTable = Value(people, "Table");
            if (peopleTable is not null && !NamePattern.IsMatch(peopleTable))
                throw Invalid($"ApiTokens:People:Table '{peopleTable}' is not a table name (name or schema.name).");
            var settings = new ApiTokenSettings
            {
                Table = table,
                Prefix = prefix,
                PeopleTable = peopleTable,
                PeopleKey = Column(people, "Key", null, "ApiTokens:People:Key"),
                SubjectColumn = Column(people, "SubjectColumn", "auth_subject", "ApiTokens:People:SubjectColumn")!,
                EmailColumn = Column(people, "EmailColumn", "email", "ApiTokens:People:EmailColumn")!,
                PersonContextKey = Value(section, "PersonContextKey") ?? "person_id",
                Path = Value(section, "Path") ?? "/auth/api-tokens",
                Endpoint = Value(section, "Endpoint"),
            };
            if (!settings.Path.StartsWith('/'))
                throw Invalid($"ApiTokens:Path must start with '/', not '{settings.Path}'.");
            return settings;

            static string? Column(IConfiguration s, string key, string? fallback, string name)
            {
                var value = string.IsNullOrWhiteSpace(s[key]) ? fallback : s[key]!.Trim();
                if (value is not null && !ColumnPattern.IsMatch(value))
                    throw Invalid($"{name} '{value}' is not a column name.");
                return value;
            }
        }

        /// <summary>True when <paramref name="token"/> carries this deployment's prefix.</summary>
        public bool HasPrefix(string token) => token.StartsWith(Prefix, StringComparison.Ordinal);

        private static InvalidOperationException Invalid(string message) => new(message);
    }
}
