using BifrostQL.Core.Utils;
using System.Globalization;
using System.Text.RegularExpressions;
using BifrostQL.Core.Model;

namespace BifrostQL.Core.Forms
{
    /// <summary>
    /// Validates form submission data against the database schema constraints
    /// and optional metadata-driven validation rules.
    /// </summary>
    public sealed class BifrostFormValidator
    {
        /// <summary>
        /// Validates a dictionary of form field values against the table schema.
        /// Skips IDENTITY columns, which the database generates. A primary key the database does not
        /// generate is checked on insert when the form posts it, and left to the database when it doesn't.
        /// </summary>
        public ValidationResult Validate(IReadOnlyDictionary<string, string?> formValues, IDbTable table, FormMode mode)
        {
            return Validate(formValues, table, mode, metadataConfig: null);
        }

        /// <summary>
        /// Validates a dictionary of form field values against the table schema
        /// and metadata-driven validation rules.
        /// When metadata is provided, rules such as MinLength, MaxLength, Min, Max,
        /// Pattern, and input type (email/url) are enforced, matching the HTML5
        /// attributes emitted by BifrostFormBuilder.
        /// </summary>
        public ValidationResult Validate(IReadOnlyDictionary<string, string?> formValues, IDbTable table, FormMode mode,
            FormsMetadataConfiguration? metadataConfig)
        {
            return Validate(formValues, table, mode, metadataConfig, typeMapper: null);
        }

        /// <summary>
        /// Validates with the dialect's <see cref="ITypeMapper"/> so the
        /// schema-derived checks can enforce engine-specific windows (SQL Server
        /// datetime's 1753 floor, tinyint 0–255). Without a mapper the
        /// provider-neutral defaults apply (universal integer ranges, no
        /// temporal window).
        /// </summary>
        public ValidationResult Validate(IReadOnlyDictionary<string, string?> formValues, IDbTable table, FormMode mode,
            FormsMetadataConfiguration? metadataConfig, ITypeMapper? typeMapper)
        {
            var errors = new List<ValidationError>();
            var mapper = typeMapper ?? AnsiSqlTypeMapper.Instance;

            foreach (var column in table.Columns)
            {
                if (ShouldSkipValidation(column, mode, formValues.ContainsKey(column.ColumnName)))
                    continue;

                formValues.TryGetValue(column.ColumnName, out var value);
                var metadata = metadataConfig?.GetMetadata(table.DbName, column.ColumnName);

                if (!ValidateRequired(column, value, mode, metadata, errors))
                    continue;

                if (string.IsNullOrEmpty(value))
                    continue;

                ValidateType(column, value, errors);
                ValidateMetadata(column, value, metadata, errors);
                ValidateSchemaDerived(column, value, mapper, errors);
            }

            return new ValidationResult(errors);
        }

        /// <summary>
        /// The same schema-derived checks the mutation transformer chain runs
        /// (temporal parse + engine window, integer range, decimal precision,
        /// binary length) — one shared implementation, so a value refused on the
        /// GraphQL/adapter surfaces can never pass a server-rendered form.
        /// </summary>
        private static void ValidateSchemaDerived(ColumnDto column, string value,
            ITypeMapper typeMapper, List<ValidationError> errors)
        {
            var rules = Modules.Validation.ValidationRules.ForColumn(column);
            var messages = new List<string>();
            Modules.Validation.SchemaDerivedValueValidator.Validate(
                FormatLabel(column.ColumnName), column, rules, value, typeMapper, messages);
            foreach (var message in messages)
                errors.Add(new ValidationError(column.ColumnName, message));
        }

        private static bool ShouldSkipValidation(ColumnDto column, FormMode mode, bool posted)
        {
            if (column.IsIdentity)
                return true;

            if (mode == FormMode.Delete)
                return !column.IsPrimaryKey;

            if (!column.IsPrimaryKey)
                return false;

            // An update's key only addresses the row. An insert's key may come from a column
            // default, so one that isn't posted is the database's to fill or refuse.
            return mode == FormMode.Update || !posted;
        }

        /// <summary>
        /// Validates required constraint. Returns true if validation should continue
        /// to further checks, false if the field is missing/empty and already errored.
        /// </summary>
        private static bool ValidateRequired(ColumnDto column, string? value, FormMode mode,
            ColumnMetadata? metadata, List<ValidationError> errors)
        {
            if (mode == FormMode.Delete)
                return true;

            var isRequired = BifrostFormBuilder.IsFieldRequired(column, metadata);

            // A cleared checkbox posts nothing, and means false. Only a column the host marked
            // required must be checked.
            if (metadata?.Required != true && TypeMapper.IsBooleanType(column.EffectiveDataType))
                return true;

            if (isRequired && string.IsNullOrEmpty(value))
            {
                errors.Add(new ValidationError(column.ColumnName, $"{FormatLabel(column.ColumnName)} is required"));
                return false;
            }

            return true;
        }

        private static void ValidateType(ColumnDto column, string value, List<ValidationError> errors)
        {
            var dataType = column.EffectiveDataType;

            if (TypeMapper.IsNumericType(dataType))
            {
                // Use InvariantCulture to match the min/max parse in ValidateMetadata;
                // a culture-sensitive check here could accept a value that the
                // invariant parse rejects, silently skipping the range validation.
                if (!decimal.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out _))
                    errors.Add(new ValidationError(column.ColumnName, $"{column.ColumnName} must be a valid number"));
            }
            else if (TypeMapper.IsBooleanType(dataType))
            {
                if (!IsBooleanValue(value))
                    errors.Add(new ValidationError(column.ColumnName, $"{column.ColumnName} must be true or false"));
            }
            // Temporal parseability is checked by ValidateSchemaDerived (the
            // shared SchemaDerivedValueValidator), which also enforces the
            // engine's storable window — a second parse here would double the
            // error for one field.
        }

        private static void ValidateMetadata(ColumnDto column, string value,
            ColumnMetadata? metadata, List<ValidationError> errors)
        {
            if (metadata == null)
                return;

            var label = FormatLabel(column.ColumnName);

            // The column's own length unit, as the mutation path measures it (TextLength.Measure).
            var length = TextLength.Measure(value, column.TextLengthUnit);
            if (metadata.MinLength.HasValue && length < metadata.MinLength.Value)
                errors.Add(new ValidationError(column.ColumnName,
                    $"{label} must be at least {metadata.MinLength.Value} characters"));

            if (metadata.MaxLength.HasValue && length > metadata.MaxLength.Value)
                errors.Add(new ValidationError(column.ColumnName,
                    $"{label} must be at most {metadata.MaxLength.Value} characters"));

            if (TypeMapper.IsNumericType(column.EffectiveDataType) && decimal.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out var numValue))
            {
                if (metadata.Min.HasValue && numValue < DecimalConvert.FromDouble(metadata.Min.Value))
                    errors.Add(new ValidationError(column.ColumnName,
                        $"{label} must be at least {metadata.Min.Value.ToString(CultureInfo.InvariantCulture)}"));

                if (metadata.Max.HasValue && numValue > DecimalConvert.FromDouble(metadata.Max.Value))
                    errors.Add(new ValidationError(column.ColumnName,
                        $"{label} must be at most {metadata.Max.Value.ToString(CultureInfo.InvariantCulture)}"));
            }

            if (metadata.Pattern != null)
            {
                try
                {
                    // HTML5 pattern attribute auto-anchors with ^(?:...)$, so replicate that behavior
                    var anchoredPattern = metadata.Pattern;
                    if (!anchoredPattern.StartsWith("^"))
                        anchoredPattern = "^(?:" + anchoredPattern + ")$";

                    if (!Regex.IsMatch(value, anchoredPattern))
                    {
                        var message = metadata.Title ?? $"{label} format is invalid";
                        errors.Add(new ValidationError(column.ColumnName, message));
                    }
                }
                catch (ArgumentException)
                {
                    errors.Add(new ValidationError(column.ColumnName, $"{label} has an invalid validation pattern"));
                }
            }

            if (metadata.InputType == "email" && !IsValidEmail(value))
                errors.Add(new ValidationError(column.ColumnName, "Invalid email address"));

            if (metadata.InputType == "url" && !IsValidUrl(value))
                errors.Add(new ValidationError(column.ColumnName, "Invalid URL"));

            // The HTML form only offers the enum options, but a hand-crafted POST can
            // submit anything — reject a value outside the declared set rather than
            // silently accepting it server-side.
            if (metadata.EnumValues is { Length: > 0 } enumValues
                && !enumValues.Contains(value, StringComparer.Ordinal))
                errors.Add(new ValidationError(column.ColumnName,
                    $"{label} must be one of: {string.Join(", ", enumValues)}"));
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
        {
            return Uri.TryCreate(value, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }

        private static bool IsBooleanValue(string value)
        {
            return value is "true" or "false" or "1" or "0" or "on" or "off" or "yes" or "no";
        }

        private static string FormatLabel(string columnName)
            => BifrostFormBuilder.FormatLabel(columnName);
    }

    /// <summary>
    /// Represents the result of form validation, containing any errors found.
    /// </summary>
    public sealed class ValidationResult
    {
        public ValidationResult(IReadOnlyList<ValidationError> errors)
        {
            Errors = errors;
        }

        public IReadOnlyList<ValidationError> Errors { get; }
        public bool IsValid => Errors.Count == 0;
    }

    /// <summary>
    /// Represents a single validation error for a specific form field.
    /// </summary>
    public sealed class ValidationError
    {
        public ValidationError(string fieldName, string message)
        {
            FieldName = fieldName;
            Message = message;
        }

        public string FieldName { get; }
        public string Message { get; }
    }
}
