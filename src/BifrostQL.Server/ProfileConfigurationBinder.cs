using BifrostQL.Core.Modules;
using Microsoft.Extensions.Configuration;

namespace BifrostQL.Server
{
    /// <summary>
    /// Reads named profiles from a configuration section such as <c>BifrostQL:Profiles</c>. The one
    /// reader behind <see cref="BifrostSetupOptions.BindProfiles"/> and
    /// <see cref="BifrostMultiDbOptions.BindProfiles"/>. Each child section is one profile:
    /// <c>modules</c> (string array), <c>requireRole</c>, <c>label</c>, <c>metadata</c> (rules in the
    /// <c>BifrostQL:Metadata</c> grammar, applied on top of the base rules for this profile's schema)
    /// and <c>allowWidening</c> (bool, default false: see <see cref="BifrostProfile.AllowWidening"/>).
    /// Any other key refuses startup: a misspelled <c>requireRole</c> would otherwise leave the profile
    /// open to every caller.
    /// </summary>
    internal static class ProfileConfigurationBinder
    {
        private static readonly string[] Keys = { "modules", "requireRole", "label", "metadata", "allowWidening" };

        public static IEnumerable<BifrostProfile> Read(IConfigurationSection? section)
        {
            if (section == null || !section.Exists())
                yield break;

            foreach (var child in section.GetChildren())
            {
                var unknown = child.GetChildren()
                    .Select(c => c.Key)
                    .Where(k => !Keys.Contains(k, StringComparer.OrdinalIgnoreCase))
                    .ToList();
                if (unknown.Count > 0)
                    throw new InvalidOperationException(
                        $"Profile '{child.Key}' in {section.Path} has unknown setting(s) {string.Join(", ", unknown.Select(k => $"'{k}'"))}; "
                        + $"a profile accepts only {string.Join(", ", Keys.Select(k => $"'{k}'"))}.");

                var metadata = child.GetSection("metadata").Get<string[]>();
                // "modules": [] binds to null (the JSON provider stores an empty array as a null
                // value), and a null Modules list turns every module on. A declared-but-empty list
                // means "no named modules", so keep it empty.
                var modulesDeclared = child.GetChildren()
                    .Any(c => string.Equals(c.Key, "modules", StringComparison.OrdinalIgnoreCase));
                var modules = child.GetSection("modules").Get<string[]>()
                    ?? (modulesDeclared ? Array.Empty<string>() : null);
                yield return new BifrostProfile
                {
                    Name = child.Key,
                    Modules = modules,
                    RequireRole = child.GetValue<string>("requireRole"),
                    Label = child.GetValue<string>("label"),
                    Metadata = metadata is { Length: > 0 } ? metadata : null,
                    AllowWidening = child.GetValue<bool>("allowWidening"),
                };
            }
        }
    }
}
