import { describe, expect, it } from 'vitest';
import { BASE_TITLE, documentTitle } from './document-title';

describe('documentTitle', () => {
  it('keeps the base title before any connection', () => {
    expect(documentTitle({ screen: 'welcome' })).toBe(BASE_TITLE);
  });

  it('names the screen on the connection flow', () => {
    expect(documentTitle({ screen: 'quickstart' })).toBe('Quick Start · BifrostQL');
    expect(documentTitle({ screen: 'connect' })).toBe('Connect to a database · BifrostQL');
  });

  it('names the open table in the data editor', () => {
    expect(documentTitle({ screen: 'editor', connectionName: 'Shopfront', editorPath: '/order_lines?filter=x' }))
      .toBe('Order Lines · Shopfront · BifrostQL');
    expect(documentTitle({ screen: 'editor', connectionName: 'Shopfront', editorPath: '/customers/12' }))
      .toBe('Customers · Shopfront · BifrostQL');
  });

  it("names the open table as the editor does, by its label", () => {
    const tableLabels = new Map([['wp_posts', 'Posts']]);
    expect(documentTitle({ screen: 'editor', connectionName: 'Blog', editorPath: '/wp_posts/7', tableLabels }))
      .toBe('Posts · Blog · BifrostQL');
    expect(documentTitle({ screen: 'editor', connectionName: 'Blog', editorPath: '/order_lines', tableLabels }))
      .toBe('Order Lines · Blog · BifrostQL');
  });

  it('names the connection alone before a table is open', () => {
    expect(documentTitle({ screen: 'editor', connectionName: 'Shopfront', editorPath: '/' })).toBe('Shopfront · BifrostQL');
  });

  it('names the pane in the other editor panes', () => {
    expect(documentTitle({ screen: 'editor', connectionName: 'Shopfront', paneLabel: 'SQL', editorPath: '/customers' }))
      .toBe('SQL · Shopfront · BifrostQL');
  });
});
