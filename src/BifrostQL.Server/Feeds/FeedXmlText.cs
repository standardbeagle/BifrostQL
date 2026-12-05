using System.Text;
using System.Xml;

namespace BifrostQL.Server.Feeds
{
    /// <summary>
    /// Makes a row value representable in XML 1.0. <see cref="XmlWriter"/> escapes markup but throws on
    /// a character XML cannot carry at all (a C0 control other than tab/LF/CR, NUL, U+FFFE/U+FFFF, a lone
    /// surrogate). Any caller who can write a row can store one, so an unclean value would fail the whole
    /// feed for every reader. Each such character becomes U+FFFD; valid surrogate pairs are kept.
    /// </summary>
    internal static class FeedXmlText
    {
        private const char Replacement = '�';

        public static string? Clean(string? value)
        {
            if (value is null)
                return null;

            var firstBad = FirstInvalid(value);
            if (firstBad < 0)
                return value;

            var clean = new StringBuilder(value.Length);
            clean.Append(value, 0, firstBad);
            for (var i = firstBad; i < value.Length; i++)
            {
                var c = value[i];
                if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    clean.Append(c).Append(value[i + 1]);
                    i++;
                }
                else
                {
                    clean.Append(XmlConvert.IsXmlChar(c) ? c : Replacement);
                }
            }
            return clean.ToString();
        }

        private static int FirstInvalid(string value)
        {
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    i++;
                    continue;
                }
                if (!XmlConvert.IsXmlChar(c))
                    return i;
            }
            return -1;
        }
    }
}
