using System;
using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace BifrostQL.Core.Modules.Cdc
{
    /// <summary>
    /// The <c>Cdc:Delivery</c> configuration section: how long the outbox dispatcher keeps
    /// retrying an event that fails transiently, and how it backs off between tries. Parsed once
    /// by <see cref="FromConfiguration"/>, which the host's registration calls, so a section that
    /// passes startup is the section the dispatcher runs with.
    ///
    /// <para>The budget is measured in time, not tries: a row that keeps failing is retried until
    /// it is older than <see cref="RetryFor"/> (default 72 hours) and has itself failed at least
    /// <see cref="MinAttemptsBeforeAgeLimit"/> times, so a provider outage or a token rotation that
    /// lasts hours delivers afterwards. <see cref="MaxAttempts"/> adds an attempt cap when set.</para>
    /// </summary>
    public sealed class OutboxDeliverySettings
    {
        /// <summary>The configuration section.</summary>
        public const string SectionKey = "Cdc:Delivery";

        /// <summary>Configuration key for <see cref="RetryFor"/>.</summary>
        public const string RetryForKey = SectionKey + ":RetryFor";

        /// <summary>Configuration key for <see cref="MaxAttempts"/>.</summary>
        public const string MaxAttemptsKey = SectionKey + ":MaxAttempts";

        /// <summary>Configuration key for <see cref="BaseBackoff"/>.</summary>
        public const string BaseBackoffKey = SectionKey + ":BaseBackoff";

        /// <summary>Configuration key for <see cref="MaxBackoff"/>.</summary>
        public const string MaxBackoffKey = SectionKey + ":MaxBackoff";

        /// <summary>Configuration key for <see cref="MaxConcurrency"/>.</summary>
        public const string MaxConcurrencyKey = SectionKey + ":MaxConcurrency";

        /// <summary>The default <see cref="MaxConcurrency"/>: 4 keys delivered at once.</summary>
        public const int DefaultMaxConcurrency = 4;

        /// <summary>The default <see cref="RetryFor"/>: 72 hours.</summary>
        public static readonly TimeSpan DefaultRetryFor = TimeSpan.FromHours(72);

        /// <summary>The default <see cref="BaseBackoff"/>: 1 second.</summary>
        public static readonly TimeSpan DefaultBaseBackoff = TimeSpan.FromSeconds(1);

        /// <summary>The default <see cref="MaxBackoff"/>: 5 minutes.</summary>
        public static readonly TimeSpan DefaultMaxBackoff = TimeSpan.FromMinutes(5);

        /// <summary>
        /// The failed attempts a row must have had itself before its age can dead-letter it. A row
        /// that waited out a long sink pause, or that an operator re-queued, is older than
        /// <see cref="RetryFor"/> already; this floor gives it a real run of retries first.
        /// </summary>
        public const int MinAttemptsBeforeAgeLimit = 10;

        /// <summary>The defaults: retry for 72 hours, no attempt cap, back-off 1 s to 5 min, 4 keys at once.</summary>
        public static OutboxDeliverySettings Default { get; } = new(
            DefaultRetryFor, 0, DefaultBaseBackoff, DefaultMaxBackoff, DefaultMaxConcurrency);

        /// <summary>Builds settings; use <see cref="FromConfiguration"/> for a host's section.</summary>
        /// <param name="retryFor">How long a failing row is retried, from its <c>created_at</c>. Zero or less turns the age limit off.</param>
        /// <param name="maxAttempts">An attempt cap; zero or less means none.</param>
        /// <param name="baseBackoff">The first back-off step.</param>
        /// <param name="maxBackoff">The back-off ceiling.</param>
        /// <param name="maxConcurrency">How many keys one pass delivers at once (at least 1).</param>
        public OutboxDeliverySettings(
            TimeSpan retryFor, int maxAttempts, TimeSpan baseBackoff, TimeSpan maxBackoff, int maxConcurrency = DefaultMaxConcurrency)
        {
            if (baseBackoff <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(baseBackoff), "The base back-off must be positive.");
            if (maxBackoff < baseBackoff)
                throw new ArgumentOutOfRangeException(nameof(maxBackoff), "The back-off ceiling must not be below the base.");
            RetryFor = retryFor > TimeSpan.Zero ? retryFor : TimeSpan.Zero;
            MaxAttempts = maxAttempts > 0 ? maxAttempts : 0;
            BaseBackoff = baseBackoff;
            MaxBackoff = maxBackoff;
            MaxConcurrency = maxConcurrency < 1 ? 1 : maxConcurrency;
        }

        /// <summary>
        /// How long a transiently failing row is retried, measured from its <c>created_at</c>.
        /// Once older than this, and with at least <see cref="MinAttemptsBeforeAgeLimit"/> failed
        /// attempts of its own, its next transient failure dead-letters it. Zero: no age limit.
        /// </summary>
        public TimeSpan RetryFor { get; }

        /// <summary>An attempt cap: a row whose failed attempts reach it is dead-lettered. Zero: no cap (the default).</summary>
        public int MaxAttempts { get; }

        /// <summary>The first back-off step after a transient failure; it doubles per attempt.</summary>
        public TimeSpan BaseBackoff { get; }

        /// <summary>The back-off ceiling, which also caps a downstream's <c>Retry-After</c>.</summary>
        public TimeSpan MaxBackoff { get; }

        /// <summary>
        /// How many keys one drain pass delivers at the same time. Each key's events still go one
        /// at a time in id order; only different keys overlap. 1 delivers strictly one at a time.
        /// </summary>
        public int MaxConcurrency { get; }

        /// <summary>
        /// True when a row with <paramref name="attempts"/> failed attempts (counting the one just
        /// made) and created at <paramref name="createdAt"/> has used up its budget at <paramref name="now"/>.
        /// </summary>
        public bool IsExhausted(int attempts, DateTime? createdAt, DateTime now)
        {
            if (MaxAttempts > 0 && attempts >= MaxAttempts)
                return true;
            if (RetryFor <= TimeSpan.Zero || createdAt is not { } created || attempts < MinAttemptsBeforeAgeLimit)
                return false;
            var createdUtc = created.Kind == DateTimeKind.Local ? created.ToUniversalTime() : DateTime.SpecifyKind(created, DateTimeKind.Utc);
            return now - createdUtc >= RetryFor;
        }

        /// <summary>
        /// Reads the <c>Cdc:Delivery</c> section; the defaults for anything absent. Throws
        /// <see cref="InvalidOperationException"/> naming the key when a value does not parse.
        /// Durations take a .NET time span (<c>3.00:00:00</c>) or a number with a unit
        /// (<c>72h</c>, <c>30m</c>, <c>15s</c>, <c>3d</c>).
        /// </summary>
        public static OutboxDeliverySettings FromConfiguration(IConfiguration configuration)
        {
            if (configuration is null) throw new ArgumentNullException(nameof(configuration));
            var section = configuration.GetSection(SectionKey);
            if (!section.Exists())
                return Default;

            var retryFor = Duration(section["RetryFor"], RetryForKey, DefaultRetryFor, allowZero: true);
            var baseBackoff = Duration(section["BaseBackoff"], BaseBackoffKey, DefaultBaseBackoff, allowZero: false);
            var maxBackoff = Duration(section["MaxBackoff"], MaxBackoffKey, DefaultMaxBackoff, allowZero: false);
            if (maxBackoff < baseBackoff)
                throw new InvalidOperationException($"'{MaxBackoffKey}' must not be below '{BaseBackoffKey}'.");
            var maxAttempts = Count(section["MaxAttempts"], MaxAttemptsKey, 0, min: 0);
            var concurrency = Count(section["MaxConcurrency"], MaxConcurrencyKey, DefaultMaxConcurrency, min: 1);
            return new OutboxDeliverySettings(retryFor, maxAttempts, baseBackoff, maxBackoff, concurrency);
        }

        private static int Count(string? value, string key, int fallback, int min)
        {
            if (string.IsNullOrWhiteSpace(value))
                return fallback;
            if (!int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < min)
                throw new InvalidOperationException($"'{key}' must be a whole number of at least {min}.");
            return n;
        }

        /// <summary>Parses a duration as a time span or a number with a unit (s, m, h, d); null for blank.</summary>
        internal static TimeSpan? ParseDuration(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;
            var text = value.Trim();
            var unit = char.ToLowerInvariant(text[^1]);
            if (unit is 's' or 'm' or 'h' or 'd'
                && double.TryParse(text[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var amount)
                && amount >= 0)
            {
                return unit switch
                {
                    's' => TimeSpan.FromSeconds(amount),
                    'm' => TimeSpan.FromMinutes(amount),
                    'h' => TimeSpan.FromHours(amount),
                    _ => TimeSpan.FromDays(amount),
                };
            }
            return TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var span) && span >= TimeSpan.Zero ? span : null;
        }

        private static TimeSpan Duration(string? value, string key, TimeSpan fallback, bool allowZero)
        {
            if (string.IsNullOrWhiteSpace(value))
                return fallback;
            var parsed = ParseDuration(value)
                ?? throw new InvalidOperationException(
                    $"'{key}' must be a duration such as '72h', '30m', '15s' or '3.00:00:00'.");
            if (!allowZero && parsed <= TimeSpan.Zero)
                throw new InvalidOperationException($"'{key}' must be longer than zero.");
            return parsed;
        }
    }
}
