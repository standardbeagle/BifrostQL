namespace BifrostQL.Server.Resp
{
    /// <summary>
    /// Wire constants for the Redis serialization protocol (RESP2 + the RESP3 additions
    /// negotiated by <c>HELLO 3</c>) and the plumbing command surface this front door's
    /// slice-1 connection loop understands. Only the type markers, caps, command names and
    /// canonical reply/error strings the handshake+auth phase exchanges are named here; the
    /// data command surface (GET/SET/HGETALL/SCAN…) attaches at the dispatch seam in later
    /// slices.
    ///
    /// <para>Reference: RESP2/RESP3 spec. Every reply is a type byte followed by a
    /// <c>\r\n</c>-terminated payload; aggregates prefix an element count. No magic
    /// strings elsewhere — codec, connection loop and commands all read from here.</para>
    /// </summary>
    internal static class RespProtocol
    {
        // ---- RESP2 type markers ----
        public const byte SimpleString = (byte)'+';
        public const byte Error = (byte)'-';
        public const byte Integer = (byte)':';
        public const byte BulkString = (byte)'$';
        public const byte Array = (byte)'*';

        // ---- RESP3 additional type markers (only sent to a RESP3-negotiated client) ----
        public const byte Null = (byte)'_';
        public const byte Boolean = (byte)'#';
        public const byte Double = (byte)',';
        public const byte BigNumber = (byte)'(';
        public const byte VerbatimString = (byte)'=';
        public const byte Map = (byte)'%';
        public const byte Set = (byte)'~';
        public const byte Push = (byte)'>';

        /// <summary>The length sentinel for a RESP2 null bulk string / null array (<c>$-1</c> / <c>*-1</c>).</summary>
        public const int NullLength = -1;

        public const byte Cr = (byte)'\r';
        public const byte Lf = (byte)'\n';

        // ---- Negotiated protocol versions ----
        public const int Resp2 = 2;
        public const int Resp3 = 3;

        // ---- Plumbing command names (dispatched case-insensitively; store the canonical upper form) ----
        public const string Ping = "PING";
        public const string Hello = "HELLO";
        public const string Auth = "AUTH";
        public const string Select = "SELECT";
        public const string Info = "INFO";
        public const string Quit = "QUIT";
        public const string Reset = "RESET";
        public const string Command = "COMMAND";
        public const string Client = "CLIENT";

        /// <summary><c>ECHO &lt;message&gt;</c> — returns the message verbatim. Redis clients (StackExchange.Redis)
        /// use ECHO as the connection tracer during the handshake, so it is core plumbing, not a data command.</summary>
        public const string Echo = "ECHO";

        // ---- Data command names (slice 2 read surface; dispatched at the IRespCommandHandler seam) ----
        public const string Get = "GET";
        public const string MGet = "MGET";
        public const string Exists = "EXISTS";
        public const string Type = "TYPE";

        // ---- Hash command names (slice 3: a row projected as a field/value hash) ----
        /// <summary><c>HGETALL &lt;table&gt;:&lt;pk…&gt;</c> — the whole row as a field/value hash.</summary>
        public const string HGetAll = "HGETALL";

        /// <summary><c>HGET &lt;table&gt;:&lt;pk…&gt; &lt;field&gt;</c> — one visible column's value.</summary>
        public const string HGet = "HGET";

        /// <summary><c>HMGET &lt;table&gt;:&lt;pk…&gt; &lt;field&gt; [&lt;field&gt; …]</c> — several visible columns' values.</summary>
        public const string HMGet = "HMGET";

        // ---- Cursor-scan command (slice 4: PK enumeration over a table) ----
        /// <summary><c>SCAN &lt;cursor&gt; MATCH &lt;table&gt;:* [COUNT n] [TYPE t]</c> — cursor-paginated PK enumeration.</summary>
        public const string Scan = "SCAN";

        // ---- Write command names (slice 5: opt-in row mutation through IMutationIntentExecutor) ----
        /// <summary><c>SET &lt;table&gt;:&lt;pk…&gt; &lt;json&gt;</c> — update a row's columns from a JSON object.</summary>
        public const string SetCommand = "SET";

        /// <summary><c>HSET &lt;table&gt;:&lt;pk…&gt; &lt;field&gt; &lt;value&gt; […]</c> — update named columns of a row.</summary>
        public const string HSet = "HSET";

        /// <summary><c>HMSET &lt;table&gt;:&lt;pk…&gt; &lt;field&gt; &lt;value&gt; …</c> — HSET answering <c>+OK</c>.</summary>
        public const string HMSet = "HMSET";

        /// <summary><c>DEL &lt;key&gt; […]</c> — delete the addressed rows.</summary>
        public const string Del = "DEL";

        /// <summary><c>MSET &lt;table&gt;:&lt;pk…&gt; &lt;json&gt; […]</c> — update many rows' columns, one batch per table.</summary>
        public const string MSet = "MSET";

        /// <summary>SCAN option keyword: the glob that names the table to enumerate (only <c>&lt;table&gt;:*</c> is supported).</summary>
        public const string ScanMatchOption = "MATCH";

        /// <summary>SCAN option keyword: the caller's page-size hint, capped at <see cref="MaxScanPageSize"/>.</summary>
        public const string ScanCountOption = "COUNT";

        /// <summary>SCAN option keyword: a Redis type filter — accepted and ignored (a Bifrost row has no single Redis type).</summary>
        public const string ScanTypeOption = "TYPE";

        /// <summary>The <c>&lt;table&gt;:*</c> suffix that is the only MATCH pattern this front door supports.</summary>
        public const string ScanWildcardSuffix = ":*";

        /// <summary>The Redis SCAN start/terminal cursor sentinel: iteration begins at <c>0</c> and ends when the reply is <c>0</c>.</summary>
        public const string ScanStartCursor = "0";

        /// <summary>Default page size when the caller supplies no COUNT (Redis' own SCAN default).</summary>
        public const int DefaultScanPageSize = 10;

        /// <summary>Hard upper bound on a single SCAN page — COUNT is a hint, capped here to bound per-page latency/memory.</summary>
        public const int MaxScanPageSize = 1000;

        /// <summary>
        /// The Redis key-space separator. A data-command key is addressed as
        /// <c>&lt;table&gt;:&lt;pk1&gt;[:&lt;pk2&gt;…]</c>; the first segment is the table and the
        /// remaining segments are the primary-key values in schema order. A key value that itself
        /// contains this separator cannot be addressed — it splits into the wrong segment count and
        /// is refused, mirroring the Redis keyspace convention (callers encode such values).
        /// </summary>
        public const char KeySeparator = ':';

        // ---- HELLO option keywords ----
        public const string HelloAuthOption = "AUTH";
        public const string HelloSetNameOption = "SETNAME";

        /// <summary>The implicit username an <c>AUTH &lt;password&gt;</c> (no username) authenticates as, per Redis.</summary>
        public const string DefaultUser = "default";

        // ---- Canonical replies ----
        public const string Pong = "PONG";
        public const string Ok = "OK";
        public const string ResetReply = "RESET";

        // ---- TYPE command replies (a Bifrost row is modeled as a JSON string value) ----
        /// <summary>TYPE reply for an existing, visible row: it is exposed as a JSON string value.</summary>
        public const string TypeString = "string";

        /// <summary>TYPE reply for a missing key OR a row the caller's identity cannot see (indistinguishable).</summary>
        public const string TypeNone = "none";

        // ---- Canonical error strings (first token is the Redis error code) ----
        /// <summary>Refusal for a command that needs an established identity before AUTH.</summary>
        public const string NoAuthError = "NOAUTH Authentication required.";

        /// <summary>Refusal for a bad username/password pair — Redis' verbatim WRONGPASS wording.</summary>
        public const string WrongPassError =
            "WRONGPASS invalid username-password pair or user is disabled.";

        /// <summary>
        /// Refusal once a source or an account has spent its authentication-attempt budget for the
        /// current window. Deliberately identical whatever the account is — and whatever the
        /// password is — so it cannot be read as a signal about which logins exist.
        /// </summary>
        public const string AuthRateLimitedError =
            "ERR too many authentication attempts; try again later.";

        /// <summary>Refusal when HELLO is issued unauthenticated on an auth-required front door.</summary>
        public const string HelloNoAuthError =
            "NOAUTH HELLO must be called with the client already authenticated, otherwise the " +
            "HELLO <proto> AUTH <user> <pass> option can be used to authenticate the client and " +
            "select the RESP protocol version at the same time.";

        /// <summary>Refusal for an unsupported RESP protocol version in HELLO.</summary>
        public const string NoProtoError =
            "NOPROTO unsupported protocol version";

        /// <summary>Refusal for a SELECT index this single-namespace front door does not expose.</summary>
        public const string DbIndexOutOfRangeError = "ERR DB index is out of range";

        /// <summary>
        /// Refusal for a credential-bearing command (AUTH / HELLO … AUTH) over a non-confidential
        /// transport, raised BEFORE the credential is resolved or compared. The text names the
        /// transport only — never whether an account exists — so a cleartext peer cannot use it
        /// as an enumeration oracle (mirrors the LDAP confidentiality gate).
        /// </summary>
        public const string CleartextAuthRefusedError =
            "ERR a credentialed AUTH requires a confidential transport (configure ServerCertificate on the listener, or set AllowCleartextAuth for development)";

        /// <summary>Generic, client-safe wording for a wire-framing / protocol violation before the connection closes.</summary>
        public const string ProtocolErrorPrefix = "ERR Protocol error: ";

        /// <summary>
        /// The one detail an unauthenticated frame refused for its shape or size carries, after
        /// <see cref="ProtocolErrorPrefix"/>. Fixed text: it never quotes the client's bytes and
        /// never says which limit tripped.
        /// </summary>
        public const string PreAuthFrameRefusedDetail = "unauthenticated command frame refused.";

        /// <summary>
        /// Most elements an unauthenticated command frame may carry. The longest command an
        /// unauthenticated session can legitimately send is
        /// <c>HELLO 3 AUTH user pass SETNAME name</c>: seven elements.
        /// </summary>
        public const int MaxPreAuthCommandElements = 7;

        /// <summary>
        /// Smallest <see cref="RespWireOptions.MaxPreAuthFrameLength"/> the listener accepts. The
        /// framing of the seven-element <c>HELLO … AUTH … SETNAME</c> command is about 70 bytes;
        /// 512 leaves over 400 bytes for the user name, password and client name together.
        /// </summary>
        public const int MinPreAuthFrameLength = 512;

        /// <summary>The Redis generic-error prefix for a client-facing, honestly-worded command error.</summary>
        public const string ErrPrefix = "ERR ";

        /// <summary>
        /// Refusal for a write command (SET/MSET/HSET/HMSET/DEL) while the write surface is disabled — the
        /// default posture (<see cref="RespWireOptions.EnableWrites"/> is false). Honest and clean:
        /// the command executes nothing and no mutation intent is ever built.
        /// </summary>
        public const string WritesDisabledError = "ERR write commands are disabled";

        /// <summary>
        /// Sanitized, client-safe wording for an unexpected server-side failure while executing a data
        /// command. The real exception is logged server-side; its message never reaches the wire, per the
        /// protocol-adapter security invariant that Bifrost-internal exception text is untrusted on any
        /// client-facing wire (it can carry schema/driver detail).
        /// </summary>
        public const string InternalError = "ERR internal error";

        /// <summary>
        /// Refusal for a command carrying a value its column cannot hold (text into a number column,
        /// a malformed date). The caller's to fix, so not <see cref="InternalError"/>; fixed and
        /// identifier-free like every other error here.
        /// </summary>
        public const string InvalidValueError = "ERR a value in the command is not valid for its column";

        /// <summary>
        /// Refusal for a write a database constraint or trigger rejected: a duplicate key, a missing
        /// or still-referenced related row, a failed check. Fixed and identifier-free.
        /// </summary>
        public const string ConstraintError = "ERR the write conflicts with a constraint or with the stored data";

        /// <summary>A write rolled back to end a deadlock: nothing was saved, and it can be sent again.</summary>
        public const string SaveConflictError = "TRYAGAIN " + BifrostQL.Core.Resolvers.BifrostExecutionError.SaveConflictMessage;

        /// <summary>A command whose database statement ran past its time limit.</summary>
        public const string StatementTimeoutError = "ERR " + BifrostQL.Core.Resolvers.BifrostExecutionError.StatementTimeoutMessage;

        /// <summary>
        /// Refusal for a command the authorization policy denied. Uses Redis's own
        /// <c>-NOPERM</c> prefix, which clients already treat as a terminal permission
        /// failure rather than a retryable server fault. Deliberately identifier-free: the
        /// caller learns the category of the refusal, never which table or column it was
        /// denied, so the error cannot enumerate a schema the caller cannot read.
        /// </summary>
        public const string AccessDeniedError = "NOPERM this user has no permissions to access the requested resource";

        /// <summary>
        /// Refusal for a read a schema reload overtook: it was built against the model the
        /// endpoint served when the command started, and a reload swapped in a new one before it
        /// reached the database, so nothing ran. Uses Redis's <c>-TRYAGAIN</c> prefix, which
        /// clients treat as retryable, followed by the core's fixed, identifier-free text.
        /// </summary>
        public const string SchemaReloadedError = "TRYAGAIN " + BifrostQL.Core.Resolvers.QueryIntentExecutor.StaleModelMessage;

        /// <summary>
        /// Refusal for a connection arriving when <see cref="RespWireOptions.MaxConnections"/> is
        /// already reached. Written on the raw socket at ACCEPT — before the codec reads a byte and
        /// before AUTH — then the connection closes. Redis answers over-limit clients with
        /// <c>-ERR max number of clients reached</c>; the wording matches so existing client
        /// handling and operator runbooks apply unchanged.
        /// </summary>
        public const string TooManyConnectionsError = "ERR max number of clients reached";

        /// <summary>
        /// The Redis-compatible unknown-command error: names the command and echoes the arguments that
        /// followed, so a client (redis-cli, StackExchange.Redis) gets the same actionable guidance a real
        /// Redis sends — <c>ERR unknown command 'FOO', with args beginning with: 'a', 'b'</c>. The command
        /// name is quoted (never dispatched), so this can neither hang the loop nor leak internals.
        /// The echo is capped at <see cref="MaxEchoedChars"/> characters for the name and as many for
        /// the arguments, as Redis caps it: the reply is written before authentication, and an
        /// uncapped echo let one frame of up to MaxFrameLength bytes draw a reply as large.
        /// </summary>
        public static string UnknownCommand(IReadOnlyList<string> arguments)
        {
            var args = new System.Text.StringBuilder();
            for (var i = 1; i < arguments.Count && args.Length < MaxEchoedChars; i++)
            {
                if (i > 1)
                    args.Append(", ");
                args.Append('\'').Append(Clip(arguments[i], MaxEchoedChars - args.Length)).Append('\'');
            }
            return $"ERR unknown command '{Clip(arguments[0], MaxEchoedChars)}', with args beginning with: {args}";
        }

        /// <summary>How much of a caller's command name, and of its arguments, an error echoes.</summary>
        public const int MaxEchoedChars = 128;

        private static string Clip(string value, int max) =>
            value.Length <= max ? value : value[..Math.Max(max, 0)];

        /// <summary>The Redis wrong-argument-count error for <paramref name="command"/> (lower-cased, quoted).</summary>
        public static string WrongArgCount(string command) =>
            $"ERR wrong number of arguments for '{command.ToLowerInvariant()}' command";

        // ---- HELLO server-info map keys ----
        public const string HelloServer = "server";
        public const string HelloVersion = "version";
        public const string HelloProto = "proto";
        public const string HelloId = "id";
        public const string HelloMode = "mode";
        public const string HelloRole = "role";
        public const string HelloModules = "modules";

        /// <summary>Server identity advertised in HELLO / INFO. Honest — this is not a real Redis.</summary>
        public const string ServerName = "bifrostql";
        /// <summary>
        /// The Redis version HELLO and INFO report. Clients choose commands by it, so it claims no
        /// more than is served: 2.8 is where StackExchange.Redis starts listing keys with SCAN
        /// instead of KEYS, and below 4.0 it deletes with DEL rather than UNLINK (from 6.0 it also
        /// expects commands this front door lacks, such as GETDEL). redis-cli reads it only to
        /// filter its interactive help hints. Raising it means serving what the client then sends.
        /// </summary>
        public const string ServerVersion = "2.8.0";
        public const string ServerMode = "standalone";
        public const string ServerRole = "master";
    }
}
