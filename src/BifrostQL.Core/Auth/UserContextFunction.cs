using System.Collections;
using System.Data;
using System.Data.Common;
using System.Text.RegularExpressions;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Auth;

/// <summary>Where an extra <c>user-context-function</c> argument is read from.</summary>
internal enum UserContextArgumentSource
{
    /// <summary>A cookie of the HTTP request (<c>cookie:&lt;name&gt;</c>).</summary>
    Cookie,

    /// <summary>A header of the HTTP request (<c>header:&lt;name&gt;</c>).</summary>
    Header,

    /// <summary>A claim of the signed-in identity (<c>claim:&lt;type&gt;</c>).</summary>
    Claim,
}

/// <summary>
/// One entry of <c>:root { user-context-function-args }</c>: a source and the name read from it.
/// The value reaches the function as the bound text parameter <see cref="ParameterName"/>.
/// </summary>
internal sealed record UserContextArgument(UserContextArgumentSource Source, string Name, int Position)
{
    /// <summary>The longest value passed; a longer one is passed as NULL (and logged).</summary>
    internal const int MaxValueLength = 256;

    /// <summary>Parameter name (without the dialect prefix): <c>bifrost_arg_1</c>, <c>bifrost_arg_2</c>, …</summary>
    public string ParameterName => "bifrost_arg_" + Position.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The entry as configured, e.g. <c>cookie:five_account</c>; never a value.</summary>
    public override string ToString() => Source.ToString().ToLowerInvariant() + ":" + Name;
}

/// <summary>
/// The parsed <c>:root { user-context-function: schema.name }</c> value. The one parser of the
/// key: model load (<see cref="ModelConfigValidator"/>) and every identity projection call
/// <see cref="FromModel"/>, so a value model load accepts is exactly the value the projection runs.
/// </summary>
internal sealed class UserContextFunctionConfig
{
    /// <summary>Parameter name (without the dialect prefix) bound to the identity's user id.</summary>
    internal const string UserIdParameter = "bifrost_user_id";

    /// <summary>Parameter name (without the dialect prefix) bound to the verified email, or NULL.</summary>
    internal const string EmailParameter = "bifrost_email";

    // Plain identifiers only. The name is quoted through the dialect on top of this, so the
    // pattern is not the injection guard; it keeps the configured name a name (no quotes, dots,
    // parentheses or whitespace that quoting would turn into a different, legal identifier).
    private static readonly Regex Identifier = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

    // An HTTP token (RFC 9110 tchar): what a header or cookie name may hold.
    private static readonly Regex Token = new("^[!#$%&'*+.^_`|~0-9A-Za-z-]+$", RegexOptions.CultureInvariant);

    private UserContextFunctionConfig(string schema, string name, IReadOnlyList<UserContextArgument> arguments)
    {
        Schema = schema;
        Name = name;
        Arguments = arguments;
    }

    /// <summary>
    /// The extra arguments of <c>user-context-function-args</c>, in order, passed after the user
    /// id and the email. Empty when the key is absent.
    /// </summary>
    public IReadOnlyList<UserContextArgument> Arguments { get; }

    /// <summary>The number of parameters the function is called with: the two fixed ones plus <see cref="Arguments"/>.</summary>
    public int ParameterCount => 2 + Arguments.Count;

    /// <summary>
    /// The identity keys the declaring model itself configures, on top of the default ones in
    /// <see cref="UserContextFunction.ReservedKeys"/>: its <c>user-audit-key</c>, the claim every
    /// created-by/updated-by column and history actor is stamped from. The function may supply
    /// such a key when the caller's identity carries none (the documented <c>person_id</c>
    /// pattern), but never replace a value the identity already asserts
    /// (<see cref="UserContextFunction.AssertedIdentityKeys"/>). Empty for a config parsed
    /// without a model.
    /// </summary>
    public IReadOnlySet<string> ConfiguredIdentityKeys { get; private init; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>The function's schema, exactly as configured (quoted, so case-sensitive on PostgreSQL).</summary>
    public string Schema { get; }

    /// <summary>The function's name, exactly as configured.</summary>
    public string Name { get; }

    /// <summary>The configured function of <paramref name="model"/>, or null when the key is absent.</summary>
    public static UserContextFunctionConfig? FromModel(IDbModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var config = Parse(model.GetMetadataValue(MetadataKeys.Security.UserContextFunction), model.Dialect,
            model.GetMetadataValue(MetadataKeys.Security.UserContextFunctionArgs));
        if (config is null)
            return null;
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var auditKey = model.GetMetadataValue(MetadataKeys.Audit.UserKey);
        if (!string.IsNullOrWhiteSpace(auditKey))
            keys.Add(auditKey.Trim());
        return new UserContextFunctionConfig(config.Schema, config.Name, config.Arguments) { ConfiguredIdentityKeys = keys };
    }

    /// <summary>
    /// Parses <paramref name="raw"/>. Null is "not configured". Throws
    /// <see cref="InvalidOperationException"/> for an empty value, a name that is not exactly
    /// <c>schema.function</c> (a bare name would resolve through the PostgreSQL
    /// <c>search_path</c>, so a same-named function in another schema could answer), or a
    /// <paramref name="dialect"/> with no table-valued functions. A null dialect (a model built
    /// by hand) skips only the dialect check. <paramref name="rawArguments"/> is the
    /// <c>user-context-function-args</c> value (<see cref="ParseArguments"/>); given without a
    /// function it is refused.
    /// </summary>
    public static UserContextFunctionConfig? Parse(string? raw, ISqlDialect? dialect, string? rawArguments = null)
    {
        if (raw is null)
        {
            if (!string.IsNullOrWhiteSpace(rawArguments))
                throw new InvalidOperationException(
                    $"'{MetadataKeys.Security.UserContextFunctionArgs}' is set but '{MetadataKeys.Security.UserContextFunction}' " +
                    "is not; name the function the arguments are passed to, or remove the key");
            return null;
        }
        var text = raw.Trim();
        if (text.Length == 0)
            throw new InvalidOperationException(
                "the value is empty; name a schema-qualified table function such as public.sign_in_context, or remove the key");

        var parts = text.Split('.');
        if (parts.Length != 2 || !Identifier.IsMatch(parts[0]) || !Identifier.IsMatch(parts[1]))
            throw new InvalidOperationException(
                $"'{text}' is not a schema-qualified function name: write schema.function, each part letters, digits and underscores");

        var config = new UserContextFunctionConfig(parts[0], parts[1], ParseArguments(rawArguments));
        if (dialect is not null && config.CommandText(dialect) is null)
            throw new InvalidOperationException(
                "this database has no table-valued functions; user-context-function needs PostgreSQL or SQL Server");
        return config;
    }

    /// <summary>
    /// Parses <c>user-context-function-args</c>: a comma-separated, ordered list of
    /// <c>cookie:&lt;name&gt;</c>, <c>header:&lt;name&gt;</c> and <c>claim:&lt;type&gt;</c>. Null or blank is
    /// no arguments. Throws <see cref="InvalidOperationException"/> naming the entry for an
    /// unknown source kind, an empty name, or a cookie or header name that is not an HTTP token.
    /// </summary>
    internal static IReadOnlyList<UserContextArgument> ParseArguments(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Array.Empty<UserContextArgument>();
        var arguments = new List<UserContextArgument>();
        foreach (var part in raw.Split(','))
        {
            var entry = part.Trim();
            if (entry.Length == 0)
                throw new InvalidOperationException(
                    $"'{raw.Trim()}' has an empty entry; list cookie:<name>, header:<name> or claim:<type> separated by commas");
            var colon = entry.IndexOf(':');
            var kind = colon < 0 ? entry : entry[..colon].Trim();
            var name = colon < 0 ? "" : entry[(colon + 1)..].Trim();
            UserContextArgumentSource source;
            if (string.Equals(kind, "cookie", StringComparison.OrdinalIgnoreCase))
                source = UserContextArgumentSource.Cookie;
            else if (string.Equals(kind, "header", StringComparison.OrdinalIgnoreCase))
                source = UserContextArgumentSource.Header;
            else if (string.Equals(kind, "claim", StringComparison.OrdinalIgnoreCase))
                source = UserContextArgumentSource.Claim;
            else
                throw new InvalidOperationException(
                    $"'{entry}' names an unknown source '{kind}'; each entry is cookie:<name>, header:<name> or claim:<type>");
            if (name.Length == 0)
                throw new InvalidOperationException($"'{entry}' names no {kind.ToLowerInvariant()}");
            if (source != UserContextArgumentSource.Claim && !Token.IsMatch(name))
                throw new InvalidOperationException(
                    $"'{entry}' is not a valid {kind.ToLowerInvariant()} name: letters, digits and !#$%&'*+.^_`|~- only");
            if (source == UserContextArgumentSource.Claim && name.Any(char.IsWhiteSpace))
                throw new InvalidOperationException($"'{entry}' is not a valid claim type: it holds whitespace");
            arguments.Add(new UserContextArgument(source, name, arguments.Count + 1));
        }
        return arguments;
    }

    /// <summary>
    /// The call statement for <paramref name="dialect"/>, with the two fixed parameters and then
    /// each <see cref="Arguments"/> entry as placeholders, or null when the dialect cannot call a
    /// table function.
    /// </summary>
    internal string? CommandText(ISqlDialect dialect)
    {
        var references = new List<string>(ParameterCount)
        {
            dialect.ParameterPrefix + UserIdParameter,
            dialect.ParameterPrefix + EmailParameter,
        };
        foreach (var argument in Arguments)
            references.Add(dialect.ParameterPrefix + argument.ParameterName);
        return dialect.TableFunctionSelect(Schema, Name, references);
    }

    public override string ToString() => $"{Schema}.{Name}";
}

/// <summary>
/// Calls the <c>user-context-function</c> and merges its row into a user context.
/// <para>Contract, decided here once for every front door:</para>
/// <list type="bullet">
///   <item><description>The function is called with bound parameters, never interpolated text:
///   the identity's user id, its verified email (NULL when unknown or unverified), then each
///   <c>user-context-function-args</c> value (NULL when missing), all as text.</description></item>
///   <item><description>It runs in its own short transaction on a connection of its own. The
///   transaction commits only when the caller is admitted (exactly one row, no reserved column), so
///   a first-sign-in binding the function writes persists only for an accepted sign-in; no row, two
///   rows, a reserved column or an error roll it back.</description></item>
///   <item><description>A result column named after a reserved identity key (<see cref="IsReserved"/>)
///   is refused before any row is read, so the database can never rewrite who the caller is.</description></item>
///   <item><description>Any failure is a <see cref="BifrostErrorSink.ServerFault"/> (logged at
///   Error); the caller is refused, never served the claims-only context. A cancelled caller
///   gets an <see cref="OperationCanceledException"/> instead.</description></item>
/// </list>
/// Nothing is cached: identity is never memoized (protocol-adapter-security invariant 13), so the
/// function runs once per identity projection, exactly like the grant resolver.
/// </summary>
internal static class UserContextFunction
{
    /// <summary>The <see cref="BifrostErrorSink"/> site name for every fault of the call.</summary>
    internal const string Site = "UserContextFunction";

    /// <summary>The one wire text for a failed call; the detail goes only to the log.</summary>
    internal const string WireMessage = "The caller's user context could not be loaded.";

    /// <summary>
    /// Keys a function column may never write: who the caller is (subject, issuer, the
    /// identity's user id and audit id, the principal itself) and the inputs the function was
    /// handed (email and its verification flag). Overriding them would let the database rewrite
    /// the subject that audit columns, history actors and policy identities record.
    /// </summary>
    internal static readonly IReadOnlySet<string> ReservedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        MetadataKeys.Auth.DefaultUserIdContextKey,
        MetadataKeys.Auth.DefaultUserAuditKey,
        "sub",
        "iss",
        "user",
        "email",
        "email_verified",
        System.Security.Claims.ClaimTypes.NameIdentifier,
        System.Security.Claims.ClaimTypes.Email,
        Modules.OperationId.OperationIdModuleApi.ContextKey,
    };

    /// <summary>
    /// True for a key a function column may not write: a <see cref="ReservedKeys"/> entry, one of
    /// <paramref name="configured"/> (from <see cref="AssertedIdentityKeys"/>), or a key in the
    /// engine's own namespace (a leading <c>_</c>, or a <c>bifrost</c> prefix, which
    /// covers <c>_bifrostProfile</c>, <c>bifrost:operation-id</c>, <c>bifrost.policy.engine-write</c>
    /// and the workflow and scrape markers). Case-insensitive, like the user context.
    /// </summary>
    internal static bool IsReserved(string key, IReadOnlySet<string>? configured = null)
        => ReservedKeys.Contains(key)
           || (configured is not null && configured.Contains(key.Trim()))
           || key.StartsWith('_')
           || key.StartsWith("bifrost", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The declaring model's configured identity keys (<see cref="UserContextFunctionConfig.ConfiguredIdentityKeys"/>)
    /// that <paramref name="userContext"/> already holds a non-null value under, from the identity
    /// projection or the provider's claims. A function column under one of them would rewrite
    /// the actor the deployment stamps writes with, so it is refused like a default reserved key.
    /// </summary>
    internal static IReadOnlySet<string> AssertedIdentityKeys(
        UserContextFunctionConfig config, IReadOnlyDictionary<string, object?> userContext)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(userContext);
        var asserted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in config.ConfiguredIdentityKeys)
        {
            if (userContext.TryGetValue(key, out var value) && value is not null)
                asserted.Add(key);
        }
        return asserted;
    }

    /// <summary>
    /// Calls <paramref name="config"/> through <paramref name="factory"/>. Returns the single row
    /// (column → value, NULL as null), or null when the function returned no row. A column under
    /// <paramref name="assertedKeys"/> (<see cref="AssertedIdentityKeys"/>) is refused like a
    /// reserved key, before any row is read and before the transaction commits.
    /// <para>A call whose connection turns out to be broken before anything commits (the server
    /// killed the pooled backend, SQLSTATE <c>57P01</c>, or the link dropped, class <c>08</c>;
    /// <see cref="IsConnectionBroken"/>) is made once more on a new connection. A pool hands out an
    /// idle connection without checking it, so the first caller after a database restart or a
    /// backend kill would otherwise be refused for a fault that has already passed. Nothing of
    /// the failed attempt committed, so the retry is safe even for a function that binds a
    /// first sign-in.</para>
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, object?>?> InvokeAsync(
        UserContextFunctionConfig config, IDbConnFactory factory, string userId, string? email,
        CancellationToken cancellationToken, IReadOnlySet<string>? assertedKeys = null,
        IReadOnlyList<string?>? argumentValues = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(factory);
        var sql = config.CommandText(factory.Dialect)
            ?? throw BifrostErrorSink.ServerFault(WireMessage,
                $"user-context-function {config}: the endpoint's dialect has no table-valued functions.", Site);
        var arguments = Bind(config, argumentValues);
        try
        {
            return await RunAsync(factory.GetConnection(), sql, factory.Dialect.ParameterPrefix, config.ToString(),
                userId, email, cancellationToken, assertedKeys, arguments, retryBrokenConnection: true);
        }
        catch (BrokenConnectionRetry broken)
        {
            BifrostErrorSink.Handled(Site,
                $"user-context-function {config}: the connection was broken before the call committed; retrying once on a new connection.",
                broken.InnerException);
            return await RunAsync(factory.GetConnection(), sql, factory.Dialect.ParameterPrefix, config.ToString(),
                userId, email, cancellationToken, assertedKeys, arguments);
        }
    }

    /// <summary>Thrown by <see cref="RunAsync"/> (only when asked to) in place of the server fault
    /// for a connection that broke before the call committed, so <see cref="InvokeAsync"/> retries.</summary>
    internal sealed class BrokenConnectionRetry(Exception inner) : Exception(inner.Message, inner);

    /// <summary>
    /// True when <paramref name="ex"/>'s chain says the connection itself broke, not the statement:
    /// SQLSTATE class <c>08</c> (connection exception), <c>57P01</c>-<c>57P03</c> (the server
    /// terminated the backend, crashed, or is starting), or a driver error with no SQLSTATE whose
    /// cause is a socket or stream failure (Npgsql reports a dead socket that way). Read from the
    /// driver's codes and exception types, never its text.
    /// </summary>
    internal static bool IsConnectionBroken(Exception? ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
        {
            if (current is not DbException db)
                continue;
            if (db.SqlState is { Length: 5 } state)
            {
                if (state.StartsWith("08", StringComparison.Ordinal)
                    || state is "57P01" or "57P02" or "57P03")
                    return true;
                continue;
            }
            if (db.InnerException is System.IO.IOException or System.Net.Sockets.SocketException)
                return true;
        }
        return false;
    }

    // Pairs each configured argument with its value (NULL when none was resolved), so the
    // statement's placeholders and the bound parameters always agree in number.
    private static IReadOnlyList<(string Name, string? Value)> Bind(
        UserContextFunctionConfig config, IReadOnlyList<string?>? values)
    {
        if (config.Arguments.Count == 0)
            return Array.Empty<(string, string?)>();
        var bound = new (string Name, string? Value)[config.Arguments.Count];
        for (var i = 0; i < bound.Length; i++)
            bound[i] = (config.Arguments[i].ParameterName, values is not null && i < values.Count ? values[i] : null);
        return bound;
    }

    /// <summary>
    /// The call itself, on <paramref name="connection"/> (owned and disposed here) with
    /// <paramref name="sql"/> as built by <see cref="UserContextFunctionConfig.CommandText"/>.
    /// Separate from <see cref="InvokeAsync"/> so the transaction and result rules are tested on
    /// any engine with a row-returning statement.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, object?>?> RunAsync(
        DbConnection connection, string sql, string parameterPrefix, string functionName,
        string userId, string? email, CancellationToken cancellationToken,
        IReadOnlySet<string>? configuredReserved = null,
        IReadOnlyList<(string Name, string? Value)>? arguments = null,
        bool retryBrokenConnection = false)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        await using var _ = connection;
        // Set before the commit is sent: a connection that breaks during the commit may have
        // committed, so only a failure before it is retried.
        var committing = false;
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            AddParameter(command, parameterPrefix + UserContextFunctionConfig.UserIdParameter, userId);
            AddParameter(command, parameterPrefix + UserContextFunctionConfig.EmailParameter, email);
            foreach (var (name, value) in arguments ?? Array.Empty<(string, string?)>())
                AddParameter(command, parameterPrefix + name, value);

            Dictionary<string, object?>? row = null;
            string? violation = null;
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                var names = new string[reader.FieldCount];
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < names.Length && violation is null; i++)
                {
                    names[i] = reader.GetName(i);
                    if (string.IsNullOrWhiteSpace(names[i]))
                        violation = $"column {i + 1} has no name";
                    else if (IsReserved(names[i], configuredReserved))
                        violation = $"column '{names[i]}' names a reserved identity key";
                    else if (!seen.Add(names[i]))
                        violation = $"column '{names[i]}' appears twice (names compare case-insensitively)";
                }

                if (violation is null && await reader.ReadAsync(cancellationToken))
                {
                    row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    for (var i = 0; i < names.Length; i++)
                        row[names[i]] = await reader.IsDBNullAsync(i, cancellationToken) ? null : BifrostQL.Core.Resolvers.DbCell.Read(reader, i);
                    if (await reader.ReadAsync(cancellationToken))
                        violation = "it returned more than one row";
                }
            }

            if (violation is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                throw new ContractViolation(violation);
            }
            if (row is null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return null;
            }
            committing = true;
            await transaction.CommitAsync(cancellationToken);
            return row;
        }
        catch (ContractViolation violation)
        {
            throw BifrostErrorSink.ServerFault(WireMessage,
                $"user-context-function {functionName} for identity '{userId}': {violation.Message}; the caller is refused.",
                Site);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            if (ex is OperationCanceledException)
                throw;
            throw new OperationCanceledException(
                "The user-context function failed after the caller cancelled the projection.", ex, cancellationToken);
        }
        catch (Exception ex) when (retryBrokenConnection && !committing && IsConnectionBroken(ex))
        {
            throw new BrokenConnectionRetry(ex);
        }
        catch (Exception ex)
        {
            var fault = BifrostErrorSink.ServerFault(WireMessage,
                $"user-context-function {functionName} failed for identity '{userId}'; the caller is refused.",
                Site, ex);
            // The driver error stays the inner exception (never the wire text), so the identity
            // gate can tell a database that is down (503) from a function that refused (403).
            throw new BifrostExecutionError(fault.Message, ex);
        }
    }

    /// <summary>
    /// Merges <paramref name="row"/> into <paramref name="userContext"/>. A <c>roles</c> or
    /// <c>permissions</c> column is unioned into the caller's own (an array, or a comma-separated
    /// string for engines without arrays); every other column replaces the provider-derived value
    /// of the same key, and a NULL column removes it (the identity mapper's rule for a missing
    /// tenant), so the security modules see no value rather than a stale provider one. A reserved
    /// key, one of <paramref name="configuredReserved"/> included, throws: <see cref="RunAsync"/>
    /// refuses it first, this is the backstop.
    /// </summary>
    public static void Apply(IDictionary<string, object?> userContext, IReadOnlyDictionary<string, object?> row,
        IReadOnlySet<string>? configuredReserved = null)
    {
        ArgumentNullException.ThrowIfNull(userContext);
        ArgumentNullException.ThrowIfNull(row);
        foreach (var (key, value) in row)
        {
            if (IsReserved(key, configuredReserved))
                throw new InvalidOperationException($"user-context-function column '{key}' names a reserved identity key.");

            if (string.Equals(key, MetadataKeys.Auth.DefaultRolesContextKey, StringComparison.OrdinalIgnoreCase))
            {
                Union(userContext, MetadataKeys.Auth.DefaultRolesContextKey, PolicyIdentity.ExtractRoles(userContext), value);
                continue;
            }
            if (string.Equals(key, MetadataKeys.Auth.DefaultPermissionsContextKey, StringComparison.OrdinalIgnoreCase))
            {
                Union(userContext, MetadataKeys.Auth.DefaultPermissionsContextKey, PolicyIdentity.ExtractPermissions(userContext), value);
                continue;
            }

            if (value is null)
                userContext.Remove(key);
            else
                userContext[key] = value;
        }
    }

    private static void Union(IDictionary<string, object?> userContext, string key, IReadOnlyList<string> existing, object? value)
    {
        var merged = new List<string>(existing);
        var seen = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        foreach (var item in Strings(value))
        {
            if (seen.Add(item))
                merged.Add(item);
        }
        userContext[key] = merged.ToArray();
    }

    private static IEnumerable<string> Strings(object? value)
    {
        switch (value)
        {
            case null:
                yield break;
            case string text:
                foreach (var part in text.Split(','))
                {
                    var trimmed = part.Trim();
                    if (trimmed.Length > 0)
                        yield return trimmed;
                }
                yield break;
            case IEnumerable sequence:
                foreach (var item in sequence)
                {
                    var text = item is null or DBNull ? null : Convert.ToString(item, System.Globalization.CultureInfo.InvariantCulture);
                    if (!string.IsNullOrWhiteSpace(text))
                        yield return text.Trim();
                }
                yield break;
            default:
                var single = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
                if (!string.IsNullOrWhiteSpace(single))
                    yield return single.Trim();
                yield break;
        }
    }

    private static void AddParameter(DbCommand command, string name, string? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = DbType.String;
        parameter.Value = (object?)value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    /// <summary>A broken result contract, raised inside the call and logged once as a server fault.</summary>
    private sealed class ContractViolation(string message) : Exception(message);
}

/// <summary>
/// The model-load check that the <c>user-context-function</c> takes the parameters
/// <c>user-context-function-args</c> says it is called with. It reads the database catalog
/// through <see cref="ISqlDialect.FunctionArityQuery"/> (PostgreSQL's <c>pg_proc</c>), so a
/// mismatch fails the load naming both counts instead of refusing every caller at sign-in. A
/// dialect with no such query, and a function the catalog does not list, are left to the call.
/// </summary>
internal static class UserContextFunctionArity
{
    /// <summary>
    /// Throws <see cref="ModelConfigValidationException"/> when no overload of the configured
    /// function accepts <see cref="UserContextFunctionConfig.ParameterCount"/> positional
    /// arguments (parameters with defaults may be left out).
    /// </summary>
    public static async Task VerifyAsync(IDbModel model, IDbConnFactory factory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(factory);
        var config = UserContextFunctionConfig.FromModel(model);
        var sql = factory.Dialect.FunctionArityQuery;
        if (config is null || sql is null)
            return;

        var overloads = new List<(int Total, int Defaults)>();
        await using (var connection = factory.GetConnection())
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            AddText(command, factory.Dialect.ParameterPrefix + "schema", config.Schema);
            AddText(command, factory.Dialect.ParameterPrefix + "name", config.Name);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                overloads.Add((Convert.ToInt32(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture),
                    Convert.ToInt32(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture)));
        }

        var expected = config.ParameterCount;
        if (overloads.Count == 0 || overloads.Any(o => o.Total >= expected && o.Total - o.Defaults <= expected))
            return;
        var takes = string.Join(" or ", overloads.Select(o => o.Total).Distinct().OrderBy(n => n));
        throw new ModelConfigValidationException(
            "Invalid BifrostQL metadata configuration:" + Environment.NewLine +
            $"  :root [{MetadataKeys.Security.UserContextFunctionArgs}]: {config} takes {takes} parameters, but it is " +
            $"called with {expected} (user id, email and {config.Arguments.Count} configured argument" +
            (config.Arguments.Count == 1 ? "" : "s") + "). Make the function's parameters match the list.");
    }

    private static void AddText(DbCommand command, string name, string value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = DbType.String;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
