using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Utils;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Chat;
using BifrostQL.Core.Schema;
using BifrostQL.UI.Web;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.UI.NativeBridge
{
    /// <summary>
    /// The Metadata pane's bridge kinds: read, validate, save and apply the user's profiles for the
    /// connected database, and preview the chat tools a profile gives the assistant. Registered on
    /// BOTH the Photino bridge and the HTTP test mirror (no window, no secret).
    ///
    /// <para>Validation is the runtime's own: each rule through <see cref="MetadataLoader"/>, then the
    /// profile's model through <see cref="ProfileModelCache.BuildModelFor"/> (the overlay guard and the
    /// model validator) over the endpoint's cached database read. A model refusal is traced to the
    /// rule that causes it by building each rule on its own. Messages are the loader's and the
    /// validator's; they quote the author's own rule text back to the author's own window.</para>
    /// </summary>
    public sealed class MetadataBridgeHandlers
    {
        /// <summary>More rules than any hand-written profile needs; refused rather than built.</summary>
        internal const int MaxRules = 2000;

        private readonly ConnectionState _state;
        private readonly IServiceProvider _services;

        public MetadataBridgeHandlers(ConnectionState state, IServiceProvider services)
        {
            _state = state;
            _services = services;
        }

        public void Register(IBridgeRegistry bridge)
        {
            bridge.Register("metadata-profile-get", GetAsync);
            bridge.Register("metadata-validate", ValidateAsync);
            bridge.Register("metadata-profile-save", SaveAsync);
            bridge.Register("metadata-apply", ApplyAsync);
            bridge.Register("assistant-tools-preview", ToolsPreviewAsync);
            bridge.Register("schema-reload", ReloadSchemaAsync);
        }

        /// <summary>
        /// Reads the connected database's schema again (<see cref="ConnectionState.ReloadSchemaAsync"/>)
        /// and loads it before answering, so the answer is the new model's table count, and a schema
        /// that no longer builds fails here, in the pane that asked, rather than on the next query.
        /// </summary>
        private async Task<object?> ReloadSchemaAsync(JsonElement payload, CancellationToken ct)
        {
            _state.RequireActive();
            await _state.ReloadSchemaAsync(_services, ct);
            var model = await BridgeModel.ResolveAsync(_services);
            return new { tables = model.Tables.Count() };
        }

        /// <summary>One problem: the 0-based rule it belongs to (null for the profile as a whole) and the runtime's message.</summary>
        public sealed record Problem(int? RuleIndex, string Message);

        private async Task<object?> GetAsync(JsonElement payload, CancellationToken ct)
        {
            var active = _state.RequireActive();
            var bundled = await ProfileActivation.LoadBundledAsync(active.ProfileSchema);
            var user = await ProfileActivation.LoadUserAsync(_state, active, ct);
            var registry = _services.GetService<BifrostProfileRegistry>();
            var model = await BridgeModel.ResolveAsync(_services);
            return new
            {
                profiles = user,
                bundled,
                source = user.Count > 0 ? "user" : bundled.Count > 0 ? "bundled" : "none",
                applied = registry?.All.Select(p => p.Name).ToArray() ?? Array.Empty<string>(),
                tables = model.Tables
                    .OrderBy(t => t.TableSchema, StringComparer.Ordinal)
                    .ThenBy(t => t.DbName, StringComparer.Ordinal)
                    .Select(t => new
                    {
                        schema = t.TableSchema,
                        name = t.DbName,
                        graphQlName = t.GraphQlName,
                        columns = t.Columns.Select(c => new
                        {
                            name = c.ColumnName,
                            graphQlName = c.GraphQlName,
                            dataType = c.DataType,
                            isKey = c.IsPrimaryKey,
                        }),
                    }),
            };
        }

        private async Task<object?> ValidateAsync(JsonElement payload, CancellationToken ct)
        {
            var active = _state.RequireActive();
            var profile = ReadProfile(payload);
            var problems = await ValidateAsync(active, profile);
            return new { ok = problems.Count == 0, problems };
        }

        private async Task<object?> SaveAsync(JsonElement payload, CancellationToken ct)
        {
            var profile = ReadProfile(payload);
            DateTimeOffset savedAt = default;
            await _state.RunExclusiveAsync(async active =>
            {
                var problems = await ValidateAsync(active, profile);
                if (problems.Count > 0)
                    throw new ArgumentException(
                        $"The profile was not saved: {problems.Count} problem(s). Validate lists them; the first: {problems[0].Message}");
                savedAt = await ProfileActivation.SaveUserProfileAsync(_state, active, profile, ct);
            }, ct);
            return new { savedAt };
        }

        private async Task<object?> ApplyAsync(JsonElement payload, CancellationToken ct)
        {
            var active = _state.RequireActive();
            var name = ReadName(payload);
            var saved = (await ProfileActivation.LoadUserAsync(_state, active, ct))
                .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException("No saved profile has that name. Save the profile before applying it.");
            // A file edited since it was saved is checked again: an apply never binds a profile the
            // runtime would refuse on its first request.
            var problems = await ValidateAsync(active, saved);
            if (problems.Count > 0)
                throw new ArgumentException($"The profile was not applied: {problems[0].Message}");
            await ProfileActivation.ApplyAsync(_services, _state, ct);
            return new { ok = true };
        }

        private async Task<object?> ToolsPreviewAsync(JsonElement payload, CancellationToken ct)
        {
            _state.RequireActive();
            var cache = await ProfileModelsAsync();
            IDbModel model;
            if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("profile", out _))
            {
                var draft = ReadProfile(payload);
                try
                {
                    model = cache.BuildModelFor(draft.ToProfile());
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                {
                    throw new ArgumentException($"The profile does not build, so it has no tools yet: {ex.Message}");
                }
            }
            else
            {
                var name = ReadName(payload);
                // GetFor answers an unknown name with the raw default; a preview must not pass
                // that off as the named profile's tools.
                if (!cache.IsRegistered(name))
                    throw new ArgumentException("No applied profile has that name.");
                model = cache.GetFor(name).Model;
            }
            var registry = _services.GetService<ChatConnectorRegistry>();
            IReadOnlyList<ChatToolDefinition> definitions = registry is null ? Array.Empty<ChatToolDefinition>() : registry.BuildToolSet(model).Definitions;
            return new
            {
                tools = definitions.Select(d => new
                {
                    name = d.Name,
                    description = d.Description,
                    inputSchema = ParseSchema(d.InputSchemaJson),
                }),
            };
        }

        private static JsonElement ParseSchema(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }

        private async Task<IReadOnlyList<Problem>> ValidateAsync(ActiveConnection active, ProfileDef profile)
        {
            var bundled = await ProfileActivation.LoadBundledAsync(active.ProfileSchema);
            var nameProblem = ProfileActivation.NameProblem(profile.Name, bundled.Select(b => b.Name));
            if (nameProblem != null)
                return new[] { new Problem(null, nameProblem) };
            var user = await ProfileActivation.LoadUserAsync(_state, active);
            var labelProblem = ProfileActivation.LabelProblem(profile, bundled.Concat(user));
            if (labelProblem != null)
                return new[] { new Problem(null, labelProblem) };
            return Validate(await ProfileModelsAsync(), profile);
        }

        /// <summary>
        /// The runtime's verdict on <paramref name="profile"/>'s rules: every rule that
        /// <see cref="MetadataLoader"/> cannot parse or whose selector matches no table or column
        /// (<see cref="ProfileModelCache.UnmatchedSelectors"/>), else every rule whose model
        /// <paramref name="cache"/> refuses. A refusal no single rule causes (two rules that conflict)
        /// is reported for the profile as a whole.
        /// </summary>
        internal static IReadOnlyList<Problem> Validate(ProfileModelCache cache, ProfileDef profile)
        {
            var rules = profile.Metadata ?? Array.Empty<string>();
            if (rules.Length > MaxRules)
                return new[] { new Problem(null, $"A profile holds at most {MaxRules} rules.") };

            var problems = new List<Problem>();
            for (var i = 0; i < rules.Length; i++)
            {
                if (rules[i] is null)
                {
                    problems.Add(new Problem(i, "A rule cannot be empty."));
                    continue;
                }
                IReadOnlyList<string> unmatched;
                try
                {
                    unmatched = cache.UnmatchedSelectors(new[] { rules[i] });
                }
                catch (ArgumentException ex)
                {
                    problems.Add(new Problem(i, ex.Message));
                    continue;
                }
                // A rule that selects nothing is dropped by the runtime without a word, so a
                // misspelled table in a tenant or soft-delete rule would leave its rows unscoped.
                foreach (var selector in unmatched)
                    problems.Add(new Problem(i, MetadataLoader.UnmatchedSelectorMessage(selector)));
            }
            if (problems.Count > 0)
                return problems;

            var whole = BuildProblem(cache, profile);
            if (whole is null)
                return problems;
            for (var i = 0; i < rules.Length; i++)
            {
                var alone = BuildProblem(cache, profile with { Metadata = new[] { rules[i] } });
                if (alone != null)
                    problems.Add(new Problem(i, alone));
            }
            if (problems.Count == 0)
                problems.Add(new Problem(null, whole));
            return problems;
        }

        private static string? BuildProblem(ProfileModelCache cache, ProfileDef profile)
        {
            try
            {
                cache.BuildModelFor(profile.ToProfile());
                return null;
            }
            // ModelConfigValidationException and ProfileOverlayWideningException are both
            // InvalidOperationExceptions; a key that names a missing column (a soft-delete or
            // tenant column) throws ArgumentException. A selector that names a missing table or
            // column does not throw here at all: the runtime skips it, so Validate checks it first.
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                return ex.Message;
            }
        }

        private async Task<ProfileModelCache> ProfileModelsAsync()
            => await ProfileActivation.ProfileModelsAsync(_services)
               ?? throw new InvalidOperationException("Database schema is not loaded yet.");

        private static readonly JsonSerializerOptions ProfileJson = new() { PropertyNameCaseInsensitive = true };

        private static ProfileDef ReadProfile(JsonElement payload)
        {
            if (payload.ValueKind != JsonValueKind.Object
                || !payload.TryGetProperty("profile", out var element)
                || element.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("The request needs a 'profile' object.");
            ProfileDef profile;
            try
            {
                profile = element.Deserialize<ProfileDef>(ProfileJson)
                    ?? throw new ArgumentException("The request needs a 'profile' object.");
            }
            catch (JsonException ex)
            {
                throw BifrostErrorSink.Sanitized(JsonShapeRefusal.Describe(element, typeof(ProfileDef), path: "profile"),
                    ex.Message, $"{nameof(MetadataBridgeHandlers)}.{nameof(ReadProfile)}");
            }
            return profile with { Name = profile.Name?.Trim() ?? "" };
        }

        private static string ReadName(JsonElement payload)
        {
            if (payload.ValueKind != JsonValueKind.Object
                || !payload.TryGetProperty("profileName", out var element)
                || element.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(element.GetString()))
                throw new ArgumentException("The request needs a 'profileName' string.");
            return element.GetString()!.Trim();
        }
    }
}
