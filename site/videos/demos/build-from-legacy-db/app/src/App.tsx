import { InventoryScreen } from './InventoryScreen';

// Who the screen's requests run as: read from the same token getToken hands the
// host (main.tsx), so the chip names the caller the host sees. Display only;
// the host verifies the token.
function signedIn(): { name: string; roles: string[] } | null {
  const token = import.meta.env.VITE_HARTWELL_TOKEN as string | undefined;
  const part = token?.split('.')[1];
  if (!part) return null;
  try {
    const claims = JSON.parse(atob(part.replace(/-/g, '+').replace(/_/g, '/')));
    const roles = Array.isArray(claims.role) ? claims.role : claims.role ? [claims.role] : [];
    return { name: claims.name ?? claims.sub, roles };
  } catch {
    return null;
  }
}

export function App() {
  const who = signedIn();
  return (
    <div className="shell">
      <header className="bar">
        <span className="logo">Hartwell</span>
        <span className="crumb">Inventory</span>
        {who && (
          <span className="who" data-testid="signed-in">
            Signed in: <b>{who.name}</b> · {who.roles.join(', ') || 'no role'}
          </span>
        )}
      </header>
      <InventoryScreen />
    </div>
  );
}
