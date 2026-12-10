import { useCallback } from 'react';
import { useEditorConfig } from './useEditorConfig';
import { downloadBinaryFile, downloadTextFile } from '../lib/export';

/**
 * The one seam every editor download goes through: the host's
 * <see>EditorConfig.saveFile</see> when provided (a desktop shell's native save
 * dialog), the DOM anchor-download otherwise. Grid and navigation exports and
 * the content viewer's binary Download all call this, so a host that supplies
 * a saver covers every download at once. With `encoding: 'base64'`, `content`
 * is the file's bytes in base64.
 */
export function useSaveFile(): (filename: string, content: string, mime: string, encoding?: 'base64') => Promise<void> {
    const { saveFile } = useEditorConfig();
    return useCallback(async (filename: string, content: string, mime: string, encoding?: 'base64') => {
        if (saveFile) {
            await saveFile(encoding ? { filename, content, mime, encoding } : { filename, content, mime });
            return;
        }
        if (encoding === 'base64') downloadBinaryFile(content, filename, mime);
        else downloadTextFile(content, filename, mime);
    }, [saveFile]);
}
