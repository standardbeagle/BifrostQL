using System.Collections.Concurrent;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Chat;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Server;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.UI.Web
{
    /// <summary>
    /// The chat assistant (<c>/_chat</c>) inside the desktop app. It is served when
    /// <c>ANTHROPIC_API_KEY</c> is set in the environment (and nowhere else: not configuration, not
    /// the SPA) and the model the request runs under has a chat table pair
    /// (<c>chat-conversations</c> + <c>chat-messages</c>). Every chat request runs as
    /// <see cref="DesktopPrincipal"/>, loopback only. With <c>--expose</c> the chat is never mounted;
    /// <c>Program</c> refuses that combination before the host is built.
    /// <para>Profile: the desktop's active profile is the one the SPA selected, sent as
    /// <c>?profile=</c> (or <c>X-BifrostQL-Profile</c>) exactly as it selects the GraphQL schema.
    /// The desktop resolves it here and runs the request on a chat mount pinned to that profile
    /// (<see cref="BifrostChatOptions.Profile"/>); the pinned mount itself ignores the client's
    /// selection. One pinned mount is built per registered profile instance, so a connection change
    /// that rebinds the profile set builds fresh mounts on first use.</para>
    /// </summary>
    public sealed class DesktopChat
    {
        /// <summary>The path the chat endpoints are served under.</summary>
        public const string Path = "/_chat";

        /// <summary><c>/api/health</c> <c>chat</c>: the chat is served for this connection and profile.</summary>
        public const string StatusReady = "ready";

        /// <summary><c>/api/health</c> <c>chat</c>: no <c>ANTHROPIC_API_KEY</c>, so <c>/_chat</c> is not mounted.</summary>
        public const string StatusNoKey = "no-key";

        /// <summary><c>/api/health</c> <c>chat</c>: no connection, or its model has no chat table pair.</summary>
        public const string StatusNoTables = "no-tables";

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private readonly ConnectionState _state;
        private readonly ConcurrentDictionary<string, (BifrostProfile Profile, RequestDelegate Branch)> _pinned =
            new(StringComparer.OrdinalIgnoreCase);
        private IApplicationBuilder? _app;
        private RequestDelegate? _unpinned;
        private ILogger? _logger;

        private DesktopChat(ConnectionState state, bool enabled)
        {
            _state = state;
            Enabled = enabled;
        }

        /// <summary>Whether <c>/_chat</c> is mounted: an api key was supplied and the host is loopback-only.</summary>
        public bool Enabled { get; }

        /// <summary>
        /// <c>ANTHROPIC_API_KEY</c> from the process environment, or null when unset or blank. The
        /// only source of the desktop's key (D13).
        /// </summary>
        public static string? ApiKeyFromEnvironment()
        {
            var key = Environment.GetEnvironmentVariable(ChatCompletionOptions.ApiKeyEnvironmentVariable);
            return string.IsNullOrWhiteSpace(key) ? null : key.Trim();
        }

        /// <summary>
        /// Registers the completion service with <paramref name="apiKey"/> (before <c>AddBifrostQL</c>,
        /// whose own registration is a TryAdd and would otherwise read the key from configuration).
        /// No key, or an <paramref name="expose"/>d host, leaves the chat disabled and registers nothing.
        /// An embedding host that registered its own <see cref="IChatCompletionService"/> first (the
        /// desktop E2E suite's scripted model, <c>BifrostUiApp.RunAsync</c>'s internal seam) enables the
        /// chat on that service with no key; an exposed host still never serves it.
        /// </summary>
        internal static DesktopChat Configure(
            IServiceCollection services, IConfiguration configuration, ConnectionState state, string? apiKey, bool expose)
        {
            if (expose)
                return new DesktopChat(state, enabled: false);
            if (services.Any(d => d.ServiceType == typeof(IChatCompletionService)))
                return new DesktopChat(state, enabled: true);
            if (string.IsNullOrWhiteSpace(apiKey))
                return new DesktopChat(state, enabled: false);

            services.AddSingleton<IChatCompletionService>(sp =>
            {
                // Model, MaxTokens and BaseUrl still come from BifrostQL:Chat; the key never does.
                var configured = ChatCompletionOptions.FromConfiguration(configuration);
                return new AnthropicChatCompletionService(
                    new ChatCompletionOptions
                    {
                        ApiKey = apiKey,
                        Model = configured.Model,
                        MaxTokens = configured.MaxTokens,
                        BaseUrl = configured.BaseUrl,
                    },
                    sp.GetService<ILogger<AnthropicChatCompletionService>>());
            });
            return new DesktopChat(state, enabled: true);
        }

        /// <summary>
        /// Mounts the <c>/_chat</c> gate. Call after <c>UseBifrostQL</c> (the HTTP-mount order rule).
        /// The gate is mounted even when the chat is disabled, so a chat path answers 404 JSON
        /// instead of falling through to the SPA's index.html. When enabled, the unpinned chat
        /// mount is built here, so <c>UseBifrostChat</c>'s startup checks run at startup.
        /// </summary>
        internal void Mount(WebApplication app)
        {
            _logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger<DesktopChat>();
            if (Enabled)
            {
                _app = app;
                _unpinned = BuildBranch(profileName: null);
            }
            app.Use(InvokeAsync);
        }

        private async Task InvokeAsync(HttpContext context, RequestDelegate next)
        {
            if (!context.Request.Path.StartsWithSegments(Path, StringComparison.OrdinalIgnoreCase))
            {
                await next(context);
                return;
            }

            if (!Enabled)
            {
                await WriteErrorAsync(context, StatusCodes.Status404NotFound, "not-found", "Chat is not available.");
                return;
            }

            // Identity first, before any model load or body read: loopback only.
            if (!DesktopPrincipal.TryStamp(context))
            {
                await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "forbidden", "Chat is served to this computer only.");
                return;
            }

            var services = context.RequestServices;
            var profileName = SelectedProfileName(context);
            BifrostProfile? profile = null;
            if (profileName is not null)
            {
                profile = services.GetService<BifrostProfileRegistry>()?.Get(profileName);
                if (profile is null)
                {
                    await WriteErrorAsync(context, StatusCodes.Status404NotFound, "not-found", "Chat is not available for this profile.");
                    return;
                }
            }

            if (!await HasChatTablesAsync(services, profile))
            {
                await WriteErrorAsync(context, StatusCodes.Status404NotFound, "not-found", "Chat is not available for this database.");
                return;
            }

            var branch = profile is null ? _unpinned! : BranchFor(profile);
            if (branch is null)
            {
                await WriteErrorAsync(context, StatusCodes.Status404NotFound, "not-found", "Chat is not available for this profile.");
                return;
            }
            await branch(context);
        }

        /// <summary>
        /// The profile the SPA selected: the <c>X-BifrostQL-Profile</c> header, else the
        /// <c>?profile=</c> query parameter, trimmed; null when neither names one. The same channels
        /// and priority as the GraphQL mount's selector (<c>BifrostProfileResolver</c>, internal to
        /// BifrostQL.Server), so the pane selects the chat's profile the way it selects the schema.
        /// </summary>
        public static string? SelectedProfileName(HttpContext context)
        {
            if (context.Request.Headers.TryGetValue("X-BifrostQL-Profile", out var header)
                && !string.IsNullOrWhiteSpace(header))
                return header.ToString().Trim();
            if (context.Request.Query.TryGetValue("profile", out var query)
                && !string.IsNullOrWhiteSpace(query))
                return query.ToString().Trim();
            return null;
        }

        /// <summary>
        /// The <c>chat</c> field of <c>/api/health</c>: <see cref="StatusNoKey"/>,
        /// <see cref="StatusNoTables"/> or <see cref="StatusReady"/>, for the model a chat request
        /// selecting <paramref name="profileName"/> would run under (null = the raw database).
        /// Never names the key.
        /// </summary>
        public async Task<string> StatusAsync(IServiceProvider services, string? profileName)
            => (await ReadinessAsync(services, profileName)).Status;

        /// <summary>
        /// The chat's status for <paramref name="profileName"/> (as <see cref="StatusAsync"/>) and,
        /// when it is <see cref="StatusNoTables"/>, each prerequisite that is still unresolved, in
        /// words the author can act on: no connection, a profile that is not applied, a profile
        /// schema that does not build (the model validator's own message, as the Metadata pane's
        /// Validate shows it), a half-configured chat pair, or no table marked as either half.
        /// <para>The <c>/_chat</c> gate asks the same question (<see cref="HasChatTablesAsync"/>),
        /// so the problems listed are exactly why the chat is refused. The messages quote the
        /// author's own rules and table names back to the author's own loopback window; a fault
        /// that is not a configuration refusal (the database unreachable) stays generic and goes to
        /// the log. Never names the key.</para>
        /// </summary>
        public async Task<ChatReadiness> ReadinessAsync(IServiceProvider services, string? profileName)
        {
            if (!Enabled)
                return new ChatReadiness(StatusNoKey, Array.Empty<string>());
            BifrostProfile? profile = null;
            if (profileName is not null)
            {
                profile = services.GetService<BifrostProfileRegistry>()?.Get(profileName);
                if (profile is null)
                    return new ChatReadiness(StatusNoTables, new[]
                    {
                        $"The profile '{profileName}' is not applied on the server. Save it and press Apply in the Metadata pane, or choose another profile.",
                    });
            }
            var problems = await ChatProblemsAsync(services, profile);
            return new ChatReadiness(problems.Count == 0 ? StatusReady : StatusNoTables, problems);
        }

        /// <summary>
        /// Whether the model a request stamped with <paramref name="profile"/> runs under has a valid
        /// chat table pair: <see cref="ChatProblemsAsync"/> finds nothing unresolved.
        /// </summary>
        private async Task<bool> HasChatTablesAsync(IServiceProvider services, BifrostProfile? profile)
            => (await ChatProblemsAsync(services, profile)).Count == 0;

        /// <summary>
        /// What stands between <paramref name="profile"/>'s model and a chat table pair; empty when
        /// the pair resolves. The model is the one a chat request runs under
        /// (<see cref="IQueryIntentExecutor.GetModelAsync(string?, IDictionary{string, object?})"/>).
        /// </summary>
        private async Task<IReadOnlyList<string>> ChatProblemsAsync(IServiceProvider services, BifrostProfile? profile)
        {
            if (_state.Active is null)
                return new[] { "No database is connected." };
            var reads = services.GetService<IQueryIntentExecutor>();
            if (reads is null)
                return new[] { "The database schema is not loaded yet." };
            var whose = profile is null ? "The raw database" : $"The profile '{profile.Name}'";
            var userContext = new Dictionary<string, object?>();
            if (profile is not null)
                userContext[BifrostProfile.UserContextKey] = profile;
            IDbModel model;
            try
            {
                model = await reads.GetModelAsync(null, userContext);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning(ex, "The chat assistant is unavailable: the model could not be loaded.");
                return new[] { await BuildFailureAsync(services, profile, whose) };
            }

            ChatModelConfig? pair;
            try
            {
                pair = ChatConfig.FromModel(model);
            }
            catch (InvalidOperationException ex)
            {
                // A half-configured pair, or two of one half: the message names the tables and keys.
                _logger?.LogWarning(ex, "The chat assistant is unavailable: its chat tables are misconfigured.");
                return new[] { $"{whose} has a chat table problem: {ex.Message}" };
            }
            if (pair is not null)
                return Array.Empty<string>();

            var problems = new List<string>
            {
                $"{whose} has no conversations table: no table is marked '{MetadataKeys.Chat.Conversations}: {MetadataKeys.Chat.Enabled}'.",
                $"{whose} has no messages table: no table is marked '{MetadataKeys.Chat.Messages}: {MetadataKeys.Chat.Enabled}' with its " +
                    $"{MetadataKeys.Chat.Role}, {MetadataKeys.Chat.Content}, {MetadataKeys.Chat.ConversationFk} and {MetadataKeys.Chat.CreatedAt} columns.",
            };
            // Rules that mark the pair, but a model without it: a rule whose selector names no table
            // of this database (a profile file edited by hand, or a table dropped since the apply).
            // The model is always built from the applied rules (ProfileModelCache never serves a
            // replaced profile's model), so the selector is the cause to name.
            var chatRules = (profile?.Metadata ?? Array.Empty<string>())
                .Where(rule => rule.Contains(MetadataKeys.Chat.Conversations, StringComparison.OrdinalIgnoreCase)
                               || rule.Contains(MetadataKeys.Chat.Messages, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (chatRules.Count > 0)
                problems.AddRange(await UnmatchedChatRulesAsync(services, chatRules, whose));
            return problems;
        }

        /// <summary>
        /// For rules that mark a chat table yet left the model without one: each selector that matches
        /// nothing in this database, by the runtime's own matching (as the Metadata pane's Validate
        /// reports it), or one line saying the rules match tables the schema read does not show.
        /// </summary>
        private static async Task<IReadOnlyList<string>> UnmatchedChatRulesAsync(
            IServiceProvider services, IReadOnlyList<string> chatRules, string whose)
        {
            var cache = await ProfileActivation.ProfileModelsAsync(services);
            IReadOnlyList<string> unmatched;
            try
            {
                unmatched = cache?.UnmatchedSelectors(chatRules) ?? Array.Empty<string>();
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
            {
                return new[] { $"{whose} has a chat rule the metadata loader cannot read: {ex.Message}" };
            }
            if (unmatched.Count > 0)
                return unmatched
                    .Select(selector => $"{whose} marks a chat table with a rule that matches nothing: {MetadataLoader.UnmatchedSelectorMessage(selector)}")
                    .ToList();
            return new[]
            {
                $"{whose} has rules that mark chat tables, but the schema the assistant reads has no such tables. " +
                "Reload the schema, then check again.",
            };
        }

        /// <summary>
        /// Why <paramref name="profile"/>'s model did not load, for the author: the model validator's
        /// or the overlay guard's refusal, read again from the endpoint's per-profile cache (the
        /// intent seam sanitizes it away), or a generic line when the cause is not configuration.
        /// </summary>
        private static async Task<string> BuildFailureAsync(IServiceProvider services, BifrostProfile? profile, string whose)
        {
            if (profile is not null)
            {
                var cache = await ProfileActivation.ProfileModelsAsync(services);
                if (cache is not null && cache.IsRegistered(profile.Name))
                {
                    try
                    {
                        cache.GetFor(profile.Name);
                    }
                    catch (Exception ex) when (ex is ModelConfigValidationException or ProfileOverlayWideningException or ArgumentException)
                    {
                        return $"{whose} does not build: {ex.Message}";
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Not a configuration refusal: the log has it.
                    }
                }
            }
            return $"{whose}'s schema could not be loaded. The bifrostui log says why.";
        }

        private RequestDelegate? BranchFor(BifrostProfile profile)
        {
            if (_pinned.TryGetValue(profile.Name, out var entry) && ReferenceEquals(entry.Profile, profile))
                return entry.Branch;
            RequestDelegate branch;
            try
            {
                branch = BuildBranch(profile.Name);
            }
            catch (InvalidOperationException ex)
            {
                // The profile set was rebound between the lookup and the build.
                _logger?.LogWarning(ex, "The chat mount for a profile could not be built.");
                return null;
            }
            _pinned[profile.Name] = (profile, branch);
            return branch;
        }

        private RequestDelegate BuildBranch(string? profileName)
        {
            var branch = _app!.New();
            branch.UseBifrostChat(options => options.Profile = profileName);
            branch.Run(context => WriteErrorAsync(context, StatusCodes.Status404NotFound, "not-found", "Not found."));
            return branch.Build();
        }

        private static async Task WriteErrorAsync(HttpContext context, int statusCode, string code, string message)
        {
            context.Response.StatusCode = statusCode;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new { code, message }, Json), context.RequestAborted);
        }
    }

    /// <summary>
    /// The chat's readiness for one profile: <see cref="Status"/> is <c>/api/health</c>'s
    /// <c>chat</c>, and <see cref="Problems"/> names each unresolved prerequisite (empty when ready
    /// or when there is no key).
    /// </summary>
    public sealed record ChatReadiness(string Status, IReadOnlyList<string> Problems);
}
