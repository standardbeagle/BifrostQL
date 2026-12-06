// @vitest-environment jsdom
/**
 * The connected header holds the brand, connection name, profile picker,
 * transport toggle, nine editor-pane buttons and About/Disconnect: wider than a
 * 1280px window. It must wrap onto a second line rather than push About and
 * Disconnect past the right edge. jsdom has no layout and does not load
 * app.css, so these pin the mechanism: the pane group wraps (inline style) and
 * the stylesheet rule for the class the header actually renders with wraps and
 * grows (min-height, no fixed height).
 */
import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { EditorHeader } from './EditorHeader';
// Vite's ?raw import (typed by vite/client) rather than node:fs, which the
// frontend's tsconfig has no types for.
import appCss from './app.css?raw';

afterEach(cleanup);

function renderHeader() {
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
            editorPane="graphql"
            onSelectPane={() => { /* noop */ }}
            onShowAbout={() => { /* noop */ }}
            onDisconnect={() => { /* noop */ }}
        />,
    );
    const paneGroup = screen.getByRole('group', { name: 'Editor pane' });
    const header = paneGroup.parentElement!;
    return { paneGroup, header };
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

describe('EditorHeader wraps instead of clipping controls', () => {
    it('the editor-pane button group wraps', () => {
        const { paneGroup } = renderHeader();
        // Control: the group really is the nine-button row this test is about.
        expect(paneGroup.querySelectorAll('button')).toHaveLength(9);
        expect(paneGroup.style.flexWrap).toBe('wrap');
    });

    it('the header row wraps and grows rather than holding a fixed height', () => {
        const { header } = renderHeader();
        // Control: the header row holds the pane group and the trailing actions.
        expect(header.contains(screen.getByRole('button', { name: 'Disconnect' }))).toBe(true);
        expect(header.contains(screen.getByRole('button', { name: 'About' }))).toBe(true);

        const headerClass = header.classList[0];
        expect(headerClass).toBeTruthy();
        const rule = cssRuleFor(headerClass);
        expect(rule.get('display')).toBe('flex');
        expect(rule.get('flex-wrap')).toBe('wrap');
        expect(rule.has('min-height')).toBe(true);
        expect(rule.has('height')).toBe(false);
    });
});
