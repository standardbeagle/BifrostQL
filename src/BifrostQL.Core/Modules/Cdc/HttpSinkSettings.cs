using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace BifrostQL.Core.Modules.Cdc
{
    /// <summary>
    /// The <c>Cdc:Http</c> configuration section: outbox rows whose aggregate starts with
    /// <see cref="AggregatePrefix"/> are sent as HTTP requests by the <see cref="HttpConnectorSink"/>,
    /// and their outcome is handed to <see cref="ResultFunction"/>. Parsed once by
    /// <see cref="FromConfiguration"/>, which is also the validator.
    /// </summary>
    public sealed class HttpSinkSettings
    {
        /// <summary>The configuration section that turns the HTTP connector sink on.</summary>
        public const string SectionKey = "Cdc:Http";

        /// <summary>The aggregate prefix used when <c>AggregatePrefix</c> is absent.</summary>
        public const string DefaultAggregatePrefix = "http.";

        /// <summary>The per-request timeout when <c>TimeoutSeconds</c> is absent.</summary>
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

        /// <summary>The most response-body bytes read and passed to the result function (1 MiB).</summary>
        public const int MaxResponseBytes = 1024 * 1024;

        private static readonly Regex Identifier = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);
        private static readonly Regex HostPattern = new("^(\\*\\.)?[A-Za-z0-9.-]+$", RegexOptions.CultureInvariant);

        private HttpSinkSettings(string aggregatePrefix, string resultSchema, string resultName, TimeSpan timeout,
            IReadOnlyList<string> allowedHosts, bool allowPrivateNetworks)
        {
            AggregatePrefix = aggregatePrefix;
            ResultFunctionSchema = resultSchema;
            ResultFunctionName = resultName;
            Timeout = timeout;
            AllowedHosts = allowedHosts;
            AllowPrivateNetworks = allowPrivateNetworks;
        }

        /// <summary>Rows whose aggregate starts with this prefix are HTTP requests.</summary>
        public string AggregatePrefix { get; }

        /// <summary>The result function's schema.</summary>
        public string ResultFunctionSchema { get; }

        /// <summary>The result function's name.</summary>
        public string ResultFunctionName { get; }

        /// <summary><c>schema.name</c> of the function called with <c>(payload jsonb, status int, headers jsonb, body text)</c>.</summary>
        public string ResultFunction => ResultFunctionSchema + "." + ResultFunctionName;

        /// <summary>The per-request timeout (token requests included). A timeout is a transient failure, status 0.</summary>
        public TimeSpan Timeout { get; }

        /// <summary>
        /// For a request with an absolute <c>url</c> (no connection or provider): the host names it
        /// may go to (<c>hooks.example.com</c>, or <c>*.example.com</c> for any subdomain). Empty
        /// means any public host.
        /// </summary>
        public IReadOnlyList<string> AllowedHosts { get; }

        /// <summary>
        /// For a request with an absolute <c>url</c>: whether it may connect to a private, link-local
        /// or loopback address. Off by default, so a URL a customer supplied cannot reach the
        /// operator's internal network (the address is checked after DNS resolution, at connect).
        /// </summary>
        public bool AllowPrivateNetworks { get; }

        /// <summary>
        /// Allows plain-http, loopback <c>url</c>s. Not read from configuration: the host sets it in
        /// the Development environment only.
        /// </summary>
        public bool AllowLoopbackUrls { get; init; }

        /// <summary>A copy with <see cref="AllowLoopbackUrls"/> on (the host's Development environment).</summary>
        public HttpSinkSettings WithLoopbackUrls()
            => new(AggregatePrefix, ResultFunctionSchema, ResultFunctionName, Timeout, AllowedHosts, AllowPrivateNetworks)
            {
                AllowLoopbackUrls = true,
            };

        /// <summary>True when <paramref name="host"/> is allowed by <see cref="AllowedHosts"/> (always, when it is empty).</summary>
        public bool IsHostAllowed(string host)
        {
            if (AllowedHosts.Count == 0)
                return true;
            foreach (var allowed in AllowedHosts)
            {
                if (allowed.StartsWith("*.", StringComparison.Ordinal))
                {
                    if (host.EndsWith(allowed[1..], StringComparison.OrdinalIgnoreCase) && host.Length > allowed.Length - 1)
                        return true;
                }
                else if (string.Equals(host, allowed, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Reads the section. Returns null when it is absent (the sink stays off). Throws
        /// <see cref="InvalidOperationException"/> naming the key for a missing or malformed
        /// <c>ResultFunction</c>, a blank <c>AggregatePrefix</c>, a <c>TimeoutSeconds</c> outside
        /// 1 to 300, or a malformed <c>AllowedHosts</c> entry.
        /// </summary>
        public static HttpSinkSettings? FromConfiguration(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);
            var section = configuration.GetSection(SectionKey);
            if (!section.Exists())
                return null;

            var function = section["ResultFunction"]?.Trim();
            var parts = function?.Split('.');
            if (parts is not { Length: 2 } || !Identifier.IsMatch(parts[0]) || !Identifier.IsMatch(parts[1]))
                throw new InvalidOperationException(
                    $"'{SectionKey}:ResultFunction' must name a schema-qualified function such as public.http_result; " +
                    "it is called with (payload jsonb, status int, headers jsonb, body text) for every final outcome.");

            var prefix = section["AggregatePrefix"];
            if (prefix is not null && string.IsNullOrWhiteSpace(prefix))
                throw new InvalidOperationException(
                    $"'{SectionKey}:AggregatePrefix' is blank; a blank prefix would send every outbox row as an HTTP request. " +
                    $"Remove it to use the default '{DefaultAggregatePrefix}'.");

            var timeout = DefaultTimeout;
            var timeoutText = section["TimeoutSeconds"];
            if (timeoutText is not null)
            {
                if (!int.TryParse(timeoutText, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var seconds) || seconds is < 1 or > 300)
                    throw new InvalidOperationException($"'{SectionKey}:TimeoutSeconds' must be a whole number from 1 to 300.");
                timeout = TimeSpan.FromSeconds(seconds);
            }

            var hosts = new List<string>();
            var hostsSection = section.GetSection("AllowedHosts");
            var hostValues = hostsSection.Value is { } joined
                ? joined.Split(',')
                : hostsSection.GetChildren().Select(c => c.Value ?? "").ToArray();
            foreach (var raw in hostValues)
            {
                var host = raw.Trim();
                if (host.Length == 0)
                    continue;
                if (!HostPattern.IsMatch(host))
                    throw new InvalidOperationException(
                        $"'{SectionKey}:AllowedHosts' entry '{host}' is not a host name (or *.domain).");
                hosts.Add(host);
            }

            var allowPrivate = section["AllowPrivateNetworks"];
            return new HttpSinkSettings(
                prefix ?? DefaultAggregatePrefix, parts[0], parts[1], timeout, hosts,
                allowPrivate is not null && bool.TryParse(allowPrivate, out var flag) && flag);
        }
    }
}
