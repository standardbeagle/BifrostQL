// The rules in this file come from Pluralize.NET.Core 1.0.0 (MIT):
//
// The MIT License (MIT)
//
// Copyright (c) 2013 Blake Embrey (hello@blakeembrey.com)
// Ported to C# by Sarath KCM
// Forked and compiled on .NET Standard by Ricky Vega
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
// THE SOFTWARE.

using System.Text.RegularExpressions;

namespace BifrostQL.Core.Model.Naming
{
    /// <summary>
    /// Turns a plural table name into its singular form for relationship matching.
    /// </summary>
    /// <remarks>
    /// Field and relationship names in the published schema are derived from this output, so
    /// it reproduces Pluralize.NET.Core 1.0.0 exactly, wrong results included ("abuses"
    /// becomes "abus"). Correcting a rule renames things in users' APIs.
    /// </remarks>
    internal static class Singularizer
    {
        // Checked from the last entry to the first; the first match wins.
        private static readonly (Regex Pattern, string Replacement)[] Rules =
        {
            Rule("s$", ""),
            Rule("(ss)$", "$1"),
            Rule("((a)naly|(b)a|(d)iagno|(p)arenthe|(p)rogno|(s)ynop|(t)he)(?:sis|ses)$", "$1sis"),
            Rule("(^analy)(?:sis|ses)$", "$1sis"),
            Rule("(wi|kni|(?:after|half|high|low|mid|non|night|[^\\w]|^)li)ves$", "$1fe"),
            Rule("(ar|(?:wo|[ae])l|[eo][ao])ves$", "$1f"),
            Rule("ies$", "y"),
            Rule("\\b([pl]|zomb|(?:neck|cross)?t|coll|faer|food|gen|goon|group|lass|talk|goal|cut)ies$", "$1ie"),
            Rule("\\b(mon|smil)ies$", "$1ey"),
            Rule("(m|l)ice$", "$1ouse"),
            Rule("(seraph|cherub)im$", "$1"),
            Rule("(x|ch|ss|sh|zz|tto|go|cho|alias|[^aou]us|tlas|gas|(?:her|at|gr)o|ris)(?:es)?$", "$1"),
            Rule("(e[mn]u)s?$", "$1"),
            Rule("(movie|twelve)s$", "$1"),
            Rule("(cris|test|diagnos)(?:is|es)$", "$1is"),
            Rule("(alumn|syllab|octop|vir|radi|nucle|fung|cact|stimul|termin|bacill|foc|uter|loc|strat)(?:us|i)$", "$1us"),
            Rule("(agend|addend|millenni|dat|extrem|bacteri|desiderat|strat|candelabr|errat|ov|symposi|curricul|quor)a$", "$1um"),
            Rule("(apheli|hyperbat|periheli|asyndet|noumen|phenomen|criteri|organ|prolegomen|hedr|automat)a$", "$1on"),
            Rule("(alumn|alg|vertebr)ae$", "$1a"),
            Rule("(cod|mur|sil|vert|ind)ices$", "$1ex"),
            Rule("(matr|append)ices$", "$1ix"),
            Rule("(pe)(rson|ople)$", "$1rson"),
            Rule("(child)ren$", "$1"),
            Rule("(eau)x?$", "$1"),
            Rule("men$", "man"),
            Rule("pox$", "$0"),
            Rule("ois$", "$0"),
            Rule("deer$", "$0"),
            Rule("fish$", "$0"),
            Rule("sheep$", "$0"),
            Rule("measles$/", "$0"),
            Rule("[^aeiou]ese$", "$0"),
        };

        private static readonly (string Singular, string Plural)[] Irregulars =
        {
            ("I", "we"),
            ("me", "us"),
            ("he", "they"),
            ("she", "they"),
            ("them", "them"),
            ("myself", "ourselves"),
            ("yourself", "yourselves"),
            ("itself", "themselves"),
            ("herself", "themselves"),
            ("himself", "themselves"),
            ("themself", "themselves"),
            ("is", "are"),
            ("was", "were"),
            ("has", "have"),
            ("this", "these"),
            ("that", "those"),
            ("echo", "echoes"),
            ("dingo", "dingoes"),
            ("volcano", "volcanoes"),
            ("tornado", "tornadoes"),
            ("torpedo", "torpedoes"),
            ("genus", "genera"),
            ("viscus", "viscera"),
            ("stigma", "stigmata"),
            ("stoma", "stomata"),
            ("dogma", "dogmata"),
            ("lemma", "lemmata"),
            ("schema", "schemata"),
            ("anathema", "anathemata"),
            ("ox", "oxen"),
            ("axe", "axes"),
            ("die", "dice"),
            ("yes", "yeses"),
            ("foot", "feet"),
            ("eave", "eaves"),
            ("goose", "geese"),
            ("tooth", "teeth"),
            ("quiz", "quizzes"),
            ("human", "humans"),
            ("proof", "proofs"),
            ("carve", "carves"),
            ("valve", "valves"),
            ("looey", "looies"),
            ("thief", "thieves"),
            ("groove", "grooves"),
            ("pickaxe", "pickaxes"),
            ("whiskey", "whiskies"),
        };

        private static readonly HashSet<string> Uncountables = new()
        {
            "advice", "adulthood", "agenda", "aid", "alcohol", "ammo", "athletics", "bison",
            "blood", "bream", "buffalo", "butter", "carp", "cash", "chassis", "chess",
            "clothing", "commerce", "cod", "cooperation", "corps", "digestion", "debris", "diabetes",
            "energy", "equipment", "elk", "excretion", "expertise", "flounder", "fun", "gallows",
            "garbage", "graffiti", "headquarters", "health", "herpes", "highjinks", "homework", "housework",
            "information", "jeans", "justice", "kudos", "labour", "literature", "machinery", "mackerel",
            "mail", "media", "mews", "moose", "music", "news", "pike", "plankton",
            "pliers", "pollution", "premises", "rain", "research", "rice", "salmon", "scissors",
            "series", "sewage", "shambles", "shrimp", "species", "staff", "swine", "trout",
            "traffic", "transportation", "tuna", "wealth", "welfare", "whiting", "wildebeest", "wildlife",
            "you",
        };

        private static readonly HashSet<string> IrregularSingulars =
            Irregulars.Select(i => i.Singular).ToHashSet();

        // Where two singulars share a plural ("themselves"), the last one listed wins.
        private static readonly Dictionary<string, string> SingularByPlural =
            Irregulars.GroupBy(i => i.Plural).ToDictionary(g => g.Key, g => g.Last().Singular);

        private static readonly Regex GroupReference = new("\\$(\\d{1,2})");

        public static string Singularize(string word)
        {
            var token = word.ToLower();
            if (IrregularSingulars.Contains(token))
                return RestoreCase(word, token);
            if (SingularByPlural.TryGetValue(token, out var singular))
                return RestoreCase(word, singular);
            if (token.Length == 0 || Uncountables.Contains(token))
                return RestoreCase(word, token);

            for (var i = Rules.Length - 1; i >= 0; i--)
            {
                var (pattern, replacement) = Rules[i];
                var match = pattern.Match(word);
                if (!match.Success)
                    continue;
                return pattern.Replace(word, m => RestoreCase(match.Value, Expand(m, replacement)), 1);
            }

            return word;
        }

        private static (Regex, string) Rule(string pattern, string replacement) =>
            (new Regex(pattern, RegexOptions.IgnoreCase), replacement);

        private static string Expand(Match match, string replacement) =>
            GroupReference.Replace(replacement, r => match.Groups[int.Parse(r.Groups[1].Value)].Value);

        private static string RestoreCase(string original, string changed)
        {
            if (original == changed)
                return changed;
            if (original == original.ToUpper())
                return changed.ToUpper();
            if (original[0] == char.ToUpper(original[0]))
                return char.ToUpper(changed[0]) + changed.Substring(1);
            return changed.ToLower();
        }
    }
}
