// @vitest-environment jsdom
//
// Integration cover for the ER diagram's two interactive claims, rendered
// against the REAL @xyflow/react renderer and the REAL edit-db Editor.
// ErdPane.test.tsx mocks both wholesale, which is why it stayed green through
// two shipped defects: a node click that moved the URL but not the editor, and
// edges the renderer never drew. Nothing in this file may mock either one.
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { installFlowMeasurement } from './flow-test-env';
import type { ErdSchemaTable } from './types';
import App from '../App';
import { ErdPane } from './ErdPane';
import { themeStore } from '../lib/theme';

const schemaFixture: ErdSchemaTable[] = [{
  dbName: 'dbo.order_items', graphQlName: 'orderItems', labelColumn: 'id', primaryKeys: ['id'], isEditable: true, metadata: [],
  columns: [{ dbName: 'id', graphQlName: 'id', paramType: 'Int', dbType: 'int', isPrimaryKey: true, isIdentity: true, isNullable: false, isReadOnly: false, metadata: [] }],
  multiJoins: [], manyToManyJoins: [],
  singleJoins: [{ name: 'orders', fieldName: 'orders', sourceColumnNames: ['orderId'], destinationTable: 'orders', destinationColumnNames: ['id'], relationshipKind: 'name-based' }],
}, {
  dbName: 'dbo.orders', graphQlName: 'orders', labelColumn: 'id', primaryKeys: ['id'], isEditable: true, metadata: [],
  columns: [{ dbName: 'id', graphQlName: 'id', paramType: 'Int', dbType: 'int', isPrimaryKey: true, isIdentity: true, isNullable: false, isReadOnly: false, metadata: [] }],
  multiJoins: [], singleJoins: [], manyToManyJoins: [],
}] as unknown as ErdSchemaTable[];

const fetcher = { query: vi.fn().mockResolvedValue({ _dbSchema: schemaFixture, orderItems: { data: [], total: 0 } }) };

vi.mock('../connection/session', () => ({ loadSession: () => ({ id: 'connected' }) }));
vi.mock('../hooks/useConnectionFlows', () => ({ useConnectionFlows: () => ({ setConnectionState: vi.fn(), errorMessage: null, setErrorMessage: vi.fn(), connectionInfo: null, recentConnections: [], vaultServers: [], selectedProvider: null, setSelectedProvider: vi.fn(), isLaunching: false, launchProgress: null, handleTestConnection: vi.fn(), handleConnect: vi.fn(), handleConnectVaultServer: vi.fn(), handleSelectRecentConnection: vi.fn(), handleQuickStartLaunch: vi.fn(), handleRemoveRecentConnection: vi.fn(), handleClearRecentConnections: vi.fn(), handleDisconnect: vi.fn() }) }));
vi.mock('../hooks/useHealthCheck', () => ({ useHealthCheck: () => undefined }));
vi.mock('../hooks/useTransport', () => ({ useTransport: () => ({ transportMode: 'http', toggleTransport: vi.fn(), transport: { mode: 'http' }, transportConnected: true, editorFetcher: fetcher }) }));
vi.mock('../profiles/api-profiles', () => ({ DEFAULT_PROFILES: [{ id: 'raw', serverProfile: '' }], fetchProfiles: vi.fn().mockResolvedValue({ profiles: [{ id: 'raw', serverProfile: '' }], status: 'ok' }), resolveActiveProfile: (profiles: Array<{ id: string }>) => profiles[0], saveActiveProfileId: vi.fn() }));
vi.mock('../forms/forms-migration-boot', () => ({ runFormsMigrationOnce: vi.fn() }));
vi.mock('../EditorHeader', () => ({ SkipToContent: () => null, paneMainId: (pane: string) => `bifrost-pane-main-${pane}`,EditorHeader: ({ editorPane, onSelectPane }: { editorPane: string; onSelectPane: (pane: 'erd') => void }) => <><output data-testid="editor-pane">{editorPane}</output><button type="button" onClick={() => onSelectPane('erd')}>ER diagram</button></> }));

beforeEach(() => {
  installFlowMeasurement();
  window.history.replaceState(null, '', '/');
});
afterEach(() => cleanup());

describe('ER diagram, wired to the real renderer and the real editor', () => {
  it('opens the clicked table in the embedded editor, not just in the address bar', async () => {
    // edit-db routes from a prop-seeded reducer, not from window.location, so a
    // shell that only pushes the URL leaves the editor on its start page.
    render(<App />);
    fireEvent.click(screen.getByRole('button', { name: 'ER diagram' }));

    fireEvent.click(await screen.findByTitle('Open orderItems in editor', {}, { timeout: 5000 }));

    expect(screen.getByTestId('editor-pane').textContent).toBe('graphql');
    expect(window.location.pathname).toBe('/orderItems');
    // The editor's own breadcrumb for the opened table — present only when its
    // router actually resolved the /orderItems route.
    await screen.findByTitle('Order Items');
    expect(screen.queryByText('Select a Table')).toBeNull();
  });

  it('shows the join columns when the relationship edge is hovered', async () => {
    render(<App />);
    fireEvent.click(screen.getByRole('button', { name: 'ER diagram' }));
    await screen.findByTitle('Open orderItems in editor', {}, { timeout: 5000 });

    // React Flow draws the edge itself; find it in the rendered graph rather
    // than trusting a stubbed edge component.
    const edge = await waitFor(() => {
      const found = document.querySelector<SVGPathElement>('.react-flow__edge path[role="img"]');
      if (!found) throw new Error('React Flow rendered no relationship edge');
      return found;
    });

    fireEvent.mouseOver(edge);

    const tooltip = screen.getByRole('tooltip');
    expect(tooltip.textContent).toContain('Join columns: orderId → id');
    // The edge-label layer is a sibling that precedes .react-flow__nodes, whose
    // node divs carry z-index 0. At the default `auto` this tooltip is painted
    // over by the very nodes it points between — it is in the DOM and invisible.
    expect(tooltip.style.zIndex).toBe('10');
  });

  // UI-038: React Flow's own chrome (canvas, minimap, zoom controls) was its
  // light default on the dark app.
  it('renders the diagram in React Flow\'s dark color mode', async () => {
    // jsdom >= 31.3 implements matchMedia (prefers-color-scheme: light), so
    // System no longer resolves to dark here: choose Dark explicitly.
    act(() => themeStore.setPreference('dark'));
    try {
      render(<ErdPane fetcher={fetcher as never} onOpenTable={vi.fn()} />);
      await screen.findByTitle('Open orderItems in editor');
      const flow = document.querySelector('.react-flow');
      expect(flow?.classList.contains('dark')).toBe(true);
    } finally {
      act(() => themeStore.setPreference('system'));
      localStorage.clear();
    }
  });

  it('switches React Flow to its light color mode with the light theme, live', async () => {
    act(() => themeStore.setPreference('light'));
    try {
      render(<ErdPane fetcher={fetcher as never} onOpenTable={vi.fn()} />);
      await screen.findByTitle('Open orderItems in editor');
      const flow = document.querySelector('.react-flow');
      expect(flow?.classList.contains('light')).toBe(true);
      expect(flow?.classList.contains('dark')).toBe(false);
      act(() => themeStore.setPreference('dark'));
      expect(document.querySelector('.react-flow')?.classList.contains('dark')).toBe(true);
    } finally {
      act(() => themeStore.setPreference('system'));
      localStorage.clear();
    }
  });

  it('routes a self-referencing relationship outside its own node box', async () => {
    // Both endpoints share one node, so a plain bezier lies inside that node's
    // box; React Flow paints node divs over the edge layer with pointer-events
    // all, making the edge and its hover target unreachable in a real browser.
    const selfJoinSchema = [{
      dbName: 'dbo.categories', graphQlName: 'categories', labelColumn: 'id', primaryKeys: ['id'], isEditable: true, metadata: [],
      columns: [{ dbName: 'id', graphQlName: 'id', paramType: 'Int', dbType: 'int', isPrimaryKey: true, isIdentity: true, isNullable: false, isReadOnly: false, metadata: [] }],
      multiJoins: [], manyToManyJoins: [],
      singleJoins: [{ name: 'parent', fieldName: 'parent', sourceColumnNames: ['parentCategoryId'], destinationTable: 'categories', destinationColumnNames: ['id'], relationshipKind: 'foreign-key' }],
    }] as unknown as ErdSchemaTable[];
    const selfFetcher = { query: vi.fn().mockResolvedValue({ _dbSchema: selfJoinSchema }) };

    render(<ErdPane fetcher={selfFetcher as never} onOpenTable={vi.fn()} />);
    await screen.findByTitle('Open categories in editor');

    const path = await waitFor(() => {
      const found = document.querySelector<SVGPathElement>('.react-flow__edge path[role="img"]');
      if (!found) throw new Error('React Flow rendered no self-relationship edge');
      return found;
    });

    const coordinates = (path.getAttribute('d') ?? '').match(/-?\d+(?:\.\d+)?/g)?.map(Number) ?? [];
    const ys = coordinates.filter((_, index) => index % 2 === 1);
    const endpointY = ys[0];
    // Half the measured node height: anything closer than this is drawn on top
    // of the node itself.
    expect(Math.min(...ys)).toBeLessThan(endpointY - 45);
  });
});

// The exported image is read outside the app: it has to tell the relationship
// kinds apart the way the diagram on screen does, against the real renderer.
describe('ER diagram PNG export', () => {
  const table = (name: string, extra: Partial<ErdSchemaTable> = {}) => ({
    dbName: `dbo.${name}`, graphQlName: name, labelColumn: 'id', primaryKeys: ['id'],
    columns: [{ dbName: 'id', graphQlName: 'id', isPrimaryKey: true }], singleJoins: [], multiJoins: [], manyToManyJoins: [], ...extra,
  }) as ErdSchemaTable;
  const single = (to: string, relationshipKind: 'foreign-key' | 'name-based') => ({ name: to, fieldName: to, sourceColumnNames: [`${to}_id`], destinationTable: to, destinationColumnNames: ['id'], relationshipKind });
  const exportSchema = [
    table('orders', { singleJoins: [single('customers', 'foreign-key')] }),
    table('customers'),
    table('notes', { singleJoins: [single('orders', 'name-based')] }),
    table('products', { manyToManyJoins: [{ name: 'tags', targetTable: 'tags', junctionTable: 'product_tags', junctionTargetField: 'tags', sourceColumnNames: ['id'], junctionSourceColumnNames: ['product_id'], junctionTargetColumnNames: ['tag_id'], targetColumnNames: ['id'], hasPayload: false }] }),
    table('tags'),
    table('totals', { primaryKeys: [] }),
  ];

  it('keeps arrowheads, dashes, edge labels and the no-key wording', async () => {
    const blobs: Blob[] = [];
    const originalCreate = URL.createObjectURL;
    URL.createObjectURL = (blob: Blob) => { blobs.push(blob); return 'blob:erd'; };
    try {
      render(<ErdPane fetcher={{ query: vi.fn().mockResolvedValue({ _dbSchema: exportSchema }) } as never} onOpenTable={vi.fn()} />);
      await screen.findByTitle('Open totals in editor', {}, { timeout: 5000 });
      await waitFor(() => expect(document.querySelectorAll('.react-flow__edge-path')).toHaveLength(3));
      fireEvent.click(screen.getByRole('button', { name: 'Export PNG' }));
      await waitFor(() => expect(blobs).toHaveLength(1));
      const svg = new DOMParser().parseFromString(await blobs[0].text(), 'image/svg+xml');

      const lines = [...svg.querySelectorAll('svg > path')];
      const look = lines.map((line) => `${line.getAttribute('stroke-dasharray') ?? 'solid'} ${line.hasAttribute('marker-end') ? 'arrow' : 'plain'}`);
      expect(look.sort()).toEqual(['5 4 arrow', '8 4 plain', 'solid arrow']);
      const marker = /url\(#(.+)\)/.exec(lines.find((line) => line.hasAttribute('marker-end'))!.getAttribute('marker-end')!)![1];
      expect(svg.querySelector(`marker#${marker} path`)).not.toBeNull();
      const texts = [...svg.querySelectorAll('text')].map((text) => text.textContent);
      expect(texts).toContain('M2M via Product Tags');
      expect(texts).toContain('No primary key (read-only)');
      expect(texts).not.toContain('PK —');
    } finally {
      URL.createObjectURL = originalCreate;
    }
  });
});
