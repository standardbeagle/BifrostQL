import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  BifrostUploadError,
  fileContentFromToken,
  uploadDirect,
} from './upload-direct';

class FakeRequest {
  static last: FakeRequest;
  upload: { onprogress?: (e: { loaded: number; total: number }) => void } = {};
  headers: Record<string, string> = {};
  method = '';
  url = '';
  status = 0;
  body: unknown;
  onload?: () => void;
  onerror?: () => void;
  onabort?: () => void;
  constructor() {
    FakeRequest.last = this;
  }
  open(method: string, url: string) {
    this.method = method;
    this.url = url;
  }
  setRequestHeader(name: string, value: string) {
    this.headers[name] = value;
  }
  send(body: unknown) {
    this.body = body;
    sent();
  }
  abort() {
    this.onabort?.();
  }
  answer(status: number) {
    this.status = status;
    this.onload?.();
  }
}

let sent: () => void;
let whenSent: Promise<void>;

const file = new File(['12345'], 'brief.pdf', { type: 'application/pdf' });

function clientFor(uploadUrl: string) {
  return {
    endpoint: 'https://api.example.com/graphql',
    mutate: vi.fn().mockResolvedValue({
      _fileUploadTarget: {
        uploadUrl,
        method: 'PUT',
        headers: { 'Content-Type': 'application/pdf' },
        uploadToken: 'token-1',
      },
    }),
  };
}

describe('uploadDirect', () => {
  beforeEach(() => {
    whenSent = new Promise((resolve) => (sent = resolve));
    vi.stubGlobal('XMLHttpRequest', FakeRequest);
  });
  afterEach(() => vi.unstubAllGlobals());

  it('asks for a target, sends the bytes there with its headers, and answers the token', async () => {
    const client = clientFor('https://store.example/bucket/key?sig=1');
    const progress = vi.fn();

    const upload = uploadDirect(client, 'docs', 'file', file, {
      recordId: '7',
      onProgress: progress,
    });
    await whenSent;
    FakeRequest.last.upload.onprogress?.({ loaded: 2, total: 5 });
    FakeRequest.last.answer(200);

    expect(await upload).toBe('token-1');
    expect(client.mutate.mock.calls[0][1]).toEqual({
      table: 'docs',
      column: 'file',
      filename: 'brief.pdf',
      contentType: 'application/pdf',
      size: 5,
      recordId: '7',
    });
    expect(FakeRequest.last).toMatchObject({
      method: 'PUT',
      url: 'https://store.example/bucket/key?sig=1',
      headers: { 'Content-Type': 'application/pdf' },
      body: file,
    });
    expect(progress).toHaveBeenCalledWith({ loaded: 2, total: 5 });
  });

  it("sends a server path to the endpoint's origin, not the page's", async () => {
    const upload = uploadDirect(
      clientFor('/_upload/abc'),
      'docs',
      'file',
      file,
    );
    await whenSent;
    FakeRequest.last.answer(204);
    await upload;

    expect(FakeRequest.last.url).toBe('https://api.example.com/_upload/abc');
  });

  it('rejects with the status when the store refuses, and 0 when it does not answer', async () => {
    const refused = uploadDirect(clientFor('/_upload/a'), 'docs', 'file', file);
    await whenSent;
    FakeRequest.last.answer(403);
    await expect(refused).rejects.toMatchObject({ status: 403 });

    whenSent = new Promise((resolve) => (sent = resolve));
    const silent = uploadDirect(clientFor('/_upload/a'), 'docs', 'file', file);
    await whenSent;
    FakeRequest.last.onerror?.();
    await expect(silent).rejects.toBeInstanceOf(BifrostUploadError);
  });

  it('stops when the signal fires, and asks for nothing when it already has', async () => {
    const stop = new AbortController();
    const client = clientFor('/_upload/a');
    const upload = uploadDirect(client, 'docs', 'file', file, {
      signal: stop.signal,
    });
    await whenSent;
    stop.abort();
    await expect(upload).rejects.toMatchObject({ name: 'AbortError' });

    client.mutate.mockClear();
    await expect(
      uploadDirect(client, 'docs', 'file', file, { signal: stop.signal }),
    ).rejects.toMatchObject({ name: 'AbortError' });
    expect(client.mutate).not.toHaveBeenCalled();
  });

  it('stops while the target is asked for, and sends nothing', async () => {
    const stop = new AbortController();
    const requests = vi.fn();
    vi.stubGlobal('XMLHttpRequest', requests);
    const client = {
      endpoint: 'https://api.example.com/graphql',
      mutate: vi.fn(
        (
          _text: string,
          _variables: unknown,
          options?: { signal?: AbortSignal },
        ) =>
          new Promise<never>((_, reject) =>
            options?.signal?.addEventListener('abort', () =>
              reject(options.signal?.reason),
            ),
          ),
      ),
    };

    const upload = uploadDirect(client, 'docs', 'file', file, {
      signal: stop.signal,
    });
    stop.abort();

    await expect(upload).rejects.toMatchObject({ name: 'AbortError' });
    expect(requests).not.toHaveBeenCalled();
  });

  it('asks for the type of the file without its parameters', async () => {
    const client = clientFor('/_upload/a');
    const note = new Blob(['hi'], { type: 'text/plain;charset=utf-8' });
    const upload = uploadDirect(client, 'docs', 'file', note);
    await whenSent;
    FakeRequest.last.answer(204);
    await upload;

    expect(client.mutate.mock.calls[0][1].contentType).toBe('text/plain');
  });

  it('does not leave an aborted request for a target to be retried', async () => {
    const client = clientFor('/_upload/a');
    const upload = uploadDirect(client, 'docs', 'file', file);
    await whenSent;
    FakeRequest.last.answer(204);
    await upload;

    expect(client.mutate.mock.calls[0][2]).toMatchObject({
      forgetWhenAborted: true,
    });
  });

  it('sends nothing when the server refuses the target', async () => {
    const client = clientFor('');
    client.mutate.mockRejectedValue(new Error('FILE_TOO_LARGE'));
    const requests = vi.fn();
    vi.stubGlobal('XMLHttpRequest', requests);

    await expect(uploadDirect(client, 'docs', 'file', file)).rejects.toThrow(
      'FILE_TOO_LARGE',
    );
    expect(requests).not.toHaveBeenCalled();
  });
});

describe('fileContentFromToken', () => {
  it('is the column value for insertWithFiles', () => {
    expect(fileContentFromToken('t')).toEqual({ uploadToken: 't' });
  });
});
