using System.Collections;
using System.Data;
using System.Data.Common;
using System.Text.RegularExpressions;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Auth;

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

    private UserContextFunctionConfig(string schema, string name)
    {
        Schema = schema;
        Name = name;
    }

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
        var config = Parse(model.GetMetadataValue(MetadataKeys.Security.UserContextFunction), model.Dialect);
        if (config is null)
            return null;
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var auditKey = model.GetMetadataValue(MetadataKeys.Audit.UserKey);
        if (!string.IsNullOrWhiteSpace(auditKey))
            keys.Add(auditKey.Trim());
        return new UserContextFunctionConfig(config.Schema, config.Name) { ConfiguredIdentityKeys = keys };
    }

    /// <summary>
    /// Parses <paramref name="raw"/>. Null is "not configured". Throws
    /// <see cref="InvalidOperationException"/> for an empty value, a name that is not exactly
    /// <c>schema.function</c> (a bare name would resolve through the PostgreSQL
    /// <c>search_path</c>, so a same-named function in another schema could answer), or a
    /// <paramref name="dialect"/> with no table-valued functions. A null dialect (a model built
    /// by hand) skips only the dialect check.
    /// </summary>
    public static UserContextFunctionConfig? Parse(string? raw, ISqlDialect? dialect)
    {
        if (raw is null)
            return null;
        var text = raw.Trim();
        if (text.Length == 0)
            throw new InvalidOperationException(
                "the value is empty; name a schema-qualified table function such as public.sign_in_context, or remove the key");

        var parts = text.Split('.');
        if (parts.Length != 2 || !Identifier.IsMatch(parts[0]) || !Identifier.IsMatch(parts[1]))
            throw new InvalidOperationException(
                $"'{text}' is not a schema-qualified function name: write schema.function, each part letters, digits and underscores");

        var config = new UserContextFunctionConfig(parts[0], parts[1]);
        if (dialect is not null && config.CommandText(dialect) is null)
            throw new InvalidOperationException(
                "this database has no table-valued functions; user-context-function needs PostgreSQL or SQL Server");
        return config;
    }

    /// <summary>
    /// The call statement for <paramref name="dialect"/>, with the two parameters as
    /// placeholders, or null when the dialect cannot call a table function.
    /// </summary>
    internal string? CommandText(ISqlDialect dialect)
        => dialect.TableFunctionSelect(Schema, Name, new[]
        {
            dialect.ParameterPrefix + UserIdParameter,
            dialect.ParameterPrefix + EmailParameter,
        });

    public override string ToString() => $"{Schema}.{Name}";
}

/// <summary>
/// Calls the <c>user-context-function</c> and merges its row into a user context.
/// <para>Contract, decided here once for every front door:</para>
/// <list type="bullet">
///   <item><description>The function is called with two parameters, never interpolated text:
///   the identity's user id and its verified email (NULL when unknown or unverified).</description></item>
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
    /// </summary>
    public static Task<IReadOnlyDictionary<string, object?>?> InvokeAsync(
        UserContextFunctionConfig config, IDbConnFactory factory, string userId, string? email,
        CancellationToken cancellationToken, IReadOnlySet<string>? assertedKeys = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(factory);
        var sql = config.CommandText(factory.Dialect)
            ?? throw BifrostErrorSink.ServerFault(WireMessage,
                $"user-context-function {config}: the endpoint's dialect has no table-valued functions.", Site);
        return RunAsync(factory.GetConnection(), sql, factory.Dialect.ParameterPrefix, config.ToString(),
            userId, email, cancellationToken, assertedKeys);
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
        IReadOnlySet<string>? configuredReserved = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        await using var _ = connection;
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            AddParameter(command, parameterPrefix + UserContextFunctionConfig.UserIdParameter, userId);
            AddParameter(command, parameterPrefix + UserContextFunctionConfig.EmailParameter, email);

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
                        row[names[i]] = await reader.IsDBNullAsync(i, cancellationToken) ? null : reader.GetValue(i);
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
        catch (Exception ex)
        {
            throw BifrostErrorSink.ServerFault(WireMessage,
                $"user-context-function {functionName} failed for identity '{userId}'; the caller is refused.",
                Site, ex);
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
