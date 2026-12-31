using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Schema;
using GraphQL;

namespace BifrostQL.Server
{
    /// <summary>
    /// Whether this host may serve a link object (<c>link-read</c>), so whether an anonymous
    /// request may hold a link value. The error log asks it: with auth off every caller could be a
    /// link caller, and on a host without a link object there is no value to keep out of the log.
    /// <para>The answer covers the whole host, not the request's model: a link sent to the wrong
    /// endpoint, or without its profile, fails there and its error quotes the value. It is true
    /// whenever this cannot tell, so an unknown endpoint or an unloaded model withholds.</para>
    /// </summary>
    internal sealed class LinkReadDeclarations(PathCache<Inputs> endpoints, BifrostProfileRegistry profiles)
    {
        private readonly Dictionary<string, bool?> _byPath = new(StringComparer.Ordinal);

        /// <summary>
        /// Records <paramref name="path"/> (the PathCache key). Rules that name the key decide it,
        /// and so do rules that do not when there is no metadata source to name it instead.
        /// </summary>
        public void Add(string path, IEnumerable<string> rules, IReadOnlyCollection<IMetadataSource> sources)
            => _byPath[path] = Names(rules) ? true : sources.Count > 0 ? null : false;

        /// <summary>False only when no endpoint and no profile of this host marks an object <c>link-read</c>.</summary>
        /// <param name="served">The model the request ran on, null when unknown.</param>
        public bool MayHoldLinkObject(IDbModel? served)
            => served is null || HasLinkObject(served)
                || profiles.All.Any(profile => Names(profile.Metadata))
                || endpoints.Paths.Any(MayHoldLinkObject);

        private bool MayHoldLinkObject(string path)
        {
            if (_byPath.TryGetValue(path, out var declared) && declared is { } known)
                return known;
            return !endpoints.TryGetLoaded(path, out var inputs)
                || !inputs.TryGetValue("model", out var value) || value is not IDbModel model
                || HasLinkObject(model);
        }

        // A hidden link object counts: a profile may publish it.
        private static bool HasLinkObject(IDbModel model)
            => LinkRead.HasLinkObjects(model)
                || model.HiddenTables.Any(t => t.GetMetadataValue(MetadataKeys.Security.LinkRead) is not null);

        private static bool Names(IEnumerable<string>? rules)
            => rules?.Any(rule => rule.Contains(MetadataKeys.Security.LinkRead, StringComparison.OrdinalIgnoreCase)) == true;
    }
}
