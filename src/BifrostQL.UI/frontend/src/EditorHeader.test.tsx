// @vitest-environment jsdom
/**
 * The connected header holds the brand, connection name, profile picker,
 * transport toggle, About/Disconnect and nine editor-pane buttons. In one row
 * that was wider than a 1440px window, and wrapping left Disconnect alone on a
 * second line under the logo. The header is two rows: the session bar and the
 * pane switch. jsdom has no layout and does not load app.css, so these pin the
 * mechanism: which row each control lives in, and the stylesheet rules for the
 * classes the header renders with (each row wraps and grows, never a fixed
 * height). tests/BifrostQL.UI.E2E/tests/layout-fit.spec.ts measures it.
 */
import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { EditorHeader } from './EditorHeader';
// Vite's ?raw import (typed by vite/client) rather than node:fs, which the
// frontend's tsconfig has no types for.
import appCss from './app.css?raw';

afterEach(cleanup);

function renderHeader(editorPane: 'graphql' | 'sql' = 'graphql', transportMode: 'http' | 'binary' = 'http') {
    render(
        <EditorHeader
            connectionInfo={null}
            apiProfiles={[]}
            activeProfileId=""
            onSelectProfile={() => { /* noop */ }}
            transportMode={transportMode}
            transportConnected={false}
            onToggleTransport={() => { /* noop */ }}
            sqlBridgeAvailable
            editorPane={editorPane}
            onSelectPane={() => { /* noop */ }}
            onShowAbout={() => { /* noop */ }}
            onDisconnect={() => { /* noop */ }}
        />,
    );
    const paneGroup = screen.getByRole('group', { name: 'Editor pane' });
    const disconnect = screen.getByRole('button', { name: 'Disconnect' });
    const bar = disconnect.parentElement!;
    return { paneGroup, bar, header: bar.parentElement! };
}

/** The body of each `@media <query>` block whose query contains `query`. */
function mediaBlocks(css: string, query: string): string[] {
    const blocks: string[] = [];
    for (const m of css.matchAll(/@media([^{]*)\{/g)) {
        let depth = 1;
        let i = m.index! + m[0].length;
        const start = i;
        for (; i < css.length && depth > 0; i++) depth += css[i] === '{' ? 1 : css[i] === '}' ? -1 : 0;
        if (m[1].includes(query)) blocks.push(css.slice(start, i - 1));
    }
    return blocks;
}

/**
 * Declarations of the stylesheet rule whose selector is exactly `.className`:
 * the base rule, outside @media blocks, or the one inside `@media` blocks
 * whose query contains `media`.
 */
function cssRuleFor(className: string, media?: string): Map<string, string> {
    // Control: the stylesheet text really arrived (vitest blanks CSS imports that
    // its `test.css.include` does not match), so a miss below is a real miss.
    expect(appCss).toContain('.bifrost-header');
    const all = appCss.replace(/\/\*[\s\S]*?\*\//g, '');
    const css = media !== undefined
        ? mediaBlocks(all, media).join('\n')
        : mediaBlocks(all, '').reduce((rest, block) => rest.replace(block, ''), all);
    const escaped = className.replace(/[.*+?^${}()|[\]\\-]/g, '\\$&');
    const matches = [...css.matchAll(new RegExp(`(?:^|[\\s}])\\.${escaped}\\s*\\{([^}]*)\\}`, 'g'))];
    expect(matches).toHaveLength(1);
    const declarations = new Map<string, string>();
    for (const part of matches[0][1].split(';')) {
        const colon = part.indexOf(':');
        if (colon > 0) declarations.set(part.slice(0, colon).trim(), part.slice(colon + 1).trim());
    }
    return declarations;
}

describe('EditorHeader pane buttons', () => {
    // UI-042: the data-grid pane was labelled "GraphQL", which reads as a
    // GraphQL query console.
    it('names the data grid pane for what it opens', () => {
        const { paneGroup } = renderHeader();
        const labels = [...paneGroup.querySelectorAll('button')].map((button) => button.textContent);
        expect(labels[0]).toBe('Data');
        expect(labels).not.toContain('GraphQL');
    });
});

describe('EditorHeader rows', () => {
    it('keeps About and Disconnect on the brand row, apart from the pane switch', () => {
        const { paneGroup, bar, header } = renderHeader();

        expect(bar.contains(screen.getByRole('heading', { name: 'BifrostQL' }))).toBe(true);
        expect(bar.contains(screen.getByRole('button', { name: 'About' }))).toBe(true);
        expect(bar.contains(paneGroup)).toBe(false);
        // Control: the pane group is the twelve-button row, and both rows share the header.
        expect(paneGroup.querySelectorAll('button')).toHaveLength(12);
        expect(header.contains(paneGroup)).toBe(true);
        // The session bar, the pane buttons, and the narrow window's pane select.
        expect(header.children).toHaveLength(3);
    });

    it('stacks the two rows, and each row wraps and grows rather than holding a fixed height', () => {
        const { paneGroup, bar, header } = renderHeader();

        const outer = cssRuleFor(header.classList[0]);
        expect(outer.get('display')).toBe('flex');
        expect(outer.get('flex-direction')).toBe('column');
        expect(outer.has('height')).toBe(false);

        const top = cssRuleFor(bar.classList[0]);
        expect(top.get('flex-wrap')).toBe('wrap');
        expect(top.has('min-height')).toBe(true);
        expect(top.has('height')).toBe(false);

        expect(cssRuleFor(paneGroup.classList[0]).get('flex-wrap')).toBe('wrap');
    });

    // R2-24: at 375 px the pane buttons wrapped to two or three rows above the
    // grid. H-51: on one sideways-scrolling row instead, Assistant sat at
    // x=818 of 375 with nothing to say it was there. Below 640 px one select
    // names the open pane and lists them all; the button row is hidden.
    it('switches panes with one select in a narrow window, the buttons hidden', () => {
        const { paneGroup } = renderHeader('sql');
        const select = screen.getByRole('combobox', { name: 'Editor pane' }) as HTMLSelectElement;
        const wrapper = select.parentElement!;
        expect(select.value).toBe('sql');
        expect([...select.options].map((option) => option.textContent))
            .toEqual([...paneGroup.querySelectorAll('button')].map((button) => button.textContent));
        expect(cssRuleFor(wrapper.classList[0]).get('display')).toBe('none');
        expect(cssRuleFor(wrapper.classList[0], 'max-width: 639.98px').get('display')).toBe('block');
        expect(cssRuleFor(paneGroup.classList[0], 'max-width: 639.98px').get('display')).toBe('none');
    });

    it('opens the pane chosen in the narrow select', () => {
        const chosen: string[] = [];
        render(
            <EditorHeader connectionInfo={null} apiProfiles={[]} activeProfileId="" onSelectProfile={() => {}}
                transportMode="http" transportConnected={false} onToggleTransport={() => {}} sqlBridgeAvailable
                editorPane="graphql" onSelectPane={(pane) => chosen.push(pane)} onShowAbout={() => {}} onDisconnect={() => {}} />,
        );
        fireEvent.change(screen.getByRole('combobox', { name: 'Editor pane' }), { target: { value: 'assistant' } });
        expect(chosen).toEqual(['assistant']);
    });

    it('marks the active pane through the stylesheet, not an inline literal colour', () => {
        renderHeader('sql');
        const active = screen.getByRole('button', { name: 'SQL' });

        expect(active.getAttribute('aria-pressed')).toBe('true');
        expect(active.getAttribute('style')).toBeNull();
        expect(appCss).toMatch(/\.bifrost-pane-button\[aria-pressed='true'\]\s*\{[^}]*var\(--accent-action-fill\)/);
    });
});

// R2-19: the session bar opened with a disabled profile select, an unexplained
// grey dot and a bare "HTTP" toggle.
describe('EditorHeader transport control', () => {
    it('says what it is, sits after the theme switch, and shows a status dot only for the binary transport', () => {
        renderHeader();
        const group = screen.getByRole('group', { name: 'GraphQL transport' });
        expect(group.textContent).toBe('TransportHTTP');
        expect(group.querySelector('[role="img"]')).toBeNull();
        // After the theme switch in the bar, not first after the connection name.
        const theme = screen.getByRole('radiogroup');
        expect(theme.compareDocumentPosition(group) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
        // No single-profile picker either (ProfileDropdown.test.tsx).
        expect(screen.queryByLabelText('Profile')).toBeNull();
    });

    it('reports the binary connection with a named status dot', () => {
        renderHeader('graphql', 'binary');
        expect(screen.getByRole('img', { name: 'Binary transport disconnected' })).toBeTruthy();
    });
});
