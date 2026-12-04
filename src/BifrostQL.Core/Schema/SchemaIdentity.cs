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
    /// columns with type, nullability and key, and the model-level metadata. Two hosts that read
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
                foreach (var column in table.Columns.OrderBy(c => c.DbName, StringComparer.Ordinal))
                {
                    text.Append("c|").Append(column.DbName)
                        .Append('|').Append(column.DataType)
                        .Append('|').Append(column.IsNullable ? '1' : '0')
                        .Append('|').Append(column.IsPrimaryKey ? '1' : '0')
                        .Append('\n');
                }
            }
            foreach (var (key, value) in model.Metadata.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                text.Append("m|").Append(key).Append('|')
                    .Append(Convert.ToString(value, CultureInfo.InvariantCulture)).Append('\n');

            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()));
            return Convert.ToHexStringLower(hash.AsSpan(0, 8));
        }
    }
}
