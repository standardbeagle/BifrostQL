import { describe, it, expect, vi } from 'vitest';
import { useState } from 'react';
import { render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { ContentPanel, type ContentPanelTarget } from './content-panel';
import { reformatJsonText } from '../lib/json-text';
import { EditorConfigProvider, type SaveFileRequest } from '../hooks/useEditorConfig';

vi.mock('../hooks/useToast', () => ({ useToast: () => ({ toast: vi.fn() }) }));
vi.mock('../lib/json-text', async (importOriginal) => {
    const actual = await importOriginal<typeof import('../lib/json-text')>();
    return { ...actual, reformatJsonText: vi.fn(actual.reformatJsonText) };
});

const target = (value: string): ContentPanelTarget => ({
    value,
    columnName: 'payload',
    columnLabel: 'Payload',
    dbType: 'nvarchar(max)',
    rowKey: '1',
    isReadOnly: false,
});

describe('ContentPanel JSON precision', () => {
    const stored = '{"orderId": 9007199254740993, "price": 1.50, "note": "x"}';

    it('shows large integers and decimal spellings exactly as stored', () => {
        render(<ContentPanel target={target(stored)} onClose={() => {}} onNavigate={() => {}} canNavigatePrev={false} canNavigateNext={false} />);
        const pre = document.querySelector('pre')!;
        expect(pre.textContent).toContain('9007199254740993');
        expect(pre.textContent).toContain('1.50');
    });

    it('saves an edited value without rewriting the numbers it did not touch', async () => {
        const onSave = vi.fn().mockResolvedValue(undefined);
        render(<ContentPanel target={target(stored)} onClose={() => {}} onNavigate={() => {}} onSave={onSave} canNavigatePrev={false} canNavigateNext={false} />);
        fireEvent.click(screen.getByRole('button', { name: /edit/i }));
        const textarea = document.querySelector('textarea')!;
        expect(textarea.value).toContain('9007199254740993');
        fireEvent.change(textarea, { target: { value: textarea.value.replace('"x"', '"y"') } });
        fireEvent.click(screen.getByRole('button', { name: /format/i }));
        fireEvent.click(screen.getByRole('button', { name: /^save$/i }));
        await waitFor(() => expect(onSave).toHaveBeenCalledTimes(1));
        const saved = onSave.mock.calls[0][0] as string;
        expect(saved).toContain('9007199254740993');
        expect(saved).toContain('1.50');
        expect(saved).toContain('"y"');
    });
});

describe('ContentPanel render cost', () => {
    it('does not re-format the stored value on every keystroke in the editor', () => {
        const onSave = vi.fn();
        render(<ContentPanel target={target('{"a": 1, "b": [2, 3]}')} onClose={() => {}} onNavigate={() => {}} onSave={onSave} canNavigatePrev={false} canNavigateNext={false} />);
        fireEvent.click(screen.getByRole('button', { name: /edit/i }));
        const textarea = document.querySelector('textarea')!;
        vi.mocked(reformatJsonText).mockClear();
        for (const ch of ['x', 'xy', 'xyz']) fireEvent.change(textarea, { target: { value: ch } });
        expect(reformatJsonText).not.toHaveBeenCalled();
    });
});

// UI-003's sibling: closing the panel dropped an unsaved edit without asking.
describe('ContentPanel unsaved edit on close', () => {
    it('asks before Escape discards an edit, and keeps it on Keep editing', async () => {
        const onClose = vi.fn();
        render(<ContentPanel target={target('hello')} onClose={onClose} onNavigate={() => {}} onSave={vi.fn()} canNavigatePrev={false} canNavigateNext={false} />);
        fireEvent.click(screen.getByRole('button', { name: /edit/i }));
        const textarea = document.querySelector('textarea')!;
        fireEvent.change(textarea, { target: { value: 'hello world' } });
        fireEvent.keyDown(textarea, { key: 'Escape' });
        expect(await screen.findByText('Discard unsaved changes?')).toBeInTheDocument();
        expect(onClose).not.toHaveBeenCalled();
        fireEvent.click(screen.getByRole('button', { name: 'Keep editing' }));
        expect(onClose).not.toHaveBeenCalled();
        expect(document.querySelector('textarea')!.value).toBe('hello world');
    });

    it('closes without asking when nothing was changed', () => {
        const onClose = vi.fn();
        render(<ContentPanel target={target('hello')} onClose={onClose} onNavigate={() => {}} onSave={vi.fn()} canNavigatePrev={false} canNavigateNext={false} />);
        fireEvent.keyDown(document.activeElement ?? document.body, { key: 'Escape' });
        expect(onClose).toHaveBeenCalledTimes(1);
    });
});

// G3: a binary value opens in the shared BinaryViewer (Hex view on every value); before the
// mount the panel showed only a size card with "Use Download to save and open the file".
describe('ContentPanel binary values', () => {
    // A truncated PNG: the signature and the IHDR start, no image data.
    const truncatedPng = btoa(String.fromCharCode(0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52));
    const binary = (value: string): ContentPanelTarget => ({ ...target(value), dbType: 'varbinary(max)', columnLabel: 'Content' });

    it('opens a binary value in the shared viewer with a Hex view and the header Download only', async () => {
        render(<ContentPanel target={binary(truncatedPng)} onClose={() => {}} onNavigate={() => {}} canNavigatePrev={false} canNavigateNext={false} />);
        const viewer = await screen.findByTestId('binary-viewer');
        // The panel header carries Download; the viewer's toolbar does not add a second one.
        expect(within(viewer).getByRole('group', { name: 'View as' })).not.toHaveTextContent('Download');
        fireEvent.click(within(viewer).getByRole('group', { name: 'View as' }).querySelector('button[aria-pressed="false"]')!);
        // The ASCII column of the first hex row: the PNG signature and the IHDR chunk name.
        expect(await within(viewer).findByText('.PNG........IHDR')).toBeInTheDocument();
    });
});

describe('ContentPanel binary Download', () => {
    // A PNG's first bytes, as the grid holds a binary value: base64.
    const png = btoa(String.fromCharCode(0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0, 0, 0, 13));
    const binary: ContentPanelTarget = { ...target(png), dbType: 'varbinary(max)' };

    it("goes through the host's saver, as base64 bytes, so a desktop shell's save dialog takes it", async () => {
        const saveFile = vi.fn(async (_file: SaveFileRequest) => undefined);
        render(
            <EditorConfigProvider config={{ showStats: false, saveFile }}>
                <ContentPanel target={binary} onClose={() => {}} onNavigate={() => {}} canNavigatePrev={false} canNavigateNext={false} />
            </EditorConfigProvider>,
        );
        fireEvent.click(screen.getByRole('button', { name: /download/i }));
        await waitFor(() => expect(saveFile).toHaveBeenCalledTimes(1));
        expect(saveFile.mock.calls[0][0]).toEqual({ filename: 'payload.png', content: png, mime: 'image/png', encoding: 'base64' });
    });

    // H-39: every Attachment downloaded as content.pdf / content.png.
    it("names the file by the row's stored file name, else by the row and column", async () => {
        const saveFile = vi.fn(async (_file: SaveFileRequest) => undefined);
        const { rerender } = render(
            <EditorConfigProvider config={{ showStats: false, saveFile }}>
                <ContentPanel target={{ ...binary, fileName: 'tiny.png', rowLabel: 'tiny.png' }} onClose={() => {}} onNavigate={() => {}} canNavigatePrev={false} canNavigateNext={false} />
            </EditorConfigProvider>,
        );
        fireEvent.click(screen.getByRole('button', { name: /download/i }));
        await waitFor(() => expect(saveFile).toHaveBeenCalledTimes(1));
        expect(saveFile.mock.calls[0][0].filename).toBe('tiny.png');

        rerender(
            <EditorConfigProvider config={{ showStats: false, saveFile }}>
                <ContentPanel target={{ ...binary, rowKey: '2', rowLabel: 'Attachment ID 2' }} onClose={() => {}} onNavigate={() => {}} canNavigatePrev={false} canNavigateNext={false} />
            </EditorConfigProvider>,
        );
        fireEvent.click(screen.getByRole('button', { name: /download/i }));
        await waitFor(() => expect(saveFile).toHaveBeenCalledTimes(2));
        expect(saveFile.mock.calls[1][0].filename).toBe('Attachment ID 2-payload.png');
    });
});

// H-36: a NULL or empty varbinary opened as "Text 0 chars" with Edit; typing
// "hello world" and saving wrote 22 bytes of UTF-16 into the column.
describe('ContentPanel NULL and empty binary', () => {
    const blob = (value: string, isNull: boolean): ContentPanelTarget => ({ ...target(value), dbType: 'varbinary(max)', columnLabel: 'Content', isNull });

    it.each([
        ['NULL', true, 'NULL'],
        ['empty', false, 'Empty (0 bytes)'],
    ])('a %s binary value is Binary, says so, and offers no Edit', (_name, isNull, shown) => {
        render(<ContentPanel target={blob('', isNull)} onSave={async () => {}} onClose={() => {}} onNavigate={() => {}} canNavigatePrev={false} canNavigateNext={false} />);
        expect(screen.queryByRole('button', { name: /edit/i })).not.toBeInTheDocument();
        expect(screen.getAllByText('Binary').length).toBeGreaterThan(0);
        expect(screen.queryByText(/0 chars/)).not.toBeInTheDocument();
        expect(screen.getByTestId('content-panel-empty')).toHaveTextContent(shown);
    });

    it('still offers Edit on a NULL text value, and says NULL', () => {
        render(<ContentPanel target={{ ...target(''), isNull: true }} onSave={async () => {}} onClose={() => {}} onNavigate={() => {}} canNavigatePrev={false} canNavigateNext={false} />);
        expect(screen.getByRole('button', { name: /edit/i })).toBeInTheDocument();
        expect(screen.getByTestId('content-panel-empty')).toHaveTextContent('NULL');
    });
});

// H-41: after Next row x3 the header read "Content · PDF document · 598 bytes".
describe('ContentPanel row context', () => {
    it('names the row it is showing in the header', () => {
        render(<ContentPanel target={{ ...target('x'), rowLabel: 'invoice.pdf' }} onClose={() => {}} onNavigate={() => {}} canNavigatePrev={false} canNavigateNext={false} />);
        expect(screen.getByTestId('content-panel-row')).toHaveTextContent('invoice.pdf');
    });
});

// A-07: Escape out of full screen left the panel open with focus on the page
// behind it (activeElement MAIN): full screen swapped the sheet for a second
// dialog, and the toggle Escape should return focus to had unmounted with it.
describe('ContentPanel full screen focus', () => {
    const png = btoa(String.fromCharCode(0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52));

    function Host({ initial }: { initial: ContentPanelTarget }) {
        const [shown, setShown] = useState<ContentPanelTarget | null>(null);
        return (
            <main>
                <button type="button" onClick={() => setShown(initial)}>Expand content</button>
                <ContentPanel target={shown} onClose={() => setShown(null)} onNavigate={() => {}} canNavigatePrev={false} canNavigateNext={false} />
            </main>
        );
    }

    // fireEvent does not move focus; a person's click does.
    const press = (button: HTMLElement) => { button.focus(); fireEvent.click(button); };
    const escape = () => fireEvent.keyDown(document.activeElement ?? document.body, { key: 'Escape' });

    it.each([
        ['text', target('plain text value')],
        ['an image', { ...target(png), dbType: 'varbinary(max)', columnLabel: 'Content' }],
    ])('keeps focus in the panel after each Escape on %s, then returns it to the opener', async (_kind, value) => {
        render(<Host initial={value as ContentPanelTarget} />);
        const opener = screen.getByRole('button', { name: 'Expand content' });
        press(opener);
        const panel = await screen.findByRole('dialog');
        press(within(panel).getByRole('button', { name: 'Full screen' }));

        const fullScreenPanel = await screen.findByRole('dialog', { description: 'Content viewer full screen' });
        const toggle = within(fullScreenPanel).getByRole('button', { name: 'Exit full screen' });

        // Focus elsewhere inside the viewer: Escape still lands on the toggle.
        within(fullScreenPanel).getByRole('button', { name: 'Copy' }).focus();
        escape();
        const shrunk = await screen.findByRole('dialog', { description: 'Content viewer panel' });
        await waitFor(() => expect(document.activeElement).toBe(within(shrunk).getByRole('button', { name: 'Full screen' })));
        expect(document.activeElement).toBe(toggle);

        escape();
        await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
        await waitFor(() => expect(document.activeElement).toBe(opener));
    });

    it('reopens at its normal size after being closed in full screen', async () => {
        render(<Host initial={target('x')} />);
        press(screen.getByRole('button', { name: 'Expand content' }));
        press(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Full screen' }));
        press(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Close' }));
        await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
        press(screen.getByRole('button', { name: 'Expand content' }));
        expect(await screen.findByRole('dialog', { description: 'Content viewer panel' })).toBeInTheDocument();
    });
});

describe('ContentPanel picture address', () => {
    const address = 'https://ridge.example/wp-content/uploads/alder%20ridge.jpg';
    const show = (imageAddress: string | null) => render(
        <ContentPanel target={{ ...target(address), dbType: 'varchar', imageAddress }} onClose={() => {}} onNavigate={() => {}} canNavigatePrev={false} canNavigateNext={false} />,
    );

    it('shows the picture, without telling its server which page asked', () => {
        show(address);
        const image = screen.getByRole('img', { name: 'alder ridge.jpg' });
        expect(image).toHaveAttribute('src', address);
        expect(image).toHaveAttribute('referrerpolicy', 'no-referrer');
        expect(document.querySelector('pre')).toHaveTextContent(address);
    });

    it('says so when the picture does not load, and keeps the address', () => {
        show(address);
        fireEvent.error(screen.getByRole('img', { name: 'alder ridge.jpg' }));
        expect(screen.getByRole('status')).toHaveTextContent('could not be loaded');
        expect(document.querySelector('pre')).toHaveTextContent(address);
    });

    it('loads nothing for an address the column does not mark as a picture', () => {
        show(null);
        expect(document.querySelector('img')).toBeNull();
    });
});
