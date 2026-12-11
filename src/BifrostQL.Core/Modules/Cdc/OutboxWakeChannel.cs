using System;
using BifrostQL.Core.Model;
using BifrostQL.Core.Schema;

namespace BifrostQL.Core.Modules.Cdc
{
    /// <summary>
    /// The one parser of <c>:root { outbox-wake-channel: name }</c>: the notification channel
    /// that wakes the <see cref="OutboxDispatcher"/> when an outbox row commits. Same rules as
    /// <see cref="SchemaReloadChannel"/> (a lowercase plain identifier, a database with
    /// notification channels).
    /// </summary>
    public static class OutboxWakeChannel
    {
        /// <summary>The channel <paramref name="model"/> declares, or null when the key is absent.</summary>
        public static string? FromModel(IDbModel model)
        {
            ArgumentNullException.ThrowIfNull(model);
            return SchemaReloadChannel.ParseChannel(
                model.GetMetadataValue(MetadataKeys.Cdc.OutboxWakeChannel), model.Dialect,
                MetadataKeys.Cdc.OutboxWakeChannel, "bifrost_outbox");
        }
    }
}
