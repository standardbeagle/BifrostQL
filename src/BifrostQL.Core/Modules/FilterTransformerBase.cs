using System.Collections;
using System.Text.Json;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// Base class for filter transformers that use a single column from table metadata.
/// Reduces boilerplate for common transformer patterns.
/// </summary>
public abstract class SingleColumnFilterTransformerBase : IFilterTransformer, IModuleNamed
{
    private readonly string _metadataKey;
    private readonly int _priority;

    protected SingleColumnFilterTransformerBase(string metadataKey, int priority)
    {
        _metadataKey = metadataKey;
        _priority = priority;
    }

    public abstract string ModuleName { get; }
    public int Priority => _priority;

    public virtual bool AppliesTo(IDbTable table, QueryTransformContext context)
    {
        return table.Metadata.TryGetValue(_metadataKey, out var val) && val != null;
    }

    public TableFilter? GetAdditionalFilter(IDbTable table, QueryTransformContext context)
    {
        var columnName = table.Metadata[_metadataKey]?.ToString();
        if (string.IsNullOrWhiteSpace(columnName))
            return null;

        // Verify the column exists
        if (!table.ColumnLookup.ContainsKey(columnName))
        {
            var fullTableName = $"{table.TableSchema}.{table.DbName}";
            throw new BifrostExecutionError(
                $"{ModuleName} column '{columnName}' not found in table '{fullTableName}'.");
        }

        return BuildFilter(table, columnName, context);
    }

    /// <summary>
    /// Builds the filter for the given column. Override to customize the filter logic.
    /// </summary>
    protected abstract TableFilter BuildFilter(IDbTable table, string columnName, QueryTransformContext context);
}

/// <summary>
/// Base class for filter transformers that require a value from user context: rows whose column
/// equals the caller's value. A claim that arrives as an array of one is that one value, and text
/// is converted to the column's type. A missing or null value, several values, and a value the
/// column cannot hold are each refused with <see cref="BifrostExecutionError.AccessDeniedCode"/>.
/// </summary>
public abstract class ContextValueFilterTransformerBase : SingleColumnFilterTransformerBase
{
    private readonly string _contextKey;

    protected ContextValueFilterTransformerBase(
        string metadataKey,
        string contextKey,
        int priority) : base(metadataKey, priority)
    {
        _contextKey = contextKey;
    }

    protected override TableFilter BuildFilter(IDbTable table, string columnName, QueryTransformContext context)
    {
        var fullTableName = $"{table.TableSchema}.{table.DbName}";

        // Get value from user context - this is required
        if (!context.UserContext.TryGetValue(_contextKey, out var value))
        {
            throw Refused($"{ModuleName} context required but not found. " +
                $"Expected '{_contextKey}' in user context for table '{fullTableName}'.");
        }

        return TableFilterFactory.Equals(table, columnName,
            SingleValue(value, table.ColumnLookup[columnName], context.Model.TypeMapper, fullTableName));
    }

    /// <summary>
    /// The one value to compare <paramref name="column"/> with. A value the host put there typed
    /// (a number, a date, bytes) is compared as it is; text and sequences are what a claim is.
    /// </summary>
    private object SingleValue(object? value, ColumnDto column, ITypeMapper typeMapper, string fullTableName)
    {
        if (value is byte[] or (not null and not JsonElement and not IEnumerable))
            return value;

        if (!ContextScalar.TryRead(value, out var text))
            throw Refused($"{ModuleName} value '{_contextKey}' is not a single value for table '{fullTableName}'.");
        if (text is null)
            throw Refused($"{ModuleName} value cannot be null for table '{fullTableName}'.");
        if (!ContextValueCoercer.TryConvert(typeMapper, text, column, out var converted))
            throw Refused($"{ModuleName} value '{_contextKey}' is invalid for the target column of table '{fullTableName}'.");
        return converted!;
    }

    private static BifrostExecutionError Refused(string message)
        => new(message) { ErrorCode = BifrostExecutionError.AccessDeniedCode };
}
