import { describe, expect, it } from 'vitest';
import {
  encodeValue, exposesExplore, formToRules, rulesToForm, selectorNameProblem, updateColumn, updateTable, valueProblem, withExplore,
} from './rules';

// The film's "Sales assistant" profile as the switches write it.
const CANONICAL = [
  'main.SalesOrder { label: Sales orders; soft-delete: deleted_at; chat-connector: explore }',
  'main.SalesOrder.order_date { label: Order date }',
  'main.OrderLine { description: `one row per product on an order; line_total is the revenue`; chat-connector: explore }',
  'main.Product { chat-connector: explore,plan }',
  'main.Product.unit_cost { visibility: hidden }',
  'main.Customer { chat-connector: explore }',
  'main.Customer.email { visibility: hidden }',
  'main.Customer.phone { visibility: hidden; label: Phone; description: Not for the assistant }',
  'main.AuditLog { visibility: hidden }',
];

describe('rules -> form -> rules', () => {
  it('is the identity on the rules the switches write', () => {
    expect(formToRules(rulesToForm(CANONICAL))).toEqual(CANONICAL);
  });

  it('reads each switch and field off its rule', () => {
    const form = rulesToForm(CANONICAL);
    const product = form.tables.find((t) => t.name === 'Product')!;
    expect(product.columns).toEqual([{ name: 'unit_cost', hidden: true, label: '', description: '' }]);
    expect(exposesExplore(product.chatConnector)).toBe(true);
    expect(product.chatConnector).toBe('explore,plan');
    const order = form.tables.find((t) => t.name === 'SalesOrder')!;
    expect(order.softDelete).toBe('deleted_at');
    expect(order.label).toBe('Sales orders');
    // The ';' inside the backtick span is the value's, not the block's.
    expect(form.tables.find((t) => t.name === 'OrderLine')!.description).toBe('one row per product on an order; line_total is the revenue');
    expect(form.tables.find((t) => t.name === 'AuditLog')!.hidden).toBe(true);
    expect(form.extraRules).toEqual([]);
  });

  it('keeps a rule the form does not edit verbatim, typo included, and is idempotent', () => {
    const typo = 'main.Product.unit_cost { visibilty: hidden }';
    const mixed = [
      typo,
      '*.notes { polymorphic-type-column: entity_type }',
      'main.Product { label: Products }',
      ':root { policy-default: allow }',
      'main.a, main.b { label: Both }',
      'main.Product { label: Items }',
    ];
    const once = formToRules(rulesToForm(mixed));
    expect(once).toEqual([
      // Two rules on one table merge, the later key winning, as the runtime applies them.
      'main.Product { label: Items }',
      typo,
      '*.notes { polymorphic-type-column: entity_type }',
      ':root { policy-default: allow }',
      'main.a, main.b { label: Both }',
    ]);
    expect(formToRules(rulesToForm(once))).toEqual(once);
  });

  it('round-trips what the switches change', () => {
    let form = rulesToForm([]);
    form = updateTable(form, 'main', 'Product', (t) => ({ ...t, chatConnector: withExplore(t.chatConnector, true) }));
    form = updateColumn(form, 'main', 'Product', 'unit_cost', (c) => ({ ...c, hidden: true }));
    form = updateColumn(form, 'main', 'Product', 'name', (c) => ({ ...c, label: 'Product name' }));
    const rules = formToRules(form);
    expect(rules).toEqual([
      'main.Product { chat-connector: explore }',
      'main.Product.unit_cost { visibility: hidden }',
      'main.Product.name { label: Product name }',
    ]);
    expect(formToRules(rulesToForm(rules))).toEqual(rules);

    // Switching a column back on drops its rule; switching exposure off keeps the other tokens.
    form = updateColumn(form, 'main', 'Product', 'unit_cost', (c) => ({ ...c, hidden: false }));
    form = updateTable(form, 'main', 'Product', (t) => ({ ...t, chatConnector: withExplore('explore,plan', false) }));
    expect(formToRules(form)).toEqual(['main.Product { chat-connector: plan }', 'main.Product.name { label: Product name }']);
  });

  it('edits a wildcard-schema rule in place instead of adding a second rule', () => {
    const form = updateColumn(rulesToForm(['*.deals { soft-delete: deleted_at }']), 'main', 'deals', 'notes', (c) => ({ ...c, hidden: true }));
    expect(formToRules(form)).toEqual(['*.deals { soft-delete: deleted_at }', '*.deals.notes { visibility: hidden }']);
  });
});

describe("a table's title", () => {
  it('is a form field of its own, apart from the label column', () => {
    const rules = ['main.ord_hdr { title: Orders; label: order_no }'];
    const form = rulesToForm(rules);
    expect(form.extraRules).toEqual([]);
    expect(form.tables[0]).toMatchObject({ title: 'Orders', label: 'order_no' });
    expect(formToRules(form)).toEqual(rules);
  });

  it('stays verbatim on a column, where title words a pattern refusal', () => {
    const rules = ['main.ord_hdr.code { title: Use two letters }'];
    expect(rulesToForm(rules).extraRules).toEqual(rules);
  });
});

describe('what a rule can carry', () => {
  it('quotes a value holding the property separator', () => {
    expect(encodeValue('a; b')).toBe('`a; b`');
    expect(encodeValue('a: b')).toBe('a: b');
  });

  it('names a value or a name the grammar cannot write', () => {
    expect(valueProblem('uses `ticks`')).toMatch(/backtick/);
    expect(valueProblem('two\nlines')).toMatch(/one line/);
    expect(valueProblem('fine; really')).toBeNull();
    expect(selectorNameProblem('order.lines')).not.toBeNull();
    expect(selectorNameProblem('a,b')).not.toBeNull();
    expect(selectorNameProblem('Order Lines')).toBeNull();
  });
});
