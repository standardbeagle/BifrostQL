using System.Net;
using System.Security.Cryptography.X509Certificates;

namespace BifrostQL.Server.Ldap
{
    /// <summary>
    /// Configuration for the LDAPv3 protocol front door. The front door is opt-in — it exists only
    /// when a host calls <c>AddBifrostLdap</c>. It serves simple bind, search, StartTLS/LDAPS,
    /// Unbind and Abandon; SASL and every write verb are non-goals, answered with
    /// <c>unwillingToPerform</c> rather than left to hang.
    ///
    /// <para>Every limit here is a pre-auth DoS guard on an unauthenticated wire; the defaults are
    /// generous for real LDAP traffic yet reject the pathological inputs those guards exist for.</para>
    /// </summary>
    public sealed class LdapWireOptions
    {
        /// <summary>TCP port the front door listens on. Default 389 (the LDAP port).</summary>
        public int Port { get; set; } = 389;

        /// <summary>
        /// Address the front door binds. Default <see cref="IPAddress.Loopback"/>: an undeclared
        /// exposure posture IS loopback, so merely registering this database front door never
        /// publishes it to every network the host sits on. Widening it (loopback -> LAN -> public) is
        /// an operator decision that has to be written down here. See AGENTS.md "Listener exposure
        /// posture".
        /// </summary>
        public IPAddress BindAddress { get; set; } = IPAddress.Loopback;

        /// <summary>
        /// Hard cap on the byte length of a single LDAPMessage, applied on the UNAUTHENTICATED path.
        /// A definite-length prefix beyond this is refused with a protocol error BEFORE the body
        /// buffer is allocated, so a hostile length prefix cannot force a giant allocation. Default 1 MiB.
        /// </summary>
        public int MaxMessageLength { get; set; } = 1 << 20;

        /// <summary>
        /// Hard cap on how deeply a search filter may nest (<c>and</c>/<c>or</c>/<c>not</c>). The
        /// filter decoder consumes one physical stack frame per level and, because the whole message
        /// is already buffered, the recursion is synchronous — an unguarded decoder would grow the
        /// stack without bound on a deeply-nested filter until an uncatchable
        /// <c>StackOverflowException</c> tore down the whole host process. The decoder refuses to
        /// descend past this cap, raising a clean protocol error instead. Default 32: real filters
        /// nest only a handful deep, so 32 is generous headroom while a chain that deep is hostile.
        /// </summary>
        public int MaxNestingDepth { get; set; } = 32;

        /// <summary>
        /// Hard cap on the total number of filter nodes in one SearchRequest, bounding CPU / list
        /// growth within an already size-capped message. Default 1024.
        /// </summary>
        public int MaxFilterComponents { get; set; } = 1024;

        /// <summary>Hard cap on the number of attributes a single SearchRequest may request. Default 1024.</summary>
        public int MaxSearchAttributes { get; set; } = 1024;

        /// <summary>
        /// Maximum number of concurrent connections across the whole front door — BOTH the cleartext
        /// and LDAPS listeners, so opening the second port does not double the ceiling. The N+1th
        /// connection is refused cleanly and closed — never left to crash or hang — enforced
        /// lock-free by <see cref="LdapConnectionLimiter"/>. Default 100, matching the pgwire and RESP
        /// listeners: these caps bound what an unauthenticated peer can make the host hold, so they
        /// are set per front door, not per protocol's taste.
        /// </summary>
        public int MaxConnections { get; set; } = 100;

        /// <summary>
        /// How long a connection may sit idle (no complete message received) before it is closed.
        /// Bounds a peer that opens a socket and stalls, holding a connection slot indefinitely.
        /// Default 5 minutes.
        /// </summary>
        public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Longest a single response write or flush may stall on a peer that is not reading. Without
        /// it a client could send searches and never read the entries: the server's flush waits on a
        /// full transport window and holds the connection slot past both
        /// <see cref="AuthenticationTimeout"/> and <see cref="IdleTimeout"/>. Before a credentialed
        /// bind the write is ALSO cut at the remaining pre-auth budget. A stall bound, not a response
        /// budget: a search result that keeps draining keeps going. Must be positive. Default 1 minute.
        /// </summary>
        public TimeSpan WriteTimeout { get; set; } = TimeSpan.FromMinutes(1);

        /// <summary>
        /// Registered BifrostQL endpoint path whose directory model this front door serves.
        /// Null selects the single registered endpoint.
        /// </summary>
        public string? Endpoint { get; set; }

        // ---- search execution ----

        /// <summary>
        /// Hard ceiling on the entries ONE search may return, applied whatever the client asked
        /// for. A client's own <c>sizeLimit</c> can only narrow this, never raise it, so an
        /// authenticated peer cannot turn a single request into an unbounded read. A search that
        /// reaches the ceiling answers <c>sizeLimitExceeded</c> with the entries found so far.
        /// Default 1000.
        /// </summary>
        public int MaxSearchResults { get; set; } = 1000;

        /// <summary>
        /// Largest page a client may request through the paged-results control. A larger request is
        /// silently narrowed to this — narrowing a page size costs the client only another round
        /// trip, whereas honouring it would let the control bypass <see cref="MaxSearchResults"/>.
        /// Default 500.
        /// </summary>
        public int MaxPageSize { get; set; } = 500;

        /// <summary>
        /// Rows fetched from the query pipeline per round trip while filling a page. The filter
        /// pushdown is a sound OVER-approximation, so some fetched rows are dropped by the exact
        /// evaluation and a page may need more than one batch. Default 200.
        /// </summary>
        public int SearchBatchSize { get; set; } = 200;

        /// <summary>
        /// Wall-clock ceiling on ONE search, whatever the client's <c>timeLimit</c> asked for. A
        /// client can only narrow it. A search that runs out of time answers
        /// <c>timeLimitExceeded</c> rather than holding the connection. Default 30 seconds.
        /// </summary>
        public TimeSpan MaxSearchDuration { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Hard cap on the member DNs resolved for ONE group entry. Group membership is a fan-out:
        /// without a bound, a single search over a large group table multiplies into an
        /// arbitrarily large read. A group with more members than this returns
        /// <c>adminLimitExceeded</c> for the search rather than a silently truncated member list —
        /// a truncated list would misreport who is in the group. Default 1000.
        /// </summary>
        public int MaxMembersPerEntry { get; set; } = 1000;

        /// <summary>
        /// Hard cap on the <c>member</c> and <c>memberOf</c> values ONE search request resolves,
        /// summed over every entry, both attributes and every group family. The per-entry bound
        /// alone still lets a page of <see cref="MaxSearchResults"/> groups resolve
        /// <c>MaxSearchResults × MaxMembersPerEntry</c> values. Each membership read is limited to
        /// what is left of this total before its rows are consumed; a search that would exceed it
        /// returns <c>adminLimitExceeded</c> rather than a silently truncated member list.
        /// Default 10000. Must be at least 1.
        /// </summary>
        public int MaxMembershipValuesPerSearch { get; set; } = 10_000;

        /// <summary>
        /// Whether an entry publishes the reverse <c>memberOf</c> attribute. Off by default: it
        /// costs an extra bounded query per search and most clients do not read it.
        /// </summary>
        public bool MemberOfEnabled { get; set; }

        /// <summary>
        /// Secret keying the HMAC over paged-results cookies. Leaving it unset generates a random
        /// per-process key, which is safe but invalidates outstanding cookies whenever the process
        /// restarts or across instances behind a load balancer — set it explicitly for either.
        /// </summary>
        public string? PagedResultsCookieSecret { get; set; }

        /// <summary>
        /// How long a paged-results cookie stays valid. A stale cookie is refused exactly like a
        /// forged one, so the window bounds how long a leaked cookie is worth anything.
        /// Default 10 minutes.
        /// </summary>
        public TimeSpan PagedResultsCookieTtl { get; set; } = TimeSpan.FromMinutes(10);

        // ---- bind authentication (slice 3) ----

        /// <summary>
        /// Whether an anonymous bind (zero-length DN + zero-length password) is admitted. Default
        /// FALSE (fail-closed): an anonymous bind is refused with invalidCredentials unless a
        /// deployment explicitly opts in. When enabled, an admitted anonymous session may read only the
        /// RootDSE / subschema until a later policy explicitly grants data search (criterion 4).
        /// </summary>
        public bool AnonymousBindEnabled { get; set; }

        /// <summary>
        /// Hard cap on the byte length of a presented simple-bind password. A password beyond this is
        /// refused BEFORE it reaches the adaptive password hasher, so an oversized password cannot be
        /// weaponized as a hash-DoS (criterion 3). Default 4096 bytes — far above any real password,
        /// yet a bound.
        /// </summary>
        public int MaxPasswordLength { get; set; } = 4096;

        /// <summary>
        /// Failed binds admitted from one address within <see cref="BindRateLimitWindow"/>, over all
        /// accounts, before further binds from it are refused. A successful bind does not count, nor does
        /// one the credential store gave no answer for; one still being verified does until it ends.
        /// Default 100.
        /// Counted this way in versions after NuGet <c>0.4.1326</c>.
        /// </summary>
        public int MaxBindAttemptsPerSource { get; set; } = 100;

        /// <summary>
        /// Failed binds admitted from one address to one bind DN within
        /// <see cref="BindRateLimitWindow"/> before that address's further binds to that DN are
        /// refused. Other addresses keep their own count. A successful bind does not count. Default 10.
        /// Counted this way in versions after NuGet <c>0.4.1326</c>.
        /// <para>A bind still being verified counts too, until the address has signed in to the DN; from
        /// then on only finished failures do, and <see cref="MaxBindAttemptsPerSource"/> bounds how many
        /// run at once.</para>
        /// </summary>
        public int MaxBindAttemptsPerAccount { get; set; } = 10;

        /// <summary>
        /// Failed binds admitted to one bind DN from all addresses together within
        /// <see cref="BindRateLimitWindow"/> before binds to that DN are refused. An address that
        /// signed in to the DN in the last 24 hours is not refused by this limit. That is remembered in
        /// memory, so after a restart an address has to sign in once more. Default 100.
        /// In versions after NuGet <c>0.4.1326</c>.
        /// </summary>
        public int MaxBindAttemptsPerAccountAcrossSources { get; set; } = 100;

        /// <summary>The fixed window over which the three bind limits are counted. Default 1 minute.</summary>
        public TimeSpan BindRateLimitWindow { get; set; } = TimeSpan.FromMinutes(1);

        /// <summary>
        /// Pre-auth deadline: how long a connection may stay UNAUTHENTICATED before it is closed. The
        /// admission slot is taken at accept, so a peer that never authenticates would otherwise hold
        /// it for the whole <see cref="IdleTimeout"/> window while failing binds keep the connection
        /// non-idle — an unauthenticated slot-exhaustion vector the idle timeout does not cover. Once
        /// a CREDENTIALED bind succeeds the session is bounded by <see cref="IdleTimeout"/> instead.
        /// The deadline is fixed at accept: an ANONYMOUS bind neither retires nor re-arms it (anonymous
        /// binds are not rate limited, so a per-bind window could be renewed forever), so a
        /// credential-less peer holds a slot no longer than one that never bound. Default 30
        /// seconds, matching the pgwire handshake and RESP authentication deadlines.
        /// </summary>
        public TimeSpan AuthenticationTimeout { get; set; } = TimeSpan.FromSeconds(30);

        // ---- transport security ----

        /// <summary>
        /// DEVELOPMENT ONLY. When true, a credentialed simple bind is admitted on a CLEARTEXT
        /// connection — the presented password crosses the wire in the clear, readable by anything on
        /// the path. Default FALSE: without LDAPS or a completed StartTLS, a credentialed bind is
        /// refused with <c>confidentialityRequired</c> before the credential is read.
        ///
        /// <para>Enabling it is a deliberate posture change and is announced with a startup WARNING;
        /// it is never inferred from a missing certificate, because a silent cleartext fallback is
        /// exactly the downgrade the gate exists to prevent.</para>
        /// </summary>
        public bool AllowInsecureSimpleBind { get; set; }

        /// <summary>
        /// The server certificate presented on the LDAPS listener and by a StartTLS upgrade. One
        /// certificate serves both surfaces so they cannot diverge. Takes precedence over
        /// <see cref="TlsCertificatePath"/>; leaving both unset means a cleartext-only front door,
        /// where StartTLS is answered <c>unavailable</c> and every credentialed bind is refused.
        /// </summary>
        public X509Certificate2? ServerCertificate { get; set; }

        /// <summary>
        /// Path to a PKCS#12 (.pfx) file holding the server certificate AND its private key, used
        /// when <see cref="ServerCertificate"/> is not supplied. A path that cannot be loaded aborts
        /// startup — it is never treated as "no certificate configured", because that would silently
        /// downgrade a listener the operator meant to be confidential.
        /// </summary>
        public string? TlsCertificatePath { get; set; }

        /// <summary>Password for <see cref="TlsCertificatePath"/>, when the file is protected.</summary>
        public string? TlsCertificatePassword { get; set; }

        /// <summary>
        /// TCP port for the implicit-TLS (LDAPS) listener, conventionally 636. Null (the default)
        /// means no LDAPS listener: the front door serves the cleartext port only, where StartTLS is
        /// the route to confidentiality. Setting it REQUIRES a configured certificate — an LDAPS port
        /// with nothing to present is a startup failure, not a cleartext port. It binds the same
        /// <see cref="BindAddress"/> as the cleartext listener, so both share one declared posture.
        /// </summary>
        public int? LdapsPort { get; set; }

        /// <summary>
        /// Deadline for a TLS handshake to complete, on the LDAPS listener and on a StartTLS upgrade.
        /// The admission slot is already held when the handshake starts, so a peer that stalls
        /// mid-handshake would otherwise hold it for the whole idle window. Default 30 seconds,
        /// matching <see cref="AuthenticationTimeout"/>.
        /// </summary>
        public TimeSpan TlsHandshakeTimeout { get; set; } = TimeSpan.FromSeconds(30);
    }
}
