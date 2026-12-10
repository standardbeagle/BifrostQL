using Microsoft.Extensions.DependencyInjection;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.ComputedColumns;
using BifrostQL.Core.Modules.Validation;
using BifrostQL.Core.QueryModel;

namespace BifrostQL.Server
{
    public static partial class BifrostServiceCollectionExtensions
    {
        /// <summary>
        /// Registers each consumer module-API type into the static
        /// <see cref="ModuleApiRegistry"/> so all four registry paths honor it. Backs
        /// <see cref="BifrostSetupOptions.AddModuleApi{T}"/>. Module API surfaces are
        /// stateless argument declarers with a public parameterless constructor (the
        /// <c>new()</c> constraint on the option method), so each is activated directly;
        /// the registry de-duplicates by type, so a repeated container build is idempotent.
        /// </summary>
        internal static void RegisterModuleApis(IReadOnlyList<Type> moduleApiTypes)
        {
            foreach (var type in moduleApiTypes)
                ModuleApiRegistry.Register((IModuleApi)Activator.CreateInstance(type)!);
        }

        /// <summary>
        /// Appends instances of the supplied <paramref name="types"/>, resolved from
        /// <paramref name="sp"/>, to the caller-configured collection. Backs the generic
        /// <c>AddFilterTransformer&lt;T&gt;</c>/<c>AddMutationTransformer&lt;T&gt;</c>/<c>AddQueryObserver&lt;T&gt;</c>
        /// overloads, which are additive over the collection/factory overloads. Returns the
        /// original collection unchanged when no generic types were registered.
        /// </summary>
        internal static IReadOnlyCollection<T> ResolveTransformers<T>(
            IReadOnlyCollection<T> configured,
            IReadOnlyList<Type> types,
            IServiceProvider sp)
        {
            if (types.Count == 0)
                return configured;

            var combined = new List<T>(configured);
            foreach (var type in types)
                combined.Add((T)sp.GetRequiredService(type));
            return combined;
        }

        /// <summary>
        /// Prepends the built-in filter transformers to the caller-supplied set so
        /// that filtering metadata is enforced on the query path without explicit
        /// opt-in. <see cref="PolicyFilterTransformer"/>, <see cref="TenantFilterTransformer"/>,
        /// <see cref="SoftDeleteFilterTransformer"/>, and <see cref="AutoFilterTransformer"/>
        /// are each metadata-driven and a no-op for tables lacking their respective
        /// metadata key, so always registering them is safe. This closes a security
        /// footgun where <c>tenant-filter</c> metadata silently did nothing unless the
        /// host also registered the matching transformer by hand.
        ///
        /// A caller-supplied instance of the same type (e.g. a
        /// <see cref="PolicyFilterTransformer"/> configured with a non-default admin
        /// role) takes precedence and suppresses the built-in for that type. Per-profile
        /// opt-out is handled downstream by <see cref="BifrostProfileRegistry.FilterBy(IFilterTransformers, BifrostProfile)"/>
        /// since each built-in implements <see cref="IModuleNamed"/>.
        /// </summary>
        internal static IReadOnlyCollection<IFilterTransformer> WithBuiltInFilterTransformers(
            IReadOnlyCollection<IFilterTransformer> configured)
        {
            // Keep the reserved security band (priority 0-99) for the host's built-ins:
            // a consumer filter below the floor would run ahead of tenant/policy filtering.
            ModulePriorityFloorGuard.EnsureConsumerPrioritiesRespectSecurityFloor(
                configured, t => t.Priority, "filter");

            var combined = new List<IFilterTransformer>();

            if (!configured.Any(t => t is PolicyFilterTransformer))
                combined.Add(new PolicyFilterTransformer());

            if (!configured.Any(t => t is TenantFilterTransformer))
                combined.Add(new TenantFilterTransformer());

            if (!configured.Any(t => t is SoftDeleteFilterTransformer))
                combined.Add(new SoftDeleteFilterTransformer());

            if (!configured.Any(t => t is AutoFilterTransformer))
                combined.Add(new AutoFilterTransformer());

            // Field-level encryption read guard: rejects filter/sort/aggregate on an
            // encrypted column (no plaintext oracle). A no-op for tables without an
            // encrypted column, so always safe to auto-register.
            if (!configured.Any(t => t is BifrostQL.Core.Modules.Crypto.EncryptedColumnReadGuard))
                combined.Add(new BifrostQL.Core.Modules.Crypto.EncryptedColumnReadGuard());

            // Blind-index shadow columns are server-derived; direct reads/predicates
            // on them are rejected (the server's own equality rewrite is exempt via
            // ServerDerived filter nodes). No-op for tables without a blind index.
            if (!configured.Any(t => t is BifrostQL.Core.Modules.Crypto.BlindIndexColumnGuard))
                combined.Add(new BifrostQL.Core.Modules.Crypto.BlindIndexColumnGuard());

            combined.AddRange(configured);
            return combined;
        }

        /// <summary>
        /// Prepends the built-in security mutation transformers to the
        /// caller-supplied set. <see cref="PolicyMutationTransformer"/> is
        /// always active so authorization-policy metadata is enforced on the
        /// create/update/delete path without explicit opt-in; it is opt-in per
        /// table via the <c>policy-*</c> metadata keys and a no-op for tables
        /// without them. A caller-supplied <see cref="PolicyMutationTransformer"/>
        /// (e.g. one configured with a non-default admin role) takes precedence.
        /// </summary>
        internal static IReadOnlyCollection<IMutationTransformer> WithBuiltInMutationTransformers(
            IReadOnlyCollection<IMutationTransformer> configured,
            IServiceProvider? services = null)
        {
            // Keep the reserved security band (priority 0-99) for the host's built-ins:
            // a consumer mutation transformer below the floor would run ahead of the
            // tenant/policy/state-machine write guards.
            ModulePriorityFloorGuard.EnsureConsumerPrioritiesRespectSecurityFloor(
                configured, t => t.Priority, "mutation");

            var combined = new List<IMutationTransformer>();

            if (!configured.Any(t => t is PolicyMutationTransformer))
                combined.Add(new PolicyMutationTransformer());

            // A read-only caller (user context read_only: a read-only API token, or a row the
            // user-context-function marks) writes nothing, through any front door. A no-op for
            // every other caller, so always safe to auto-register.
            if (!configured.Any(t => t is BifrostQL.Core.Auth.ReadOnlyCallerMutationTransformer))
                combined.Add(new BifrostQL.Core.Auth.ReadOnlyCallerMutationTransformer());

            if (!configured.Any(t => t is StateMachineMutationTransformer))
                combined.Add(new StateMachineMutationTransformer());

            if (!configured.Any(t => t is EnumValueMutationTransformer))
                combined.Add(new EnumValueMutationTransformer());

            if (!configured.Any(t => t is ExtendedServerValidationTransformer))
                combined.Add(new ExtendedServerValidationTransformer(
                    services?.GetServices<IServerValidationProvider>() ?? Array.Empty<IServerValidationProvider>()));

            // Soft delete is one feature split across two transformers: the filter
            // hides soft-deleted rows, this mutation rewrites DELETE into an UPDATE of
            // the soft-delete column. Auto-registering only the filter (see
            // WithBuiltInFilterTransformers) would leave DELETEs hard — incoherent. A
            // no-op for tables without the soft-delete metadata key, so always safe.
            // Field-level encryption (priority 40): encrypts columns marked with the
            // `encrypt` metadata before SQL. A no-op for tables without an encrypted
            // column; for tables WITH one it fails closed unless an EnvelopeKeyManager is
            // configured, so it is always safe to auto-register.
            if (!configured.Any(t => t is BifrostQL.Core.Modules.Crypto.EncryptOnWriteMutationTransformer))
                combined.Add(new BifrostQL.Core.Modules.Crypto.EncryptOnWriteMutationTransformer());

            if (!configured.Any(t => t is SoftDeleteMutationTransformer))
                combined.Add(new SoftDeleteMutationTransformer());

            // Tenant isolation, like soft delete, is one feature split across a
            // read-side filter and a write-side mutation transformer. Auto-
            // registering only TenantFilterTransformer (see
            // WithBuiltInFilterTransformers) would guard reads while leaving
            // UPDATE/DELETE/INSERT able to cross tenant boundaries — a one-
            // directional guarantee is no guarantee. A no-op for tables without
            // the tenant-filter metadata key, so always safe to auto-register.
            if (!configured.Any(t => t is TenantMutationTransformer))
                combined.Add(new TenantMutationTransformer());

            // The referencing half of tenant isolation: a write may not point a foreign
            // key at another tenant's row. A no-op for tables with no FK to a
            // tenant-filtered parent, so always safe to auto-register.
            if (!configured.Any(t => t is TenantForeignKeyMutationTransformer))
                combined.Add(new TenantForeignKeyMutationTransformer());

            // The write half of auto-filter: an UPDATE/DELETE reaches only rows the caller
            // can read, and an INSERT or SET cannot place a row outside the caller's claims.
            // A no-op for tables without the auto-filter metadata key.
            if (!configured.Any(t => t is AutoFilterMutationTransformer))
                combined.Add(new AutoFilterMutationTransformer());

            // Audit-column population (created/updated/deleted on/by). Keys off
            // per-column "populate" metadata plus the model-level user-audit-key, so
            // it is a no-op for tables without audit columns and always safe to
            // auto-register. A caller-supplied instance takes precedence.
            if (!configured.Any(t => t is AuditMutationTransformer))
                combined.Add(new AuditMutationTransformer());

            // Optimistic concurrency: rejects a stale UPDATE whose version token no
            // longer matches. Keys off the concurrency-token metadata, so it is a
            // no-op for tables without it and always safe to auto-register.
            if (!configured.Any(t => t is ConcurrencyMutationTransformer))
                combined.Add(new ConcurrencyMutationTransformer());

            combined.AddRange(configured);
            return combined;
        }
    }
}
