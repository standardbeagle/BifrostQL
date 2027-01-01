using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server.Auth
{
    /// <summary>One endpoint's metadata as registered: its base rules, its metadata sources and its profiles.</summary>
    internal sealed record EndpointMetadata(
        string Path, IReadOnlyCollection<string> Rules, IReadOnlyList<IMetadataSource> Sources,
        BifrostProfileRegistry Profiles);

    /// <summary>
    /// Says at start which endpoints leave the sign-in table out because no metadata rule names it,
    /// and what to set. A rule that sets the table's <c>visibility</c> by name, either way, is the
    /// operator's decision and ends the message.
    /// </summary>
    internal sealed class SignInTableNotice(
        IEnumerable<LocalAuthOptions> signIns, IEnumerable<EndpointMetadata> endpoints,
        ILogger<SignInTableNotice> logger) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            foreach (var signIn in signIns)
            {
                var undecided = new List<string>();
                foreach (var endpoint in endpoints)
                    if (!await DecidesAsync(endpoint, signIn.UserTable).ConfigureAwait(false))
                        undecided.Add(endpoint.Path);
                if (undecided.Count == 0)
                    continue;
                logger.LogWarning(
                    "The local sign-in table '{Table}' is not served by {Endpoints}: no metadata rule sets its visibility by name. If an app, an " +
                    "adapter or the API-token people lookup reads it there, add '<schema>.{Table} {{ visibility: visible; " +
                    "policy-actions: read }}' with the actions it needs; '{Roles}' is then written only by callers a " +
                    "'<schema>.{Table}.{Roles} {{ write-requires: <role> }}' rule names, and '{PasswordHash}' is never served. To keep " +
                    "the table hidden and end this message, add '<schema>.{Table} {{ visibility: hidden }}'.",
                    signIn.UserTable, string.Join(", ", undecided), signIn.UserTable, signIn.RolesColumn,
                    signIn.UserTable, signIn.RolesColumn, signIn.PasswordHashColumn, signIn.UserTable);
            }
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        private async Task<bool> DecidesAsync(EndpointMetadata endpoint, string table)
        {
            var rules = new MetadataLoader(endpoint.Rules);
            if (SignInTables.IsDecision(SignInTables.NamedVisibility(rules, additionalMetadata: null, schema: null, table)))
                return true;
            if (endpoint.Sources.Count == 0)
                return false;
            try
            {
                var additional = await new CompositeMetadataSource(endpoint.Sources).LoadTableMetadataAsync().ConfigureAwait(false);
                return SignInTables.IsDecision(SignInTables.NamedVisibility(rules, additional, schema: null, table));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "The metadata sources of {Endpoint} could not be read at start, so it is not known whether a rule names the " +
                    "local sign-in table '{Table}'. Without one the table is not served.", endpoint.Path, table);
                return true;
            }
        }
    }
}
