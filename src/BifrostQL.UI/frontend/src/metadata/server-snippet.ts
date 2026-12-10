import type { ProfileDefinition } from './metadata-bridge';

/**
 * "Copy for server": the profile as a `BifrostQL` appsettings section for `BifrostQL.Host`, in the
 * shape `ProfileConfigurationBinder` reads (`BifrostQL:Profiles:<name>` with `label`, `metadata`,
 * `modules`, `requireRole`, `allowWidening`), plus `BifrostQL:Chat:Profile` naming it, so the
 * server's `/_chat` runs under the rules the desktop previewed. Only the keys the profile sets are
 * written: the binder refuses any other key, and an absent `modules` keeps every module on.
 */
export function serverSnippet(profile: ProfileDefinition): string {
  const entry: Record<string, unknown> = {};
  if (profile.label) entry.label = profile.label;
  if (profile.modules) entry.modules = profile.modules;
  if (profile.requireRole) entry.requireRole = profile.requireRole;
  if (profile.allowWidening) entry.allowWidening = true;
  entry.metadata = profile.metadata ?? [];
  return JSON.stringify({ BifrostQL: { Profiles: { [profile.name]: entry }, Chat: { Profile: profile.name } } }, null, 2);
}
