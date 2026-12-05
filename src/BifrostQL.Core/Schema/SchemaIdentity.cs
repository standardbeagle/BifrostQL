using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using BifrostQL.Core.Model;

namespace BifrostQL.Core.Schema
{
    /// <summary>
    /// A short, stable fingerprint of a loaded model: its tables (exposed and hidden), their
    /// columns with type, nullability and key, and the metadata at every level (model, table,
    /// column), so a reload that only changed metadata from an <c>IMetadataSource</c> (a policy, a
    /// tenant filter) reports a new fingerprint. Two hosts that read
    /// the same schema with the same metadata report the same fingerprint, so a deployment can
    /// check that every instance picked up a migration after a schema reload.
    /// </summary>
    public static class SchemaIdentity
    {
        /// <summary>
        /// The fingerprint of <paramref name="model"/>: 16 lowercase hex characters of a SHA-256
        /// over the model's shape. Not a security token; a collision only makes two schemas look
        /// alike in a status answer.
        /// </summary>
        public static string Of(IDbModel model)
        {
            ArgumentNullException.ThrowIfNull(model);
            var text = new StringBuilder();
            foreach (var table in model.Tables.Concat(model.HiddenTables)
                         .OrderBy(t => t.TableSchema, StringComparer.Ordinal)
                         .ThenBy(t => t.DbName, StringComparer.Ordinal))
            {
                text.Append("t|").Append(table.TableSchema).Append('|').Append(table.DbName).Append('\n');
                AppendMetadata(text, "tm|", table.Metadata);
                foreach (var column in table.Columns.OrderBy(c => c.DbName, StringComparer.Ordinal))
                {
                    text.Append("c|").Append(column.DbName)
                        .Append('|').Append(column.DataType)
                        .Append('|').Append(column.IsNullable ? '1' : '0')
                        .Append('|').Append(column.IsPrimaryKey ? '1' : '0')
                        .Append('\n');
                    AppendMetadata(text, "cm|", column.Metadata);
                }
            }
            AppendMetadata(text, "m|", model.Metadata);

            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()));
            return Convert.ToHexStringLower(hash.AsSpan(0, 8));
        }

        private static void AppendMetadata(StringBuilder text, string prefix, IDictionary<string, object?> metadata)
        {
            foreach (var (key, value) in metadata.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                text.Append(prefix).Append(key).Append('|')
                    .Append(Convert.ToString(value, CultureInfo.InvariantCulture)).Append('\n');
        }
    }
}
