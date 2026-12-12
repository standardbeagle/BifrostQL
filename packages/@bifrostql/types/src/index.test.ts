import { describe, it, expectTypeOf } from 'vitest';
import type {
  AppMetadata,
  EntityMetadata,
  FieldMetadata,
  GridMetadata,
  SavedViewMetadata,
  RelationshipMetadata,
  RelationshipKind,
  TableFilter,
  FieldFilter,
  CompoundFilter,
  AdvancedFilter,
  PaginationOptions,
  SortOption,
  QueryOptions,
  UserRow,
  OrderRow,
  DbSchemaProjection,
  DbSchemaColumnProjection,
  GrantsProjection,
  DbSchemaTable,
  DbSchemaColumn,
  DbSchemaJoin,
  DbSchemaManyToManyJoin,
  DbSchemaIndex,
  DbSchemaMetadataEntry,
} from './index';
import { Status } from './index';

/**
 * The barrel has no runtime exports (types only), so this suite verifies the
 * contract at the type level: every expected name must be importable from the
 * barrel and resolve to its expected shape. A missing or renamed export fails
 * `tsc` / `vitest` typecheck rather than a runtime assertion.
 */
describe('@bifrostql/types barrel', () => {
  it('re-exports the app-metadata contract types', () => {
    expectTypeOf<RelationshipKind>().toEqualTypeOf<
      'foreignKeySelector' | 'childCollection' | 'nestedPanel'
    >();

    expectTypeOf<FieldMetadata>().toHaveProperty('widget');
    expectTypeOf<SavedViewMetadata>().toHaveProperty('columns');
    expectTypeOf<GridMetadata>().toHaveProperty('savedViews');
    expectTypeOf<RelationshipMetadata>().toHaveProperty('targetEntity');
    expectTypeOf<EntityMetadata>().toHaveProperty('relationships');
    expectTypeOf<AppMetadata>().toHaveProperty('entities');

    const meta: AppMetadata = {
      entities: {
        'dbo.users': {
          label: 'Users',
          fields: { name: { widget: 'text' } },
          grid: { defaultColumns: ['id', 'name'] },
          relationships: {
            orders: { targetEntity: 'sales.orders', kind: 'childCollection' },
          },
        },
      },
    };
    expectTypeOf(meta).toMatchTypeOf<AppMetadata>();
  });

  it('re-exports the policy projection contract types', () => {
    // `_grants: [String!]!` on the wire (SchemaGenerator.cs), so the projection
    // is the bare list, not an envelope.
    expectTypeOf<GrantsProjection>().toEqualTypeOf<string[]>();
    expectTypeOf<DbSchemaProjection>().toHaveProperty('allowedActions');
    expectTypeOf<DbSchemaProjection>().toHaveProperty('columns');
    expectTypeOf<DbSchemaColumnProjection>().toHaveProperty('readable');
    expectTypeOf<DbSchemaColumnProjection>().toHaveProperty('writable');
    const column: DbSchemaColumnProjection = {
      graphQlName: 'email',
      readable: true,
      writable: false,
    };
    expectTypeOf(column).toMatchTypeOf<DbSchemaColumnProjection>();
  });

  it('types the full _dbSchema model as the server serves it', () => {
    // Field types follow the SDL in MetadataSchemaGenerator.cs:
    // `primaryKeys: [String!]` is nullable, `min`/`max`/`step` are String,
    // `precision`/`scale` Float, rules nullable.
    expectTypeOf<DbSchemaTable>().toMatchTypeOf<DbSchemaProjection>();
    expectTypeOf<DbSchemaColumn>().toMatchTypeOf<DbSchemaColumnProjection>();
    expectTypeOf<DbSchemaTable['primaryKeys']>().toEqualTypeOf<
      string[] | null
    >();
    expectTypeOf<DbSchemaColumn['min']>().toEqualTypeOf<string | null>();
    expectTypeOf<DbSchemaColumn['step']>().toEqualTypeOf<string | null>();
    expectTypeOf<DbSchemaColumn['precision']>().toEqualTypeOf<number | null>();
    expectTypeOf<DbSchemaColumn['required']>().toEqualTypeOf<boolean>();
    expectTypeOf<DbSchemaJoin['fieldName']>().toEqualTypeOf<string>();
    expectTypeOf<
      DbSchemaManyToManyJoin['hasPayload']
    >().toEqualTypeOf<boolean>();
    expectTypeOf<DbSchemaIndex['columns']>().toEqualTypeOf<string[]>();
    expectTypeOf<DbSchemaMetadataEntry>().toEqualTypeOf<{
      key: string;
      value: string;
    }>();

    // A composite-key table with a composite to-one link: source and
    // destination columns pair by position.
    const column = (
      graphQlName: string,
      isPrimaryKey: boolean,
    ): DbSchemaColumn => ({
      dbName: graphQlName,
      graphQlName,
      readable: true,
      writable: !isPrimaryKey,
      paramType: 'Int!',
      dbType: 'int',
      isNullable: false,
      isReadOnly: isPrimaryKey,
      isPrimaryKey,
      isIdentity: false,
      isLargeValue: false,
      required: true,
      maxLength: null,
      minLength: null,
      lengthUnit: 'codePoints',
      min: null,
      max: null,
      step: null,
      precision: null,
      scale: null,
      pattern: null,
      patternMessage: null,
      inputType: null,
      defaultValue: null,
      enumValues: null,
      enumLabels: null,
      metadata: [],
    });
    const table: DbSchemaTable = {
      schema: 'dbo',
      dbName: 'order_lines',
      graphQlName: 'order_lines',
      labelColumn: 'line_no',
      primaryKeys: ['order_id', 'line_no'],
      isEditable: true,
      allowedActions: ['read'],
      metadata: [{ key: 'display-format', value: '{line_no}' }],
      columns: [column('order_id', true), column('line_no', true)],
      singleJoins: [
        {
          name: 'order',
          fieldName: 'order',
          sourceColumnNames: ['order_id', 'region'],
          destinationTable: 'orders',
          destinationColumnNames: ['id', 'region'],
        },
      ],
      multiJoins: [],
      manyToManyJoins: [
        {
          name: 'tags',
          targetTable: 'tags',
          junctionTable: 'line_tags',
          junctionTargetField: 'tag',
          sourceColumnNames: ['order_id', 'line_no'],
          junctionSourceColumnNames: ['order_id', 'line_no'],
          junctionTargetColumnNames: ['tag_id'],
          targetColumnNames: ['id'],
          hasPayload: false,
        },
      ],
      indexes: [
        {
          name: 'PK_order_lines',
          isUnique: true,
          isClustered: true,
          isPrimaryKey: true,
          columns: ['order_id', 'line_no'],
        },
      ],
    };
    expectTypeOf(table).toMatchTypeOf<DbSchemaTable>();
    // A keyless table: the server may answer `primaryKeys: null`.
    const keyless: DbSchemaTable = { ...table, primaryKeys: null };
    expectTypeOf(keyless).toMatchTypeOf<DbSchemaTable>();
  });

  it('re-exports the filter/query contract types', () => {
    expectTypeOf<FieldFilter>().toHaveProperty('_eq');
    expectTypeOf<TableFilter>().toBeObject();
    expectTypeOf<CompoundFilter>().toHaveProperty('_and');
    expectTypeOf<AdvancedFilter>().toEqualTypeOf<
      TableFilter | CompoundFilter
    >();
    expectTypeOf<PaginationOptions>().toHaveProperty('limit');
    expectTypeOf<SortOption>().toHaveProperty('direction');
    expectTypeOf<QueryOptions>().toHaveProperty('filter');

    const opts: QueryOptions = {
      filter: { status: 'active', age: { _gte: 18 } },
      sort: [{ field: 'name', direction: 'asc' }],
      pagination: { limit: 25, offset: 0 },
      fields: ['id', 'name'],
    };
    expectTypeOf(opts).toMatchTypeOf<QueryOptions>();
  });

  it('re-exports the codegen-generated proto-derived domain types', () => {
    // Proves the @bifrostql/codegen output under ./generated integrates: the
    // barrel surfaces the generated interfaces and enum from a committed
    // sample generation.
    expectTypeOf<UserRow>().toHaveProperty('friendIds');
    expectTypeOf<OrderRow>().toHaveProperty('status');
    // A decimal column is a proto string: the server's Decimal scalar writes
    // exact decimal text, never a double.
    expectTypeOf<OrderRow['total']>().toEqualTypeOf<string | null>();

    const order: OrderRow = {
      orderId: 1,
      total: null,
      payload: 'AAEC',
      status: Status.PENDING,
    };
    expectTypeOf(order).toMatchTypeOf<OrderRow>();
    expectTypeOf(order.status).toEqualTypeOf<Status>();
  });
});
