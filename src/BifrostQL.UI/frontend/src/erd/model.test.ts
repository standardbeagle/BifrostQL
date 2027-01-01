import { describe, expect, it } from 'vitest';
import type { ErdTable as Table } from './types';
import { layoutErd, mapSchemaToErd, neighborhood, schemaName } from './model';

function table(name: string, options: Record<string, unknown> = {}): Table {
  return { name, graphQlName: name, dbName: `dbo.${name}`, label: name, primaryKeys: ['id'], columns: [{ name: 'id', graphQlName: 'id', dbName: 'id', isPrimaryKey: true }], singleJoins: [], multiJoins: [], ...options } as unknown as Table;
}

describe('ER diagram schema mapping', () => {
  const users = table('users');
  const posts = table('posts', { singleJoins: [{ name: 'users', sourceColumnNames: ['userId'], destinationTable: 'users', destinationColumnNames: ['id'] }] });
  const tags = table('tags');
  const postTags = table('postTags');
  const comments = table('comments', { singleJoins: [{ name: 'commentable', sourceColumnNames: ['commentableId'], destinationTable: 'posts', destinationColumnNames: ['id'], isPolymorphic: true, polymorphicTypeColumn: 'commentableType', polymorphicTypeValue: 'post' }] });
  const aliases = table('aliases', { singleJoins: [{ name: 'users', sourceColumnNames: ['ownerId'], destinationTable: 'users', destinationColumnNames: ['id'], relationshipKind: 'name-based' }] });
  users.manyToManyJoins = [{ name: 'postTags', targetTable: 'tags', junctionTable: 'postTags', junctionTargetField: 'tag', sourceColumnNames: ['id'], junctionSourceColumnNames: ['postId'], junctionTargetColumnNames: ['tagId'], targetColumnNames: ['id'], hasPayload: false }];
  tags.manyToManyJoins = [{ ...users.manyToManyJoins[0], sourceColumnNames: ['id'], targetTable: 'users' }];

  it('maps FK, M2M, name-based, and polymorphic relationships without rendering a junction node', () => {
    const graph = mapSchemaToErd([users, posts, tags, postTags, comments, aliases]);
    expect(graph.edges.filter((edge) => edge.data?.kind === 'foreign-key')).toHaveLength(1);
    expect(graph.edges.filter((edge) => edge.data?.kind === 'many-to-many')).toHaveLength(1);
    expect(graph.nodes.map((node) => node.id)).not.toContain('postTags');
    expect(graph.edges.find((edge) => edge.data?.kind === 'name-based')?.style).toMatchObject({ strokeDasharray: '5 4' });
    expect(graph.edges.find((edge) => edge.data?.kind === 'polymorphic')?.label).toContain('polymorphic');
  });

  it('draws a composite foreign key as one edge that names every column pair', () => {
    // The bug-hunt lead: Enrollment (CourseCode, Term) → Course. One relationship is one edge;
    // its join columns carry both pairs, in order.
    const course = table('course', { primaryKeys: ['courseCode', 'term'] });
    const enrollment = table('enrollment', { singleJoins: [{ name: 'course', sourceColumnNames: ['courseCode', 'term'], destinationTable: 'course', destinationColumnNames: ['courseCode', 'term'], relationshipKind: 'foreign-key' }] });
    const graph = mapSchemaToErd([course, enrollment]);
    expect(graph.edges).toHaveLength(1);
    expect(graph.edges[0]).toMatchObject({ source: 'enrollment', target: 'course', data: { kind: 'foreign-key', columns: 'courseCode, term → courseCode, term' } });
  });

  it('lays out 100 tables and filters a N-hop neighborhood', async () => {
    const tables = Array.from({ length: 100 }, (_, index) => table(`t${index}`, { dbName: `${index < 50 ? 'sales' : 'ops'}.t${index}`, singleJoins: index ? [{ name: `t${index - 1}`, sourceColumnNames: ['id'], destinationTable: `t${index - 1}`, destinationColumnNames: ['id'] }] : [] }));
    const graph = mapSchemaToErd(tables);
    const laidOut = await layoutErd(graph);
    expect(neighborhood(laidOut, 't50', 1).nodes).toHaveLength(3);
    expect(laidOut.nodes.filter((node) => schemaName(node.data) === 'sales').length).toBeLessThan(laidOut.nodes.length);
  });
});

// A label drawn over the whole gap hides the line, and its dashes are what say
// which kind of relationship it is.
describe('ER diagram layout', () => {
  it('leaves line showing on both sides of an edge label', async () => {
    const products = table('products', { manyToManyJoins: [{ name: 'tags', targetTable: 'tags', junctionTable: 'productTags', junctionTargetField: 'tag', sourceColumnNames: ['id'], junctionSourceColumnNames: ['productId'], junctionTargetColumnNames: ['tagId'], targetColumnNames: ['id'], hasPayload: false }] });
    const graph = await layoutErd(mapSchemaToErd([products, table('tags'), table('productTags', { label: 'Product Tags' })]));
    const [left, right] = graph.nodes.map((node) => node.position.x).sort((a, b) => a - b);
    // Cards are 220 wide. "M2M via Product Tags" at 11px is about 130; each side
    // needs a full 8-4 dash period or more.
    expect(right - (left + 220)).toBeGreaterThan(130 + 2 * 24);
  });
});
