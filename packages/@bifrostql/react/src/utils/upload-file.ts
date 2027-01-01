import { canAccessUrl } from './dom-env';
import type { BifrostClient } from '../hooks/use-bifrost-client';

/** Options for {@link uploadFile}. */
export interface UploadFileOptions {
  /** The row whose file is replaced; leave it out for a row to be created. */
  recordId?: string;
  /** Called as the bytes leave: how many of `total` have been sent. */
  onProgress?: (progress: { loaded: number; total: number }) => void;
  /** Stops the upload; the returned promise rejects with the signal's reason. */
  signal?: AbortSignal;
  /** The name to record instead of the file's own (a `Blob` has none). */
  filename?: string;
  /** The type to send instead of the file's own. */
  contentType?: string;
}

/** A file column's value in an `insertWithFiles` write, for a file already sent. */
export interface FileContentToken {
  /** The token {@link uploadFile} resolved with. */
  uploadToken: string;
}

/** The address of an upload target refused the file, or could not be reached. */
export class BifrostUploadError extends Error {
  /** The HTTP status the store answered, or 0 when there was no answer. */
  readonly status: number;

  constructor(status: number) {
    super(
      status === 0
        ? 'The file could not be sent: storage did not answer.'
        : `The file could not be sent: storage answered HTTP ${status}.`,
    );
    this.name = 'BifrostUploadError';
    this.status = status;
  }
}

const TARGET_MUTATION =
  'mutation FileUploadTarget($table: String!, $column: String!, $filename: String, $contentType: String, $size: Int!, $recordId: String) { ' +
  '_fileUploadTarget(table: $table, column: $column, filename: $filename, contentType: $contentType, size: $size, recordId: $recordId) ' +
  '{ uploadUrl method headers uploadToken } }';

interface UploadTarget {
  uploadUrl: string;
  method: string;
  headers: Record<string, string>;
  uploadToken: string;
}

/**
 * Sends a picked file for a column that declares `upload`, before the write, and
 * resolves with its upload token. Name the token in the write that uses the
 * file, within 15 minutes: {@link fileContentFromToken} for an
 * `insertWithFiles`, or `_fileUpload`'s `uploadToken` for a row that exists. A
 * write that is refused leaves the token usable. After a
 * {@link BifrostUploadError}, call it again: every call asks for a new address,
 * and an address takes one file. Browser only (it uses `XMLHttpRequest`, which
 * reports progress).
 *
 * @throws {BifrostGraphQLError} When the server refuses the file (its size or
 *   type, or the caller may not write the column): nothing is sent then.
 * @throws {BifrostUploadError} When the bytes are refused.
 *
 * @example
 * ```ts
 * const client = useBifrostClient();
 * const token = await uploadFile(client, 'documents', 'file', picked, {
 *   onProgress: ({ loaded, total }) => setShare(loaded / total),
 * });
 * await client.mutate(buildInsertWithFilesMutation('documents'), {
 *   detail: { title: 'Brief', file: fileContentFromToken(token) },
 * });
 * ```
 */
export async function uploadFile(
  client: Pick<BifrostClient, 'mutate' | 'endpoint'>,
  table: string,
  column: string,
  file: Blob,
  options: UploadFileOptions = {},
): Promise<string> {
  const { recordId, onProgress, signal } = options;
  signal?.throwIfAborted();
  const { _fileUploadTarget: target } = await client.mutate<{
    _fileUploadTarget: UploadTarget;
  }>(
    TARGET_MUTATION,
    {
      table,
      column,
      filename: options.filename ?? ((file as Partial<File>).name || undefined),
      // A Blob's type may have parameters (`text/plain;charset=utf-8`); a column allows types without.
      contentType:
        options.contentType ?? (file.type.split(';')[0].trim() || undefined),
      size: file.size,
      recordId,
    },
    { signal, forgetWhenAborted: true },
  );
  signal?.throwIfAborted();
  await send(target, client.endpoint, file, onProgress, signal);
  return target.uploadToken;
}

/** The value a file column takes in `insertWithFiles` for a file {@link uploadFile} sent. */
export function fileContentFromToken(token: string): FileContentToken {
  return { uploadToken: token };
}

function send(
  target: UploadTarget,
  endpoint: string | undefined,
  file: Blob,
  onProgress: UploadFileOptions['onProgress'],
  signal: AbortSignal | undefined,
): Promise<void> {
  return new Promise((resolve, reject) => {
    const request = new XMLHttpRequest();
    const abort = () => request.abort();
    const settle = (finish: () => void) => {
      signal?.removeEventListener('abort', abort);
      finish();
    };
    // BifrostQL's own route answers a path, which belongs to the endpoint's
    // origin; a store answers a whole address.
    // React Native has no page; an absolute endpoint needs none.
    const page = canAccessUrl() ? window.location.href : undefined;
    const base = endpoint ?? page;
    request.open(
      target.method,
      new URL(target.uploadUrl, base && new URL(base, page)).href,
    );
    for (const [name, value] of Object.entries(target.headers)) {
      request.setRequestHeader(name, value);
    }
    if (onProgress) {
      request.upload.onprogress = ({ loaded, total }) =>
        onProgress({ loaded, total: total || file.size });
    }
    request.onload = () =>
      settle(() =>
        request.status >= 200 && request.status < 300
          ? resolve()
          : reject(new BifrostUploadError(request.status)),
      );
    request.onerror = () => settle(() => reject(new BifrostUploadError(0)));
    request.onabort = () =>
      settle(() =>
        reject(
          signal?.reason ??
            new DOMException('The upload was aborted.', 'AbortError'),
        ),
      );
    signal?.addEventListener('abort', abort);
    request.send(file);
  });
}
