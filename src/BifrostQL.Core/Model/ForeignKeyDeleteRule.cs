namespace BifrostQL.Core.Model
{
    /// <summary>
    /// The one spelling of a foreign key's ON DELETE rule, whatever the engine's catalog calls it
    /// (SQL Server's <c>SET_NULL</c>, PostgreSQL's <c>confdeltype</c> letter, MySQL's and
    /// SQLite's <c>SET NULL</c>). <c>_dbSchema</c> publishes it on each join as <c>onDelete</c>,
    /// so the editor's delete confirm can say what will happen to the rows that link to a row.
    /// </summary>
    public static class ForeignKeyDeleteRule
    {
        public const string Cascade = "CASCADE";
        public const string SetNull = "SET NULL";
        public const string SetDefault = "SET DEFAULT";
        public const string Restrict = "RESTRICT";
        public const string NoAction = "NO ACTION";

        /// <summary>
        /// <paramref name="raw"/> as one of the five rules: case, underscores and spaces are
        /// ignored, and PostgreSQL's <c>confdeltype</c> letters (<c>a</c> no action,
        /// <c>r</c> restrict, <c>c</c> cascade, <c>n</c> set null, <c>d</c> set default) are
        /// read. Null for anything else.
        /// </summary>
        public static string? Normalize(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            var key = raw.Trim().Replace('_', ' ').ToUpperInvariant();
            return key switch
            {
                "CASCADE" or "C" => Cascade,
                "SET NULL" or "N" => SetNull,
                "SET DEFAULT" or "D" => SetDefault,
                "RESTRICT" or "R" => Restrict,
                "NO ACTION" or "A" => NoAction,
                _ => null,
            };
        }
    }
}
