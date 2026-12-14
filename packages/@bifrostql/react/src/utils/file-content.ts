/**
 * A file column's value in an `insertWithFiles` write: the server's
 * `FileContentInput`. It carries no storage key; the server makes one.
 */
export interface FileContent {
  /** The file's bytes, base64-encoded. */
  content: string;
  /** Recorded as the file's original name. */
  filename?: string;
  /** Checked against the column's and its bucket's accepted types. */
  contentType?: string;
}

/**
 * Reads a picked file into the value a file column takes in
 * {@link buildInsertWithFilesMutation}'s `$detail`. Browser only (it uses
 * `FileReader`).
 *
 * @param file - A `File` from an input or a drop, or any `Blob`.
 * @param overrides - A name or type to send instead of the file's own. A `Blob`
 *   has no name, and a browser leaves `type` empty for an extension it does not
 *   know; a column with an accept list refuses a file sent with no type.
 *
 * @example
 * ```ts
 * const insert = useBifrostMutation(
 *   buildInsertWithFilesMutation('invoice_attachments'),
 *   { invalidateQueries: ['invoice_attachments'] },
 * );
 * insert.mutate({
 *   detail: { invoice_id: 1, name: 'Brief', file: await fileContent(picked) },
 * });
 * ```
 */
export async function fileContent(
  file: Blob,
  overrides: { filename?: string; contentType?: string } = {},
): Promise<FileContent> {
  const name = (file as Partial<File>).name;
  const filename = overrides.filename ?? (name || undefined);
  const contentType = overrides.contentType ?? (file.type || undefined);
  return {
    content: await readBase64(file),
    ...(filename === undefined ? {} : { filename }),
    ...(contentType === undefined ? {} : { contentType }),
  };
}

function readBase64(file: Blob): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onerror = () =>
      reject(reader.error ?? new Error('The file could not be read.'));
    reader.onabort = () => reject(new Error('Reading the file was aborted.'));
    reader.onload = () => {
      // `data:<type>;base64,<bytes>`; an empty file may come back as `data:`.
      const url = String(reader.result);
      const comma = url.indexOf(',');
      resolve(comma < 0 ? '' : url.slice(comma + 1));
    };
    reader.readAsDataURL(file);
  });
}
