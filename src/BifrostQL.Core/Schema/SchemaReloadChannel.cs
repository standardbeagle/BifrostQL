using System;
using System.Text.RegularExpressions;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;

namespace BifrostQL.Core.Schema
{
    /// <summary>
    /// The one parser of <c>:root { schema-reload-channel: name }</c>. Model load
    /// (<see cref="ModelConfigValidator"/>) and the channel listener both call it, so a value
    /// model load accepts is exactly the channel the host listens on.
    /// </summary>
    public static class SchemaReloadChannel
    {
        /// <summary>PostgreSQL's identifier limit (NAMEDATALEN - 1).</summary>
        public const int MaxLength = 63;

        // Lowercase only: NOTIFY folds an unquoted name to lowercase, and LISTEN quotes the
        // configured name, so a mixed-case name would never match `NOTIFY Name`. The name is
        // quoted through the dialect on top of this; the pattern keeps it a plain name.
        private static readonly Regex Identifier = new(
            "^[a-z_][a-z0-9_]*$", RegexOptions.CultureInvariant);

        /// <summary>The channel <paramref name="model"/> declares, or null when the key is absent.</summary>
        public static string? FromModel(IDbModel model)
        {
            ArgumentNullException.ThrowIfNull(model);
            return Parse(model.GetMetadataValue(MetadataKeys.Model.SchemaReloadChannel), model.Dialect);
        }

        /// <summary>
        /// Parses <paramref name="raw"/>. Null is "not configured". Throws
        /// <see cref="InvalidOperationException"/> for an empty value, a name that is not a plain
        /// lowercase identifier of at most <see cref="MaxLength"/> characters, or a
        /// <paramref name="dialect"/> with no notification channels. A null dialect (a model
        /// built by hand) skips only the dialect check.
        /// </summary>
        public static string? Parse(string? raw, ISqlDialect? dialect)
            => ParseChannel(raw, dialect, MetadataKeys.Model.SchemaReloadChannel, "bifrost_schema");

        /// <summary>
        /// The channel-name rules shared by every key that names a notification channel
        /// (<c>schema-reload-channel</c>, <c>outbox-wake-channel</c>); <paramref name="key"/> and
        /// <paramref name="example"/> only shape the messages.
        /// </summary>
        internal static string? ParseChannel(string? raw, ISqlDialect? dialect, string key, string example)
        {
            if (raw is null)
                return null;
            var name = raw.Trim();
            if (name.Length == 0)
                throw new InvalidOperationException(
                    $"the value is empty; name a notification channel such as {example}, or remove the key");
            if (name.Length > MaxLength || !Identifier.IsMatch(name))
                throw new InvalidOperationException(
                    $"'{name}' is not a channel name: use lowercase letters, digits and underscores, starting with a letter or underscore, at most {MaxLength} characters");
            if (dialect is not null && dialect.ListenStatement(name) is null)
                throw new InvalidOperationException(
                    $"this database has no notification channels; {key} needs PostgreSQL");
            return name;
        }
    }
}
