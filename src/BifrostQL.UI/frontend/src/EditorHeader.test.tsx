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
import { cleanup, render, screen } from '@testing-library/react';
import { EditorHeader } from './EditorHeader';
// Vite's ?raw import (typed by vite/client) rather than node:fs, which the
// frontend's tsconfig has no types for.
import appCss from './app.css?raw';

afterEach(cleanup);

function renderHeader(editorPane: 'graphql' | 'sql' = 'graphql') {
    render(
        <EditorHeader
            connectionInfo={null}
            apiProfiles={[]}
            activeProfileId=""
            onSelectProfile={() => { /* noop */ }}
            transportMode="http"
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

/** Declarations of the stylesheet rule whose selector is exactly `.className`. */
function cssRuleFor(className: string): Map<string, string> {
    // Control: the stylesheet text really arrived (vitest blanks CSS imports that
    // its `test.css.include` does not match), so a miss below is a real miss.
    expect(appCss).toContain('.bifrost-header');
    const css = appCss.replace(/\/\*[\s\S]*?\*\//g, '');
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
        // Control: the pane group is the nine-button row, and both rows share the header.
        expect(paneGroup.querySelectorAll('button')).toHaveLength(9);
        expect(header.contains(paneGroup)).toBe(true);
        expect(header.children).toHaveLength(2);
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

    it('marks the active pane through the stylesheet, not an inline literal colour', () => {
        renderHeader('sql');
        const active = screen.getByRole('button', { name: 'SQL' });

        expect(active.getAttribute('aria-pressed')).toBe('true');
        expect(active.getAttribute('style')).toBeNull();
        expect(appCss).toMatch(/\.bifrost-pane-button\[aria-pressed='true'\]\s*\{[^}]*var\(--accent-action-fill\)/);
    });
});
