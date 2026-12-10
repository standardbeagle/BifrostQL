// @vitest-environment node
import { describe, expect, it, vi } from 'vitest';
import {
  createChatClient,
  mapFrame,
  mediaFetchPath,
  parseChatPinProposal,
  parseChatView,
  type ChatFetch,
} from './chat-client';

// The fixtures the server's SSE test emits byte-for-byte: one wire shape, two suites.
const fixtureFiles = import.meta.glob<string>(
  '../../../../../tests/Shared/chat-view-spec/*.json',
  { eager: true, query: '?raw', import: 'default' },
);
const byName = new Map(
  Object.entries(fixtureFiles).map(([file, text]) => [
    file.slice(file.lastIndexOf('/') + 1),
    text,
  ]),
);
const fixture = (name: string): string => {
  const text = byName.get(name);
  if (text === undefined) throw new Error(`No chat view fixture ${name}`);
  return text;
};
const viewFixtures: string[] = [...byName.keys()].filter((f) =>
  f.endsWith('.view.json'),
);

describe('view events', () => {
  it('finds one fixture per view kind', () => {
    expect(viewFixtures.sort()).toEqual([
      'chart.view.json',
      'dashboard.view.json',
      'grid.view.json',
      'pivot.view.json',
    ]);
  });

  it.each(viewFixtures)('maps %s to a view event carrying it whole', (name) => {
    const data = fixture(name);
    const event = mapFrame('view', data);
    expect(event).toEqual({ type: 'view', ...JSON.parse(data) });
  });

  it('keeps the preview rows as sent, nulls and escaped text included', () => {
    const event = mapFrame('view', fixture('pivot.view.json'));
    expect(event?.type).toBe('view');
    if (event?.type !== 'view') return;
    expect(event.preview).toEqual({
      columns: ['region', 'Q1', 'Q2'],
      rows: [
        ['West', 1200, null],
        ['East — "North" <b>', 800.75, 310],
      ],
      truncated: true,
    });
  });

  it('drops a view whose envelope is malformed, so only known kinds render', () => {
    const good = JSON.parse(fixture('grid.view.json')) as Record<
      string,
      unknown
    >;
    expect(parseChatView(good)).not.toBeNull();
    for (const bad of [
      { ...good, kind: 'sql' },
      { ...good, kind: 'Grid' },
      { ...good, viewId: 'v_1' },
      { ...good, viewId: undefined },
      { ...good, spec: '{ orders { id } }' },
      { ...good, spec: [] },
      { ...good, title: 7 },
      {
        ...good,
        preview: { columns: ['a'], rows: [[1, 2]], truncated: false },
      },
      { ...good, preview: { columns: ['a'], rows: [[1]] } },
    ]) {
      expect(parseChatView(bad)).toBeNull();
      expect(mapFrame('view', JSON.stringify(bad))).toBeNull();
    }
  });

  it('maps a pin proposal, and drops one naming no view', () => {
    const data = fixture('pin-proposal.json');
    expect(mapFrame('pin-proposal', data)).toEqual({
      type: 'pin-proposal',
      toolName: 'pin_to_dashboard',
      viewId: 'v_3f2a9c0d1e4b5a6978c0d1e2f3a4b5c6',
      dashboard: 'Q2 review',
      title: 'Top products',
    });
    const parsed = JSON.parse(data) as Record<string, unknown>;
    expect(parseChatPinProposal({ ...parsed, viewId: 'x' })).toBeNull();
    expect(parseChatPinProposal({ ...parsed, dashboard: 3 })).toBeNull();
  });
});

describe('createChatClient', () => {
  const sse = (...frames: string[]) =>
    new Response(frames.join(''), {
      status: 200,
      headers: { 'content-type': 'text/event-stream' },
    });

  it('posts to its own mount with its fetch and headers, and streams a view', async () => {
    const view = fixture('chart.view.json').replace(/\s*\n\s*/g, '');
    const fetchMock = vi.fn(async () =>
      sse(
        'event: message-accepted\ndata: {"userMessageId":1,"conversationId":5}\n\n',
        `event: view\ndata: ${view}\n\n`,
        'event: done\ndata: {"assistantMessageId":2,"stopReason":"complete"}\n\n',
      ),
    );
    const globalFetch = vi.spyOn(globalThis, 'fetch');
    const client = createChatClient({
      basePath: '/api/chat/',
      fetchFn: fetchMock as unknown as ChatFetch,
      headers: { 'X-BifrostQL-Profile': 'sales' },
    });

    const events = [];
    for await (const event of client.streamMessage(
      5,
      'top products?',
      new AbortController().signal,
    ))
      events.push(event.type);

    expect(events).toEqual(['message-accepted', 'view', 'done']);
    expect(globalFetch).not.toHaveBeenCalled();
    globalFetch.mockRestore();
    const [url, init] = fetchMock.mock.calls[0] as unknown as [
      string,
      RequestInit,
    ];
    expect(url).toBe('/api/chat/conversations/5/messages');
    expect(init.method).toBe('POST');
    expect(init.credentials).toBe('include');
    expect(init.headers).toEqual({
      'X-BifrostQL-Profile': 'sales',
      'content-type': 'application/json',
    });
    expect(JSON.parse(init.body as string)).toEqual({
      content: 'top products?',
    });
  });

  it('maps media references onto its own mount', () => {
    const client = createChatClient({
      basePath: '/api/chat',
      fetchFn: vi.fn(),
    });
    expect(client.mediaFetchPath('bifrost-media://products/7')).toBe(
      '/api/chat/media/products/7',
    );
    expect(mediaFetchPath('bifrost-media://products/7', '/api/chat/')).toBe(
      '/api/chat/media/products/7',
    );
  });
});
