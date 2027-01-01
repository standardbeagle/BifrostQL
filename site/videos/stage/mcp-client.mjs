// A small MCP client over Streamable HTTP, for takes that show the raw calls:
//
//   const mcp = await mcpConnect(`${host.url}/mcp`, {Authorization: `Bearer ${token}`});
//   const {structuredContent} = await mcp.call('bifrost_query', {table: 'orders'});
//
// It speaks JSON-RPC over fetch: initialize, the initialized notification, then
// one POST per request with the session id the server gave.
export class McpError extends Error {}

export async function mcpConnect(url, headers = {}, name = 'shop') {
  let session = null, id = 0;
  const post = async (message) => {
    const res = await fetch(url, {method: 'POST', signal: AbortSignal.timeout(30000), body: JSON.stringify({jsonrpc: '2.0', ...message}),
      headers: {'Content-Type': 'application/json', Accept: 'application/json, text/event-stream', ...(session ? {'Mcp-Session-Id': session} : {}), ...headers}});
    const text = await res.text();
    if (!res.ok) throw new McpError(`HTTP ${res.status} ${text.slice(0, 300)}`);
    session ??= res.headers.get('mcp-session-id');
    if (message.id === undefined) return null;
    const frames = text.startsWith('{') ? [text] : text.split(/\r?\n/).filter((l) => l.startsWith('data:')).map((l) => l.slice(5));
    const answer = frames.map((f) => JSON.parse(f)).find((f) => f.id === message.id);
    if (!answer) throw new McpError(`no answer to ${message.method}: ${text.slice(0, 300)}`);
    if (answer.error) throw new McpError(`${message.method}: ${answer.error.message}`);
    return answer.result;
  };
  const request = (method, params = {}) => post({id: ++id, method, params});
  const server = await request('initialize', {protocolVersion: '2025-03-26', capabilities: {}, clientInfo: {name, version: '1.0'}});
  await post({method: 'notifications/initialized'});
  return {server, request, tools: async () => (await request('tools/list')).tools, call: (tool, args = {}) => request('tools/call', {name: tool, arguments: args})};
}
