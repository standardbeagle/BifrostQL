// node --test site/videos/stage/html.test.mjs
// CodeQL js/incomplete-html-attribute-sanitization: schema-page's escape left `"`
// alone and the value went into data-table="...", so a table name holding a quote
// ended the attribute and the rest became markup.
import test from 'node:test';
import assert from 'node:assert/strict';
import {schemaPage} from './schema-page.mjs';
import {clipPage} from './console-page.mjs';

const report = (name) => ({
  database: 'demo', engine: 'SQL Server', totalRows: 1, foreignKeys: 0,
  tables: [{name, rows: 1, columns: [{name: 'id', type: 'int', nullable: false, pk: true, fk: null}]}],
});

test('a table name holding a quote stays inside its data-table attribute', () => {
  const html = schemaPage(report('x" onmouseover="alert(1)'));
  assert.ok(html.includes('data-table="x&quot; onmouseover=&quot;alert(1)"'), 'the quote is escaped in the attribute');
  assert.ok(!html.includes('onmouseover="alert'), 'no attribute is injected');
});

test('a clip src holding a quote stays inside its attribute', () => {
  const html = clipPage('a.mp4" onerror="alert(1)');
  assert.ok(!html.includes('onerror="alert'), 'no attribute is injected');
});
