using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Modules.Cdc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace BifrostQL.Server
{
    /// <summary>
    /// A health check over the CDC outbox's sinks (<see cref="CdcSinkHealth"/>): Unhealthy while
    /// a sink is paused on a configuration problem (a rejected Postmark token, an unconfirmed
    /// sender), Degraded while one's latest delivery failed (a rate limit, an outage), Healthy
    /// otherwise. A sink the host registered itself is not watched. Its data names each sink with its state, reason and next try. The
    /// reason is log-safe: a status and an error code, never a token, an address or a payload.
    /// </summary>
    public sealed class CdcSinkHealthCheck : IHealthCheck
    {
        private readonly IServiceProvider _services;

        /// <param name="services">The host's services; the check builds the CDC sink if nothing has yet.</param>
        public CdcSinkHealthCheck(IServiceProvider services)
            => _services = services ?? throw new ArgumentNullException(nameof(services));

        /// <inheritdoc />
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            // The sink (and its guards) is built on first use; build it so a host checked before
            // the dispatcher started still reports its sinks.
            _services.GetService<IEventSink>();
            var statuses = _services.GetService<CdcSinkHealth>()?.Statuses ?? Array.Empty<CdcSinkStatus>();
            var data = new Dictionary<string, object>();
            foreach (var status in statuses)
            {
                data[status.Name] = status.Reason is null
                    ? status.State.ToString()
                    : $"{status.State}: {status.Reason} (since {status.Since:O}" +
                        (status.NextAttemptAt is { } next ? $", next try {next:O})" : ")");
            }

            var paused = statuses.Where(s => s.State == CdcSinkState.Paused).ToList();
            if (paused.Count > 0)
                return Task.FromResult(new HealthCheckResult(context.Registration.FailureStatus,
                    $"CDC sink {string.Join(", ", paused.Select(s => $"'{s.Name}' is paused: {s.Reason}"))}. Events are held until its configuration is fixed.",
                    data: data));
            var backingOff = statuses.Where(s => s.State == CdcSinkState.BackingOff).ToList();
            if (backingOff.Count > 0)
                return Task.FromResult(HealthCheckResult.Degraded(
                    $"CDC sink {string.Join(", ", backingOff.Select(s => $"'{s.Name}' is backing off: {s.Reason}"))}. Events wait and are retried.",
                    data: data));
            return Task.FromResult(HealthCheckResult.Healthy("No CDC sink is failing.", data));
        }
    }

    /// <summary>Registers <see cref="CdcSinkHealthCheck"/> on a host's health checks.</summary>
    public static class CdcSinkHealthCheckExtensions
    {
        /// <summary>
        /// Adds the CDC sink health check: <c>builder.Services.AddHealthChecks().AddBifrostCdcSinks();</c>.
        /// A paused sink reports <paramref name="failureStatus"/> (default Unhealthy).
        /// </summary>
        public static IHealthChecksBuilder AddBifrostCdcSinks(
            this IHealthChecksBuilder builder, string name = "cdc-sinks", HealthStatus? failureStatus = null,
            IEnumerable<string>? tags = null)
        {
            if (builder is null) throw new ArgumentNullException(nameof(builder));
            return builder.Add(new HealthCheckRegistration(
                name, sp => new CdcSinkHealthCheck(sp), failureStatus ?? HealthStatus.Unhealthy, tags));
        }
    }
}
