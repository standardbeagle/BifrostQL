import { describe, it, expect, vi } from 'vitest';
import { fileContent } from './file-content';

describe('fileContent', () => {
  it('reads the exact bytes as base64, with the file name and type', async () => {
    const bytes = new Uint8Array(256).map((_, i) => i);
    const file = new File([bytes], 'brief.pdf', { type: 'application/pdf' });

    const value = await fileContent(file);

    expect(value.filename).toBe('brief.pdf');
    expect(value.contentType).toBe('application/pdf');
    expect(Array.from(atob(value.content), (c) => c.charCodeAt(0))).toEqual(
      Array.from(bytes),
    );
  });

  it('leaves out a name or type the blob does not have, and takes overrides', async () => {
    const blob = new Blob(['x']);
    expect(await fileContent(blob)).toEqual({ content: 'eA==' });
    expect(
      await fileContent(blob, { filename: 'a.txt', contentType: 'text/plain' }),
    ).toEqual({
      content: 'eA==',
      filename: 'a.txt',
      contentType: 'text/plain',
    });
  });

  it('sends an empty file as empty content, for the server to refuse', async () => {
    expect((await fileContent(new Blob([]))).content).toBe('');
  });

  it('rejects when the read is aborted', async () => {
    const read = vi
      .spyOn(FileReader.prototype, 'readAsDataURL')
      .mockImplementation(function (this: FileReader) {
        this.dispatchEvent(new ProgressEvent('abort'));
      });
    try {
      await expect(fileContent(new Blob(['x']))).rejects.toThrow('aborted');
    } finally {
      read.mockRestore();
    }
  });
});
