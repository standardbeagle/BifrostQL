using System;
using Microsoft.Extensions.Configuration;

namespace BifrostQL.Core.Modules.Cdc
{
    /// <summary>
    /// The <c>Cdc:Postmark</c> configuration section: sends outbox rows whose <c>aggregate</c>
    /// starts with <see cref="AggregatePrefix"/> as Postmark template emails. Parsed once by
    /// <see cref="FromConfiguration"/>, which both the host's sink registration and any validator
    /// call, so a section that passes validation is the section the sink runs with.
    ///
    /// <para>A class, not a record: a record's generated <c>ToString</c> would print the server
    /// token into any log line that formats the settings.</para>
    /// </summary>
    public sealed class PostmarkSinkSettings
    {
        /// <summary>The configuration section that turns the Postmark sink on.</summary>
        public const string SectionKey = "Cdc:Postmark";

        /// <summary>Configuration key for the Postmark server API token (required when the section is present).</summary>
        public const string ServerTokenKey = SectionKey + ":ServerToken";

        /// <summary>Configuration key for the sender address (required when the section is present).</summary>
        public const string FromKey = SectionKey + ":From";

        /// <summary>Configuration key for the aggregate prefix that routes a row to Postmark (default <c>email.</c>).</summary>
        public const string AggregatePrefixKey = SectionKey + ":AggregatePrefix";

        /// <summary>Configuration key for the default Postmark message stream (optional; Postmark's default stream when absent).</summary>
        public const string MessageStreamKey = SectionKey + ":MessageStream";

        /// <summary>The aggregate prefix used when <see cref="AggregatePrefixKey"/> is absent.</summary>
        public const string DefaultAggregatePrefix = "email.";

        private PostmarkSinkSettings(string serverToken, string from, string aggregatePrefix, string? messageStream)
        {
            ServerToken = serverToken;
            From = from;
            AggregatePrefix = aggregatePrefix;
            MessageStream = messageStream;
        }

        /// <summary>The Postmark server API token. Never logged.</summary>
        public string ServerToken { get; }

        /// <summary>The sender address (a confirmed Postmark sender signature).</summary>
        public string From { get; }

        /// <summary>Rows whose aggregate starts with this prefix go to Postmark; the rest of the aggregate is the template alias.</summary>
        public string AggregatePrefix { get; }

        /// <summary>The message stream used when the payload names none; null for Postmark's default.</summary>
        public string? MessageStream { get; }

        /// <summary>
        /// Reads the <c>Cdc:Postmark</c> section. Returns null when the section is absent (the
        /// Postmark sink stays off). Throws <see cref="InvalidOperationException"/> naming the
        /// missing key when the section is present but <c>ServerToken</c> or <c>From</c> is blank;
        /// the message never contains the token's value.
        /// </summary>
        public static PostmarkSinkSettings? FromConfiguration(IConfiguration configuration)
        {
            if (configuration is null) throw new ArgumentNullException(nameof(configuration));

            var section = configuration.GetSection(SectionKey);
            if (!section.Exists())
                return null;

            var token = section["ServerToken"];
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException(
                    $"'{SectionKey}' is configured but '{ServerTokenKey}' is missing or blank. " +
                    "Set the Postmark server API token, or remove the section to turn the Postmark sink off.");

            var from = section["From"];
            if (string.IsNullOrWhiteSpace(from))
                throw new InvalidOperationException(
                    $"'{SectionKey}' is configured but '{FromKey}' is missing or blank. " +
                    "Set the sender address (a confirmed Postmark sender signature).");

            var prefix = section["AggregatePrefix"];
            if (prefix is not null && string.IsNullOrWhiteSpace(prefix))
                throw new InvalidOperationException(
                    $"'{AggregatePrefixKey}' is blank; a blank prefix would send every outbox row as email. " +
                    $"Remove it to use the default '{DefaultAggregatePrefix}'.");

            var stream = section["MessageStream"];
            return new PostmarkSinkSettings(
                token.Trim(),
                from.Trim(),
                prefix ?? DefaultAggregatePrefix,
                string.IsNullOrWhiteSpace(stream) ? null : stream.Trim());
        }
    }
}
