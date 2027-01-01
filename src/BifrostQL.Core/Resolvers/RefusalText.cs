namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// Puts the reasons one write was refused into the one message the caller sees. A reason that
    /// is a sentence is followed by a space, any other by "; ".
    /// </summary>
    internal static class RefusalText
    {
        public static string Join(IEnumerable<string> reasons)
        {
            var text = new System.Text.StringBuilder();
            foreach (var reason in reasons)
            {
                if (text.Length > 0)
                    text.Append(text[^1] is '.' or '!' or '?' ? " " : "; ");
                text.Append(reason);
            }
            return text.ToString();
        }
    }
}
