import { useEffect, useState } from 'react';
import type { ReactNode } from 'react';
import { PathProvider } from '@standardbeagle/virtual-router';

function hashPath(): string {
  return window.location.hash.replace(/^#/, '') || '/';
}

function writeHashPath(path: string): void {
  window.location.hash = path;
}

/**
 * Keep the router's path in the URL hash. `PathProvider` on its own holds the
 * path in memory only, so a `#/members` link or a reload would not move it.
 */
export function HashPathProvider({ children }: { children: ReactNode }) {
  const [initialPath] = useState(hashPath);
  const [path, setPath] = useState(initialPath);

  useEffect(() => {
    const onHashChange = () => {
      // A table keeps its sort, page and filter in the query, and reads it when
      // it mounts: the next screen's table must not take this one's filter.
      window.history.replaceState(
        window.history.state,
        '',
        `${window.location.pathname}${window.location.hash}`,
      );
      setPath(hashPath());
    };
    window.addEventListener('hashchange', onHashChange);
    return () => window.removeEventListener('hashchange', onHashChange);
  }, []);

  return (
    <PathProvider
      path={initialPath}
      externalPath={path}
      onChange={writeHashPath}
    >
      {children}
    </PathProvider>
  );
}
