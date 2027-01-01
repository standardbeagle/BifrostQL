// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { useState, type ComponentType } from 'react';
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { ERD_EXPORT_PALETTES, ErdPane, GET_ERD_SCHEMA, buildErdExportSvg, normalizeErdSchema } from './ErdPane';
import { themeStore } from '../lib/theme';
import { layoutErd, mapSchemaToErd, schemaName } from './model';
import type { ErdSchemaTable } from './types';
import erdCss from './erd.css?raw';
const { fitView } = vi.hoisted(() => ({ fitView: vi.fn(() => Promise.resolve(true)) }));
vi.mock('@xyflow/react', async () => {
  return {
    ReactFlow: ({ nodes, edges, nodeTypes, edgeTypes, children }: { children?: React.ReactNode; nodes: Array<{ id: string; type: string; data: unknown }>; edges: Array<{ id: string; type?: string; data: unknown; label?: unknown }>; nodeTypes: Record<string, ComponentType<{ data: unknown }> >; edgeTypes: Record<string, ComponentType<{ data: unknown; label?: unknown; sourceX?: number; sourceY?: number; targetX?: number; targetY?: number }>> }) => <div>{nodes.map((node) => {
      const Node = nodeTypes[node.type];
      return <Node key={node.id} data={node.data} />;
    })}{edges.map((edge) => {
      const Edge = edgeTypes[edge.type ?? 'default'];
      return <Edge key={edge.id} data={edge.data} label={edge.label} sourceX={0} sourceY={0} targetX={100} targetY={100} />;
    })}{children}</div>,
    Background: () => null,
    Controls: () => null,
    MiniMap: () => null,
    // Renders what React Flow's BaseEdge draws from its props: the path and,
    // only when handed one, the label.
    BaseEdge: ({ path, label }: { path: string; label?: React.ReactNode }) => <svg><path className="react-flow__edge-path" d={path} />{label ? <text data-testid="edge-label">{label}</text> : null}</svg>,
    EdgeLabelRenderer: ({ children }: { children: React.ReactNode }) => <>{children}</>,
    getBezierPath: () => ['M 0 0 L 100 100', 50, 50],
    // Surfaced as a testable element: React Flow drops every edge whose node
    // declares no handle, which degrades the diagram to unconnected boxes
    // without any error. The mock replaces the whole renderer, so nothing else
    // in this file can observe that.
    Handle: ({ type }: { type: string }) => <div data-testid={`handle-${type}`} />,
    Position: { Left: 'left', Right: 'right', Top: 'top', Bottom: 'bottom' },
    useReactFlow: () => ({ fitView }),
    useNodesInitialized: () => true,
  };
});

const liveSchemaFixture: ErdSchemaTable[] = [{
  dbName: 'dbo.order_items', graphQlName: 'orderItems', labelColumn: 'id', primaryKeys: ['id'],
  columns: [{ dbName: 'id', graphQlName: 'id', isPrimaryKey: true }], multiJoins: [],
  singleJoins: [{ name: 'orders', fieldName: 'orders', sourceColumnNames: ['orderId'], destinationTable: 'orders', destinationColumnNames: ['id'], relationshipKind: 'name-based' }],
}, {
  dbName: 'dbo.orders', graphQlName: 'orders', labelColumn: 'id', primaryKeys: ['id'],
  columns: [{ dbName: 'id', graphQlName: 'id', isPrimaryKey: true }], multiJoins: [], singleJoins: [],
}];

afterEach(() => cleanup());

// ELK's first layout runs its compiled code cold (~11x a warm layout), and the
// first test to render the pane paid that inside findBy*'s 1 s window, failing
// whenever test:js ran on a loaded host. Warm it once so each test's wait
// covers the pane, not ELK start-up.
beforeAll(async () => {
  await layoutErd(mapSchemaToErd(normalizeErdSchema(liveSchemaFixture)));
});

describe('ErdPane', () => {
  it('normalizes the live _dbSchema shape before mapping relationship edges', () => {
    const graph = mapSchemaToErd(normalizeErdSchema(liveSchemaFixture));

    expect(graph.nodes[0].data).toMatchObject({ name: 'orderItems', label: 'Order Items' });
    expect(graph.nodes[0].data.columns[0]).toMatchObject({ name: 'id' });
    expect(graph.edges[0].data?.kind).toBe('name-based');
    expect(GET_ERD_SCHEMA).toMatch(/relationshipKind/);
  });

  it('gives every table node the handles React Flow needs to attach edges', async () => {
    // Without a source and a target handle React Flow silently drops every
    // edge, so the pane renders the tables but none of the relationships —
    // an ER diagram with no Rs, and no error to say so.
    const fetcher = { query: vi.fn().mockResolvedValue({ _dbSchema: liveSchemaFixture }) };

    render(<ErdPane fetcher={fetcher as never} onOpenTable={vi.fn()} />);
    await screen.findByTitle('Open orderItems in editor');

    expect(screen.getAllByTestId('handle-source')).toHaveLength(liveSchemaFixture.length);
    expect(screen.getAllByTestId('handle-target')).toHaveLength(liveSchemaFixture.length);
  });

  // UI-038: a keyless table (a view) read "PK —", as if its key were named "—".
  it('says a table has no primary key instead of "PK —"', async () => {
    const keyless = [{ ...liveSchemaFixture[1], graphQlName: 'v_totals', dbName: 'dbo.v_totals', primaryKeys: [] }];
    const fetcher = { query: vi.fn().mockResolvedValue({ _dbSchema: [liveSchemaFixture[0], ...keyless] }) };
    render(<ErdPane fetcher={fetcher as never} onOpenTable={vi.fn()} />);
    const node = await screen.findByTitle('Open v_totals in editor');
    expect(node.textContent).toContain('No primary key (read-only)');
    expect(node.textContent).not.toContain('PK —');
    expect(screen.getByTitle('Open orderItems in editor').textContent).toContain('PK id');
  });

  it('draws table nodes in the dark theme, not as white cards', () => {
    const node = /\.erd-table-node\s*\{([^}]*)\}/.exec(erdCss)?.[1] ?? '';
    expect(node).toMatch(/background:\s*var\(--void-surface/);
    expect(node).not.toMatch(/#fff\b/);
  });

  it('opens the editor grid and selected table route from a fetched table node', async () => {
    const fetcher = { query: vi.fn().mockResolvedValue({ _dbSchema: liveSchemaFixture }) };
    function Shell() {
      const [pane, setPane] = useState<'erd' | 'grid'>('erd');
      const [selectedTable, setSelectedTable] = useState('');
      const openTable = (name: string) => {
        window.history.pushState(null, '', `/${name}`);
        setSelectedTable(name);
        setPane('grid');
      };
      return pane === 'erd'
        ? <ErdPane fetcher={fetcher as never} onOpenTable={openTable} />
        : <div data-testid="editor-grid">Grid: {selectedTable}</div>;
    }

    render(<Shell />);
    fireEvent.click(await screen.findByTitle('Open orderItems in editor'));

    expect(screen.getByTestId('editor-grid').textContent).toBe('Grid: orderItems');
    expect(window.location.pathname).toBe('/orderItems');
  });

});

// The edge-hover assertion also moved to ErdPane.live.test.tsx. Driven against
// this file's mocked ReactFlow/BaseEdge/EdgeLabelRenderer it passed while the
// shipped pane showed nothing: the mock renders no node layer to occlude the
// tooltip and no real geometry to route a self-relationship out of, so neither
// shipped defect could manifest. It also fired `mouseEnter`, which React 18
// synthesizes from a native `mouseover` a real browser sends and jsdom does not.

// The App-level "node click opens the table in the editor" assertion used to
// live here against a stubbed Editor that reported window.location.pathname.
// That stub cannot fail: the shell pushes the URL, but the real editor routes
// from a prop-seeded reducer and ignored it entirely. The honest version, with
// the real Editor and the real React Flow renderer, is in ErdPane.live.test.tsx.

/** The server's shape: polymorphic links live on the PARENT's multiJoins; dbName is the bare table name. */
const polymorphicSchemaFixture: ErdSchemaTable[] = [{
  schema: 'sales', dbName: 'posts', graphQlName: 'posts', labelColumn: 'id', primaryKeys: ['id'],
  columns: [{ dbName: 'id', graphQlName: 'id', isPrimaryKey: true }], singleJoins: [],
  multiJoins: [{ name: 'comments', fieldName: 'comments', sourceColumnNames: ['id'], destinationTable: 'comments', destinationColumnNames: ['commentable_id'], relationshipKind: 'polymorphic', isPolymorphic: true, polymorphicTypeColumn: 'commentable_type', polymorphicTypeValue: 'post' }],
}, {
  schema: 'sales', dbName: 'comments', graphQlName: 'comments', labelColumn: 'id', primaryKeys: ['id'],
  columns: [{ dbName: 'id', graphQlName: 'id', isPrimaryKey: true }], singleJoins: [], multiJoins: [],
}];

describe('ErdPane relationships and export', () => {
  it('draws a polymorphic link child to parent with its discriminator label', async () => {
    const fetcher = { query: vi.fn().mockResolvedValue({ _dbSchema: polymorphicSchemaFixture }) };
    render(<ErdPane fetcher={fetcher as never} onOpenTable={vi.fn()} />);
    await screen.findByTitle('Open comments in editor');

    const graph = mapSchemaToErd(normalizeErdSchema(polymorphicSchemaFixture));
    const poly = graph.edges.filter((edge) => edge.data?.kind === 'polymorphic');
    expect(poly.map((edge) => [edge.source, edge.target])).toEqual([['comments', 'posts']]);
    expect(poly[0].data?.columns).toBe('commentable_id → id');
    // The label reaches the rendered edge, not just the edge object.
    // UI-038: drawn as an HTML label above the nodes, not SVG text under them.
    const labels = [...document.querySelectorAll<HTMLElement>('.erd-edge-label')];
    expect(labels.map((el) => el.textContent)).toEqual(['polymorphic: commentable_type = post']);
    expect(labels[0].style.zIndex).toBe('5');
    expect(screen.queryAllByTestId('edge-label')).toHaveLength(0);
  });

  it('clusters by the schema _dbSchema reports, not a dbName prefix', () => {
    expect(GET_ERD_SCHEMA).toMatch(/_dbSchema \{ schema /);
    const tables = normalizeErdSchema(polymorphicSchemaFixture);
    expect(tables.map(schemaName)).toEqual(['sales', 'sales']);
  });

  it('exports the table cards, not only the edge layer', async () => {
    const fetcher = { query: vi.fn().mockResolvedValue({ _dbSchema: polymorphicSchemaFixture }) };
    const blobs: Blob[] = [];
    const originalCreate = URL.createObjectURL;
    URL.createObjectURL = (blob: Blob) => { blobs.push(blob); return 'blob:erd'; };
    try {
      const { container } = render(<div className="erd-canvas-host"><ErdPane fetcher={fetcher as never} onOpenTable={vi.fn()} /></div>);
      await screen.findByTitle('Open comments in editor');
      // What React Flow puts on the page: an SVG edge layer inside the viewport,
      // each path in the group RelationshipEdge draws for its relationship.
      const [edge] = mapSchemaToErd(normalizeErdSchema(polymorphicSchemaFixture)).edges;
      const viewport = document.createElement('div');
      viewport.className = 'react-flow__viewport';
      viewport.innerHTML = '<svg><g><path class="react-flow__edge-path" d="M 0 0 L 100 100"></path></g></svg>';
      viewport.querySelector('g')!.dataset.erdEdge = edge.id;
      container.querySelector('.erd-canvas')!.appendChild(viewport);

      fireEvent.click(screen.getByRole('button', { name: 'Export PNG' }));
      await waitFor(() => expect(blobs).toHaveLength(1));
      const svg = await blobs[0].text();
      expect(svg).toContain('>Posts<');
      expect(svg).toContain('>Comments<');
      expect(svg).toContain('d="M 0 0 L 100 100"');
    } finally {
      URL.createObjectURL = originalCreate;
    }
  });
});

/** One table name in two schemas, plus a junction that shares a name with another schema's table. */
const sameNameSchemaFixture: ErdSchemaTable[] = [
  { schema: 'dbo', dbName: 'Customer', graphQlName: 'Customer', labelColumn: 'id', primaryKeys: ['id'], columns: [{ dbName: 'id', graphQlName: 'id', isPrimaryKey: true }], singleJoins: [], multiJoins: [],
    manyToManyJoins: [{ name: 'Tag', targetTable: 'Tag', junctionTable: 'sales_CustomerTag', junctionTargetField: 'tag', sourceColumnNames: ['id'], junctionSourceColumnNames: ['customerId'], junctionTargetColumnNames: ['tagId'], targetColumnNames: ['id'], hasPayload: false }] },
  { schema: 'sales', dbName: 'Customer', graphQlName: 'sales_Customer', labelColumn: 'id', primaryKeys: ['id'], columns: [{ dbName: 'id', graphQlName: 'id', isPrimaryKey: true }], singleJoins: [], multiJoins: [] },
  { schema: 'dbo', dbName: 'Tag', graphQlName: 'Tag', labelColumn: 'id', primaryKeys: ['id'], columns: [{ dbName: 'id', graphQlName: 'id', isPrimaryKey: true }], singleJoins: [], multiJoins: [] },
  { schema: 'dbo', dbName: 'CustomerTag', graphQlName: 'CustomerTag', labelColumn: 'id', primaryKeys: ['id'], columns: [{ dbName: 'id', graphQlName: 'id', isPrimaryKey: true }], singleJoins: [], multiJoins: [] },
  { schema: 'sales', dbName: 'CustomerTag', graphQlName: 'sales_CustomerTag', labelColumn: 'id', primaryKeys: ['id'], columns: [{ dbName: 'id', graphQlName: 'id', isPrimaryKey: true }], singleJoins: [], multiJoins: [] },
];

describe('ErdPane table labels', () => {
  afterEach(() => cleanup());

  it('tells same-named tables in two schemas apart on their boxes and in the Table select', async () => {
    const fetcher = { query: vi.fn().mockResolvedValue({ _dbSchema: sameNameSchemaFixture }) };
    render(<ErdPane fetcher={fetcher as never} onOpenTable={vi.fn()} />);
    await screen.findByTitle('Open sales_Customer in editor');

    const select = screen.getByRole('combobox', { name: 'Table' });
    const options = [...select.querySelectorAll('option')].map((option) => option.textContent);
    expect(options).toContain('Customer (dbo)');
    expect(options).toContain('Customer (sales)');
    expect(options).not.toContain('Customer');
    expect(screen.getByTitle('Open Customer in editor').textContent).toContain('Customer (dbo)');
    expect(screen.getByTitle('Open sales_Customer in editor').textContent).toContain('Customer (sales)');
    // A table whose name is unique keeps its plain label.
    expect(options).toContain('Tag');
  });

  it('names an M2M junction by its own schema-qualified label', () => {
    const graph = mapSchemaToErd(normalizeErdSchema(sameNameSchemaFixture));
    const m2m = graph.edges.filter((edge) => edge.data?.kind === 'many-to-many');
    expect(m2m.map((edge) => edge.label)).toEqual(['M2M via Customer Tag (sales)']);
  });
});

describe('ER diagram export follows the theme', () => {
  afterEach(() => { cleanup(); act(() => themeStore.setPreference('system')); localStorage.clear(); });

  const contrast = (a: string, b: string) => {
    const lum = (hex: string) => {
      const [r, g, b2] = [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16) / 255).map((c) => (c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4));
      return 0.2126 * r + 0.7152 * g + 0.0722 * b2;
    };
    const [hi, lo] = [lum(a), lum(b)].sort((x, y) => y - x);
    return (hi + 0.05) / (lo + 0.05);
  };

  it('keeps every palette above WCAG AA: text on its card, lines on the background', () => {
    for (const [theme, p] of Object.entries(ERD_EXPORT_PALETTES)) {
      expect(contrast(p.title, p.card), `${theme} title`).toBeGreaterThanOrEqual(4.5);
      expect(contrast(p.key, p.card), `${theme} key`).toBeGreaterThanOrEqual(4.5);
      expect(contrast(p.edge, p.background), `${theme} edge`).toBeGreaterThanOrEqual(3);
    }
  });

  it('draws with the palette it is given', () => {
    const node = { id: 'orders', position: { x: 0, y: 0 }, data: { name: 'orders', label: 'Orders', primaryKeys: ['id'] } } as never;
    const dark = buildErdExportSvg([node], [{ d: 'M 0 0 L 1 1' }], ERD_EXPORT_PALETTES.dark);
    expect(dark).toContain(`fill="${ERD_EXPORT_PALETTES.dark.background}"`);
    expect(dark).toContain(`fill="${ERD_EXPORT_PALETTES.dark.title}">Orders<`);
    expect(dark).not.toContain('#ffffff');
  });

  for (const theme of ['light', 'dark'] as const) {
    it(`exports the ${theme} palette while the ${theme} theme is on screen`, async () => {
      act(() => themeStore.setPreference(theme));
      const fetcher = { query: vi.fn().mockResolvedValue({ _dbSchema: liveSchemaFixture }) };
      const blobs: Blob[] = [];
      const originalCreate = URL.createObjectURL;
      URL.createObjectURL = (blob: Blob) => { blobs.push(blob); return 'blob:erd'; };
      try {
        render(<ErdPane fetcher={fetcher as never} onOpenTable={vi.fn()} />);
        await screen.findByTitle('Open orders in editor');
        fireEvent.click(screen.getByRole('button', { name: 'Export PNG' }));
        await waitFor(() => expect(blobs).toHaveLength(1));
        const svg = await blobs[0].text();
        const palette = ERD_EXPORT_PALETTES[theme];
        const other = ERD_EXPORT_PALETTES[theme === 'light' ? 'dark' : 'light'];
        expect(svg).toMatch(new RegExp(`^<svg[^>]*><rect[^>]*fill="${palette.background}"`));
        expect(svg).toContain(`fill="${palette.title}">`);
        expect(svg).not.toContain(`fill="${other.title}">`);
      } finally {
        URL.createObjectURL = originalCreate;
      }
    });
  }
});

describe('ErdPane viewport', () => {
  afterEach(cleanup);

  it('fits the view to the tables a filter leaves, not only on mount (H-09)', async () => {
    // Picking one table out of many left the viewport on the old layout: the canvas looked empty.
    fitView.mockClear();
    // A third table outside orders' neighbourhood, so the filter changes what is shown.
    const auditLog: ErdSchemaTable = {
      dbName: 'dbo.audit_log', graphQlName: 'auditLog', labelColumn: 'id', primaryKeys: ['id'],
      columns: [{ dbName: 'id', graphQlName: 'id', isPrimaryKey: true }], multiJoins: [], singleJoins: [],
    };
    const fetcher = { query: vi.fn().mockResolvedValue({ _dbSchema: [...liveSchemaFixture, auditLog] }) };
    render(<ErdPane fetcher={fetcher as never} onOpenTable={vi.fn()} />);
    await screen.findByTitle('Open orders in editor');
    await waitFor(() => expect(fitView).toHaveBeenCalled());
    const before = fitView.mock.calls.length;

    fireEvent.change(screen.getByLabelText(/Table/), { target: { value: 'orders' } });
    await waitFor(() => expect(fitView.mock.calls.length).toBeGreaterThan(before));
    expect(fitView).toHaveBeenLastCalledWith({ padding: 0.15 });
  });
});

describe('ErdPane initialFilter (Open in ERD)', () => {
  afterEach(cleanup);

  it('pre-selects the requested neighborhood once the graph loads and consumes the request', async () => {
    const fetcher = { query: vi.fn().mockResolvedValue({ _dbSchema: liveSchemaFixture }) };
    const onConsumed = vi.fn();

    render(<ErdPane fetcher={fetcher as never} onOpenTable={vi.fn()} initialFilter="orders" onInitialFilterConsumed={onConsumed} />);
    await screen.findByTitle('Open orders in editor');
    // The request is consumed in an effect after the render that shows the graph.
    await waitFor(() => expect(onConsumed).toHaveBeenCalled());

    const select = screen.getByLabelText(/Table/) as HTMLSelectElement;
    expect(select.value).toBe('orders');
    expect(onConsumed).toHaveBeenCalledTimes(1);
  });

  it('consumes an unknown table without focusing — never a stale armed request', async () => {
    const fetcher = { query: vi.fn().mockResolvedValue({ _dbSchema: liveSchemaFixture }) };
    const onConsumed = vi.fn();

    render(<ErdPane fetcher={fetcher as never} onOpenTable={vi.fn()} initialFilter="no_such" onInitialFilterConsumed={onConsumed} />);
    await screen.findByTitle('Open orders in editor');
    // The request is consumed in an effect after the render that shows the graph.
    await waitFor(() => expect(onConsumed).toHaveBeenCalled());

    const select = screen.getByLabelText(/Table/) as HTMLSelectElement;
    expect(select.value).toBe('');
    expect(onConsumed).toHaveBeenCalledTimes(1);
  });

  // A junction table has no box. The pane stays mounted, so the request for one
  // must not leave an earlier table's neighbourhood standing as its answer.
  it('shows the whole diagram for a table without a box, not the previous neighbourhood', async () => {
    const table = (name: string) => ({ ...liveSchemaFixture[1], graphQlName: name, dbName: `dbo.${name}` });
    const fetcher = { query: vi.fn().mockResolvedValue({ _dbSchema: [...liveSchemaFixture, table('auditLog')] }) };
    const onOpen = vi.fn();
    const view = render(<ErdPane fetcher={fetcher as never} onOpenTable={onOpen} />);
    await screen.findByTitle('Open auditLog in editor');
    fireEvent.change(screen.getByRole('combobox'), { target: { value: 'orders' } });
    expect(screen.queryByTitle('Open auditLog in editor')).toBeNull();

    view.rerender(<ErdPane fetcher={fetcher as never} onOpenTable={onOpen} initialFilter="product_tags" onInitialFilterConsumed={vi.fn()} />);

    expect(await screen.findByTitle('Open auditLog in editor')).toBeTruthy();
    expect((screen.getByRole('combobox') as HTMLSelectElement).value).toBe('');
  });

  it('leaves a schema cluster that does not hold the requested table', async () => {
    // The cluster select appears past 100 tables.
    const tables = Array.from({ length: 102 }, (_, i) => ({ ...liveSchemaFixture[1], graphQlName: `t${i}`, dbName: `t${i}`, schema: i < 100 ? 'sales' : 'audit' }));
    const fetcher = { query: vi.fn().mockResolvedValue({ _dbSchema: tables }) };
    const onOpen = vi.fn();
    const view = render(<ErdPane fetcher={fetcher as never} onOpenTable={onOpen} />);
    fireEvent.change(await screen.findByLabelText(/Schema cluster/, {}, { timeout: 5000 }), { target: { value: 'audit' } });
    expect(screen.queryByTitle('Open t3 in editor')).toBeNull();

    view.rerender(<ErdPane fetcher={fetcher as never} onOpenTable={onOpen} initialFilter="t3" onInitialFilterConsumed={vi.fn()} />);

    expect(await screen.findByTitle('Open t3 in editor')).toBeTruthy();
  });
});

// A-15: replacing the N-hop 1 with -1 hid every neighbour (Number("-1") went
// straight to the neighbourhood) and -1 stayed in the box; 11 went past the max.
describe('ErdPane N-hop box', () => {
  it.each(['-1', '0', '11', '1.5'])('refuses %s and keeps the last valid neighbourhood', async (bad) => {
    const fetcher = { query: vi.fn().mockResolvedValue({ _dbSchema: liveSchemaFixture }) };
    render(<ErdPane fetcher={fetcher as never} onOpenTable={vi.fn()} />);
    await screen.findByTitle('Open orderItems in editor');
    fireEvent.change(screen.getByRole('combobox'), { target: { value: 'orderItems' } });
    const hops = screen.getByLabelText('N-hop neighbors') as HTMLInputElement;
    expect(screen.getByTitle('Open orders in editor')).toBeTruthy();

    fireEvent.change(hops, { target: { value: bad } });
    expect(hops.getAttribute('aria-invalid')).toBe('true');
    expect(screen.getByRole('alert').textContent).toBe('N-hop must be a whole number from 1 to 10. Keeping 1.');
    expect(screen.getByTitle('Open orders in editor')).toBeTruthy();

    fireEvent.blur(hops);
    expect(hops.value).toBe('1');
    expect(hops.getAttribute('aria-invalid')).toBeNull();
    expect(screen.getByTitle('Open orders in editor')).toBeTruthy();
  });

  it('takes a valid hop count', async () => {
    const fetcher = { query: vi.fn().mockResolvedValue({ _dbSchema: liveSchemaFixture }) };
    render(<ErdPane fetcher={fetcher as never} onOpenTable={vi.fn()} />);
    await screen.findByTitle('Open orderItems in editor');
    const hops = screen.getByLabelText('N-hop neighbors') as HTMLInputElement;
    fireEvent.change(hops, { target: { value: '3' } });
    expect(hops.getAttribute('aria-invalid')).toBeNull();
    fireEvent.blur(hops);
    expect(hops.value).toBe('3');
  });
});
