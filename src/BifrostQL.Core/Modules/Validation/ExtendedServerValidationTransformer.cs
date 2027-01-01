using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Crypto;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules.Validation;

public sealed class ExtendedServerValidationTransformer : IMutationTransformer, IModuleNamed
{
    private readonly IReadOnlyList<IServerValidationProvider> _providers;

    public ExtendedServerValidationTransformer()
        : this(Array.Empty<IServerValidationProvider>())
    {
    }

    public ExtendedServerValidationTransformer(IEnumerable<IServerValidationProvider> providers)
    {
        _providers = providers.ToArray();
    }

    // 199, not the application band (>=200): server validation is on by default for every
    // write and opts out only per-table via `server-validation: off` metadata (see below).
    // Every other default-on built-in mutation transformer sits below the application
    // priority floor and is therefore always retained; keeping validation here means a
    // client-selectable profile cannot globally strip input validation from writes — it
    // stays a non-toggleable data-integrity guard, symmetric with the read path where no
    // default-on transformer lives in the toggleable band.
    public int Priority => 199;

    public string ModuleName => MetadataKeys.Validation.Server;

    public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context)
        => mutationType is MutationType.Insert or MutationType.Update
           && !IsValidationDisabled(table.GetMetadataValue(MetadataKeys.Validation.Server));

    public async ValueTask<MutationTransformResult> TransformAsync(
        IDbTable table,
        MutationType mutationType,
        Dictionary<string, object?> data,
        MutationTransformContext context)
    {
        var errors = new List<string>();
        var unreadableValues = 0;

        // Validation is on by default for writes; a table opts out with
        // server-validation: off/false/disabled.
        if (!IsValidationDisabled(table.GetMetadataValue(MetadataKeys.Validation.Server)))
            unreadableValues = ValidateStandardMetadata(table, mutationType, data, context, errors);

        await RunPluginValidatorsAsync(table, mutationType, data, context, errors);

        return new MutationTransformResult
        {
            MutationType = mutationType,
            Data = data,
            Errors = errors.ToArray(),
            // Refused on the same grounds the database would refuse it, so it answers with the
            // same code. A declared rule among the refusals keeps the generic classification.
            ErrorCode = errors.Count > 0 && errors.Count == unreadableValues ? BifrostExecutionError.InvalidValueCode : null,
            // Whatever the code, everything refused here is a value the caller sent.
            RefusesValue = errors.Count > 0,
        };
    }

    private async ValueTask RunPluginValidatorsAsync(
        IDbTable table,
        MutationType mutationType,
        Dictionary<string, object?> data,
        MutationTransformContext context,
        List<string> errors)
    {
        foreach (var providerName in ValidationPlugins(table.GetMetadataValue(MetadataKeys.Validation.Plugin)))
            await RunProviderAsync(providerName, table, mutationType, data, context, columnName: null, errors);

        foreach (var column in table.Columns)
        {
            foreach (var providerName in ValidationPlugins(column.GetMetadataValue(MetadataKeys.Validation.Plugin)))
                await RunProviderAsync(providerName, table, mutationType, data, context, column.ColumnName, errors);
        }
    }

    private async ValueTask RunProviderAsync(
        string providerName,
        IDbTable table,
        MutationType mutationType,
        Dictionary<string, object?> data,
        MutationTransformContext context,
        string? columnName,
        List<string> errors)
    {
        var provider = _providers.FirstOrDefault(p => string.Equals(p.Name, providerName, StringComparison.OrdinalIgnoreCase));
        if (provider == null)
        {
            errors.Add($"Server validation provider '{providerName}' is not registered.");
            return;
        }

        errors.AddRange(await provider.ValidateAsync(new ServerValidationContext
        {
            Model = context.Model,
            Table = table,
            MutationType = mutationType,
            Data = data,
            UserContext = context.UserContext,
            ColumnName = columnName,
            Services = context.Services,
        }, context.CancellationToken));
    }

    /// <summary>Returns how many of the refusals it added were on the column's type grounds.</summary>
    private static int ValidateStandardMetadata(
        IDbTable table,
        MutationType mutationType,
        Dictionary<string, object?> data,
        MutationTransformContext context,
        List<string> errors)
    {
        var typeMapper = context.Model.TypeMapper;
        var unreadableValues = 0;
        foreach (var column in table.Columns)
        {
            // A column can opt out individually with server-validation: off.
            if (IsValidationDisabled(column.GetMetadataValue(MetadataKeys.Validation.Server)))
                continue;

            var valuePresent = data.TryGetValue(column.ColumnName, out var value)
                || data.TryGetValue(column.GraphQlName, out value);

            var rules = ValidationRules.ForColumn(column);

            // An encrypted column holds a ciphertext envelope by now (encryption runs at
            // priority 40): its declared rules ran on the plaintext there, through
            // ValidatePlaintext. The schema-derived checks below still run here, on the
            // stored value, so an envelope too long for the column is refused.
            if (!EncryptOnWriteMutationTransformer.IsEncrypted(column))
            {
                var beforeDeclared = errors.Count;
                var enumRefused = ValidateDeclaredRules(column, rules, mutationType, valuePresent, value, errors,
                    IsNumericScalar(typeMapper.GetGraphQlType(column.EffectiveDataType)),
                    nullRefused: RefusesNull(column, context));
                // A label the native enum type lacks is refused on the grounds the database would
                // refuse it (22P02, MySQL's truncation), so it answers with the same code
                // (protocol-adapter-security invariant 10). Only when it is the column's only refusal.
                if (enumRefused && rules.EnumValuesAreNative && errors.Count - beforeDeclared == 1)
                    unreadableValues++;
            }

            if (!valuePresent || IsMissing(value))
                continue;

            // Schema-derived checks: Bifrost read the schema, so anything the
            // engine would reject on type grounds is refused here with a clear
            // message instead of surfacing as a wrapped database error. Shared
            // with BifrostFormValidator so no surface diverges.
            var before = errors.Count;
            SchemaDerivedValueValidator.Validate(column.GraphQlName, column, rules, value, typeMapper, errors);
            unreadableValues += errors.Count - before;
        }

        return unreadableValues;
    }

    /// <summary>
    /// Runs an encrypted column's declared rules (required, length, range, pattern, input
    /// type, enum values) on its plaintext. Called by <see cref="EncryptOnWriteMutationTransformer"/>
    /// before it replaces the value with a ciphertext envelope; honours the same
    /// table- and column-level <c>server-validation</c> opt-outs as the transformer.
    /// </summary>
    internal static void ValidatePlaintext(IDbTable table, ColumnDto column, MutationType mutationType,
        IReadOnlyDictionary<string, object?> data, MutationTransformContext context, List<string> errors)
    {
        if (mutationType is not (MutationType.Insert or MutationType.Update)
            || !Enforces(table, column))
            return;
        var valuePresent = data.TryGetValue(column.ColumnName, out var value)
            || data.TryGetValue(column.GraphQlName, out value);
        // The column stores the ciphertext as text, so its list compares text.
        ValidateDeclaredRules(column, ValidationRules.ForColumn(column), mutationType, valuePresent, value, errors, numeric: false,
            nullRefused: RefusesNull(column, context));
    }

    /// <summary>
    /// Whether an explicit null for <paramref name="column"/> is one only the database would
    /// refuse: NOT NULL, and filled by nobody but the client. A default fills an omitted column,
    /// never a null one, so it does not exempt the column. The key addresses the row, an
    /// identity, a computed column and a row version are the database's to write, and a
    /// <c>populate</c> column a module's. A soft delete runs the chain as an update whose data is
    /// the delete's own condition, so its nulls are not values to store.
    /// </summary>
    private static bool RefusesNull(ColumnDto column, MutationTransformContext context)
        => !column.IsNullable && !column.IsPrimaryKey && !column.IsIdentity && !column.IsComputed
           && context.RequestedAction is not MutationType.Delete
           && column.GetMetadataValue(MetadataKeys.AutoPopulate.Marker) is null
           && !context.Model.TypeMapper.IsRowVersion(column.EffectiveDataType);

    /// <returns>Whether the accepted-values list refused the value.</returns>
    private static bool ValidateDeclaredRules(ColumnDto column, ValidationRules rules, MutationType mutationType,
        bool valuePresent, object? value, List<string> errors, bool numeric, bool nullRefused)
    {
        // An omitted column is the insert input's question (or the database's default); only a
        // null that is sent is judged without a 'required' rule. A blank string is a value.
        var refused = rules.RequiredExplicit && (mutationType == MutationType.Insert || valuePresent)
            ? !valuePresent || IsMissing(value)
            : nullRefused && valuePresent && value is (null or DBNull);
        if (refused)
            errors.Add($"{column.GraphQlName} is required.");

        if (!valuePresent || value is null or DBNull)
            return false;

        // A blank string is a value the column stores, not a missing one: it skips length,
        // range, pattern and input type the way an empty HTML input does, but it is not in the
        // accepted list, so the list still refuses it.
        if (!IsMissing(value))
        {
            ValidateLength(column, rules, value, errors);
            ValidateRange(column, rules, value, errors);
            ValidatePattern(column, rules, value, errors);
            ValidateInputType(column, rules, value, errors);
        }
        return ValidateEnum(column, rules, value, errors, numeric);
    }

    // The list is ValidationRules.EnumValues, the one _dbSchema publishes as enumValues.
    // On a numeric column (an Int, Short, Byte, BigInt, Float or Decimal field) the list is a
    // set of numbers: 1.0 is the listed 1, as the column stores it. Any other column compares
    // the value's invariant text ordinally. The client's validateRow applies the same rule.
    private static bool ValidateEnum(ColumnDto column, ValidationRules rules, object? value, List<string> errors, bool numeric)
    {
        if (rules.EnumValues is not { Count: > 0 } allowed)
            return false;

        var text = Convert.ToString(value, CultureInfo.InvariantCulture);
        if (text == null)
            return false;
        var listed = numeric && TryEnumNumber(text, out var number)
            ? allowed.Any(entry => TryEnumNumber(entry, out var entryNumber) && entryNumber == number)
            : allowed.Contains(text, StringComparer.Ordinal);
        if (!listed)
            errors.Add($"{column.GraphQlName} must be one of: {string.Join(", ", allowed)}.");
        return !listed;
    }

    private static bool IsNumericScalar(string graphQlType)
        => graphQlType is "Int" or "Short" or "Byte" or "BigInt" or "Float" or "Decimal";

    // Decimal notation with an optional exponent (a double prints 1E-07), no whitespace or grouping.
    private static bool TryEnumNumber(string text, out decimal value)
        => decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out value);

    private static void ValidateLength(ColumnDto column, ValidationRules rules, object? value, List<string> errors)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture);
        if (text == null)
            return;

        // Counted in the column's own unit: MySQL's VARCHAR(10) holds ten characters however many
        // UTF-16 units they take, SQL Server's nvarchar(10) ten UTF-16 units.
        var length = TextLength.Measure(text, rules.LengthUnit);
        if (rules.MinLength is { } minLength && length < minLength)
            errors.Add($"{column.GraphQlName} must be at least {minLength} characters.");

        if (rules.MaxLength is { } maxLength && length > maxLength)
            errors.Add($"{column.GraphQlName} must be at most {maxLength} characters.");
    }

    private static void ValidateRange(ColumnDto column, ValidationRules rules, object? value, List<string> errors)
    {
        // Temporal values compare against min/max parsed as dates; everything
        // else compares as decimal. A min/max that parses neither way is ignored.
        // GraphQL date inputs frequently arrive as strings, so when the bounds
        // are dates, string values are parsed as dates too.
        var boundsAreDates = rules.TryMinDate(out _) || rules.TryMaxDate(out _);
        if (boundsAreDates && value is string text &&
            DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            value = parsed;

        if (TryDate(value, out var dateValue))
        {
            if (rules.TryMinDate(out var minDate) && dateValue < minDate)
                errors.Add($"{column.GraphQlName} must be on or after {minDate:yyyy-MM-dd}.");

            if (rules.TryMaxDate(out var maxDate) && dateValue > maxDate)
                errors.Add($"{column.GraphQlName} must be on or before {maxDate:yyyy-MM-dd}.");
            return;
        }

        if (!TryDecimal(value, out var numeric))
            return;

        if (rules.TryMinDecimal(out var min) && numeric < min)
            errors.Add($"{column.GraphQlName} must be at least {min}.");

        if (rules.TryMaxDecimal(out var max) && numeric > max)
            errors.Add($"{column.GraphQlName} must be at most {max}.");

        // Step grid: the value must be an integral number of steps from the base
        // (min when present, else 0), mirroring the HTML number input's step attribute.
        if (rules.TryStepDecimal(out var step) && step > 0)
        {
            var origin = rules.TryMinDecimal(out var baseMin) ? baseMin : 0m;
            var stepsFromOrigin = (numeric - origin) / step;
            if (Math.Abs(stepsFromOrigin - Math.Round(stepsFromOrigin)) > 0.0000001m)
                errors.Add($"{column.GraphQlName} must be in increments of {step}.");
        }
    }

    // One compiled matcher per declared pattern, built on first use, or the reason there is none.
    // Patterns come from model metadata, so the set is bounded by the config.
    private static readonly ConcurrentDictionary<string, (Regex? Matcher, string? Problem)> PatternMatchers = new(StringComparer.Ordinal);

    /// <summary>
    /// The matcher for a declared pattern. Always anchored as <c>^(?:pattern)$</c>, exactly like
    /// the HTML5 <c>pattern</c> attribute and the client validators: a full-string match, even
    /// when the pattern starts with <c>^</c> (<c>^[a-z]+</c> must not accept <c>abc123</c>, nor
    /// <c>^a|b</c> any string containing <c>b</c>). <see cref="RegexOptions.NonBacktracking"/>
    /// with <see cref="Regex.InfiniteMatchTimeout"/> (invariant 1): matching is linear in the
    /// input, so a pathological pattern cannot hang a write, and host load cannot turn a valid
    /// value into a timeout error. Null when the pattern cannot be used
    /// (<see cref="PatternProblem"/>).
    /// </summary>
    internal static Regex? PatternMatcher(string pattern) => Compile(pattern).Matcher;

    /// <summary>
    /// Why <paramref name="pattern"/> cannot be used, or null when it can: it does not compile, or
    /// it needs a construct the non-backtracking engine refuses. Model load reports it, so
    /// a write meets such a pattern only on a model built outside the loader.
    /// </summary>
    internal static string? PatternProblem(string pattern) => Compile(pattern).Problem;

    private static (Regex? Matcher, string? Problem) Compile(string pattern) => PatternMatchers.GetOrAdd(pattern, static p =>
    {
        try
        {
            return (new Regex($"^(?:{p})$", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant,
                Regex.InfiniteMatchTimeout), (string?)null);
        }
        catch (ArgumentException ex)
        {
            return (null, $"the pattern does not compile: {ex.Message}");
        }
        catch (NotSupportedException)
        {
            return (null, "the pattern uses a construct the linear-time matcher does not support: a backreference, " +
                "a lookahead, a lookbehind, an atomic group or a conditional.");
        }
    });

    private static void ValidatePattern(ColumnDto column, ValidationRules rules, object? value, List<string> errors)
    {
        if (rules.Pattern == null)
            return;

        var matcher = PatternMatcher(rules.Pattern);
        if (matcher is null)
        {
            errors.Add($"{column.GraphQlName} has an invalid validation pattern.");
            return;
        }

        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        if (!matcher.IsMatch(text))
            errors.Add(rules.PatternMessage ?? $"{column.GraphQlName} is invalid.");
    }

    private static void ValidateInputType(ColumnDto column, ValidationRules rules, object? value, List<string> errors)
    {
        if (rules.InputType == null)
            return;

        var text = Convert.ToString(value, CultureInfo.InvariantCulture);
        if (string.IsNullOrEmpty(text))
            return;

        if (string.Equals(rules.InputType, "email", StringComparison.OrdinalIgnoreCase) && !IsValidEmail(text))
            errors.Add($"{column.GraphQlName} must be a valid email address.");
        else if (string.Equals(rules.InputType, "url", StringComparison.OrdinalIgnoreCase) && !IsValidUrl(text))
            errors.Add($"{column.GraphQlName} must be a valid URL.");
    }

    private static bool IsValidEmail(string value)
    {
        try
        {
            var addr = new System.Net.Mail.MailAddress(value);
            return addr.Address == value;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool IsValidUrl(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri)
           && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static IEnumerable<string> ValidationPlugins(string? raw)
        => string.IsNullOrWhiteSpace(raw)
            ? Array.Empty<string>()
            : raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Whether writes of <paramref name="column"/> are validated: neither it nor its table opts out.</summary>
    internal static bool Enforces(IDbTable table, ColumnDto column)
        => !IsValidationDisabled(table.GetMetadataValue(MetadataKeys.Validation.Server))
           && !IsValidationDisabled(column.GetMetadataValue(MetadataKeys.Validation.Server));

    // Validation runs by default; this is the opt-out switch. Any explicit
    // "off"-like value on the server-validation key disables enforcement (at the
    // table or column level). Legacy enable values (true/enabled/server) are not
    // disable values, so existing opt-in metadata keeps validation on.
    private static bool IsValidationDisabled(string? value)
        => value != null
           && (string.Equals(value, "false", StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, "off", StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, "disabled", StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, "none", StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, "no", StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, "0", StringComparison.Ordinal));

    private static bool IsMissing(object? value)
        => value == null || value is DBNull || value is string text && string.IsNullOrWhiteSpace(text);

    private static bool TryDate(object? raw, out DateTime value)
    {
        switch (raw)
        {
            case DateTime dt:
                value = dt;
                return true;
            case DateTimeOffset dto:
                value = dto.UtcDateTime;
                return true;
            case DateOnly d:
                value = d.ToDateTime(TimeOnly.MinValue);
                return true;
            default:
                value = default;
                return false;
        }
    }

    private static bool TryDecimal(object? raw, out decimal value)
    {
        if (raw == null || raw is DBNull)
        {
            value = 0;
            return false;
        }

        return decimal.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Number, CultureInfo.InvariantCulture, out value);
    }
}
