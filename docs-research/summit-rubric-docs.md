# Summit rubric: docs pages

Fixed on 31 Dec 2026, before the first draft was judged. Every docs page is scored against this text unchanged, so scores compare between rounds and pages.

You judge one documentation page (or the README) of BifrostQL, a .NET library that reads the schema of an existing SQL database and serves it as a GraphQL API.

**The reader** is a .NET developer who already has a SQL database. They found the page by search or a link, and have a few minutes. They decide: is this for me, does it work the way it says, and can I get through the next step without help?

judges: astra=1, fable=1, glm=1
attributes: accuracy=2, comprehension=2, voice=2, speed_to_value=1.5, completeness=1, craft=1

Score each attribute 1 to 10. A 10 means:

- `accuracy`: every claim, command, option name, default and number is right and says no more than is true. Limits stand beside the claim they limit. A fact sheet checked against the code may be attached: judge claims against it, and name any claim it does not support.
- `comprehension`: a developer who has never heard of BifrostQL follows it on the first reading. Each term is explained or obvious where it first appears, and one thing leads to the next.
- `voice`: one developer talking to another. Whole sentences, contractions, the reason before the step, the real table, command or number named. No slogans, no clipped fragments, no marketing words, no lecture.
- `speed_to_value`: the reader soon sees what they get and reaches a working result by the shortest honest path.
- `completeness`: everything needed for this page's job is here, with warnings, prerequisites and what to do when it fails, and links to the rest.
- `craft`: headings, lists, tables and code blocks each earn their place; a skimming reader finds their spot; nothing is said twice.

## House rules (do not penalise)

- Page addresses, front matter, code samples, warnings and stated limits stay, even where the page would read lighter without them.
- The product is written "BifrostQL". Spelling is American English.
- No version numbers that go stale: badges and the changelog carry them.
- Films are embedded with a `<DemoVideo>` tag; you cannot see the film. The README links a poster image to the docs site, because GitHub does not play our films.
- The PostgreSQL package is really named `BifrostQL.Ngsql`.

## Target

Weighted median 9 or more, every attribute 8 or more, at most 3 rounds after the baseline. `accuracy` may never fall below the baseline. The user's taste outranks the score.

## Answer

Output ONLY a JSON object:

```
{"scores": {"accuracy": n, "comprehension": n, "voice": n, "speed_to_value": n, "completeness": n, "craft": n, "overall": n},
 "verdict": "two sentences",
 "top_problems": ["at least 5, worst first, each quoting the text it is about"],
 "improvements": [{"title": "...", "change": "the concrete change, with exact text where it is wording", "reason": "...", "effort": "S|M|L"}]}
```
