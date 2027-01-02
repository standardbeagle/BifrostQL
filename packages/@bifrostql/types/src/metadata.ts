/**
 * TypeScript mirror of the BifrostQL app-metadata overlay JSON contract.
 *
 * The C# source of truth is `src/BifrostQL.Core/AppMetadata/*.cs`. The overlay
 * is serialized by `AppMetadataJson` with:
 * - `PropertyNamingPolicy = CamelCase` (property names are camelCase)
 * - `JsonStringEnumConverter(CamelCase)` (enums serialize as camelCase strings)
 * - `DefaultIgnoreCondition = WhenWritingNull` (null optionals are omitted)
 * - `DictionaryKeyPolicy = null` (dictionary keys are emitted verbatim)
 *
 * Because nulls are omitted on the wire, every C# nullable property is modeled
 * here as an optional field rather than `T | null`.
 */

/**
 * The presentation kind for a {@link RelationshipMetadata} entry. Mirrors the
 * C# `RelationshipKind` enum, serialized as a camelCase string.
 */
export type RelationshipKind =
  'foreignKeySelector' | 'childCollection' | 'nestedPanel';

/**
 * Field-level presentation and behavior metadata. Mirrors C# `FieldMetadata`.
 */
export interface FieldMetadata {
  /** Widget hint for rendering this field (e.g. `text`, `select`). */
  widget?: string;
  /** Opaque, client-interpreted validation expression or rule name. */
  validation?: string;
  /** Whether the field is visible in the UI. C# default: `true`. */
  visible?: boolean;
  /** Whether the field is read-only in the UI. C# default: `false`. */
  readOnly?: boolean;
  /** Help text shown alongside the field. */
  helpText?: string;
  /** Display group this field belongs to. */
  group?: string;
}

/**
 * A named, reusable view definition within a grid preset. Mirrors C#
 * `SavedViewMetadata`.
 */
export interface SavedViewMetadata {
  /** Human-readable name of the saved view. */
  name?: string;
  /** Ordered field names shown as columns in this view. */
  columns?: string[];
  /** Opaque, client-interpreted filter expressions applied by this view. */
  filters?: string[];
  /** Ordered sort directives for this view (e.g. `created_at desc`). */
  sort?: string[];
}

/**
 * Grid-preset presentation metadata for an entity's list/table view. Mirrors
 * C# `GridPresetMetadata`. The C# property is named `Grid` on `EntityMetadata`,
 * so this is the entity's `grid` field on the wire.
 */
export interface GridMetadata {
  /** Ordered field names shown as columns by default. */
  defaultColumns?: string[];
  /** Opaque, client-interpreted default filter expressions. */
  defaultFilters?: string[];
  /** Ordered default sort directives (e.g. `created_at desc`). */
  defaultSort?: string[];
  /** Named saved views keyed by a stable identifier. */
  savedViews?: Record<string, SavedViewMetadata>;
  /** Opaque, client-interpreted bulk-action identifiers. */
  bulkActions?: string[];
}

/**
 * Relationship presentation metadata for an entity. Mirrors C#
 * `RelationshipMetadata`.
 */
export interface RelationshipMetadata {
  /** Qualified table name of the related entity (e.g. `sales.orders`). */
  targetEntity?: string;
  /** Relationship presentation kind. C# default: `foreignKeySelector`. */
  kind?: RelationshipKind;
  /** Field name carrying the foreign key. */
  foreignKeyField?: string;
  /** Ordered target-entity field names shown for child collections/panels. */
  displayColumns?: string[];
  /** Human-readable label for the relationship as shown on this entity. */
  label?: string;
}

/**
 * Entity-level presentation metadata. Mirrors C# `EntityMetadata`.
 */
export interface EntityMetadata {
  /** Human-readable label for the entity. */
  label?: string;
  /** Icon hint for the entity (icon name or token). */
  icon?: string;
  /** Field name(s) used to render a short display representation of a row. */
  displayFields?: string[];
  /** Navigation placement hint (section or menu group). */
  navPlacement?: string;
  /** Field-level metadata keyed by field name. */
  fields?: Record<string, FieldMetadata>;
  /** Grid-preset metadata for the entity's list/table view. */
  grid?: GridMetadata;
  /** Relationship metadata keyed by relationship name. */
  relationships?: Record<string, RelationshipMetadata>;
}

/**
 * Root aggregate of the app-metadata overlay. Mirrors the C# `AppMetadataModel`
 * record; named `AppMetadata` here because TypeScript has no namespace
 * collision constraint.
 */
export interface AppMetadata {
  /** Entity-level metadata keyed by qualified table name (e.g. `dbo.users`). */
  entities?: Record<string, EntityMetadata>;
}

/**
 * One column of the per-caller `_dbSchema` projection (C# `MetaSchemaResolver`).
 * Only the policy-bearing fields are mirrored here.
 */
export interface DbSchemaColumnProjection {
  /** GraphQL column name; the key clients look a column up by. */
  graphQlName: string;
  /** Whether the current identity may read this column. */
  readable: boolean;
  /** Whether the current identity may write this column. */
  writable: boolean;
}

/**
 * One table of the per-caller `_dbSchema` projection (C# `MetaSchemaResolver`).
 * `_dbSchema(graphQlName: String)` returns a list; a table the caller may not
 * read is absent from it.
 */
export interface DbSchemaProjection {
  /** GraphQL table name, as accepted by `_dbSchema(graphQlName:)`. */
  graphQlName: string;
  /** Actions allowed for the current identity on this table. */
  allowedActions: string[];
  /**
   * The caller-visible primary-key columns, in key order; empty or `null`
   * for a table with no key. Optional here because a reader that does not
   * select it gets no value; {@link DbSchemaTable} always carries it.
   */
  primaryKeys?: string[] | null;
  /** Policy flags for every column the caller may see. */
  columns: DbSchemaColumnProjection[];
}

/**
 * Effective grant names for the caller: the `_grants: [String!]!` field
 * (C# `CallerGrantsResolver`, declared in `SchemaGenerator`).
 */
export type GrantsProjection = string[];

/** One `dbMetadataSchema` pair of a `_dbSchema` table or column. */
export interface DbSchemaMetadataEntry {
  key: string;
  value: string;
}

/**
 * One column of the full `_dbSchema` model (`dbColumnSchema`): its types,
 * key flags, the caller's policy flags and the validation rules the server
 * enforces on writes. A rule field is `null` when the column declares none.
 */
export interface DbSchemaColumn extends DbSchemaColumnProjection {
  /** Database column name. */
  dbName: string;
  /** GraphQL scalar, with `!` when the column is not nullable (`Int!`, `String`). */
  paramType: string;
  /** Database type name (`datetime2`, `varchar`, ...). */
  dbType: string;
  isNullable: boolean;
  /** Never written by the caller: an identity, computed or auto-populated column. A natural primary key is false (an insert supplies it); see `isPrimaryKey`. */
  isReadOnly: boolean;
  /** Part of the table's primary key. */
  isPrimaryKey: boolean;
  isIdentity: boolean;
  /** A large value (text, blob) that list views usually leave out. */
  isLargeValue: boolean;
  /** Required on insert, and on update when the field is sent. */
  required: boolean;
  maxLength: number | null;
  minLength: number | null;
  /**
   * What `maxLength` and `minLength` count, as the database enforces the
   * column's length: `codePoints` (MySQL, PostgreSQL, SQLite), `utf16CodeUnits`
   * (SQL Server `nvarchar`, where an emoji counts two) or `utf8Bytes` (SQL
   * Server `varchar` under a UTF-8 collation).
   *
   * Absent from servers older than this field; count UTF-16 code units
   * then, as before (`textLength` in `@bifrostql/react` does).
   */
  lengthUnit?: 'codePoints' | 'utf16CodeUnits' | 'utf8Bytes';
  /** Numeric (`"0.01"`) or ISO date lower bound, as a string. */
  min: string | null;
  /** Numeric or ISO date upper bound, as a string. */
  max: string | null;
  /** Numeric increment, as a string. */
  step: string | null;
  precision: number | null;
  scale: number | null;
  pattern: string | null;
  patternMessage: string | null;
  /** HTML input hint (`email`, `url`, `date`, ...). */
  inputType: string | null;
  defaultValue: string | null;
  enumValues: string[] | null;
  /** Labels paired with `enumValues` by position. */
  enumLabels: string[] | null;
  /**
   * A file column's upload limits (`dbFileColumnSchema`), as `_fileUpload`
   * enforces them; `null` for any other column. Every caller the column is
   * listed to gets them. Absent unless the query selects
   * `file { maxSize accept }`.
   */
  file?: DbSchemaFileLimits | null;
  /** Admin callers get every pair; others only the public display pairs. */
  metadata: DbSchemaMetadataEntry[];
}

/** The limits an upload to a file column is held to (`dbFileColumnSchema`). */
export interface DbSchemaFileLimits {
  /** Largest upload accepted, in bytes: the column's `maxSize` or its bucket's, whichever is smaller. */
  maxSize: number;
  /**
   * Content types an upload may carry (`image/png`, `image/*`): the column's
   * `accept`, else the bucket's `allowedMimeTypes`. `null` accepts any type.
   * Joined with `,` it is an `<input type="file">` `accept` value.
   */
  accept: string[] | null;
}

/**
 * A to-one (`singleJoins`) or to-many (`multiJoins`) link of a `_dbSchema`
 * table (`dbJoinSchema`). Source and destination columns pair by position,
 * so a composite key lists every column.
 */
export interface DbSchemaJoin {
  name: string;
  /** The GraphQL field that selects the link on the source table. */
  fieldName: string;
  /** Columns of this table, in key order. */
  sourceColumnNames: string[];
  /** GraphQL name of the linked table. */
  destinationTable: string;
  /** Columns of the linked table, paired with `sourceColumnNames`. */
  destinationColumnNames: string[];
}

/** A many-to-many link through a junction table (`dbManyToManyJoinSchema`). */
export interface DbSchemaManyToManyJoin {
  name: string;
  targetTable: string;
  junctionTable: string;
  /** The junction table's field that selects the target. */
  junctionTargetField: string;
  sourceColumnNames: string[];
  junctionSourceColumnNames: string[];
  junctionTargetColumnNames: string[];
  targetColumnNames: string[];
  /** The junction table has columns beyond the two keys. */
  hasPayload: boolean;
}

/** An index of a `_dbSchema` table (`dbIndexSchema`); columns are GraphQL names in key order. */
export interface DbSchemaIndex {
  name: string;
  isUnique: boolean;
  isClustered: boolean;
  isPrimaryKey: boolean;
  columns: string[];
}

/**
 * One table of the full per-caller `_dbSchema` model (`dbTableSchema`), as
 * `useDbSchema()` in `@bifrostql/react` returns it. A table or column the
 * caller may not read is absent.
 */
export interface DbSchemaTable extends DbSchemaProjection {
  /** Database schema the table lives in (`dbo`, `public`). */
  schema: string;
  /** Database table name. */
  dbName: string;
  /** The column that labels a row in pickers and links (a GraphQL name). */
  labelColumn: string;
  /**
   * The caller-visible primary-key columns, in key order. Empty, or `null`
   * (the field is nullable on the wire), for a table with no key.
   */
  primaryKeys: string[] | null;
  /** The table has a key. Not an authorization answer: read `allowedActions`. */
  isEditable: boolean;
  /** Admin callers get every pair; others the public display pairs (`title` is one), and `concurrency-token` when they may read its column. */
  metadata: DbSchemaMetadataEntry[];
  columns: DbSchemaColumn[];
  singleJoins: DbSchemaJoin[];
  multiJoins: DbSchemaJoin[];
  manyToManyJoins: DbSchemaManyToManyJoin[];
  indexes: DbSchemaIndex[];
}
