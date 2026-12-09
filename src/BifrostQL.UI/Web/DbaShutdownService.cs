using BifrostQL.Dba.Recording;
using Microsoft.Extensions.Hosting;

namespace BifrostQL.UI.Web
{
    /// <summary>
    /// Stops every Performance-pane recording when the host stops (spec 2e cleanup path 4: app
    /// shutdown and window close, which stops the host). Best effort within the registry's stop
    /// budget; an XE session that outlives a crash is dropped by the next connection's sweep.
    /// </summary>
    internal sealed class DbaShutdownService(DbaRecorderRegistry registry) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task StopAsync(CancellationToken cancellationToken) => await registry.DisposeAsync();
    }
}
