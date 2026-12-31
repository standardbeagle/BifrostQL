# BifrostQL docs and film voice

Write like you're talking to a developer at the next desk, using whole sentences, contractions, connecting words, and the reason before the step. Name the real thing in code or on screen, like `orders` or `Register`, because vague words and marketing talk cost trust. Add a light aside when it fits, use American spelling with the product written BifrostQL, and leave out slogans, em dashes, and "not X but Y" turns.

## Pages

- Keep each sentence to one idea instead of clipping or packing clauses, because readers shouldn't unpack four facts at once.
- Give every bullet and table description a subject, because bare verb fragments read like scratch notes.
- Avoid putting three facts in a parenthesis, because an aside clarifies one detail rather than hiding real instructions.
- Explain each term on first use, like calling GraphiQL the browser query page, so nobody stalls on it.
- State each fact once where the reader needs it, because duplicate notes drift out of sync.
- Put failure symptoms after the step where a reader can hit them, because early warnings slow the working path.
- Keep every claim inside the check behind it, so you don't promise five minutes or an unverified exception type.

## Before and after

**`README.md`**
- Before (at `18afed2b2`): "**Zero-config GraphQL API for your existing database. One connection string. Full API.**"
- After (this pilot): "BifrostQL is a .NET library that reads an existing SQL Server, PostgreSQL, MySQL/MariaDB, or SQLite schema and serves a GraphQL API with queries, filters, sorting, paging, nested relationships, and mutations."
- The rewrite replaces clipped slogans with one whole sentence naming the library, the four engines, and what it serves.

**`site/src/content/docs/index.mdx`**
- Before (at `18afed2b2`): "Authentication is enabled by default and startup throws `ArgumentOutOfRangeException` when `JwtSettings` is missing."
- After (this pilot): "Auth is on by default and startup stops without `JwtSettings`; `DisableAuth: true` turns signing in off for everyone, so keep it to local development and see [Authentication](/BifrostQL/guides/authentication/) to turn it on."
- The rewrite drops an unchecked exception type, states why `DisableAuth` stays local, and links the next step.

**`site/src/content/docs/getting-started/index.mdx`**
- Before (at `18afed2b2`): "BifrostQL turns a database into a GraphQL API in about five minutes."
- After (this pilot): "Suppose you have a SQL Server shop database (`customers`, `products`, `orders`, `order_items`) and need an API that returns orders with their customer and line items."
- The rewrite drops an unchecked timing promise and opens with a real database and problem.

## Films

- Follow one situation from start to end so the closing line answers the opening.
- Open with context that says what's on screen before the hook.
- Pace narration at about 2.5 words a second, and cap the last line at 12 words so it fits the 5 s end card.
- Name the real table, person, or number on screen instead of reading visible commands aloud.
- Put pause marks (`<#0.15#>` to `<#0.3#>`) right before a surprise, number, or turn so they keep their punch.
- Spell ID as "I.D." so the voice reads the letters, and never use the word "agent".
- Use `"emotion"` sparingly, putting `"happy"` only on payoffs and `"calm"` only on limits.

**`site/videos/demos/front-doors/demo.json`**
- Before (first version, `n1`): "In psql, the Postgres command line, a shop's west-region login lists three orders. <#0.25#> There's no Postgres server. Those rows live in SQL Server."
- After (as filmed, `n1` and `n2`): "This shop runs SQL Server. The web app, the analyst, an old service, and the bookkeeper all need its orders, <#0.2#> but they speak different languages. You write the web app's API, copy nightly to Postgres for the analyst, sync Redis for the old service, and export weekly for the bookkeeper. You've probably maintained this."
- The old film started with the product's trick, and the rewrite starts with the integration mess a small business really has, so the solution means something.

## Shared example

Use the shop database from `site/videos/demos/quickstart/db/shop.sql` so each page and its film show the same data. Its four tables are `customers`, `products`, `orders`, and `order_items`, split across the `west` and `east` regions, and order 1 belongs to Ada Park with one trail tent and two headlamps.

## How a page or film gets made

Pull verified facts from the code and live runs before anyone writes prose. A writer model drafts from those facts, an engineer checks each command and claim, and a panel scores the draft against the rubrics in `docs-research/summit-rubric-docs.md` and `summit-rubric-films.md` for at most three rounds. Send every wording fix back to the writer model so the voice stays consistent.

## The user's remarks

These remarks came from the review on 31 December 2026.

- On the front-doors film, the user wrote: "The entire video needs the setup of bifrost gives you multiple interfaces to your data. It has one config and multiple ways to access it. Lay out the thorny integration landscape for an SMB integration setup, then present the solution". Set up the real integration problem a team already maintains before you present BifrostQL, and state the main premise early so each step connects back to it.
- On the quickstart film and page, the user wrote: "Highlight that connecting 4 tables does 4 effiicient queries no matter how many rows." Call out the concrete query or scaling payoff right beside the example that proves it, so readers see why the behavior matters at real table sizes.
- On the README, the user approved it as it was. Use `README.md` as the baseline for voice, structure, and level of detail on the remaining pages.
