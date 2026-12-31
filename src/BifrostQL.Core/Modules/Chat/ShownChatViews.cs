using System.Collections.Generic;

namespace BifrostQL.Core.Modules.Chat
{
    /// <summary>
    /// The view ids the view tools handed out, each with the conversation it was shown in, so
    /// <c>pin_to_dashboard</c> proposes only a view its own conversation has. In-process, like
    /// <see cref="ChatPlanConfirmationRegistry"/>: a view shown before a restart, or by another
    /// node, is unknown here and has to be shown again. The oldest ids are forgotten past
    /// <see cref="Capacity"/>, which bounds the memory a host spends on them.
    /// </summary>
    internal sealed class ShownChatViews
    {
        internal const int Capacity = 10_000;

        private readonly object _gate = new();
        private readonly Dictionary<string, Conversation> _conversations = new();
        private readonly Queue<string> _oldestFirst = new();

        /// <summary>
        /// A conversation of one endpoint. A transport that binds no conversation
        /// (<see cref="ChatPlanConfirmationRegistry.ConversationContextKey"/>) has a null key.
        /// </summary>
        internal readonly record struct Conversation(string? Endpoint, string? Key)
        {
            internal static Conversation Of(string? endpoint, IDictionary<string, object?> authContext) =>
                new(endpoint, authContext.TryGetValue(ChatPlanConfirmationRegistry.ConversationContextKey, out var key)
                    ? key as string
                    : null);
        }

        internal void Add(string viewId, Conversation conversation)
        {
            lock (_gate)
            {
                _conversations[viewId] = conversation;
                _oldestFirst.Enqueue(viewId);
                if (_oldestFirst.Count > Capacity)
                    _conversations.Remove(_oldestFirst.Dequeue());
            }
        }

        internal bool Contains(string viewId, Conversation conversation)
        {
            lock (_gate)
                return _conversations.TryGetValue(viewId, out var shownIn) && shownIn == conversation;
        }
    }
}
