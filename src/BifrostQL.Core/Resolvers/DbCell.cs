using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// Reads one result cell from a <see cref="DbDataReader"/> the way every row read should:
    /// as <see cref="DbDataReader.GetValue"/> does, except that an exact number wider than .NET
    /// <see cref="decimal"/> comes back as its exact decimal text instead of failing the read.
    /// <para>The providers convert an exact-number cell to a decimal inside <c>GetValue</c>, and a
    /// decimal holds 28–29 significant digits. A PostgreSQL <c>numeric</c>, a SQL Server
    /// <c>decimal(38,0)</c> holding 10^37 or a MySQL <c>decimal(65,0)</c> can hold more, and
    /// <c>GetValue</c> threw (<see cref="OverflowException"/> or <see cref="InvalidCastException"/>),
    /// losing the whole result. Such a cell is now read through the provider's own exact form
    /// (<see cref="RegisterExactNumberReader"/>, or its provider-specific value) and returned as
    /// plain text, <c>-?digits[.digits]</c>, with the database's scale. Where decimals are already
    /// text (the GraphQL <c>Decimal</c> scalar, the desktop bridge) a wide value is the same text.
    /// A PostgreSQL <c>numeric</c> <c>NaN</c> or infinity, which no decimal holds either, comes back
    /// as <c>"NaN"</c>, <c>"Infinity"</c> or <c>"-Infinity"</c>.</para>
    /// <para>Every read path that materializes client-visible rows calls this, never
    /// <c>GetValue</c>/<c>GetValues</c> directly: the table read (<see cref="SqlExecutionManager"/>),
    /// <c>_rawQuery</c> and the bridge (<see cref="RawSqlExecutor"/>), <see cref="DbReaderExtensions.ReadRow"/>
    /// and the keyed row load of a write.</para>
    /// </summary>
    public static class DbCell
    {
        private static readonly ConcurrentDictionary<Type, Func<DbDataReader, int, string?>> ExactNumberReaders = new();

        /// <summary>
        /// Registers how a provider's reader type returns the exact text of an exact-number cell
        /// that its <c>GetValue</c> cannot convert, or null when it has none for that cell. A data
        /// provider package registers its reader once (its connection factory's static constructor).
        /// </summary>
        public static void RegisterExactNumberReader(Type readerType, Func<DbDataReader, int, string?> read)
        {
            ArgumentNullException.ThrowIfNull(readerType);
            ArgumentNullException.ThrowIfNull(read);
            ExactNumberReaders[readerType] = read;
        }

        private static readonly ConcurrentDictionary<Type, Func<DbDataReader, int, Exception, bool>> NoDateTests = new();

        /// <summary>
        /// Registers how to tell that a provider's <c>GetValue</c> threw because the cell holds a
        /// date that is none, such as MySQL's <c>0000-00-00</c>. Such a cell reads as NULL. The test
        /// gets the reader, the ordinal and the exception. Registered once per provider package, as
        /// <see cref="RegisterExactNumberReader"/> is.
        /// </summary>
        public static void RegisterNoDateTest(Type readerType, Func<DbDataReader, int, Exception, bool> isNoDate)
        {
            ArgumentNullException.ThrowIfNull(readerType);
            ArgumentNullException.ThrowIfNull(isNoDate);
            NoDateTests[readerType] = isNoDate;
        }

        /// <summary>
        /// The cell at <paramref name="ordinal"/>: <see cref="DbDataReader.GetValue"/>'s value
        /// (<see cref="DBNull.Value"/> for NULL and for a stored date that is none), or the exact
        /// text of a number no decimal holds. <c>IsDBNull</c> is false for such a date, so a caller
        /// that wants null calls <see cref="ReadOrNull"/> rather than asking it first.
        /// </summary>
        public static object Read(DbDataReader reader, int ordinal)
        {
            try
            {
                return reader.GetValue(ordinal);
            }
            // The filter reads the exact form only for an exact-number cell, and lets the provider's
            // own exception through when there is none.
            catch (Exception ex) when (ex is not OperationCanceledException
                                       && IsExactNumber(reader, ordinal)
                                       && ReadExactText(reader, ordinal) is { } text)
            {
                return text;
            }
            catch (Exception ex) when (ex is not OperationCanceledException
                                       && Registered(NoDateTests, reader) is { } isNoDate && isNoDate(reader, ordinal, ex))
            {
                return DBNull.Value;
            }
        }

        /// <summary>The cell at <paramref name="ordinal"/>, as <see cref="Read"/>, with NULL as null.</summary>
        public static object? ReadOrNull(DbDataReader reader, int ordinal)
        {
            var value = Read(reader, ordinal);
            return value is DBNull ? null : value;
        }

        /// <summary>Fills <paramref name="row"/> with the current row's cells, as <see cref="DbDataReader.GetValues"/> does.</summary>
        public static void ReadRow(DbDataReader reader, object?[] row)
        {
            var count = Math.Min(row.Length, reader.FieldCount);
            for (var i = 0; i < count; i++)
                row[i] = Read(reader, i);
        }

        private static bool IsExactNumber(DbDataReader reader, int ordinal)
        {
            try { return reader.GetFieldType(ordinal) == typeof(decimal); }
            catch (Exception) { return false; }
        }

        private static T? Registered<T>(ConcurrentDictionary<Type, T> byReaderType, DbDataReader reader) where T : class
        {
            for (var type = reader.GetType(); type is not null && type != typeof(DbDataReader); type = type.BaseType)
                if (byReaderType.TryGetValue(type, out var registered))
                    return registered;
            return null;
        }

        private static string? ReadExactText(DbDataReader reader, int ordinal)
        {
            if (Registered(ExactNumberReaders, reader) is { } read)
            {
                try
                {
                    if (read(reader, ordinal) is { } registered)
                        return registered;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return null;
                }
            }

            // A provider whose provider-specific value is exact (SQL Server's SqlDecimal) needs no
            // registration: its invariant text is the exact number.
            object specific;
            try { specific = reader.GetProviderSpecificValue(ordinal); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
            if (specific is decimal or DBNull)
                return null;
            var text = Convert.ToString(specific, CultureInfo.InvariantCulture);
            return text is not null && ExactNumberText.IsPlain(text) ? text : null;
        }
    }

    /// <summary>
    /// The plain decimal text an exact number is written as: an optional <c>-</c>, digits, and
    /// optionally a <c>.</c> and more digits. No exponent, no sign other than <c>-</c>, no spaces.
    /// </summary>
    public static class ExactNumberText
    {
        /// <summary>True when <paramref name="text"/> is a plain decimal number no longer than
        /// <see cref="Schema.ExactNumericScalars.MaxNumberTextLength"/>.</summary>
        public static bool IsPlain(string text)
        {
            if (text.Length == 0 || text.Length > Schema.ExactNumericScalars.MaxNumberTextLength)
                return false;
            var i = text[0] == '-' ? 1 : 0;
            var start = i;
            while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
            if (i == start)
                return false;
            if (i == text.Length)
                return true;
            if (text[i] != '.')
                return false;
            var fraction = ++i;
            while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
            return i > fraction && i == text.Length;
        }

        /// <summary>
        /// True when two plain numbers have the same digits and scale, ignoring leading zeros of
        /// the integer part and the sign of zero: <c>7.50</c> and <c>007.50</c> agree, <c>7.5</c>
        /// and <c>7.50</c> do not.
        /// </summary>
        public static bool SameDigits(string a, string b) => Normalize(a) == Normalize(b);

        private static string Normalize(string text)
        {
            var negative = text.StartsWith('-');
            var body = negative ? text[1..] : text;
            var point = body.IndexOf('.');
            var whole = (point < 0 ? body : body[..point]).TrimStart('0');
            if (whole.Length == 0) whole = "0";
            var normalized = point < 0 ? whole : whole + body[point..];
            var isZero = normalized.All(c => c is '0' or '.');
            return negative && !isZero ? "-" + normalized : normalized;
        }
    }
}
