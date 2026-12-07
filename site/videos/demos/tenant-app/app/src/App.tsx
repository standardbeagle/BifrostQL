import { JobsScreen } from './JobsScreen';

// Who the screen's requests run as, read from the token the provider sends
// (main.tsx). Display only: the host verifies the token, and the tenant the
// rows are scoped to comes from the host, not from this chip.
function signedIn(token: string | null): { name: string; company: string; tenant: string } | null {
  const part = token?.split('.')[1];
  if (!part) return null;
  try {
    const claims = JSON.parse(atob(part.replace(/-/g, '+').replace(/_/g, '/')));
    return { name: claims.name ?? claims.sub, company: claims.company ?? '', tenant: String(claims.tenant ?? '') };
  } catch {
    return null;
  }
}

export function App({ token }: { token: string | null }) {
  const who = signedIn(token);
  return (
    <div className="shell" data-tenant={who?.tenant}>
      <header className="bar">
        <span className="logo">Fieldstone</span>
        {who && (
          <span className="who" data-testid="signed-in" data-tenant={who.tenant}>
            <b>{who.name}</b> · {who.company}
          </span>
        )}
      </header>
      <JobsScreen />
    </div>
  );
}
