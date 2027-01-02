namespace BifrostQL.Core.Model
{
    /// <summary>
    /// Centralized constants for metadata key names used throughout BifrostQL.
    /// Using these constants prevents typos and enables easier refactoring.
    /// </summary>
    public static class MetadataKeys
    {
        /// <summary>
        /// Normalizes a metadata property key written in the preferred kebab-case
        /// spelling onto the canonical stored key. Lets configuration authors use
        /// a consistent kebab-case style for keys whose stored form predates that
        /// convention (e.g. <c>min-length</c> → <c>minlength</c>) without changing
        /// the constants that consumers read. Unknown keys pass through unchanged.
        /// </summary>
        public static string NormalizeKey(string key) => key switch
        {
            "min-length" => Validation.MinLength,
            "max-length" => Validation.MaxLength,
            _ => key,
        };

        /// <summary>
        /// Metadata keys for EAV (Entity-Attribute-Value) configuration.
        /// </summary>
        public static class Eav
        {
            /// <summary>The parent table name for an EAV meta table.</summary>
            public const string Parent = "eav-parent";

            /// <summary>The foreign key column linking to the parent table.</summary>
            public const string ForeignKey = "eav-fk";

            /// <summary>The column containing the attribute/key name.</summary>
            public const string Key = "eav-key";

            /// <summary>The column containing the attribute value.</summary>
            public const string Value = "eav-value";
        }

        /// <summary>
        /// Metadata keys for file storage configuration.
        /// </summary>
        public static class FileStorage
        {
            /// <summary>Accepted by model load but has no effect: nothing in BifrostQL reads it. Mark a file column with <c>file</c>.</summary>
            public const string Storage = "file-storage";

            /// <summary>
            /// Column-level tag marking a column as a file column. Carries an optional
            /// inline configuration blob.
            /// <para>Parsed by <c>FileColumnConfig.FromMetadata</c>.</para>
            /// </summary>
            public const string File = "file";

            /// <summary>Accepted by model load but has no effect: nothing in BifrostQL reads it. Set the size limit as <c>maxSize</c> inside the <c>file</c> value.</summary>
            public const string MaxSize = "max-size";

            /// <summary>Accepted by model load but has no effect: nothing in BifrostQL reads it.</summary>
            public const string ContentTypeColumn = "content-type-column";

            /// <summary>Accepted by model load but has no effect: nothing in BifrostQL reads it.</summary>
            public const string FileNameColumn = "file-name-column";

            /// <summary>Accepted by model load but has no effect: nothing in BifrostQL reads it. Set accepted types as <c>accept</c> inside the <c>file</c> value.</summary>
            public const string Accept = "accept";

            /// <summary>
            /// Column-level: <c>caller</c> lets a write set the file column to any file reference, for
            /// a host that imports or copies rows through the API. Unset, a write may only clear the
            /// column or send back the reference the row already holds.
            /// </summary>
            public const string PointerInput = "file-pointer-input";

            /// <summary>The one value <see cref="PointerInput"/> takes.</summary>
            public const string PointerInputCaller = "caller";

            /// <summary>
            /// Model-level qualified name of the table that records uploads by token
            /// (e.g. <c>public.file_uploads</c>). Required once any column's <c>file</c> value sets
            /// <c>upload</c>; without it model load is refused. The table must exist, be
            /// declared <c>visibility: hidden</c>, have <c>token_hash</c> as its primary key and carry
            /// the columns <c>token_hash</c>, <c>tenant</c>, <c>caller</c>, <c>table_name</c>,
            /// <c>column_name</c>, <c>file_key</c>, <c>size</c>, <c>content_type</c>,
            /// <c>original_name</c>, <c>created_at</c>, <c>expires_at</c> and <c>used_at</c>.
            /// <para>
            /// The column list is <see cref="UploadColumns"/>. The store is hidden because its rows
            /// name every tenant's pending files.
            /// </para>
            /// </summary>
            public const string UploadStore = "file-upload-store";

            /// <summary>
            /// A value of the <c>upload</c> setting of <see cref="File"/>: a client sends the column's bytes
            /// to an address of the BifrostQL host, which streams them into the store, and a write names
            /// the upload's token. No address of the store ever reaches a client.
            /// </summary>
            public const string UploadHosted = "hosted";

            /// <summary>
            /// The other value of <c>upload</c>, an optimization: as <see cref="UploadHosted"/>, but the client
            /// is given signed addresses of the store itself, so the bytes do not pass the host.
            /// </summary>
            public const string UploadPresigned = "presigned";

            /// <summary>
            /// The upload store's column contract, checked at model load. One row is one upload
            /// token: made by <c>_fileUploadTarget</c>, claimed once by the write that uses it, and
            /// deleted with whatever it left in storage once it has expired.
            /// </summary>
            public static class UploadColumn
            {
                /// <summary>Lowercase hex SHA-256 that identifies the token; the primary key. The token itself is never stored.</summary>
                public const string TokenHash = "token_hash";
                /// <summary>The caller's tenant, empty when the deployment has none.</summary>
                public const string Tenant = "tenant";
                /// <summary>The caller's user id. Never empty.</summary>
                public const string Caller = "caller";
                /// <summary>The table the file is for, qualified (<c>schema.name</c>).</summary>
                public const string Table = "table_name";
                /// <summary>The file column the file is for.</summary>
                public const string Column = "column_name";
                /// <summary>
                /// The storage key the bytes were sent to; once the token is used, the key of the
                /// object the written row names.
                /// </summary>
                public const string FileKey = "file_key";
                /// <summary>The declared size in bytes.</summary>
                public const string Size = "size";
                /// <summary>The declared content type.</summary>
                public const string ContentType = "content_type";
                /// <summary>The file's name as the caller gave it; null when it gave none.</summary>
                public const string OriginalName = "original_name";
                /// <summary>When the token was made (UTC).</summary>
                public const string CreatedAt = "created_at";
                /// <summary>When the token stops working (UTC).</summary>
                public const string ExpiresAt = "expires_at";
                /// <summary>When the token was used (UTC); null while it is unused.</summary>
                public const string UsedAt = "used_at";
            }

            /// <summary>Every column of the upload store, in <see cref="UploadColumn"/> order.</summary>
            public static readonly IReadOnlyList<string> UploadColumns = new[]
            {
                UploadColumn.TokenHash,
                UploadColumn.Tenant,
                UploadColumn.Caller,
                UploadColumn.Table,
                UploadColumn.Column,
                UploadColumn.FileKey,
                UploadColumn.Size,
                UploadColumn.ContentType,
                UploadColumn.OriginalName,
                UploadColumn.CreatedAt,
                UploadColumn.ExpiresAt,
                UploadColumn.UsedAt,
            };

            /// <summary>
            /// Table-level virtual folder columns for CMS/DAM-style file listings.
            /// Format: <c>field:JSON:local:folder=assets/{Id},depends=Id</c>; <c>;</c> separates
            /// entries. In versions after NuGet <c>0.4.1326</c>, an entry of another shape fails model load.
            /// </summary>
            public const string Folder = "file-folder";
        }

        /// <summary>
        /// Metadata keys for data type and format hints.
        /// </summary>
        public static class DataType
        {
            /// <summary>Override the detected data type.</summary>
            public const string Type = "type";

            /// <summary>Data format hint (e.g., "php", "json", "xml").</summary>
            public const string Format = "format";

            /// <summary>Indicates PHP serialized data.</summary>
            public const string PhpSerialized = "php_serialized";

            /// <summary>Default value for a column.</summary>
            public const string Default = "default";

            /// <summary>
            /// On a table, the name people see for it in place of its database name, such as
            /// <c>Posts</c> for <c>wp_posts</c>: the desktop app, the edit-db editor and refusal
            /// sentences use it, and every caller who may read the table gets it in
            /// <c>_dbSchema</c>. GraphQL names stay as they are. On a column, the sentence a
            /// <c>pattern</c> refusal falls back to when it has no <c>pattern-message</c>.
            /// </summary>
            public const string Title = "title";
        }

        /// <summary>
        /// Metadata keys for storage bucket configuration.
        /// </summary>
        public static class Storage
        {
            /// <summary>
            /// Storage bucket configuration for file columns, set on a column, a table or the
            /// model. It has no connection to <see cref="FileStorage.Storage"/>, which model load
            /// accepts and nothing reads.
            /// <para>Parsed by <c>StorageBucketConfig.FromMetadata</c>.</para>
            /// </summary>
            public const string Config = "storage";

            /// <summary>Storage bucket name.</summary>
            public const string Bucket = "bucket";

            /// <summary>Storage provider type (local, s3, etc.).</summary>
            public const string Provider = "provider";

            /// <summary>Path prefix for stored files.</summary>
            public const string Prefix = "prefix";

            /// <summary>Base path for local storage.</summary>
            public const string BasePath = "basePath";
        }

        /// <summary>
        /// Metadata keys for UI and display configuration.
        /// </summary>
        public static class Ui
        {
            /// <summary>
            /// On a column, the heading people see for it in place of its database name. On a
            /// table, the name of the column whose value labels each row (a foreign key to the
            /// table shows that column's value).
            /// </summary>
            public const string Label = "label";

            /// <summary>
            /// One or two sentences on what a table or column holds, for people and for the
            /// LLM chat. The chat tools put a column's description in their input schema (after
            /// its <c>label</c>: <c>Order date — when the customer placed the order</c>) and a
            /// table's description in the tool's own description, so the model knows what a
            /// column means before it filters or sums it. MCP's <c>bifrost_describe_table</c>
            /// returns both. A key that is present but blank is refused at model load.
            /// </summary>
            public const string Description = "description";

            /// <summary>
            /// <c>hidden</c> leaves a table or column out of everything the endpoint serves;
            /// <c>visible</c> publishes it. Every table is visible unless a rule hides it, except, in
            /// versions after NuGet <c>0.4.1326</c>, the table <c>AddBifrostLocalAuth</c> signs users in
            /// from and the tables BifrostQL writes itself, such as its audit, outbox and undo tables:
            /// those are served only when a rule names them, <c>schema.table</c> without a wildcard. The
            /// sign-in table opens with <c>visible</c>. Its
            /// password-hash column is never served, and its role column can be written only by callers
            /// a <c>write-requires</c> rule on that column names. Versions up to NuGet <c>0.4.1326</c> serve the
            /// sign-in table like any other, so hide it there.
            /// </summary>
            public const string Visibility = "visibility";

            /// <summary>Hide this table or column from the UI.</summary>
            public const string Hidden = "hidden";

            /// <summary>The <see cref="Visibility"/> value that publishes a table or column.</summary>
            public const string Visible = "visible";

            /// <summary>Accepted by model load but has no effect: nothing in BifrostQL reads it. It reaches clients only as a raw pair in admin-only <c>_dbSchema</c> metadata.</summary>
            public const string ReadOnly = "readonly";

            /// <summary>
            /// Preferred client display format for a column's values. Consumed by the
            /// edit-db client to render values concisely in the user's locale instead
            /// of raw DB strings (e.g. SQL Server <c>datetime2</c> "2026-05-11T22:17:47.7636626").
            /// Recognized values: <c>date</c>, <c>datetime</c>, <c>time</c>,
            /// <c>relative</c> (humanized "4 hours ago", hover reveals the exact value),
            /// <c>number</c>, <c>percent</c>, <c>image</c> (the column holds the web address of a
            /// picture: an absolute http(s) address whose path ends in an image file extension;
            /// other values stay text, and the editor loads the picture when the reader opens
            /// the cell), <c>raw</c>. When unset the client infers
            /// date/datetime from the column type, and shows <c>money</c>/<c>decimal</c>
            /// values grouped without the scale's trailing zeros (<c>5000.0000</c> reads
            /// <c>5,000.00</c>); <c>raw</c> shows the stored text.
            /// </summary>
            public const string DisplayFormat = "display-format";

            /// <summary>
            /// Column-level display format for compact previews, such as the record popover the
            /// edit-db client shows when you hover a foreign key. Takes the same values as
            /// <see cref="DisplayFormat"/>; when unset, the preview uses <see cref="DisplayFormat"/>.
            /// <para>
            /// Like <see cref="DisplayFormat"/>, it is the only kind of metadata pair <c>_dbSchema</c>
            /// returns to a non-admin caller.
            /// </para>
            /// </summary>
            public const string DisplayFormatPreview = "display-format-preview";
        }

        /// <summary>
        /// Metadata keys for validation configuration.
        /// </summary>
        public static class Validation
        {
            /// <summary>Minimum value for numeric types.</summary>
            public const string Min = "min";

            /// <summary>Maximum value for numeric types.</summary>
            public const string Max = "max";

            /// <summary>Step value for numeric inputs.</summary>
            public const string Step = "step";

            /// <summary>Minimum length for strings.</summary>
            public const string MinLength = "minlength";

            /// <summary>Maximum length for strings.</summary>
            public const string MaxLength = "maxlength";

            /// <summary>Regex pattern for validation.</summary>
            public const string Pattern = "pattern";

            /// <summary>
            /// The refusal sentence for a <c>pattern</c> failure. Without it the column's
            /// <c>title</c> is used, then <c>&lt;field&gt; is invalid.</c>
            /// </summary>
            public const string PatternMessage = "pattern-message";

            /// <summary>
            /// Table-level sentences for database constraint refusals, so a screen can say "This
            /// client still has projects" and put the error under a field. Entries are separated by
            /// <c>|</c>, each <c>constraint_name[column, ...] = Sentence.</c>; the bracket is
            /// optional and names database columns of this table. When a write is refused by a
            /// listed unique, foreign-key, check or exclusion constraint, the GraphQL error answers
            /// with the sentence instead of the generic one, keeps its <c>extensions.code</c> and
            /// <c>extensions.constraint</c>, and adds <c>extensions.columns</c> with the columns'
            /// GraphQL field names. Example:
            /// <c>public.clients { constraint-messages: projects_client_fk = This client still has projects. Archive it instead. | clients_email_unique[email] = Another client already uses this email. }</c>
            /// <para>The sentence is operator-written metadata and reaches GraphQL clients only;
            /// the other front doors keep their own refusal text. A host
            /// <c>IDatabaseErrorMapper</c> that answers the violation wins. Model load refuses an
            /// entry without <c>=</c> or a sentence, an unknown column, and a constraint listed
            /// twice, on one table or on two.</para>
            /// </summary>
            public const string ConstraintMessages = "constraint-messages";

            /// <summary>
            /// Table-level error codes for this table's unique constraints, so a client can tell
            /// "this slot is taken" from any other conflict. Entries are separated by <c>|</c>, each
            /// <c>constraint_name -&gt; code</c>. Example:
            /// <c>public.bookings { db-refusal-constraint: bookings_slot_unique -&gt; slot_taken }</c>
            /// A write that unique constraint refuses answers <c>extensions.code</c> with the code
            /// instead of <c>CONFLICT</c>; its sentence comes from <c>constraint-messages</c>. On
            /// SQLite the name is the unique index's. GraphQL clients see it; the other front doors
            /// keep their own answer. Model load refuses an entry of another shape, a constraint
            /// listed twice, and a code that is one of BifrostQL's own.
            /// </summary>
            public const string DbRefusalConstraint = "db-refusal-constraint";

            /// <summary>HTML5 input type override.</summary>
            public const string InputType = "input-type";

            /// <summary>Whether the field is required.</summary>
            public const string Required = "required";

            /// <summary>
            /// Opt-out switch for server-side validation enforcement. Validation runs
            /// by default on Insert/Update; set this to off/false/disabled/none/no/0
            /// (at the table or column level) to turn it off. Legacy enable values
            /// (true/enabled/server) are honoured as no-ops since validation is on.
            /// </summary>
            public const string Server = "server-validation";

            /// <summary>Comma-separated server validation provider names.</summary>
            public const string Plugin = "validation-plugin";
        }

        /// <summary>
        /// Metadata keys for virtual computed GraphQL columns.
        /// </summary>
        public static class Computed
        {
            /// <summary>
            /// Table-level SQL computed columns. Format:
            /// <c>name:GraphQlType:{column} + {other}; other:String:{first} || ' ' || {last}</c>.
            /// In versions after NuGet <c>0.4.1326</c>, a <c>;</c> inside a <c>'...'</c> text literal is part
            /// of the literal, and an entry of another shape, or a literal that never closes, fails
            /// model load.
            /// </summary>
            public const string Sql = "computed-sql";

            /// <summary>
            /// Table-level provider computed columns. Format:
            /// <c>name:GraphQlType:provider:depends=id,email</c>; the <c>depends</c> part is optional,
            /// and <c>;</c> separates entries. In versions after NuGet <c>0.4.1326</c>, an entry of another
            /// shape fails model load.
            /// </summary>
            public const string Provider = "computed-plugin";

            /// <summary>
            /// Table-level structured-expression computed columns — the safe successor to the
            /// deprecated raw-SQL <see cref="Sql"/> kind. Format:
            /// <c>name:GraphQlType:expr</c> where <c>expr</c> is a small, parameterizing
            /// grammar: column references (bare identifiers, resolved as dependencies), string
            /// literals (<c>'...'</c>), numeric literals, allow-listed function calls
            /// (<c>UPPER(x)</c>, <c>COALESCE(a, b)</c>, …), and <c>||</c> concatenation.
            /// Lowered to parameterized, dialect-specific SQL — no verbatim-SQL path, no
            /// lexical blocklist. <c>;</c> separates entries, and a quote inside a string literal is
            /// written <c>''</c>. In versions after NuGet <c>0.4.1326</c>, a <c>;</c> inside a string literal
            /// is part of it, and an entry of another shape, a literal that never closes, or a function
            /// called with the wrong number of arguments fails model load.
            /// </summary>
            public const string Expression = "computed-expr";
        }

        /// <summary>
        /// Metadata keys for enum configuration.
        /// </summary>
        public static class Enum
        {
            /// <summary>
            /// Table metadata: marks a lookup table as a GraphQL enum source. Value is
            /// <c>true</c> (auto-detect the value column), <c>code</c> (explicit value
            /// column) or <c>code:label</c> (value and label columns).
            /// </summary>
            public const string Table = "enum";

            /// <summary>
            /// Comma-separated list of the values a column accepts. A write of any other
            /// value is refused (<c>&lt;field&gt; must be one of: a, b.</c>) unless
            /// <c>server-validation</c> is off; <c>null</c> on a nullable column is allowed.
            /// <c>_dbSchema</c> publishes the same list as <c>enumValues</c>. A native enum column
            /// (a PostgreSQL enum type, a MySQL <c>ENUM</c>) publishes and enforces its own values
            /// without this key; set it to offer fewer of them.
            /// </summary>
            public const string Values = "enum-values";

            /// <summary>
            /// Comma-separated display labels for the <c>enum-values</c> of the same rule, one per
            /// value in the same order (<c>enum-values: open, closed; enum-labels: Open, Closed</c>).
            /// On a native enum column they label its own values, in declared order. <c>_dbSchema</c>
            /// publishes them as <c>enumLabels</c>. Model load refuses labels with no values to
            /// label, or a label count that differs from the value count.
            /// </summary>
            public const string Labels = "enum-labels";

            /// <summary>Column metadata: forces the column to render as a lookup-table enum, e.g. "enum-ref: dbo.status".</summary>
            public const string Ref = "enum-ref";
        }

        /// <summary>
        /// Metadata keys for auto-population.
        /// </summary>
        public static class AutoPopulate
        {
            /// <summary>
            /// Column-level marker tagging a column for auto-population by an audit
            /// or system module. The value names the populator (e.g. "created-on",
            /// "updated-by"). When set, the field is excluded from form rendering
            /// and treated as read-only.
            /// </summary>
            public const string Marker = "populate";

            /// <summary>Auto-populate with current timestamp.</summary>
            public const string Timestamp = "timestamp";

            /// <summary>Auto-populate with current user.</summary>
            public const string User = "user";

            /// <summary>Auto-populate with UUID/GUID.</summary>
            public const string Guid = "guid";

            // --- Recognized values of the <see cref="Marker"/> ("populate") key,
            // consumed by AuditMutationTransformer. A populate value outside this
            // set (e.g. "created_on" with an underscore) silently never stamps, so
            // ModelConfigValidator rejects unknown values using this set.

            /// <summary>Stamp the server UTC timestamp on INSERT only.</summary>
            public const string CreatedOn = "created-on";

            /// <summary>Stamp the audit user on INSERT only.</summary>
            public const string CreatedBy = "created-by";

            /// <summary>Stamp the server UTC timestamp on INSERT and UPDATE.</summary>
            public const string UpdatedOn = "updated-on";

            /// <summary>Stamp the audit user on INSERT and UPDATE.</summary>
            public const string UpdatedBy = "updated-by";

            /// <summary>Stamp the server UTC timestamp on DELETE only.</summary>
            public const string DeletedOn = "deleted-on";

            /// <summary>Stamp the audit user on DELETE only.</summary>
            public const string DeletedBy = "deleted-by";

            /// <summary>
            /// The complete set of recognized audit populator values for the
            /// <see cref="Marker"/> key. Used by ModelConfigValidator to fail fast on
            /// a typo'd populator value (which would otherwise silently never stamp).
            /// </summary>
            public static readonly IReadOnlySet<string> KnownPopulators =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    CreatedOn, CreatedBy, UpdatedOn, UpdatedBy, DeletedOn, DeletedBy,
                };

            /// <summary>
            /// The host's own mutation transformer stamps the column. Not an audit populator:
            /// the audit module leaves the column alone. Like an audit populator it makes a
            /// <c>NOT NULL</c> column optional in its table's insert input, and a write that
            /// reaches the database without a value fails on the constraint.
            /// </summary>
            public const string Host = "host";

            /// <summary>
            /// True when the server stamps a column carrying this <see cref="Marker"/> value:
            /// an audit populator (<see cref="KnownPopulators"/>) or <see cref="Host"/>. The one
            /// rule for "the client need not send it" (insert input) and for the accepted values
            /// (ModelConfigValidator).
            /// </summary>
            public static bool IsServerStamped(string? value)
                => value is not null
                   && (KnownPopulators.Contains(value) || string.Equals(value, Host, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Metadata keys for audit-column population by <c>AuditMutationTransformer</c>.
        /// </summary>
        public static class Audit
        {
            /// <summary>Accepted by model load but has no effect: nothing in BifrostQL reads it. Audit columns are stamped through <c>populate</c>; change history is configured with <c>history</c>.</summary>
            public const string Table = "audit-table";

            /// <summary>
            /// Retired name of <see cref="UserKey"/>. Never read; model load refuses it and names the rename.
            /// </summary>
            public const string LegacyUserKey = "audit-user-key";

            /// <summary>
            /// Model-level metadata key naming the user-context claim used to
            /// populate created-by / updated-by / deleted-by columns.
            /// </summary>
            public const string UserKey = "user-audit-key";
        }

        /// <summary>
        /// Metadata keys used by the tenancy and automatic-filter modules.
        /// </summary>
        public static class Security
        {
            /// <summary>Table-level column used for tenant isolation.</summary>
            public const string TenantFilter = "tenant-filter";

            /// <summary>Model-level user-context key for resolving tenant IDs.</summary>
            public const string TenantContextKey = "tenant-context-key";

            /// <summary>
            /// Table-level row scope from the caller's claims: comma-separated <c>column:claim</c>
            /// mappings, ANDed, in <c>|</c>-separated alternatives that are ORed
            /// (<c>person_id:visible_person_ids | project_id:managed_project_ids</c>). Reads see only
            /// rows that satisfy an alternative; inserts, updates and deletes are held to the same
            /// scope. A missing or null claim in any alternative refuses the request; an empty array
            /// claim matches nothing. An alternative opened by <c>insert-only</c>
            /// (<c>project_id:report_project_ids | insert-only created_by:person_id</c>) admits an
            /// insert and nothing else: reads, updates and deletes use the other alternatives. It
            /// needs a <see cref="Policy.WriteScope"/> on the table, which judges the parent the new row
            /// names; model load refuses it without one. In versions after NuGet <c>0.4.1326</c>, a
            /// table's <c>&lt;table&gt;History</c> field follows the same scope when its history table
            /// carries the filter's columns.
            /// <para>Parsed by <c>AutoFilterTransformer.ParseAlternatives</c> (model load, reads,
            /// writes and claim-key collection).</para>
            /// </summary>
            public const string AutoFilter = "auto-filter";

            /// <summary>Model-level role name that bypasses auto filters.</summary>
            public const string AutoFilterBypassRole = "auto-filter-bypass-role";

            /// <summary>
            /// Model-level schema-qualified name of a SQL table function (e.g.
            /// <c>public.sign_in_context</c>) that supplies the signed-in caller's user context.
            /// BifrostQL calls it with <c>(user_id, email)</c> each time it builds an identity, passing
            /// the email only when the provider has not marked it unverified. Each column of its single
            /// row becomes a user-context key, <c>tenant_id</c> included; a <c>roles</c> or
            /// <c>permissions</c> column is added to the caller's own. No row refuses the caller, and a
            /// failing call refuses it too. A column named after an identity key (<c>user_id</c>,
            /// <c>id</c>, <c>sub</c>, <c>email</c>, …) refuses every caller. PostgreSQL and SQL Server
            /// only: model load refuses the key on SQLite and MySQL.
            /// <para>Parsed by <c>UserContextFunctionConfig.Parse</c> (model load and every call);
            /// invoked by the default <c>IBifrostAuthContextFactory</c> before the grant resolver.</para>
            /// </summary>
            public const string UserContextFunction = "user-context-function";

            /// <summary>
            /// Model-level ordered list of extra arguments passed to the <c>user-context-function</c>
            /// after its two fixed ones (user id, verified email), e.g.
            /// <c>cookie:five_account, header:X-Five-Account, claim:amr</c>. Each entry is
            /// <c>cookie:&lt;name&gt;</c> (a request cookie), <c>header:&lt;name&gt;</c> (a request header) or
            /// <c>claim:&lt;type&gt;</c> (a claim of the signed-in identity). Each arrives as a bound
            /// <c>text</c> parameter: a missing value is NULL, a claim with several values (repeated,
            /// or a JSON array) is its values joined with single spaces, a JSON object claim is its
            /// keys joined with spaces, and a value longer than 256 characters is NULL. Cookies and
            /// headers are read only on HTTP front doors; gRPC, MCP and the raw wire logins pass NULL.
            /// The values are what the caller sent: the function decides what they may select, never
            /// the client.
            /// <para>Parsed by <c>UserContextFunctionConfig.Parse</c>. Model load refuses an unknown
            /// source kind, the key without <c>user-context-function</c>, and (on PostgreSQL) a function
            /// whose parameter count does not match.</para>
            /// </summary>
            public const string UserContextFunctionArgs = "user-context-function-args";

            /// <summary>
            /// Table- or view-level string column that holds a link's secret value. A caller with no
            /// sign-in may read rows of the object when, and only when, the request's filter has an
            /// <c>_eq</c> on this column with a value of at least 32 characters (other column
            /// predicates may be ANDed); the value must match the stored one exactly. Only the
            /// object's own columns can be selected: no joins, aggregates, writes or other objects.
            /// No tenant filter, auto-filter or policy applies to such a read, so model load refuses
            /// the key on an object that carries <c>tenant-filter</c> or <c>auto-filter</c> and on a
            /// column that is not a string. A signed-in caller reads the object only through a
            /// <c>policy-actions</c> of its own that lists <c>read</c>; an object without one is
            /// refused to every signed-in caller, the admin role included.
            /// <para>Parsed by <c>LinkRead.ColumnFor</c> (model load and every read); enforced in
            /// <c>FilterTransformersWrap.GetCombinedFilter</c>, the read funnel every surface shares.</para>
            /// </summary>
            public const string LinkRead = "link-read";

            /// <summary>
            /// Model-level comma-separated path prefixes (<c>/i/, /e/</c>) the login gate lets
            /// through without sign-in for a <c>GET</c> or <c>HEAD</c>, so a hosted single-page app
            /// can serve its shell to someone who opened a link. Each prefix starts and ends with
            /// <c>/</c>; <c>/</c> alone is refused, and in versions after NuGet <c>0.4.1326</c> so is a prefix
            /// that is the GraphQL endpoint's path or lies under it. A prefix above the endpoint or the playground is accepted and never
            /// opens either of them. Responses under a prefix carry <c>Cache-Control: no-store</c> and
            /// <c>Referrer-Policy: no-referrer</c>.
            /// <para>Parsed by <c>LinkRead.ParsePaths</c> (model load and the login gate); the endpoint's
            /// own path is refused by the endpoint's load, the login gate skips the playground.</para>
            /// </summary>
            public const string LinkPaths = "link-paths";
        }

        /// <summary>
        /// Model-level keys for application-declared server operations
        /// (<c>IBifrostOperation</c>): which ones an endpoint exposes, who may call them,
        /// and whether a caller must carry a tenant claim.
        ///   ":root { operations: priceLine[estimator,manager], importLines[estimator] }"
        ///   ":root { operations-tenant: required }"
        /// </summary>
        public static class Operations
        {
            /// <summary>
            /// Comma-separated operation names this endpoint exposes, each with an optional
            /// <c>[grant,list]</c> bracket (the <c>policy-actions</c> grammar). A registered
            /// operation that is not listed is not in the schema.
            /// </summary>
            public const string Exposed = "operations";

            /// <summary>
            /// <see cref="TenantRequired"/> or <see cref="TenantOptional"/>. Absent: required when
            /// any table declares <c>tenant-filter</c>, optional otherwise.
            /// </summary>
            public const string Tenant = "operations-tenant";

            public const string TenantRequired = "required";
            public const string TenantOptional = "optional";
        }

        /// <summary>
        /// Metadata keys for the server-side authorization policy engine.
        /// Configured at the table level, mirroring the tenant-filter convention:
        ///   "dbo.orders { policy-actions: read,update }"
        ///   "dbo.employees { policy-read-deny: ssn,salary }"
        /// </summary>
        public static class Policy
        {
            /// <summary>
            /// Makes a table with no other policy key deny every action: <c>deny</c> refuses read,
            /// create, update and delete to every caller except the holder of
            /// <see cref="AdminRole"/>; <c>allow</c> (the default when absent) leaves such a table
            /// unrestricted.
            /// <para>
            /// Accepted at <c>:root</c> and on a table, matched case-insensitively. At <c>:root</c>
            /// any value other than <c>allow</c> or <c>deny</c> refuses model load, and a root
            /// <c>deny</c> is copied onto every table at model load, overwriting the table's own
            /// value, so a table cannot opt back out with <c>allow</c>. On a table the value is not
            /// validated: anything other than <c>deny</c> behaves as <c>allow</c>. The key has no
            /// effect on a table that carries another policy key (<see cref="Actions"/>,
            /// <see cref="ReadDeny"/>, <see cref="RowScope"/>, ...); that table's own keys decide.
            /// Read by <c>PolicyConfigCollector.FromTable</c>.
            /// </para>
            /// </summary>
            public const string Default = "policy-default";

            /// <summary>
            /// Table-level comma-separated list of the actions callers may perform: <c>read</c>,
            /// <c>create</c>, <c>update</c>, <c>delete</c> (case-insensitive). An action may carry a
            /// bracketed grant list, as in <c>read,delete[projects.manage,invoices.manage]</c>; the
            /// caller must then hold one of the listed grants. An unknown action, an empty bracket
            /// (<c>delete[]</c>) or a malformed bracket refuses model load.
            /// <para>
            /// Parsed by <c>PolicyConfigCollector</c>. A typo is refused because dropping it could
            /// leave the table with no policy at all, which reads as unrestricted.
            /// </para>
            /// </summary>
            public const string Actions = "policy-actions";

            /// <summary>
            /// Table-level comma-separated list of columns that may not be read.
            /// </summary>
            public const string ReadDeny = "policy-read-deny";

            /// <summary>
            /// Optional table-level comma-separated list of role names the
            /// <see cref="ReadDeny"/> column list applies to. When present, the
            /// read-deny columns are blocked only for a caller holding one of
            /// these roles; every other non-admin caller may read them. When
            /// absent, the read-deny columns are blocked for every non-admin
            /// caller (the original unconditional behavior). Mirrors
            /// <see cref="RowScopeRoles"/>: it role-qualifies a restriction so a
            /// finance field can be hidden from officer/member while remaining
            /// readable by finance_manager.
            /// </summary>
            public const string ReadDenyRoles = "policy-read-deny-roles";

            /// <summary>
            /// Table-level comma-separated list of columns that may not be written.
            /// </summary>
            public const string WriteDeny = "policy-write-deny";

            /// <summary>
            /// Optional table-level comma-separated list of role names the
            /// <see cref="WriteDeny"/> column list applies to. When present, the
            /// write-deny columns are blocked only for a caller holding one of
            /// these roles; every other non-admin caller may write them. When
            /// absent, the write-deny columns are blocked for every non-admin
            /// caller. Mirrors <see cref="ReadDenyRoles"/>.
            /// </summary>
            public const string WriteDenyRoles = "policy-write-deny-roles";

            /// <summary>
            /// Column-level comma-separated list of grants, any one of which a
            /// caller must hold to write the column. Configured via column
            /// selectors, mirroring the audit <c>populate</c> rules:
            ///   "public.users.cost_rate { write-requires: team.manage }"
            ///   "public.*.cost_rate { write-requires: team.manage }"
            /// Presence-keyed: an update that does not send the column is
            /// unaffected; sending it — even with the currently stored value —
            /// is a write. Never applies to DELETE (a delete carries no
            /// writable columns).
            /// </summary>
            public const string WriteRequires = "write-requires";

            /// <summary>
            /// Column-level sentence a caller is told when a write is refused only because they
            /// hold none of the column's <see cref="WriteRequires"/> grants, in place of the generic
            /// column-write denial. The code stays <c>ACCESS_DENIED</c> and nothing is written. A
            /// write also refused for another column without this same sentence, or for this
            /// column's deny list or <see cref="WritableValues"/>, keeps the generic sentence. Example:
            ///   "public.people.profile_id { write-requires: people.permissions; write-requires-message: You can't assign profiles. }"
            /// <para>Model load refuses it on a column without <see cref="WriteRequires"/> and an
            /// empty sentence.</para>
            /// </summary>
            public const string WriteRequiresMessage = "write-requires-message";

            /// <summary>Column-level comma-separated literal values permitted on write.</summary>
            public const string WritableValues = "writable-values";

            /// <summary>
            /// Column-level comma-separated list of grants, any one of which a
            /// caller must hold to READ the column. Configured via column
            /// selectors, mirroring <see cref="WriteRequires"/>:
            ///   "public.members.cost_rate { read-requires: rates.view_cost }"
            /// A caller holding none of the listed grants gets the column MASKED
            /// to null in selections (the default deny mode); the column is still
            /// refused as a filter, sort, or aggregate input.
            /// </summary>
            public const string ReadRequires = "read-requires";

            /// <summary>
            /// How a read-denied column is enforced: <c>null</c> (mask the value
            /// to null in selections) or <c>refuse</c> (reject the query). Valid
            /// on a column selector or on the table (the column value wins).
            /// Default: <c>null</c> for <see cref="ReadRequires"/>-gated columns,
            /// <c>refuse</c> for <see cref="ReadDeny"/> columns (shipped
            /// behaviour). Masked columns are refused as filter/sort/aggregate
            /// inputs under either mode.
            /// </summary>
            public const string DenyMode = "deny-mode";

            /// <summary>
            /// Table-level row filter of the form <c>column = {context-key}</c>, e.g.
            /// <c>owner_id = {user_id}</c>: a non-admin caller reads, updates and deletes only rows
            /// whose column equals that key's value in their user context. Any other form, or a
            /// column that is not on the table, refuses model load. A request from a caller whose
            /// user context has no value for the key is refused.
            /// <para>
            /// Equality is the only operator. Compiled by <c>RowScopeCompiler</c> and ANDed with the
            /// tenant filter: on reads by <c>PolicyFilterTransformer</c>, on update and delete by
            /// <c>PolicyMutationTransformer</c>. Inserts are not narrowed. <see cref="RowScopeRoles"/>
            /// and <see cref="RowScopeExempt"/> limit which callers it applies to. Cannot be combined
            /// with <c>history</c> on the same table (model load refuses it).
            /// </para>
            /// </summary>
            public const string RowScope = "policy-row-scope";

            /// <summary>
            /// Optional table-level comma-separated list of role names the
            /// <see cref="RowScope"/> expression applies to. When present, the
            /// row-scope filter narrows only callers holding one of these roles;
            /// every other non-admin caller is left unscoped (still subject to
            /// the tenant filter and the action grants). When absent, the
            /// row-scope filter narrows every non-admin caller. A caller holding a
            /// <c>policy-row-scope-exempt</c> grant is never narrowed, whether or not
            /// this list is set.
            /// </summary>
            public const string RowScopeRoles = "policy-row-scope-roles";

            /// <summary>
            /// Optional table-level comma-separated list of grants that bypass the
            /// <c>policy-row-scope</c> expression. It is checked before
            /// <c>policy-row-scope-roles</c>, so an exempt caller is never narrowed.
            /// </summary>
            public const string RowScopeExempt = "policy-row-scope-exempt";

            /// <summary>
            /// Table-level rule for which rows a non-admin caller may insert, update and delete.
            /// Reads are not affected. One or more terms joined with <c>|</c>; a row is in scope when
            /// any term holds. A term is <c>column = {key}</c> (the row's column equals the
            /// user-context key's value, or is one of its values when the key holds an array) or
            /// <c>column in schema.table(member_col: filter_col = {key}[, flag_col])</c> (the row's
            /// column is one of the <c>member_col</c> values of the membership table's rows whose
            /// <c>filter_col</c> equals the key, and whose boolean <c>flag_col</c> is true when one is
            /// named). For example
            /// <c>person_id = {person_id} | project_id in public.project_people(project_id: person_id = {person_id}, manages)</c>.
            /// <para>
            /// The check runs as SQL inside the write's transaction, so membership rows written
            /// earlier in the same <c>_batch</c>, save or server operation count. An insert checks
            /// the new row, a delete the stored row, and an update both: the caller may only touch
            /// rows in scope and may not move a row out of it. A row outside the scope is refused
            /// with <c>ACCESS_DENIED</c> and the whole write rolls back; an update or delete of a key
            /// that matches no row stays a zero-row no-op. A key missing from the user context
            /// refuses the write with <c>ACCESS_DENIED</c>; an empty array key matches nothing. The
            /// model admin role and <see cref="WriteScopeExempt"/> grants bypass it. A malformed
            /// term, or a table or column the model does not have, refuses model load. Filtered
            /// (set-based) updates are refused on the table, and its batches take the per-row path.
            /// </para>
            /// </summary>
            public const string WriteScope = "policy-write-scope";

            /// <summary>
            /// Optional table-level comma-separated list of grants (roles or permissions) whose
            /// holders bypass <see cref="WriteScope"/> on that table, like the model admin role.
            /// </summary>
            public const string WriteScopeExempt = "policy-write-scope-exempt";

            /// <summary>
            /// Table-level sentence a caller is told when a write is refused only because the row is
            /// outside their <c>auto-filter</c> or <see cref="WriteScope"/> on that table, in place of
            /// "The write is outside the caller's auto-filter scope." and "The write is outside the
            /// caller's write scope.". The code stays <c>ACCESS_DENIED</c> and nothing is written. Say
            /// whose rows the caller may write and what to do otherwise. Every other refusal (a policy
            /// action, a column grant, <c>policy-self-deny</c>, a claim missing from the caller's
            /// context) keeps its own sentence, and which writes are refused does not change. Wrap a
            /// sentence that holds a <c>;</c> in backticks. Example:
            ///   "public.expenses { write-scope-message: `You can't change this expense. You can change your own expenses; ask an Administrator for anyone else's.` }"
            /// <para>Model load refuses an empty sentence and one on a table with neither
            /// <c>auto-filter</c> nor <see cref="WriteScope"/>.</para>
            /// </summary>
            public const string WriteScopeMessage = "write-scope-message";

            /// <summary>
            /// Table-level condition the STORED row must meet for an update or delete to touch it,
            /// such as "protected rows are never changed" or "locked time stays as it is". Terms
            /// are joined by <c>and</c>, each <c>column = literal</c>, <c>column &lt;&gt; literal</c>,
            /// <c>column is null</c> or <c>column is not null</c>; a literal is a number,
            /// <c>true</c>, <c>false</c> or text in single quotes. Example:
            /// <c>public.invoice_item_types { policy-write-when: is_protected = false; policy-write-when-code: protected_item_type; policy-write-when-actions: update,delete }</c>
            /// <para>
            /// A write that names a row failing the condition is refused with
            /// <c>extensions.code</c> set to <see cref="WriteWhenCode"/> and the message "This
            /// record can no longer be changed this way."; a <c>_batch</c> or save rolls back
            /// whole. The row is read under the update lock in the write's transaction, so a
            /// concurrent change to it is seen. The row as the write would leave it is not judged:
            /// an update may set the column that closes the row. A comparison with a NULL column is
            /// not true, so such a row is refused. Reads and inserts are unaffected.
            /// </para>
            /// <para>
            /// It is a rule about the row, not the caller: the admin role does not bypass it. A row
            /// the caller cannot reach (another tenant's, one outside a row or write scope) answers
            /// as it did without the key, never with the code. The row's <c>_can</c> field reports
            /// it. Filtered (set-based) updates are refused on the table, and its batches take the
            /// per-row path. A malformed term, an unknown column or a value the column cannot hold
            /// refuses model load. Unlike the other <c>policy-*</c> keys it does not make the table
            /// policy-governed.
            /// </para>
            /// </summary>
            public const string WriteWhen = "policy-write-when";

            /// <summary>
            /// The error code a write refused by <see cref="WriteWhen"/> answers with, as
            /// <c>extensions.code</c>. Required with it. Letters, digits and <c>_</c>, starting with
            /// a letter, at most 64 characters; one of BifrostQL's own codes (<c>CONFLICT</c>,
            /// <c>ACCESS_DENIED</c>, ...) refuses model load. GraphQL clients see it; the other
            /// front doors answer the refusal with their own generic failure.
            /// </summary>
            public const string WriteWhenCode = "policy-write-when-code";

            /// <summary>
            /// The writes <see cref="WriteWhen"/> judges: <c>update</c>, <c>delete</c> or both,
            /// comma-separated. Absent means both. A soft delete is a delete.
            /// </summary>
            public const string WriteWhenActions = "policy-write-when-actions";

            /// <summary>
            /// Column-level condition the row a foreign key REFERENCES must meet for a write to
            /// make the reference, such as "time goes only on a live task". Terms as for
            /// <see cref="WriteWhen"/>, over the parent table's columns. Example:
            /// <c>public.project_tasks.task_id { fk-requires: archived = false; fk-requires-code: task_not_live }</c>
            /// <para>
            /// Judged on every insert that makes the reference and on an update that names a column
            /// of the foreign key; an update that leaves the reference alone may keep a parent that
            /// has since closed. A parent table with <c>soft-delete</c> must also not be deleted.
            /// The parent is read in the write's transaction under the reference lock, so a
            /// concurrent change to it is either seen or waits. A refusal answers
            /// <c>extensions.code</c> <see cref="FkRequiresCode"/> with "A referenced row can no
            /// longer be used."; a <c>_batch</c> or save rolls back whole.
            /// </para>
            /// <para>
            /// A parent of another tenant, or a missing one, still answers the tenant check's own
            /// message. Where the parent has no <c>tenant-filter</c>, a missing parent fails the
            /// condition. The admin role does not bypass it. The column must be part of exactly one
            /// database foreign key; anything the parent table cannot answer refuses model load.
            /// </para>
            /// </summary>
            public const string FkRequires = "fk-requires";

            /// <summary>
            /// The error code a write refused by <see cref="FkRequires"/> answers with, on the same
            /// column. Required with it; the same form as <see cref="WriteWhenCode"/>.
            /// </summary>
            public const string FkRequiresCode = "fk-requires-code";

            /// <summary>
            /// Model-level (<c>:root</c>) comma-separated list of grant names (roles or
            /// permissions) to add to the <c>_policyGrants</c> catalogue: grants your database
            /// or server code checks (a row-level security policy, a view, a server operation)
            /// that no policy key names, so a profile editor can still offer them. Example:
            /// <c>:root { policy-extra-grants: reports.export, billing.refund }</c>. It grants
            /// nothing and gates nothing. Model load refuses a list with no grant name.
            /// </summary>
            public const string ExtraGrants = "policy-extra-grants";

            /// <summary>
            /// Table-level comma-separated list of columns a caller may not change on their own
            /// row: an update that writes any listed column on a row whose <see cref="SelfColumn"/>
            /// equals the caller's <c>user_id</c> is refused with an access-denied error. A row whose
            /// <see cref="SelfColumn"/> is null is no one's own row. An update that sets the
            /// <see cref="SelfColumn"/> itself to the caller's <c>user_id</c> is refused too, so a
            /// caller cannot take over a row whose listed columns they just changed. An insert whose
            /// stored <see cref="SelfColumn"/> is the caller's <c>user_id</c> (sent by the client, or
            /// filled by the server, a default or a trigger) is refused when it writes any listed
            /// column or leaves one to a non-NULL default, so a caller cannot delete their own row
            /// and insert it again with new values.
            /// <para>
            /// Example: <c>"dbo.users { policy-actions: read,update; policy-self-deny: role_id; policy-self-column: id }"</c>.
            /// Applies to update and insert (delete is unaffected), to every caller including
            /// the <see cref="AdminRole"/> holder, and even when the caller holds a
            /// <see cref="WriteRequires"/> grant on the column. A caller whose user context has no
            /// <c>user_id</c> is refused with an access-denied error on an update; on an insert no row
            /// can be theirs, so the insert rule does not apply. Absent means no self rule.
            /// Every listed name must be a column on the table, or model load is refused. Like any
            /// policy key it makes the table policy-governed, so without <see cref="Actions"/> every
            /// non-admin caller is denied every action. Read by <c>PolicyConfigCollector</c>; bound by
            /// <c>PolicyMutationTransformer</c>, enforced after the transformer chain by
            /// <c>SelfDenyGuard</c> (an insert re-reads its row by key after the statement, and one whose
            /// key cannot be read back is refused), and reported in the row's <c>_can.update</c> from
            /// the same SQL: false on the caller's own row only when the listed columns (with the self
            /// column) are every column the caller could otherwise write there.
            /// </para>
            /// </summary>
            public const string SelfDeny = "policy-self-deny";

            /// <summary>
            /// Table-level name of the column holding the row owner's user id, compared with the
            /// caller's <c>user_id</c> by <see cref="SelfDeny"/>; defaults to a column named
            /// <c>user_id</c>.
            /// <para>
            /// Has no effect unless <see cref="SelfDeny"/> is set on the same table. When it is, the
            /// named column (or <c>user_id</c> when this key is absent) must exist on the table, or
            /// model load is refused. The caller's id always comes from the <c>user_id</c> user-context
            /// key and is coerced to the column's type.
            /// </para>
            /// </summary>
            public const string SelfColumn = "policy-self-column";

            /// <summary>
            /// Model-level (<c>:root</c>) name of the role that bypasses policy grants. Absent
            /// means no role does: a claim spelled <c>admin</c> is an ordinary grant unless the
            /// model names it here. Declare it on <c>:root</c> only: a table-level value that
            /// differs from the <c>:root</c> value refuses model load.
            /// <para>
            /// Model load copies the <c>:root</c> value onto every table that has none, which is why
            /// the table scope accepts the key; <c>ModelConfigValidator</c> then requires every
            /// table's value to equal the root's.
            /// </para>
            /// </summary>
            public const string AdminRole = "policy-admin-role";
        }

        /// <summary>
        /// Metadata keys for table-level state-machine configuration.
        /// </summary>
        public static class StateMachine
        {
            /// <summary>Table-level column that stores the entity state.</summary>
            public const string StateColumn = "state-column";

            /// <summary>
            /// The state a new row must start in; it must be one of <see cref="States"/>. An insert
            /// that supplies the state column with any other value is refused. An insert that omits
            /// the state column is not checked and no state is assigned, so give the column a
            /// database default equal to this value.
            /// <para>Enforced by <c>StateMachineMutationTransformer</c>.</para>
            /// </summary>
            public const string InitialState = "initial-state";

            /// <summary>Comma-separated list of valid state names.</summary>
            public const string States = "states";

            /// <summary>
            /// Semicolon- or pipe-separated transition list. Format:
            /// <c>from-&gt;to[grant1,grant2]@event</c>. Grants and event are optional. A bracketed
            /// grant is a role or a permission, a permission from the host's grant resolver
            /// included, the same rule as a <c>policy-actions</c> bracket.
            /// </summary>
            public const string Transitions = "transitions";

            /// <summary>
            /// Comma-separated <c>from-&gt;to:column</c> rules: a caller the row's <c>column</c>
            /// names may not take that transition, the "approver is not the author" rule. The
            /// column is either a <c>populate: created-by</c> column (the caller's audit actor,
            /// <c>user-audit-key</c>, equals it) or a <see cref="TransitionActors"/> column recording
            /// the transition's from state (the caller is one of the actors it lists). A transition
            /// may be listed once per column, and every listed column must clear the caller. The
            /// transition must be declared in <see cref="Transitions"/>; an unknown author, an
            /// unrecorded or empty record, and an unknown caller are refused. The row's
            /// <c>_availableTransitions</c> leaves out a transition the rule would refuse.
            /// </summary>
            public const string TransitionNotBy = "transition-not-by";

            /// <summary>
            /// Table-level sentences for <see cref="TransitionNotBy"/> refusals, entries separated
            /// by <c>|</c>, each <c>from-&gt;to = Sentence.</c> When a caller is refused that
            /// transition because a listed column names them, the error answers the sentence
            /// instead of "State transition is not permitted.". Every other transition refusal, an
            /// unknown author or caller included, keeps the generic sentence. Example:
            /// <c>transition-not-by-messages: submitted-&gt;approved = You submitted this week, so another approver has to approve it.</c>
            /// <para>Model load refuses an entry without <c>=</c> or a sentence, a transition with
            /// no <see cref="TransitionNotBy"/> rule, and a transition listed twice.</para>
            /// </summary>
            public const string TransitionNotByMessages = "transition-not-by-messages";

            /// <summary>
            /// Table-level comma-separated <c>state:column</c> entries: BifrostQL keeps in
            /// <c>column</c> a JSON array of the audit actors (<c>user-audit-key</c>) who moved the
            /// row into <c>state</c>, for <see cref="TransitionNotBy"/> to name. In the write's own
            /// transaction, an insert into the state records <c>[caller]</c> and an insert into any
            /// other state <c>[]</c>; an update into the state adds the caller to the list; every
            /// other write keeps it. A null record stays null (the earlier entrants are unknown),
            /// and a move into the state by a caller with no audit actor sets it null. A client
            /// value for the column is dropped on every write, the admin role's included.
            /// Example: <c>transition-actors: submitted:submitted_by</c>.
            /// <para>Model load refuses an undeclared state, a missing column, a column that is not
            /// nullable or has a database default, a key, state or populate-stamped column, a
            /// column listed twice, and a model without <c>user-audit-key</c>.</para>
            /// </summary>
            public const string TransitionActors = "transition-actors";

            /// <summary>
            /// When a transition's audit row is written, on a table or on <c>:root</c> as the
            /// default for every state-machine table (the table's value wins).
            /// <c>in-transaction</c> writes it with the transition, after the UPDATE changed the
            /// row and on the same connection and transaction: they commit together, and an audit
            /// row that cannot be written rolls the transition back. <c>after-commit</c>, the
            /// default, writes it once the transition has committed, where a failure loses the row.
            /// <para>With <c>in-transaction</c> the row is written by BifrostQL itself, so no
            /// policy, tenant filter or <c>populate</c> column of the audit table applies to it.</para>
            /// <para>Model load refuses another value, and <c>in-transaction</c> when the audit
            /// table or a listed column is missing.</para>
            /// </summary>
            public const string Audit = "state-audit";

            /// <summary>
            /// The table <c>state-audit: in-transaction</c> writes to, <c>schema.table</c> or a bare
            /// name; <c>audit_log</c> when absent. On a table or on <c>:root</c>. It may be a table
            /// with <c>visibility: hidden</c>. Model load refuses the key where the audit row is
            /// written after commit, which always writes to <c>audit_log</c>.
            /// In versions after NuGet <c>0.4.1326</c>, the table is not served to API callers until a base
            /// rule names it without a wildcard and lists <c>read</c> or <c>create</c> in <c>policy-actions</c>; updates and deletes stay
            /// refused. The same holds for <c>audit_log</c> where a table has a <c>state-column</c>.
            /// </summary>
            public const string AuditTable = "state-audit-table";

            /// <summary>
            /// The audit row's columns for <c>state-audit: in-transaction</c>, a comma-separated
            /// <c>field=column</c> list on a table or on <c>:root</c>. It replaces the default list,
            /// <c>action=action, entity=entity_type, entity-id=entity_id, actor=actor_user_id,
            /// tenant=tenant_id, event=summary, at=created_at</c>. Fields: <c>action</c>
            /// (<c>schema.table.from-&gt;to</c>), <c>entity</c> (<c>schema.table</c>), <c>entity-id</c>
            /// (the primary key as a JSON object), <c>actor</c> (the caller's user id), <c>tenant</c>
            /// (the caller's tenant, null without one), <c>from</c>, <c>to</c>, <c>event</c> (the
            /// transition's <c>@event</c>, else <c>StateTransitioned</c>), <c>at</c> (UTC) and
            /// <c>reason</c>.
            /// <para><c>reason</c> adds a <c>_transitionReason: String</c> argument to the table's
            /// mutation fields and stores its value, up to 2000 characters or the column's length.
            /// One reason covers every transition of the write. A <c>NOT NULL</c> reason column with no default makes the
            /// reason required.</para>
            /// <para>Model load refuses an unknown field, a repeated field or column, a column that
            /// is missing, encrypted, or filled by the database, and an audit table with a
            /// <c>NOT NULL</c> column that has no default and is not listed.</para>
            /// </summary>
            public const string AuditColumns = "state-audit-columns";

            /// <summary><see cref="Audit"/> value: the audit row is written after the transition commits (the default).</summary>
            public const string AuditAfterCommit = "after-commit";

            /// <summary><see cref="Audit"/> value: the audit row commits with the transition.</summary>
            public const string AuditInTransaction = "in-transaction";

            /// <summary>The audit table when <see cref="AuditTable"/> names none.</summary>
            public const string DefaultAuditTable = "audit_log";

            /// <summary>The audit row's columns when <see cref="AuditColumns"/> lists none.</summary>
            public const string DefaultAuditColumns =
                "action=action, entity=entity_type, entity-id=entity_id, actor=actor_user_id, tenant=tenant_id, event=summary, at=created_at";

            /// <summary>The keys a table takes from <c>:root</c> when it has none of its own.</summary>
            public static readonly IReadOnlyList<string> AuditKeys = new[] { Audit, AuditTable, AuditColumns };

            /// <summary>The fields <see cref="AuditColumns"/> can map to a column.</summary>
            public static class AuditField
            {
                public const string Action = "action";
                public const string Entity = "entity";
                public const string EntityId = "entity-id";
                public const string Actor = "actor";
                public const string Tenant = "tenant";
                public const string From = "from";
                public const string To = "to";
                public const string Event = "event";
                public const string At = "at";
                public const string Reason = "reason";

                /// <summary>Every field, in the order the audit columns are documented.</summary>
                public static readonly IReadOnlyList<string> All =
                    new[] { Action, Entity, EntityId, Actor, Tenant, From, To, Event, At, Reason };
            }
        }

        /// <summary>
        /// Metadata keys for soft-delete filtering and mutation rewriting.
        /// </summary>
        public static class SoftDelete
        {
            /// <summary>Table-level column set when records are soft deleted.</summary>
            public const string Column = "soft-delete";

            /// <summary>Optional table-level column set to the deleting user ID.</summary>
            public const string DeletedBy = "soft-delete-by";

            /// <summary>
            /// Optional table-level role that turns on the <c>_hardDelete</c> mutation argument and
            /// is required to use it. When unset, the table's schema has no <c>_hardDelete</c>
            /// argument and hard delete is refused for every caller.
            /// <para>
            /// A caller without the role gets an access-denied error naming the required role. A
            /// server-side mutation intent that asks for a hard delete on a table without this key
            /// is refused with "Hard delete on '&lt;table&gt;' is not enabled for this table."
            /// </para>
            /// </summary>
            public const string HardDeleteRole = "soft-delete-hard-role";

            /// <summary>
            /// Accepted by model load but has no effect: nothing in BifrostQL reads it. A delete
            /// becomes a soft delete whenever <see cref="Column"/> is set on the table.
            /// <para>Allow-listed so existing configuration that sets it still loads.</para>
            /// </summary>
            public const string DeleteType = "delete-type";
        }

        /// <summary>
        /// Metadata keys for data-retention purge policy. TWO deliberately separate keys
        /// with very different blast radii — the split is load-bearing, not cosmetic:
        /// <list type="bullet">
        ///   <item><see cref="Retain"/> hard-purges rows that are ALREADY soft-deleted,
        ///   anchored on the table's <see cref="SoftDelete.Column"/> timestamp. A live row
        ///   (soft-delete column IS NULL) can NEVER match, so <c>retain</c> alone can never
        ///   destroy a live row — structurally, not by remembering to filter.</item>
        ///   <item><see cref="Ttl"/> expires LIVE rows, anchored on an explicit timestamp
        ///   column named with the <c>after &lt;column&gt;</c> clause. Destroying live rows is
        ///   destructive and must be declared explicitly with its OWN key; it is never an
        ///   emergent consequence of <c>retain</c>.</item>
        ///   <item><see cref="ClearColumns"/> with <see cref="ClearAfter"/> keeps the row and removes
        ///   the values of the named columns from it, its change history and its undo records.</item>
        /// </list>
        /// Parsed into a typed <c>RetentionConfig</c>, validated at model load, and acted on by
        /// <c>RetentionPurgeEngine</c>, which deletes or clears expired rows through the mutation pipeline.
        /// Configured like the tenant-filter convention:
        ///   "dbo.orders { soft-delete: deleted_at; soft-delete-hard-role: purger; retain: 90d }"
        ///   "dbo.sessions { ttl: 12h after created_at }"
        ///   "dbo.customers { clear-columns: name, email; clear-after: 30d after closed_at }"
        /// </summary>
        public static class Retention
        {
            /// <summary>
            /// Table-level hard-purge window for ALREADY-soft-deleted rows. The value is a
            /// duration (<c>90d</c>, <c>12h</c>); the anchor is always the table's
            /// <see cref="SoftDelete.Column"/> (which must be configured and timestamp-typed),
            /// so a purge only ever removes a row that was soft-deleted longer ago than the
            /// window. Presence of this key opts the table into retention purging. It takes NO
            /// <c>after</c> clause — live-row expiry is the separate <see cref="Ttl"/> key. The
            /// purge is a hard delete, so the table must also set <c>soft-delete-hard-role</c>
            /// and have a primary key; model load fails otherwise. The purge has no caller, so the rules that
            /// judge who the caller is do not stop it: <c>policy-actions</c>, also with a role on <c>delete</c>, the
            /// rules on single columns, the row and write scopes, <c>auto-filter</c> and <c>link-read</c>. The tenant
            /// filter and <c>policy-write-when</c> do apply. Up to NuGet <c>0.4.1326</c> those rules refused the purge.
            /// </summary>
            public const string Retain = "retain";

            /// <summary>
            /// Table-level time-to-live window for LIVE rows — the explicit, separate,
            /// destructive live-row expiry. The value is a duration followed by an explicit
            /// anchor: <c>&lt;duration&gt; after &lt;column&gt;</c> (e.g. <c>30d after created_at</c>),
            /// where <c>&lt;column&gt;</c> must exist on the table and be a timestamp type. A row is
            /// eligible once the anchor timestamp is older than the window, regardless of
            /// soft-delete state. Kept distinct from <see cref="Retain"/> so purging live data
            /// always requires this deliberate opt-in. The table must have a primary key, and on
            /// SQL Server the anchor cannot be a <c>timestamp</c> (rowversion) column; model load
            /// fails otherwise. As for <see cref="Retain"/>, the rules that judge who the caller is do not stop it.
            /// </summary>
            public const string Ttl = "ttl";

            /// <summary>
            /// Table-level list of columns, separated by commas, whose values are removed from a row once
            /// <see cref="ClearAfter"/> has passed, while the row itself stays: <c>clear-columns: name, email</c>.
            /// A nullable column becomes null and a NOT NULL text column becomes empty text. The old values
            /// also leave the row's change history and its undo records. Needs <see cref="ClearAfter"/>, and the
            /// table must have a primary key. Model load fails for a column that does not exist, a primary or
            /// foreign key, a computed or identity column, a NOT NULL column that is not text or is a SQL Server
            /// <c>text</c> or <c>ntext</c>, a column of a unique index that lets only one row hold the cleared value (two empty texts collide
            /// on every database, two nulls on SQL Server unless the index leaves null out), and a column another rule of the table reads, such as its tenant, soft-delete or state column. In versions after
            /// NuGet <c>0.4.1326</c>.
            /// </summary>
            public const string ClearColumns = "clear-columns";

            /// <summary>
            /// Table-level time after which the <see cref="ClearColumns"/> of a row are cleared: a duration and
            /// the timestamp column it counts from, <c>30d after closed_at</c>, written as for <see cref="Ttl"/>.
            /// It applies to live and to soft-deleted rows. A row is cleared while one of the columns holds a
            /// value, and also when they are empty but its change history or undo records still hold one, as
            /// after someone emptied them by hand; the history of a custom <c>history-writer</c> is not
            /// looked at for that. A value entered after the clear is cleared again by the next pass, and a row
            /// whose timestamp is null is left alone. On a table with <c>tenant-filter</c>, a row whose tenant is null
            /// is never cleared. The rules that judge who the caller is do not stop a clear, which has no caller: <c>policy-actions</c>, the rules on reading and writing single columns, the row and
            /// write scopes, <c>auto-filter</c> and <c>link-read</c>. The tenant filter does apply, and so do a
            /// host's own transformers and <c>policy-write-when</c>, which judges the row: a row it closes is not cleared. Cannot be combined with
            /// <c>approval: enabled</c>. In versions after NuGet <c>0.4.1326</c>.
            /// </summary>
            public const string ClearAfter = "clear-after";
        }

        /// <summary>
        /// Metadata keys for optimistic-concurrency (lost-update prevention).
        /// </summary>
        public static class Concurrency
        {
            /// <summary>
            /// Table-level version-token column. An update must carry the token value it
            /// read; the mutation pipeline ANDs <c>token = @clientVersion</c> into the
            /// UPDATE WHERE and bumps the token in SET, raising a CONFLICT when the
            /// guarded update affects zero rows (a concurrent write moved the token).
            /// </summary>
            public const string Token = "concurrency-token";
        }

        /// <summary>
        /// Metadata keys and durable-store contracts for reversible deferred effects. A table
        /// opts in only when it is already concurrency-protected and history-enabled:
        /// <c>dbo.orders { deferrable: enabled; undo-window: 90d; hold-events: enabled }</c>.
        /// </summary>
        public static class Deferred
        {
            /// <summary>Table-level opt-in enabling deferred/reversible changes.</summary>
            public const string Deferrable = "deferrable";

            /// <summary>Required positive undo window, such as <c>90d</c> or <c>12h</c>.</summary>
            public const string UndoWindow = "undo-window";

            /// <summary>
            /// Optional table-level switch holding the table's outbound events until the change is
            /// final. <c>until-window</c> (or <c>enabled</c>) releases them when the undo window
            /// closes; <c>until-approved</c> releases them when a reviewer approves the change and
            /// requires <c>approver-role</c>. Any other value fails model load. The model's
            /// <c>outbox-table</c> must carry the <c>change_set_id</c> and <c>state</c> columns.
            /// </summary>
            public const string HoldEvents = "hold-events";

            public const string HoldUntilWindow = "until-window";
            public const string HoldUntilApproved = "until-approved";

            /// <summary>The only valid value for <see cref="Deferrable"/> and <see cref="HoldEvents"/>.</summary>
            public const string Enabled = "enabled";

            /// <summary>Column contract for the durable change-set store.</summary>
            public static class ChangeSet
            {
                public const string Table = "change_sets";

                public static class Column
                {
                    public const string Id = "id";
                    public const string State = "state";
                    public const string UndoWindowExpiresAt = "undo_window_expires_at";
                    public const string Requester = "requester";
                    public const string Tenant = "tenant";
                    public const string Tables = "tables";
                    public const string CreatedAt = "created_at";
                    public const string AppliedAt = "applied_at";
                    public const string ReversedAt = "reversed_at";
                }

                public static readonly IReadOnlyList<string> Columns = new[]
                {
                    Column.Id, Column.State, Column.UndoWindowExpiresAt, Column.Requester,
                    Column.Tenant, Column.Tables, Column.CreatedAt, Column.AppliedAt, Column.ReversedAt,
                };
            }

            /// <summary>Column contract for the reverse deltas belonging to a change set.</summary>
            public static class ChangeSetDelta
            {
                public const string Table = "change_set_deltas";

                public static class Column
                {
                    public const string Id = "id";
                    public const string ChangeSetId = "change_set_id";
                    public const string Table = "table";
                    public const string Pk = "pk";
                    public const string Op = "op";
                    public const string InverseOp = "inverse_op";
                    public const string BeforeImage = "before_image";
                    public const string AfterImage = "after_image";
                    public const string CreatedAt = "created_at";
                }

                public static readonly IReadOnlyList<string> Columns = new[]
                {
                    Column.Id, Column.ChangeSetId, Column.Table, Column.Pk, Column.Op,
                    Column.InverseOp, Column.BeforeImage, Column.AfterImage, Column.CreatedAt,
                };
            }
        }

        /// <summary>
        /// Metadata keys for explicit relationship declarations.
        /// </summary>
        public static class Relationships
        {
            /// <summary>Accepted by model load (values accumulate across rules) but has no effect: no relationship is built from it. Declare relationships with foreign keys, <c>many-to-many</c> or <c>polymorphic-*</c>.</summary>
            public const string Join = "join";

            /// <summary>
            /// Table-level many-to-many declaration. Format:
            /// <c>"TargetTable:JunctionTable[, TargetTable:JunctionTable...]"</c>.
            /// <para>Both foreign keys of the junction table must be single-column; model load
            /// refuses a composite one.</para>
            /// </summary>
            public const string ManyToMany = "many-to-many";

            /// <summary>Accepted by model load but has no effect: nothing in BifrostQL reads it. Relationships come from foreign keys, name matching, and <c>many-to-many</c> / <c>polymorphic-*</c> declarations.</summary>
            public const string AutoJoin = "auto-join";

            /// <summary>Accepted by model load but has no effect: nothing in BifrostQL reads it. Relationships come from foreign keys, name matching, and <c>many-to-many</c> / <c>polymorphic-*</c> declarations.</summary>
            public const string ForeignJoins = "foreign-joins";

            /// <summary>
            /// Table-level discriminator column for a polymorphic child table
            /// (e.g. <c>entity_type</c> on a shared <c>notes</c> table).
            /// </summary>
            public const string PolymorphicTypeCol = "polymorphic-type-column";

            /// <summary>
            /// Table-level id column for a polymorphic child table — holds the
            /// referenced parent's primary-key value (e.g. <c>entity_id</c>).
            /// </summary>
            public const string PolymorphicIdCol = "polymorphic-id-column";

            /// <summary>
            /// Table-level polymorphic parent map. Format:
            /// <c>"typeValue=parentTableDbName[, typeValue=parentTableDbName...]"</c>
            /// where <c>typeValue</c> is the literal stored in the discriminator
            /// column and <c>parentTableDbName</c> is the referenced table.
            /// Pairs are separated by <c>,</c>, and each type value from its table by <c>=</c>.
            /// </summary>
            public const string PolymorphicMap = "polymorphic-map";
        }

        /// <summary>
        /// Metadata keys for model-level query/schema behavior.
        /// </summary>
        public static class Model
        {
            /// <summary>Accepted by model load but has no effect: nothing in BifrostQL reads it. An omitted <c>limit</c> returns 100 rows, capped by <c>max-query-rows</c>.</summary>
            public const string DefaultLimit = "default-limit";

            /// <summary>
            /// Model-level ceiling on rows a single query may return, set in the <c>:root</c> rule of
            /// the host's <c>BifrostQL:Metadata</c>: <c>:root { max-query-rows: 10000 }</c>. Clamps the no-limit
            /// sentinel (<c>limit: -1</c>) and any explicit limit above the ceiling, on the
            /// root query and on every nested collection (per parent for paged collections),
            /// so no client can materialize an unbounded table read. The value must be an integer
            /// of at least 2; anything else, including 1, refuses model load. The ceiling is 10000
            /// when the key is absent or its value is blank.
            /// <para>
            /// The minimum is <c>RowProbeWindow.MinimumCeiling</c>: a paged read spends one row of the
            /// ceiling on the truncation sentinel, so a ceiling of 1 would return empty pages.
            /// </para>
            /// </summary>
            public const string MaxQueryRows = "max-query-rows";

            /// <summary>
            /// Model-level list of the write forms every table's generated mutation surface offers,
            /// among <c>insert</c>, <c>update</c>, <c>upsert</c>, <c>delete</c>, <c>sync</c>,
            /// <c>save</c>, <c>delta</c>, <c>_primaryKey</c> and <c>batch</c>. An unlisted form's
            /// argument, field and input types are not in the schema. Absent, every form is
            /// offered. Server-side writes are not affected.
            /// </summary>
            public const string MutationForms = "mutation-forms";

            /// <summary>
            /// Model-level comma-separated list of database error codes whose own message reaches
            /// the client, such as <c>:root { db-error-passthrough: P0001 }</c> for a trigger's
            /// <c>RAISE EXCEPTION</c>. A write that fails with a listed code answers
            /// <c>extensions.code: VALIDATION_FAILED</c> with the message the SQL wrote, verbatim,
            /// and <c>extensions.constraint</c> from PostgreSQL's <c>RAISE ... USING CONSTRAINT</c>.
            /// A code is a SQLSTATE (PostgreSQL <c>P0001</c>, MySQL <c>45000</c> for
            /// <c>SIGNAL</c>) or a dialect error number (SQL Server's <c>THROW</c> number such as
            /// <c>50000</c>, SQLite's <c>1811</c> for a trigger's <c>RAISE(ABORT, …)</c>). Every
            /// unlisted error keeps its sanitized answer. Applies to every GraphQL field, over HTTP
            /// and the binary WebSocket transport; other front doors keep the sanitized answer.
            /// <para>
            /// Parsed by <c>DatabaseErrorMapping.PassthroughCodes</c>, which the GraphQL dispatcher
            /// reads when an error leaves a field and ModelConfigValidator calls at load.
            /// </para>
            /// </summary>
            public const string DbErrorPassthrough = "db-error-passthrough";

            /// <summary>
            /// Model-level refusals your own SQL writes, answered with an error code your app
            /// declares. Entries are separated by <c>|</c>, each
            /// <c>&lt;database error code&gt; prefix &lt;text&gt; [-&gt; code]</c>. Example:
            /// <c>:root { db-refusal: 23514 prefix booking_refused: | 50000 prefix Locked: -&gt; week_locked }</c>
            /// A failure with that SQLSTATE or dialect error number, whose message starts with the
            /// text, answers <c>extensions.code</c> with the code and, as its message, what the SQL
            /// wrote after the prefix. Without <c>-&gt;</c> the code is the prefix less its trailing
            /// colon. Every other error keeps its sanitized answer. GraphQL clients see it; the
            /// other front doors keep the sanitized answer. Model load refuses an entry of another
            /// shape, one listed twice, and a code that is one of BifrostQL's own.
            /// </summary>
            public const string DbRefusal = "db-refusal";

            /// <summary>
            /// Model-level PostgreSQL notification channel that reloads the schema, such as
            /// <c>:root { schema-reload-channel: bifrost_schema }</c>. Each host listens on the
            /// channel over a connection of its own, so a migration that runs
            /// <c>NOTIFY bifrost_schema</c> makes every instance reload its schema without a
            /// restart. Each time its LISTEN is in place, the first time included, the host reloads
            /// once, because a notification sent before it was listening is lost; after a lost
            /// connection it reconnects with backoff and catches up the same way. The name is lowercase letters,
            /// digits and underscores, starting with a letter or underscore, at most 63 characters,
            /// so the unquoted name in <c>NOTIFY</c> matches it. PostgreSQL only: model load
            /// refuses the key on SQL Server, MySQL and SQLite.
            /// <para>Parsed by <c>SchemaReloadChannel.Parse</c>, which ModelConfigValidator calls at
            /// load and the channel listener calls each time an endpoint's model is published.</para>
            /// </summary>
            public const string SchemaReloadChannel = "schema-reload-channel";

            /// <summary>Model-level toggle for generic table query fields.</summary>
            public const string EnableGenericTable = "enable-generic-table";

            /// <summary>Legacy model-level toggle for raw SQL schema exposure.</summary>
            public const string EnableRawSql = "enable-raw-sql";

            /// <summary>Accepted by model load but has no effect: nothing in BifrostQL reads it.</summary>
            public const string DePluralize = "de-pluralize";
        }

        /// <summary>
        /// Metadata keys for batch mutation configuration.
        /// </summary>
        public static class Batch
        {
            /// <summary>
            /// Per-table maximum number of actions in one client batch (default 100), counted as
            /// sent, before duplicate keys collapse. A larger batch is refused whole. An
            /// operation's <c>DeltaAsync</c> is not capped.
            /// </summary>
            public const string MaxSize = "batch-max-size";

            /// <summary>
            /// Minimum action count at which a batch takes the dialect's set-based bulk
            /// fast path (staging-table load + set-based DML) instead of the per-row
            /// loop, on dialects that provide a bulk executor. Default 50; zero or a
            /// negative value disables the fast path for the table, and on a table with change
            /// history or a write scope also keeps PostgreSQL insert runs at one <c>INSERT</c> per row. It applies to an operation's
            /// <c>DeltaAsync</c> too, which takes the fast path inside the operation's transaction.
            /// </summary>
            public const string BulkThreshold = "bulk-batch-threshold";

            /// <summary>
            /// How a batch containing multiple update/delete actions for the SAME key resolves.
            /// Duplicates are always handled deterministically in the pipeline, before any SQL:
            /// <c>last-wins</c> (default) collapses them to their sequential net effect
            /// (update+update merges per column with the later action winning; a delete absorbs
            /// updates on its key; an insert naming the key starts a new chain, so actions after it
            /// run after it); <c>reject</c> refuses the batch with a clean error. Any other value
            /// fails model load.
            /// </summary>
            public const string DuplicatePolicy = "batch-duplicate-policy";
        }

        /// <summary>
        /// Metadata keys for the OPT-IN filtered set-update surface
        /// (<c>updateWhere: { set, where }</c> — an UPDATE whose scope is a caller-supplied
        /// filter instead of a primary key). A table WITHOUT <see cref="Enabled"/> set to
        /// <c>enabled</c> generates no updateWhere argument or input types at all, so the
        /// surface is unprobeable where it was never turned on.
        /// </summary>
        public static class FilteredUpdate
        {
            /// <summary>Table-level opt-in; the only valid value is <c>enabled</c>.</summary>
            public const string Enabled = "filtered-update";

            /// <summary>
            /// Cap on rows one filtered update may affect (default 100, aligned with
            /// batch-max-size). Enforced by a COUNT precheck inside the update's own
            /// transaction; exceeding it throws and rolls back.
            /// </summary>
            public const string MaxAffected = "filtered-update-max-affected";
        }

        /// <summary>
        /// Metadata keys for the opt-in gRPC front door's WRITE surface. A table opts into
        /// the Insert/Update/Delete RPCs by setting <see cref="WriteEnabled"/> to
        /// <see cref="Enabled"/>. This per-table allow-list is the SECOND, narrower gate behind
        /// the global <c>GrpcWireOptions.EnableWrites</c> switch: a table WITHOUT this key
        /// generates no mutation RPCs at all — they are absent from dynamic dispatch AND from
        /// per-identity reflection, so a non-writable table is UNPROBEABLE (its Insert/Update/
        /// Delete are indistinguishable from an unknown method) and can never become an oracle
        /// for which tables could be written. Reads are unaffected; this key gates writes only.
        /// </summary>
        public static class Grpc
        {
            /// <summary>
            /// Table-level opt-in marking a table writable through the gRPC Insert/Update/Delete
            /// RPCs. The value must be <see cref="Enabled"/>. Presence-with-that-value is what
            /// exposes the mutation RPCs for the table (and only when the global
            /// <c>GrpcWireOptions.EnableWrites</c> switch is also on).
            /// </summary>
            public const string WriteEnabled = "grpc-write";

            /// <summary>
            /// The only valid value of <see cref="WriteEnabled"/>. Spelled <c>enabled</c> so the
            /// opt-in reads as a plain switch, matching <c>raw-sql: enabled</c> and
            /// <c>history: enabled</c>.
            /// </summary>
            public const string Enabled = "enabled";
        }

        /// <summary>
        /// Metadata keys for the raw SQL query feature.
        /// </summary>
        public static class RawSql
        {
            /// <summary>
            /// Model-level switch that adds the <c>_rawQuery</c> field to the schema. It is on for
            /// <c>enabled</c>, <c>enable</c>, <c>true</c>, <c>on</c>, <c>yes</c>, <c>1</c>, <c>active</c> or <c>activate</c>
            /// (case-insensitive) and off when absent or set to an off token (<c>disabled</c>, <c>false</c>,
            /// <c>off</c>, <c>no</c>, <c>0</c>, ...). Any other value fails model load.
            /// <para>
            /// Parsed with <c>MetadataSwitch.ParseStrict</c> by <c>SchemaGenerator.IsRawSqlEnabled</c>, which
            /// model load also calls. The same switch must be on for a table to declare <c>computed-sql</c> columns.
            /// </para>
            /// </summary>
            public const string Enabled = "raw-sql";

            /// <summary>Model-level role required for raw SQL execution.</summary>
            public const string Role = "raw-sql-role";

            /// <summary>Model-level raw SQL timeout in seconds.</summary>
            public const string Timeout = "raw-sql-timeout";

            /// <summary>Model-level maximum rows returned by raw SQL.</summary>
            public const string MaxRows = "raw-sql-max-rows";
        }

        /// <summary>
        /// Metadata keys for schema-prefix and schema-field presentation.
        /// </summary>
        public static class Schema
        {
            /// <summary>
            /// Model-level switch that prefixes the GraphQL name of every table outside the default
            /// schema with its schema name (<c>sales.orders</c> becomes <c>sales_orders</c>); only
            /// the value <c>enabled</c> turns it on, and it is off when absent.
            /// <para>
            /// The value is compared case-insensitively with <c>enabled</c>; any other value
            /// (including <c>true</c> or <c>on</c>) leaves prefixing off without an error. Tables in
            /// <see cref="PrefixDefault"/> keep their bare names; <see cref="PrefixFormat"/> picks the
            /// joining style. Read once at model build by <c>SchemaPrefixOptions.FromMetadata</c>.
            /// </para>
            /// </summary>
            public const string Prefix = "schema-prefix";

            /// <summary>
            /// Model-level name of the schema whose tables keep unprefixed GraphQL names when
            /// <see cref="Prefix"/> is <c>enabled</c>; defaults to <c>dbo</c>.
            /// <para>
            /// Matched case-insensitively against each table's schema. Ignored (the default schema
            /// stays <c>dbo</c>) when <see cref="Prefix"/> is not <c>enabled</c>. It also becomes the
            /// model's default schema, the one whose tables get no schema-qualified GraphQL alias.
            /// Not validated at model load. Read by <c>SchemaPrefixOptions.FromMetadata</c>.
            /// </para>
            /// </summary>
            public const string PrefixDefault = "schema-prefix-default";

            /// <summary>
            /// Model-level joining style for <see cref="Prefix"/>: <c>camelcase</c> gives
            /// <c>salesOrders</c>; anything else, or absent, gives the default underscore form
            /// <c>sales_orders</c>.
            /// <para>
            /// Compared case-insensitively; an unrecognised value falls back to underscore without
            /// an error. Ignored when <see cref="Prefix"/> is not <c>enabled</c>. Read by
            /// <c>SchemaPrefixOptions.FromMetadata</c>.
            /// </para>
            /// </summary>
            public const string PrefixFormat = "schema-prefix-format";

            /// <summary>
            /// Accepted by model load but not read by BifrostQL; reserved for a schema display mode
            /// (<c>flat</c>, <c>prefix</c> or <c>field</c>) that the served GraphQL schema does not
            /// yet honour.
            /// <para>
            /// <c>SchemaFieldConfig.FromMetadata</c> parses it, but nothing in the request or schema
            /// build path calls that parser or <c>SchemaFieldSchemaGenerator</c>, so setting it
            /// changes nothing. Use <see cref="Prefix"/> for schema-prefixed names.
            /// </para>
            /// </summary>
            public const string Display = "schema-display";

            /// <summary>
            /// Accepted by model load but not read by BifrostQL; reserved for the default schema of
            /// the unshipped <see cref="Display"/> <c>field</c> mode.
            /// <para>
            /// Parsed only by <c>SchemaFieldConfig.FromMetadata</c>, which nothing outside tests
            /// calls. Not to be confused with <see cref="PrefixDefault"/>, which does take effect.
            /// </para>
            /// </summary>
            public const string Default = "schema-default";

            /// <summary>
            /// Model-level comma-separated list of database schemas to leave out of the API, such as
            /// <c>:root { schema-excluded: audit, staging }</c>. Every table in a listed schema is
            /// hidden, as if it carried <c>visibility: hidden</c>; schema names match
            /// case-insensitively.
            /// <para>
            /// Applied by <c>DbModel.FromTables</c> at the visible/hidden split, through
            /// <c>SchemaFieldConfig.ParseExcludedSchemas</c>, whatever the <see cref="Display"/> mode.
            /// </para>
            /// </summary>
            public const string Excluded = "schema-excluded";
        }

        /// <summary>
        /// Default user-context key names produced by the normalized identity
        /// contract (<c>AppIdentity</c> / <c>IdentityContextMapper</c>). These
        /// mirror the defaults read by the tenancy, auto-filter, and audit
        /// modules so a mapped identity satisfies them without extra metadata.
        ///
        /// The canonical claim set projected into the user context is:
        /// <c>tenant_id</c>, <c>tenant_ids</c>, <c>user_id</c>, <c>roles</c>,
        /// <c>permissions</c>, and the audit user key (default <c>id</c>).
        /// </summary>
        public static class Auth
        {
            /// <summary>
            /// Default user-context key carrying the tenant identifier. Matches
            /// <see cref="Security.TenantContextKey"/>'s default (<c>tenant_id</c>).
            /// </summary>
            public const string DefaultTenantContextKey = "tenant_id";

            /// <summary>
            /// Default user-context key carrying every organization/tenant
            /// identifier the user belongs to (the plural projection of
            /// <c>AppIdentity.OrgIds</c>). Written as
            /// <c>IReadOnlyList&lt;string&gt;</c>.
            /// </summary>
            public const string DefaultTenantIdsContextKey = "tenant_ids";

            /// <summary>
            /// Default user-context key carrying the explicit user identifier
            /// (the canonical <c>user_id</c> claim). Distinct from the audit
            /// user key, which is configurable and defaults to <c>id</c>.
            /// </summary>
            public const string DefaultUserIdContextKey = "user_id";

            /// <summary>
            /// Default user-context key carrying the user's roles. Matches the
            /// key read by the auto-filter module (<c>roles</c>).
            /// </summary>
            public const string DefaultRolesContextKey = "roles";

            /// <summary>
            /// Default user-context key carrying the user's permissions
            /// (the plural projection of <c>AppIdentity.Permissions</c>).
            /// Written as <c>IReadOnlyList&lt;string&gt;</c>.
            /// </summary>
            public const string DefaultPermissionsContextKey = "permissions";

            /// <summary>
            /// Default user-context key carrying the audit user identifier.
            /// Matches the default <see cref="Audit.UserKey"/> value (<c>id</c>).
            /// </summary>
            public const string DefaultUserAuditKey = "id";

            /// <summary>
            /// Provider-claim key carrying the household identifier resolved from
            /// the authenticated user's member row. Surfaced into the user context
            /// verbatim by <c>BifrostQL.Core.Auth.IdentityContextMapper</c>
            /// so the households policy row-scope (<c>household_id = {household_id}</c>)
            /// resolves for the caller.
            /// </summary>
            public const string HouseholdClaimKey = "household_id";
        }

        /// <summary>
        /// Metadata keys for application-schema detection.
        /// </summary>
        public static class AppSchema
        {
            /// <summary>
            /// Model-level switch for application-schema detection (WordPress, Drupal), which adds
            /// synthetic relationships and prefix groups for a recognised app; detection runs unless
            /// this is <c>disabled</c>.
            /// <para>
            /// Only <c>disabled</c> (case-insensitive) is recognised; any other value, or absence,
            /// leaves detection on. <c>disabled</c> also overrides <see cref="App"/>. Read at model
            /// build by <c>AppSchemaDetectionService</c> and each built-in detector's
            /// <c>IsEnabled</c>.
            /// </para>
            /// </summary>
            public const string AutoDetect = "auto-detect-app";

            /// <summary>
            /// Model-level name of the one application detector to run (<c>wordpress</c> or
            /// <c>drupal</c>) instead of trying them all; absent means every detector runs and the
            /// most confident match wins.
            /// <para>
            /// Matched case-insensitively against detector names. A name that matches no detector
            /// (for example <c>none</c>) runs no detector, which turns detection off. The forced
            /// detector must still find its tables with confidence of at least 0.5, or nothing is
            /// applied. Not validated at model load. Ignored when <see cref="AutoDetect"/> is
            /// <c>disabled</c>. Read by <c>AppSchemaDetectionService.Detect</c>.
            /// </para>
            /// </summary>
            public const string App = "app-schema";

            /// <summary>
            /// Set by detection, not by hand: model build writes the name of the detected
            /// application (for example <c>wordpress</c>) here so hosts can inspect it.
            /// <para>
            /// <c>AppSchemaDetectionService.Detect</c> writes it into the model metadata when a
            /// detector matches. Nothing in BifrostQL reads it, so a hand-set value has no effect;
            /// use <see cref="App"/> to force a detector. Allow-listed so the written value passes
            /// the model-load unknown-key check.
            /// </para>
            /// </summary>
            public const string Detected = "detected-app";

            /// <summary>
            /// Set by detection, not by hand: model build writes the matching detector's confidence
            /// score (0 to 1, at least 0.5) here alongside <see cref="Detected"/>.
            /// <para>
            /// Written by <c>AppSchemaDetectionService.Detect</c>; nothing in BifrostQL reads it, so a
            /// hand-set value has no effect. Allow-listed so the written value passes the
            /// model-load unknown-key check.
            /// </para>
            /// </summary>
            public const string DetectionConfidence = "detection-confidence";

            /// <summary>
            /// Model-level comma-separated <c>prefix=group</c> list naming the table-name prefixes
            /// used to infer relationships by name, e.g. <c>prefix-groups: wp_=wordpress,shop_=shop</c>;
            /// when absent, every prefix shared by three or more tables is used.
            /// <para>
            /// A trailing <c>_</c> is added to a prefix that lacks one. Within a group, a column such
            /// as <c>customer_id</c> on <c>shop_order</c> links to <c>shop_customer</c> (prefix
            /// stripped, singularised, single-column key). The group name is parsed but only the
            /// prefix affects linking. An entry not of the form <c>prefix=group</c>, or whose prefix
            /// matches no table, refuses model load. Groups found by application detection are
            /// appended for prefixes not already listed. Read by <c>DbModel.ParsePrefixGroups</c>.
            /// </para>
            /// </summary>
            public const string PrefixGroups = "prefix-groups";
        }

        /// <summary>
        /// Metadata keys for field-level encryption and role-based masking. Configured
        /// at the column level:
        ///   "dbo.customers.ssn { encrypt: aes-256-gcm; key-ref: kms:pii; mask: last4; unmask-role: compliance; blind-index: ssn_bidx }"
        /// Validated at model load. Values are encrypted on write by
        /// <c>EncryptOnWriteMutationTransformer</c> and decrypted or masked on read by
        /// <c>CryptoReadProjector</c>.
        /// </summary>
        public static class Crypto
        {
            /// <summary>
            /// Column-level marker enabling envelope encryption of the column's values
            /// at rest. The value is the algorithm (only <c>aes-256-gcm</c> today).
            /// Presence opts the column into encryption.
            /// </summary>
            public const string Encrypt = "encrypt";

            /// <summary>
            /// Column-level reference to the data-encryption key (DEK) used for this
            /// column, in <c>provider:id</c> form (e.g. <c>kms:pii</c>, <c>config:pii</c>).
            /// Required when <see cref="Encrypt"/> is present so multiple columns can
            /// share or separate keys deliberately.
            /// </summary>
            public const string KeyRef = "key-ref";

            /// <summary>
            /// Column-level mask mode applied to the plaintext for callers WITHOUT the
            /// <see cref="UnmaskRole"/>: <c>redact</c> (fully hidden), <c>last4</c> or <c>email</c>.
            /// Defaults to <c>redact</c> when omitted. Any other value refuses model load.
            /// </summary>
            public const string Mask = "mask";

            /// <summary>
            /// Column-level role name that may read the decrypted plaintext. Callers without it
            /// receive the masked value. The holder of the model's <c>policy-admin-role</c> also
            /// reads plaintext. When this key is omitted, only that admin role does; a model that
            /// names no <c>policy-admin-role</c> then shows plaintext to no caller.
            /// <para>
            /// There is no built-in admin role: <c>CryptoReadProjector</c> reads the role from
            /// <c>:root { policy-admin-role }</c> through <c>PolicyEvaluator.AdminRoleOf</c>.
            /// </para>
            /// </summary>
            public const string UnmaskRole = "unmask-role";

            /// <summary>
            /// Column-level name of a sibling column that stores a deterministic
            /// blind-index (keyed HMAC) of the plaintext, so equality search remains
            /// possible on an otherwise non-deterministically encrypted column. The
            /// named column must exist on the same table.
            /// </summary>
            public const string BlindIndex = "blind-index";

            /// <summary>The only supported encryption algorithm value.</summary>
            public const string AlgorithmAes256Gcm = "aes-256-gcm";

            /// <summary>Recognized mask modes (what a non-unmask-role caller sees).</summary>
            public const string MaskRedact = "redact";
            public const string MaskLast4 = "last4";
            public const string MaskEmail = "email";

            /// <summary>Recognized <see cref="Encrypt"/> algorithm values.</summary>
            public static readonly IReadOnlySet<string> Algorithms =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AlgorithmAes256Gcm };

            /// <summary>Recognized <see cref="Mask"/> modes.</summary>
            public static readonly IReadOnlySet<string> MaskModes =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { MaskRedact, MaskLast4, MaskEmail };

            /// <summary>Recognized <see cref="KeyRef"/> providers (the part before the colon).</summary>
            public static readonly IReadOnlySet<string> KeyRefProviders =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "kms", "config" };
        }

        /// <summary>
        /// Metadata keys for opt-in table-backed syndication feeds.
        /// </summary>
        public static class Feed
        {
            /// <summary>Required date/time column that opts a table into feed publication.</summary>
            public const string Timestamp = "feed-timestamp";

            /// <summary>Title column or a safe <c>{column}</c> title template.</summary>
            public const string Title = "feed-title";

            /// <summary>Column containing the feed item's body.</summary>
            public const string Body = "feed-body";

            /// <summary>Optional safe <c>{column}</c> link template.</summary>
            public const string Link = "feed-link";
        }

        /// <summary>
        /// Metadata keys for Change Data Capture / outbound domain events. A table
        /// opts in by declaring which mutations emit events; the model names the
        /// transactional outbox table the events are written to. Configured like the
        /// tenant-filter convention:
        ///   "dbo.orders { emit-events: insert,update,delete; event-sink: outbox; event-payload: changed }"
        ///   ":root { outbox-table: dbo.__outbox; webhook-secret: ... }"
        /// Validated at model load, including the outbox column contract
        /// (<see cref="Cdc.OutboxColumns"/>). <c>OutboxMutationHook</c> writes the outbox row in
        /// the data change's transaction; <c>OutboxDispatcher</c> drains it to the host's webhook
        /// or NATS sink.
        /// </summary>
        public static class Cdc
        {
            /// <summary>
            /// Table-level comma-separated list of mutation operations that emit an
            /// event. Tokens are the <c>MutationType</c> names: <c>insert</c>,
            /// <c>update</c>, <c>delete</c> (case-insensitive). Presence of this key
            /// is what opts a table into event emission.
            /// </summary>
            public const string EmitEvents = "emit-events";

            /// <summary>
            /// Table-level durable event sink. The only value is <c>outbox</c> (a
            /// transactional outbox row written in the same transaction as the data
            /// change). Defaults to <c>outbox</c> when <see cref="EmitEvents"/> is present
            /// and this key is omitted. Any other value refuses model load.
            /// </summary>
            public const string EventSink = "event-sink";

            /// <summary>
            /// Table-level payload mode controlling how much of the row is captured
            /// in the event: <c>full</c> (entire post-image), <c>changed</c> (only
            /// the changed columns plus keys), or <c>keys</c> (primary key only).
            /// Defaults to <c>full</c>. Any other value refuses model load.
            /// </summary>
            public const string EventPayload = "event-payload";

            /// <summary>
            /// Model-level qualified name of the transactional outbox table events
            /// are written to (e.g. <c>dbo.__outbox</c>). Required once any table
            /// sets <see cref="EmitEvents"/>. The named table must exist and carry the
            /// columns <c>id</c>, <c>aggregate</c>, <c>op</c>, <c>payload</c>, <c>tenant</c>,
            /// <c>created_at</c>, <c>dispatched_at</c>, <c>attempts</c> and <c>dead</c>, or
            /// model load is refused. In versions after NuGet <c>0.4.1326</c>, the table is not served to
            /// API callers until a base rule names it without a wildcard and sets <c>visibility: visible</c>, and then
            /// only for reading.
            /// <para>The column list is <see cref="OutboxColumns"/>.</para>
            /// </summary>
            public const string OutboxTable = "outbox-table";

            /// <summary>
            /// Model-level notification channel (PostgreSQL <c>LISTEN</c>) that wakes the outbox
            /// dispatcher as soon as a row commits, instead of at its next idle poll (5 s). The
            /// database sends it: add a trigger on the outbox that runs
            /// <c>pg_notify('&lt;channel&gt;', '')</c> after insert. A lowercase plain identifier;
            /// model load refuses another value, and the key on a database without notifications.
            /// A notification ends an idle wait. In versions after NuGet <c>0.4.1326</c> it starts a pass
            /// at once even while a failed event waits for its retry, and only that event keeps its
            /// back-off.
            /// <para>Parsed by <c>OutboxWakeChannel.Parse</c> (model load and the dispatcher).</para>
            /// </summary>
            public const string OutboxWakeChannel = "outbox-wake-channel";

            /// <summary>
            /// Model-level shared secret that signs webhook deliveries of outbox events. Each
            /// delivery carries an <c>X-Bifrost-Signature</c> header of the form
            /// <c>sha256=&lt;hex&gt;</c>, the HMAC-SHA256 of the request body keyed on the secret. For
            /// rotation the value may be a comma-separated list of secrets; the delivery then
            /// carries one signature per secret. With no secret set, no webhook delivery is sent.
            /// <para>
            /// Consumed by <c>WebhookEventSink</c>, which reads the value on every delivery, so a
            /// rotated secret applies without a restart. An unsigned delivery is never sent, so a
            /// host that drains the outbox to a webhook refuses a model without a secret.
            /// </para>
            /// </summary>
            public const string WebhookSecret = "webhook-secret";

            /// <summary>
            /// Model-level comma-separated allow-list of qualified source-table names
            /// (e.g. <c>dbo.orders, dbo.widgets</c>) a subscription delivers events for.
            /// Presence of any <c>subscription-*</c> key ACTIVATES the subscription, and
            /// an active subscription routes FAIL-CLOSED: a drained outbox row is delivered
            /// only when its <c>aggregate</c> is on this list, so an empty allow-list (while
            /// a subscription is active) delivers NOTHING — never everything. A host that
            /// declares no <c>subscription-*</c> key is unaffected (deliver-all preserved).
            /// Every entry must name a table that exists in the model; an unknown table is
            /// a model-load error (<c>ModelConfigValidator</c>).
            /// </summary>
            public const string SubscriptionTables = "subscription-tables";

            /// <summary>
            /// Model-level single tenant id the subscription is bound to. When set, only
            /// outbox rows whose <see cref="ColTenant"/> ordinally equals this value are
            /// delivered; a row with a null/unknown tenant is NEVER delivered to a
            /// tenant-bound subscription. Omitted ⇒ no tenant restriction.
            /// </summary>
            public const string SubscriptionTenant = "subscription-tenant";

            /// <summary>
            /// Model-level comma-separated list of column names stripped from every event
            /// <see cref="ColPayload"/> BEFORE it reaches any <c>IEventSink</c> (redaction
            /// happens in routing, not in the sink). A primary-key column is never stripped
            /// even if listed — removing it would corrupt the CloudEvents subject and
            /// consumer identity.
            /// </summary>
            public const string SubscriptionRedact = "subscription-redact";

            /// <summary>The only recognized <see cref="EventSink"/> value.</summary>
            public const string SinkOutbox = "outbox";

            /// <summary>Recognized <see cref="EventPayload"/> values.</summary>
            public const string PayloadFull = "full";
            public const string PayloadChanged = "changed";
            public const string PayloadKeys = "keys";

            /// <summary>
            /// The set of recognized <see cref="EventPayload"/> modes. Used by
            /// ModelConfigValidator to fail fast on a typo'd mode (which would
            /// otherwise silently fall back to a default and capture the wrong data).
            /// </summary>
            public static readonly IReadOnlySet<string> PayloadModes =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    PayloadFull, PayloadChanged, PayloadKeys,
                };

            /// <summary>
            /// The set of recognized <see cref="EventSink"/> values. Only
            /// <see cref="SinkOutbox"/> is durable-transactional today; webhook /
            /// queue sinks are drained FROM the outbox by the dispatcher rather than
            /// named here.
            /// </summary>
            public static readonly IReadOnlySet<string> Sinks =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    SinkOutbox,
                };

            /// <summary>
            /// The column contract every outbox table must expose. The before-commit
            /// writer (<c>OutboxMutationHook</c>) writes these columns in the same
            /// transaction as the data change; the dispatcher drains and marks them.
            /// ModelConfigValidator verifies the configured <see cref="OutboxTable"/>
            /// carries every column so a misconfigured outbox fails at model load
            /// rather than on the first event write.
            /// <list type="bullet">
            ///   <item><c>id</c> — surrogate PK, monotonic (drain order).</item>
            ///   <item><c>aggregate</c> — qualified source table (e.g. <c>dbo.orders</c>).</item>
            ///   <item><c>op</c> — <c>insert</c>/<c>update</c>/<c>delete</c>.</item>
            ///   <item><c>payload</c> — JSON event body per the payload mode.</item>
            ///   <item><c>tenant</c> — tenant id captured from user context (nullable).</item>
            ///   <item><c>created_at</c> — write timestamp.</item>
            ///   <item><c>dispatched_at</c> — set by the dispatcher on success (nullable = undelivered).</item>
            ///   <item><c>attempts</c> — delivery attempt counter.</item>
            ///   <item><c>dead</c> — dead-letter flag once attempts exhaust.</item>
            /// </list>
            /// </summary>
            /// <summary>Surrogate PK, monotonic — drain order and CloudEvents <c>id</c>.</summary>
            public const string ColId = "id";
            /// <summary>Qualified source table (e.g. <c>dbo.orders</c>) — CloudEvents <c>source</c>/<c>type</c> stem.</summary>
            public const string ColAggregate = "aggregate";
            /// <summary><c>insert</c>/<c>update</c>/<c>delete</c> — CloudEvents <c>type</c> suffix.</summary>
            public const string ColOp = "op";
            /// <summary>JSON event body per the payload mode — CloudEvents <c>data</c>.</summary>
            public const string ColPayload = "payload";
            /// <summary>Tenant id captured from user context (nullable) — CloudEvents <c>tenant</c> extension.</summary>
            public const string ColTenant = "tenant";
            /// <summary>Write timestamp — CloudEvents <c>time</c>.</summary>
            public const string ColCreatedAt = "created_at";
            /// <summary>Set by the dispatcher on success (nullable = undelivered).</summary>
            public const string ColDispatchedAt = "dispatched_at";
            /// <summary>Delivery attempt counter.</summary>
            public const string ColAttempts = "attempts";
            /// <summary>Dead-letter flag once attempts exhaust.</summary>
            public const string ColDead = "dead";

            public static readonly IReadOnlyList<string> OutboxColumns = new[]
            {
                ColId, ColAggregate, ColOp, ColPayload, ColTenant,
                ColCreatedAt, ColDispatchedAt, ColAttempts, ColDead,
            };
        }

        /// <summary>
        /// Metadata keys for caller operation ids (inbound write idempotency). A table opts in
        /// with <see cref="Mode"/>; the model names the host-created store table with
        /// <see cref="Store"/>, the same shape as the CDC outbox
        /// (<see cref="Cdc.OutboxTable"/>). Every mutation field that carries an operation id
        /// records one store row in its own transaction, keyed by the field's response name, so
        /// one id covers every field of a request:
        ///   ":root { operation-id-store: public.operation_ids }"
        ///   "public.operation_ids { visibility: hidden }"
        ///   "public.invoices { operation-id: optional }"
        /// </summary>
        public static class OperationId
        {
            /// <summary>
            /// Model-level qualified name of the store table operation records are written to
            /// (e.g. <c>public.operation_ids</c>). Required once any table sets
            /// <see cref="Mode"/> to <c>optional</c> or <c>required</c>, or <c>:root</c> sets it
            /// for server operations; without it model load is refused. The table must exist,
            /// be declared <c>visibility: hidden</c> and carry the columns <c>tenant</c>,
            /// <c>caller</c>, <c>operation_id</c>, <c>field_name</c>, <c>table_name</c>,
            /// <c>action</c>, <c>target_key</c>, <c>input_hash</c>, <c>result</c> and
            /// <c>created_at</c>.
            /// <para>
            /// The column list is <see cref="Columns"/>. The store is hidden because its rows hold
            /// every tenant's recorded results, so no read or write surface may expose it.
            /// </para>
            /// </summary>
            public const string Store = "operation-id-store";

            /// <summary>
            /// Table-level opt-in. <see cref="Optional"/> records a write that carries an
            /// operation id and runs a write without one exactly as before. <see cref="Required"/>
            /// records a write that carries one and refuses every write that does not.
            /// On <c>:root</c> the same values set the mode of every mutation server operation
            /// (<c>IBifrostOperation</c>), which is recorded under the request's
            /// <c>Idempotency-Key</c> header.
            /// </summary>
            public const string Mode = "operation-id";

            /// <summary>
            /// The <see cref="Mode"/> value that opts a table out: no id is read and nothing is
            /// recorded, as with no value. It lets a later rule take a table out of a wildcard
            /// one (<c>public.* { operation-id: required }</c>): the hidden store, a table that
            /// requires approval, or one whose engine writes carry no id.
            /// </summary>
            public const string None = "none";

            /// <summary>The <see cref="Mode"/> value that records an id when the write carries one.</summary>
            public const string Optional = "optional";

            /// <summary>
            /// The <see cref="Mode"/> value that records an id and refuses, on every write path,
            /// a write to the table that carries none.
            /// </summary>
            public const string Required = "required";

            /// <summary>
            /// The store's column contract. ModelConfigValidator checks the configured
            /// <see cref="Store"/> carries every column, so a misconfigured store fails at
            /// model load rather than on the first write that carries an id. The host also
            /// declares a unique key over (<see cref="Column.Tenant"/>, <see cref="Column.Caller"/>,
            /// <see cref="Column.OperationId"/>, <see cref="Column.Field"/>): it is what makes one
            /// id one record per field, and gives each caller its own id space.
            /// </summary>
            public static class Column
            {
                /// <summary>The caller's tenant, empty when the deployment has none. Never null, so the unique key holds.</summary>
                public const string Tenant = "tenant";
                /// <summary>
                /// The caller's user id. Never empty: an id from a caller without a user id is
                /// refused, so no two callers share an id space.
                /// </summary>
                public const string Caller = "caller";
                /// <summary>The caller's operation id.</summary>
                public const string OperationId = "operation_id";
                /// <summary>
                /// The mutation field's response name (its alias, else its name), so one id sent
                /// with a request of several mutation fields records each field on its own.
                /// </summary>
                public const string Field = "field_name";
                /// <summary>The written table, qualified (<c>schema.name</c>).</summary>
                public const string Table = "table_name";
                /// <summary>The mutation verb: <c>insert</c>, <c>update</c>, <c>upsert</c>, <c>delete</c>.</summary>
                public const string Action = "action";
                /// <summary>The key the write addressed, as canonical JSON (<c>{}</c> for an insert whose key the database generates).</summary>
                public const string TargetKey = "target_key";
                /// <summary>SHA-256 (lowercase hex) of the canonical JSON of the field's write arguments.</summary>
                public const string InputHash = "input_hash";
                /// <summary>The mutation field's result, as JSON.</summary>
                public const string Result = "result";
                /// <summary>When the record was written (UTC).</summary>
                public const string CreatedAt = "created_at";
            }

            public static readonly IReadOnlyList<string> Columns = new[]
            {
                Column.Tenant, Column.Caller, Column.OperationId, Column.Field, Column.Table, Column.Action,
                Column.TargetKey, Column.InputHash, Column.Result, Column.CreatedAt,
            };
        }

        /// <summary>
        /// Metadata keys for temporal change history — the before/after field-level
        /// trail beyond the created/updated audit columns. A table opts in by naming
        /// the operations it records; each recorded mutation writes one history row
        /// (before-image, after-image, changed columns, actor, timestamp) atomically
        /// with the change. Configured like the tenant-filter convention:
        ///   "dbo.orders { history: insert,update,delete; history-table: dbo.orders_history; history-columns: status,total }"
        ///   ":root { history-table: dbo.__history }"
        /// Validated at model load, including the history column contract
        /// (<see cref="History.HistoryColumns"/>). <c>HistoryMutationHook</c> captures the
        /// before-image and writes the row through the configured <c>IHistoryWriter</c>; the
        /// generated history read field reads it back.
        /// </summary>
        public static class History
        {
            /// <summary>
            /// Table-level comma-separated list of mutation operations recorded into
            /// history. Tokens are the <c>MutationType</c> names — <c>insert</c>,
            /// <c>update</c>, <c>delete</c> (case-insensitive) — or the single token
            /// <see cref="AllOperations"/> meaning all three. Presence of this key is
            /// what opts a table into history.
            /// </summary>
            public const string Enabled = "history";

            /// <summary>
            /// Qualified name of the table history rows are written to. Valid at BOTH
            /// levels: model-level it is the shared default for every history-enabled
            /// table (e.g. <c>dbo.__history</c>); table-level it overrides that default
            /// with a per-table history table (e.g. <c>dbo.orders_history</c>). Either
            /// way the target carries the same columns: <c>id</c>, <c>entity</c>,
            /// <c>entity_id</c>, <c>op</c>, <c>actor</c>, <c>changed_at</c>, <c>before</c>,
            /// <c>after</c> and <c>changed_columns</c>. With the built-in <c>table</c> writer, a
            /// history-enabled table with neither level set is rejected at model load. A plugin
            /// <c>history-writer</c> needs no history table, and a table-level
            /// <c>history-table</c> on such a table fails model load because nothing writes to it.
            /// In versions after NuGet <c>0.4.1326</c>, another endpoint of the host does not serve the table
            /// until its base metadata names it without a wildcard and sets <c>visibility: visible</c>, and then only for reading.
            /// <para>
            /// The column list is <see cref="HistoryColumns"/>. Per-table or shared is a routing
            /// choice; the shape is the same.
            /// </para>
            /// </summary>
            public const string Table = "history-table";

            /// <summary>
            /// Table-level comma-separated allow-list of columns whose changes are
            /// recorded. Omitted means every column of the table is tracked. Narrowing
            /// keeps noisy or sensitive columns out of the trail. Every named column
            /// must exist on the table.
            /// </summary>
            public const string Columns = "history-columns";

            /// <summary>
            /// Name of the history writer plugin that stores each recorded change. Valid
            /// at BOTH levels: model-level it is the default for every history-enabled
            /// table, table-level it overrides that default. Omitted means
            /// <see cref="DefaultWriter"/>, which writes the <see cref="Table"/> contract.
            /// Any other name selects a host-registered <c>IHistoryWriter</c> with that
            /// <c>Name</c>; such a table has no <see cref="Table"/> and no generated trail
            /// read field, because the writer owns where the change goes.
            /// </summary>
            public const string Writer = "history-writer";

            /// <summary>
            /// Model-level switch in versions after NuGet <c>0.4.1326</c>: model load refuses a tracked table whose <c>auto-filter</c> cannot
            /// scope its <c>&lt;table&gt;History</c> field, because the history table has no nullable
            /// column of a filter column's name and type, and no <c>auto-filter</c> or <c>policy-row-scope</c> of its own. It
            /// also refuses a tracked table when a filter transformer the host registers applies to it and
            /// not to its history table. Off when absent: such a model loads with a warning in the log. A
            /// value that is not a switch fails model load.
            /// </summary>
            public const string RequireScope = "history-require-scope";

            /// <summary>
            /// The built-in <see cref="Writer"/>: one row per change in the configured
            /// <see cref="Table"/>, carrying the <see cref="HistoryColumns"/> contract.
            /// </summary>
            public const string DefaultWriter = "table";

            /// <summary>
            /// The <see cref="Enabled"/> token that expands to every operation. Spelled
            /// <c>enabled</c> so the common "just record everything" case reads as a
            /// plain opt-in switch rather than an operation list.
            /// </summary>
            public const string AllOperations = "enabled";

            /// <summary>
            /// The column names of the history contract (see <see cref="HistoryColumns"/>).
            /// The change-history writer writes these columns, ModelConfigValidator checks
            /// for them, and the read surface reads them back — one set of names for all
            /// three, so the contract cannot drift between writer and validator.
            /// </summary>
            public static class Column
            {
                /// <summary>Surrogate PK, monotonic (trail order).</summary>
                public const string Id = "id";

                /// <summary>Qualified source table (e.g. <c>dbo.orders</c>); constant on a per-table history table, discriminator on a shared one.</summary>
                public const string Entity = "entity";

                /// <summary>JSON object of the row's primary-key columns (composite-PK safe).</summary>
                public const string EntityId = "entity_id";

                /// <summary><c>insert</c>/<c>update</c>/<c>delete</c>.</summary>
                public const string Op = "op";

                /// <summary>User id from the audit user-context (nullable: unauthenticated/system writes).</summary>
                public const string Actor = "actor";

                /// <summary>Write timestamp.</summary>
                public const string ChangedAt = "changed_at";

                /// <summary>JSON pre-image of the tracked columns (null on insert).</summary>
                public const string Before = "before";

                /// <summary>JSON post-image of the tracked columns (null on delete).</summary>
                public const string After = "after";

                /// <summary>JSON array of the tracked columns that actually differed.</summary>
                public const string ChangedColumns = "changed_columns";
            }

            /// <summary>
            /// The column contract every history table must expose (per-table or shared
            /// alike). The diff writer writes these columns in the same transaction as
            /// the data change; the history read surface reads them back.
            /// ModelConfigValidator verifies the configured <see cref="Table"/> carries
            /// every column so a misconfigured history table fails at model load rather
            /// than aborting the first real write.
            ///
            /// A tracked table that declares <see cref="Security.TenantFilter"/> requires
            /// ONE ADDITIONAL column on its target, named after its own tenant column
            /// (e.g. <c>tenant_id</c>): every trail row materializes the tracked row's
            /// tenant scope value so history reads can be authorized by plain column
            /// predicates. The name is per tracked table, so it is not part of this fixed
            /// list — ModelConfigValidator enforces it conditionally, and a shared target
            /// serving tables with different tenant column names must carry all of them
            /// (nullable) or be split via per-table <see cref="Table"/> overrides. The columns of
            /// an <see cref="Security.AutoFilter"/> are carried the same way when the target has
            /// them; <see cref="RequireScope"/> makes them required.
            /// </summary>
            public static readonly IReadOnlyList<string> HistoryColumns = new[]
            {
                Column.Id, Column.Entity, Column.EntityId, Column.Op, Column.Actor,
                Column.ChangedAt, Column.Before, Column.After, Column.ChangedColumns,
            };
        }

        /// <summary>
        /// Metadata keys for the chat module — a metadata-driven chat schema published
        /// over user-supplied conversation/message tables. The tables are ordinary
        /// published tables the user owns, so tenant isolation, field encryption, and
        /// change history compose with them like with any other table. Configured like
        /// the tenant-filter convention:
        ///   "dbo.conversations { chat-conversations: enabled; chat-title: Title }"
        ///   "dbo.messages { chat-messages: enabled; chat-role: Role; chat-content: Content;
        ///                   chat-conversation-fk: ConversationId; chat-created-at: CreatedAt }"
        /// The HTTP surface over this contract is the chat SSE endpoints
        /// (BifrostQL.Server's UseBifrostChat / BifrostChatMiddleware) backed by
        /// ChatConversationStore over the intent executors.
        /// </summary>
        public static class Chat
        {
            /// <summary>
            /// Table-level marker declaring the chat conversations table. The value must
            /// be <see cref="Enabled"/>. Exactly one conversations table is allowed per
            /// model, paired with exactly one <see cref="Messages"/> table.
            /// </summary>
            public const string Conversations = "chat-conversations";

            /// <summary>
            /// Optional column on the conversations table holding the conversation title.
            /// Valid only alongside <see cref="Conversations"/>.
            /// </summary>
            public const string Title = "chat-title";

            /// <summary>
            /// Table-level marker declaring the chat messages table. The value must be
            /// <see cref="Enabled"/>. Requires the full column mapping
            /// (<see cref="Role"/>, <see cref="Content"/>, <see cref="ConversationFk"/>,
            /// <see cref="CreatedAt"/>) — a partial mapping is rejected at model load.
            /// </summary>
            public const string Messages = "chat-messages";

            /// <summary>
            /// Column on the messages table holding the message role (e.g. user/assistant).
            /// Must be string-typed.
            /// </summary>
            public const string Role = "chat-role";

            /// <summary>
            /// Column on the messages table holding the message content. Must be string-typed.
            /// </summary>
            public const string Content = "chat-content";

            /// <summary>
            /// Column on the messages table referencing the conversations table's
            /// single-column primary key. The reference must be a real relationship:
            /// a declared foreign key or a name-matched link.
            /// </summary>
            public const string ConversationFk = "chat-conversation-fk";

            /// <summary>
            /// Column on the messages table holding the message timestamp. Must be
            /// date/time-typed (message ordering within a conversation).
            /// </summary>
            public const string CreatedAt = "chat-created-at";

            /// <summary>
            /// The only valid value of <see cref="Conversations"/> / <see cref="Messages"/>.
            /// Spelled <c>enabled</c> so the opt-in reads as a plain switch, matching
            /// <c>raw-sql: enabled</c> and the <c>history: enabled</c> token.
            /// </summary>
            public const string Enabled = "enabled";
        }

        /// <summary>
        /// Metadata keys for chat connectors — tables the chat module exposes to the
        /// LLM as Claude tools. A table opts in by naming its connector types:
        /// <c>explore</c> (read/query), <c>media</c> (serve an image/file column), and
        /// <c>plan</c> (gated writes from an approved plan). Configured like the
        /// tenant-filter convention:
        ///   "dbo.orders { chat-connector: explore,plan; chat-plan-operations: insert,update }"
        ///   "dbo.documents { chat-connector: media; chat-media-column: Image;
        ///                    chat-media-vision: enabled; chat-media-caption: Caption }"
        /// The metadata contract (<c>ChatConnectorConfig</c>) fails fast at model
        /// load; the generated tools are the built-in connectors: explore queries
        /// (<c>ExploreChatConnector</c>), media serving (<c>MediaChatConnector</c>),
        /// and confirmation-gated plan writes (<c>PlanChatConnector</c>).
        /// </summary>
        public static class ChatConnector
        {
            /// <summary>
            /// Table-level comma-separated list of connector type tokens
            /// (<see cref="TypeExplore"/> / <see cref="TypeMedia"/> / <see cref="TypePlan"/>).
            /// Presence of this key is what opts a table into the chat-connector surface.
            /// </summary>
            public const string Marker = "chat-connector";

            /// <summary>
            /// The image/file column a <see cref="TypeMedia"/> connector serves. Required
            /// when the media token is present. The serving mode is derived from the
            /// column's type — a binary-typed column serves bytes (binary mode), a
            /// string-typed column serves URLs (URL mode) — so there is no explicit
            /// mode key to fall out of sync with the schema.
            /// </summary>
            public const string MediaColumn = "chat-media-column";

            /// <summary>
            /// Opt-in flag sending the media content to the model as vision input.
            /// The only valid value is <see cref="Chat.Enabled"/>. Valid only alongside
            /// the <see cref="TypeMedia"/> token.
            /// </summary>
            public const string MediaVision = "chat-media-vision";

            /// <summary>
            /// Optional string-typed column carrying a caption/alt-text for the media
            /// column's content. Valid only alongside the <see cref="TypeMedia"/> token.
            /// </summary>
            public const string MediaCaption = "chat-media-caption";

            /// <summary>
            /// Comma-separated allow-list of write operations a <see cref="TypePlan"/>
            /// connector may perform: <c>insert</c>, <c>update</c>, <c>delete</c>
            /// (the <c>MutationType</c> names, case-insensitive). Required when the plan
            /// token is present — a plan connector allowing nothing gates nothing.
            /// <c>delete</c> is NEVER implied; it must be listed explicitly.
            /// </summary>
            public const string PlanOperations = "chat-plan-operations";

            /// <summary>
            /// Optional free-text feeding the generated Claude tool description for any
            /// connector type. Present-but-empty is rejected: a blank description is
            /// worse than the schema-derived default.
            /// </summary>
            public const string ToolDescription = "chat-tool-description";

            /// <summary>Read/query connector: the table is exposed as an explore tool.</summary>
            public const string TypeExplore = "explore";

            /// <summary>Media connector: the table serves an image/file column.</summary>
            public const string TypeMedia = "media";

            /// <summary>Plan connector: gated writes from an approved plan.</summary>
            public const string TypePlan = "plan";

            /// <summary>
            /// The recognized <see cref="Marker"/> type tokens. Used to fail fast on a
            /// typo'd token, which would otherwise expose the wrong tool — or none —
            /// with no error.
            /// </summary>
            public static readonly IReadOnlySet<string> KnownTypes =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    TypeExplore, TypeMedia, TypePlan,
                };
        }

        /// <summary>
        /// Metadata keys for the cross-dialect full-text search contract. A table opts in
        /// by listing the columns the <c>_search</c> operator matches against; nothing is
        /// searchable unless a table carries <see cref="Search"/>. Configured like the
        /// tenant-filter convention:
        ///   "dbo.articles { search: title,body; search-language: english }"
        /// Parsed into <c>FtsConfig</c> and validated at model load. A searchable table gets
        /// the <c>_search</c> table-filter argument, which each dialect lowers to its own
        /// full-text predicate (<c>ISqlDialect.SearchPredicate</c>).
        /// </summary>
        public static class Fts
        {
            /// <summary>
            /// Table-level comma-separated list of columns the <c>_search</c> operator
            /// matches against. Presence of this key is what opts a table into full-text
            /// search. Every named column must exist on the table and be a string type
            /// (a search over a non-text column is meaningless), and a duplicate is
            /// rejected rather than silently deduped.
            /// </summary>
            public const string Search = "search";

            /// <summary>
            /// Optional table-level text-search configuration name, e.g. <c>english</c>. Used on
            /// PostgreSQL only, where it is the configuration for <c>to_tsvector</c> and the query
            /// functions; when absent the server's default text-search configuration applies. SQL
            /// Server, MySQL and SQLite ignore it. Model load rejects a value that is not an
            /// unquoted identifier, optionally schema-qualified (<c>english</c>,
            /// <c>pg_catalog.simple</c>). Whether the configuration exists is not checked: on
            /// PostgreSQL an unknown configuration name fails each <c>_search</c> query.
            /// <para>Written into the SQL as a <c>'name'::regconfig</c> constant by
            /// <c>PostgresDialect.SearchPredicate</c>, so the planner can use a GIN index built
            /// on <c>to_tsvector('name', ...)</c>.</para>
            /// </summary>
            public const string SearchLanguage = "search-language";
        }

        /// <summary>
        /// Metadata keys for the Prometheus business-metric contract. A table opts in
        /// by declaring a metric — a name/help, a count and/or sum source over the
        /// table's rows, an optional label set drawn from the table's columns, and an
        /// optional bounded cardinality override. Nothing is exported unless a table
        /// carries <see cref="Name"/>. Configured like the tenant-filter convention:
        ///   "dbo.orders { metric-name: orders_total; metric-help: Orders placed;
        ///                 metric-count: enabled; metric-sum: Total; metric-labels: Status;
        ///                 metric-security-mode: per-tenant }"
        /// Parsed into <c>PrometheusMetricConfig</c> and validated at model load. The
        /// Prometheus exposition endpoint in <c>BifrostQL.Server</c> collects and serves the
        /// declared metrics.
        /// </summary>
        public static class Metrics
        {
            /// <summary>
            /// Table-level Prometheus metric name (the exposition series name). Presence of
            /// this key is what opts a table into the metric surface. Must match the
            /// Prometheus metric-name grammar (<c>[a-zA-Z_:][a-zA-Z0-9_:]*</c>); it is
            /// normalized deterministically to the exported name.
            /// </summary>
            public const string Name = "metric-name";

            /// <summary>
            /// Table-level human-readable HELP text emitted alongside the metric. Optional,
            /// but a present-but-empty value is rejected (a blank HELP is worse than none).
            /// </summary>
            public const string Help = "metric-help";

            /// <summary>
            /// Table-level count source. The only supported value is <c>enabled</c>, which
            /// counts every row (<c>COUNT(*)</c>); a column name fails model
            /// load, because a per-column non-null count is not supported. A metric must declare a
            /// count and/or a <see cref="Sum"/> source.
            /// </summary>
            public const string Count = "metric-count";

            /// <summary>
            /// Table-level sum source: names a numeric column summed into the metric
            /// (<c>SUM(column)</c>). The column must exist and be numeric. A metric must
            /// declare a <see cref="Count"/> and/or a sum source.
            /// </summary>
            public const string Sum = "metric-sum";

            /// <summary>
            /// Table-level comma-separated list of label columns. Each names a column that
            /// must exist and must not be field-encrypted — metric labels are cleartext
            /// exposition, so exposing an encrypted column as a label would leak it. Label
            /// names are normalized deterministically; two labels that normalize to the
            /// same exported name are a rejected collision.
            /// </summary>
            public const string Labels = "metric-labels";

            /// <summary>
            /// Optional table-level bounded cardinality override — the maximum number of
            /// distinct label-value series this metric may produce before collection caps
            /// it. Must be a positive integer.
            /// </summary>
            public const string MaxCardinality = "metric-max-cardinality";

            /// <summary>
            /// Table-level scrape-security mode: <c>aggregate</c> or <c>per-tenant</c>. Required
            /// when the table also carries <see cref="Security.TenantFilter"/> or
            /// <see cref="Policy.RowScope"/>; a missing or unrecognized value refuses model load.
            /// <c>aggregate</c> computes the metric under the scrape's configured service
            /// identity, so it covers the rows that identity can see. <c>per-tenant</c> does the
            /// same but needs the table's tenant-filter column listed in <see cref="Labels"/>, so
            /// every series carries its tenant. A metric that cannot meet its mode (no service
            /// identity configured, or <c>per-tenant</c> without the tenant column as a label) is
            /// left out of the scrape.
            /// <para>
            /// A scrape has no caller identity, so a row-scoped table with no chosen mode would
            /// export a cross-tenant total. Enforced at scrape time by
            /// <c>PrometheusScrapeScopeResolver</c>.
            /// </para>
            /// </summary>
            public const string SecurityMode = "metric-security-mode";

            /// <summary>The <see cref="Count"/> token meaning <c>COUNT(*)</c> over all rows.</summary>
            public const string CountAll = "enabled";

            /// <summary>Explicitly export a cross-tenant aggregate (operator acknowledges the exposure).</summary>
            public const string SecurityModeAggregate = "aggregate";

            /// <summary>Emit the tenant scope as a label dimension — one series per tenant.</summary>
            public const string SecurityModePerTenant = "per-tenant";

            /// <summary>
            /// The recognized <see cref="SecurityMode"/> values. A tenant-scoped table
            /// declaring a metric must name one of these; an unrecognized value would
            /// otherwise read as "no explicit mode" and expose an ambient aggregate.
            /// </summary>
            public static readonly IReadOnlySet<string> SecurityModes =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    SecurityModeAggregate, SecurityModePerTenant,
                };

            /// <summary>
            /// Database types accepted for a <see cref="Sum"/> source column across the
            /// supported dialects. Summing a non-numeric column is a configuration error
            /// the validator rejects at model load.
            /// </summary>
            public static readonly IReadOnlySet<string> NumericColumnTypes =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "int", "integer", "bigint", "smallint", "tinyint", "mediumint",
                    "int2", "int4", "int8",
                    "serial", "bigserial", "smallserial",
                    "decimal", "numeric", "dec", "fixed", "money", "smallmoney",
                    "float", "real", "double", "double precision",
                };
        }

        /// <summary>
        /// Metadata keys for the approval / pending-change gate. A table opts in by declaring
        /// <see cref="Approval"/>; a write to a gated table is diverted into a pending_changes
        /// row (state <c>pending</c>) that an <see cref="ApproverRole"/> holder must approve
        /// before it applies. Configured like the tenant-filter convention:
        ///   "dbo.orders { approval: enabled; approver-role: manager; self-approve: false }"
        /// Parsed into <c>ApprovalConfig</c> and validated at model load. The pending_changes
        /// state model is pinned through the <see cref="StateMachine"/> module, and
        /// <c>ApprovalInterceptMutationHook</c> diverts a gated write.
        /// </summary>
        public static class Approval
        {
            /// <summary>
            /// Table-level switch holding the table's writes for approval: each write is stored as a
            /// pending change instead of being applied. The value must be <c>enabled</c>; any other
            /// value, including an empty one, fails model load. Requires <c>approver-role</c>.
            /// <para>
            /// Presence with that value is what diverts a write into a pending_changes row. A
            /// silently-ignored <c>approval</c> key would apply writes ungated, the fail-open
            /// direction this gate exists to close, so <c>ApprovalConfig.FromTable</c> refuses
            /// every other spelling.
            /// </para>
            /// </summary>
            public const string Marker = "approval";

            /// <summary>
            /// Table-level role name whose holder may approve a pending change on this table.
            /// REQUIRED when <see cref="Marker"/> is present: an approval gate with no
            /// approver is fail-open (nobody can approve, or worse, anybody can) and must not
            /// load. There is no implicit/default approver role ever.
            /// <para>
            /// Also required with <c>hold-events: until-approved</c>, where the holder may approve or
            /// reject the held change. Refused at model load on a table that has neither key.
            /// </para>
            /// </summary>
            public const string ApproverRole = "approver-role";

            /// <summary>
            /// Table-level flag controlling whether the change's requester may approve their
            /// own pending change (when they also hold the <see cref="ApproverRole"/>).
            /// Defaults to <c>true</c>. Accepts <c>true</c>, <c>yes</c>, <c>on</c>, <c>1</c>,
            /// <c>enabled</c> or <c>false</c>, <c>no</c>, <c>off</c>, <c>0</c>, <c>disabled</c>
            /// (case-insensitive); any other value refuses model load. It also covers approving and
            /// rejecting a change held by <c>hold-events: until-approved</c>, and is refused at model
            /// load on a table with neither <c>approval: enabled</c> nor that hold.
            /// <para>The tokens are <see cref="TrueValues"/> and <see cref="FalseValues"/>.</para>
            /// </summary>
            public const string SelfApprove = "self-approve";

            /// <summary>
            /// The only valid value of <see cref="Marker"/>. Spelled <c>enabled</c> so the
            /// opt-in reads as a plain switch, matching <c>raw-sql: enabled</c> and
            /// <c>history: enabled</c>.
            /// </summary>
            public const string Enabled = "enabled";

            /// <summary>Recognized truthy tokens for <see cref="SelfApprove"/>.</summary>
            public static readonly IReadOnlySet<string> TrueValues =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "true", "yes", "on", "1", "enabled",
                };

            /// <summary>Recognized falsy tokens for <see cref="SelfApprove"/>.</summary>
            public static readonly IReadOnlySet<string> FalseValues =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "false", "no", "off", "0", "disabled",
                };
        }

        /// <summary>
        /// Metadata keys for the opt-in LDAP directory front door. A model opts in by
        /// declaring a base DN; a table opts in by declaring the objectClass(es) its rows
        /// present as, a DN template that names each entry, and the attribute→column
        /// mappings a directory search returns. Configured like the tenant-filter
        /// convention:
        ///   ":root { ldap-base-dn: dc=example,dc=com }"
        ///   "dbo.users { ldap-object-class: inetOrgPerson; ldap-dn-template: uid={username},ou=people;
        ///                ldap-attributes: uid=username,cn=full_name,mail=email;
        ///                ldap-credential: password_hash }"
        ///   "dbo.groups { ldap-object-class: groupOfNames; ldap-dn-template: cn={name},ou=groups;
        ///                 ldap-attributes: cn=name; ldap-member: members }"
        /// Parsed into <c>LdapMappingConfig</c> and validated at model load (DN and schema),
        /// with the deterministic RootDSE/subschema model in <c>LdapDirectoryModel</c>. The LDAP
        /// listener in <c>BifrostQL.Server</c> serves bind and search over it.
        /// </summary>
        public static class Ldap
        {
            /// <summary>
            /// Model-level base DN under which every mapped entry is published
            /// (e.g. <c>dc=example,dc=com</c>). Required once any table opts into the
            /// directory; a mapped model with no base DN has nowhere to root its entries.
            /// </summary>
            public const string BaseDn = "ldap-base-dn";

            /// <summary>
            /// Table-level comma-separated list of objectClasses the table's rows present
            /// as (e.g. <c>inetOrgPerson</c>, <c>groupOfNames</c>). Presence of this key is
            /// what opts a table into the directory; a present-but-empty value is rejected.
            /// </summary>
            public const string ObjectClass = "ldap-object-class";

            /// <summary>
            /// Table-level DN template, RELATIVE to <see cref="BaseDn"/>, naming each entry
            /// (e.g. <c>uid={username},ou=people</c>). The first (leftmost) component is the
            /// RDN: <c>attr={column}</c>, whose attribute is the entry's naming attribute and
            /// whose <c>{column}</c> placeholder supplies the RDN value. Every remaining
            /// component is a static <c>attr=value</c> path. Required on a mapped table.
            /// </summary>
            public const string DnTemplate = "ldap-dn-template";

            /// <summary>
            /// Table-level comma-separated attribute→column mappings the directory returns
            /// (e.g. <c>uid=username,cn=full_name,mail=email</c>). Each entry is
            /// <c>attribute=column</c>; the column must exist and its type must be compatible
            /// with the attribute's LDAP syntax. The naming attribute from
            /// <see cref="DnTemplate"/> must appear here so a search can return it. Required
            /// on a mapped table.
            /// </summary>
            public const string Attributes = "ldap-attributes";

            /// <summary>
            /// Table-level column holding the credential verifier (a password hash) used by
            /// simple bind. It is used for bind verification ONLY and is NEVER exposed as a
            /// searchable or returned attribute — the mapping is rejected at model load if
            /// this column also appears as a source in <see cref="Attributes"/>.
            /// </summary>
            public const string Credential = "ldap-credential";

            /// <summary>
            /// Table-level name of the relationship whose target rows are the entry's group
            /// members (a multi-link or many-to-many named on this table). The members are
            /// surfaced as the <see cref="MemberAttributeName"/> attribute, each value the
            /// member entry's DN. The target table must itself be LDAP-mapped so its DN can
            /// be constructed. A composite-key relationship is not supported and refuses model
            /// load.
            /// </summary>
            public const string Member = "ldap-member";

            /// <summary>
            /// The synthesized attribute name carrying group membership DNs, following the
            /// <c>groupOfNames</c> convention. The name is fixed.
            /// </summary>
            public const string MemberAttributeName = "member";
        }
    }
}
