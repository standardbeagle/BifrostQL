import { useCallback, useEffect, useRef, useState } from 'react';
import {
  ConnectionInfo,
  ConnectionState,
  Provider,
  QuickStartSchema,
  DataSize,
  saveRecentConnections,
  loadRecentConnections,
  MAX_RECENT_CONNECTIONS,
  fetchVaultServers,
  connectVaultServer,
  testSqliteFile,
  connectSqliteFile,
  sqliteTargetOf,
  quickStartLabel,
  type ConnectionRequest,
} from '../connection';
import type { TestConnectionResult, VaultServer } from '../connection/types';
import { saveSession } from '../connection/session';
import { parseAdoConnectionString } from '../connection/sanitize-connection';
import {
  requestCredential,
  saveVaultEntry,
  CredentialCancelledError,
  type BridgeConnectionInfo,
} from '../lib/credential-prompt';
import { toUserFacingError } from '../lib/user-error';
import { parseQuickStartStream } from '../lib/quickstart-stream';
import { fetchHealth } from '../lib/health';

// API endpoints
const API_QUICKSTART = '/api/database/create-quickstart';

function requestToBridgeInfo(request: ConnectionRequest): BridgeConnectionInfo {
  return {
    vaultName: request.name,
    provider: request.provider,
    host: request.host,
    port: request.port,
    database: request.database,
    username: request.username,
    ssl: request.ssl,
    trustServerCertificate: request.trustServerCertificate,
    ssh: request.ssh?.enabled ? {
      host: request.ssh.sshHost,
      port: request.ssh.sshPort,
      username: request.ssh.sshUsername,
      identityFile: request.ssh.identityFile || undefined,
    } : undefined,
    tags: request.tags,
  };
}

export interface UseConnectionFlowsParams {
  /** Session restored from sessionStorage on mount (null when starting fresh). */
  restored: ConnectionInfo | null;
  /** Transition into the editor view (bumps the editor key + sets the view). */
  enterEditor: () => void;
  /**
   * The restored vault session could not be re-activated on the server. The hook
   * has already cleared the session and set the error; the shell leaves the editor.
   */
  onRestoreFailed: () => void;
}

export interface UseConnectionFlowsResult {
  connectionState: ConnectionState;
  setConnectionState: (state: ConnectionState) => void;
  errorMessage: string | null;
  setErrorMessage: (message: string | null) => void;
  /** The saved server whose failed connect produced `errorMessage`, for a Retry; else null. */
  retryVaultServer: string | null;
  connectionInfo: ConnectionInfo | null;
  recentConnections: ConnectionInfo[];
  vaultServers: VaultServer[];
  selectedProvider: Provider | null;
  setSelectedProvider: (provider: Provider | null) => void;
  isLaunching: boolean;
  launchProgress: string;
  handleTestConnection: (request: ConnectionRequest) => Promise<TestConnectionResult>;
  handleConnect: (request: ConnectionRequest) => Promise<void>;
  handleConnectVaultServer: (name: string) => Promise<void>;
  handleSelectRecentConnection: (connection: ConnectionInfo) => void;
  handleQuickStartLaunch: (schema: QuickStartSchema, dataSize: DataSize) => Promise<void>;
  handleRemoveRecentConnection: (id: string) => void;
  handleClearRecentConnections: () => void;
  handleDisconnect: () => void;
}

/**
 * Owns the connection lifecycle: testing/connecting (raw SQLite, vault-backed,
 * and native-bridge credential flows), the quickstart database launch, recent
 * connections, and vault-server discovery. On success each flow publishes a
 * ConnectionInfo and transitions to the editor via `enterEditor`.
 */
/** How a restored session re-binds the server, or null when it cannot. */
function restoreBinding(restored: ConnectionInfo | null): { label: string; rebind: () => Promise<unknown> } | null {
  const vaultName = restored?.vaultServerName;
  if (vaultName) {
    return {
      label: vaultName,
      rebind: async () => {
        const result = await connectVaultServer(vaultName);
        if (!result.success) throw new Error(result.error || 'the server refused the saved connection');
      },
    };
  }
  if (restored?.provider === 'sqlite' && restored.connectionString) {
    const connectionString = restored.connectionString;
    return { label: restored.name, rebind: () => connectSqliteFile({ connectionString }) };
  }
  return null;
}

/** Set once a tab has opened the command-line connection on its own. */
export const STARTUP_CONNECTION_OPENED_KEY = 'bifrost-ui:startup-connection-opened';

// The server reports BifrostDbProvider lower-cased (`postgresql`); the shell's id is `postgres`.
const PROVIDER_OF_SERVER_NAME: Readonly<Record<string, Provider>> = {
  sqlserver: 'sqlserver',
  postgresql: 'postgres',
  mysql: 'mysql',
  sqlite: 'sqlite',
};

/**
 * The connection `bifrostui "<connection>"` bound at startup, as the server's
 * health check reports it, or null when the server is bound to anything else
 * (or nothing). The string itself never crosses HTTP: the header shows the
 * database name.
 */
async function fetchStartupConnection(): Promise<ConnectionInfo | null> {
  try {
    const health = await fetchHealth();
    if (!health.connected || !health.startupConnection) return null;
    const provider = PROVIDER_OF_SERVER_NAME[health.provider ?? ''] ?? 'sqlserver';
    const database = health.database || 'Command-line connection';
    return {
      id: 'startup-connection',
      name: database,
      connectionString: '',
      connectedAt: new Date().toISOString(),
      server: 'localhost',
      database,
      provider,
    };
  } catch {
    return null;
  }
}

export function useConnectionFlows({ restored, enterEditor, onRestoreFailed }: UseConnectionFlowsParams): UseConnectionFlowsResult {
  // A restored vault or SQLite session is 'connecting' until the server has
  // re-bound it: the shell holds the editor until then, so nothing introspects or
  // queries whatever the server happens to be bound to (or nothing at all).
  const [connectionState, setConnectionState] = useState<ConnectionState>(
    restoreBinding(restored) ? 'connecting' : restored ? 'connected' : 'idle',
  );
  const [errorMessage, setErrorMessage] = useState<string | null>(null);
  // The saved server whose connect failed, with the message it failed with. Retry is
  // offered only while that message is the one shown: any other message, or a dismiss,
  // drops it without every flow having to clear it.
  const [failedVaultConnect, setFailedVaultConnect] = useState<{ server: string; message: string } | null>(null);
  const retryVaultServer = failedVaultConnect && failedVaultConnect.message === errorMessage
    ? failedVaultConnect.server
    : null;
  const [connectionInfo, setConnectionInfo] = useState<ConnectionInfo | null>(restored);
  const [selectedProvider, setSelectedProvider] = useState<Provider | null>(restored?.provider ?? null);
  const [recentConnections, setRecentConnections] = useState<ConnectionInfo[]>(() => loadRecentConnections());
  const [isLaunching, setIsLaunching] = useState(false);
  const [launchProgress, setLaunchProgress] = useState('');
  const [vaultServers, setVaultServers] = useState<VaultServer[]>([]);

  // Each connect is an attempt. A later connect, Disconnect and unmount end the earlier ones, whose
  // answers then change nothing: a connect answering after Disconnect re-entered the editor, and the
  // older of two connects answering last won.
  const attempt = useRef(0);
  useEffect(() => () => { attempt.current++; }, []);

  // Load vault servers on mount
  useEffect(() => {
    let live = true;
    fetchVaultServers().then(({ servers, error }) => {
      if (!live) return;
      setVaultServers(servers);
      if (error) setErrorMessage(error);
    });
    return () => { live = false; };
  }, []);

  // Restore backend connection if we have a saved session (survives page reloads).
  //
  // Vault sessions re-activate by name and SQLite sessions re-bind their file
  // (credential-free). Other raw-string sessions are not restored: the old path
  // POSTed the (potentially password-bearing) string to /api/connection/set,
  // deleted with task XGSUbdBiIzla so no password ever crosses HTTP. Any initial
  // command-line connection string (bifrostui "<connection>") is bound at
  // startup by Program.cs.
  useEffect(() => {
    const binding = restoreBinding(restored);
    if (!binding) return;
    let live = true;
    binding.rebind()
      .then(() => {
        if (live) setConnectionState('connected');
      })
      .catch((cause: unknown) => {
        if (!live) return;
        setConnectionInfo(null);
        saveSession(null);
        setConnectionState('error');
        setErrorMessage(`Could not reconnect to "${binding.label}": ${cause instanceof Error ? cause.message : String(cause)}`);
        onRestoreFailed();
      });
    return () => { live = false; };
  }, []); // eslint-disable-line react-hooks/exhaustive-deps

  // `bifrostui "<connection>"` binds the server at startup. A window with no
  // session of its own opens on that connection instead of the welcome screen,
  // once per tab: after a Disconnect the session is gone, and a reload must not
  // drag the user back into the database they just left.
  useEffect(() => {
    if (restored || sessionStorage.getItem(STARTUP_CONNECTION_OPENED_KEY)) return;
    let live = true;
    void fetchStartupConnection().then((info) => {
      if (!live || !info) return;
      sessionStorage.setItem(STARTUP_CONNECTION_OPENED_KEY, '1');
      setConnectionInfo(info);
      setSelectedProvider(info.provider);
      saveSession(info);
      enterEditor();
      setConnectionState('connected');
    });
    return () => { live = false; };
  }, []); // eslint-disable-line react-hooks/exhaustive-deps

  const activateSavedVaultEntry = useCallback(async (
    vaultName: string,
    displayName: string,
    fallbackProvider: Provider,
  ): Promise<ConnectionInfo> => {
    const { servers, error: listError } = await fetchVaultServers();
    setVaultServers(servers);
    if (listError) setErrorMessage(listError);

    const connectResult = await connectVaultServer(vaultName);
    if (!connectResult.success) {
      throw new Error(connectResult.error || 'Failed to activate vault entry');
    }

    return {
      id: Date.now().toString(),
      name: displayName,
      connectionString: '',
      connectedAt: new Date().toISOString(),
      server: connectResult.server ?? displayName,
      database: connectResult.database ?? displayName,
      provider: (connectResult.provider as Provider) ?? fallbackProvider,
      vaultServerName: vaultName,
    };
  }, []);

  // The form shows the returned message beside the button, so nothing here also
  // raises the shell's error banner: two messages for one test contradicted each
  // other ("Connection failed" under "Use Connect to save credentials").
  const handleTestConnection = useCallback(async (request: ConnectionRequest): Promise<TestConnectionResult> => {
    try {
      setConnectionState('testing');
      setErrorMessage(null);

      const sqliteTarget = request.provider === 'sqlite' ? sqliteTargetOf(request) : null;
      if (sqliteTarget) {
        return { success: true, message: await testSqliteFile(sqliteTarget) };
      }

      return {
        success: false,
        message: 'This server type cannot be tested before connecting. Connect checks the server and saves the login.',
      };
    } catch (err) {
      return { success: false, message: toUserFacingError(err, 'Connection test failed') };
    } finally {
      setConnectionState('idle');
    }
  }, []);

  const handleConnect = useCallback(async (request: ConnectionRequest) => {
    const resolvedProvider = request.provider ?? selectedProvider ?? 'sqlserver';
    const mine = ++attempt.current;
    const current = () => mine === attempt.current;
    try {
      setConnectionState('connecting');
      setErrorMessage(null);

      const sqliteTarget = resolvedProvider === 'sqlite' ? sqliteTargetOf(request) : null;
      if (sqliteTarget) {
        // Binds the file on the server: a test alone left the server serving
        // the previous database while the header named this one.
        const bound = await connectSqliteFile(sqliteTarget);
        if (!current()) return;

        const info: ConnectionInfo = {
          id: Date.now().toString(),
          name: request.name,
          connectionString: bound.connectionString,
          connectedAt: new Date().toISOString(),
          server: 'localhost',
          database: request.database ?? request.name,
          provider: resolvedProvider,
        };

        setConnectionInfo(info);
        saveSession(info);
        enterEditor();
        setConnectionState('connected');
        return;
      }

      // Route activation through the native bridge credential prompt
      // and the vault flow. The legacy /api/connection/set endpoint
      // (which accepted the raw connection string including password
      // over HTTP) has been deleted as part of task XGSUbdBiIzla.
      //
      // We pass only non-secret metadata to the bridge. If the user chose raw
      // connection-string mode, parse and discard any password-like fields here;
      // the credential prompt remains the only place where DB passwords are
      // collected.
      const bridgeInfo = request.connectionString
        ? {
          vaultName: request.name,
          provider: resolvedProvider,
          ...parseAdoConnectionString(request.connectionString, resolvedProvider),
        }
        : requestToBridgeInfo(request);
      const promptResult = request.requiresCredential === false
        ? await saveVaultEntry(bridgeInfo)
        : await requestCredential(bridgeInfo);
      if (!current()) return;
      const info = await activateSavedVaultEntry(promptResult.name, request.name, resolvedProvider);
      if (!current()) return;

      setConnectionInfo(info);
      saveSession(info);

      enterEditor();
      setConnectionState('connected');
    } catch (err) {
      if (!current()) return;
      if (err instanceof CredentialCancelledError) {
        // User dismissed the credential prompt — return to idle without
        // surfacing an error. The inline form state is still intact so
        // they can retry or tweak the metadata.
        setConnectionState('idle');
        return;
      }
      setConnectionState('error');
      setErrorMessage(toUserFacingError(err, 'Connection failed'));
    }
  }, [activateSavedVaultEntry, selectedProvider, enterEditor]);

  const handleConnectVaultServer = useCallback(async (name: string) => {
    const mine = ++attempt.current;
    const current = () => mine === attempt.current;
    try {
      setConnectionState('connecting');
      setErrorMessage(null);
      const result = await connectVaultServer(name);
      if (!current()) return;
      if (!result.success) {
        throw new Error(result.error || 'Failed to connect');
      }

      const info: ConnectionInfo = {
        id: Date.now().toString(),
        name: result.name ?? name,
        connectionString: '', // Vault connections don't expose the connection string
        connectedAt: new Date().toISOString(),
        server: result.server ?? '',
        database: result.database ?? '',
        provider: (result.provider as Provider) ?? 'postgres',
        vaultServerName: name,
      };

      setConnectionInfo(info);
      saveSession(info);
      enterEditor();
      setConnectionState('connected');
    } catch (err) {
      if (!current()) return;
      setConnectionState('error');
      const message = toUserFacingError(err, 'Connection failed');
      setErrorMessage(message);
      setFailedVaultConnect({ server: name, message });
    }
  }, [enterEditor]);

  const handleSelectRecentConnection = useCallback((connection: ConnectionInfo) => {
    const provider = connection.provider ?? 'sqlserver';
    setSelectedProvider(provider);
    if (connection.vaultServerName) {
      handleConnectVaultServer(connection.vaultServerName);
      return;
    }
    handleConnect({
      name: connection.name,
      provider,
      connectionString: connection.connectionString,
      database: connection.database,
    });
  }, [handleConnect, handleConnectVaultServer]);

  const handleQuickStartLaunch = useCallback(async (schema: QuickStartSchema, dataSize: DataSize) => {
    // Shared finalize for both the SSE and non-SSE paths: /api/database/create-
    // quickstart self-binds the freshly created SQLite database on the server
    // side before it reports the connection string, so by the time we get here
    // BifrostQL is already pointed at the new file. SQLite connection strings
    // carry no credentials so this side-band bind does not re-introduce the
    // password-over-HTTP issue that prompted deleting /api/connection/set.
    const mine = ++attempt.current;
    const current = () => mine === attempt.current;
    const activateSqliteConnection = (info: ConnectionInfo) => {
      if (!current()) return;
      setConnectionInfo(info);
      saveSession(info);
      // Prepend: the just-created database is the most recent one, and
      // appending put it past the cap so the trim discarded exactly the entry
      // the user had asked for whenever the list was already full. Read the
      // list as it is now: a launch takes a while, and the list it started
      // with may have changed since.
      setRecentConnections((recent) => {
        const updated = [
          info,
          ...recent.filter((c) => c.connectionString !== info.connectionString),
        ].slice(0, MAX_RECENT_CONNECTIONS);
        saveRecentConnections(updated);
        return updated;
      });

      enterEditor();
      setConnectionState('connected');
    };

    try {
      setConnectionState('connecting');
      setErrorMessage(null);
      setIsLaunching(true);
      setLaunchProgress('Starting...');

      const response = await fetch(API_QUICKSTART, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'Accept': 'text/event-stream' },
        body: JSON.stringify({ schema, dataSize: dataSize }),
      });

      if (!response.ok) {
        const result = await response.json();
        throw new Error(result.error || 'Failed to create quickstart database');
      }

      const contentType = response.headers.get('content-type') ?? '';
      if (contentType.includes('text/event-stream') && response.body) {
        const connectionString = await parseQuickStartStream(response, setLaunchProgress);

        if (connectionString) {
          activateSqliteConnection({
            id: Date.now().toString(),
            name: `${quickStartLabel(schema)} (Quick Start)`,
            connectionString,
            connectedAt: new Date().toISOString(),
            server: 'localhost',
            database: quickStartLabel(schema),
            provider: 'sqlite',
          });
        } else {
          throw new Error('No connection string received from server');
        }
      } else {
        const result = await response.json();
        activateSqliteConnection({
          id: Date.now().toString(),
          name: `${quickStartLabel(schema)} (Quick Start)`,
          connectionString: result.connectionString,
          connectedAt: new Date().toISOString(),
          server: 'localhost',
          database: quickStartLabel(schema),
          provider: 'sqlite',
        });
      }
    } catch (err) {
      if (!current()) return;
      setConnectionState('error');
      setErrorMessage(toUserFacingError(err, 'Failed to create quickstart database'));
    } finally {
      if (current()) {
        setIsLaunching(false);
        setLaunchProgress('');
      }
    }
  }, [enterEditor]);

  /**
   * Drop a single recent connection. The hook owns both the list state and the
   * localStorage write, so removal has to go through here: WelcomePanel used to
   * persist the filtered remainder itself and then call the clear-all callback,
   * which wrote an empty list straight over that remainder — one `×` click
   * destroyed every recent connection.
   */
  const handleRemoveRecentConnection = useCallback((id: string) => {
    setRecentConnections((prev) => {
      const next = prev.filter((c) => c.id !== id);
      saveRecentConnections(next);
      return next;
    });
  }, []);

  const handleClearRecentConnections = useCallback(() => {
    setRecentConnections([]);
    saveRecentConnections([]);
  }, []);

  const handleDisconnect = useCallback(() => {
    attempt.current++;
    fetch('/api/ssh/disconnect', { method: 'POST' }).catch(() => {});
    setConnectionInfo(null);
    saveSession(null);
    setConnectionState('idle');
    setErrorMessage(null);
    setSelectedProvider(null);
  }, []);

  return {
    connectionState,
    setConnectionState,
    errorMessage,
    setErrorMessage,
    retryVaultServer,
    connectionInfo,
    recentConnections,
    vaultServers,
    selectedProvider,
    setSelectedProvider,
    isLaunching,
    launchProgress,
    handleTestConnection,
    handleConnect,
    handleConnectVaultServer,
    handleSelectRecentConnection,
    handleQuickStartLaunch,
    handleRemoveRecentConnection,
    handleClearRecentConnections,
    handleDisconnect,
  };
}
