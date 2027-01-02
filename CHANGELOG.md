# Changelog

All notable changes to BifrostQL after `3c42a60` (`[DART-xDCKBXmI5qsv] add app-builder extraction plan from Membership Manager build`).

The format loosely follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## Versions

Each section is headed by the git tag that shipped it and names its NuGet build. NuGet
packages are versioned `0.5.<CI run number>` from `v0.5.0` on, and `0.4.<CI run number>` before, so
a NuGet number does not match its tag: tag `v0.4.28` is NuGet `0.4.740`. Every `BifrostQL.*` package is
published at the same version on each release, so keep them on one version in a host. When a
tag's publish failed, its changes first reached NuGet with the next tag, and the section is headed
by that tag.

| Tag | Date | NuGet build |
|-----|------|-------------|
| v0.5.0 | 2027-01-02 | 0.5.x |
| v0.4.63 | 2026-12-31 | 0.4.1326 |
| v0.4.62 | 2026-12-29 | 0.4.1293 |
| v0.4.61 | 2026-12-27 | 0.4.1245 |
| v0.4.60 | 2026-12-26 | 0.4.1192 |
| v0.4.59 | 2026-12-26 | 0.4.1163 |
| v0.4.58 | 2026-12-26 | 0.4.1153 |
| v0.4.57 | 2026-12-25 | 0.4.1142 |
| v0.4.56 | 2026-12-24 | 0.4.1094 (0.4.1101 is the same commit again) |
| v0.4.55 | 2026-12-16 | 0.4.1050 |
| v0.4.54 | 2026-12-16 | 0.4.1042 |
| v0.4.53 | 2026-12-16 | 0.4.1037 |
| v0.4.52 | 2026-12-14 | 0.4.1028 |
| v0.4.51 | 2026-12-14 | 0.4.1022 |
| v0.4.50 | 2026-12-12 | 0.4.1000 (v0.4.48 and v0.4.49's publishes failed) |
| v0.4.49 | 2026-12-12 | not published (build tests failed) |
| v0.4.48 | 2026-12-12 | not published (release tests failed) |
| v0.4.47 | 2026-12-11 | 0.4.989 |
| v0.4.46 | 2026-12-11 | 0.4.982 |
| v0.4.45 | 2026-12-11 | 0.4.974 |
| v0.4.44 | 2026-12-10 | 0.4.935 |
| v0.4.43 | 2026-12-06 | 0.4.919 |
| v0.4.42 | 2026-12-06 | 0.4.916 |
| v0.4.41 | 2026-12-06 | 0.4.912 |
| v0.4.40 | 2026-12-05 | 0.4.908 |
| v0.4.39 | 2026-12-05 | 0.4.904 |
| v0.4.38 | 2026-12-05 | not published (release tests failed) |
| v0.4.37 | 2026-12-05 | not published (release tests failed) |
| v0.4.36 | 2026-12-05 | not published (release tests failed) |
| v0.4.35 | 2026-12-05 | not published (release tests failed) |
| v0.4.34 | 2026-12-05 | 0.4.892 |
| v0.4.33 | 2026-11-30 | 0.4.867 |
| v0.4.32 | 2026-11-29 | 0.4.858 |
| v0.4.31 | 2026-11-22 | 0.4.837 |
| v0.4.30 | 2026-11-22 | 0.4.831 |
| v0.4.29 | 2026-11-22 | 0.4.819 |
| v0.4.28 | 2026-11-09 | 0.4.740 |
| v0.4.27 | 2026-11-02 | 0.4.731 |
| v0.4.26 | 2026-11-02 | 0.4.729 |
| v0.4.25 | 2026-11-01 | 0.4.727 (v0.4.24's publish failed) |
| v0.4.23 | 2026-10-19 | 0.4.711 |
| v0.4.22 | 2026-10-17 | 0.4.709 (v0.4.21's publish failed) |
| v0.4.20 | 2026-09-21 | 0.4.688 |
| v0.4.19 | 2026-09-17 | 0.4.685 (v0.4.18's publish failed) |
| v0.4.17 | 2026-09-02 | 0.4.597 |
| v0.4.16 | 2026-08-31 | 0.4.590 |
| v0.4.15 | 2026-08-24 | 0.4.583 |
| v0.4.14 | 2026-08-24 | 0.4.581 |
| v0.4.13 | 2026-07-07 | 0.4.494 |
| v0.4.12 | 2026-07-05 | 0.4.484 |

The npm packages `@bifrostql/react` and `@bifrostql/types` are released on their own; see
`packages/@bifrostql/react/CHANGELOG.md`. Version 0.4.0 of both shipped with v0.4.28.

To upgrade across several builds, read every section from your build up to the target and
apply each breaking or behaviour-change step on the way.

## Unreleased

- **Personal columns can be cleared from a row while the row stays.** `retain` and `ttl` delete whole rows, and an
  update that empties a column leaves the old value in the change history. In versions after NuGet `0.5.1815`,
  `clear-columns: name, email` with `clear-after: 30d after closed_at` empties those columns once the time has
  passed, on live and on soft-deleted rows: `null` where the column may be null, empty text where it is `NOT NULL`.
  In the same transaction the old values leave every `before` and `after` of the row's history and its stored undo
  records, and the history gets an entry with `op` `clear` that names the columns and holds no value. On a
  tenant-filtered table that goes for the entries that hold the row's tenant: one of the same key with `NULL` or
  another tenant stays, and the clear logs a warning when such an entry holds a value of a cleared column. Once its
  tenant is filled in, the next pass clears it too. An undo record of the same key with another tenant, or none, stays
  too. An undo of a change from before the clear passes that row over
  with `ERASED`. The retention service does it in its normal pass, with the same dry run, and its log line ends with
  the number of rows cleared. A value entered later is cleared again by the next pass. So is a row that someone
  emptied by hand, before its time or after a clear, as long as its history or its undo records still hold a value. A
  pass looks up at most 10,000 such empty rows per table and tenant, and the next one goes on behind them. An
  encrypted column is cleared with its blind index. Model load refuses a column that its type, a key or a unique
  index keeps from being cleared in every row, or that another rule reads, and the combination with
  `approval: enabled`. A unique index over an expression, such as `lower(email)`, is not seen at load: there the
  clear of a second row fails and is counted. BifrostQL's rules about who the caller is do not stop a clear, which
  has no caller: with `policy-actions: read, update[manager]` and `email { read-requires: manager }` the rows are
  cleared, and a caller without the role is refused as before. The tenant filter, `policy-write-when` and a host's
  own transformers do apply, and a row whose tenant is null is never cleared. A `history-writer` plugin takes part by
  implementing `IHistoryWriter.ClearAsync`; without it, the clear of a row is refused and rolled back. A plugin
  cannot be asked what it still holds, so the history of a row emptied by hand stays with it. Out of reach, as for a
  purge: rows already deleted from the table, other tables, outbox rows and delivered events, pending changes, stored
  operation results, uploaded files, backups, logs, replicas and encryption keys. `bifrost undo-scrub` follows
  `clear` entries too.
- **A history entry records a text key as the row stores it.** An update sent for `m1` to the row `M1`, in a table whose
  key ignores letter case, was recorded under `m1`; now every entry of the row has the key `M1`, and a `CHAR` key has the
  padding the database returns. No read is added. Entries recorded earlier stay as they are: where `entity_id` tells the
  spellings apart, name each one in the filter (`_in`) to read them all.
- **Behaviour change: `retain` and `ttl` also purge tables where only some callers may delete.** In versions after
  NuGet `0.5.1815` the purge, which has no caller, is not judged by the rules about who the caller is:
  `policy-actions` (such as `delete[manager]`, or no `delete` at all), the rules on single columns,
  `policy-row-scope`, `policy-write-scope`, `auto-filter` and `link-read`. Until now each of them refused it, and the
  rows stayed. **Rows on such a table that expired long ago are deleted for good by the first pass after the upgrade,
  which a host starts at once, so run a dry run first** (`PurgeEndpointsOnceAsync(dryRun: true)`). Only a `ttl` on a
  table with `soft-delete` marks them deleted instead. To keep today's effect, remove `retain` or `ttl` from that
  table before you upgrade. On a table with `approval: enabled` a `ttl` purge now queues those rows for approval
  instead. A caller without the role is refused as before, `_hardDelete` included. The tenant filter, foreign keys,
  triggers, `policy-write-when` and the required `soft-delete-hard-role` still apply.
  own transformers do apply, and a row whose tenant is null is never cleared. A policy that limits the delete still
  refuses the deletes of `retain` and `ttl`. A `history-writer` plugin takes part by implementing
  `IHistoryWriter.ClearAsync`; without it, the clear of a row is refused and rolled back. A plugin cannot be asked
  what it still holds, so the history of a row emptied by hand stays with it. Out of reach, as for a purge: rows
  already deleted from the table, other tables, outbox rows and delivered events, pending changes, stored operation
  results, uploaded files, backups, logs, replicas and encryption keys. `bifrost undo-scrub` follows `clear` entries
  too.
- **An update of a row with a binary primary key is recorded in the change history.** On a table with `history: enabled`,
  an update that gave the key as base64 text was refused and rolled back.

## 0.5.0 — 2027-01-02 (table titles, image previews, purges that clear history and undo, internal tables closed by default)

Tag `v0.5.0` · NuGet `0.5.x`.

- **A user id of digits leaves its audit row when the audit column is text.** After a transition, `state-audit: after-commit`
  (the default) took a user id or tenant such as `42` or `007` for a number whatever the column was, so a text
  `actor_user_id`, as the state machine guide shows it, could refuse the row or lose the leading zeros. The value now takes the type
  of the column: text stays as it is, a number column gets a number, a UUID column a UUID. A value that does not fit,
  such as `anonymous` in a number column, still writes no row and leaves the transition committed, and the logged
  error now names the table and the column.
- **An operation id record answers only the exact key it was written under:** tenant, caller, operation id and field
  name, character for character. A write whose key differs from a recorded one only in a way the store's collation
  ignores is refused with `OPERATION_ID_REUSED` and writes nothing. The server logs a warning then, and at startup
  when the collation's name shows that it ignores case or accents. Hosts need no change. The operation id guide
  now creates the SQL Server and MySQL tables with binary collations, and has the statements for an existing table.
- **The editor and the desktop app can save a row on a table with a `concurrency-token`.** Every update of such a row was
  refused with `INVALID_VALUE`, because the editor left the token out. It now sends the token each row was read with,
  from the record dialog, cell edits, the content panel, forms and bulk edit, and the token is no longer a field the
  user can change on an existing row. When someone else changed the row first, nothing is saved: the editor says so,
  keeps what was typed and offers to load the current row.
- **`_dbSchema` names a table's `concurrency-token` column to every caller who may read that column.** Only admin
  callers got this entry of the table's `metadata`, so another client could not tell which column an update must send
  back. A caller who may not read the column still does not see its name.
- **A foreign key of 0 that names no row reads as no link in the editor.** A database without constraints often stores 0
  for "none": WordPress does for every post with no parent, and the grid marked each one "no match" in red. In a
  numeric column it now shows a muted 0 on screen, and text (a form field, an export, a chart) and screen readers
  say `(none)`. The text `0` in a text column, and other keys with no row, keep the mark.
- **Undo puts a row back that its change set wrote more than once.** A server operation that edited one row twice,
  or a batch that inserted a row and then edited it, ends `undone` with the row as it was before the change set. Each step
  of an undo now records that it ran: it sets its delta's `inverse_op` to `applied`. A later `undo` of an interrupted one
  goes by that record, also on rows with `updated-on` or `updated-by` columns. A write by someone else, after the change
  set or between two steps, is still a `CONFLICT` and stays, and so does a row inserted under the key of a deleted one.
  The server's database login needs `UPDATE` on `change_set_deltas`.
- **A MySQL or MariaDB zero date (`0000-00-00`) reads as `null`, and its row can be read.** WordPress stores that value
  in `post_date_gmt` for every draft, and up to NuGet 0.4.1326 one draft made every read of those columns fail. In
  versions after NuGet 0.4.1326 a date with a zero month or day reads as `null` too, and no connection string option is
  needed. **Breaking for generated clients:** a `NOT NULL` date column whose declared default is the zero date is now a
  nullable field in the GraphQL schema and in the schemas of the other protocols, so generate typed clients again. Other
  date columns keep their type; a zero date in a `NOT NULL` one of those costs that row, with an error naming the field,
  and not the page. In a column with the zero default, filters, groups, pivots and `ttl` treat the zero date as no date:
  `_eq: null` finds it and `_lt` does not. Filters still compare a date with only a zero month or day, such as
  `2026-00-00`, as the value that is stored, so `_eq: null` does not find it: MySQL could not use an index to look for
  those dates. An update that leaves the column out keeps the stored value, and writing `null`
  to the `NOT NULL` column is refused. Where an `undo` would have to store a value the column refuses, such as a zero
  date in MySQL's strict mode with the binary log off, it lists the row as a conflict with `INVALID_VALUE` and goes on with the other rows.
  Remove `ConvertZeroDateTime=True` from the connection string if you set it, because it reads these dates as `0001-01-01`.
- **A feed leaves out a row without a date.** One row whose `feed-timestamp` was `NULL` made the whole feed answer `404`,
  on every database. The query now skips such rows, so they do not count toward the item limit.
- **A row whose `concurrency-token` is `null` can be updated.** Every update of such a row was refused with `INVALID_VALUE`,
  because `null` counted as a missing token. Send the `null` you read: the update runs only while the row still holds no
  token, and it sets one, so a second update that sends `null` gets `CONFLICT`. This covers nullable date-time and number
  tokens, and MySQL zero dates in a column with the zero default. Leaving the token out is still refused.
- **`_nin: []` on a MySQL column with the zero default returns the rows without a date too.** An empty list excludes
  nothing, and a row with a real `NULL` was already returned.
- **A row with a MySQL zero date in a link column is linked to no row.** When a foreign key was a date column with the
  zero default and the parent table held a zero date too, the two rows were linked, and a filter or an `_agg` over the
  link counted them. The link now reads as `null` or an empty list, as it does for a real `NULL`.
- **`AllowZeroDateTime=True` in a MySQL connection string no longer changes what a date reads as.** With that option the
  driver returned each date as an object of its own type. BifrostQL now turns the option off for its connections: a zero
  date reads as `null`, and every other date as its value.
- **A column heading's info card no longer covers the first rows of the table.** It opened below the heading, so a
  pointer that crossed the heading on its way to the first row landed on the card, and the click was lost. It opens above.
- **A record saves when a field nobody touched is blank in a required column.** The editor's record form and the form
  runner refused any edit of such a row ("is required"): a WordPress draft, for one, has an empty excerpt and no
  publishing date. Both forms now check only the fields you changed, and the form runner, like the record form, sends
  only those, so a save no longer writes old values back over someone else's change.
- **An enum field reads a value stored in another spelling.** Where the column's collation ignores case (or the
  engine ignores trailing spaces), the foreign key accepts `OPEN` for the lookup value `open`, and the field read
  nothing; it now reads `OPEN`'s member. An enum member in a relationship filter or in a filtered update's `where`
  is now translated to the stored value, where it matched nothing or only by luck of the collation.
- **`_dbSchema.allowedActions` no longer offers writes that cannot happen.** Every view listed `create`, `update`
  and `delete`. A view now lists only the inserts and deletes its database would accept, and `update` is left out of
  any view or table without a primary key (unless filtered updates are enabled on it), where it changed nothing.
- **The forms sample (`examples/forms-sample`) builds and its forms work.** It no longer compiled, its new, edit and
  detail links answered 404, and a submitted form went nowhere. It now targets .NET 10, serves every route it links to,
  checks and applies each create, update and delete to its in-memory rows, and sorts and searches its lists. It is
  part of the solution, and `BifrostQL.Host.Test` drives it.
- **`bifrost test` and `bifrost doctor` check PostgreSQL, MySQL and SQLite databases** too. They opened every
  connection string with the SQL Server driver. A SQLite `Data Source` that names no file now fails, here and in
  `watch`, `serve`, `schema`, `export`, `config-generate`, `config-validate` and `undo-scrub`, where each created an
  empty database there. `Mode=ReadWriteCreate` and in-memory strings work as before. Every host now takes a SQLite URI
  (`Data Source=file:...`) and a quoted path (`Data Source="my shop.db"`) for SQLite, where it guessed SQL Server.
- **`bifrost watch` works, on every engine.** On SQL Server every check failed with `Invalid column name
  'TABLE_TYPE'`, and it opened a PostgreSQL, MySQL or SQLite connection string with the SQL Server driver. It now
  reads the schema as the server does, and also notices changes to views and indexes.
- **A cleared checkbox passes form validation.** `BifrostFormValidator` refused a submission that left a `NOT NULL`
  boolean unchecked ("is required"), although a browser posts nothing for it and the generated form does not ask for
  it. Its absence is now accepted; a column you configure as `Required` must still be checked.
- **`_canCreate`, `_fileUploadTarget`, `_fileUpload` and `_fileDelete` answer for the tables `_dbSchema` lists to the
  caller.** Where one of them would refuse or answer `false` for a table it does not list, the answer is `The requested
  table was not found.` A write the caller may make still succeeds, and a listed table keeps its messages. A bare name
  that several schemas have is the one table of them the caller is shown.
- **The gRPC door settles the caller and the method before it reads the request message.** A method that is not
  available to the caller is `UNIMPLEMENTED`, or `UNAUTHENTICATED` without a credential, whatever message is sent.

- **Breaking: the sign-in limits of the Redis and PostgreSQL doors count failures, as the LDAP door's do.** A sign-in
  does not count. `MaxAuthAttemptsPerAccount` is per address and account, with a default of 10 at both doors. The new `MaxAuthAttemptsPerAccountAcrossSources` (100) limits one account over all addresses, and
  an address that signed in to the account in the last 24 hours is not refused by it. Raise `MaxAuthAttemptsPerAccount` for
  a connection pool that opens more than 10 connections at once before its first sign-in.
- **At the Redis and PostgreSQL doors, login names that differ only in case share one count** toward the sign-in limits,
  in versions after NuGet `0.4.1326`.
- **Breaking: `RespWireOptions.PasswordHashIterations` (100000) and `PasswordHashAlgorithm` (`HMACSHA512`) declare the
  password hashes of the Redis door's credential store.** The defaults are those of ASP.NET Core's `PasswordHasher` since
  .NET 7. A login whose hash has other settings is refused with `WRONGPASS`, and the server log names it. A store with
  hashes of its own settings, or from an earlier .NET, sets the two options.
- **`PgWireOptions.DecoySaltSecret` keeps the SCRAM salt for an unknown login name the same across restarts and
  instances.** Without it each instance makes a key at start, and a warning says so.
- **A sign-in the credential store gives no answer for does not count toward the limits** of the LDAP, Redis and
  PostgreSQL doors. `ILdapBindObserver` gets it as the new outcome `StoreUnavailable`.
- **The chat no longer tells people it made up an earlier answer.** A conversation keeps an answer's text and not
  the lookups behind it, so on the next question the model could take its own correct figures for a guess and say
  so. It is now told that the lookups are left out. Text written before and after a lookup is also two paragraphs
  now, where it used to run together as "now.The".
- **A server-rendered insert form checks a key the user types.** `BifrostFormValidator` skipped every primary key, so a blank key, or text in a number key, passed validation on a table whose key the database doesn't generate, although `BifrostFormBuilder` marks that field required. A posted key is now checked like any other field; a key that isn't posted is still left to the database.
- **A table shows rows written elsewhere in the desktop app.** A record saved in a form, or changed by a statement in
  the SQL editor, was missing from the Data tab for up to five minutes. The table now reads its rows again. A page
  that embeds the editor can ask for the same after its own writes with `notifyRowsChanged()`.

- **A stopword no longer empties a `_search` on PostgreSQL and MySQL.** `_search: "the fox"` returned no rows, because
  the index leaves "the" out. Such a word is now ignored beside another term; a search of stopwords alone still finds
  nothing. On MySQL this covers InnoDB's built-in stopword list, not one you configured yourself.
- **A `_search` phrase on PostgreSQL stays within one column.** `"fox lazy"` matched a row whose title ends in "fox" and
  whose body starts with "lazy".
- **Lookup-table enum values that differ only in spaces, hyphens, case or punctuation are all published.** With `on hold`
  and `on-hold` in the table, only one became `ON_HOLD`; rows with the other read as null or failed, and no filter
  matched them. They are now `ON_HOLD` and `ON_HOLD_2`, in the sort order of the stored values, and the server log names
  the ones that got a suffix. A client may see a new enum member.
- **A `many-to-many` entry over a composite foreign key is refused when the model loads.** It used to load and publish a
  field that failed on every query. If you have one, remove the entry and read through the junction table instead.

- **Several SQL results no longer run into each other.** They shared the pane by shrinking: the "Stopped at the
  error" line lay over the error, and a result of three rows showed one. The list of results scrolls instead.
- **A pivot over too many columns says "more than 100 distinct values".** It gave 101 as the count, which is only
  where the server stops counting.
- **A Sankey chart in a narrow dashboard tile no longer runs backwards.** The chart kept 130 pixels free on each side, so in a tile narrower than that its width went below zero and the flow was drawn mirrored, with the target column on the left. The labels sit inside the bars, so the chart now uses the whole width. The flow diagrams in the Performance pane had the same fault.
- **The record form asks before it drops what you typed.** Moving to another record, New, Go, Close and Delete, in
  the form or a child form, showed the next thing and lost unsaved values without a word. They now ask first.

- **Charts, slicers and pivot totals say when the server's row limit cut them.** With `max-query-rows` at 100 or
  lower, a chart drew part of its groups, a slicer listed part of its values and pivot subtotals were left out,
  all without a word. Each now says so, with the server's number, and a running total no longer blames Top N for it.

- **A KPI card over a date column counts the running period as running on its last day.** On 31 December it
  showed Q4 as a finished quarter and compared it with Q3.

- **The Charts and Pivot panes show the filter their data is under, and let you remove it.** A chart made with the
  grid's Visualize, or saved that way, narrowed its numbers without saying so.

- **The pivot no longer offers the Columns field as a row**, and says why when one is dragged onto Rows.

- **"Saved" goes away once you change a chart, pivot, form or metadata profile**, so it no longer stands beside
  unsaved changes.

- **`bifrostui vault remove` and `vault export` exit 1 for a server that is not in the vault.**

- **`bifrostui vault export` and `vault list --json` warn on stderr that the output holds passwords in plain
  text.** What they print to stdout is the same.

- **A SQL Server certificate that is not trusted is said so**, with the Trust Server Certificate setting to turn
  on, where the desktop app showed a "pre-login handshake" error: for a saved server and when it lists databases. The
  certificate is checked as before.
- **Broken JSON is said, not saved without a word.** In the content panel, Format now says why it cannot format, and
  Save asks before it stores text that no longer parses in a text column (`Save as is` stores it). The record form keeps
  Format and notes the reason under the field.
- **A JSON column gets the text you typed.** A JSON string such as `"123"` was saved as the number 123, other strings
  were refused, and integers past 2^53 were rounded.

- **Query builder: joining through a junction table now runs.** Taking the offered many-to-many join ended in "Table … is not connected to the query by any join".
- **Query builder: removing every table lets go of the saved query**, so Save no longer overwrites it with the next design. Removing a table also drops the join offers that name it.
- **ER diagram: the exported PNG keeps arrowheads, dashed lines and edge labels**, and says "No primary key (read-only)" as the diagram does.
- **ER diagram: a relationship label no longer covers its whole line.**
- **ER diagram: "Open in ERD" on a junction table shows the whole diagram**, not the previously chosen table's neighbourhood.
### Added

- **A table can have a `title`, the name people see for it** in the desktop app, the edit-db editor and refusal
  sentences: `dbo.ord_hdr { title: Orders }`. GraphQL names stay as they are. Every caller who may read the table gets
  the title in `_dbSchema`.
- **`display-format: image` marks a column that holds the web address of a picture.** The editor shows the file name,
  and loads the picture when you open the cell, not before. After you move to another row, a button names the
  server and loads the picture when you press it.
- **`<table>History` follows the table's `auto-filter`.** Give the history table a nullable column with the name, type
  and size of each column the filter scopes reads on, and every entry records the row's value there (the old value for
  a delete; a filter only a profile sets is recorded by writes through that profile). The trail then applies the
  table's own filter: the same alternatives, the same bypass role, and `ACCESS_DENIED` for a missing claim. Entries
  without a value in those columns, such as older ones, are read only by the bypass role until you fill the columns
  in. A history table with an `auto-filter` or `policy-row-scope` of its own keeps that one. When the columns are not
  there, model load logs a warning and the trail reads as before; `:root { history-require-scope: enabled }` makes it
  a load error. A profile that stops the trail from following the filter needs `allowWidening`.
- **Model load checks history tables against the row filters a host registers in code.** When an `IFilterTransformer`
  of your own applies to a tracked table and not to its history table, load logs one warning for the table, and
  `history-require-scope` refuses the model. Make the filter apply to the history table too, turn `history` off on the
  table, or store its changes with a `history-writer` plugin. `AppliesTo` is asked without a caller here; one that
  throws counts as applying.

- **`bifrost undo-scrub` clears erased rows from the undo store.** It reads the `erase` entries of the history tables
  and clears the stored values of the deltas written before each one. Run it once after upgrading if retention purges
  a `deferrable` table, and after restoring the undo store from a backup. From .NET it is `DeferredErasedRows.ClearRecordedErasuresAsync`.

- **A retention purge erases the rows that go with its row.** Rows the database removes through `ON DELETE CASCADE`, at
  any depth, get an `erase` entry in place of their change history and lose their values in the undo store, in the
  purge's transaction. Model load logs a warning for a cascading foreign key that leads out of the model.
  `bifrost undo-scrub` finds such rows too; run it once after upgrading. The retention guide lists what is out of reach.
  `AddBifrostQL` registers the hook; a host that builds its own hook lists adds `CascadeErasureHook` to both.

### Changed

- **Behavior change: only the approval engine writes `pending_changes`, on every endpoint.** The rule held on an endpoint
  whose own metadata sets `approval: enabled`. It now holds on every endpoint that serves the table, also where no table
  requires approval: inserts, updates and deletes through BifrostQL are refused with `ACCESS_DENIED`, a `retain` or `ttl`
  purge of that table included, and a read returns the changes the caller may see there. `approve` and `reject` work as
  before, and so does your own SQL. A table named `pending_changes` without all of the queue's columns is not affected
  on an endpoint without `approval`.

- **Breaking: a workflow trigger that could never start is refused when the configuration loads.** An `on-state-transition`
  trigger needs `table`, `from` and `to`, an `on-mutation` trigger needs `table` and an `action` of `insert`, `update`
  or `delete`, and a `scheduled` trigger needs `runOnTick: true` or a positive `intervalSeconds`. Without one of
  these the workflow loaded and never ran, and nothing said so. The error detail names the workflow and the key. A
  configuration with such a trigger has to be completed or the workflow removed.
- **Breaking: a workflow that starts from a row BifrostQL wrote itself runs as the caller.** That row can be the
  `audit_log` row of a state transition, a new API token or a saved connection. The workflow has the caller's identity,
  roles and tenant, and each of its steps except `audit` follows the policy of the table it writes, as after a write the
  caller made. If you have an `on-mutation` workflow on one of these tables, give its callers the actions its steps need
  in `policy-actions`. A workflow that starts from a re-encrypted row can update another table with `encrypt` columns.
- **Breaking: an observer of a row BifrostQL wrote itself gets the context of the caller.** An `IMutationObserver` or
  `IStateTransitionObserver` of your host gets the caller's identity, roles and tenant, and the reason given for a
  transition, but no longer what BifrostQL notes there about its own write. A write the observer makes through BifrostQL
  with that context follows the policy of the table it writes, as after a write the caller made. Give the callers the
  actions it needs in `policy-actions`, or let the observer write with a context your host builds. Hooks inside the
  transaction (`IBeforeCommitMutationHook`, `IInTransactionMutationHook`) get the same context as before.

- **Breaking: WordPress and Drupal account data is hidden unless you publish it.** In versions after NuGet
  `0.4.1326`, the columns `user_pass` and `user_activation_key` of `wp_users`, `activation_key` of `wp_signups` and
  `pass` of Drupal's `users_field_data`, and the tables `wp_usermeta` and Drupal's `sessions`, have
  `visibility: hidden` by default. `wp_users` has no `_meta` field then, and queries and writes that name any of these
  are refused. A rule of your own wins: `"*.wp_usermeta { visibility: visible; policy-actions: read[support]; }"`
  publishes the table to callers with the `support` role (`support` stands for a role of yours) and brings
  `_meta` back. `policy-actions: read` without the brackets would let every caller read the table. With
  `auto-detect-app: disabled` nothing is hidden.

- **Breaking: the hook inbox is closed to API callers, and an operator can open it for reading.** In versions after
  NuGet 0.4.1326 the table `Hooks:Inbox:Table` names follows the rule of the outbox: no endpoint and no profile of the
  host serves it until the endpoint's base metadata names it, without a wildcard, and sets `visibility: visible`:
  `public.webhook_inbox { visibility: visible; policy-actions: read[operator] }`. Inserts, updates and deletes through
  the API are refused with `ACCESS_DENIED` in every case. Another endpoint of the host closes the table too when it
  has the inbox columns. The hook routes, triggers, functions, other SQL and the retention purge work as before, and
  a `visibility: hidden` rule on the table may stay.
- **Breaking: the table `outbox-table` names is closed to API callers, and opens for reading only.** No endpoint and no
  profile of the host serves it, over GraphQL or any other protocol, until the endpoint's base metadata names it without
  a wildcard and sets it visible: `dbo.__outbox { visibility: visible; tenant-filter: tenant; policy-actions: read }`.
  Inserts, updates and deletes through the API are refused, also when `policy-actions` lists them: the event writer and the
  dispatcher write the table, and your own SQL, triggers and functions queue rows as before. Add the rule where a screen or
  an adapter reads the outbox through BifrostQL; `OutboxRequeue.RequeueAsync` and `retain`/`ttl` on the table
  need none. `visibility: hidden` on the outbox no longer stops the model from loading.
- **Breaking: the undo store is closed to API callers, and `change_sets` opens for reading.** `change_sets` is not
  served, over GraphQL or any other protocol, until the endpoint's base metadata names it without a wildcard and lists
  `read`: `dbo.change_sets { tenant-filter: tenant; policy-actions: read }` (or sets `visibility: visible`). It is then
  read only, and a profile cannot open it. Add the rule where a screen or an adapter looks up change set ids;
  `undo`, the review queue and the release pass need none. `change_set_deltas` has no tenant column and holds whole rows:
  an endpoint with a `deferrable` table refuses every read of it, and another endpoint serves it only when its base
  metadata names it with `visibility: visible`. A table with one of these names that lacks the store's columns is not affected.
- **Breaking: audit tables are closed to API callers, and open for `read` and `create` by name.** In versions after NuGet
  0.4.1326 this covers every table `state-audit-table` names, and `audit_log` on a host where a table has a `state-column`.
  No endpoint and no profile serves one until the endpoint's base metadata names it without a wildcard and lists the
  action: `main.audit_log { tenant-filter: tenant_id; policy-actions: read, create[workflow.audit] }`. Updates and deletes
  are refused with `ACCESS_DENIED` in every case. Add `read` where a screen shows the trail, and `create` where your own
  endpoint inserts rows through `IBifrostWorkflowExecutor` with the caller's context. Audit rows BifrostQL
  writes itself, the retention purge and key rotation need no rule.
- **Breaking: history, operation-id and upload tables are closed on every endpoint of the host.** In versions after NuGet
  0.4.1326 a table that `history-table`, `operation-id-store` or `file-upload-store` names in one endpoint's metadata is not
  served by another endpoint either, when it has that table's columns. To read one there, name it in that endpoint's base metadata
  without a wildcard: `dbo.__history { visibility: visible; policy-actions: read[operator] }`. Writes stay refused.
  `<table>History` works as before.
- **Breaking: a `blind-index` column belongs to one encrypted column.** Model load refuses two encrypted columns of a
  table that name the same `blind-index` column, and names both: give each its own index column. A
  `Connectors:ConnectionsTable` with a `blind-index` on `access_token`, `refresh_token` or `token_expires_at` is refused
  when a connector call opens it: remove the index from those columns.
- **Undo on a `deferrable` table restores encrypted columns.** Stored ciphertext goes back unchanged, a value stored as
  plain text is encrypted, and the blind index is derived from the plaintext. Ciphertext that does not decrypt is refused.
- **A retention purge that follows a cascade may need a new database right.** It locks the rows that go with its row, so the
  server's login needs more than reading on the purged table and on each table on the way to one with change history or
  undo records. PostgreSQL: `GRANT SELECT, UPDATE (id) ON parent, child TO bifrost_app;` (any one column is enough).
  MySQL: `GRANT SELECT, UPDATE (id) ON shop.child TO 'bifrost_app'@'%';` (`DELETE` in place of `UPDATE` also does). Where
  only the children keep values, the login also needs `SELECT`, `INSERT` and `DELETE` on the history table, or `SELECT` and
  `UPDATE` on `change_set_deltas`. Without the rights the row stays and the log has, with the database's error,
  `Retention Ttl purge could not delete a row of 'public.parent'; skipping it this pass.`; the next pass tries again. A
  purge that follows no cascade needs nothing new.
- **Breaking: pgwire: `PgWireOptions.ScramIterations` and `ScramSaltLength` declare the SCRAM settings of the credential store.**
  The defaults, 4096 iterations and a 16-byte salt, are those of `PgScramVerifier.Derive`. A login whose verifier has
  other settings is refused with `invalid_password`, and the log names it. If your store derives with its own values, set
  the two options to them before you update.
- **LDAP: the bind limits count failed binds.** A successful bind no longer counts. `MaxBindAttemptsPerAccount` (10) now
  counts per address and bind DN. The new `MaxBindAttemptsPerAccountAcrossSources` (100) counts per bind DN over all
  addresses; an address that signed in to that DN in the last 24 hours is not refused by it. `MaxBindAttemptsPerSource`
  (100) still counts per address over all accounts.
- **Breaking: the table `AddBifrostLocalAuth` signs users in from is served only when a rule names it.** No endpoint
  and no profile serves a table named as `LocalAuthOptions.UserTable` until the endpoint's base metadata names it without
  a wildcard and sets it visible: `dbo.app_users { visibility: visible; policy-actions: read }`, with the actions your
  app needs. Opened, its `PasswordHashColumn` is never served, and its `RolesColumn` is written only by callers a
  `write-requires` rule on that column names and by the `policy-admin-role`. A computed column over the hash, `search`
  on it, or `deferrable` on the table is a load error. Set the rule where an app, an adapter or the API tokens' people
  lookup (`ApiTokens:People:Table`, or `person_id`'s foreign key) reads the table through BifrostQL. The host logs a warning at start with the rule to set;
  `visibility: hidden` on the table ends it. Signing in and changing a password are unaffected.
- **gRPC server reflection and the data calls share one contract.** Reflection describes the methods and fields the
  caller's own calls serve, from the same model, with the field numbers the server decodes, in write requests too.
  Each reflection request is answered from the schema as loaded at that moment. A caller who may not see a table's
  whole key is shown `List`, `Stream` and `Insert` for it, not the methods that address a row by key. Export the
  descriptor set again for clients generated from one.
- **gRPC writes follow the caller's profile.** `Insert`, `Update` and `Delete` of a table need `grpc-write: enabled` in
  both the endpoint's metadata and the caller's profile, in reflection too. A profile can set `grpc-write: disabled`
  without `allowWidening`; its callers get `UNIMPLEMENTED`. A profile cannot open writes the endpoint's metadata
  does not.
- **Behavior change: a webhook without a `webhook-secret` is refused when the model loads.** With `outbox-table` and
  `Cdc:WebhookUrl` set and no secret, the host ran, but no event was ever delivered, because a delivery is never
  sent unsigned. Such a host now answers every GraphQL request with "The server's BifrostQL configuration is
  invalid", and its log names the key. Set `:root { webhook-secret: ... }`, or remove `Cdc:WebhookUrl`.
- **`GrpcSchemaGenerator.Generate` numbers fields over the whole model, as the server does.** With the manifest the
  server uses, a restricted caller's export has the server's field numbers. The `Manifest` it returns names only what
  that caller may see and reserves the other numbers. Export again for clients generated from a restricted caller's
  artifacts.
- **`ISqlDialect.TextCast` gives the whole value on SQL Server and a statement MySQL accepts.** Their dialects cast to
  `nvarchar(max)` and `CHAR`; the default `varchar` keeps 30 characters on SQL Server and is a syntax error on MySQL.
- **RESP, gRPC and the MCP write tools find the table of a write by one rule.** The name stands for a table the caller
  may read or, when there is none, one its policy lets it write with that operation. With neither, the answer is the
  one for an unknown table, whatever else the request holds. `policy-actions: update` without `read` is enough to
  update. A front door of your own can use `SchemaReadVisibility.AddressableTables`.
- **A read-only caller's write is refused as a permission error on RESP, gRPC and MCP**: `-NOPERM`,
  `PERMISSION_DENIED` and `access_denied`.
- **A trail entry shows each recorded column as the row itself does.** Blind-index and `visibility: hidden` columns
  are in neither image nor in `changed_columns`, for older entries too; blind-index columns are no longer recorded.
  `changed_columns` leaves out a column the caller may not read, and the same holds for the key in `entity_id` and
  for the scope columns, whose fields are nullable when the policy keeps them from some caller. An `IColumnReadGuard`
  the host registers is asked too: what it refuses is left out and what it masks is null. An update whose changed
  columns are all withheld from the caller is no entry for them, in `data` or `total`; the `auto-filter-bypass-role`
  still reads it. `before`, `after` and
  `changed_columns` cannot be used in `filter` or `sort` when the table has a column that is encrypted, hidden or
  withheld from the caller: that answers `ACCESS_DENIED`.

- **A retention purge of a `deferrable` table erases the row from the undo store too.** `retain`, and `ttl` on a table
  without `soft-delete`, record no change set for the purge, and clear the values in the row's older deltas in the same
  transaction. `undo` and `rejectDeferredChangeSet` pass such a row over, report it in `conflicts` with the new reason
  `ERASED`, and reverse the rest of the set. The purge's `delete` event is not held by `hold-events`. A purge reads the
  keys of the table's deltas, so add the index on `change_set_deltas."table"` shown in the deferred effects guide.
  A delta now names its row by the key as stored, also where the caller spelled it in another letter case. A dialect of
  your own can override the new `ISqlDialect.CommittedRowsTableHint`.
- **Breaking: a profile overlay may set only the keys BifrostQL names; any other key keeps its base value.** An
  overlay may set labels, descriptions, display formats and refusal wording, declare chat tables and connectors
  the base does not, add `polymorphic-*` links to a table without a policy, add a `concurrency-token`, and
  tighten the tenant, soft-delete, visibility and policy rules. `soft-delete` cannot be added to a table with
  `history` or `emit-events`. A change to any other key (among them audit, history, approval,
  encryption, raw SQL, row ceilings, mutation forms, storage and `x-*` keys), a stricter value included, stops
  the endpoint's load. The message names the profile and the key. Remove the change, or set
  `allowWidening: true` on a profile callers cannot pick for themselves.

- **A declarative MCP tool document that cannot work now stops the host at startup.** A document that loaded before
  may stop it. The message names the tool and the mistake. Refused: an include `detailGate` other than `"full"`
  (`"Full"` was ignored, so the gated rows were returned by default); a `root.byId` parameter whose type is not `id`;
  an include `sort` or `filter` that does not compile (unknown column or operator, `_between` without two bounds); an
  include with neither `fields` nor an `aggregate` measure, or with an empty `fields`; two results under one name (two
  includes with the same `as`, or an `as` that is a root field's name); a `detail` parameter defaulting to anything
  but `summary` or `full`; a parameter that is declared and never used; a `default` that is not of the parameter's
  type, or one on the `byId` parameter (it was advertised and ignored); an `aggregate` `sum` or `avg` of a column that
  is not numeric; an include `limit` below 1 (it meant the 200-row cap); `$name` of a declared parameter inside an
  include `filter` (it was matched as written); an include through a many-to-many link over a composite key. Over MCP
  on HTTP, a duplicate tool name, a built-in tool's name or more tools than the hard
  cap stop the host too; before, every `initialize` answered HTTP 500.

- **Every MCP tool refuses an argument it does not declare**, built-in and declarative, instead of ignoring it:
  `Tool 'create_order' does not take the argument 'region'. It takes: customerId. Nothing was run.` Unknown properties
  inside `page`, `groupByGrain`, `measures` and `orderBy` are refused the same way. So are a `page` that is not an
  object and a declarative tool's `detail` that is not a string.

- **An identity with more than one tenant value is refused.** The same value twice is still one value.

- **`_hardDelete` on a table with `approval: enabled` is refused.** The change was queued as a plain delete, so an
  approved one only marked the row deleted. The request now answers `ACCESS_DENIED`, "Hard delete on 'dbo.orders' is not
  available: deletes of this table wait for approval, and an approved delete is a soft delete. Send the delete without
  '_hardDelete'.", and nothing is queued. This holds for `_batch`, `delta` and mutation intents too. A change that is
  already queued is still approved as a soft delete.

- **`retain` on a table with `approval: enabled` is refused at startup.** Each purge pass queued the expired rows for
  approval once more, and approving one answered `CONFLICT`, so no row was ever purged. Remove `approval` or `retain`.
  Reject the changes that the purge already queued.

### Fixed

- **A purge matches the history entries of a purged row by its exact key.** Among the change-history entries the history
  table finds under the key of a row that a `retain` or `ttl` purge removed, or that a cascade removed with it, the
  purge deletes those whose `entity_id` is the same key to the tracked table too. On a tenant-filtered table an entry
  must also hold the row's tenant. An entry of the same key with `NULL` or another tenant stays, and the server logs a
  warning with the counts and the first entry ids: fill in the tenant of older entries before you purge, and delete the
  entries the log names if they belong to an erased row.
- **Clearing the undo records of a purged row compares the tenant too.** On a tenant-filtered table a purge, and
  `bifrost undo-scrub`, now clear a record when its key and the tenant in its stored row are the purged row's. A record
  of the same key that holds another tenant, or none, stays, and the server logs a warning with the counts and the first
  record ids: delete the records it names if they belong to a purged row. Tables without `tenant-filter` see no change.
- **A purge finds the history entries in a MySQL history table whose `entity_id` is a `JSON` column.** It compared the
  key as text, which MySQL never takes for a JSON object, so the entries of a purged row stayed beside its erase marker.
- **A purge finds the history entries of a fixed-length key.** With a primary key of type `CHAR(10)`, SQL Server and
  PostgreSQL give a shorter key back padded with spaces, while an insert or update records it as the caller wrote it.
  The purge deletes the entries under the padded and the unpadded key, also where such a column is one part of a
  composite key.
- **WordPress and Drupal tables have their names.** Detection gives `wp_posts` the title "Posts"; it set the name
  under `label`, which names a column on a table, so in versions up to NuGet `0.4.1326` it had no effect. The address
  of an uploaded WordPress picture opens the picture. A client that read the table's `label` pair from `_dbSchema`
  reads `title`.
- **The HostedSpa sample's screens read and write the sample's own data.** They asked for an `id` column no table
  has, sent numbers as text, left `tenant_id` out of inserts and offered writes only to permission names no login
  holds, so the dashboard cards failed and members, plans, events and payments could not be opened or saved. Each
  screen now takes table keys, column types and permitted writes from `_dbSchema` and `_grants`, Email Segments lists
  the segments of the overlay file, and a sign-in returns to the page first asked for. The household and RSVP
  screens, for tables the sample does not create, are removed.
- **`AppNav` from `@bifrostql/app-shell` lists entities for a cookie (local-auth) session.** It filtered on the
  session's `permissions`, which such a session does not carry, so the menu was empty. It now lists every entity
  `/_app-metadata` serves the caller; with `permissionFor`, the entries whose permission `_grants` reports.
  `NavItem.permission` is now optional.
- **The checkbox control of `@bifrostql/app-shell` shows a stored `1` as checked.** SQLite keeps a boolean in an
  `INTEGER` column, so an active row read as unchecked.
- **`FieldControl` shows the value of a `select` or `fk-lookup` field it has no options for.** It drew a select with
  nothing to choose, which read as empty. Without `enumOptions` or `fkOptions` the field is now a text input.
- **Several reasons for one refusal read as sentences.** A write refused for more than one reason answered `name must be at
  least 2 characters.; email must be a valid email address.` The reasons are now separated by a space after a full stop
  and by `; ` otherwise, in the server's message and in the ones the React, editor and binary clients put together. A
  client that splits the message on `; ` has to read `extensions` or the separate errors instead.
- **A metadata reference finds a table whose own name has a dot.** `dbo.Order.Details` was read as the table `Details` in
  the schema `dbo.Order`. It now means `[dbo].[Order.Details]`, for example in `outbox-table` and `history-table`. On a
  `deferrable` table with such a name and `hold-events: until-approved`, a reviewer now finds the change, and it stays
  held until it is reviewed, also after its undo window ends.
- **A change to a hidden table that requires approval can be found and decided.** A `ttl` purge of a table with
  `visibility: hidden` and `approval: enabled` queues its deletes, and `approve` and `reject` answered that the table is
  unavailable. They now work for a caller with the table's `approver-role`, and `pending_changes` lists the table's
  changes for that caller, with their values, as it does for a published table. Any other caller still gets that answer
  and sees no more changes than before. The table itself stays out of the schema. Both fields are in the schema also
  when the only table with `approval` is hidden.
- **The HostedSpa sample's login page signs you in.** The page posted `username` where `/auth/login` reads `login`,
  so every attempt was refused; after a sign-in it would have stayed on the login screen; and every screen asked
  for a permission, `main.members.read`, that no login holds. The field is now labelled Email, a sign-in opens the
  dashboard, and the screens ask for a signed-in session only. The member list is also reachable and shows its
  rows: the navigation links and the address now move the app, and the screens query `members`, as the server
  names it, not `main_members`.

- **A `;` inside a text literal of a computed column is part of the text.** `computed-expr` and `computed-sql`
  split entries at every `;`, so `c:String:name || '; ' || email` loaded without complaint and `c` returned the
  name alone. A literal that never closes is now refused.

- **A computed column entry that cannot work now stops the load, where it was skipped or failed later.** This covers
  `computed-expr`, `computed-sql`, `computed-plugin` and `file-folder`, so a host that started before may not now.
  The message names the table, the key and the entry. Refused: too few parts, a name that is not a GraphQL name, an
  empty type or expression, and a `computed-plugin` fourth part other than `depends=`. A `computed-expr` function
  called with the wrong number of arguments is refused too.

- **`ROUND(price)` works on SQL Server.** `ROUND` takes one or two arguments, in `computed-expr` and in
  `SqlExprBuilder`; SQL Server, which has no one-argument form, gets `ROUND(price, 0)`.

- **`ROUND(x, 2)` works on PostgreSQL,** over `numeric` and float columns. The digit count was bound as a type
  `round` does not take, and `round` takes no float with a count, so selecting the column failed with a database error. A whole number written in a `computed-expr` is also
  bound as an integer on every database, where it was a decimal, which the SQLite driver binds as text.
- **Rows a retention purge can't delete no longer block the rows behind them.** Each pass started at the lowest key, so a
  table with as many refused rows as a pass may visit (`maxRowsPerPass`, 10,000) never purged the rest. A pass that
  stops at that limit now continues behind its last row next time, and starts at the lowest key again once it has
  reached the end. A restarted host starts at the lowest key.
- **`_dbSchema` no longer calls a column writable that only the server fills.** `writable` is now `false` on identity,
  computed and `populate` columns, where `isReadOnly` is `true`, for every caller. `BifrostTable`, `useBifrostTable`,
  `FieldControl` and `usePolicy().writable()` follow it, so they no longer offer an editor whose value is not kept.
- **The HostedSpa sample asks for a sign-in for everything but its widgets.** Its rules name a grant on every other
  action, `policy-actions: read[signed-in],create[signed-in]`, and `Program.cs` gives `signed-in` to every login, whatever
  its role. An action with no bracket admits every caller, also one who has not signed in. `_grants` lists the new name.
- **The HostedSpa sample keeps each login to its own club.** In versions after NuGet `0.4.1326`, its tables declare
  `tenant-filter: tenant_id`, deleting an invoice or a payment asks for `dues.manage`, and a member added without a
  status starts as `pending`, the state machine's first state. A database file made by an earlier version of the sample
  keeps its old default; delete it and the sample makes a new one. The table `tenants` is hidden from the API.
- **The app-metadata overlay follows the caller's read rules in all its parts.** In versions after NuGet `0.4.1326`,
  `GET /_app-metadata` keeps saved views, the columns a relationship shows, and sorts and filters that follow a path
  (`teams.name`) to the tables and columns the caller may read, as it does the grid's default columns. `workflows` is
  `[]` on a host that serves a GraphQL endpoint, whether or not the overlay has entities. The `foreignKeyField` of a
  child collection is looked up on the target table, so it is now served.
- **One bad entry no longer stops the whole app-metadata overlay.** A row of `_bifrost_app_metadata` whose JSON cannot
  be read is skipped with a warning in the log, and the other entries are served. An overlay file's entry for the same
  table applies instead, if there is one. A `null` where the format expects a list or an object counts as absent.
- **`@bifrostql/react`: an expired session is one event.** A read refused with an expired session was sent four times, and `onSessionExpired` ran each time; reads that failed together each called `refreshToken`. The refused read is now sent once (after its one refresh), and the requests of one `BifrostProvider` that fail together share one `refreshToken` call and one `onSessionExpired`. Other failures are retried as before.
- **`@bifrostql/react`: `useBifrostTable` runs under React Native with its defaults.** It crashed on the missing `window.location`; URL sync is now off where there is no page address. `exportCsv`, `exportExcel`, `exportJson`, `triggerDownload` and `copyToClipboard` reported success where there is no document or clipboard, and now reject (`triggerDownload` throws). `fetchAll` gives the rows there.
- **`@bifrostql/react`: `BifrostTable` shows a refused save at the cell.** The server's sentence stands under the cell, closed and reopened, until the cell is saved, sent again or discarded. Without `onSaveError` the edit used to vanish with no word. `editing.dirtyRows` carries it as `refusedCells`.
- **`@bifrostql/react`: a row action with `permission: 'update'` shows whenever the caller may update.** It was hidden on a table without `onRowUpdate`, although the action runs the page's own code.
- **`@bifrostql/react`: no editor on a column that no write can change.** A primary-key column, and a column the database or the server fills (identity, computed, stamped), opened an editor in an editable table. `usePolicy(table).writable` answers `false` for a column that is filled for you.
- **`@bifrostql/react`: `BifrostTable`'s Next button ends on a last page that is full.** It led to an empty page. `Pagination` takes the row count as `total`.
- **`@bifrostql/react`: `FilterBuilder` follows a column's `filterType`.** Every column was filtered with `_contains`, which the server refuses on a number or a date. `number` and `select` send `_eq`, `date` the whole day, and the value control matches. Set `filterType` on every filterable column that is not text.
- **`@bifrostql/react`: three smaller corrections.** `groupBy` through a to-many relation throws as documented instead of drawing one empty group; `useBifrostDiff` refetches nothing after a diff with no changes; `usePolicy` outside a provider names itself in the error.
- **In a WordPress network, a second site's rows link to that site.** `wp_2_postmeta.post_id` led to `wp_posts`, the
  main site's posts, so a query showed another site's post and gave no error. It now leads to `wp_2_posts`, and the
  further sites get the links, labels and `_meta` the main site has, with authors from the shared `wp_users`. The
  same holds for any table prefix inside another: a name is looked up under the longest prefix first, then under the
  shorter one. Such a schema can gain or lose link fields. A table's own key, such as `wp_terms.term_id`, no longer
  makes a link from the table to itself.

- **Hiding a WordPress table no longer stops the endpoint.** With `visibility: hidden` on `wp_users` or `wp_posts`,
  every request was answered "The server's BifrostQL configuration is invalid". The detector now leaves out the
  `_meta` setup of a table that is hidden. A profile may hide such a table too.

- **EAV `_meta` no longer counts rows that have no key.** Rows with a NULL or empty key were never shown but used up places under the row limit and could set `_metaTruncated`. The query now leaves them out.
- **`_search` without a full-text index says so.** On SQL Server and MySQL it answered only `A database error occurred while processing the request.` The message now says the database has no full-text index on the searched columns; the code stays `DATABASE_ERROR`.
- **The `<table>Pivot` label clash explains both causes.** It spoke only of NULL when two values differed only in case. It now says that labels are compared ignoring case and that NULL takes the label `_null_`.
- **A refused `<table>Pivot` no longer ends its message with a server parameter name.** Naming the pivot column in `rowKeys` ended in `(Parameter 'groupByColumns')`. The message now stops at the sentence and names the column as the schema does.
- **`<table>Aggregate` says why it refuses a column that is not in `groupBy`.** Selecting one answered `Error trying to resolve field 'status'.` once for every group. The request is now refused once, before any SQL runs, with the message that names the column and what a group row can hold.
- **PostgreSQL: a `char(n)` value read from a row finds that row again.** A key or filter value on a `character` column is
  compared in the column's type, so the padding PostgreSQL adds to a shorter value no longer matters.

- **The Assistant keeps a question asked the moment the chat opens.** The pane could clear it and stay on the welcome
  screen.
- **One failing outbox event no longer holds up the others.** After a failed delivery the dispatcher slept that
  event's back-off, up to five minutes, and every event written meanwhile waited with it. Now only the failed event
  waits, and later events of the same row wait behind it. The rest go at the next 5-second poll.
- **`OutboxRequeue.RequeueAsync` sends the re-queued events at once.** Without a PostgreSQL wake channel, or while
  another event was backing off, they waited for the dispatcher's next pass.
- **A `ttl` purge queues a row for approval once.** On a table with `approval: enabled`, each pass queued every expired
  row again while the first delete was still pending. A pass now passes over a row whose purge is pending. Approving
  the change deletes the row. After a rejection, the next pass queues the row again. Purges queued before the upgrade
  are not recognised, so their rows are queued one more time.
- **An approved `ttl` purge erases like an unattended one.** It deleted the row but wrote its values to the history, and
  kept them in the undo store of a `deferrable` table. Both are now cleared, as for a purge without approval. The
  retention rule is checked again at the approval: when it no longer purges the row, the answer is `CONFLICT` and the
  change stays pending, so that it can be rejected. Reject purges that were queued before the upgrade; the next pass
  queues their rows again. A host that creates `ApprovalDecisionService` itself has to set its new `Reader` to approve
  purges. Without it, approving one is refused, the row and the pending change stay, and the log names the property.
- **What an approved change sets off follows the usual rules.** A workflow started by an approved change now runs its
  writes like any other write: `encrypt` columns are encrypted, their `blind-index` is filled in and their validation
  rules are checked. The `audit_log` row of a state transition is written the same way, and when `audit_log` itself
  needs approval, the row is queued; before, it was refused. A value that such a write stored in an `encrypt` column
  before this version is stored as it was sent: write it again to have it encrypted.

- **`POST /auth/api-tokens` answers when the token table is not set up.** A missing table, column or metadata rule ended
  in an unhandled error. The answer is now status 500 with "Not set up on this installation.", no token is stored, and
  the log names what is missing. An `ApiTokens:Endpoint` or `Connectors:Endpoint` that is not registered is the same
  kind of fault.
- **A host built with `AddBifrostEndpoints` warns about root sections it does not read.** `ApiTokens`, `OData` (when
  enabled) and `Encryption` had no effect there, without a word. One warning at startup now names them. The host starts
  as before.
- **`bifrostql_engine_active_connections` moves.** Nothing updated it. It now counts the admitted connections of
  pgwire, RESP, LDAP (with LDAPS), gRPC and the binary WebSocket, by `adapter` label; `ldap` and `binary` are new
  values. A door with nobody connected reads 0. Plain HTTP requests are not counted.
- **A redirect from a webhook receiver is a failed delivery.** A redirect was counted as delivered and the event was
  lost. The event now stays in the outbox and is retried.
- **The webhook honours `Retry-After`.** When the receiver answers 429 or 503 with the header, no event is sent to it
  until that time has passed, up to the back-off ceiling. The header was not read.
- **`AddBifrostCdcSinks()` reports the webhook and NATS sinks too.** The health check said Healthy while neither
  delivered anything. It is Degraded from a failed delivery until the next one succeeds, and its data names the sink.
- **`_table` reads tables on PostgreSQL and MySQL.** The table name was quoted for SQL Server on every database, so each
  call failed there.
- **A workflow's `query` step reads a table that has a hidden column.** The step returns the columns the endpoint
  serves; before, any `visibility: hidden` column made it fail.
- **`bifrostql_prometheus_last_success_timestamp_seconds` is the time the served series was collected.** It was the
  time of the scrape, so a cached series looked newer than its data. A stale series now reports it too.
- **A link request over the rate limit is answered with the headers of every other link answer.** The 429 now carries
  `Cache-Control: no-store` and `Referrer-Policy: no-referrer`.
- **`link-paths` refuses the GraphQL endpoint's own path.** A prefix such as `/graphql/`, or one under it, loaded without
  a word and never opened a page. It now keeps the endpoint from loading, and the log names the prefix.
- **OData `$metadata` declares `Precision` and `Scale` on decimal properties.** With no `Scale`, CSDL reads
  `Edm.Decimal` as scale 0 although values carry decimals. The column's declared values are written, and
  `Scale="variable"` where the column declares none and on SQLite, which does not keep to a declared scale.
- **OData `$metadata` declares `Precision="7"` on date-time properties.** CSDL reads a missing one as whole seconds.
- **OData responses carry `OData-Version: 4.0`,** on every response, errors included, as OData 4.0 requires.
- **Each table's feed has its own Atom `<id>` and `rel="self"`.** Every feed used the configured `Link` for both.
  `rel="self"` is now the feed's URL, built from `Link`'s scheme and host (never the request's `Host`), the
  mounted path, the table and any `since`/`limit`; a `?token=` value is never included. `Link` is kept as
  `rel="alternate"`. The feed `<id>` changes once; entry ids do not, so readers do not see old entries again.
- **A syndication feed's `ETag` changes when the served feed changes.** An edited title, body or link used to keep
  the old `ETag`, so a reader that revalidated got `304` and never saw the edit. The `ETag` is now computed from the
  feed document itself. Only `If-None-Match` answers `304`: `If-Modified-Since` alone gets the whole feed, because
  `Last-Modified` is the newest item timestamp, which an edit need not move. Readers refetch once after the upgrade.
  Responses to a bearer token say `Cache-Control: private, no-cache`, so a cache asks again before it reuses one.
- **gRPC write requests keep their field numbers when a column is added or dropped.** With a checked-in manifest, the
  fields of `Insert<Table>Request` and `Update<Table>Request` follow the numbers of `<Table>Row`, and a dropped column's
  number stays unused. A table that never lost a column keeps the numbers it had. A table whose manifest already
  lists reserved numbers gets new ones once: generate the clients that write to it again. Changing a primary key
  still renumbers the key fields.
- **A gRPC write its caller caused to be refused no longer answers `INTERNAL`.** A foreign key, a check or exclusion
  constraint, a refused state transition and a refusal the model declares (`policy-write-when-code`, for example) answer `FAILED_PRECONDITION`,
  `The write breaks a rule the stored data must meet.` A column that is read-only (an identity column) answers
  `INVALID_ARGUMENT`, `The request sets a column that is read-only.`, and an incomplete primary key
  `INVALID_ARGUMENT`, `The request does not carry the whole primary key.` A value a model rule refuses, a required
  column without one and text too long for its column answer `INVALID_ARGUMENT`, `A value in the request is not valid.`
  The texts name no table, column, constraint or
  value. These refusals are logged at Debug, not as unhandled errors.

- **A refused state transition carries a code.** `State transition is not permitted.` had no `extensions.code` of its own
  (`BIFROST_EXECUTION_ERROR`), and the gRPC, RESP and MCP front doors took it for a server fault. It is now
  `VALIDATION_FAILED`; the message is the same. An update that writes only a `transition-actors` column is
  `COLUMN_READ_ONLY`, and a transition reason that is missing or too long is `INVALID_VALUE`. So is a concurrency token that
  is missing, unreadable or too large to advance, and a name outside an `enum:` table's names. A deferred undo that meets
  such a refusal records that row as a conflict and goes on. A concurrency token that is not a number is now refused with
  a sentence; it ended in an unhandled error on the front doors that carry it as text.
- **A host that calls `UseBifrostQL()` answers a refused gRPC call in gRPC.** A call with no credential, or with one the host
  does not accept, got an HTTP 401, a 403, or a redirect to the browser login from `UseBifrostQL()`'s login gate. It now
  gets the gRPC status `UNAUTHENTICATED` with `The request could not be authenticated.`, as on a host without
  `UseBifrostQL()`. The gate still refuses the same calls, and every other route keeps its answer.

- **The gRPC front door no longer logs at startup that authentication and writes are unavailable.** Both work. The two
  `ldap-member` errors for a composite-key relationship no longer say "in this slice".

- **The gRPC front door's descriptors carry proto3 JSON names.** A client that works from reflection or from the exported
  descriptor set, `grpcurl` for example, now prints and accepts `nextPageToken`, `affectedRows` and `customerId`; it
  printed `next_page_token`, `affected_rows` and `customer_id`. The original field names are still accepted in requests.
  Two columns whose JSON names would be the same (`customer_id` and `customerId`) keep their own names. Field numbers,
  the field-number manifest and the binary messages do not change. A client generated from the exported descriptor set
  keeps its classes and members; only the descriptor embedded in it (and Java's doc comments) carries the JSON names. A
  script that reads `grpcurl`'s output by the old names needs the new ones.

- **A SQLite table whose column names differ only in characters GraphQL does not allow loads.** `first-name` and
  `first_name` become `first_name` and `first_name_1`, as on the other engines.
- **Workflows reach tables by schema and run from your own routes on a host with several endpoints.** A step's
  `table`, and every `IBifrostWorkflowExecutor` call, now takes `schema.name` as well as a bare name that only one
  schema defines. A route of your own such as `/orders/{id}/pay`, whose path names no GraphQL endpoint, now uses
  `Workflows:Endpoint` and runs as that request's caller; without the setting it is refused as before. A GraphQL
  request on an unknown path is still refused. If the setting names an endpoint that is not registered, such a route
  is now refused even on a host with one endpoint, as scheduled runs already are. `IPolicyGateAccessor` on such a
  route judges the same database.
- **A write's workflows and audit row stay in the database of the write.** An `on-mutation` or `on-state-transition`
  run, and the audit row of a state transition, now use the endpoint the write happened on, through HTTP, gRPC,
  pgwire or RESP. Before, a host with several endpoints either ran them in the `Workflows:Endpoint` database when no
  request named an endpoint, which could be the wrong one, or refused them. `Workflows:Endpoint` now applies only to
  runs that no write started, such as your own routes and scheduled runs. A write on a model that no endpoint built
  is refused its run and audit row on a host with several endpoints, and the log says why.
- **The engine metrics count every write.** Only a write that changed a row was counted, always as a success, so a
  failing or refused write did not show, and writes had no durations. Each mutation field and each adapter write is
  now one `write` request with an outcome of `success`, `error` or `denied`, and records its transformer and SQL
  durations. A batch or a nested save is one request, not one per row. A write that matched no row, or was queued for
  approval, is a success. A replayed operation id is not counted. The public class `EngineMetricsMutationObserver`
  is removed; `AddBifrostPrometheus` is all a host needs.
- **An LDAP session over TLS ends cleanly.** When a client dropped a StartTLS connection, or the sign-in time ran out on
  one, the server logged an unhandled `TaskCanceledException`. An LDAPS client that stopped reading kept its connection
  slot after `WriteTimeout` had ended the session. LDAPS now also sends the TLS close message (close_notify).

- **A stored time without a zone is published as UTC, whatever zone the host runs in.** On a host outside UTC, LDAP
  published a `datetime2` of 09:00 in Chicago as `20260301150000Z`, though a filter on `20260301090000Z` found it. Four
  places read such a value as the host's local time and now read it as UTC, as every filter does:
  - LDAP attributes. A `datetimeoffset`, a `date` and a time the driver returns as text (PostgreSQL, SQLite) are now
    published as `yyyyMMddHHmmssZ` too, and a filter matches the time that was published.
  - A feed's title, link and body text, and the item id of a table whose primary key holds a time. On a host outside
    UTC those ids change once, so a reader shows the items of such a table again.
  - `LastModified` in S3 listings and copy results, and the S3 date conditions.
  - A PostgreSQL-wire `date` or `timestamp` parameter sent as text with a zone: the zone is ignored, as PostgreSQL does.

- **Aggregates over a composite foreign key count only the row's own relations.** A declarative MCP include's
  `aggregate` joined on the first key column alone, so it summed and counted other rows' records. GraphQL `_agg`,
  which refused a composite key, now answers, joining on every column, and both now answer on a table whose primary
  key is composite. `GqlAggregateColumn.ParentKeyColumnDbName` is
  now `ParentKeyColumnDbNames`.
- **A declarative include of a self-referencing to-one relation returns the referenced row.** It returned the rows
  that reference it.
- **A form no longer offers a list of values for one column of a composite foreign key.**

- **Grafana's "Save & test" works on a pgwire data source.** It sends a query that holds only a comment (`-- ping`),
  which was refused with `42601`. A query with no statement (nothing, `;` or `--` comments) now gets PostgreSQL's
  empty answer. A comment beside a statement is still refused.
- **A `DATE` column arrives over pgwire as a date.** On SQL Server and MySQL it carried a time part
  (`2026-12-01 00:00:00`), which Grafana's driver refused.
- **An `INNER JOIN` over pgwire drops the rows that have no match.** A row whose joined row is missing, or hidden from
  the caller by the joined table's row filter, came back with NULLs. It is now left out, and `LIMIT`, `OFFSET` and
  `max-query-rows` count the joined rows.
- **`current_schema()` over pgwire names a schema that is there.** It answered `public` whatever the database. It now
  names the schema the caller's tables are in (`dbo` on SQL Server), the same one `information_schema` and `\dt` list.
  With tables in several schemas it is `public`, else `dbo`, else the first by name; with no visible table it is NULL.
- **A value its column cannot hold is the caller's mistake on SQL Server and MySQL too.** Text where a number, date or
  uniqueidentifier belongs, or a number out of range, answered `DATABASE_ERROR` on SQL Server, and some bad dates did on
  MySQL. Both now answer `INVALID_VALUE`, as PostgreSQL did: SQLSTATE `22000` over pgwire, where it was `HV000`. The
  database's own text stays in the server log.
- **The Redis port serves `HMGET` and `HMSET`.** StackExchange.Redis sends them for `HashGet` and `HashSet` with several
  fields, and got `ERR unknown command`. `HMGET` answers each field as `HGET` does, in one read. `HMSET` writes as `HSET`
  does and answers `OK`, or nil when it reached no row, which that client throws on.
- **`MGET` and `EXISTS` on text, date and GUID keys read each table in one statement.** Every key not found cost a
  statement of its own, and a date key in `yyyy-MM-dd` form cost one even when found. A key is now read alone only when
  it could be another spelling of a row the batch returned, such as a different case under a case-insensitive collation.
- **A write the Redis port refuses says why instead of `ERR internal error`.** A value its column cannot hold, a null
  for a required column or a value a model rule refuses reads `ERR a value in the command is not valid for its column`.
  A duplicate key, a foreign-key or check failure or a trigger refusal reads `ERR the write conflicts with a constraint
  or with the stored data`, a deadlock `TRYAGAIN`, a statement timeout and a missing database privilege their own
  replies. No reply carries the database's message or a table, column or constraint name.
- **A cleartext Redis client over `MaxConnections` reads `ERR max number of clients reached`.** It got a connection
  reset, which destroyed the reply. The server now sends the reply, then waits up to 1 second for the client to close,
  for at most 16 refused clients at once; further ones are closed unanswered. A TLS client is still closed before the
  handshake and sees a failed handshake.
- **The Redis port reports version `2.8.0`, so StackExchange.Redis lists keys with `SCAN`.** At `1.0.0`,
  `IServer.Keys()` sent `KEYS`, which the port does not serve. The version stays below `4.0`, where that client would
  delete with `UNLINK`.
- **The Redis port's `SCAN` cursor is an unsigned integer, so `redis-cli --scan` and client libraries reach every
  key.** `redis-cli --scan` stopped after the first page and reported no error. The server now keeps each position and
  returns a number that names it. A cursor works only on the connection that was given it, for the same table, pattern
  and identity, until `ScanCursorTtl`; a connection holds 64 positions and drops the oldest. `ScanCursorSecret` is
  obsolete and ignored, so a cursor no longer works after a restart or on another instance.

- **A hook finds a table or function that is created after the host started.** A route whose inbox table, function or
  resume function was missing answered 503 until a restart. Now a later call checks the database again, at most once a
  second however many calls arrive, and the route answers 503 until the check passes.
- **A webhook keeps its delivery id when its JSON holds text PostgreSQL's `jsonb` cannot store.** Such a body (an escaped
  `\u0000`, or half of a surrogate pair) is stored as a JSON string, but it lost its delivery id, so every retry by the
  provider was stored as a new row. A member name with half of a surrogate pair failed each delivery with a 500; it is
  now stored like the others.

- **An S3 request for an object's sub-resource answers `501 NotImplemented`.** `?tagging`, `?acl`, `?retention`,
  `?legal-hold`, `?versionId`, the multipart parameters and any other query parameter that selects an operation the
  S3 endpoint does not have are refused for every method, and the object stays as it is. Reading `?partNumber=1` still
  returns the object, which has one part.
- **An S3 download tells a browser how to show it.** Every object carries `X-Content-Type-Options: nosniff` and a
  `Content-Disposition`: PNG, JPEG, GIF, WebP and PDF are `inline`, every other type is an `attachment`. A
  `response-content-disposition` in the request can name the file and ask for an `attachment`. The stored
  `Content-Type` is unchanged.
- **An S3 upload the column or its bucket refuses answers `400`,** which an SDK does not retry:
  `InvalidArgument` for a missing or unaccepted content type, `EntityTooLarge` for a file above the size limit, and
  `InvalidRequest` for a column that takes its files through upload addresses (`upload`).
- **A GraphQL request over the server's body limit answers `413`.** It answered `400` "could not be parsed", so an inline file upload that was too big looked malformed. The body now says the request body is too large.
- **An upload the store refuses says so.** `_fileUpload` answered a generic error when the bucket was missing or the store was down; it now answers `FILE_STORAGE_FAILED`, as `insertWithFiles` does, and writes nothing. `insertWithFiles` on a column with no bucket answers the same code.
- **Startup warns about file storage that cannot work.** A `file` column with no bucket, or one whose storage names a provider that is not registered, loaded in silence and failed on the first upload. Each is now a warning that names the column and the fix. The endpoint still starts, since the rest of it works.
- **A stdio MCP server ends when its client does.** When the client closed stdin, the process kept running. The host
  now stops, with exit code 0. If the session failed, the error is logged and the process ends with a non-zero exit
  code. A host that registers `BifrostMcpAdapter` and also serves HTTP stops too, so do not register it on a server
  that is started without a client on stdin.

- **MCP over HTTP is stateless on purpose, and says so.** The MCP SDK made that its default in 2.x, so the transport
  has had no session and sent no `Mcp-Session-Id` header since that update; the code still described one. Each request
  is served as the bearer token it carries: a second token from the same client acts as itself, a missing, expired or
  revoked one is refused. `AddBifrostMcpHttp` now sets the mode itself. A host that chooses sessions
  (`HttpServerTransportOptions`, after `AddBifrostMcpHttp`) gets the same identity rule; a session no longer refuses a
  second valid token. The refusal text is now `Authentication failed: this request did not present a valid identity.`

- **`SqlExprBuilder.DateDiff` works on two `date` operands on PostgreSQL.** `date - date` is an integer there, so the
  lowered SQL had no epoch to extract and failed. Dates with a time give
  the answer they gave before.

- **`SqlExprBuilder.DatePart(DateUnit.Second, …)` is a whole number on PostgreSQL**, as on the other engines. It kept
  the fraction (`30.750000`); it is now floored (`30`).

- **The document is checked against what the MCP front door serves.** Declarative tools now work on a host with
  several GraphQL endpoints (the host failed to start), the pinned `McpAuthOptions.Profile`'s model is checked too,
  and a schema reload of an endpoint the tools are not served from is not refused because of them.

- **Declarative tool warnings reach the application's log.** A parameter without a description is logged once through
  `ILogger`, and MCP on HTTP logs the tool-count warning once at host start rather than for every request.

- **A chat write proposal shows what will be written.** The confirmation card of a `chat-connector: plan` table could list
  a tenant or audit value the server then replaced, or a row the caller cannot see, and an approved change of such a row was
  recorded as plain `approved`. Columns the server sets are no longer offered to the model and are refused
  (`Column 'region' on 'tickets' is read-only. The server sets its value.`). An update or delete that names a row that does
  not exist or that the caller cannot see is refused before any card, with one text for both; so is a proposal that names a
  row twice. When an approved write affects fewer rows than the card listed, the tool result says so and the
  conversation's system row ends in `approved, 0 of 1 rows affected`. A write to a table with `approval: enabled` is
  reported as waiting for its second approval instead of as failed. `ChatToolConfirmationOutcome` and
  `ChatToolConfirmationDecisionActivity` carry the counts (`AffectedRows`, `ProposedRows`).
- **The chat's read tools never return binary columns.** `explore_<table>` sent a blob to the model as base64 when the model
  named it, a `chat-media-column` with vision off included. The explore, aggregate and view tools no longer offer
  binary columns, and naming one is refused: `Column 'receipt' cannot be used in 'columns'; it holds binary data.` They
  no longer list `blind-index` columns either, which no read could return.
- **`pin_to_dashboard` pins only a view of the same conversation.** It accepted any well-formed `viewId` and sent a
  `pin-proposal` event for a view nobody had been shown. The server remembers the views it showed in memory: after a restart,
  or on another node, the model has to show the view again.
- **A blank model answer no longer ends a chat conversation.** It was stored as an empty message, and every later turn ended in
  `internal-error`. The turn now ends in `provider-error` with `The model returned an empty answer.` and stores no
  assistant message; it is `retryable` unless a write was approved during that turn. Blank messages already stored are left out of what
  the model reads, so affected conversations work again.

- **MCP's `bifrost_search` finds rows in a table that has a hidden, masked or encrypted text column.** It used to
  compare every text column, the server refused that read, and the whole table dropped out of the results without a
  word. It now searches the columns the caller may filter by. When two schemas have a table of the same name, each hit
  names its table as `schema.name`, so the name works in the next call.

- **A form field set to Dropdown on a column with no choices shows its value.** On a column that is neither a foreign
  key nor an enum, it is now the plain input the column takes.
- **Long plain text opens in the content panel.** A `nvarchar(max)` value the column cut off had no expand button.
- **The record form shows a binary value's real size.** It could count one or two bytes too many.
- **The content panel shows that it is loading** while a large value is fetched.
- **A refused saved object says what is wrong in plain words.** A `PUT /_saved-objects` with a wrong type or a missing
  property answered 400 with the .NET serializer's message and type names. It now names the property and what it should
  be, for example `Saved object 'definition' is required.`; the serializer's message goes to the debug log. The desktop
  app's query builder and profile requests do the same, and a request that fails on JSON in the desktop window is now
  answered instead of dropped.
- **A dashboard tile no longer covers another.** Dragging or resizing a tile could put it on top of a neighbour, which
  hid it, and Save kept it that way. Tiles in the way now move down and the tiles below a gap move up; a new tile takes
  the first free place, and a saved dashboard with covered tiles opens with each in sight. A tile can also be made
  smaller, with the new ↖ button, down to a minimum for its kind.
- The embedded editor paints its own background and text colour from the theme tokens. `class="dark"` on a
  page with no colours of its own gave near-white text on white.
- The embedded editor calls `onLocate` for location changes only. A callback with a new identity, as one
  using react-router's `navigate` has, was called again and undid browser Back.
- The embedded editor's `tables` list also applies to related data: no child column, link or read for a
  table that is not listed. The delete confirmation still counts what the delete reaches.

- **`UseBifrostSpa` with no web root folder stops startup.** It started, and every page of the app answered 404.
  It now throws `InvalidOperationException` naming the folder.
- **`UseBifrostSpa` warns when the playground sits on `/`.** `/` serves GraphiQL instead of the app; the warning
  names the setting to change (`BifrostQL:Playground`, for example `/playground`).

- **Editing a report and saving it no longer drops parts of it.** The filter, sum totals, footer, page size, column
  labels and lower group levels stay. When a change of table or grouping takes one of them out, the editor says which
  before you save.
- **A report over a saved query now runs that query's filter.** It showed the whole table. A saved query that joins
  tables, reads another table or is gone gives a message and no rows.
- **Setting an encrypted column to null sets its `blind-index` column to null too.** This holds for inserts,
  updates, upserts, `sync`, `save`, `updateWhere`, batches and approved writes, and needs no encryption key.
- **A stored report that is not valid says what is wrong** when you click it, instead of showing nothing.
- **Opening and saving a chart or a form keeps fields the editor does not use.**

- Desktop UI: browser Back and Forward bring back the grid's table, sort, filters and grouping, and each change makes one history entry. Leaving a table or a record form that way asks first if it holds unsaved edits.
- Data editor: a grid that opened grouped (`?gb=...`) loads its rows when you choose **No grouping**.
- Data editor: every date and date-time column, on all four databases, filters with date operators and a date picker, and typed text such as `2026-12` no longer reads as a day in another month.

- **The desktop app's index advisor reads only your database's statements.** The server's statement statistics hold
  every database's queries, so a staging copy with the same table names could add indexes to the list. The advisor now
  skips those statements and says how many.

- **Index health's Maintenance column covers the text that scrolls under it.** On a row that wraps to two lines, bits
  of that text showed below its buttons.
- **The index advisor no longer suggests an index in the order a table is already kept in.** It counted a read ordered
  by the clustered key as a sort, and offered a copy of that key to avoid it.
- **`save` writes a nested row only under the parent it is nested in.** `orders(save: { id: 1, order_items: [{ id: 3,
  quantity: 42 }] })` changed line 3 although it belonged to order 2, and a line that does not exist was skipped while
  the save answered success. An update or a `_op: delete` of such a row, at any depth, now refuses the whole save with
  `NOT_FOUND`, and nothing is written. The answer is the same for a row of another parent, one that does not exist and
  one the caller may not reach (another tenant's, outside a row scope, soft-deleted), so it does not say which it was.
  A save whose own root is not found is refused too when it has rows under it. If you moved a row to another
  parent by nesting it there, update its foreign key instead.

- **`sync` answers a row id that is not under its root with the same `NOT_FOUND`.** It tried to insert the row and
  answered `DATABASE_ERROR`, or, on an engine that lets a client choose the id, added a row under that id. A key the
  database does not generate still inserts.

- **`sync` finds rows linked by another unique column than the parent's key.** It looked them up by the key, so it
  missed the parent's own rows, and could take another parent's for orphans and delete them.

- **An id the database gives out is refused with what to do.** An `upsert`, or a `save` or `sync` that inserts, with an
  id for a SQL Server `IDENTITY` or PostgreSQL `GENERATED ALWAYS` column answered `DATABASE_ERROR`. It now answers
  `COLUMN_READ_ONLY` and says to leave the id out.

- **An update or delete whose `_primaryKey` and key fields name different rows is refused** with `INVALID_VALUE`. A
  single-key update answered `INVALID_OPERATION`, and a delete or a composite-key update silently used `_primaryKey`.
  A single-key update that sends the same key in both now answers it; it was made, and then answered
  `INVALID_OPERATION`. `upsert` is unchanged: there `_primaryKey` wins.

- **`undo` and `rejectDeferredChangeSet` restore a row with columns the database fills itself.** Undoing a delete on
  a table keyed by a SQL Server `IDENTITY` or a PostgreSQL `GENERATED ALWAYS AS IDENTITY` column answered
  `DATABASE_ERROR`, and the change set stayed `undoing`, so every retry failed the same way. Computed columns, a SQL
  Server `rowversion` and the period columns of a system-versioned table had the same effect, on the undo of an update
  too. The row now comes back under its old number, and the database fills the rest. A change set left `undoing`
  finishes on the next `undo`. A client's own insert still cannot choose a number the database refuses. On SQL Server
  the restore uses `SET IDENTITY_INSERT`, for which the login needs `ALTER` on the table; without it the undo answers
  `PERMISSION_DENIED` and can be tried again once it is granted. A dialect of your own can override the new
  `ISqlDialect.IdentityInsert`.

- **The server sets the columns that say who deleted a row and when.** The columns `soft-delete` and `soft-delete-by`
  name, and those marked `populate: deleted-on` or `deleted-by`, are written by a delete or a restore only. An
  insert or update may still carry them, so a whole row can be sent back: the values are ignored, as for `created-by`.
  An update that carries nothing else answers `NO_UPDATE_COLUMNS`; an upsert of an existing row or a `save`/`sync`
  node like that writes nothing.

- **A delete that names a SQL Server `rowversion` works.** It failed with `DATABASE_ERROR`, and so did the undo of an
  insert into a table whose concurrency token is one.

- **A transaction in the desktop SQL editor is one transaction.** Each statement ran on a connection of its own, so
  `BEGIN; UPDATE …; ROLLBACK;` kept the update. One Run is now one database session: `ROLLBACK` undoes, `COMMIT` saves,
  and a transaction still open when the run ends or fails is rolled back, with a message that says so. Temp tables and
  `SET` options also last from one statement to the next, and end with the run. MySQL's `@variables` work too.

- **Explain (run) refuses a T-SQL batch with its own `COMMIT` or `ROLLBACK`.** SQL Server needs no `;` between
  statements, so `UPDATE … COMMIT` ran as one, and the update stayed though the dialog said it is rolled back.

- **A system-versioned SQL Server table takes inserts.** Its period columns were required in the insert input, though
  the database lets nobody write them. They are now read-only.

- **The quick search narrows a drill-down, link or by-key grid.** It changed the address and nothing else. It now
  filters the rows of that grid, never beyond the parent row or key it was opened for. Export and Visualize on such
  a grid keep the same rows; Visualize is no longer offered on a drill-down that a chart filter cannot express
  (a composite or polymorphic link).

- **The foreign-key column filter reaches every linked row.** It listed the first 100 with no search and no note.
  It now has the edit form's search box, and says when the list is cut. The edit form and form runner say so too.

- **Every CSV file from the desktop UI starts with a UTF-8 BOM,** so Excel reads non-ASCII names. Report, chart,
  pivot, space map and flow files did not; grid, sidebar and SQL result files already did.
- **A `policy-row-scope` with more than one term is refused when the model loads.** `a = {x} OR b = {y}` loaded and
  then refused every read of the table. The rule takes one term, `column = {context-key}`.
- **A caller without the context value a `policy-row-scope` needs gets `ACCESS_DENIED`**, as for a tenant filter or a
  write scope. The code was `BIFROST_EXECUTION_ERROR`; the message is the same.
- **A wrong `deny-mode` is reported under its own key.** The load refusal named `[policy-actions]`; it now reads
  `dbo.products [deny-mode]: 'hide' - Unknown deny-mode 'hide'. Valid modes: null, refuse.`
- **The PostgreSQL sample databases take new rows at once.** The seeds of the organization model and the membership
  manager inserted fixed ids without moving the id sequences past them, so the first inserts answered `CONFLICT`.
- **A module name in a profile's `modules` that no registered module has is named in a startup warning.** It was
  ignored without a word.
- **A missing encryption key version is refused instead of replaced.** With the first version's file gone, a new
  random key was made in its place, so blind-index lookups found nothing; with a middle one gone, new values were
  written under an old key. Both now answer "The server's encryption keys are unavailable; …" and the log names the
  key and the version. The first use of a new `key-ref` still makes its key. A key store of your own can implement the
  new `IDataEncryptionKeyStore.ListAsync`; without it, a gap of up to three versions is noticed.
- **A raw query's `timeout` stays within `raw-sql-timeout`.** A query may ask for less. A larger value, 0 or a negative
  one means the configured limit, which is 30 seconds when `raw-sql-timeout` is not set.
- **A wrong root key no longer stops every read.** Tables without encrypted columns are served. Reads and writes of
  the others answer "The server's encryption keys are unavailable; …", where they showed
  `AUTHENTICATION_TAG_MISMATCH` and `DATABASE_ERROR`, and the log names the key the root key does not open.

- **A provider connection that cannot be stored is refused before the person leaves for the provider.** A token column
  that is not both `encrypt` and `visibility: hidden`, a missing encryption key or a missing connections table was found
  only after the person had approved. Connecting now answers "Not set up on this installation." at the start, opens no
  row, and the log names the column or setting. Pasted keys and a disconnect answer the same sentence with status 500.
- **Tokens that could not be stored are revoked at the provider.** When the save fails after the approval, the new tokens
  are revoked (with a `RevokeUrl`), the connection's status becomes `error` instead of staying `connecting`, and the log
  line gives the reason, which was empty before.
- **A host built with `AddBifrostEndpoints` refuses `Connectors` settings it does not serve.** Such a host has no connect
  endpoints, so the settings did nothing and every address answered 404. The host now stops at startup and names the
  setting. Providers that only the HTTP connector sink reads are still accepted.
- **An encryption key that cannot be used is reported as the server's fault by every connect endpoint.** With another root
  key over the old data keys, a disconnect answered 404 "No such connection.", pasted keys and a minted API token answered
  400, and the way back from the provider failed without an answer. They now say what starting a connection says, "The
  server's encryption keys are unavailable; an operator must correct them. The server log names the key.", with status 500
  where the answer is JSON. A disconnect also stops with that answer when the key of the stored token is lost. Before, it
  cleared the token without revoking it at the provider. A connection you may not see is still 404, like one that
  does not exist.
- **A read-only person is told about their sign-in, not about a token.** The connect and API-token endpoints answer "Your
  sign-in can only read, so it cannot do this."; the code is still `TOKEN_READ_ONLY`.

- **A configuration fault no longer answers "Database connection failed."** A name in `operations` that nobody
  registered, two operations under one name, an operation named like a generated field, a provider with no registered
  factory or an unknown name, a metadata rule that does not parse and a profile that widens a base rule all sent the
  operator to a database that was fine. They answer "The server's BifrostQL configuration is invalid; an operator must
  correct it. The server log names the problem.", as a rule the validator refuses already did.

- **`extensions.codes` names no .NET exception type.** An operation that threw a `FormatException` answered
  `["OPERATION_FAILED","BIFROST_EXECUTION_ERROR","FORMAT"]`, and one that failed in a query answered `FORMAT` as its
  `code`. The list now holds the error's own code, and `BIFROST_EXECUTION_ERROR` when BifrostQL raised it. A failure
  with no code of its own has `BIFROST_EXECUTION_ERROR` as its `code`. The exception stays in the server log. A host's
  own `IErrorInfoProvider`, registered before `AddBifrostQL`, still decides.

- **With auth off, the log says why a request failed.** Every anonymous error was logged as "GraphQL Error on a link
  request (message withheld…)", because the message may quote a link value. A host where no object, on any endpoint or
  profile, is marked `link-read` has no such value, and now logs the message. A host that has one still withholds it.

- **A GraphQL filter on a SQL Server `rowversion` works.** The base64 text a client reads was compared as text, which
  SQL Server refuses ("Implicit conversion from data type nvarchar to timestamp is not allowed"). A dialect of your own
  can override the new `ISqlDialect.IsRowVersion`.

- **Approving a queued change that no longer changes a row is refused.** When the row was deleted after the request,
  or moved out of the requester's reach, `approve` answered `true` and `pending_changes` said `approved`, though
  nothing had been written. Now `approve` answers `CONFLICT`, nothing is recorded, and the change stays `pending`:
  reject it, or approve it again once the row can be written. An insert that a trigger drops on
  PostgreSQL or SQLite is refused the same way. An update that sets the values the row already holds is still
  approved. A client's own write that matches no row is the no-op it was.

- **Approving a queued update no longer overwrites somebody else's edit.** On a table with `approval` and
  `concurrency-token`, the queue kept the raised token, not the one the requester had read. So an update of a row
  nobody had touched answered `CONFLICT` and could never be approved, and an update of a row somebody had edited
  once since the request was written over that edit. A date-time token always answered `CONFLICT`, and a SQL Server
  `rowversion` was refused as missing. The queue now keeps the version the requester read: `approve` writes the row
  if it is still at that version and raises the token once, and otherwise answers `CONFLICT` and leaves the change
  `pending`.
  **Updates of such a table that were queued before this version can't be approved.** They don't say which version
  the requester read. `approve` answers `CONFLICT` for them: reject them and have them sent again.

- **Approving a queued delete asks its condition.** A delete that sent more than the key, such as
  `orders(delete: { id: 1, status: "draft" })`, was approved by key alone, so the row went even when its status had
  changed since the request. `approve` now applies the condition the requester sent. When it no longer holds, `approve`
  answers `CONFLICT`, the row stays, and the change stays `pending`. This includes deletes that are already queued.

- **More queued changes can be approved.** A change to an enum column was refused as not a valid value. A change
  to a table whose policy closes a column that BifrostQL fills itself, such as `policy-write-deny: updated_by`, was
  refused with `ACCESS_DENIED`. A change of either kind that is already queued must be rejected and sent again.
  A change that writes an infinity or a NaN to a floating-point column could not be queued at all.
  A time that server code or a typed protocol sends is now written as the same write without the gate writes it, in
  every date-time column and not only the concurrency token. MySQL refused such a UTC time with `INVALID_VALUE` at
  `approve`, and SQLite stored the time in another spelling.

- **A `pattern`, `minlength` or `maxlength` the server cannot use is refused at startup.** A pattern with a
  backreference or a lookaround loaded, and then every write with a value in that column answered `DATABASE_ERROR`; a
  length like `ten` failed every write of its table and every `_dbSchema` read. The configuration is now invalid, and the
  log names the table, column and key. A pattern on a table or column with `server-validation: off` still loads, because
  only clients read it.

- **A problem in a computed column is logged under its own metadata key.** A bad `computed-expr` was reported as
  `[computed-plugin]`, or as `[file-folder]` with an empty value, and a syntax error in one key hid the problems of the
  others.

- **`computed-sql` without the model's `raw-sql: enabled` is reported as the configuration fault it is.** Every request
  answered "Database connection failed." and the log named neither key nor table. The same goes for a `computed-sql`
  column with a comment in it, which loaded and failed the queries that selected it.

- **A `computed-expr` with an unknown function is refused at startup.** `REVERSE(name)` loaded, and each query that
  selected the field failed.

- **An explicit `null` for a `NOT NULL` column answers `<field> is required.`** Without a `required` rule it reached the
  database and answered `DATABASE_ERROR`. This holds for a column with a default too, because a default fills only a
  column left out. Keys, identity, computed and `rowversion` columns and `populate` columns are not checked. If a
  trigger of yours replaces such a `null`, set `server-validation: off` on the column.

- **A filter built on `ContextValueFilterTransformerBase` works with a raw claim.** A claim without a mapping arrives as
  an array, and every query failed with `DATABASE_ERROR`. An array of one is now its value, and text is converted to
  the column's type, as the tenant filter does. Several values, or a value the column cannot hold, answer
  `ACCESS_DENIED`, and so do a missing and a `null` value, which had no code.

- **`LEN` in a computed expression counts characters on MySQL.** It counted bytes, so `LEN` of `José` answered 5 where
  the other engines answer 4. `BYTE_LEN` still counts the bytes of a binary value.

- **Workflow definitions that cannot be loaded refuse every request before it writes.** With two workflows of one
  name the host answered reads, and every write answered `INVALID_OPERATION` although its row was stored. Reads and
  writes now answer `The server's BifrostQL configuration is invalid; an operator must correct it. The server log
  names the problem.`, and the log names the workflow. `IWorkflowRunner.RunAsync` returns a failed run with that
  message and the code `invalid_configuration`. An observer of a committed write that cannot be built is logged and no
  longer turns the write's answer into an error.

- **A state transition made by a triggered workflow starts no other workflow.** That was documented, and held for
  `on-mutation` triggers only, so two workflows could move a row back and forth without end. The transition is still
  audited. If you chained `on-state-transition` workflows, put the later steps in the first one. Transitions made by a
  client or by a manual workflow start workflows as before.

- **The trace of a workflow's `parallel` step lists its inner steps.** They were missing, so a failed run did not say
  which one failed. They come before the `parallel` entry, in the order you wrote them. A step that never ran because
  another one had failed says `Workflow step did not run, because another step failed.`

- **A workflow's insert step hands on the key of the row it wrote.** Its output held only the values sent, so
  `{{ steps.order.id }}` was null. It now has the key columns too, by GraphQL field name, for a number the database
  gave (0 included), also as part of a composite key. A key that a column default or a trigger fills is known only for
  a single-column key on PostgreSQL.

- **A broken state machine names the key that is wrong.** Model load logged a state-machine mistake as
  `[state-column]: 'status' - Invalid state-machine metadata.` The line now names the key, its value and the reason,
  such as `[transitions]: 'draft->sendt' - 'sendt' is not in 'states'`. Clients still get the generic
  configuration-invalid sentence.

- **A state-machine column stores the spelling `states` declares.** States are compared ignoring case, and a write
  stored the caller's spelling: an update to `"PAID"` on a `paid` row succeeded with no grant and left `PAID` in the
  column, and an insert of `"DRAFT"` stored `DRAFT`, so a case-sensitive filter, CHECK constraint or application code
  stopped matching the row. Every write that sends the state now stores the declared spelling, and transition events
  and `audit_log` rows name both states that way. Which writes are allowed, and to whom, is unchanged. A row already
  stored in another casing stays updatable, and takes the declared spelling the next time a write sends its state.
  A state column that is a lookup enum still stores the lookup row's value.

- **`_rawQuery(params:)` takes an object.** Every request that sent one failed with `INVALID_OPERATION`. Each member
  binds under its name as text, a number, a boolean or null; an object or array inside it binds as its JSON text. A
  value that is not an object is refused with a message that says so.

- **`_table` answers.** Every request failed: `filter` could not be read, and neither could the result's own fields. A
  filter whose operator is unknown, or is given the wrong kind of value, is refused with a message.

- **Local sign-in works on PostgreSQL when the user table's id is a number or a `uuid`.** MFA enrollment, the second
  factor, the session check, a password change and the member lookup compared the id as text, which PostgreSQL refuses,
  so they answered 500.

- **A misspelled `self-approve` is refused on a table with `hold-events: until-approved`.** Without
  `approval: enabled` on the same table, a value such as `flase` loaded and counted as `true`, so a requester could
  approve or reject their own held change. The model no longer loads, and the error names the table, the value and the
  accepted ones. `approver-role` and `self-approve` on a table that has neither `approval: enabled` nor an
  `until-approved` hold did nothing; they are now refused too, as `history-table` without `history` is. Remove them, or
  add the key they belong to.

- **A change over two tables can be reviewed when only one of them has `hold-events: until-approved`.** The timed
  release left such a change set to a reviewer, but `deferredReviewQueue` did not show it and approve and reject
  refused it. Unless it was undone in its window, its events stayed parked for good. It is now in the queue. To decide
  it, a reviewer must be allowed to approve every `until-approved` table in it, and the requester only if each of
  those tables allows `self-approve`; the other tables ask for no approver. Seeing it still takes `read` on every
  table, and rejecting it the right to write every table it restores. Change sets that are stuck today appear in the
  queue after the update.

## 0.4.63 — 2026-12-31 (one SQL statement per table, edit-db on React 19)

Tag `v0.4.63` · NuGet `0.4.1326`.

### Changed

- **A GraphQL query counts a table's rows only when you ask for `total`.** Every query on a table used to send a
  `COUNT(*)` along with its rows. Now four connected tables are four SQL statements in one round trip, however many
  rows come back; selecting `total` adds the count. The answers are the same.

- **`@standardbeagle/edit-db` runs on React 19 as well as React 18.** Its peer range is now
  `^18.2.0 || ^19.0.0`. `@bifrostql/react` already allowed both and is now tested on both. Nothing changes for
  an app on React 18. The desktop UI runs on React 19.

### Fixed

- **`data { __typename }` with no column answers its rows.** It failed with `Error trying to resolve field 'data'`.

- **A custom mutation transformer that reads through the write's connection without declaring it sees the batch's
  earlier rows again.** Since 0.4.57 on a table with change history, and earlier on others, a rule that counted rows
  of the written table ("at most five open orders") and did not answer `true` from `RequiresWriteTransaction` was asked
  about every row of a shared statement before any was written, so all of them passed. BifrostQL now notices the first
  read of `MutationTransformContext.Connection` or `Transaction`, and judges and writes that row and the ones after it
  one by one. Declaring the read is still the cheaper
  way ([bulk batch performance](https://standardbeagle.github.io/BifrostQL/reference/bulk-batch-performance/)).

## 0.4.62 — 2026-12-29 (webhooks and logins after a database restart, workflows without a request, concurrency tokens)

Tag `v0.4.62` · NuGet `0.4.1293`.

### Changed

- **edit-db routes with `@standardbeagle/virtual-router` 1.5**, the package its router was extracted
  into in 2024, instead of its own copy (`examples/edit-db/src/hooks/usePath.tsx`, removed). The package is
  now a dependency of `@standardbeagle/edit-db`. An editor inside a host's virtual-router `PathProvider`
  joins the host's router: one history, and a host navigation away from staged grid edits asks first.

### Fixed

- **A date-time `concurrency-token` works on PostgreSQL and SQLite.** PostgreSQL refused every update of such a table. On
  SQLite a token stored with a space answered `CONFLICT` when it was sent back, and so did every token BifrostQL had
  written itself, unless the host ran in UTC. A new token is now stored without a zone in a column that keeps
  none, and rows that hold an older one still update. A file mutation's date-time `concurrencyToken` is no longer read in
  the host's time zone.
- **A workflow update that changes no row can fail its step.** An update step whose row was missing, or out of the
  caller's reach, reported success and the run committed its other steps. `"required": true` on the step now fails
  the run with `not_found`, as it does on a query step. Without it nothing changes.
  `IWorkflowDataExecutor.UpdateAsync` returns the number of rows changed (`Task<int>` instead of `Task`): code that calls it
  compiles as before, and a host's own implementation must return the count.
- **A workflow runs without an HTTP request.** Every step of a workflow that a hosted service or a timer started, the
  built-in scheduler's included, failed because the executor looked for its GraphQL endpoint in the current request. It now
  uses the only registered endpoint. A host with several names one in `Workflows:Endpoint`; without it such a run
  fails and writes nothing. A run within a request is unchanged.
- **A tree `sync` accepts the current concurrency token.** The sync dropped every unchanged column, the token too, and then
  refused the update for not carrying one. A current token is now applied, a stale one answers `CONFLICT`, a
  missing one is still refused, and an unchanged token alone writes nothing. A SQL Server `rowversion` token is now a
  field of the `sync` and `save` inputs; without it a table versioned that way could not be updated by either. (#215)
- **An inbound webhook is no longer lost when the database has just restarted.** Inbound hooks opened their own
  connection and failed when the pool handed them one the server had ended; a sender that does not retry
  lost the event. They now start on a new connection, as every mutation does, and the event is stored once. The same holds for
  `approve` and `reject`, the review, release and undo of deferred changes, the lookup of API tokens, and the
  reading and refreshing of connection secrets. (#177)
- **A password login, a hosted upload and an outbox requeue no longer fail on a connection the database has ended.**
  Neither does a password change or a provider's `OnConnectedFunction`. Each starts on a new connection, once.
- **A dashboard chart tile queries once for the chart it was given.** Binding a tile to another saved chart left it
  repeating its aggregate about six times a second for as long as the dashboard was open, and redrawing its bars each
  time, so a click on a bar was often lost.
- **edit-db's Back reaches the page the editor opened on.** The first navigation dropped the start page
  from history, so Back greyed out after one move. Forward on the newest page no longer jumps to the
  oldest, and back to a page reached by a relative link (`7`, `../..`) returns to its full path.
- **`_eq` and `_in` on an encrypted column with a `blind-index` work through GraphQL.** `/graphql`, the binary
  WebSocket and GraphQL frontends refused every such filter with `ACCESS_DENIED`, although field encryption was
  configured; only the other protocol adapters found the rows. GraphQL requests now use the host's registered
  `IQueryTransformerService`, so a host that replaced that service sees its own used there too.

## 0.4.61 — 2026-12-27 (file transfers through BifrostQL, SQL Server row counts and dead connections)

Tag `v0.4.61` · NuGet `0.4.1245`.

- **Fixed, SQL Server only: a write right after the server dropped its connections** (a restart, a failover, a lost link)
  could go wrong in two ways that 0.4.60 did not cover. An upsert could fail with `DATABASE_ERROR`; nothing was saved, and
  sending it again worked. A large batch was saved once, but your mutation transformers ran twice for each of its rows, which matters
  if one of them acts outside the database. Both now start on a new connection, and the transformers run once.
- **Fixed: `docker build` works again.** The image was still built with the .NET 10 SDK, which cannot
  build the .NET 11 target. It is built with SDK 11 now and still runs on .NET 10.
- **Fixed: on SQL Server, an edit made on an outdated copy could be reported as saved when it was not.** It happened with
  `SET NOCOUNT ON` in force (also as the server's `user options`) or a trigger that writes rows without it, because both change the
  row count the driver reports. The newer value in the table was kept, but the person was not told. In a `<table>_batch` with one
  such row, the other rows were saved, where the whole batch should have been refused. Both are refused with `CONFLICT` again.
  Under `NOCOUNT`, saved objects, local sign-in, connection tokens and deferred undo also took their own
  writes for failed ones. BifrostQL now reads the count itself (`@@ROWCOUNT`), in the same round trip, and does not change the
  connection's `NOCOUNT` setting. A dialect of your own keeps the driver's count unless it overrides
  `ISqlDialect.StatementRowCountExpression`. (#206)
- **Fixed: on SQL Server, new rows could be saved under the wrong parent.** When a trigger on the parent's table returned a
  result set, `sync` and `save` took the first value in it for the new parent's key, and stored the children under
  that record. `<table>_batch` told events and access checks the same wrong key, and deferred undo filed its changes under it. Check
  such tables for children under a wrong parent: the upgrade does not move them. (#206)
- **Changed: a row the database drops without an error is not reported as added.** A unique index with `IGNORE_DUP_KEY` does that, and
  so can a trigger, on every database. `<table>_batch`, `sync` and `save` do not count such a row and raise no event for it, like
  a single insert. A `sync` or `save` that puts other rows under a row that was dropped, or that came back without a key, now
  fails and saves nothing. On SQL Server, a batch with inserts into a table with an `IGNORE_DUP_KEY` index is written row by row, which is slower. On
  PostgreSQL and MySQL a batch large enough for `bulk-batch-threshold` still raises events for a row a trigger dropped, as before.
  Also as before, inserts that share one statement on PostgreSQL are refused whole when a trigger drops one of them: the
  `<table>_batch`, `sync` or `save` fails and saves nothing. (#206)
- **Changed: on SQLite, the local sign-in store no longer counts rows that your own triggers write** when it decides whether a change was
  made. (#206)
- **Files can be sent on their own, before the write that names them.** Set `upload:hosted` in a column's `file` value and name a
  store table with `:root { file-upload-store: … }`. `_fileUploadTarget` answers where to `PUT` the bytes, an address of BifrostQL that
  streams them into the column's store (a local folder, S3, MinIO, R2) without holding them, and `insertWithFiles` or `_fileUpload` then takes the
  single-use `uploadToken` in place of the content. `_fileDownload(disposition:)` answers an address of BifrostQL's that a browser can open: `ATTACHMENT` saves
  the file under its name, and `INLINE` shows PNG, JPEG, GIF, WebP and PDF; HTML and SVG are always saved, never shown. An `upload:hosted` column
  never answers an address of its store. In React,
  `uploadFile` reports progress, and `useBifrostClient().mutate` takes `forgetWhenAborted`. A table with `operation-id` takes a `_fileUpload` with a token under an operation id. A column
  without `upload` works as before: there, `_fileDownload` without `disposition` still answers S3's own presigned URL. See
  [File transfers](https://standardbeagle.github.io/BifrostQL/guides/file-storage/#file-transfers). (#172)
- **`upload:presigned` is an optimization of `upload:hosted`** for a single column: the browser sends to and fetches from S3 itself, by signed addresses. It gives up the
  one API and a store that only your servers reach, and the bucket needs CORS rules. The guide says what else.
- **Every host now registers ASP.NET Core Data Protection** (`AddDataProtection`), which seals BifrostQL's download
  addresses. Hosts behind one address must share its keys, and set the same `SetApplicationName`, for those to work on each other.
- **A file's `accessUrl` lasts seven days at most,** which is the longest S3 accepts, also when `maxurlexpiry` is higher.
- **A folder listing of the local provider leaves symbolic links out,** to files and to folders, so a link cannot lead it out of
  the bucket or round in a circle, and one that leads nowhere does not fail it.
- **A custom storage provider** takes file transfers by implementing `IPresignedTransferProvider` or `IHostedTransferProvider`.

## 0.4.60 — 2026-12-26 (column rules, writes on dead connections, fewer packages)

Tag `v0.4.60` · NuGet `0.4.1192`.

**This is a security fix. If your app restricts who may read a column, upgrade.** Some paths did not apply those rules.
You are affected if a caller must not read:

- a file column, and it is masked for them (`read-requires`, or `deny-mode: null`): v0.4.19 to v0.4.59;
- any masked column of a table with `filtered-update: enabled`: v0.4.19 to v0.4.59;
- any column of a table they may delete from: every version up to v0.4.59;
- a column that a `file-folder` template names: v0.4.2 to v0.4.59.

Upgrading is enough: no setting and no data changes. An app that restricts no column is not affected by this.
NuGet version ranges: [security advisory GHSA-333q-fqq5-42fm](https://github.com/standardbeagle/BifrostQL/security/advisories/GHSA-333q-fqq5-42fm).

- **Fixed: column rules apply to file downloads and filtered updates.** `_fileDownload` answers
  null for a file column that the read policy masks for the caller, as an ordinary query does, and
  `updateWhere` checks its `where` columns as an ordinary query's filter does.
- **Fixed: column rules apply to delete predicates and folder templates.** The non-key columns of a `delete`, single
  or in a batch, are checked as a query's filter is. A `file-folder` column follows the rules of every column its
  `folder` template names and loads them itself, listed in `depends` or not. Only a column of the table fills a
  placeholder.
- **Changed: what the new checks refuse or leave empty.** A `delete` that names an encrypted or blind-index column
  besides the key is refused. `BifrostOperationContext.DeleteAsync` with columns besides the key follows the caller's
  column rules. A `file-folder` placeholder that names a computed column renders empty.
- **Fixed: a write failed when its pooled connection was already dead.** After a database restart, a
  failover or a killed session, the pool still holds the ended connections, and the next write that drew one answered
  `DATABASE_ERROR` although nothing had reached the database. BifrostQL now makes sure the server answers before it
  starts a write's work, and starts on a new connection, once, when it does not. A write's hooks, operation code and
  statements still run once: a connection that breaks after that answers `DATABASE_ERROR` as before. On PostgreSQL
  this costs one short extra round trip for each write transaction; the other drivers already made it. See
  [A dead pooled connection](site/src/content/docs/guides/mutations.mdx#a-dead-pooled-connection).
- **Changed: on PostgreSQL a write's transaction is open before its own work starts.** `BEGIN` used to reach the server
  with the first statement. If your operation, hook or workflow calls another system before its first query, the
  session now waits idle in transaction during that call: it holds a server connection in a transaction pooler,
  counts against `idle_in_transaction_session_timeout`, and `now()` is the moment the write started. See
  [One transaction per mutation operation](site/src/content/docs/guides/server-operations.mdx#one-transaction-per-mutation-operation).
- **Fixed: `save` and `sync` answer `DATABASE_ERROR` when their transaction cannot start**, as the other writes do.
  They answered "Error trying to resolve field" with the driver's name as the code.
- **Changed: the packages bring fewer others with them.** `BifrostQL.Server` references the parts of GraphQL.NET and
  gRPC it uses instead of the `GraphQL.Server.All` and `Grpc.AspNetCore` bundles: a host no longer gets the Altair,
  Playground and Voyager UIs, GraphQL.NET's own HTTP transport, its data loader and memory cache, the gRPC client or
  the `.proto` compiler. `BifrostQL.Core` references `NATS.Client.JetStream` instead of all of `NATS.Net`, and
  `BifrostQL.Sqlite` leaves out a native SQLite bundle it already replaced. If your own code uses one of these
  packages through BifrostQL, add a reference to it. BifrostQL itself works as before.

## 0.4.59 — 2026-12-26 (batches with two spellings of one key)

Tag `v0.4.59` · NuGet `0.4.1163`.

**If you send batches and your keys are text, take this version.** On SQL Server, MySQL and PostgreSQL, a large batch
could lose an update when it named one row by two spellings of its key, such as `abc` and `ABC`, and the column takes
them for the same key. The batch still reported success. MySQL's default collations ignore case and accents. Many
SQL Server collations ignore case. PostgreSQL is affected only with `citext` keys, collations that ignore case or
accents, and number keys written two ways.

- **Fixed: a large batch could lose an update when two keys were spellings of one row.** In a batch of 50 actions or
  more (`bulk-batch-threshold`), two updates whose keys the column compares as equal, such as `abc` and `ABC`, or
  `1.0` and `1.00`, reached the database in one statement. The row was written once, with the values of either update.
  With a concurrency token, the batch could end in `CONFLICT` instead. BifrostQL now asks the database whether two
  keys are equal before it writes, and runs such a batch row by row, so the later update wins. This costs one short
  query for each run of updates or deletes that share a statement. SQLite is not affected. In every version since
  v0.4.14 (NuGet `0.4.581`).
- **Fixed: a batch could lose a delete by condition.** When a `delete` that names a column besides the key stood
  between two updates of one row, the updates were merged and ran after it, so the row survived. Two such deletes were
  merged past an update in the same way. They now run in order. On every database and for batches of any size, in every
  version since v0.4.14.
- **Changed: fewer batch actions are merged.** Two actions on one key are merged only when no action whose key may be
  the same row stands between them: `ABC` between two updates of `abc`; any other key once one text key of the batch
  holds a character outside ASCII, or a key is a fraction, a date or an enum value. They run in order instead. An
  update that repeats a concurrency token the batch has already used then ends in `CONFLICT`.
- **Fixed: the desktop app could report an SSH tunnel that did not exist.** When another program took the local port
  before `ssh` could, the app took that program's answer for the tunnel. It now waits until its own `ssh` reports the
  forward, and shows a failed `ssh` at once instead of after six seconds.
- **Updated drivers:** MySqlConnector 3.1.0 and the Anthropic SDK 13.25.0.

## 0.4.58 — 2026-12-26 (batches keep every write)

Tag `v0.4.58` · NuGet `0.4.1153`.

**If you send batches, take this version.** When two rows of one batch had keys that looked alike to BifrostQL, one of
the writes was lost and the batch still reported success; two updates could also put the first row's values on the
second row. The entries below say which keys can look alike. Whole-number, uuid and single-column text keys can't.

- **Fixed: a batch could leave out a write.** Two updates or deletes in one batch were taken for the same row, and
  only one of them ran (or `batch-duplicate-policy: reject` refused the batch), when their keys were composite text
  keys holding `|` and `=` in a certain way, or typed values (host API, RESP) that differed only in the fraction of a
  second or the kind of a date-time, in the seconds of a `TimeOnly`, or in the content of an array. Two such updates
  were merged, so the second row also got the columns that only the first update set. Deletes by a null and by an
  empty text were mixed up the same way. In every version since v0.4.14 (NuGet `0.4.581`).
- **Changed: fewer batch actions on typed keys are merged.** Two actions on one date-time or `byte[]` key are merged
  only when no action on another such key stands between them; otherwise, and always for keys of other array types, they
  run in order. An update that repeats a concurrency token the batch has already used then ends in `CONFLICT`.
- **Fixed: plain Node can import `@bifrostql/types`.** Without a bundler, `import` and `require` failed with
  `ERR_UNSUPPORTED_DIR_IMPORT`. Apps built with a bundler were not affected.
- **`bifrost --help` and `-h` print the usage and exit 0**, also behind a command. They were taken for a file name and
  ended with an error. `bifrost serve` now names an option it doesn't know as an option, not as a file or a database.

## 0.4.57 — 2026-12-25 (large batches share statements)

Tag `v0.4.57` · NuGet `0.4.1142`.

**Check your triggers.** If your app sends large batches (`<table>_batch`, 50 actions or more by default) or
runs of adjacent inserts, more tables now write many rows with one statement instead of one per row. A trigger
that relies on seeing one row at a time can then act differently. Most of this applies to PostgreSQL; the changes
for tenant-scoped parents, whole-number concurrency tokens and operation ids also apply to SQL Server and MySQL.
To keep updates and deletes of a table row by row, set `bulk-batch-threshold: 0` on it before you upgrade; each
entry below says what the setting does for inserts. Triggers see single writes, and every write on SQLite, as before.

Three more things to know:

- **A batch may run twice.** When a shared attempt does not stand, it is undone and its rows are written one by one, so triggers fire again and numbers taken from sequences or identity columns are skipped. Anything a trigger does outside the transaction happens twice, and a mutation transformer can be called more than once for a row. A trigger that refuses several rows, or cannot take them, makes such a batch run again row by row; inside a server operation (`DeltaAsync`), which has no second run, it can fail the operation.
- **If you wrote a mutation transformer that reads through `context.Connection`:** it must answer `RequiresWriteTransaction(table)` with `true`. Without that, a rule that counts or looks up rows of the same batch, such as "at most three open orders", is now asked before those rows are written on more tables, and lets them all pass without an error.
- **If you wrote an `IBulkBatchExecutor`:** a filter can now name the target table `t`, the staging table `s` and its staged columns, on a table with a whole-number `concurrency-token` (see `BulkOpGroup`). An executor that uses other names gets SQL errors on such tables.

### Changed

- **A batch of updates and deletes on a table with `policy-self-deny` takes the set-based fast path on PostgreSQL.** Every such row used to take its own locked read and its own statement. From `bulk-batch-threshold` actions on (default 50), adjacent rows with the same verb and columns now share one statement that leaves the caller's own row out. If a row is not written, or a trigger bound one to the caller, the batch is undone and written row by row, so the refusal still names its action. Inserts stay one by one. **Check your triggers:** on these tables a trigger now sees a whole run in one statement, and some changes it makes to a later row of the run are not noticed; `bulk-batch-threshold: 0` keeps a table per row (see `bulk-batch-performance.mdx`).
- **A batch of updates and deletes on a table with a state machine takes the set-based fast path on PostgreSQL.** Every such row used to take its own locked read and its own statement. From `bulk-batch-threshold` actions on (default 50), the rows are read and locked together, each update is judged against its own row by the same rules, and adjacent rows with the same verb, columns and stored state share one statement. If a transition is refused, a row is not there, or a trigger changed a state, author or actor record that a row was judged by, the batch is undone and written row by row, so a refusal still names its action. Transition observers are called as before. Adjacent inserts with the same columns now share a statement on tables with `transition-actors` or `transition-not-by` too, and on every table with a state machine they keep document order. A table with `state-audit: in-transaction` stays per row. **Check your triggers:** on these tables a trigger now sees a whole run in one statement, and it is not noticed when a trigger changes a later row of the run and changes it back, or changes it only while it is in its old state; `bulk-batch-threshold: 0` keeps a table per row (see `bulk-batch-performance.mdx`).
- **A batch on a `deferrable` table shares statements on PostgreSQL.** Undo records used to keep every row of such a table on its own statement. They are now written once per run, from the row images its change history already reads: updates and deletes from `bulk-batch-threshold` actions on, and adjacent inserts of the same columns. A run that is undone and written row by row leaves the undo records single writes leave. A table with `emit-events` stays per row. So do inserts on a table with a foreign key to itself, and updates that set that key's columns. **Check your triggers:** on `deferrable` tables a trigger now sees a whole run in one statement; `bulk-batch-threshold: 0` keeps a table per row (see `bulk-batch-performance.mdx`).
- **Rows at different versions share a statement in a batch.** Each update of a table with `concurrency-token` used to carry its own version in its filter, so a batch whose rows were read at different versions ran one statement per row, or per version on tables with change history or a write scope. A whole-number token (`smallint`, `int` or `bigint`) is now checked against each row's own staged value inside the shared statement, on PostgreSQL, SQL Server and MySQL. A stale version still refuses the whole batch with `CONFLICT` and names its action, except in a server operation's `DeltaAsync` on a table without change history, a write scope or a state machine, where a refusal of the fast path carries no index. Decimal, date and SQL Server `rowversion` tokens stay in the filter. **Check your triggers:** a trigger now sees the rows of such a batch in one statement; `bulk-batch-threshold: 0` keeps a table per row.
- **A batch that mixes inserts with updates and deletes shares statements on tables with change history or a write scope on PostgreSQL.** One insert or upsert used to send every update and delete of such a batch down the per-row path. Now each stretch of adjacent updates and deletes with at least `bulk-batch-threshold` actions (default 50) takes the set-based fast path in its turn, after the inserts before it, up to 8 stretches in a batch. On these tables rows with different filters, such as different decimal concurrency-token versions, or updates that set a column the write scope reads next to ones that do not, no longer send the whole batch per row either: each filter starts a new run, up to 8 runs.
- **A batch of updates and deletes on a table with `policy-write-scope` takes the set-based fast path on PostgreSQL.** Every such row used to take its own locked scope check and its own statement. From `bulk-batch-threshold` actions on (default 50), adjacent rows with the same verb and columns now share one statement that carries the scope, and the run is checked once before and once after it, with or without change history. An updated row must be in scope where it was and where the update puts it. When any row is not, is not there, or loses its scope to an earlier row of the run, the batch is undone and written row by row, so a refusal still names its action and a key that matches nothing is still skipped. A table with `policy-write-when` stays per row. **Check your triggers:** on these tables a trigger now sees a whole run of updates or deletes in one statement; `bulk-batch-threshold: 0` keeps a table per row (see `bulk-batch-performance.mdx`).
- **A batch of updates and deletes on a table with change history takes the set-based fast path on PostgreSQL.** Every such row used to take its own locked read, statement, read-back and history `INSERT`. From `bulk-batch-threshold` actions on (default 50), adjacent rows with the same verb and columns now share one of each. If a trigger writes one of the rows again, a row is not written, or a foreign key follows an updated column (`ON UPDATE CASCADE`), the batch is undone and written row by row, so the trail is the one single writes leave. One case cannot be seen: a delete trigger, or a cascade through another table, that would change a later row of the same run of deletes. A table with its own `history-writer` stays per row. **Check your triggers:** on these tables a trigger now sees a whole run of updates or deletes in one statement; `bulk-batch-threshold: 0` keeps a table per row (see `bulk-batch-performance.mdx`).
- **A run of inserts on a table with `policy-write-scope` shares its statements on PostgreSQL.** Every inserted row used to take its own `INSERT` and its own scope check. Adjacent inserts of the same columns in a `<table>_batch` now share one `INSERT`, and the run is checked once before and once after it, with or without change history. A row is accepted together with the others only if it is in scope both times. Otherwise the run is undone and its rows are written and judged one by one, so a refusal still names its action and a membership that a later row grants admits no earlier one. A table with `policy-self-deny` stays per row, and `bulk-batch-threshold: 0` keeps a table with a write scope so. **Check your triggers:** where triggers of the table change the caller's memberships or a row's scoped values and undo that within one run, a row that was out of scope only in between is accepted; use that setting there.
- **A run of inserts on a table with change history is written and recorded together on PostgreSQL.** Every inserted row used to take its own `INSERT`, read-back and history `INSERT`. Adjacent inserts of the same columns in a `<table>_batch` now share one `INSERT`, and the whole run one read-back and one history `INSERT`. The images and their order are those of the per-row writes: when a trigger writes a row again after its insert, or anything refuses the run, the run is undone and its rows are written one by one. A table stays per row when it has its own `history-writer`, a before-commit hook or another per-row hook, or a foreign key that references the table itself or carries `fk-requires`. In any insert run, each distinct tenant-scoped parent is now read and locked once, not once per row, and asked about once more after the run; a table with such parents and a before-commit hook takes one `INSERT` per row. **Check your triggers:** a `BEFORE INSERT` trigger that reads what an earlier row's `AFTER INSERT` trigger wrote no longer sees it within a run; `bulk-batch-threshold: 0` keeps a table with change history at one `INSERT` per row.
- **A run of inserts in a `<table>_batch` on PostgreSQL judges a row after the rows before it where they can decide its answer.** All rows of a run were judged before the first was written. A trigger that closed or moved a parent did not stop the run's later rows, and a row could not name a parent inserted earlier in the same run. A table with `fk-requires`, or with a tenant-scoped foreign key to itself, now takes one `INSERT` per row there, and so does one with a custom transformer that needs the write's transaction and does not opt in with `ChecksBatchBeforeWriting(table)`. Inserts at one level of a nested `save` are still judged together.
- **A batch on a table with tenant-scoped parents takes the set-based fast path.** The cross-tenant foreign-key check kept every such `<table>_batch` at one statement per row plus one locked read per parent per row. All rows are now checked in the write's transaction before the first is written, each distinct parent is read and locked once, and the rows are applied set-based. The parents are asked about once more after the write, so a trigger that moves one to another tenant sends the batch back to the per-row path. A refused row still names its action, except in a server operation's `DeltaAsync`, as on every other table. A table never takes this path when a tenant-scoped foreign key references the table itself or a foreign key has `fk-requires`, nor does a batch with an update that names only some columns of a multi-column foreign key. **Check your triggers:** on these tables a trigger now sees all rows of a run in one statement; `bulk-batch-threshold: 0` keeps a table off this path ("How the fast path keeps document order" in the bulk batch reference). A custom transformer opts in with `IMutationTransformer.ChecksBatchBeforeWriting(table)`.
- **A batch that carries an operation id takes the set-based fast path.** `_operationId` or `Idempotency-Key` (which `@bifrostql/react` sends with every batch) used to pin a `<table>_batch` to one statement per row. It now runs set-based, under the same rules as a batch without an id, on the transaction that also writes its record. A refused row still carries `extensions.actionIndex`: the refused attempt rolls back whole, its claim included, and the batch runs once more per row.
- **A stale concurrency token or a NOT NULL refusal on the fast path carries `extensions.actionIndex`.** Only constraint, invalid-value and listed trigger refusals were run again per row to name the action.

### Fixed

- **Change history no longer lists an unchanged array column as changed.** Arrays were compared by reference, so every update of a row with one named it in `changed_columns`, and an update that changed nothing was recorded. Applies to single writes and batches; rows already in a trail stay as they are.
- **SQL Server: a write after a set-based batch in the same operation reports its rows again.** The bulk batch left `SET NOCOUNT ON` on the operation's connection when it held only inserts, so the operation's next write read as affecting no row.

## 0.4.56 — 2026-12-24 (authorization on writes, refusal codes, atomic workflows)

Tag `v0.4.56` · NuGet `0.4.1094`. `0.4.1101` on NuGet, `@bifrostql/types` and `@bifrostql/react` is the same commit, published a second time.

### Security

- **The foreign-key check on an update no longer tells a caller about a row they cannot see.** NuGet `0.4.1050` (v0.4.55) and earlier are affected. On a table with a multi-column foreign key that this check covers, an update aimed at a row hidden from the caller (by a row rule, or because it is soft-deleted) could get a different answer than an update of a row that does not exist, so the answers could show that the hidden row exists and, indirectly, what its foreign key points to. No other column was exposed and the hidden row was not changed; another tenant's rows already answered like missing ones. A hidden row now answers exactly like a missing one. The same fix closes a race in which a row that came into the caller's reach during such an update could store a reference that had not been checked. Upgrade if you use row rules or soft delete on such a table; no configuration change is needed.

### Added

- **`policy-write-when` closes a stored row to updates and deletes, with a code your app declares.** `invoice_item_types { policy-write-when: is_protected = false; policy-write-when-code: protected_item_type; policy-write-when-actions: update,delete }` refuses a write whose stored row fails the condition with `extensions.code` `protected_item_type`. The row is judged under the update lock in the write's transaction, on single-row writes, upserts, `_batch`, `save`, `sync`, server operations and the protocol adapters; one refused row rolls the whole batch or save back. Nobody bypasses it, the admin role included. A row the caller cannot reach answers as before, `_can` reports the rule, and `updateWhere` is refused on such a table. Tables without the key are unchanged. See [Close a row to further writes](/BifrostQL/guides/authorization/#close-a-row-to-further-writes).
- **`fk-requires` refuses a write that references a closed or deleted row, with a code your app declares.** `project_tasks.task_id { fk-requires: archived = false; fk-requires-code: task_not_live }` judges the parent row under a lock in the write's transaction, on every insert that makes the reference and on updates that name the foreign key; a soft-deleted parent is always refused. It holds on single-row writes, `_batch`, `save` and `sync`, for admins too. Another tenant's parent still answers `ACCESS_DENIED` with the same message as a missing one. Foreign keys without the key are unchanged. Known limit: on PostgreSQL, inserts that follow each other in a `_batch`, or inserts into one table at the same level of a nested `save`, are all judged before the first of them is written. If a trigger on an earlier row closes the parent, the later rows of that run are still written. See [Require a live parent row](/BifrostQL/guides/authorization/#require-a-live-parent-row).
- **`db-refusal` answers a trigger's refusal with a code your app declares.** `:root { db-refusal: 23514 prefix booking_refused: }` turns `RAISE EXCEPTION 'booking_refused: The studio is closed that day.' USING ERRCODE = '23514'` into `extensions.code: booking_refused` with the text after the prefix. It matches a SQLSTATE or dialect error number plus the start of the message; anything else keeps its sanitized answer. See [Answering a trigger's refusal with a code](/BifrostQL/guides/mutations/#answering-a-triggers-refusal-with-a-code).
- **`db-refusal-constraint` gives a unique constraint its own code.** `bookings { db-refusal-constraint: bookings_slot_unique -> slot_taken }` answers `slot_taken` instead of `CONFLICT`, with the sentence from `constraint-messages`. Undeclared constraints keep `CONFLICT`. On SQLite both keys take the unique index's name, so `constraint-messages` now words a SQLite unique violation too.
- **A workflow endpoint can run its steps in one transaction: `IBifrostWorkflowExecutor.RunInTransactionAsync`.** Every query, insert, update, delete and transition made on the `IWorkflowTransaction` it passes shares one connection and one transaction through the full pipeline, `InsertAsync` there returns the new row's key, and post-commit observers run only once it commits. Calls on the executor itself still commit one by one. Own implementations of `IBifrostWorkflowExecutor` must add the method. See [Sidecar workflow mutations](site/src/content/docs/guides/workflow-mutations.md).
- **`state-audit: in-transaction` commits a transition and its audit row together.** The audit row used to be written after the commit only, so a failed insert left a transition with no record. With the key on a table or on `:root`, the row is written on the update's own connection and transaction, and a row that cannot be written rolls the transition back, on single-row writes, `_batch`, `save` and `sync`. `state-audit-table` and `state-audit-columns` choose the table and columns (default `audit_log` in today's shape), and mapping `reason` adds a `_transitionReason` argument. Without the key nothing changes. See [Commit the audit row with the transition](/BifrostQL/guides/state-machines/#commit-the-audit-row-with-the-transition).

### Changed

- **A declared workflow commits all its steps or none (behaviour change).** Each step used to commit on its own, so a run that failed at step 3 kept steps 1 and 2. All steps of a run, for every trigger, now share one transaction, and a failed or cancelled run leaves nothing written. A workflow that relied on keeping the steps before a failure (an audit row written ahead of a step that may fail, for example) must be split in two. Rows a run writes stay locked until it ends, `parallel` branches reach the database one at a time, and a run that writes an approval-gated table fails instead of queueing the change, as does one that writes a table with `operation-id: required`. A host's own `IWorkflowDataExecutor` keeps the old behaviour unless it implements `ITransactionalWorkflowExecutor`.
- **A bracketed transition qualifier accepts a permission as well as a role (behaviour change).** `transitions: submitted->approved[orders.approve]` read the caller's `roles` alone, so a permission from the token or from the host's `IGrantResolver` could never unlock the edge although it satisfied the same name in `policy-actions`. The gate and `_availableTransitions` now use the one bracket rule. A model whose qualifier has the same name as a permission now admits that permission's holders, and a caller holding the `policy-admin-role` name as a permission passes too; every other caller is refused with the same message as before.

### Fixed

- **On SQL Server, a trigger's `THROW 51000` in a large `_batch` answers as the trigger's refusal.** The set-based path (50 actions or more by default) uses the same number for its own concurrency check, so it answered `CONFLICT` "The concurrency token no longer matches" instead of what `db-error-passthrough` or `DATABASE_ERROR` says. A single write and a small batch were right already.
- **A nested `save` or `sync` can make a state transition (behaviour change).** Every one was refused with "State transition is not permitted.", because the tree never read the row's stored state. It is now judged as a single-row update is: against the stored state under its lock, with the transition's grants and the caller's tenant and row scope. A refused transition rolls the whole tree back, and transition observers (the `audit_log` row among them) hear of each one after the commit.

Found by lifecycle models of the React hooks (statewalk, `packages/@bifrostql/*/models`), each pinned by a test that failed first:

- **`useBifrostInfinite` refetches when `buildVariables` asks for different variables.** The cache key held the query and the initial page param, not what `buildVariables` reads, so changing a filter kept the previous filter's pages and started no request.
- **`useBifrostSubscription` clears the previous stream's data when the subscription or its variables change.** The last value of the old stream stayed on screen until the new one sent something.
- **`useBifrostTable` inline editing: a late async `validate` closes only the cell it was for.** A commit whose validation answered after the user had opened another cell closed that other cell; one answering after unmount now updates nothing.
- **`useBifrostTable` all-pages export is aborted when the table unmounts.** The read ran on and downloaded a file after the user had left the table; `fetchAll` now gets the export's `AbortSignal`.
- **`@bifrostql/app-shell` `useAppMetadata` follows the signed-in identity.** Inside a `SessionProvider` the overlay is keyed by the session's identity, so a sign-out or a switch of user fetches the new caller's overlay instead of serving the previous one's. Inside a `SessionProvider` the overlay is now requested once the session is known (reported as loading until then), one round trip after it rather than beside it.

## 0.4.55 — 2026-12-16 (CDC mail durability)

Tag `v0.4.55` · NuGet `0.4.1050`.

### Changed

- **The CDC outbox retries a failing event for 72 hours, not 12.5 seconds (behaviour change).** The dispatcher gave every event 5 attempts with back-off from 1 second, about 12.5 seconds in all, and nothing configured it: a 60-second Postmark outage, a sustained 429 or a bad token dead-lettered every queued email for good, and only hand-written SQL brought them back. The budget is now time-based: a transiently failing row is retried, with back-off doubling from 1 second to 5 minutes and `Retry-After` honoured, until it is older than `Cdc:Delivery:RetryFor` (default `72h`, from its `created_at`) and has failed at least 10 times itself. `Cdc:Delivery:MaxAttempts` (default none), `Cdc:Delivery:BaseBackoff` and `Cdc:Delivery:MaxBackoff` set the rest. A permanent refusal (Postmark 300, 406, 1101, 1109, 1122, 1123) still dead-letters at once. `OutboxDispatcher`'s `maxAttempts` parameter now defaults to none (a value below 1 no longer means 5), and `EventDeliveryContext.IsLastAttempt` tells an outcome sink when a failure is final. **Migration:** a host that wants the old short budget sets `Cdc:Delivery:MaxAttempts` to `5`. See [Delivery](https://standardbeagle.github.io/BifrostQL/guides/cdc-events/#delivery).
- **The CDC dispatcher delivers up to 4 keys at once (behaviour change).** Sends were strictly sequential, so one slow answer delayed the whole queue (4 emails at 8 s each arrived at 8, 16, 24 and 32 s; a hanging provider cost 30 s per queued row per pass). A pass now delivers up to `Cdc:Delivery:MaxConcurrency` keys (default 4) at once. Per-key order is unchanged: a key's own events go one at a time in `id` order; only different keys overlap, as they already could across passes. **Migration:** a custom `IEventSink` now receives up to that many calls at once and must be safe for it; a sink that is not sets `Cdc:Delivery:MaxConcurrency` to `1`. See [Delivery](https://standardbeagle.github.io/BifrostQL/guides/cdc-events/#delivery).

### Fixed

- **A rate limit or an outage backs the Postmark sink off as a whole, instead of sending every queued email into it.** After a 429 or a 5xx the dispatcher went on sending every other queued row in the same pass (20 queued emails made 40 refused requests in 0.6 s), and the sink never read `Retry-After`. The Postmark sink now reports a 429, a 5xx, a timeout or a network fault as the endpoint's fault, and the host wraps it in the new `GuardedEventSink`: no other email is sent until the back-off ends (doubling from `Cdc:Delivery:BaseBackoff`, `Retry-After` honoured up to `Cdc:Delivery:MaxBackoff`), then one email probes, and its success resumes delivery. Emails held back spend no attempts; rows for the webhook, NATS or HTTP sinks keep draining. A custom sink can opt in: return `EventDelivery` with `Scope = EventFaultScope.Endpoint` and wrap the sink in `GuardedEventSink`; a delivery marked `NotAttempted` keeps the row's attempts. See [Postmark email sink](https://standardbeagle.github.io/BifrostQL/guides/cdc-events/#postmark-email-sink).
- **A rejected Postmark token, sender or account pauses the sink and holds the email, instead of dead-lettering it in 12.5 s.** A 401 was retried like any fault, so a bad or rotated token dead-lettered every queued email while the only sign was warning lines and `/health` stayed Healthy. A 401 or 403, or a 422 whose `ErrorCode` says the token, sender or account is wrong (10, 400, 401, 405, 412, 413; `PostmarkEventSink.ConfigurationErrorCodes`), now pauses the Postmark sink: every email is held without spending its attempts, the problem is logged once as an error, one email probes the sink every 30 seconds (doubling to `Cdc:Delivery:MaxBackoff`), and the first success resumes delivery. A configuration reload resumes it at once, with the reloaded token and sender. The new health check reports it: `builder.Services.AddHealthChecks().AddBifrostCdcSinks()` is Unhealthy while a sink is paused and Degraded while one backs off; `CdcSinkHealth.Statuses` gives the same to host code. A custom sink returns `EventFaultScope.Configuration` for the same behaviour under `GuardedEventSink`. See [Postmark email sink](https://standardbeagle.github.io/BifrostQL/guides/cdc-events/#postmark-email-sink).
- **A lost Postmark answer no longer sends the email twice.** When Postmark accepted an email and the answer was lost (a timeout, a dropped connection, a 502 from a proxy), the retry sent it again and Postmark accepted it again: it has no idempotency key. After an unknown outcome the Postmark sink now waits at least 30 seconds (`PostmarkEventSink.UnknownOutcomeDelay`) and, before sending again, searches Postmark's outbound messages for the event id it puts in every send's metadata (`GET /messages/outbound?metadata_bifrost-event-id=<id>`); a match counts as delivered. Any retry after a restart searches first too. A failed search falls back to sending. The returned `MessageID` is logged with the event id. See [Postmark email sink](https://standardbeagle.github.io/BifrostQL/guides/cdc-events/#postmark-email-sink).

### Added

- **`OutboxRequeue`: replay dead-lettered outbox rows without SQL.** `AddBifrostQL` registers it; `RequeueAsync(new OutboxRequeueFilter { Ids, AggregatePrefix, CreatedSince })` clears `dead`, resets `attempts` and any claim on matching dead rows that were never delivered, returns how many, and wakes the dispatcher. See [Diagnosing and replaying failed deliveries](https://standardbeagle.github.io/BifrostQL/guides/cdc-events/#diagnosing-and-replaying-failed-deliveries).

## 0.4.54 — 2026-12-16 (Postmark base address)

Tag `v0.4.54` · NuGet `0.4.1042`.

### Added

- **Postmark email sink: `Cdc:Postmark:BaseAddress`.** The sink posts to `https://api.postmarkapp.com/` unless this key names another base address, so a host's tests can point it at a local Postmark stand-in (for example a mock answering `/email/withTemplate`). The value must be an absolute `https` URI, or an `http` URI whose host is loopback (`localhost`, `127.0.0.0/8`, `::1`): the server token travels in a request header, so plain http to any other host, a relative or non-http URI, or one carrying credentials, a query or a fragment fails host startup with an error naming the key. A path in the value is kept (`http://127.0.0.1:8025/postmark` posts to `/postmark/email/withTemplate`). See [Postmark email sink](https://standardbeagle.github.io/BifrostQL/guides/cdc-events/#postmark-email-sink).

## 0.4.53 — 2026-12-16 (availability under database faults)

Tag `v0.4.53` · NuGet `0.4.1037`.

### Fixed — availability under database faults

- **A database fault while checking the caller is answered 503, not 403.** When the identity projection failed because a server dependency failed under it (the database a `user-context-function` or grant resolver reads was unreachable, its connection pool was exhausted, a pooled connection had been killed, a call timed out), every HTTP surface answered `403` "The caller identity is not accepted by this deployment.", which a client takes as final and signs the user out on. Such a fault is now its own outcome, decided from exception types and driver codes, never message text (a driver error the driver marks transient or whose SQLSTATE is a connection, resource, operator-intervention or system error, a deadlock or lock timeout, a `TimeoutException` or socket failure, or a cancellation the client did not ask for, anywhere in the chain): the GraphQL, frontend, chat, hooks, saved-objects, app-metadata, blob, schema-reload and session endpoints answer `503` with `Retry-After`, the binary WebSocket closes with `1013` (try again later) or sends an error frame, gRPC answers `UNAVAILABLE`, and the fault is logged at Error. It still fails closed. An identity the rules refuse (an unmapped issuer, no subject, a function that returns no person, raises, or breaks its contract, keys differing only in case) keeps its `403`. `GetBifrostUserContextAsync()` throws the new `BifrostIdentityUnavailableException` for it, and `IPolicyGateAccessor` throws it rather than hand back a gate that refuses everything.
- **The user-context call retries once on a connection the server killed.** A pool hands out an idle connection without checking it, so after a database restart or a `pg_terminate_backend` the next caller's `user-context-function` call failed with `57P01` and was refused. A call whose connection breaks before it commits (SQLSTATE class `08`, `57P01`–`57P03`, or a dead socket) is now made once more on a new connection.
- **Writes of one tenant no longer queue on the tenant's row, and no longer deadlock on it.** The tenant foreign-key check read every tenant-scoped parent `FOR UPDATE`, in the order the table's foreign keys enumerate. Every row of a tenant references the tenant's own row, so one write held open (waiting on an unrelated lock) stalled every other write of the tenant, and two ordinary writes that reference the same two parents in opposite orders (an expense insert: account then person; a time-entry edit: person then account) deadlocked and answered `SAVE_CONFLICT`. Parents are now read under the dialect's reference lock (`ISqlDialect.ReferenceLockTableHint` / `ReferenceLockClause`), the weakest that still keeps a parent from being deleted or moved to another tenant before the write commits: PostgreSQL `FOR KEY SHARE` when the parent's tenant column is part of its key, else `FOR SHARE`; MySQL `FOR SHARE`. SQL Server keeps `UPDLOCK` (a held shared lock there turns two writers that later update the same parent into a conversion deadlock); SQLite is unchanged. Each write also locks its parents in one order, by table and then key. New: `MutationTransformContext.LoadReferencedRowAsync`.
- **A statement timeout is a GraphQL error with a sentence, not an empty 500 (breaking for hosts that catch it).** The GraphQL HTTP middleware threw `BifrostStatementTimeoutException` to the host for every statement the database cancelled at its time limit (including one that waited on a row lock that long), and a host that did not catch it answered an empty HTTP `500`. The middleware now answers it itself: HTTP 200 with `extensions.code` `STATEMENT_TIMEOUT` and the message "This took too long, so the database stopped it. Nothing it was changing was saved; try again." (`BifrostExecutionError.StatementTimeoutMessage`, which every front door uses). **Migration:** a host that catches `BifrostStatementTimeoutException` to answer with its own status sets `services.Configure<BifrostHttpOptions>(o => o.ThrowStatementTimeoutToHost = true)` to keep getting it.

## 0.4.52 — 2026-12-14 (security: file references are made by the server)

Tag `v0.4.52` · NuGet `0.4.1028`.

**Upgrade if any table holds files and callers can write to it.** Every build up to NuGet `0.4.1022`
is affected: a caller who could write a file column could reach another row's stored file. After
upgrading, follow "what to review" in the [File Storage guide](site/src/content/docs/guides/file-storage.mdx).

### Security

- **A file column no longer takes a pointer the caller wrote (breaking).** A file column's JSON pointer was ordinary text to every write, so a caller who could write the column could store another row's `FileKey`, another tenant's included, and then download or delete that object through their own row. On every write path a file column now takes only `null`, the pointer its row already holds (sent by a caller who can read it; never on an `encrypt` column), or a file the server stored in the same call (`insertWithFiles`, `_fileUpload`, S3 `PUT`); anything else is refused with the new code `FILE_REFERENCE_NOT_ALLOWED`. **Migration:** a client that copied or imported rows with their pointer text sends the file instead; host code writes the `FileMetadata` that `UploadFileAsync` returned instead of its JSON; an import that must run through the API sets `file-pointer-input: caller` on the column while it runs. `_canCreate` answers `false` for data that carries a pointer. **Pointers stored before the upgrade stay live until you clear them**, and an approval still writes the pointer a pending change holds: follow the review steps in the guide (a key held by more than one row, a key that does not name its row's table, column or record, pending changes), which also say when a mismatch is legitimate. See [Only the server writes a pointer](https://standardbeagle.github.io/BifrostQL/guides/file-storage/#only-the-server-writes-a-pointer) and [Upgrading to this check](https://standardbeagle.github.io/BifrostQL/guides/file-storage/#upgrading-to-this-check).
- **A table's `storage` no longer makes every column of the table a file column (breaking).** It says where the table's files are stored, as a model-wide bucket does; a column holds files only with its own `file` tag or `storage`. Any text a caller wrote to an untagged column could be read as a file pointer. **Migration:** tag each file column that relied on the table, for example `dbo.users.avatar { file: document }`. Until then its files are not served, uploaded, deleted or listed; the stored pointers and objects are untouched.

## 0.4.51 — 2026-12-14 (create a row with its file, insert-only scope, column visibility)

Tag `v0.4.51` · NuGet `0.4.1022`.

### Added

- **Create a row with its required file: `<table>(insertWithFiles: { … })`.** A table with a file column offers an insert whose file columns take `{ content, filename, contentType }` instead of text, so a row whose file column is NOT NULL can be created by a caller who may create and not update. `_fileUpload` needs an existing row and an update, so such a table had no path but writing a pointer by hand. The whole insert chain (policy, tenant, validation, write scope, audit stamps, approval, history, outbox, operation ids) applies; policy, every file's size and type, tenant and validation pass before any byte is stored; the bytes are stored with no transaction open; the server makes the storage key, with nothing the caller sent in it; the row commits with its finished pointer; and a write that does not commit removes the files it stored and answers its own refusal, unless the commit's outcome is unknown, when the files are kept and logged. The form is offered with the `insert` mutation form. A storage provider's failure answers the new code `FILE_STORAGE_FAILED`. `@bifrostql/react` adds `buildInsertWithFilesMutation(table)` and `fileContent(file)`. See [File Storage](/BifrostQL/guides/file-storage/#create-a-row-with-its-file).
- **A deadlock victim is told nothing was saved (`SAVE_CONFLICT`).** A write the database chose as a deadlock victim (PostgreSQL `40P01`, SQL Server 1205, MySQL 1213) answers `SAVE_CONFLICT` with "Another save conflicted with yours. Nothing was saved. Reload the document, review the changes and try again." instead of `DATABASE_ERROR`; its whole transaction (batch, save or operation) is rolled back. Listing the code in `db-error-passthrough` does not change the answer, and a batch no longer replays a victim's rows one by one. gRPC answers `ABORTED` and pgwire `40P01` with the same sentence. A serialization failure (`40001`) or lock-wait timeout is not matched, and `sync` no longer reruns a PostgreSQL serialization failure as if it were a deadlock. **Parent-first locking (locking a document before its lines) is not in this release:** two saves of one document can still deadlock, and one is refused this way. See [A save chosen as a deadlock victim](https://standardbeagle.github.io/BifrostQL/guides/mutations/#a-save-chosen-as-a-deadlock-victim).
- **Authorization: `write-scope-message` says whose rows the caller may write.** A table's sentence answers a write refused only because its row is outside the caller's `policy-write-scope` or `auto-filter`, in place of "The write is outside the caller's write scope." / "… auto-filter scope.", with the same `ACCESS_DENIED`, on single writes, `<table>_batch`, `save`, server operations and the adapters (gRPC keeps its generic denial). A table without the key and every other refusal keep their sentence; which writes are refused does not change. Model load refuses an empty sentence and one on a table with neither scope; a profile may reword it. See [Say whose rows the caller may write](https://standardbeagle.github.io/BifrostQL/guides/authorization/#say-whose-rows-the-caller-may-write).
- **`auto-filter`: an `insert-only` alternative admits a row created under a parent made in the same save.** `auto-filter: project_id:report_project_ids | insert-only created_by:person_id` lets an insert past the sign-in claim on its creator, and the table's `policy-write-scope`, checked in the save's transaction, judges the parent it names, so a `save` can create a project and its fees together. Rows a write scope reads as membership are inserted before the rows beside them that it judges, so the save may hold the project's manager row too. Reads, updates and deletes use only the other alternatives. **It needs a `policy-write-scope`:** model load refuses `insert-only` on a table without one, and a value whose every alternative is `insert-only`. Its claims are still required. See [Insert-only alternatives](https://standardbeagle.github.io/BifrostQL/guides/modules/#insert-only-alternatives-insert-only).
- **`@bifrostql/react`: a column drawn with no heading has a name in words.** `ColumnConfig.headerLabel` is the visually hidden heading of a column with `header: ''`, which a screen reader announced by its field path (`project_budget_status.percent_used`). Without it the field is used, as before.
- **`@bifrostql/react`: column visibility the page controls.** `BifrostTable` and `useBifrostTable` take `visibleColumns` and `onVisibleColumnsChange`: a column the list does not name is not drawn and what only it reads is not selected, unless a client-side sort, filter, grouping or aggregate reads it; its sort and filter are kept. `renderToolbar` receives `visibleColumns` and `setVisibleColumns`, so a page's own columns menu and stored choice drive the table. Code that builds a `TableToolbarActions` or `ColumnManagementState` itself must add the new members.

### Security

- **A signed-in caller with the admin role no longer reads a `link-read` object its own policy lines do not open (X-26).** A link object (`link-read`, usually a tenantless view of every account's sent documents) with no `policy-actions` of its own was refused to signed-in callers, but the `policy-admin-role` took the empty-actions admin bypass through it whenever the object carried any policy: under `:root { policy-default: deny }` every such object does, so an Administrator of one account read every account's link rows. A link object now never takes that bypass. With no policy lines, or lines that list no actions (column denies only), it is refused to every signed-in caller, the admin role included, with or without `policy-default: deny`, on reads (GraphQL, aggregates, file downloads, history and every surface that asks the policy evaluator) and writes alike. A `policy-actions` that lists `read` still opens it to the grants it names, and the admin bypass covers that bracket as on any table. The read is decided at the shared read funnel, so a profile that composes no policy module refuses it too. The anonymous link caller is unchanged: it reads its one row by its token. **Migration:** a host whose staff read a link object through the admin role adds `policy-actions: read[<grant>]` to it; the interim allow-list (`policy-actions: delete[...]`, listing no `read`) is no longer needed.
- **A write to a `link-read` object is refused whatever transformer chain the host composed.** The refusal of a write that the object's own policy lines do not open lived only in the policy mutation transformer, which `BifrostQL.Server` always registers. A Core-only host with a custom or empty write chain therefore let any caller write a writable link table or updatable view. `MutationTransformersWrap` now judges a link object with the policy transformer's own rule when that transformer is absent, and answers `ACCESS_DENIED`.
- **Auth off: `<table>Aggregate` and `<table>Pivot` of a `link-read` object are refused to the link caller.** Both built their query as a plain read, so the read funnel's refusal of an aggregate did not fire. With `DisableAuth`, an anonymous caller ran an aggregate or pivot over a link object's rows by a token, without the exact, constant-time value check, so a case variant of the token on a case-insensitive column counted the row. Both are now aggregate-shaped reads and answer `This request is not permitted without sign-in.` With auth on, the login gate already refused them.

### Fixed

- **`save` and `sync` write no row under a parent an approval gate held back.** A new row nested under a new parent whose insert went to the approval queue was committed with no parent, with a sibling parent's key, with the foreign key the caller wrote, or under the key the caller gave the new parent. The tree is now refused and rolls back whole; a nested row whose own table is gated is still queued beside its parent. A foreign key the caller writes into a row nested under a new parent is ignored: the nesting decides its parent.
- **PostgreSQL: a pattern filter on a `citext` column is case-insensitive again (X-22).** `_contains`, `_ncontains`, `_starts_with` and `_ends_with` on a `citext` column compared the column's text (`format('%s', col) LIKE …`), so "desig" no longer found "Designer" from v0.4.44 on. A `citext` column, which reaches a filter by its catalog type (`"public"."citext"`), is now compared as the column does, uncast, like every other character type; a timestamp, uuid or enum is still matched as its text (UI-009). `_eq` and `_icontains` were not affected.
- **PostgreSQL: a pattern filter on a user type named like another engine's text type is matched as its text again.** The X-22 fix left a column uncast whenever its catalog name (`"public"."clob"`, `"public"."sysname"`, `"public"."nvarchar"`) or an escaped `"".""` in it read as a character type on any engine, so `_contains` on such an enum failed with `operator does not exist: … ~~ text`. Only PostgreSQL's own character types (by bare name) and `citext` (by its exact quoted catalog name, `""` escapes read) compare uncast.

## 0.4.50 — 2026-12-12 (whole-database search, exact wide numbers, desktop UI review fixes)

Tag `v0.4.50` · NuGet `0.4.1000`. Carries v0.4.48 and v0.4.49, whose publishes did not run (release tests failed).

### Added

- **Desktop UI: search the whole database (Ctrl+K).** A **Search** button in the top bar (<kbd>Ctrl</kbd>+<kbd>K</kbd>) finds tables, views, columns, indexes, keys and constraints, procedures, functions, triggers, sequences and user types by name, definition or comment, and, on a database of up to 500 MB (as the Performance pane's Space view measures it), the row data too. The box takes operators (`table:`, `view:`, `column:`, `index:`, `fk:`, `constraint:`, `proc:`, `function:`, `trigger:`, `sequence:`, `content:`, `kind:`, `schema:`, `in:<table>`, `type:<family>`, `match:`), `"phrases"`, `-exclusions`, `OR` and `prefix*`; an **Advanced** form edits the same query, and facets count every match by kind, schema, table and data type. Over the size limit the results say why row data was skipped, and `in:<table>` still searches that table's rows. Rows are read with the words as parameters only, at most 10 per table in key order and 200 in all, within 10 seconds; **Open row** opens the exact row by its whole key. On SQL Server, PostgreSQL, MySQL and SQLite. The Performance pane's **Find column** now opens this search with `kind:column`. See [Database Search](/BifrostQL/guides/workbench/search/).
- **Pivot: the payload names its NULL column.** `<table>Pivot` returns `nullColumn` beside `columns`: the label (`"_null_"`) that stands for SQL NULL when a NULL pivot value is in scope, else `null`. A text value `"_null_"` was indistinguishable from NULL by its label alone. The field is additive; a client that ignores it is unchanged.
- **`_dbSchema` columns publish `lengthUnit`: what `maxLength` and `minLength` count.** `codePoints` on MySQL, PostgreSQL and SQLite (characters), `utf16CodeUnits` on SQL Server `nchar`/`nvarchar` and on `char`/`varchar` with a single-byte code page (an emoji counts two), `utf8Bytes` on SQL Server `char`/`varchar` under a `_UTF8` collation. `@bifrostql/react` selects it in `COLUMN_RULE_FIELDS` and exports `textLength(text, unit)`, which counts a value the same way, and `integerRange(paramType)`, the whole numbers an `Int`, `Short`, `Byte` or `BigInt` accepts. `@bifrostql/types`' `DbSchemaColumn` has the field.

### Fixed

- **Data tools: a `bigint` key past 2^53 reaches the client exactly.** The bridge sent a `long` value as a JSON number, which JavaScript rounds past 2^53, so **Open rows** on an orphan whose key was `9007199254740993` filtered the grid on `9007199254740992`. Such a value is now sent as its decimal text.
- **An exact number wider than .NET `decimal` reads exactly instead of failing the read.** A PostgreSQL `numeric` past 28–29 significant digits (`1234567890123456789012345678901234.5`), a SQL Server `decimal(38,0)` holding 10^37 or a MySQL `decimal(65,0)` made the provider throw while reading the row, so `_rawQuery`, a table query selecting the column, the desktop SQL console and the query builder's Run all failed (`Numeric value does not fit in a System.Decimal`, `Conversion overflows.`). The value now comes back as its exact decimal text with the column's scale: the `Decimal` scalar writes `"10000000000000000000000000000000000000"`, the bridge sends the same text, and `_rawQuery` returns it as a JSON string. A value a decimal holds reads as before. A PostgreSQL `numeric` `NaN` or infinity reads as `"NaN"`, `"Infinity"` or `"-Infinity"` in `_rawQuery` and the bridge.
- **A profile's model is never served from the rules it replaced (A-25).** `ProfileModelCache` memoized each profile's model by name only, so a model built from a profile the registry no longer held could outlive the rebind: a request that read the profile just before the desktop's **Apply** installed the old model after Apply's reset, and a schema reload in flight across an Apply swapped in a cache prebuilt from the old rules. Every request after that, the Assistant's readiness check included, was answered from the old rules (for A-25: "no chat tables" for a profile whose new chat rules validated) until the next reconnect. A memoized model now serves only while the registry holds the very profile instance it was built from; `BifrostProfileRegistry.ReplaceAll` or `Add` takes effect on the next request with no `Reset`, on every surface that reads profile models (GraphQL, the intent executors, chat, MCP and the adapters).
- **Desktop UI: NULL, the empty string and marker-like text stay apart in Charts, Pivot, Reports and dashboard slicers (A-09, A-10, A-11).** Every analysis pane names, identifies and drills a group through one rule: NULL reads **(null)**, the empty string **(empty)**, and a text that reads like either (or like `NULL`, `(blank)` or only spaces) is quoted, such as **'NULL'**. A pivot's NULL and empty row keys were two nameless rows, and its NULL column read `_null_` and drilled to rows holding that text; a chart's empty category drew a blank tick and its **Show rows** opened every row of the table; a text `(null)` category drilled to the NULL rows; a report's NULL and empty groups shared one subtotal. **Show rows** names say "no value (NULL)", "empty string" and "the text 'NULL'". The Pivot pane's empty column, which read "(empty string)", now reads "(empty)", as the other panes do.
- **Data grid: equality with the empty string is a filter.** A column filter `_eq ""` (or `_neq ""`) on a text column, which a chart or pivot drill on the empty group sends in the `cf` link, was dropped as an unset bound, so the grid showed every row. It now filters to the rows that hold the empty string. An empty bound on any other operator or a non-text column is still ignored.
- **Desktop UI: an unsaved dashboard, chart, pivot or report is not dropped silently (A-20).** **New dashboard**, opening a saved dashboard, **New chart**, **Open saved chart**, **Open saved pivot**, a chart or pivot handed in by the Assistant, **New report** and picking a saved report asked nothing and replaced a design with unsaved changes. They now ask "Discard unsaved changes?" first, and Cancel keeps the work. The unsaved design is also listed when Disconnect asks about unsaved work. A slicer's chosen value is not counted as a change.
- **Desktop UI: the Dashboards and Reports editors fit a narrow window (A-22, A-23).** Below 640 px the saved list sits above the editor instead of beside it, so the dashboard Name field and the report Table and Group by selectors no longer run past a 375 px window behind a sideways scrollbar. Long saved names wrap.
- **A MySQL or PostgreSQL `VARCHAR(10)` no longer refuses ten characters that take more than ten UTF-16 units (A-14).** Server validation, the server-rendered form validator, `validateRow`/`validateField` and the editor's character counter all counted UTF-16 code units, so `TooLong🌻🌻🌻` showed `13/10` and was refused with `must be at most 10 characters.` although the column stores it. Each now counts in the column's `lengthUnit`. The HTML form builder and the editor's inputs leave out a `maxlength` the browser would count wrongly (a code-point column) and a `minlength` likewise (a UTF-8 byte column); validation still enforces both. A client that omits `lengthUnit` counts UTF-16 units, as before.
- **Editor: Go to record checks a key against its column's range (A-19).** Term `99999` on a `SMALLINT` key showed `Could not look the row up: Variable '$pk_term' is invalid. Unable to convert '99999' to 'Short'`. The dialog now says `Term must be between -32768 and 32767.` beside Term, without a lookup, for every integer key (`Byte`, `Short`, `Int`, `BigInt`). A lookup the server refuses never shows the server's text: a refused key variable is put on its column, anything else reads `Could not look the row up: the server refused the request.` A grid column filter past its column's range is refused the same way (`The filter on column 'term' can't be applied: 99999 is outside the column's range (-32768 to 32767).`) instead of failing the grid query.
- **Editor: Escape out of the content viewer's full screen keeps focus in the viewer (A-07).** Full screen swapped the side panel for a second dialog, so Escape returned focus to a button that had gone and it fell to the page behind. The panel is now one dialog in both sizes: Escape (or a click outside) in full screen shrinks it and puts focus on **Full screen**, and the next Escape closes it and returns focus to the cell's opener. The same holds for text, image, PDF and hex views. **Close** in full screen now closes the panel (it only left full screen), and a panel reopens at its normal size.
- **SQL console: big integers, decimals and non-finite floats show and export exactly (A-01, A-03, A-13).** `9007199254740993` showed and exported as `…992`, and a MySQL `decimal(18,2)` `1234567890123456.78` as `…456.80` (CSV `…456.8`): the webview parsed the bridge's JSON numbers as doubles. A PostgreSQL `'NaN'::float8` or `'infinity'::float8` failed the whole statement with `Bridge request "exec-sql" failed`, because the bridge's serializer refused the value; both bridge transports now write the `WireJson` spellings. CSV keeps `-Infinity` as written (it got a formula-guard apostrophe).
- **SQL console: Export JSON keeps every column of a repeated name (A-02).** `select 1 as n, 2 as n` exported `{"n": 2}`; a later column with a name already used is keyed `n_2`, `n_3`, … (the first suffix no other column uses), and the shared `buildJson` does the same for every export.
- **SQL console and query builder: a result with columns and no rows exports (A-16).** Export CSV writes the header row and Export JSON `[]`; both were disabled.
- **SQL console: each result block's export buttons say which statement they export (A-18).** With two statements, every button was named "Export CSV"; they read **Export CSV, Statement 2**, and the results region **Statement 2 results, 1 row**.
- **SQL console: History shows the end of a long statement (A-21).** Options kept the first 79 characters, so statements that differ only at the end read the same; a long one now shows its start and its end around an ellipsis, with the whole statement as its title.
- **SQL console: counts read "1 row" (A-24).** Every summary read "1 row(s)"; summaries, affected counts and the "later statements were not run" notice now use the singular for one.
- **Desktop UI: a schema reload reaches every pane already open.** After **Reload schema** (or DDL in the SQL pane followed by one), the Data editor showed the new tables, but the Query builder, ER diagram, Charts, Pivot, Reports, Dashboards, the Form builder, the Assistant and the Performance pane's table pickers kept the tables they read when first opened, until a browser refresh. Each now reads the schema again on every reload, in place: an unsaved chart, pivot or query design is kept, and a query design that referenced a missing column stops being flagged once the column is back.
- **Desktop UI: the Metadata pane fits a narrow window.** At 375 px the profiles list and "What the assistant sees" kept their widths beside the editor, so a new profile's name, tabs and rules had no room at all. Below 1024 px "What the assistant sees" moves under the editor; below 640 px the profiles list moves above it and the pane scrolls as one column.
- **Desktop UI: the Assistant says which chat prerequisite is unresolved.** "*Profile* has no chat tables" listed the general setup checklist whatever was wrong. It now lists what the server found for that profile: the profile is not applied, its schema does not build (with the validator's own words, as the Metadata pane's Validate shows them), there is no conversations or no messages table, or a chat rule names a table the database does not have (in the Metadata pane's own "matches nothing" words). The general checklist is folded under them. `/api/health` carries the list as `chatProblems`, next to `chat`.
- **Desktop UI: the Assistant's grid cards keep NULL, the empty string and marker-like text apart.** A grid card printed an empty-string cell as a blank and the text `NULL` as if it were the marker. They now read **(null)**, **(empty)** and `'NULL'`, as in Charts, Pivot and Reports.
- **Desktop UI: the query builder and form builder fit a 375 px window.** The query builder's **Add** buttons and the form builder's field order arrows sat past the pane's right edge, beside a fixed-width table list or field editor, where no pointer could reach them. Below 640 px (the width at which the pane buttons become one select) a pane's side-by-side columns now stack: the table list above the design canvas, the field editor above the preview.
- **Desktop UI: a number box refuses what it cannot use instead of replacing it.** The query builder's **Row limit** turned `0` into no limit, so **Run** widened the query to the server's cap, and rounded `1.5` down to 1; the ER diagram's **N-hop** box took `-1` and hid every neighbour of the chosen table. Each whole-number box (also the SSH port and the DBA recording thresholds) now says what it accepts (`Row limit must be a whole number of at least 1, or blank.`) and keeps its last valid value, which it shows again when you leave the box.
- **Desktop UI: the saved-query list and the query plan's operator detail fit a 375 px window.** The Query builder's saved-query list kept 200 px beside the builder, and an explained plan's "Selected operator" panel kept 300 px beside the graph, leaving the plan about 40 px. Below 640 px each now goes above or under its neighbour, like the other panes' side columns.
- **Desktop UI: the chart Top N and Target boxes, and the PostgreSQL and MySQL Port box, refuse what they cannot use.** Top N turned `0`, `2.5` or `500` into "All" and dropped the chart's cap; Target turned unreadable text into no target; Port turned a cleared box into `0` and accepted `5432.5`. Each now says what it accepts (`Top must be a whole number from 1 to 100, or blank.`, `Target must be a number, or blank.`) and keeps its last valid value.
- **Desktop UI: counts read "1 outlier", not "1 outliers".** The Data issues profile, the plan view's estimated rows, the query builder's row count (`row(s)`), and the DBA pane's statement, session, page and object counts are worded singular or plural through one formatter.
- **Desktop UI: the Performance pane's Top queries list is in the order of the numbers it shows.** On a busy MySQL server the list could read executions `…, 11, 11, 11, 12, 9, …`: `performance_schema.events_statements_summary_by_digest` is live, and MySQL sorts it by key and row position and then re-reads each row, so a statement that ran in between showed a newer count than the one it was ranked by. The rows the server picks for the cap are kept, and the list is now ordered by the value each row shows for the chosen sort (the per-execution average when **Per execution** is on), ties in the server's order. SQL Server and PostgreSQL lists go through the same step.
- **Protocol cursors and page tokens accept only the exact text the server issued.** gRPC, OData, S3, RESP and MCP continuation tokens and LDAP page cookies decoded their base64url parts with a decoder that ignores a final character's unused bits, so several texts decoded to the same token. Each now has exactly one accepted spelling; any other is refused like a tampered token. Tokens the server issued are unaffected.

### Changed

- **Desktop UI SQL console and query builder: exact numbers arrive as text.** The bridge results (`exec-sql`, `build-and-exec`) now send every `decimal`/`numeric`/`money` cell, and any integer past ±(2^53 − 1) (a `bigint`, an unsigned `bigint`), as its exact decimal text, the way the GraphQL `BigInt` and `Decimal` scalars write them. A NaN or infinity in a float column is sent as `"NaN"`, `"Infinity"` or `"-Infinity"`. The console's **Export JSON** therefore writes those cells as JSON strings (`"1234567890123456.78"`) where it wrote a rounded number, and a script reading `/_bridge/exec-sql` (the E2E helper `sqlRows`) sees the same strings. Integers a double holds exactly stay JSON numbers.

## 0.4.47 — 2026-12-11 (connector token refresh and cache security fixes)

Tag `v0.4.47` · NuGet `0.4.989`.

### Fixed

- **The HTTP sink never stores a refreshed token on a connection that was disconnected or connected again during the refresh.** An OAuth refresh wrote the new tokens to the row by its id alone. A disconnect that landed while the provider answered (it revokes the old refresh token and clears every secret) was overwritten, leaving a live, never-revoked token on a `disconnected` row that later events went on using as that person; a reconnect in that window had its new account's tokens replaced by the old one's. The write is now made only while the row still holds the refresh token the refresh started from. Otherwise the new token is discarded and the request goes out with the token the row holds now, or, after a disconnect, is not sent (401 to the result function). Two deliveries refreshing the same connection at once now share the token the first one stored. The token discarded on a lost race is not revoked at the provider (the sink has no revoke endpoint); it lapses at its expiry.
- **A client-credentials token cached for a connection is not reused once its credentials are gone.** The sink served a cached token for up to its lifetime after a disconnect cleared the connection's `api_key`/`api_secret`, and after a reconnect with other credentials. The credentials are now read before the cache, and the cache is keyed by a digest of them.

## 0.4.46 — 2026-12-11 (citext[] and enum-array writes, native enums, desktop UI bug hunt, acronym labels)

Tag `v0.4.46` · NuGet 0.4.982.

### Breaking

- **`@bifrostql/react`: `humanizeName`, `humanizeColumnName` and `humanizeTableName` spell acronyms and split digits.** Every label derived from a database name changes: `CustomerID` and `customer_id` read **Customer ID** (was "Customer Id"), `external_guid` **External GUID**, `api_url` **API URL**, `client_ipv4` **Client IPv4**, `Wide001` **Wide 001**, `IDs` **IDs**. The list covers ID, GUID, UUID, URL, URI, IP, IPv4, IPv6, API, HTML, XML, JSON, SQL, HTTP(S), PDF, CSV, UTC, ISBN, SKU, SSN, VAT, ISO, UI, PK, FK, SSL, TLS, DNS, GPS, MIME, QR, UPC, EAN and IBAN; an all-capitals run inside a mixed-case name stays as written. A `v`/`vw` view prefix is dropped like `tbl`: `vOpenOrders` reads **Open Orders** (was "V Open Orders"). Grid headers, the quick-search placeholder, forms, filter chips, the Form builder, Pivot and chart axes, the Assistant and dashboard tiles all change with it. A test or a saved layout that matched the old text needs the new one; a `label` set in metadata is unchanged. The server follows the same rule: a constraint refusal reads "Customer ID must match an existing Customers record.", and the HTML form builder and list/detail views label `DepartmentId` **Department ID** and `first_name` **First Name** (they had their own splitter: "Department Id", "First name").
- **`_dbSchema` `isReadOnly` is no longer true for every primary-key column.** It is true for identity, computed and auto-populated columns, as before, and no longer for a natural key (`Course.CourseCode`, `SalesOrder.OrderId` with no identity): those take a value on insert. A client that hid key inputs by `isReadOnly` now shows them on insert; to keep a key out of an update form, test `isPrimaryKey` too, as the shipped editor does.

### Added

- **Desktop UI: Reload schema.** The schema is read once per connect, so a table made in the SQL pane stayed out of every other pane until a reconnect. The SQL pane now offers **Reload schema** after a `CREATE`, `ALTER`, `DROP` or `RENAME` runs, and keeps the button in its toolbar; the Metadata pane has one too. A reload reads the database again without reconnecting, rebinds the profiles and reports the table count; one that fails says why in the pane that asked. The Assistant's **Check again** on a profile with no chat tables now reloads the schema first, so chat tables made in the SQL pane are found. Every pane that listens for `bifrost:schema-reloaded` reads the new schema.
- **PostgreSQL and MySQL: native enum columns publish their values.** A PostgreSQL enum type's labels (from `pg_enum`, in declared order) and a MySQL `ENUM(...)` column's members (from `COLUMN_TYPE`) are now the column's `enumValues` in `_dbSchema`, so the editor's form offers a select instead of a text box, and `enum-labels` can label them. Server validation refuses a value outside them with `<field> must be one of: ...` and code `INVALID_VALUE`, the code the database's own refusal carried, before the write reaches the database; the list compares exactly, so MySQL no longer stores `BUY` as `buy`. An `enum-values` rule on the column still wins and keeps a rule's code. MySQL `SET` columns are not offered as a select.
- **PostgreSQL: materialized views are in the schema.** information_schema lists none, so a materialized view was missing from every pane and from GraphQL. They are now read from `pg_class`/`pg_attribute` under the same privilege rule as tables, and are offered read-only (`allowedActions: [read]`).
- **Desktop UI: the Query builder's table list has a search box.** It narrows the list by the label shown or by the database name. It is drawn like the other pane controls, with the theme's border.
- **Desktop UI: end a blocking session from the Monitor.** The Sessions and Blocking chain tiles offer **End session** on each session, and **Cancel statement** where the engine can stop a statement without ending its session (PostgreSQL and MySQL; SQL Server has no such statement). Each opens the usual preview first: the one statement it runs (`KILL 53`, `SELECT pg_terminate_backend(4242)`, `KILL QUERY 17`), who the session belongs to, and what ending it does. It runs only after you confirm. bifrostui's own sessions and the server's system sessions are refused, at preview and again at apply. A login without the right is told which permission it needs (SQL Server `ALTER ANY CONNECTION`, PostgreSQL `pg_signal_backend`, MySQL `CONNECTION_ADMIN`). The Recording tab's saved recordings can now be renamed and deleted (after a confirmation), and a second recording under a name already taken is refused.
- **`@bifrostql/react`: `tableLabels` and `tableLabel`.** The display labels for a list of tables, made unique where two schemas hold the same name: `dbo.Customer` and `sales.Customer` read **Customer (dbo)** and **Customer (sales)**, and every other table keeps its plain label. The desktop UI's sidebar, Query builder, Form builder, Charts, Pivot, Dashboards and Reports pickers use it, so `sales.Customer` is reachable from the sidebar again.

### Fixed

- **A PostgreSQL array of an extension type, an enum or a domain is written through `/graphql`.** A `citext[]` column (or `"Order Side"[]`, or any array whose element is not a built-in scalar) takes its array literal as a `String` (`"{A@x,b@x}"`) on insert, update and filter: the parameter is cast to the column's own array type as the catalog names it (`udt_schema`/`udt_name`, `"public"."_citext"`). Before, only nine built-in element types were cast and any other array bound as `text`, which PostgreSQL refuses for the column (42804), so the write failed with `DATABASE_ERROR`; an owner login cannot add the missing cast itself. A filter on a `citext[]` column compares case-insensitively, as the column does. See [Type mapping](https://standardbeagle.github.io/BifrostQL/reference/dialects/#type-mapping-specifics).
- **Metadata validation refuses a selector that matches nothing.** The Metadata pane's **Validate** (and **Save**) reported `The profile is valid.` for `main.no_such_table { tenant-filter: tenant_id }` and `main.orders.no_such_col { ... }`, and the runtime then dropped the rule without a word: a typo in a tenant or soft-delete rule left the rows unscoped. Each selector is now matched against the connected database by the runtime's own matching (`MetadataLoader.UnmatchedSelectors`), and one that matches no table or column, a one-part selector other than `:root` or `*`, or a four-part selector is refused with `Selector '<selector>' matches nothing: ...`. `bifrost config-validate --connection-string` refuses the same selectors, in the base rules and in each profile.
- **Desktop UI: a Quick Start database reopened by its path keeps its profiles and saved objects.** Quick Start filed a database's profiles, charts, dashboards, reports and saved queries under its schema, while Connect SQLite, a recent connection or the command line opened the same file under its path, without the schema's bundled profiles: one `.db` had two profile files. A quickstart file is now recognized by its path wherever it is opened. Profiles saved under the path are merged into the quickstart's file on the next connect (a profile of the same name in the quickstart's file wins, and the old file is kept as `<file>.migrated`); saved objects under the path are listed and move to the quickstart's partition on their next save.
- **Desktop UI in a browser: connecting to a database server says up front that it needs the desktop app.** The form took every field and then failed with `Native bridge unavailable...`. The desktop app asks for a server's password in its own window so it never crosses HTTP, and a browser tab has none: the form now says so before anything is typed, names `bifrostui vault add` and **Saved Servers**, and offers no Connect. SQLite still connects from a browser.
- **Desktop UI: two profiles can no longer share a label.** The profile picker lists profiles by label, so two with the same label (or a profile labelled `Database (raw)`) could not be told apart. **Validate** and **Save** refuse a label another profile of the database shows (case-insensitive, an unlabelled profile showing its name), and a copy of a bundled profile is labelled `<label> (copy)`.
- **Desktop UI: the Performance pane and the ER diagram.**
  - The index advisor no longer counts one saving twice. Two indexes that serve the same statements become one suggestion. A missing-index entry from SQL Server's DMVs that seeks what a statement already seeks folds into that statement's suggestion. On PostgreSQL the heading and the sentence under it now give the same reason.
  - The Monitor's waits tile shows a wait while it is happening (**N waiting now**), not only after it ends. On SQL Server and MySQL a blocked session's lock wait leads the tile.
  - A table's definition, in the Explorer and in the editor's **Copy DDL**, is read from the database catalog. It now includes defaults with their constraint names, identity, computed columns, the primary key's name and `CLUSTERED`, unique and check constraints, every index, the foreign keys and PostgreSQL's `PARTITION BY`. When the catalog cannot answer, the model's sketch says what it leaves out, and a column the reader could not type is marked as unknown instead of `sql_variant`.
  - A PostgreSQL partitioned table's detail now sums its partitions, as the tree does. It showed 0 B and 0 rows.
  - The Explorer no longer shows the previous node's definition or properties after you select another node.
  - In View diff and Find duplicates, SQL NULL shows as an italic *NULL*, apart from the text `'NULL'`. Long values wrap at three lines, with the full value on hover.
  - Find duplicates on a column the engine cannot compare (SQL Server `xml`, PostgreSQL `json`) says so, and the column chooser disables those columns. On PostgreSQL this was reported as a missing extension.
  - Changing the table in Find duplicates or Profile clears the old result.
  - Profile keeps the range of a float column near the type's limit and drops only the mean that overflowed. The "placeholder dates" count is labelled *on or before 1970-01-01*. Counts read "1 row holds 1 value", not "1 rows hold 1 values".
  - View diff no longer marks a column as renamed when its API name differs only in case.
  - The Queries detail names the database of an ad hoc statement on SQL Server, as the list does.
  - Sizes are labelled the same on every tab (KiB, MiB: they are binary multiples). Timestamps are written one way on every tab (`2026-12-10 15:28`, in your time), including the advisor's "since the server started" note. The I/O tile's first column is headed by what its rows name: **Backend · Object · Context** on PostgreSQL, not **File**.
  - The Sessions tile's counters no longer overlap. The Monitor's and Flows' toolbar buttons are styled like the rest of the pane.
  - Index health: text columns wrap and **Maintenance** stays in view, so the table fits the pane. Both indexes of a duplicate pair are badged (**duplicate** and **duplicate (keep)**). The scatter plot no longer cuts off its largest bubble, and its axes tick at 1 KiB, 1 MiB, 10, 100.
  - The plan dialog opens centred. A long plan opens at a readable size at the root's end instead of shrunk to fit. An `INSERT`'s target is listed under *Tables and indexes it writes*.
  - The ER diagram fits its view to the tables a filter, hop count or schema cluster leaves, not only to the first layout.
- **Desktop UI: editing a record sends only the fields that changed.** A record form, a bulk edit, a staged inline edit and the content panel each sent every column of the row, so a value the read could not carry exactly went back changed. A Postgres `'null'::jsonb` or MySQL `CAST('null' AS JSON)` reads as null, and saving a change to another field wrote SQL NULL over it. Each now sends the key and the fields edited, and nothing when nothing changed. The grid tells a JSON `null` from SQL NULL (it shows `null`, not **NULL**), and a NULL large binary reads **NULL** instead of **content**.
- **Desktop UI: a natural primary key can be entered on Add, and an edit names the row by its key.** Add on a table whose key is not an identity (`Course`, `SalesOrder`, `Enrollment`) left out the key fields, so the insert always failed with "No value provided for a non-null variable". The form now asks for every key column on Add. An edit shows the key values read-only and is titled **Enrollment: Course Code BIO101, Year 2026** rather than `BIO101::2026`.
- **Desktop UI: real dates are shown as they are.** A stored `0001-01-01` or `1970-01-01` read **unset** in the grid and as an empty field in the form. They show as the dates they are. A SQL Server `date`, a `datetimeoffset` and a Postgres `timestamptz` get a date picker in the form, not a text box.
- **Desktop UI: a NULL or empty binary never opens as text.** The content panel called a NULL or zero-byte `varbinary`/`bytea`/`blob` "Text 0 chars" and offered Edit; typing and saving stored the text as UTF-16 bytes. It is Binary, says **NULL** or **Empty (0 bytes)**, and has no Edit. The panel names the row it shows and the grid marks that row while the panel is open, a download is named by the row's file name (`invoice.pdf`) or its label rather than `content.pdf`, and a SQL Server `rowversion` reads `0x00000000000007D9` instead of base64.
- **Desktop UI: a bad GUID or IP address is refused with the field named.** A value that is not a GUID in a `uniqueidentifier`/`uuid` column, or not an address in an `inet`/`cidr` column, came back as "A database error occurred". The server's schema-derived validation now refuses it as "external_guid must be a valid GUID (for example …)", naming the field, and the editor says the same before sending. A PostgreSQL `uuid` column also takes every spelling PostgreSQL reads, such as `aaaa-aaaa-aaaa-aaaa-aaaa-aaaa-aaaa-aaaa`.
- **Desktop UI: column filters offer "Is not null".** Text, number, date and Boolean filters had **Is null** only.
- **Desktop UI: sorting is offered only where the database can sort.** The sort arrow on a large binary, long text or JSON column did nothing and dropped the sort the grid had; those columns have no arrow.
- **Desktop UI: a table with no primary key takes new rows, and says why its rows are read-only.** Add was hidden and nothing explained the missing Edit and Delete. Add is offered (an insert needs no key), and the grid says **No primary key: rows can be added here, but not edited or deleted**.
- **Desktop UI: the Data pane's quick search and start page.** The search hint ("Type a value to search …") now floats under the search box instead of pushing Home, Add and the grid down. The Data pane showed nothing at all before a table was picked when the address had a query string (`/?…`); it shows the start page. A stale "is required." message under a form field clears as soon as the field is edited.
- **Desktop UI: names shared by two schemas are told apart.** The sidebar listed `dbo.Customer` and `sales.Customer` as one **Customer**, so one was unreachable; the Metadata pane listed two identical rows whose checkboxes had the same name. Each now carries its schema where the names collide.
- **Desktop UI: the ER diagram, Form builder and Data issues tell same-named tables apart too.** The ER diagram's table boxes and **Table** list showed `dbo.Customer` and `sales.Customer` as two identical **Customer** entries, and a many-to-many edge named its junction by its GraphQL name; a generated form's subforms for `dbo.Note` and `sales.Note` both read **Note**; an orphan in Data issues said "no matching Products row" without saying which. Each now uses the same label rule as the sidebar: **Customer (dbo)**, **Customer (sales)**.
- **Desktop UI: Data issues tells SQL NULL from the text 'NULL'.** The orphan values, a profile's min … max line and its top values showed a SQL NULL and a stored text `NULL` alike, as View diff's tooltip did for a changed cell. A top value that is SQL NULL is now marked as in the grid, and where only text can show it (a sentence, a tooltip, a screen-reader note) the text value is quoted: `'NULL'`.
- **PostgreSQL: an enum column sorts in its declared order.** Sorting on a native enum ordered by label text (`critical`, `high`, `low`, `medium`), not by the type's order (`low`, `medium`, `high`, `critical`), on tables and materialized views alike, while a `_gt` filter compared in the declared order. `inet` and `interval` sorted by their text too (`10.0.0.10` before `10.0.0.2`, `1 day` before `10:00:00`). Each now sorts by its value.
- **PostgreSQL: a bad interval is refused with the field named.** Text that is not an interval in an `interval` column came back as an invalid value with no field named. The server now refuses it as "span must be a valid interval (for example 1 day 02:30:00, 3 hours or P1DT2H30M).", and the editor says the same before sending. Every form PostgreSQL reads passes: `3 hours 20 minutes`, `1 10:00:00`, `1-2`, `@ 2 weeks ago`, `P1DT2H`, `P0001-02-03T04:05:06`.
- **An average of an integer column keeps its fraction on SQL Server.** `AVG` over an `int`, `bigint`, `smallint` or `tinyint` column returned an integer there, so `_avg` read 4 for 4.857 and ranked groups by the truncated value. The SQL Server dialect now averages integer columns as `decimal(38, 10)` (`ISqlDialect.Average`), in grouped and ungrouped `<table>Aggregate`, `orderBy` on an average, `<table>Pivot` with `aggregate: avg` and the per-row `_agg(operation: Avg)`, so the Assistant's tools, the Charts and Pivot panes and dashboard tiles read the exact value. Postgres, MySQL and SQLite already did.
- **`<table>Pivot` refuses to sum or average a text column, by name.** It ran the SQL and failed with the database's conversion error; it now answers "Pivot value 'note' is not a number, so it cannot be summed. Choose a numeric value column, or count, min or max it."
- **The SQL console reports the rows a statement changed on SQLite.** `CREATE` and `DROP TABLE` reported the row count of the last `INSERT` before them ("60 row(s) affected"): SQLite's change counter is not reset by DDL. Raw SQL on SQLite now counts the rows a batch changed (`ISqlDialect.ChangedRowCountSql`), and a statement a driver reports no count for (SQL Server and Postgres DDL, `-1`) reads **Statement completed**.
- **Desktop UI: Sum and Average offer only numeric columns.** The Charts measure picker and the Pivot value picker listed every column, and summing a text column showed the server's "Cannot query field 'status' on type '…_aggregateFields'". They now offer numbers only (Count still takes any column), and a saved chart or dashboard tile that sums text says "Status is not a number, so it can't be summed." The pivot's totals say why there are none for the min or max of a text column.
- **Desktop UI: charts name columns as the grid does.** Legends, axis labels, the data table, the CSV and the Assistant's chart cards read "Sum of Order Total" and head the first column "Status", not "Sum of order_total" and "Category".
- **Desktop UI: the Assistant's ways out.** **Open in Charts** opens the chart under the card's title, not "Untitled chart"; a pivot card has **Open in Pivot**; **Open in Dashboards** after a pin or a save opens that dashboard, not an empty one. **Show rows** shows the measured and grouped columns (it showed the table's first eight), a foreign key by its linked row, and NULL as "(null)", and scrolls into view. The transcript no longer stretches the page and scrolls the header away.
- **Desktop UI: reports print a binary column as its size.** A report on a table with a `varbinary`, `image` or `bytea` column printed its base64 (140 KB for one PNG); it now prints "(binary, 2,048 bytes)", and the report editor no longer offers binary columns. A NULL group reads "(null)" and an empty one "(empty)", not "(blank)", and a subtotal reads "Region: East, Subtotal Sum of Amount: 10".
- **Desktop UI: smaller fixes in the analysis panes.** A dashboard table tile that shows some of its rows says "Showing 25 of 30 rows." The pivot's value headers sit right-aligned over their numbers, and an average of money shows two places, not four. A chart in a hidden pane no longer logs Recharts' "width(0) and height(0)" warning. Below 640 px the pane buttons become one **Editor pane** select instead of a row that ran off the screen.
- **Desktop UI: the Data pane follows a schema reload.** The Data pane read the schema once when it opened, so after **Reload schema** it still showed the old tables and columns. It now reopens on the table you are on, asking first if the grid has unsaved edits.

## 0.4.45 — 2026-12-11 (link reads, inbound hooks, API tokens, provider connections, HTTP sink, state-machine actors, uuid group keys)

Tag `v0.4.45` · NuGet 0.4.974. Tag `v0.4.44` (NuGet 0.4.935, 2026-12-10) shipped without a section of its own: the entries merged before it (among them `@bifrostql/react`'s WCAG 2.2 AA work) first reached NuGet there.

### Added

- **Personal API tokens from a table (`ApiTokens`), read-only callers, and OData by configuration.** A root `ApiTokens: { Table, Prefix }` section turns on opaque, revocable bearer tokens: `POST /auth/api-tokens` (signed-in session only, JSON) mints `<Prefix>` + 43 base62 characters (256 bits), stores only its SHA-256 and returns the token once. `Authorization: Bearer <Prefix>…` is looked up by digest on every call (compared in constant time, nothing cached): a revoked, expired or unknown token, or one whose person the `user-context-function` no longer returns, is 401; otherwise the call runs as that person, with their grants, tenant and audit identity, on `/graphql`, OData, the binary WebSocket and gRPC. A user context with `read_only` true (a read-only token, or a `user-context-function` column) has every mutation, `_batch` and file upload refused with "This token can only read. Make a token that can write." (`TOKEN_READ_ONLY`), at the GraphQL operation and in the write pipeline behind every other front door. A root `OData` section binds `ODataOptions` and `UseBifrostQL` mounts the endpoint; `OData:BasicFromApiTokens` accepts Basic `<email>:<token>`. The token check calls a function that declares `user-context-function-args` with those arguments, read as the call's projection reads them: cookies and headers from the token request, claims from the token caller, which carries only the token scheme's claims (`bifrost:provider` is `api-token`; sign-in claims such as `amr` are NULL), so a selector that would resolve another person is refused with 401. See [API tokens from a table](https://standardbeagle.github.io/BifrostQL/guides/authentication/#api-tokens-from-a-table).
- **Provider connections (`Connectors`): OAuth2 and pasted-credential connect and disconnect flows.** `GET /connect/<provider>/start` makes the account's (or, with `scope=person`, the caller's own) connection row through the write path and redirects to the provider; `GET /connect/<provider>/callback` checks a Data-Protection-sealed `state` bound to the browser, the person and the row, exchanges the code (PKCE optional), writes the tokens into `encrypt`ed, `visibility: hidden` columns and the account id and name, and calls `OnConnectedFunction`; `POST /connect/<provider>/credentials` stores pasted keys the same way and refuses any column the provider does not name; `POST /connect/<id>/disconnect` revokes at the provider (RFC 7009) and clears every secret. Session callers only; an account connection needs `ConnectRequires`. A root `Encryption: { RootKey, KeyDirectory }` section sets up field encryption without code. See [Provider Connections](https://standardbeagle.github.io/BifrostQL/guides/provider-connections/).
- **Postmark email sink: attachments (`Attachments` in the outbox payload).** A payload's `Attachments` array of `{Name, Content (base64), ContentType, ContentID?}` is forwarded to Postmark unchanged, so SQL can email a document it built (an e-invoice's XML). Attachments that are not that shape, carry a `Content` that is not padded base64, or decode to more than 10 MB in total dead-letter the row at once without calling Postmark. See [Postmark email sink](https://standardbeagle.github.io/BifrostQL/guides/cdc-events/#postmark-email-sink).
- **`user-context-function-args`: the user-context function receives a request selector and chosen claims.** List `cookie:<name>`, `header:<name>` and `claim:<type>` entries (`:root { user-context-function-args: cookie:app_account, header:X-App-Account, claim:amr, claim:organization }`) and the function is called with each value as a bound `text` parameter after the user id and the email, in order. A missing value, or one over 256 characters, is `NULL`; a repeated or JSON-array claim arrives joined with spaces (`pwd otp`), a JSON-object claim as its keys (Keycloak's `organization`). Cookies and headers are read only on HTTP front doors: gRPC, MCP, pgwire, RESP and LDAP pass `NULL` for them. The values are untrusted requests the function judges; none becomes a claim by itself. The OIDC login keeps the named claims on its re-issued session cookie. Model load refuses an unknown source kind, the key without `user-context-function`, and, on PostgreSQL, a function whose parameter count (read from `pg_proc`) does not match, naming both counts. See [Passing the request's selector and extra claims](https://standardbeagle.github.io/BifrostQL/guides/authentication/#passing-the-requests-selector-and-extra-claims).
- **HTTP connector sink (`Cdc:Http`, `Connectors`): an outbox row becomes an authenticated HTTP request, and a SQL function applies its outcome.** A row whose `aggregate` starts with `http.` carries `{request_id, connection_id? | provider?, request: {method, path | url, query, headers, body, body_format}, sign?}`. With a `connection_id` the URL is the connection's provider's `BaseUrl` + `path` and the credentials come from the `Connectors:ConnectionsTable` row and the provider by `Auth`: `oauth2` (refreshed once when expired or on a `401`, the new tokens written back encrypted with the columns' `key-ref`), `platform-bearer` (the operator's key plus the account header), `client-credentials` (cached until expiry), `credentials` or `none`; with `provider` alone, an installation-level provider from configuration; with neither, an absolute `https` `url`, never to a private or loopback address (checked at connect, after DNS) and on `AllowedHosts` when set. A path cannot leave its base, an absolute `url` with a connection is refused, redirects are not followed, every request has a timeout (`TimeoutSeconds`, 30), and `sign` adds an HMAC-SHA256 `t=…,v1=…` header. 408, 429, 5xx, timeouts and network failures retry with the dispatcher's back-off, honouring `Retry-After`. On the final outcome `ResultFunction(payload jsonb, status int, headers jsonb, body text)` runs in the transaction that stamps the row, with `bifrost.tenant` set to the row's tenant; a function that raises leaves the row to retry. Logs carry the event id, provider, operation and status, never a credential, header value or body. New in Core: `IOutcomeEventSink`, `EventDelivery` and `EventDeliveryContext`, which let any sink apply its outcome in the dispatcher's transaction. See [HTTP connector sink](https://standardbeagle.github.io/BifrostQL/guides/cdc-events/#http-connector-sink).
- **`outbox-wake-channel`: the outbox dispatcher drains a row as soon as it commits.** Name a PostgreSQL channel and notify it from a trigger on the outbox; the dispatcher listens on its own connection and ends its 5-second idle wait on each notification (never a back-off after a failure). See [Waking the dispatcher on commit](https://standardbeagle.github.io/BifrostQL/guides/cdc-events/#waking-the-dispatcher-on-commit).
- **Inbound hooks: provider webhooks into an inbox table, and SQL functions that answer links, chat commands and the app (`Hooks`).** A root `Hooks` section mounts `/hooks/<name>[/<key>]`, by configuration only. A route admits `anonymous` callers (rate limited per client IP, default 60 a minute), the signed-in `session` (projected as GraphQL projects it, user-context function included; a cookie call from another site is refused) or `basic` credentials (constant-time), and may check a `hmac-sha256`, `timestamped-hmac-sha256` (`t=<unix>,v1=<hex>`, as Stripe) or `slack-v0` signature over the raw body, in constant time, with a comma-separated secret list for rotation and a 300 s timestamp tolerance against replay. The `inbox` handler stores the call in `Hooks:Inbox:Table` and answers 200, once per `(source, delivery_id)`. The `function` handler calls `fn(key text, headers jsonb, body text, caller jsonb) → jsonb` as the system and answers with its `{status, content_type, body, headers}` (a `303` with `Location` serves a plain form post), or waits for `pg_notify('bifrost_await', <key>)` (one shared `LISTEN` connection, never a poll) and answers with `<fn>_resume(key, {timed_out})`. Every hook transaction sets `bifrost.hook` to the route name for triggers. A body over `MaxBodyBytes` is 413, a refused call stores and calls nothing, a function's exception is a 500 with no SQL text, and no log line carries a body, header value or secret. Hook routes are excluded from the login gate and the SPA fallback (`BifrostSpaOptions.ExcludedPathPrefixes` now includes `/hooks`). PostgreSQL only. `IDbNotificationListener` gains a `ListenAsync` overload that delivers each notification's payload. See [Inbound Hooks](https://standardbeagle.github.io/BifrostQL/guides/inbound-hooks/).
- **Link reads: a row read through a link, without sign-in (`link-read`, `link-paths`).** Mark a table or view `link-read: <column>` and a caller with no sign-in may read its rows whose column equals the value the request presents: one query, the object's own columns only, a filter whose one predicate on that column is an `_eq` with a string of at least 32 characters (other column predicates may be ANDed). Every other request from such a caller (another object, a mutation, an aggregate, introspection, a join, `_neq`/`_in`/`_contains`/`or`, a shorter value) answers 401 with one constant message. The stored value is compared with the presented one exactly and in constant time (SHA-256 digests, `FixedTimeEquals`), so a collation that matches case or trailing-space variants does not open the row. No tenant, auto-filter or policy applies to a link read (model load refuses `link-read` on a tenant- or auto-filtered object and on a non-string column); soft-delete and other row filters still do. A signed-in caller reads a `link-read` object only through its policy lines. `_fileDownload` takes `link` (and `id` when the value names several rows) instead of `recordId` on a link object, so a view, which has no key, serves its files; `recordId` is now optional. `:root { link-paths: /i/ }` lets the login gate pass a `GET`/`HEAD` under the prefix so a hosted SPA serves the link's page. Link responses carry `Cache-Control: no-store` and `Referrer-Policy: no-referrer`; anonymous GraphQL requests the gate admits are limited per address (`BifrostLinkOptions`: 60 a minute, an IPv6 address counted by its /64, 429 past it) and to four lookups each; a link request's GraphQL errors are logged by code and path only, never their text. See [Link reads](https://standardbeagle.github.io/BifrostQL/guides/link-reads/).
- **State machines: `transition-actors` records who moved a row into a state, and `transition-not-by` can name it.** `transition-actors: submitted:submitted_by` makes `submitted_by` BifrostQL's column: a JSON array of the audit actors (`user-audit-key`) who moved the row into `submitted`, kept in the write's own transaction under the row lock. An insert into the state records the caller, an insert into another state `[]`, an update into the state adds the caller, and every other write keeps it; a null record stays null, and a client value for the column is dropped on every write (an update that writes nothing else is refused). `transition-not-by` accepts such a column for a transition out of the state it records, beside `populate: created-by` columns, and a transition may now list several columns, every one of which must clear the caller; a null, empty or unreadable record refuses everyone. So a person who resubmitted a reopened row can no longer approve it. Model load refuses an undeclared state, a missing, non-nullable or defaulted column, a key, state or populate column, and a model without `user-audit-key`. See [Who moved the row into a state](https://standardbeagle.github.io/BifrostQL/guides/state-machines/#who-moved-the-row-into-a-state).
- **State machines: `_availableTransitions` leaves out what `transition-not-by` would refuse, and a rule's refusal can say what to do (`transition-not-by-messages`).** The field now applies the write's own comparison as well as the role checks, reading the rule's columns itself, so the query need not select them: a row's author, or an actor its record lists, is no longer offered the transition, nor is anyone when the author or record is unknown. `transition-not-by-messages: submitted->approved = You are recorded as this week's submitter, so another approver has to approve it.` answers that sentence to a caller a listed column names; every other transition refusal stays `State transition is not permitted.` See [Say what to do next](https://standardbeagle.github.io/BifrostQL/guides/state-machines/#say-what-to-do-next).
- **Authorization: `write-requires-message` words a column grant's refusal.** A write refused only because the caller holds none of a column's `write-requires` grants answers the column's sentence instead of the generic column-write denial, with the same `ACCESS_DENIED`, on `insert`, `update`, `upsert`, `<table>_batch`, `save` and operation-id replay. A write also refused for another column without that same sentence, for a `policy-write-deny` entry or for `writable-values` keeps the generic sentence; which writes are refused does not change. See [Authorization](https://standardbeagle.github.io/BifrostQL/guides/authorization/).
- **`_canCreate(table, values)`: ask whether an insert would pass policy before the row exists.** A new root query field answers `true` only when the caller's insert of those values (GraphQL field names) would pass the table's `create` action and the database login's grants, the column write rules for the columns named, the tenant pin and `auto-filter` claims, and `policy-write-scope` with its admin and exempt bypass. Each rule runs through the code the insert path runs, on the same values (the write scope is rendered by the insert's own builder and run as one `SELECT`), so the answer and the write cannot drift. A column the values leave out matches no write-scope term; a key missing from the caller's context answers `false`. It writes nothing and runs no constraint, trigger, default or validation: those still decide at the write. Before, `_dbSchema` `allowedActions` answered `create` for a whole table, so a screen offered a create the write scope then refused. See [Ask before a create](https://standardbeagle.github.io/BifrostQL/guides/authorization/#ask-before-a-create).
- **A file column in local storage reaches the browser at `/_blob/{table}/{column}?k.<key>=…`.** `UseBifrostBlobs` now serves file columns as well as binary columns: it reads the row's file pointer through the same pipeline `_fileDownload` runs (tenant filter, soft delete, row scope, column read policy) and streams the object the pointer names from the column's storage bucket, local or S3. A caller who may read the row and the column gets the bytes; a row with no file, a corrupt pointer, a missing object or a caller the pipeline keeps out all get the same `404`. The endpoint takes the application's login cookie, so an `<img>` works; the type is sniffed from the bytes (PNG, JPEG, GIF and WebP inline, everything else an attachment, always `nosniff`), and `Range`, `HEAD` and the `MaxBlobBytes` `413` apply. The endpoint reads only the `k.` parameters, so add one that changes with the file (`v=<FileKey>`) to give a replaced image a new address. A host that mounts `UseBifrostBlobs` now serves its file columns there too; `BifrostBlobOptions.ServeFileColumns = false` keeps binary columns only. See [Serve files to the browser](https://standardbeagle.github.io/BifrostQL/guides/file-storage/#serve-files-to-the-browser).
- **A file column's upload limits in `_dbSchema` for every caller.** Each column gains `file { maxSize accept }` (`dbFileColumnSchema`), the limits `_fileUpload` enforces: `maxSize` is the smaller of the column's and its bucket's cap in bytes, `accept` the column's `accept` list, else the bucket's `mimetypes`, else `null`. Every caller who is listed the column gets it, as `min`, `max` and `pattern`; before, the `file` pair reached `admin` callers only, so a picker for anyone else had no limit and sent files the server then refused. `file` is `null` on other columns. `@bifrostql/types` adds `DbSchemaColumn.file` (`DbSchemaFileLimits`). See [Limits in `_dbSchema`](https://standardbeagle.github.io/BifrostQL/guides/file-storage/#limits-in-_dbschema).
- **`JwtSettings:RetainRequestUrl` returns a person to the screen they asked for after sign-in.** With it `true`, the login gate challenges a browser `GET` with its own `PathBase + Path + QueryString` as the OIDC return address, so a direct link (`/time/day/2026-12-01?review=return`) opened with an ended cookie lands there after sign-in instead of on `/`. Only a local path is retained (one leading `/`, never `//` or `/\`, no scheme or host, no control characters), never the sign-in routes themselves (the OIDC callback, the sign-out route, local auth's routes); anything else returns to `/`. Off by default; a value other than `true` or `false` stops startup. See [Returning to the requested screen](https://standardbeagle.github.io/BifrostQL/guides/authentication/#4-returning-to-the-requested-screen-after-sign-in).
- **Desktop UI: the Assistant pane.** Ask the LLM assistant about the connected database and get its answer as live cards: a table, a chart, a pivot or a dashboard for each view tool it runs (`show_grid`, `show_chart`, `show_pivot`, `build_dashboard`), each tool it runs as a chip. Every card reads its own rows through `/graphql` under the profile selected in the header (the `X-BifrostQL-Profile` header) and ends with **Live from &lt;database&gt;, as &lt;profile&gt;**. A chart opens the rows behind a clicked bar in a grid beneath it, filtered on that category; a dashboard card cross-filters like the Dashboards pane; **Open in Data / Charts / Dashboards** carry a card to its pane. A view whose spec fails the client's checks (a name that is not a GraphQL name, a filter typed for another table) shows **This view could not be shown.** and queries nothing. A `pin_to_dashboard` proposal asks first, then saves an ordinary dashboard of the Dashboards pane. Without `ANTHROPIC_API_KEY`, or under a profile with no chat tables, the pane says what to add. See [The Assistant pane](https://standardbeagle.github.io/BifrostQL/guides/desktop-app/#the-assistant-pane).
- **Desktop UI: the Metadata pane makes API profiles without writing JSON.** Name a profile, then use switches to hide tables and columns and to expose tables to the LLM assistant, and fields to set labels, descriptions and a soft-delete column. The **Rules** tab shows the metadata rules they write. **Validate** runs the server's own rule parser and model validator and names each refused rule by number with the validator's message (a typo'd `visibilty` is caught). **What the assistant sees** lists the chat tools the profile gives the assistant and strikes through, in red, each column it now hides. **Apply** saves and binds the profile; the profile picker switches to it and the Data grid reloads under it. **Copy for server** puts the profile on the clipboard as a `BifrostQL:Profiles` section (plus `BifrostQL:Chat:Profile`) for `BifrostQL.Host`. Profiles are saved per database in `profiles/<fingerprint>.bifrost.json` beside the vault, in the bundled `.bifrost.json` format, by a temporary file and a rename; the fingerprint hashes the provider, server, port and database, never the login or password. See [Metadata pane](https://standardbeagle.github.io/BifrostQL/guides/desktop-app/#metadata-pane).
- **LLM chat: the model shows live grids, charts, pivots and dashboards (`show_grid`, `show_chart`, `show_pivot`, `build_dashboard`, `pin_to_dashboard`).** A model with at least one `chat-connector: explore` table now gets five view tools, once per model: each takes a `table` from the explore tables. `show_grid` shows a paged grid, `show_chart` a chart of an aggregate (`chartType` is one of the 15 `bifrost.chart` version 2 types, with `dimension`, `series`, `measures`, `orderBy` and `topN`), `show_pivot` a cross-tab, and `build_dashboard` up to 8 chart and table tiles. Each streams a `view` event whose spec is GraphQL names plus the model's filter as GraphQL filter JSON with its `filterType` (the table's `TableFilter<Table>Input`), so the client fetches the rows itself through `<table>Aggregate`, `<table>Pivot` or the table field under the user's own identity and profile, and reads the same groups the model was told. The model gets a summary the server read once through the intent executor under the caller's context (tenant, soft-delete, policy and the pinned profile apply): a grid's or pivot's first 20 rows, or a chart's groups from the same compiler as `aggregate_<table>`, with `truncated: true` when there are more. `pin_to_dashboard` only proposes: it reads and writes nothing, and the client saves the pin when the user clicks. A hidden column, an unknown table or chart type, a sum over a text column or a ninth tile is refused with a message that names only what the tools offer; any other failure reaches the model as the exception's type name. New in Core: `IQueryIntentExecutor.ExecutePivotAsync` (a `PivotIntent`), which runs the GraphQL pivot's own execution, and `PivotRequest.Create`. See [Chat connectors](https://standardbeagle.github.io/BifrostQL/guides/chat-connectors/#the-view-tools).
- **Desktop UI: the chat assistant's endpoints (`/_chat`), loopback only.** Set `ANTHROPIC_API_KEY` in the environment `bifrostui` starts in and connect a database with a chat table pair (`chat-conversations` + `chat-messages`), and the app serves the LLM chat endpoints with no host code. The key is read only from the environment and stays in the backend: no `/api/*` response carries it and it is never logged. Every chat request runs as one fixed desktop identity (`sub = "desktop"`, no roles or tenant), given only to a request whose peer address and `Host` header are both loopback. The chat runs pinned to the profile selected in the app (`?profile=`, as for GraphQL); a profile with `requireRole` answers `403` and an unknown one `404`. `GET /api/health` gains `chat: ready | no-key | no-tables`, and `/_chat` answers `404` unless it is `ready`. `bifrostui --expose` with the key set exits with code `2`, as `--enable-http-bridge` does. See [Desktop app: Chat assistant](https://standardbeagle.github.io/BifrostQL/guides/desktop-app/#chat-assistant).
- **LLM chat and MCP: pin a profile on the mount (`BifrostChatOptions.Profile`, `McpAuthOptions.Profile`).** Name a registered profile and every request on that mount runs under it: its metadata overlay decides which tables and columns the chat tools and the MCP schema tools describe, and every read and write they run applies its hidden columns, read-only tables, row filters and policy. The server chooses: the client's `X-BifrostQL-Profile` header and `?profile=` query parameter are ignored on these mounts. A caller without the profile's `requireRole` is refused before anything else runs (chat: `403 forbidden` before the request body is read; MCP: the sanitized "Authentication failed" refusal), and so is a caller your `IBifrostAuthContextFactory` already assigned a different profile. A name the registry does not hold stops the host at startup. Unset (the default), nothing changes. `BifrostQL.Host` reads them from `BifrostQL:Chat:Profile` and `BifrostQL:Mcp:Http:Profile`. See the LLM chat guide's "Pin a profile" and the MCP guide's `McpAuthOptions` table.
- **Desktop UI: stacked, combo, treemap, scatter, funnel, waterfall, KPI card and gauge charts, with % of total, running total and period-over-period.** The chart types reserved by `ChartDefinition` version 2 now draw. Stacked and 100% stacked bars and stacked areas split each category by a **Split by** column; a combo chart draws each measure as bars or a line, on the left or right axis. A KPI card shows the last complete period, its change from the period before (**Down 12% vs Q1 2025**), a sparkline and, with a **Target**, how far it has come; a period still running is shown apart as *to date*. A gauge shows the total against its target. A KPI card or gauge needs no dimension: it then runs one `<table>Aggregate` with no `groupBy`. **Sort by** and **Top** order and cut the groups on the server. Each measure's **Show as** derives **% of total** (divided by the server's grand total, asked for in the same request, so it stays right under a top-N cut), **Running total**, **Change vs previous period** or a **Ratio** to another measure, computed only from the aggregate groups; a running total or a change is refused, with the reason, on a chart cut by **Top N**. See [Charts](https://standardbeagle.github.io/BifrostQL/guides/workbench/charts/).
- **Desktop UI: the pivot matrix has totals, subtotals, a colour scale and data bars, and each cell opens its rows.** **Show totals** (on by default) adds a Total column, a Total row and, with two or more row fields, a subtotal row per first-level group. Every total is the server's own `<table>Aggregate` over the pivot's filter, never a sum of the cells, so an average's total is right and a pivot cut at the row limit still totals every row. **Cell formatting** fills the cells on a sequential (or, across 0, diverging) scale with black or white text at 4.5:1 or more, or draws a data bar under each value; the number stays in every cell. A body cell is a button that opens the grid on the rows it counts. **Export CSV** includes the totals and is named after the pivot. See [Pivot UI](https://standardbeagle.github.io/BifrostQL/guides/workbench/pivot-ui/).
- **Desktop UI: export a chart or a dashboard as a PNG, print a dashboard to PDF, save a chart's data as CSV, and share a dashboard as a file.** A chart's **Export PNG** and a dashboard's draw what is on screen, theme and legend included, with no new dependency; **Export CSV** writes the groups a chart shows as it names them. A dashboard's **Print / PDF** lays it out for an A4 landscape page. **Export file** saves a dashboard with the saved charts and queries it binds; **Import file** saves them as new objects with the tiles re-pointed, validating every definition and refusing a file that names anything that is not a GraphQL name. In the desktop window every export goes through the save dialog; the `save-file` bridge request takes `encoding: "base64"` for a binary file. See [Dashboards](https://standardbeagle.github.io/BifrostQL/guides/workbench/dashboards/#share-print-and-export).
- **Desktop UI: dashboards cross-filter, take slicers, and charts drill down.** A click on a bar or slice in a dashboard filters every other tile; Ctrl+click (Cmd+click) adds a value, and a second click clears it. A tile on another table is filtered through its many-to-one links, up to two away (`{ order: { customer: { region: { _eq: "West" } } } }`); a tile no link reaches stays unfiltered and shows *Not affected by: Region*. **Add slicer** places a date range (From/To, or last 30 days, quarter to date, year to date, last year), a dropdown of the column's values (from the server, most frequent first, with counts, a foreign key by its label; past 100 values, a server-side search) or a text search. A **Filters** bar lists every active filter as a removable chip, with **Clear all filters**. Each tile re-queries the server under the filters; nothing is aggregated in the browser. Slicer values are saved with the dashboard (definition version 2; a dashboard with no slicer is still saved as version 1); click selections are not. Charts get drill levels: **Drill by calendar** (year → quarter → month → day) or **Add drill level** for any column, a breadcrumb (`All years › 2025 › Q2 2025`) with **Drill up** and **Next level**, and a **Drill down** button per category in the data table; each level is a fresh aggregate over the drilled rows, and at the last level a click shows the rows under every level above. Dashboard chart tiles now drill through to the grid (**Show rows** in their **Data** table, or a click with cross-filtering turned off). See [Dashboards](https://standardbeagle.github.io/BifrostQL/guides/workbench/dashboards/#how-cross-filtering-works) and [Charts](https://standardbeagle.github.io/BifrostQL/guides/workbench/charts/#drill-down).
- **Desktop UI: charts get a colour-blind-safe palette, a data table, and date grains and distinct counts where the server has them.** Series and pie slices take eight chart colours in a fixed order (`--chart-cat-1`..`8`, each 3:1 against the chart in both themes; a ninth series shares `--chart-other` instead of reusing a colour), with sequential and diverging scales beside them. **Data table** under a chart lists the numbers it draws, as the server returned them, and its **Show rows** buttons open a category's rows from the keyboard, line and area charts included. On a server whose `<table>Aggregate` has `groupByGrain`, a date dimension gets **Group dates by** (year, quarter, month, ISO week, day, hour), labelled `Q2 2025` or `Week of Dec 30, 2024` and drilling to the whole period, and **Distinct count** joins the measures; against an older server both stay hidden. Charts are now saved as `ChartDefinition` version 2 (`dimension`, `series`, `orderBy`, `topN`); version 1 charts open unchanged, and a chart that needs nothing new is still saved as version 1 so an older build can read it. See [Charts](https://standardbeagle.github.io/BifrostQL/guides/workbench/charts/).
- **Desktop UI: the Performance pane's Monitor tab and flow diagrams.** A live dashboard for SQL Server, PostgreSQL and MySQL. It shows throughput, the cache hit ratio, the top waits over the last interval, sessions, the blocking chain from each head blocker (a ring is flagged as a deadlock in progress), I/O per file with average stall times, and the requests running now. It samples every 2 seconds (1 to 30 selectable) and pauses when hidden. A counter reset restarts its 15-minute sparkline. On SQLite it shows each database file's size, free pages and WAL size, and says why the server tiles don't apply. Three sankey diagrams, each with a data table and CSV copy, show where the space goes (database to tables and indexes), how rows fan out along foreign keys (cycles and self-references are left out and listed), and a recording's statements from source to table, index and access type. See [Monitor](/BifrostQL/guides/workbench/performance/#monitor).
- **`description` metadata key: say what a table or column holds, and the LLM chat reads it.** Set it on a table or a column (`main.order_lines.line_total { description: Revenue for the line in USD }`). The chat tools put a column's `label — description` in their input schema, on each filter and plan-row property, and the explore tool's description lists the described columns; a table's description joins the tool description before your `chat-tool-description` text. MCP's `bifrost_describe_table` returns both. A hidden column's description reaches no tool. A key that is present but blank fails model load. See [Chat connectors](https://standardbeagle.github.io/BifrostQL/guides/chat-connectors/#describing-tables-and-columns).
- **LLM chat: an `aggregate_<table>` tool for every explore table, and MCP's `bifrost_aggregate` groups by date period, orders by a measure and counts distinct values.** A `chat-connector: explore` table now also gives the model `aggregate_<table>`: a `GROUP BY` the database runs, so "how much did each region sell last quarter" is answered from the whole table instead of a sum of the 50 rows an explore call returns. It takes `groupBy`, `groupByGrain` (`[{ column: order_date, grain: quarter }]`), `measures` (`count`, `countDistinct`, `sum`, `avg`, `min`, `max`), `orderBy` a measure with `limit` (a top-N) and the explore `filters`, and returns at most 100 groups with `truncated: true` when more exist. It reads through the same intent executor as explore, so tenant isolation, soft-delete and policy row scope apply before grouping, and hidden and encrypted columns are offered nowhere; naming one returns an error that lists only the columns the tool offers. `bifrost_aggregate` takes the same `groupByGrain`, `countDistinct`, `orderBy` and `limit`: both tools now compile through one `AggregateIntentCompiler` in Core. Every explore table gains the tool with no configuration change, so the model's tool list grows by one tool per explore table. See [Chat connectors](https://standardbeagle.github.io/BifrostQL/guides/chat-connectors/#the-aggregate-tool) and [MCP server](https://standardbeagle.github.io/BifrostQL/guides/mcp-server/#bifrost_aggregate).
- **LLM chat: the contract for client tools (live grids, charts, pivots and dashboards).** A chat tool can now hand the client a live view as well as text: `ChatToolResult.View` (a `ChatViewSpec`: kind `grid`, `chart`, `pivot` or `dashboard`, a title, and a spec of GraphQL table and column names plus filter values, never SQL or GraphQL text) streams as the SSE `view` event after the tool's result, and `ChatToolResult.PinProposal` as `pin-proposal`, a proposal to pin a view to a dashboard that saves nothing until the user acts. The client fetches the view's rows itself through GraphQL under the caller's identity and profile; the model sees only the tool's text summary. `IChatModelConnector` lets a connector add tools once per model (one `show_chart`, not one per table) under the same name rules. The built-in view tools (below) produce them. The chat client moved from `examples/chat` to `@bifrostql/react/chat` and parses both events. See [LLM chat endpoints](https://standardbeagle.github.io/BifrostQL/guides/llm-chat/).
- **Desktop UI: Performance pane, Queries and plans.** The Queries tab lists the statements that cost the most, by duration, CPU, reads, writes, executions, rows or spills, in total or per execution. On SQL Server they come from the plan cache or Query Store, on PostgreSQL from `pg_stat_statements`, and on MySQL from the statement digest summary. A recording works as a source on every engine, and it is SQLite's only source. Selecting a statement shows its full text, every statistic and its plans, and on Query Store a runtime trend. The SQL console has **Explain** and **Explain (run)** buttons. A plan opens as a graph with each operator's share of the cost, edges as wide as the rows they carry, and an outline where actual rows differ from the estimate by more than 10 times. It can also be viewed as an operator list, an icicle chart or the engine's raw text, and SQL Server plans download as `.sqlplan` for SSMS. **Explain (run)** asks first when a statement changes data, then runs it inside a transaction that is rolled back. A recording's statement plan opens in the same viewer. On PostgreSQL the pane's own reads of `pg_stat_statements` start with `/* bifrostui-dba */` and are left out of the list, and the index advisor reads each top query's executions, total duration and logical reads. CI's Postgres now preloads `pg_stat_statements` too, and CI runs `BifrostQL.Dba.Test`. See [Queries and plans](/BifrostQL/guides/workbench/performance/#queries-and-plans).
- **Desktop UI: a Performance pane (foundation).** A new pane with six tabs (Explorer, Index health, Queries, Recording, Advisor, Monitor) for SQL Server, PostgreSQL, MySQL and SQLite, shown when the desktop bridge is available. This release has the frame: each tab asks the host and shows a "not available yet" note until its view lands. A view the database can't provide says why, with the statement that would enable it, as a note rather than an error. Any change the pane makes is previewed as its exact statements and runs only after confirmation; on a read-only connection the confirm button stays disabled and gives the reason. See [Performance pane](/BifrostQL/guides/desktop-app/#performance-pane). The local test Postgres (`docker-compose.test.yml`) now preloads `pg_stat_statements`, which recreates the `bifrost-pg` container on its next `up`.
- **Desktop UI: live query recording in the Performance pane.** The Recording tab captures statements as they run: the SQL bifrostui's own GraphQL reads, SQL console and query builder send, and (where the server allows it) every other application's, from an Extended Events session on SQL Server, `pg_stat_activity` sampling plus `pg_stat_statements` counts on PostgreSQL, and `performance_schema` statement history on MySQL. An own statement and the server's measurement of it are merged into one row. The table filters by text, application and duration, groups statements into families, shows a latency heatmap and a statement's estimated plan, and a stopped recording can be saved and reopened. Nothing a recording puts on the server outlives it: stopping, 30 s without a reader, a connection change, 60 minutes and closing the app all drop the SQL Server session (SQL Server 2025 and Azure SQL also get `MAX_DURATION`), and MySQL's full-history setting, turned on only after a confirmed preview, is turned back off. A recording that could capture nothing (own statements unticked, and server capture off or, as on SQLite, not available) is refused, and the form says why. See [Recording](/BifrostQL/guides/workbench/performance/#recording).
- **Desktop UI: the Performance pane's index advisor.** The Advisor tab suggests indexes at three levels: the database's own advice (SQL Server's missing-index DMVs, PostgreSQL's `pg_stat_statements`, MySQL's statement digests), one index per family of statements from top queries or a recording, and a small set of covering indexes for the whole workload. Each suggestion shows its key and covered columns, its size, the page reads it saves and the page writes it adds, and why. On a read-only connection or a read-mostly workload it favours covering indexes; otherwise an index that costs more in writes than it saves is left out, with a note. An existing index that becomes a prefix of a new one is listed to drop, and so is an INVALID index left by a cancelled PostgreSQL concurrent build. When a build you started is cancelled or fails and leaves such an index, **Create index** reports it by name and offers its drop. On MySQL, the rows the statement history says a statement examined, and whether it used an index, overrule the advisor's own estimate. On SQLite, table and index sizes are read from the database file, since the bundled SQLite has no `dbstat`. **Preview DDL** shows the exact `CREATE INDEX` (`INCLUDE` on SQL Server and PostgreSQL 11+, covered columns after the key on MySQL and SQLite, `CONCURRENTLY` on PostgreSQL, `ALGORITHM=INPLACE, LOCK=NONE` on MySQL), built on the host from catalog names; it runs only after you confirm, and a read-only login gets the statement with **Create index** disabled and the reason. See [Index advisor](/BifrostQL/guides/workbench/performance/#index-advisor).
- **Desktop UI: data tools in the Performance pane.** **Find column** (Ctrl+Shift+F) searches every table's columns by name, with a type filter, and jumps to the table, the ER diagram or View diff. **View diff** shows a table as the database stores it next to what the API serves, under any API profile: rows the API leaves out carry their reason (soft-deleted, tenant, policy), hidden columns are striped, and both sides' SQL and the API's GraphQL are one click away. **Data issues** finds orphan rows behind declared and name-inferred links (worded like the grid's own marker, with **Open rows**), duplicate values on chosen columns, and a per-column profile (sampled above a million rows, and labelled so). Binary values get one viewer, from the grid's **Expand** panel and from an **Inspect** button on SQL console `byte[]` cells: inline images, PDFs rendered in-app with a bundled pdf.js, a 64 KiB-paged hex view with search that renders only the rows in view (a megabyte loaded scrolls as smoothly as a few bytes), and a one-sentence diagnosis when an image does not render (empty, mislabelled, truncated, unknown format). On SQL Server, PostgreSQL, MySQL and SQLite. See [Data tools](/BifrostQL/guides/workbench/performance/#data-tools).
- **Desktop UI: Index health in the Performance pane.** Fragmentation, page density, size and usage for every index on SQL Server, PostgreSQL, MySQL and SQLite, in Quick, Sampled or Detailed scans (Detailed asks first) and per table. Unused, duplicate, redundant-prefix and overlapping indexes are flagged with a suggestion. Each row's rebuild, reorganize, reindex, optimize, vacuum, analyze or update-statistics is previewed as its exact statements and runs only on confirm; a login that can't run it sees why. Engine limits (PostgreSQL without `pgstattuple`, SQLite without usage counters) are shown as notes with the remedy. Includes a keyboard-navigable heatmap with a table view. See [Index health and maintenance](/BifrostQL/guides/workbench/performance/#index-health-and-maintenance).
- **Desktop UI: Performance pane, Explorer.** The Explorer tab is a lazy-loaded tree from the server down to partitions on all four engines (files and filegroups on SQL Server, tablespaces on PostgreSQL and MySQL), with row counts (exact or marked as estimates), sizes, share of parent, badges, an exact count on request, object definitions, and Open in grid / ER diagram for tables of the loaded schema. A space map (treemap, by reserved or used bytes, coloured by unused share or fragmentation) drills from database to partition and exports CSV. Missing permissions shrink the view with the grant that restores it instead of failing. See [Explorer and space](/BifrostQL/guides/workbench/performance/#explorer-and-space).
- **Desktop UI: a light theme, and a System / Light / Dark switch in the header.** The app was dark only, even with the OS set to light. It now follows the OS by default, live, and the header's switch fixes it to Light or Dark; the choice persists across restarts and reloads. The theme is set before first paint, so neither theme flashes the other. Every surface follows it: the grid and its dialogs, the builder panes, charts, the SQL console's editor and syntax colours, and the ER diagram, whose PNG export now draws in the theme on screen (it was always white). Printed reports stay black on white. Both themes are checked for WCAG AA contrast by the axe guard.
- **Desktop UI: sort from the column header, on one column or several.** A click on a header's label sorts by it (ascending, descending, then off); Shift+click, or Shift+Enter, adds the column as the next sort key, and each sorted header shows its number. Every key reaches the server as its own `ORDER BY` key (`sort: [status_asc, title_desc]`); the grid used to send only the first. The sort is kept in the address (`?sort=status:asc,title:desc`). The column menu moved to the chevron beside the label. `aria-sort` is on the primary sort column only. See [Grid Sort, Copy & Paging](https://standardbeagle.github.io/BifrostQL/guides/workbench/grid-power-features/).
- **Desktop UI: copy a cell, or a row as TSV, JSON or an SQL INSERT.** Ctrl+C on a focused cell copies its stored value (an FK cell its key). The row toolbar's **Copy row** menu copies the row, read again by its key so long text and hidden columns come whole, as TSV, JSON, or one `INSERT` quoted for the connected engine (`[x]`/`N'..'` on SQL Server, `"x"` on PostgreSQL and SQLite, `` `x` `` on MySQL). Binary columns are never copied. "Copied" is shown and announced in the grid toolbar.
- **Desktop UI: 250, 500 and 1,000 rows per page, and Go to page.** Sizes above the server's row ceiling (`max-query-rows`) are not offered; the ceiling is, labelled as the server's limit, so a page never claims more rows than the server returns. The pager has a Go to page box once there is more than one page.
- **Desktop UI: Go to record by key (Ctrl+G).** A dialog with one box per primary-key column, composite keys included, opens the row in the by-key view, or says "No Post Tags row has Post Id 99999, Tag Id 1." when no row has it.
- **Desktop UI: a light theme, and a System / Light / Dark switch in the header.** The app was dark only, even with the OS set to light. It now follows the OS by default, live, and the switch fixes it to Light or Dark; the choice persists across restarts and reloads. The switch is in the editor header and on the welcome, Quick Start and connection screens, so the theme can be chosen before connecting. The theme is set before first paint, so neither theme flashes the other. Every surface follows it: the grid and its dialogs, the builder panes, charts, the SQL console's editor and syntax colours, and the ER diagram, whose PNG export now draws in the theme on screen (it was always white). Printed reports stay black on white. Both themes are checked for WCAG AA contrast by the axe guard.
- **Desktop UI: every active grid filter shows as a removable chip.** A row above the grid lists each filter as *column operator value*: header column filters, the quick search, and the scope of a drill-down or foreign-key link, so you can see why rows are hidden. The column is its display label, the value is formatted as the grid shows it, and a foreign key or drill scope names its row by label (`Customer is Ashgrove School`). A chip's × removes that filter alone, its text opens the column's filter editor, and **Clear all** (which replaces **Clear filters**) removes the column filters and quick search in one step, keeping a drill scope. The row is a list named *Active filters*; each × is named *Remove filter: …*; removing one moves focus to the next chip or into the grid and announces the new row count. Chips follow the `cf`/`filter` URL parameters. See the *Filtering the Data Grid* guide.
- **Desktop UI and edit-db: a login that cannot write a table is told before it types.** A `SELECT`-only login used to get Add, Edit and Delete on every table and learned otherwise only when Save failed. At model load the server now asks the engine which writes its login may make on each table: `HAS_PERMS_BY_NAME` on SQL Server, `has_any_column_privilege` and `has_table_privilege` on PostgreSQL, the account's grants in `information_schema` on MySQL, and a read-only open or `query_only` on SQLite. `_dbSchema.allowedActions` (and a row-scoped table's `_can`) drops each write the login lacks, for every caller. The grid shows *Read-only: your login can't change this table.* or *Limited: …*, and hides row Edit, Delete, selection, bulk edit and inline editing one write at a time; sort and copy stay. Add and the edit dialog's Save stay focusable but do nothing, and carry the reason as their accessible description. Many-to-many links follow the junction table's grants. If the probe fails, every write stays offered. This is presentation only: the database still refuses the write. See [Logins with limited grants](https://standardbeagle.github.io/BifrostQL/guides/desktop-app/#logins-with-limited-grants).
- **`<table>Aggregate` groups dates by period, orders groups by a measure, and counts distinct values.** `groupByGrain: [{ column: placed_at, grain: month }]` groups a date or date-time column by `year`, `quarter`, `month`, `week` (ISO, Monday first), `day` or `hour`; each group's key is the period's first instant. Values are bucketed as stored; `datetimeoffset` and `timestamptz` on their UTC instant, never through the session time zone. `orderBy: [{ measure: sum, column: amount, direction: desc }]` with `limit` is a top-N computed by the database, inside the same `max-query-rows` ceiling. `_countDistinct { customer_id }` is `COUNT(DISTINCT customer_id)`. All three run on SQL Server, PostgreSQL, MySQL and SQLite, and clear the same column read guards as `_sum`. `_dbSchema` columns report `supportsDateGrain`. A table named `AggregateMeasure`, `AggregateDirection`, `DateGrain`, `PivotAggregate`, `database` or another type the schema defines once is refused at model load naming the table, instead of failing the schema build naming none. See [Aggregate queries](https://standardbeagle.github.io/BifrostQL/guides/aggregate-queries/#grouping-by-a-date-period).

### Security

- **`_rawQuery` refuses `NEXT VALUE FOR`.** A sequence advances outside the transaction, so the read-only scope's rollback does not undo it, and SQL Server has no read-only transaction to refuse it. `SELECT NEXT VALUE FOR dbo.invoice_no` passed the keyword check and SQL Server's single-`SELECT` parse and left the sequence advanced: a gap in invoice or order numbers per call. The keyword check now refuses `NEXT VALUE FOR` on every engine (SQL Server, MariaDB) with `Forbidden SQL keyword detected`, as it already refused `NEXTVAL`.
- **Text filters and keyed writes no longer ignore emoji on SQL Server and MySQL.** SQL Server's default collation (`SQL_Latin1_General_CP1_CI_AS`, and every collation before version 100) gives emoji and 19,181 other code points (the zero-width joiner, ✨, letters of later Unicode versions) no weight, so `_icontains: "😀"` matched every row the caller could read (tenant filters still applied), `_eq: "ab😀"` matched `ab`, and `update`/`delete` of key `k😀` changed row `k`. When the text holds such a character, the column now compares under its language's `_100_…_SC` collation with the same case, accent, kana and width sensitivity (`Latin1_General_100_CI_AS_SC` for the default), and a character even that collation ignores, such as ✨, must also occur in the value as given. This covers every text operator (`_eq`, `_neq`, the `_contains`/`_starts_with`/`_ends_with` family and their `_i` and negated forms, `_like`, `_nlike`, `_in`, `_nin`), relationship filters, the filters a mutation transformer adds and the desktop visual query builder; a key compares under the collation only. The orderings (`_lt`, `_lte`, `_gt`, `_gte`, `_between`) keep the column's collation, so they agree with `ORDER BY` and with keyset cursors such as RESP `SCAN`. Write scopes and self-deny rules compare identity claims, not client text, and keep the column's collation. On MySQL and MariaDB, `utf8mb4_general_ci` and `utf8mb4_unicode_ci` give every emoji the same weight (`😀` matched `🚀`); they now compare such text under `utf8mb4_unicode_520_ci`. The schema readers read each column's collation (`ColumnDto.Collation`) and dialects decide through `ISqlDialect.PlanTextComparison`. Text without such a character keeps the bare column, so an index seek still applies.
- **Patched `System.Text.Json` and `Microsoft.Bcl.Cryptography` floor (GHSA-jhxf-6qff-p2jg).** `BifrostQL.Core` on net9.0 now references `System.Text.Json` 10.0.16 (the `Anthropic` SDK floored it at 10.0.6), and `BifrostQL.Server` references `Microsoft.Bcl.Cryptography` 10.0.16 on every target framework (`Microsoft.IdentityModel.Tokens`, under JWT bearer and OpenID Connect, floored it at 10.0.2). Both earlier versions are in the advisory's range, so a host restoring with NuGet audit failed with NU1903. A host that references these packages gets the patched versions with no change of its own. The Microsoft 10.0.x packages BifrostQL references move from 10.0.15 to 10.0.16, the net11.0 ASP.NET Core authentication packages from 11.0.0 to 11.0.1, and the `dotnet new bifrost` template's `Microsoft.AspNetCore.Authentication.JwtBearer` to 10.0.16.
- **A profile's metadata now binds chat, MCP and every protocol adapter, not only GraphQL.** A profile is a metadata overlay over the same database (`BifrostProfile.Metadata`, `BifrostQL:Profiles`), and the GraphQL path builds each profile its own model. `IQueryIntentExecutor` and `IMutationIntentExecutor` applied a stamped profile's module set but ran every intent against the endpoint's base model, so a rule that lived only in the profile (a `visibility: hidden` table, `policy-actions: read`, `policy-read-deny`, `tenant-filter`, `soft-delete`) did not apply to any surface built on them: the LLM chat tools (`explore_*`, `plan_*`, media, the conversation store), the MCP tools and resources (`bifrost_query`, `bifrost_aggregate`, `bifrost_search`, `bifrost_row_context`, the write and declarative tools, the schema tools), pgwire, RESP, LDAP, gRPC, OData, S3, feeds, blob routes, the app-metadata overlay, the Prometheus scrape, `IPolicyGateAccessor`, and in-request engine writes such as deferred undo and approval replay under a GraphQL profile. A caller whose `IBifrostAuthContextFactory` stamped a profile (`BifrostProfile.UserContextKey`) could read a column, read a table, or write a row the profile withheld. Both executors now resolve the stamped profile's model from the endpoint's `ProfileModelCache`, the model the GraphQL path uses; with no profile stamped, nothing changes. New: `IQueryIntentExecutor.GetModelAsync(endpoint, userContext)` returns that model (a default interface method falling back to `GetModelAsync(endpoint)`); build the query against it with the same context. A query built against the base model and sent with a profile, a stamped profile the registry does not hold, and a profile carrying metadata on an endpoint without a profile cache are refused with `The request's profile is not available.`, never run under the base model. **Migration:** a third-party adapter that calls `GetModelAsync(endpoint)` and then executes with a context that carries a profile gets that refusal; pass the context to `GetModelAsync`. A test double of `IQueryIntentExecutor` built with NSubstitute or Moq does not run the default method: it answers the new overload with its own default (an empty model, or null), so stub `GetModelAsync(endpoint, userContext)` as well as `GetModelAsync(endpoint)`.
- **GraphQL honours a profile the identity stamped.** When an `IBifrostAuthContextFactory` stamps a profile, the GraphQL request runs under it; an `X-BifrostQL-Profile` header or `?profile=` naming a different profile is refused with `The request's profile is not available.` instead of replacing the stamp: a request that names a different profile than its identity's is refused. Before, the header won, so a caller pinned to a narrow profile could widen itself back to the base schema.
- **Protocol adapters withhold `visibility: hidden` columns.** GraphQL and `_dbSchema` never publish a `visibility: hidden` column, but the shared read projection (`SchemaReadVisibility`) listed it, so MCP, pgwire, RESP, LDAP, gRPC, OData and the other adapters advertised it and served its values. It is now withheld from every adapter's catalog and column validation, for every caller, as it is on GraphQL. `IQueryIntentExecutor` also refuses a query that names one (to select, filter, sort or aggregate) with the policy column-denial answer, so an adapter that skips the projection cannot read it either; engine reads that carry hidden-table access are exempt.
- **Breaking: a profile overlay can no longer relax a base tenant, soft-delete, visibility or policy rule.** A profile's `metadata` is appended after the base rules and replaced any base value for the same key, and any caller can select a registered profile with `X-BifrostQL-Profile` or `?profile=` unless `requireRole` gates it. So an overlay that un-hid a column, changed or dropped a `tenant-filter` or `soft-delete`, or granted an action the base withheld handed that wider schema to every caller who named the profile, on GraphQL and the binary transport. Overlays are now checked against the base model, key by key, when the endpoint loads, when a profile's schema is built (including after a schema reload) and by `bifrost config-validate --connection-string`, which now also reads `BifrostQL:Profiles`. Tightening still works: hiding more, adding a tenant filter or soft delete the base does not set, denying more columns, keeping a subset of `policy-actions`, adding a row scope or `policy-default: deny`. Any other change to a tenant, soft-delete or policy key, or publishing something the base hides, stops the endpoint's load with an error naming the profile and each relaxed rule. **Migration:** run `bifrost config-validate --config bifrostql.json --connection-string ...`; for each profile it reports, either move the relaxed rule into the base rules, or, when the profile is meant to widen and callers cannot pick it themselves (it has `requireRole`, or the host assigns it through `IBifrostAuthContextFactory`), set `"allowWidening": true` on it (`BifrostProfile.AllowWidening` in code, also read from the desktop UI's bundled profile files). See [What a profile cannot change](https://standardbeagle.github.io/BifrostQL/guides/profiles/#what-a-profile-cannot-change).
- **A write naming a `visibility: hidden` column is refused at the mutation intent seam.** `IMutationIntentExecutor` (single-row and batch) now refuses a write whose data names a hidden column, by database or GraphQL name, with the policy column-write denial (`The mutation writes a field that is not permitted by authorization policy.`, `ACCESS_DENIED`) and no column name on the wire, as GraphQL input types already leave the column out. Before, MCP write tools, gRPC, RESP, S3, chat plan tools and any other adapter could set a hidden column. BifrostQL's own writers that replay stored rows (the deferred undo engine, approval replay, the crypto re-encryption sweep) carry a new engine-only capability, `HiddenColumnWrite`, which has no public constructor; a write with hidden-table access (retention purge) is exempt as before. The blob and file routes do not carry it: a file column that is hidden can no longer be read or written through them.

### Fixed

- **An aggregate grouped by a `uuid`, `uniqueidentifier` or `date` column answers its key.** `<table>Aggregate(groupBy: [person_id]) { person_id _sum { … } }` answered every `person_id` as `null` with `Error trying to resolve field 'person_id'.` while the sums were answered, on tables and views, with or without a filter: the column's field is a GraphQL `String`, and the provider handed back a `Guid` (or, on SQL Server, a `DateTime` for a `date` key), which the String scalar refuses. A group key now goes through the same conversion as a row field (`StringScalarValue`), so it reads as the same text a row read of that column gives (a lower-case uuid, a `date` as `yyyy-MM-dd`).
- **`_can.update` agrees with the write on the caller's own row of a `policy-self-deny` table.** It answered `false` on the caller's own row whatever the update would write, while the write refuses only an update that writes a listed column or the self column, so a person could save their own `first_name` while every form that follows `_can` held the row read-only. It is now `false` there only when the listed columns and the self column are every column the caller could otherwise write (the update input's non-key columns the caller's column policy lets them write); otherwise `update` follows the other rules. The write's refusals are unchanged, admins included. A row read without the caller's user id still answers `false`. See [What the caller sees](https://standardbeagle.github.io/BifrostQL/guides/authorization/#what-the-caller-sees).
- **`@bifrostql/react`: a failed refresh of a related search leaves the list standing.** A list with `searchVia` whose child read had answered, and then failed when it ran again (window focus, a refetch after a write), died with React's "Too many re-renders": the cache keeps the earlier answer beside the error, and `useTableSearchVia` took the two in turn on every render. The hook now settles on the error whenever the current read has one, so the list keeps searching its own fields and shows the related-search notice, as after a first read that fails; the next good answer is taken again.
- **`@bifrostql/react`: `BifrostTable` meets WCAG 2.2 AA in what apps inherit.** Synthetic columns (select, expand, actions) have header names and carry no `aria-sort`; only a sortable column does. Row checkboxes, expand toggles and the row-actions menu button are named for their row, and the menu follows the menu-button pattern (focus moves in, arrows move, Escape returns focus). Clickable rows and editable cells work from the keyboard, the inline editor's error is announced (`aria-invalid`, `aria-describedby`) and focus returns to the cell when it closes. Pagination is a named `<nav>` with `aria-current`; the table scrolls in its own focusable region at 320 px; a polite live region announces loading and the rows shown; every control is at least 24 x 24 px; `FilterBuilder` is a labelled group. Theme defaults now meet AA contrast light and dark (`mutedColor` `#6b7280`, darker/lighter `errorColor`, a new `inputBorderColor` token), checked by a test over every default pair. New optional props `tableLabel`, `rowLabel` and `labels` reword or translate the text. Tests that queried the sort arrow's `aria-label` or the old "Select row" name need updating; see the package CHANGELOG.
- **Desktop UI: the visual query builder's *contains* matches its text literally.** It bound the text as a raw `LIKE` pattern, so *contains* `_` matched every value and `%` matched everything. It now escapes `%`, `_`, `\` (and `[` on SQL Server) and declares the escape character, as the GraphQL `_contains` operator does.
- **Desktop UI: a gain is blue and a loss red on every chart and pivot.** The diverging scale was blue below its midpoint and red above, and the waterfall painted a rise with the negative side: a positive pivot cell was red and a waterfall rise blue on the same dashboard. The scale is now red below the midpoint and blue above (`--chart-div-neg-*` red, `--chart-div-pos-*` blue, in both themes), and a waterfall's rises and falls take the same sides as a pivot's positive and negative cells.
- **Desktop UI: every export opens the save dialog in the desktop window.** The report runner's **Export CSV**, the SQL console's **Export CSV** and **Export JSON**, the ER diagram's **Export PNG** and the content viewer's **Download** clicked a browser download link inside the window. On Linux that saved silently into the Downloads folder with no dialog and no path shown; on macOS the window has no download handler. They now go through the save dialog, as the grid, chart, pivot and dashboard exports do, and say where the file was saved; in a browser they still download.
- **LLM chat: under a `max-query-rows` ceiling below the explore cap, `explore_<table>` and `media_<table>` say the answer was cut.** Both tools asked for their cap plus one row and compared what came back with the cap. The ceiling narrows that window in the SQL, so with `max-query-rows: 5` an explore call got 5 rows, never more than its cap of 50, and returned them with no `note`: the model read a cut answer as the whole table. Both now take their window from the clamp the SQL applies, so the same call returns 4 rows and `showing 4 of at least 5 rows; narrow with filters`.
- **Desktop UI: a live recording on a slow server keeps its statements' real times, reports each Postgres statement once, and still removes its server-side capture.** A MySQL server event was stamped with the moment the recorder read it, seconds after the statement ran on a loaded server, so it no longer paired with the BifrostQL statement that sent it; it now carries the statement's own end time (`TIMER_END`). Postgres restamps `query_start` at each extended-protocol message, and a sample that landed before Execute reported the statement twice, once as a few-microsecond statement; a new stamp with the same text in the same transaction is now the same statement, timed from its first stamp. Stopping a recording whose poll was stuck on a slow server spent the whole 5-second stop budget waiting for that poll, so the Extended Events session (or MySQL's full statement history) was left for the next connection's sweep; the stop now waits at most a second before dropping it.
- **Desktop UI: two bifrostui windows on one server no longer end each other's live recordings.** Each window's capability check dropped every SQL Server recording session of the same machine and user that it did not hold itself, so opening the Performance pane in a second window stopped the first window's recording. A session's name now carries its owning process, and the check drops it only once that process has exited (or the session is stopped, from an older build, or past the 70-minute backstop). On MySQL, a window no longer reports full statement history as left on while another window's recording uses it, and a recording's stop leaves it on while another window is still recording.
- **Desktop UI: the index advisor suggests one index per need on SQL Server, covering what the statement reads.** A statement whose plan carried a missing-index hint got two suggestions on the same key: the statement's covering index and a key-only twin from the hint (SQL Server often leaves the selected columns out of it), and the key-only one could be listed first. The hint now confirms the statement's own read.
- **Desktop UI: the Performance pane's tree, Monitor and Top Queries no longer fail when another session is creating or dropping a database.** On a busy SQL Server, the tree's database list could be chosen as a deadlock victim beside CREATE/DROP DATABASE, and Top Queries failed with "database is in transition" when the plan cache held a statement of a database being dropped. These read-only reads now run again, up to three tries, when the server ends them as a deadlock victim (any engine) or with "in transition".
- **Desktop UI: a chart over a timestamp draws, however many distinct instants it has.** The chart grouped by each distinct instant and bucketed on the client, so past 100 instants it showed `Too many categories (maximum 100)`. A date or date-time dimension now asks the server for period buckets (`groupByGrain`), the coarsest grain first, refined while the span allows (hour, day, month, year). Clicking a point opens the grid filtered to its whole period.
- **Desktop UI: a binary column shows its size and opens in the content viewer; a VARBINARY(MAX) image is no longer printed as base64.** SQL Server reports a MAX column by its bare type name with length -1, and the model read dropped the MAX: `_dbSchema` said `varbinary` and `isLargeValue: false` for `varbinary(max)`. The grid then read the whole image with the page and printed its base64 text in the cell, with no Expand into the image/PDF viewer. The column now keeps the MAX (`dbType` is `varbinary(max)`, `isLargeValue: true`), so the grid leaves it out of the page read and shows a content badge that fetches and opens it on Expand. A text MAX column's `dbType` now names the MAX too (`nvarchar(max)`), but it stays an ordinary column (`isLargeValue: false`): sortable and editable in its cell, as before. A short binary value on any engine (`varbinary(16)`, `binary(8)`) shows its size, "16 bytes", with an Expand, as do the SQL console and foreign-key previews; the byte count no longer counts base64 padding. Generated `CREATE TABLE` text (the desktop UI's DDL view, `bifrost export --format sql|json|markdown`) and the MCP schema description now write `nvarchar(max)` where they wrote `nvarchar`, which SQL Server reads as `nvarchar(1)`.
- **Desktop UI: a pie chart paints each slice its own colour.** Every slice was filled with the first series colour, so the legend could not tell slices apart.
- **Desktop UI: a click on a column header no longer brings up its info card over the rows.** The card's open delay ran out after a sort click, with the pointer still resting on the header. A click on a header, or on any other hover-card trigger in the grid (a foreign-key link, a child-count chip), now closes its card and keeps it shut until the pointer leaves and comes back.
- **Desktop UI: a hovered row's Copy, Edit and Delete buttons no longer cover the row's last cell.** The toolbar floated over the row's right edge, so on a table with child rows its Delete sat on the last cell's **Open in side column** button, and a click aimed at that button opened *Delete 1 row?* instead. The buttons now sit in a narrow column of their own at the grid's right edge. The column stays in view when a wide grid scrolls sideways, and the toolbar covers no other cell at any window size or zoom. From the keyboard the grid stays one Tab stop: **End** on a row reaches its actions, **Enter** goes into them and **Escape** comes back out.
- **Desktop UI: a chart names every category under its bars.** At a dashboard tile's default width a bar, line or area chart dropped x-axis labels that would overlap, so Sales Order by Status showed "Open" and "Shipped" under three bars. Every category now keeps its label: horizontal when it fits, otherwise turned 45° or upright, and a label too long for the axis is shortened with its full name on hover. Only when there are more categories than lines of text fit along the axis are labels thinned; the tooltip still names each bar. This applies in the Charts pane and in dashboard tiles.
- **Desktop UI: two tables of one name in different schemas are told apart in the panes.** `dbo.orders` and `sales.orders` both showed as "Orders" in the Charts, Pivot and Reports table pickers and in the dashboard tiles' table picker, and new dashboard tiles on either were titled alike. A table whose name another schema's table shares now shows its schema: "Orders (dbo)", "Orders (sales)".
- **Desktop UI: a dashboard count or table tile shows the table you choose.** **Add count** and **Add table** always used the first table in the schema, and only a chart tile had a picker, so a count or table tile could not show any other table. In edit mode every tile now has a table picker (focus moves to it when the tile is added), and a count or table tile can show a saved single-table query on that table instead of all its rows. Both are saved with the dashboard; dashboards saved before still open unchanged. Clearing a tile's saved chart or query rebuilds its own configuration and title, so a tile saved with only a reference no longer says "Tile has no configuration."
- **Desktop UI: a pivot, chart or grouped grid on a foreign key names each linked row by its label.** Pivoting Sales Order rows by Customer listed customer ids 1 to 12 where the grid shows customer names; a chart on Customer drew a bar per id, a sankey a node per id, a dashboard table tile printed ids, and grouping the grid by a foreign key listed its buckets as ids. These surfaces hold only the key, so they now look the labels up by key from the linked table, through the label column the grid's cell reads (one lookup for all of them, in batches of 500 keys in a `$filter` variable). Pivot row keys and column headers, chart categories, sankey nodes and grouped buckets read as the grid does; the key stays on the label as its tooltip (`#7`), and two linked rows that share a label each show their key (`Grace (#2)`, `Grace (#3)`), so they are never merged. A chart click, a sankey flow and a bucket still filter by the key. Grouped buckets sorted by key now order by the label shown. A pivot's CSV export prints the labels, and a report's CSV export prints a foreign key as its linked row's label and its column headers as the report shows them (it printed ids and GraphQL names). A label lookup the server refuses leaves the keys showing. Composite foreign keys keep their values.
- **Desktop UI: a foreign key whose value names no row reads as that key, marked "no matching <table> row", never as NULL.** A legacy table's key pointing at a deleted row (catalog.ProductMedia's ProductId 17, linked to Product by its name with no constraint) showed an italic NULL in the grid, hiding the data issue. The grid cell now shows the key with a "no match" badge (screen readers hear "no matching Product row"), and a NULL key still reads NULL. The record dialog's and form runner's foreign-key fields, form subform rows, filter chips, grouped-grid buckets, and the pivot, charts, dashboard tiles and reports (CSV export included) say the same; a key whose target has no key columns shows the key instead of NULL. Declared constraints and links inferred from column names behave alike, and so does a link to a table labelled by its own key (its pivot rows, chart categories, grouped buckets and report cells show keys, and now mark one no row has).
- **Desktop UI: sorting a foreign-key column orders the rows by the label it shows.** Orders sorted by Customer came back in customer-id order under a column of customer names. A foreign-key column whose linked table has a label of its own now sorts by that label (the server's `<link>__<label>` sort member, ordered in the query), then by the key, so rows with the same label keep a stable order. This holds for multi-column sorts, drill-down grids, exports and group members, and for a report band on a foreign key, which prints the label. When the server does not offer the member (introspection turned off), the column sorts by its key as before.
- **Desktop UI: narrowing the window below 768 px closes the table list.** Below 768 px the table list is a drawer over the grid, opened with the sidebar toggle. When a wide window was narrowed, the list stayed open over the grid, because the wide layout always shows it. It now closes when the window crosses 768 px, as it already did when a table was picked at narrow width.
- **Desktop UI: a nested detail level keeps a band of rows.** With a detail panel open, selecting a row one level down could leave a grid about 20 px tall, one row between its toolbar and pager (filmed at 150% zoom, where the toolbar wraps), and on a short window the grid above the detail panel was squeezed to one row, or none. Every grid now keeps its header and three rows below its toolbar, however far the toolbar wraps, and the table area scrolls when the grids don't all fit.
- **Desktop UI: closing the table list moves focus to the grid.** Below 768 px, narrowing the window or picking a table closes the table list; focus on a link or the search box in it fell to the page, so the next Tab started at the top of the window. It now goes to the grid region.
- **Desktop UI: a disabled primary button looks disabled.** On a login that cannot insert, Add kept its blue fill and only its label dimmed, so it read as enabled. Disabled or `aria-disabled`, the filled buttons (Add, Save, Create, a confirm dialog's Delete, the SQL console's and query builder's Run, Save report, Connect, Launch) take the muted surface and text in both themes, hovered or not. The form runner's buttons, which had no disabled look at all, dim too, and the error banner's Retry dims while it retries.
- **Copy as INSERT no longer stalls on a long digit run in a number column.** `@bifrostql/react`'s `sqlLiteral` (behind `rowToInsert` and the grid's Copy as INSERT) tested number text with a regular expression whose digit runs could match in many ways, so a value such as 50,000 zeros followed by a letter took over a second to classify. It now matches each run one way and accepts exactly the same number literals.
- **Desktop UI: a report title made mostly of dashes no longer stalls Export CSV.** The file name trimmed its edge dashes with a regular expression that rescanned every inner run of dashes, quadratic in the title's length. It trims by index now; the names are unchanged.
- **Desktop UI: focus lands in the editor after connecting, however long the schema takes.** The shell looked for the editor's main region for about a second (60 frames) after the connection screen closed, but the editor shows it only once the schema has loaded, which on a cold server takes longer. Focus then stayed on the page itself, so the next Tab started from the top of the window. It now waits until the region appears, and moves on if a placeholder it focused ("Reconnecting…") is replaced; a click or a focus of your own ends the wait. The same applies when a profile switch or transport toggle remounts the editor while focus is in it: focus returns to the editor's region when it is back, instead of staying on the page.
- **Desktop UI: a column's info card opens only on hover.** After the column menu closed, its info card opened from the focus handed back to the menu button and stayed after the pointer left; Escape then closed the card instead of a filter chip's editor. The card now opens only for a pointer over the header; keyboard readers have the same details at the top of the column menu.
- **Desktop UI: the SQL console's Run button says what to do on an empty editor.** It was disabled with no reason given; it is now always enabled, and Run on an empty buffer focuses the editor and says "Type a SQL statement to run, then press Run or Ctrl+Enter."
- **Desktop UI: the form runner's record toolbar and a report's Print / Re-run / Export CSV are one Tab stop each.** Both are named toolbars, which promises arrow keys inside and one Tab stop, but every control was its own Tab stop. Left/Right, Home and End now move along them (the form's Jump to key box keeps its arrows for the caret).
- **Desktop UI: a 375 px window gives the grid more of the screen.** The header, pane buttons, table tools and grid toolbar took about 415 of 667 px before the column headings, and the quick search read "Search Fu". Below 640 px the nine pane buttons are one row that scrolls sideways, the table name shares its line with Home and Add, the grid toolbar's buttons show their icons (their names stay for screen readers and tooltips), and the quick search's placeholder is "Search" (the column picker beside it names the column).
- **Desktop UI: the quick search's Filter button is never a dead control.** With an empty box it was disabled, with no tooltip or hint. It is always enabled: with an empty box it puts focus in the box and says "Type a value to search Name, then press Enter or Filter." (announced, and linked to the box as its description), and its tooltip says what it does.
- **Desktop UI: the grid toolbar is one Tab stop.** Go to record, Refresh, Visualize, Export, Stacked, Group by and Columns were seven Tab stops, so the quick search was 13 Tabs from the first grid cell. The toolbar is now a named toolbar (*Grid tools*) that Tab enters once; Left/Right arrows move along it, Home/End go to its ends, and Shift+Tab back from the grid returns to the control last used. The quick search reaches the grid in 8 Tabs.
- **Desktop UI: the skip link is a skip link to assistive technology.** Its address named `#main`, which no element had, so axe reported it as content outside every landmark on each editor screen. It now names the visible pane's main region by id (`#edit-db-main` on the Data pane), and the axe guard holds the `region` rule on every screen scanned without an open menu.
- **Desktop UI: a 1,000-row page scrolls smoothly.** Every row of a large page was in the page, so 1,000 rows took about a second to render and scrolled at p95 183 ms a frame. A page over 100 rows now renders only the rows near the visible part of the grid, and scrolls at a steady 17 ms a frame (one frame at 60 Hz); the 1,000-row page renders in about 0.2 s. It still reads as one grid: screen readers hear each row's place in the whole result (`aria-rowcount`/`aria-rowindex`), arrow keys, Home/End and Ctrl+End reach every row of the page, Ctrl+C and row selection work on any row, and printing (Ctrl+P) prints every row of the page.
- **Desktop UI: a required field's message names it once, by its label.** Create on an empty Add form read "name is required. name is required." It now reads "Name is required." in the record dialog, the form runner and the grid's inline edit.
- **Desktop UI: short SQLite and PostgreSQL text fields are one-line inputs.** A SQLite `TEXT` or PostgreSQL `text` column (Sku, Slug) opened as a content editor in the record dialog. The server's large-value flag now decides; a stored value that is JSON or markup still opens the content editor.
- **Desktop UI: Go to record says which table it opens.** Its description did not name the table; it now reads "Open a row in Order Lines by its …".
- **Desktop UI: the form runner greys what it won't change, and draws its buttons.** A read-only field kept its required asterisk and looked editable; the asterisk shows only on fields the reader can change, and disabled fields are greyed. A subform's Add, Edit and Delete were bare text and are bordered buttons.
- **Desktop UI: a delete the database will refuse is not offered.** When linked rows block a delete (no cascade), the confirm said so and still offered Delete, which then failed. Delete is disabled with the reason as its description, and Cancel reads Close.
- **Desktop UI: saved queries, charts, pivots, dashboards, reports and forms belong to the database they were saved on.** A chart saved on one quick start was listed on every other database. Saved objects are now kept per connection (a quick start by its schema, a vault entry by its server and database, a connection string by its target without credentials). Objects saved before this change are still listed until they are next saved, which moves them to the open database.
- **Desktop UI: the query builder drops "Saved" after an edit, and names joins by table.** "Saved" stayed beside the name after the design changed. The join list read `dbo.orders.(customer_id) = dbo.customers.(id)`; it reads `Orders.customer_id = Customers.id`.
- **Desktop UI: a SQL error leads with a plain sentence.** The console showed only the driver's text ("SQLite Error 8: 'attempt to write a readonly database'", "42501: permission denied for table customers"). A refusal of a known kind (read-only database, missing table or column, syntax, and the refusals the grid already words, such as permission denied) now leads with a sentence, above the database's own words. The bridge's error body carries it as `summary`.
- **Desktop UI: a quick search that cannot run says so.** On Price, ">100" after a search for 5.42 left the 5.42 filter in place with no word. Every refusal now says why, that the rows shown are still from the last search, and, for a comparison, to use the column's filter. A column's number filter given text that is not a number says no filter is applied.
- **Desktop UI: a printed grid is readable.** Headers printed as letter stacks ("I/d", "Ema/il"), emails split mid-word, and each row printed its "Open in side column" buttons, content expanders and the child-count chip's icon. On paper the grid now breaks headers only between words and a value only when one word is wider than its whole column, prints at a size that fits a dozen columns on a portrait sheet, shows a child count as its number, and hides every control a cell draws beside its data.
- **Desktop UI: a printed report keeps each group heading with its rows.** A heading such as "country: Brazil" could print alone at the foot of a page, its rows on the next. A heading now stays with its first row and a subtotal with its last.
- **Desktop UI: reports, charts and pivots name columns as the grid does.** Report headers, group headings and totals printed `customer_id` and `ordered_at`, and the Charts, Pivot and Reports pickers listed the same raw names. They now show each column's label ("Customer Id", or its `label` metadata), and a report shows a foreign key as the linked row's label (the customer's name or email) instead of its id. A composite foreign key, or a target named only by its key, keeps the key. The pivot's aggregate picker reads "Sum" and "Average" instead of `sum` and `avg`. Option values and saved definitions still use the GraphQL names. The report's CSV export is unchanged.
- **Desktop UI: dashboard tiles say what they show, and charts on a date read by period.** New tiles were titled "Chart tile", "Count tile" and "Table tile" over a bare number. They are now titled for their table and measure ("Count of Audit Log by Happened At", "Count of Audit Log", "Audit Log"), the count is labelled, and a table tile's columns carry their labels. A new chart groups by a yes/no, date or text column rather than the key. A chart grouped on a date or date-time column drew one height-1 bar per instant under a raw "2025-01-09T11:00:00"; it now groups them by hour, day, month or year (whichever shows the spread) under readable labels, adding counts and sums and keeping minimums and maximums, and a click drills to the rows in that period. An average cannot be merged, so a chart with one keeps a bar per value, labelled as a date.
- **Desktop UI: the query builder, ER diagram, charts, pivot, dashboards and form builder use the app's controls and type size.** The query builder's and form builder's buttons used an inline style of their own and rendered at 16 px against 13 px elsewhere; the ER diagram's Table select, N-hop box and Export PNG were native controls, the N-hop box with no visible border; charts and pivot mixed native selects, 16 px text and labels on different baselines. Every secondary pane now takes its buttons, selects and text boxes from the shared set (`.bifrost-btn`, `.bifrost-control`, and a `.bifrost-controls` region class for bare elements) and its text at the grid's 13 px, in both themes. The pivot's chosen rows are chips, and a chart measure is one captioned group. The ER diagram's canvas, controls and minimap take the theme's colours instead of React Flow's neutral grey.
- **Desktop UI: one column info card at a time.** Clicking one header's label and then straight on the next left both headers' info cards open, stacked over the first rows, after the pointer had moved away. A card now opens only while its header is still hovered or focused.
- **Desktop UI: sorted and filtered headers keep their labels, and dates fit their column.** A filter mark and a sort number beside the arrow took about 36 px of a 150 px header, so a sorted, filtered *First Name* read "First…". The sort number now sits on the arrow and a filtered column's menu button shows the filter mark in place of its chevron (named "Filtered" for a screen reader). Date-time columns start 190 px wide, so `Jan 12, 2025, 10:42 AM` is no longer cut off.
- **Desktop UI: a calmer first screen and session bar.** The welcome screen's Connect card had an emoji gear beside the drawn play icon; warnings (version mismatch, untrusted certificate, profiles unavailable) used a ⚠ character that Windows draws as a colour emoji. They are drawn icons now. The header no longer shows a disabled *Profile: Database (raw)* select on a connection with one profile (the picker appears when there is a choice, or to say profiles could not be loaded). The transport switch is labelled *Transport*, sits after the theme switch, and shows its status dot only for the binary transport, the one with a connection to report.
- **Desktop UI: the SQL console's editor fills its box, and results read like the grid.** The editor's border wrapped only the first line, leaving an empty band above Run, and Run was 16 px text beside 13 px controls. The editor now fills the resizable area and Run is the panes' shared primary button. Result cells use the grid's formatting: NULL is the grid's muted italic NULL (apart from the text `'NULL'`), date-times read `Jan 1, 2025, 7:00 AM`, booleans are the grid's tick and cross (SQLite's 0/1 in a BOOLEAN column included), and money drops its padding.
- **Desktop UI: a notification never covers the pager.** The save toast sat in the window's bottom-right corner, on top of the grid's page size and Next/Last buttons for its few seconds. Notifications, and the shell's own notice for Copy DDL and native saves, now stack above the pager while a grid shows one.
- **Desktop UI: a column's info card leaves out what the schema does not set.** Hovering a REAL or text column showed *Max Length*, *Min* and *Max* rows with nothing beside them: `_dbSchema` sends an unset length or bound as `null`, and the card only skipped a missing one. The record dialog's number range hint had the same gap and left an empty line.
- **Desktop UI: the grid's header, filter chips and quick search stay whole when every grid tool is in use.** With a header filter, two sort keys and the read-only notice at once, a filtered column that was the second sort key read "Ti…" at the default width; its header now spaces the filter mark, arrow and rank tighter so a short label fits. A chip's own button was 20 px tall and is now a 24 px target, like its remove button. With a quick search active on a narrow window, the search box's Clear button was cut off under Home (640px) or past the window's edge (375px); the search box now moves to its own line instead of shrinking below its controls.
- **Desktop UI: text on blue and red buttons stays readable.** The SQL console's selected completion was near-white on `#3b82f6` (3.5:1, under WCAG AA's 4.5:1); it and the query builder's Run button now use the darker fill and the same white text as every other filled control. The data grid's "unsaved rows" count and the record dialog's near-limit character count were amber text that was too light to read on a light background (2.1:1 to 3.2:1); they are a darker amber there.
- **Desktop UI: the record dialog flags a value a column cannot take as it is typed.** Typing `12abc` into Add's Credit Limit showed nothing until Create, while the grid's inline edit refused it at once. A non-empty value is checked on every change; an empty required field still waits for blur or submit.
- **Desktop UI: dates read the same on every engine and surface.** The PostgreSQL grid showed `timestamp`/`timestamptz` columns as raw `2025-01-01T07:00:00` (Postgres sends them as GraphQL `String`, and only SQL Server and MySQL spellings counted as date-times), and reports, pivots and dashboards showed every timestamp raw. They read as the grid does (`Jan 1, 2025, 7:00 AM`). A SQL Server `timestamp` (rowversion) is no longer read as a date. The SQLite quick starts (Blog, Classroom, CRM, E-commerce, Org Model, Project Tracker) declare their timestamps `DATETIME`/`DATE` and their flags `BOOLEAN` instead of `TEXT`/`INTEGER`, so they read as dates and ticks like every other engine; a database created from an older quick start keeps its declared types.
- **Desktop UI: long text reads in the grid on MySQL and SQL Server, and NULL reads NULL.** MySQL TEXT/LONGTEXT and SQL Server `nvarchar(max)`/`ntext` columns were left out of the grid's page read, so every row, NULLs included, showed the same italic "content" badge. Large text is now read with the page and shown inline, truncated, with the expander; only large binary values (blob, bytea, `varbinary(max)`) are still fetched on demand. A page of large text costs its full payload, as PostgreSQL and SQLite `text` always did.
- **Desktop UI: filling a money or decimal field in one go replaces its value.** Autofill, dictation, assistive tools and Playwright's `fill()` focus a field, select its text and insert the new value at once. The field swapped its display text (`10.00`) for its edit text after that selection, so the insert appended: filling 575 over 10 saved 10,575.00. The swap now happens in the focus handler itself; a focus that is not a pointer press (Tab, a script, autofill, assistive input) selects the whole value, so what arrives next replaces it, and a click still leaves a caret. A focused field also reads `575.00`, not `575.0000`: trailing zeros are trimmed back to the places the grid shows.
- **A foreign key names its row by a column that identifies it, or by its key.** With no column called name/title/label, `_dbSchema.labelColumn` took a table's first text column, so the desktop UI's Order Lines showed each order as its status ("paid", "cancelled") in the grid, pickers, delete confirm and breadcrumbs, with nothing to tell the orders apart. The fallback now takes only a text column that identifies a row (a name like `full_name`, `email`, `sku` or `order_number`, a unique column, or any text column of a lookup table); otherwise the row is named by its key. The server-rendered form select (`ForeignKeyHandler.GetDisplayColumn`) makes the same choice instead of keeping its own list.
- **Desktop UI: saved queries, charts, pivots, reports, dashboards and forms keep one name each.** Saving a new one under a name already saved added a second entry with the same name. It now asks to replace the saved one (and writes over it), and renaming onto another's name is refused. Deleting a dashboard or a form now asks first, as the other panes already did.
- **Desktop UI: the query builder marks a result from an older design.** After a table was added or a criterion changed, the SQL preview and rows of the previous run stayed on screen as if current. They now dim under "The design changed since this ran" until the next run, and Visualize waits for it.
- **Desktop UI: fewer accessibility findings.** The editor's table toolbar is no longer a second banner landmark beside the app header, the provider, connection and quick start screens have an h1, and the ER diagram's React Flow attribution link is readable (it was #999 on translucent grey).
- **Desktop UI: Retry and Dismiss on a connect error keep keyboard focus.** Retry cleared the error while it ran, which removed the focused button: when the retry failed again, focus was on the page body. Retry now stays in place ("Retrying…") and says when the retry failed; Dismiss moves focus to the screen.
- **Desktop UI: the keyboard path to the data is short.** "Skip to table data" ("Skip to main content" on the other panes) is the first Tab stop instead of the 13th, and the table list is one Tab stop: arrow keys, Home and End move through it, and ArrowRight reaches a table's actions menu. Quick search to the first grid cell took 27 Tabs on the Blog quick start.
- **Desktop UI: the data grid is named for its table.** A screen reader announced an unnamed grid; it now reads "Customers, grid".
- **Desktop UI: an open dropdown list no longer leaves the page focusable behind it.** With a styled select open (the grid's Group by, filter operators, rows per page), the page behind was hidden from screen readers with `aria-hidden` but its buttons stayed in the Tab order (axe `aria-hidden-focus`, serious). The page is now `inert` while the list is open and comes back, with focus on the select, when it closes.
- **The editor's delete confirm says what the delete will do to linked rows.** It counted the rows in other tables that link to the row but said they might be deleted, unlinked or the delete refused. `_dbSchema` joins now carry `onDelete` (`CASCADE`, `SET NULL`, `SET DEFAULT`, `RESTRICT`, `NO ACTION`, one spelling on SQL Server, PostgreSQL, MySQL and SQLite; null for a link that is not a database key), and the confirm says "4 Orders will be deleted too" or that the database will refuse the delete. `DbForeignKey.OnDelete` and `TableLinkDto.OnDelete` carry it in the model.
- **The query builder's own refusals are the caller's error.** "Query must include at least one table." and the builder's other spec refusals came back from the desktop UI's `/_bridge/build-sql` and `build-and-exec` as HTTP 500, logged at Error and as console errors. They are now 400 and logged at Debug; a refusal wrapping a database fault stays 500.
- **A foreign-key refusal says which side it was on, in the editor's labels.** Deleting a customer that orders still reference answered the same sentence as an order naming a missing customer, with raw table names and broken grammar ("each orders record's customer_id must match an existing customers record"). A delete now reads "This Customers record is still referenced by Orders (Customer Id). Delete or reassign those Orders first." and a write "Customer Id must match an existing Customers record." on PostgreSQL, SQL Server and MySQL; a column's `label` metadata is used where set. `extensions.columns` is unchanged. `DatabaseConstraintViolation.RowStillReferenced` tells a host mapper the side. A unique refusal names its columns by label too ("A record with this Sale Price already exists.", was "sale_price").
- **The Add dialog validates like Edit and lists fields in column order.** Add showed the browser's own "Please fill out this field" bubble, one field at a time, and grouped fields by kind, so Price, Stock, Is Active and Category came before Name. Both dialogs now show each refused field's message under it and focus the first, and list fields in the table's column order (a long-text field spans the dialog's width).
- **Desktop UI on a phone-width window (375px).** The opened table list was a 240px column that left the grid 135px, with its toolbar running off the right edge. Below 768px it is now a drawer over the grid, and picking a table closes it. The quick-search box and the SQL console's history picker no longer run past the window either.
- **A self-referencing foreign key's header says "Parent" once.** A column already named for its parent, such as `parent_category_id`, was headed "Parent Parent Category Id" in the grid and the detail panel, and a header too long for its column painted over the next one. The role word is added only when the label lacks it, and a long header now ends in an ellipsis inside its own column.
- **Desktop UI: the connection error banner no longer covers the screen.** The banner floated over the top of the window, so on the welcome screen it covered the logo and the first words of the message under it. It now sits at the top of the screen and pushes the screen down, and stays on screen when you scroll.
- **Desktop UI: dashboard tiles no longer pile their controls on the title.** A tile's saved-chart picker, drag handle and Remove sat on top of its title ("Chart tiBuilt-in config"), the resize button covered Remove, a chart wider than its tile lost its right edge and x-axis, and a table cut off its last row. Title and controls now share a wrapping header row, and the content fills the rest of the tile and scrolls; a chart takes the tile's size. Chart legends and tooltips name a series "Sum of total" instead of its data key "sum:total".
- **Printing the data grid prints the grid.** Printing printed the screen: the table list, the toolbar, checkboxes and pager, in dark-theme colours, and only the rows that fitted the grid's scroll box. Now only the table's name and its rows print, ink on white, the header repeating on each sheet. Print covers the page on screen, and the printout opens with which rows it holds ("Printed rows 17–32 of 252, page 2 of 16, with the grid's sort and filters"). Any other desktop pane also prints ink on white instead of the dark palette.
- **Desktop UI: a printed report numbers its pages.** Every page of a printed report read "Page 0 of 0": the count came from an in-page element, where browsers have no page total. The page number now prints in the page margin (top right for a header page number, bottom right for a footer one) as "Page 2 of 5". The screen still shows "Page 1 of 1".
- **Desktop UI: report totals are named for a reader.** Report subtotals printed internal keys ("country: subtotal _count.count: 21"), the grand total the same, and a NULL group's heading was a bare "country:". They now read "Country: Brazil subtotal Count: 21, Sum of Credit Limit: 4,210.00" and "Total Count: 252", using the columns' labels, and a NULL or empty group is headed "(blank)".
- **Desktop UI: the report's Print, Re-run and Export CSV are buttons.** They rendered as plain text spread across the report header, and the run time was a raw ISO instant ("2026-12-07T23:05:15.904Z"). They are now the pane's buttons in one toolbar, and the time reads in your locale ("Dec 7, 2026, 11:05 PM").
- **Staged grid edits are asked about before the desktop UI drops them.** Inline cell edits staged in the grid (not yet saved with Save all) were lost without a word on Disconnect and About, and on a transport toggle, a profile switch or a drill into a table from a chart, the ERD or a dashboard, all of which restart the data editor. Each of those now asks first while edits are staged ("staged grid edits"); Cancel keeps them. The embedded editor reports them through its new `onUnsavedChange` prop.
- **Disconnect asks before it drops unsaved work.** In the desktop UI, Disconnect (and About, which also leaves the editor) threw away the SQL console's text, an unsaved query-builder design and an unsaved form design without a word. With unsaved work it now asks first, naming what would be lost; Cancel keeps you connected with the work intact. With nothing unsaved it is still one click.
- **A host started without a connection no longer logs a stack trace every few seconds.** The deferred-outbox release loop and the retention purge loop run on every host and logged "pass failed" at Error, with a `ConnectionNotConfiguredException` stack trace, on every pass until a database was chosen: the desktop UI's log was full of them before the user connected. Both now wait quietly (Debug) until a connection exists, like the CDC outbox dispatcher. Any other failure is still an Error.
- **Desktop UI: opening a table sends its read once.** The grid fits its page size to its height, but its first read went out at the 50-row default and the fitted size replaced it a frame later, so every table open (and every drill-down level) sent two reads and aborted the first. The grid now waits for its size before reading. The shell's startup also sent `/api/health` three times (the welcome footer, the startup-connection check and the health poll); callers that ask at the same moment now share one request.
- **Desktop UI: an unreachable saved server fails the connect fast, with the reason and a Retry.** Connecting to a vault server that was down "succeeded", opened an empty editor, and spun for about 16 seconds (the driver's connect retries) before a message that blamed the connection string. The connect now reaches the server first (5 seconds at most), answers with the reason ("the connection to 127.0.0.1:51999 was refused"), keeps the previous connection bound, and the banner offers Retry. The editor's schema error also offers Retry.
- **A read-only database login's write says permission denied.** A write the database refused for the login's privileges came back as the generic `DATABASE_ERROR`. It is now `PERMISSION_DENIED` with fixed text ("Permission denied: the database login this connection uses is not allowed to do this."), on PostgreSQL (`42501`), SQL Server (229, 230, 262), MySQL (1142, 1143, 1044) and SQLite (`SQLITE_READONLY`, `SQLITE_AUTH`). pgwire answers it `42501` and gRPC `PERMISSION_DENIED` (it was `INTERNAL`, which clients retry).
- **A foreign key on PostgreSQL, MySQL or SQLite shows the parent's label column again.** `_dbSchema.labelColumn` falls back to a table's first text column, but the type check knew only SQL Server's spellings. PostgreSQL's `character varying` and `character`, MySQL's `tinytext`/`mediumtext`/`longtext` and SQLite's declared `VARCHAR(100)` did not count, so a Postgres order showed its customer's `notes` instead of `full_name`. Every engine's text type names now come from one list, which label detection, enum tables, foreign-key text joins, chat and full-text column checks, model validation and connector schemas all read.
- **Desktop UI: a table with a relationship to a view that has no primary key opens.** The editor selected a literal `id` on the view ("Cannot query field 'id' on type 'sensor_reading_stats'"), which failed the whole grid. It now selects the relationship's own columns.
- **Desktop UI: a SQL console error is the caller's error, with its line.** `/_bridge/exec-sql` and `/_bridge/build-and-exec` answered a statement the database refused with HTTP 500 and logged it as a failure, and the console labelled every error "error at offset 0". It is now a 400, logged at Debug, carrying PostgreSQL's position or SQL Server's line, and the console shows "error at line L, column C". An unreachable database stays a 500.
- **Desktop UI: `/api/health` names the active database however it was connected.** `database` was filled only for the command-line connection, so a SQLite file or a vault server connected in the UI read `"database": null` beside `connected: true`. Only the name is sent, never the connection string.
- **A duplicate value or a broken relationship names its field.** With no `constraint-messages` entry, a unique refusal said "A conflicting record already exists." and a foreign-key refusal the generic sentence, so a form could not say which field to fix. A unique refusal now names its key's columns ("A record with this email already exists.") and a foreign-key refusal its relationship ("This change breaks the link between orders and customers: each orders record's customer_id must match an existing customers record."). Both carry `extensions.columns`, so `@bifrostql/react`'s `fieldErrors` puts them under the field. This works on PostgreSQL, SQL Server and MySQL, and for SQLite's unique violations (SQLite names no foreign key). A table or column the caller may not read is never named: the answer stays generic. SQL Server and MySQL unique refusals now also carry `extensions.constraint`. `DatabaseConstraintViolation.ColumnNames` carries the columns SQLite reports.
- **The desktop UI and the embedded editor work from the keyboard and with a screen reader (WCAG 2.2 AA).** An axe-core pass over every key screen now fails the E2E suite on any serious or critical violation, and it reports none. What changed for a user:
  - Every control has a name: the quick-search column picker and box, the filter operators and values, bulk edit, the content editor, and the icon-only buttons. A sidebar table link reads "Customers 3 columns, 1,250 rows, 1 foreign key", not its glyphs.
  - Resize handles (sidebar, detail panel, SQL editor, form builder, saved queries, and each grid column) are separators with their current size, and move with the arrow keys; Enter on a column handle fits the column to its content.
  - The grid is one Tab stop, following the ARIA data grid pattern: arrow keys move between cells, Home/End and Ctrl+Home/End jump to the row's or the grid's ends, Enter or F2 goes into a cell's links and buttons, and Escape comes back to the cell. It reports "row 52 of 1,251" across pages, marks the selected row, and announces its keys on each cell: Enter selects, E edits, Delete removes, and F2 edits the focused cell in place (or the row's first editable one). A "Skip to table data" link jumps past the toolbar and the table list.
  - Focus never drops to the top of the page: closing a dialog returns it to the row or button that opened it (or to the grid or the pane if it is gone), in the desktop panes' own confirm and prompt dialogs too, and connecting puts it in the editor.
  - The detail panel's related tables are tabs: arrow keys move between them, and the side-column button is always visible.
  - A refused save (a constraint, a duplicate key) and every load error are announced, and the full reason wraps instead of being cut off. The character counter announces only the last ten characters and the limit, not every keystroke.
  - Text on filled buttons and muted text reach 4.5:1 in the dark theme, each screen has one main landmark, the window title names the screen, table and pane, an open menu no longer hides the page from assistive tech, and animations stop under the OS "reduce motion" setting. At 375px or 200% zoom the table name is no longer cut to "Cust".
- **Embedded editor themes have two more tokens, `--ui-primary-fill` and `--ui-destructive-fill`.** They paint filled buttons, checkboxes and toggles under `--ui-*-foreground` text and default to `--ui-primary` / `--ui-destructive`, so an existing theme looks the same. Set a darker shade when your brand colour is too light for white text (see the embedded editor guide).
- **A text search on a Postgres timestamp, uuid or enum column works.** These columns are typed `String`, so the editor's quick search sent `_contains`, and Postgres refused the read ("operator does not exist: timestamp without time zone ~~ text"); the grid showed a generic database error. The pattern operators (`_contains`, `_starts_with`, `_ends_with`, their `_i` and `_n` forms, `_like`) now match such a column's text, the same text a read returns. The visual query builder's `_contains` matches the same way. Native text columns are compared as before (UI-009).
- **JSON export keys rows by column name.** Download JSON (grid and table list) keyed each row by its display label (`"Customer Id"`), and two columns sharing a label collapsed into one key; it now uses the column names a query returns. CSV keeps the labels as its header row (UI-020).
- **Visualize charts the rows the grid shows.** A grid narrowed by the header quick search sent only its column filters to the chart, which then counted the whole table; the chart now gets the quick search too (UI-018).
- **Grid rows: long text, row count.** A long or multi-line text cell opens in a multi-line box from its start (Shift+Enter adds a line, Enter saves) rather than a one-line input scrolled to its end. The footer shows the matching row count beside the page (UI-021, UI-023).
- **Group by offers sums of amounts, not keys.** The sum picker offered keys, identities and foreign keys ("Sum Id", "Sum Customer Id"); it now offers only the other numeric columns (UI-017).
- **A drilled grid says what it is limited to; an unknown table says so.** Opening a product's tags from its tag chip showed a Tags grid with nothing saying it held only that product's tags; it now reads "Tags linked to Products #3" with a Show all link. The row action buttons no longer jump to the top-left of the page when their row leaves the grid. `/no_such_table` shows "There is no table named …" with a link back, not a humanized "No Such Table" heading (UI-014, UI-022).
- **The quick search says what it searches and why it did not.** The box now reads "Search Name, then Enter" for the chosen column, which starts on the table's label column (else its first text column) instead of the numeric key. A term the column cannot take ("abc" in Id) says so under the box instead of leaving the old filter on screen, and Filter with an empty box clears the search (UI-012).
- **The delete confirmation counts the rows that link to the row.** "Delete 1 row?" said nothing while the database deleted an order's items (ON DELETE CASCADE) or unlinked a category's products (SET NULL). The confirm now lists, per linked table, how many rows point at the rows being deleted, and says the database's foreign keys decide whether they are deleted too, unlinked, or block the delete (UI-007).
- **Staged grid edits are checked when committed and are not lost on a table switch.** An inline cell edit is checked against its column before it is staged: `12,50abc` in a decimal or `3.7` in an integer column keeps the cell editor open with the server's own sentence ("price must be a number.") instead of staging a row that made Save all fail for every staged row. Switching to another table from the sidebar while edits are staged asks "Discard unsaved changes?" first (it dropped them silently), and closing the window warns. A nullable number or date cell offers "Set NULL" like nullable text, and clearing one stages NULL rather than an empty string the column refuses (UI-003, UI-004, UI-010).
- **Add leaves a column's DEFAULT to the database.** The record dialog's Add wrote `false` over a NOT NULL boolean declared `DEFAULT TRUE` (a Postgres customer added with only a name and email stored `is_active = false`), and marked every NOT NULL column required, a DEFAULT included, so `created_at` or `country` had to be invented by hand. A NOT NULL column the database fills (the server's `required: false`) is now optional on Add, shows "Database default" until edited (a boolean offers "(database default)" / Yes / No), and is left out of the insert while blank, so its DEFAULT applies on every engine. The Run form and its subforms follow the same rule, and a form generated by the form builder no longer marks such a column required (the builder schema carries `required`). Edits still require every NOT NULL column (UI-002, UI-008).
- **Typing over a money or decimal field replaces its value.** Tabbing into a `money` / `decimal` field in the record dialog or the Run form and typing appended to the stored value instead of replacing it: `600` over `575.00` saved `575.0001` on SQL Server, and a CRM invoice amount of `3,480.50` became `3480.56`. The field swaps its at-rest text for the stored value on focus, and that swap dropped the selection Tab had made; it now selects the whole value again (UI-001).
- **A form names a linked row by its label, and shows money as the grid does.** In the desktop UI's Run form, a foreign-key field held the bare key (an order's customer read "8") and a money field the stored text ("575.0000"). A single-column foreign key is now a dropdown named by the linked row's label column, the one the grid's foreign-key cell shows (a subform's rows show it too: an order line's product reads "Drip irrigation kit", not "9"), and a `money` or `decimal` field reads "575.00" until you click into it, when it shows the stored value to edit; only what you type is saved. The editor's record dialog shows money the same way.
- **The query builder and SQL console show money as the grid does.** Their result table listed a `money` or `decimal` column as the driver returned it ("575", "92.5") beside a grid that reads "575.00" and "92.50"; it now goes through the same number formatter. CSV and JSON exports keep the stored values.
- **The drill breadcrumb names a row by its label.** Drilling from a customer to its orders read "Sales Order from Customer #8"; it now reads "from Customer Ashgrove School" when the table has a label column, and keeps `#8` for a table labelled by its key.
- **Run form works on a database whose column names are not already GraphQL names.** The desktop UI's form builder saves database column names (`OrderId`), and the form runner looked fields up by GraphQL name (`orderId`), so on a PascalCase SQL Server schema Run form showed "This form has no fields that match the current schema." The runner now binds a saved form's fields, subform columns and widget hints to the schema's field names, whichever way they are written.
- **A foreign-key cell shows its row when the linked table is labelled by its own key.** With `dbo.SalesOrder { label: OrderId }`, an order line's order column was blank in the desktop UI's grid; it now shows the order's number, as it already did for a label column that is not the key.
- **The desktop UI's query and form builders are readable in its dark theme.** The query builder's table cards, the form builder's preview and control pickers, the result grid header and a few smaller surfaces painted white or near-white under the app's light text, so table and column names were close to invisible. They now use the app's dark palette like the rest of the desktop UI.
- **The desktop UI names a column by its `label` metadata.** `dbo.SalesOrder.OrderDate { label: Ordered }` now heads the editor grid's column, its filter picker, the edit form and the form builder's generated field "Ordered"; before, every one showed the humanized column name ("Order Date") and the label, which `_dbSchema` publishes to every caller, went unused. A column without a label keeps its humanized name. The query builder's bridge schema (`get-builder-schema`) carries each column's `label`, and `@bifrostql/react` exports `columnLabel(column)`, the rule every client surface uses.
- **A SQL Server model load no longer drops tables while another session creates them.** Since v0.4.43 the schema read used `WITH (NOLOCK)` on the catalog views to avoid deadlocking with DDL. A dirty read scans a large system table in allocation order, and when a concurrent `CREATE TABLE` split a page it could move rows behind the scan, so the read never saw them. A table nobody had touched could then be missing from the model, with no error. The read now runs under READ COMMITTED again. A read chosen as the deadlock victim (error 1205, issue #80) runs again after a short backoff, for up to 30 seconds. A read that is still losing then fails the load with the same message, and the next request loads the model. The login grants probe (read-only awareness) reads the catalog the same way: it no longer leaves a table's grants unknown when concurrent DDL moves its row, and a probe chosen as the deadlock victim runs again instead of leaving every table's grants unknown.
- **Adding the RESP, pgwire or LDAP front door no longer unbinds the host's HTTP port.** Each adapter declares its listener in code, and Kestrel treats a code-declared listener as replacing the hosting URLs (`UseUrls`, `ASPNETCORE_URLS`, `--urls`), so a host that set its HTTP port that way (the `dotnet new bifrost` template with `--urls`) lost its GraphQL endpoint as soon as it called `AddBifrostResp`, `AddBifrostPgwire` or `AddBifrostLdap`. Kestrel logged "Overriding address(es)" and served only the protocol port. The hosting URLs now bind beside the protocol listeners, as they already did for gRPC. `Kestrel:Endpoints` configuration was never affected.
- **Stopping the host no longer waits out its shutdown timeout while a gRPC reflection stream is open.** Server reflection reads until the client completes the stream, and Kestrel waits for open HTTP/2 streams on stop, so an idle reflection client held every stop for the whole `HostOptions.ShutdownTimeout`. A stopping host now ends the stream between requests, after the response being written.
- **The desktop UI no longer keeps compound-key connection-string secrets in web storage.** The recent-connections list (localStorage) and the active session (sessionStorage) redact a connection string's `Password` and `Pwd` before saving, but matched key names exactly, so `SSL Password`, `CertificatePassword`, `SshPassword` and `SshPassPhrase` values were stored in clear text. Any key containing `password`, `passwd`, `passphrase`, `pwd`, `secret` or `token` is now redacted, and stored entries are rewritten on the next load. The server-side error scrubber now also masks `PassPhrase` values.
- **An S3 request path can no longer forge a server log line.** The S3 front door's error logging wrote the decoded request path, so `%0D%0A` in a path became a real line break in the log. The path is now logged in its escaped form (`/bucket/col/1%0D%0A...`).
- **Client text no longer reaches server logs raw.** A desktop UI vault-connect name, a native-bridge request id, a binary WebSocket `Origin` header, an LDAP critical-control OID and the pgwire, RESP and LDAP protocol-error and query-failure messages (which can quote the caller's bytes) were logged verbatim, so a CR/LF in them could end the log line and start a forged one. They now go through `BifrostQL.Server.Logging.LogText.Escape`, which writes control characters as `\uXXXX`, cuts text past 200 characters with a count of what was dropped, and logs null as `(null)`. Host and plugin code can use it for its own request-derived log values.
- **`bifrostui vault add <name> --vault <path>` works.** The `--vault` option was declared on the root command only, so it was accepted before `vault` (`bifrostui --vault <path> vault add ...`) and refused after it with "Unrecognized command or argument", the order the headless banner and error messages suggest. Every `vault` subcommand (`add`, `list`, `remove`, `export`) now accepts it in either position.
- **The desktop UI's About page no longer reports a false version mismatch, and Escape closes it.** The SPA took its version from a private `package.json` that was never bumped (0.1.0), so every build showed "Version mismatch" beside host 0.4.x. It now carries the host's `<Version>` from `BifrostQL.UI.csproj`, the project it ships inside, so a mismatch means a stale SPA again. Escape returns to the view About was opened from, as Back does.
- **The desktop UI's connection form gives one reason for a failed test.** Test Connection on a SQL Server, PostgreSQL or MySQL form could not test anything (the host checks a server login when Connect saves it to the vault), yet it answered "Connection failed. Check your settings and try again." under a banner saying "Use Connect to save credentials and validate this server." Test is now offered for SQLite only, and its result shows the host's own message: "Opened /data/app.db", or "No SQLite database file at /data/app.db. Check the path, or tick "Create new database at this path"." in place of the driver's "SQLite Error 14: 'unable to open database file'" (Connect gives the same reason). The database-list refresh button is named "Load databases from server" for screen readers instead of its ↻ glyph.
- **Quick Start no longer creates an empty "Full dataset" database.** Org Model and Membership Manager ship sample data only, yet the desktop UI offered "Full dataset" for them and the host ran the schema, skipped the missing seed and reported "Quickstart database created successfully" over empty tables. The picker now disables "Full dataset" for those templates (falling back to sample), and `/api/database/create-quickstart` refuses a size a template does not ship with "The org-model quickstart has no full dataset. Choose: sample." The welcome card counts the templates it offers ("Choose from 8 example databases") instead of naming five.
- **Quick Start shows which template is selected.** Hovering a card lit the same gradient strip as selecting it and the keyboard focus ring used the selection's accent, so the Blog card (under the pointer) and a focused card both looked chosen when nothing was. The selected card now carries a "✓ Selected" badge, hover and focus no longer imitate selection, and the disabled Launch button says "Choose a template above to launch it."
- **A Quick Start database is named by its template.** The desktop UI's header and recent-connections list read "QuickStart - ecommerce" and "QuickStart - sqlite-advanced" (the IoT Sensors template); they now read "E-commerce (Quick Start)" and "IoT Sensors (Quick Start)".
- **The desktop UI's editor start page has no "(Select)" bar.** Before a table was chosen the top bar read "(Select)" beside a disabled back button; it now stays empty until there is a table or history to go back to.
- **Record dialogs read "New row in Customers" and "Customers: Søren Perlman".** The desktop UI's add dialog used the plural table label as if it named one row ("New Customers") and the edit dialog put a space before its colon. The record-not-found message and the form runner's delete confirmations had the same plural wording and are fixed too.
- **Totals over money read like the money they add up.** The desktop UI's pivot cells and the editor grid's Group by totals showed a sum over a `money` or `decimal` column as "2,755.8" beside cells reading "575.00"; they now keep the column's two decimals ("2,755.80"). `@bifrostql/react` exports the rule as `formatMeasureForDisplay(value, column)`.
- **The desktop UI's header keeps Disconnect beside the logo, and its panes stop painting light boxes on the dark page.** The header is two rows: brand, connection, profile, transport, About and Disconnect on top, the nine pane buttons below; at 1440px Disconnect no longer wraps alone under the logo. The query builder's ambiguity and drift notices, its error box, the saved-query highlight and About's version warning used light-theme colours (`#fffbeb`, `#fef2f2`, `#eff6ff`, `#fef3c7`) and dark red text; they now take status tokens from the dark palette, and no component outside the ER diagram carries a colour literal.
- **Desktop UI: a pane keeps its state when you switch away and back.** Every pane you have opened stays mounted behind the active one, so the query builder's design, the SQL console's text and result, and an unsaved chart or report survive a trip to another pane. Saved-object lists (charts, pivots, dashboards, reports) re-list when their pane returns to the front.
- **Desktop UI: the Reports pane can make, edit and delete reports.** It could only run reports saved elsewhere. A printed report is black on white, without the app shell around it, and runs past one screen.
- **Desktop UI: a dashboard Table tile shows rows.** Every Table tile failed with "Cannot query field ... on type '<table>_paged'": it selected the columns outside `data { }`.
- **Desktop UI: the SQL console keeps a history** of the statements you ran (pick one to put it back in the editor), says when a result stopped at the row cap, closes the autocomplete list on Run, names the editor for screen readers, lets the result grid scroll from the keyboard, and highlights SQL in colours that meet 4.5:1 contrast. Long cell text is cut with an ellipsis and shown whole on hover.
- **Desktop UI: in-app dialogs replace the browser's `prompt` and `confirm`** for saving, renaming and deleting saved queries, and for exports capped at the row limit.
- **Desktop UI: charts say what an incomplete chart still needs** ("Choose a column for the Sum measure.") instead of leaving the previous chart on screen or saving with "Invalid chart definition.". Saved charts and saved pivots can be deleted. The pivot's too-many-columns error no longer repeats its advice.
- **Desktop UI: the ER diagram follows the dark theme.** Tables are no longer white cards on the dark canvas; a table with no primary key says so instead of "PK —"; many-to-many labels are no longer clipped by the nodes beside them.
- **Desktop UI: the query builder names tables and operators in words** ("Add Customers", "= equals" instead of "Add dbo.customers", "_eq"), keeps its canvas from collapsing under the criteria grid, and draws a readable PK badge.
- **Desktop UI: the run form's navigation says what it does.** The buttons read First, Previous, Next, Last, Refresh and Close instead of emoji glyphs; the position reads "Record 3 of 60" or "Record with key 62"; the form builder behind the runner is hidden from screen readers and the tab order; subform grids name their actions column.
- **Desktop UI: the data grid's pane button says "Data"**, not "GraphQL" (there is no GraphQL console). Chart, pivot and dashboard toolbars use the same controls and font as the rest of the app.

## 0.4.43 — 2026-12-06 (read-only column refusal, binary idempotency, reload and shutdown fixes)

Tag `v0.4.43` · NuGet `0.4.919` · npm `@bifrostql/react`, `@bifrostql/types` and `@standardbeagle/edit-db` `0.4.919`.

### Breaking

- **A GraphQL write naming a read-only column says it is read-only.** A column `policy-write-deny` denies to every caller (no `policy-write-deny-roles`) is left out of the table's insert, update and upsert input types, and so is a computed column, and an identity column on insert. A write naming one failed GraphQL validation as an unknown field: `Argument 'update' has invalid value. In field 'reorderPt': Unknown field.` (`ARGUMENTS_OF_CORRECT_TYPE`), or `Variable '$row' is invalid. Unrecognized input fields 'reorderPt' for type 'Update_tblStock'.` (`INVALID_VALUE`) when the row came in a variable. It read like a typo. The error is now `Column 'reorderPt' on 'tblStock' is read-only.` with `extensions.code` `COLUMN_READ_ONLY` and `extensions.columns` `["reorderPt"]`, on `insert`, `update`, `upsert`, `<table>_batch`, `delta`, `save`, `sync` and `updateWhere`, inline or in variables. Computed columns and identity columns on insert (`Column 'id' on 'movement' is read-only.`) get the same answer, and so does a key column in `updateWhere`'s `set`, which never moves a row. The unconditionally write-denied column also leaves the `save`, `sync` and `updateWhere` input types (`<table>_save`, `<table>_sync_insert`, `<table>_set`), as it already left the insert and update ones; a write naming it there answered `ACCESS_DENIED` ("The mutation writes a field that is not permitted by authorization policy.") and now answers `COLUMN_READ_ONLY` like every other form. The LLM chat `plan_*` tools word the same refusal for a generated column as `Column 'id' on 'posts' is read-only. The database generates its value.` (it was `Column 'id' cannot be written; it is generated by the database.`). It replaces the validation error at that argument or variable; nothing that was refused is now accepted, and nothing is written. The column must be one the caller may read: a column `policy-read-deny` hides from the caller, a `visibility: hidden` column, a `blind-index` column, a column of a table the caller cannot read, and a name that does not exist all keep GraphQL's unknown-field error, word for word, so the new text does not reveal hidden columns. A column denied only to some roles (`policy-write-deny-roles`, `write-requires`) stays in the input types and is refused by the policy as before (`ACCESS_DENIED`). Only the GraphQL front door changes; gRPC, pgwire, OData and RESP writes are unchanged. **Migration:** a client that matched `Unknown field` / `Unrecognized input fields`, the codes `ARGUMENTS_OF_CORRECT_TYPE` / `INVALID_VALUE`, or `ACCESS_DENIED` on `save` / `sync` / `updateWhere`, to detect such a write checks `extensions.code` `COLUMN_READ_ONLY` instead. A client that introspects `<table>_save`, `<table>_sync_insert` or `<table>_set` no longer finds an unconditionally write-denied column there.

### Added

- **gRPC and MCP writes can carry an operation id.** A gRPC `Insert`/`Update`/`Delete` reads it from `idempotency-key` request metadata, and `bifrost_insert`/`bifrost_update`/`bifrost_delete` take an optional `operation_id` argument. A retry with the same id returns the recorded result and writes nothing, through the same record and refusals GraphQL's `_operationId` uses, so a table declaring `operation-id: required` can now be written over both. Adapter authors set `MutationIntent.OperationId`; the conformance kit adds `AdapterSupportsUnrecordableWrite`, `AdapterAdmitsAnonymousWrites` and two facts (a retry replays without writing again; a blank id is an invalid value). RESP, S3 and batch intents have no slot for an id; the [mutations guide](/BifrostQL/guides/mutations/#operation-ids-on-other-front-doors) lists each front door.

### Fixed

- **A SQL Server model load no longer deadlocks with a running migration.** The schema read was chosen as the deadlock victim (error 1205) whenever it overlapped a `CREATE TABLE` or `DROP TABLE` in the same database: the catalog views read system-table rows under shared locks, which the DDL takes in the opposite order. The read now takes no shared locks on the catalog (`WITH (NOLOCK)` on every catalog view), so it holds nothing the DDL waits for. A table another session is creating or dropping in an open transaction can be seen half-made; the reader leaves out a table with no columns and columns with no table, as it already did for DDL between its statements. A catalog scan that loses its page to the DDL (error 601) is run again, up to three attempts in all. Issue #80.
- **A SQL Server model load no longer times out while migrations churn the catalog.** Each create or drop leaves the system tables' statistics stale, so every schema read recompiled its statements and refreshed those statistics synchronously; reads overlapping a create-and-drop loop ran past the 30 s command timeout. The schema read's statements now keep their plan (`OPTION (KEEPFIXED PLAN)`).
- **Stopping the host no longer waits out its shutdown timeout while a pgwire, RESP, LDAP or binary WebSocket client is connected.** Kestrel asks every connection to close on stop; those four front doors ignored the request, so one connected client (a pooled driver stays connected) held every stop for the whole `HostOptions.ShutdownTimeout`, and the client was then reset. Each now finishes the request it is answering and closes: pgwire sends `FATAL 57P01` (admin_shutdown), LDAP a Notice of Disconnection with `unavailable`, the binary WebSocket a `1001` (going away) close, and RESP closes the socket.
- **A schema reload requested before a schema reset no longer runs after it.** A reload that was waiting when `BifrostSetupOptions.ResetSchema` (the desktop UI's connection switch) landed (queued behind a running reload, inside `MinInterval`, or not yet scheduled on a busy thread pool) started afterwards, read the new connection's schema and published a model although no request had loaded one yet. The schema-reload-channel listener's catch-up reload for the listen the reset dropped was one such reload. Such a reload now reports `Superseded` (`409 superseded` on `POST /_schema-reload`) and reads nothing; a reload requested after the reset runs as before. Issue #90.
- **A binary-transport write retried with its `Idempotency-Key` no longer runs twice (#89).** `/bifrost-ws` messages carry no HTTP headers, so the key `@bifrostql/binary-client` users and the desktop UI's binary transport set never reached the server: a retried write inserted a second row, and a table requiring an operation id could not be written over binary at all. The id now travels in the frame (`BifrostMessage` field 15, `operation_id`) and reaches the same code path as the HTTP header, so a retry replays the recorded result and every `OPERATION_ID_*` refusal reads as it does over HTTP. `@bifrostql/binary-client`'s `query()`/`mutate()` take `{ signal, operationId, operationName, headers }` as their third argument (an `AbortSignal` still works), map `Idempotency-Key` onto the frame, ignore `Content-Type` and `Accept`, and refuse any other header with a `TypeError` instead of dropping it. `BinaryTransportParityGuardTests` fails when the HTTP endpoint starts reading a request header the binary frame neither carries nor lists as per-connection.
- **The binary transport honours `operationName`.** The frame had no slot for it, so a document holding several operations failed over binary while it ran over HTTP. It is now field 16, `operation_name`.
- **`UseBifrostGraphQL` / `UseBifrostFrontend` mounts read `Idempotency-Key` and return error codes and paths.** The mount ignored the header, so a retried write ran twice, and its errors carried only the message: no `extensions.code` (`ACCESS_DENIED`, `OPERATION_ID_*`) and no `path`. It now reads the header as `/graphql` does (sent twice: HTTP 400) and writes `extensions.code` and `path`; binary result payloads carry them too.
- **A value a column cannot hold is the caller's error on gRPC, RESP and MCP, not an internal fault.** An `INVALID_VALUE` refusal (text into a number column, a malformed date, a blank or over-long operation id) answered gRPC `INTERNAL`, RESP `-ERR internal error` and MCP `execution_error`, which tell a client to retry a request that can never succeed. It is now gRPC `INVALID_ARGUMENT` (`A value in the request is not valid.`), RESP `-ERR a value in the command is not valid for its column` and MCP `invalid_value`, each with fixed text.
- **Every documented and scripted JS build builds its workspace dependencies first.** Workspace packages read each other's built `dist/`, and several commands ran a package without building what it imports: the Windows installer script, `dev-ui.sh` (left `@bifrostql/binary-client` unbuilt), the root `dev:lib`/`dev:frontend` scripts, the video capture script, the React package and npm publish workflows (built `@bifrostql/types` by name), and the README, steering-doc and site commands for edit-db, host-edit-db, react, codegen and the HostedSpa sample. On a clean checkout they failed; on a warm one they used stale `dist/`. Each now uses a topological filter (`pnpm --sort --filter "<pkg>^..." build`, or `"<pkg>..."` to include the package) or `scripts/build-ui-spa.sh`. The HostedSpa README used `npm`; it uses pnpm. A new Repo Hygiene workflow runs `scripts/check-workspace-build-order.mjs`, which fails on any written-down pnpm command that runs a workspace package before its `workspace:` dependency closure is built.
- **A commit can no longer silently flip a file's line endings.** The tree holds 228 CRLF and about 2,800 LF text files side by side, and `.gitattributes`' `* text=false` (a value git does not recognise) normalized nothing, so an editor that rewrote a CRLF file as LF turned an 11-line fix into a 411-line diff. The policy is now explicit: git converts nothing (`* !text`, same behaviour) and each file keeps its endings. `scripts/check-line-endings.mjs`, run per commit by the Repo Hygiene workflow (and locally with no arguments or `--staged`), fails when a modified file goes LF to CRLF, CRLF to LF, or either to mixed. A deliberate conversion carries a `Line-endings: <reason>` commit trailer.
- **`@bifrostql/types` exports `Status` as a runtime `enum` again.** The package's `src/generated` is committed output of `@bifrostql/codegen`, and nothing regenerated it when the emitter switched from `export const enum` to `export enum` (a `const enum` is erased at compile time, so `export { Status }` breaks consumers that transpile files in isolation). The committed files are regenerated, prettier no longer reformats them (`.prettierignore`), and a codegen test fails when they differ from what the emitter produces from `fixtures/sample.proto`.
- **The forms sample serves the current forms stylesheet and enhancement script.** `examples/forms-sample/wwwroot` holds copies of `src/BifrostQL.Server/wwwroot/bifrost-forms.css` and `bifrost-forms-enhance.js`; the server's copies gained autocomplete styles and per-field validation messages and the sample's did not. The copies are refreshed, and `scripts/check-copied-files.sh` (Repo Hygiene workflow) fails when a copy differs from its source. The same job fails on any lockfile other than the root `pnpm-lock.yaml` (`scripts/check-lockfiles.sh`).
- **The HostedSpa sample's committed bundle matches its sources again, and CI fails when it doesn't.** `samples/HostedSpa/wwwroot` is committed build output that inlines `@bifrostql/react` and `@bifrostql/app-shell`. The rule was to rebuild it after changing `spa/src`, so react changes (the grid's filter variables among them) never reached it. It is rebuilt. The Repo Hygiene workflow now builds every workspace package, runs Prettier and ESLint in every package that has them (Prettier ran only in the React Package workflow, on react's paths), and fails when the build leaves the tree changed. `scripts/check-repo-hygiene.sh [--full]` runs the same checks locally.
- **Toolbars wrap instead of cutting controls off.** The toolbar above the editor grid was one row that never wrapped, so on a 1280 px window with Visualize, Export, the Stacked/Grid toggle and both Group selects showing, its right-hand controls ran past the edge and were clipped (the Group select read "Grou"). The grid toolbar and its pagination footer now wrap onto a second line, the action group staying right-aligned. The desktop UI's header (connection, profile, transport, the nine editor-pane buttons, About and Disconnect) had the same fixed single row and now wraps and grows to fit too. Separately, the desktop UI sized its window shell `100vw` x `100vh`; under a CSS `zoom` on the page (an embedding host or a screen recorder scaling the UI) viewport units are measured on the unzoomed window and then zoomed, so at zoom 1.5 the whole editor was half again wider and taller than the window and its right edge and pagination footer were cut off. The shell is now sized to the page (`100%`), as are the welcome and connection screens. Browser zoom (Ctrl +) was never affected.
- **A bearer-only host serves requests.** With auth on, `AddBifrostQL` registered the OIDC login whether or not `JwtSettings` named a client, and ASP.NET validates that scheme's options on every request. So a host configured with only `JwtSettings:Bearer` (no `ClientId`) answered every request, a valid bearer token included, with 500 (`Value cannot be null. (Parameter 'ClientId')`). The OIDC login is now registered only when `JwtSettings:ClientId` is set. Without it, an anonymous browser navigation gets 401 instead of a login redirect, and `JwtSettings:SignOutOfProvider: true` stops startup, since there is no provider to sign out of.

- **The drill breadcrumb pairs each level with its own row (#91).** Opening a customer from an order's FK cell labelled the crumb "from Order Hdr #1151", and the collapsed order level showed "#1151", although 1151 is the customer's key. A drill that opens one row now reads "Customer #1151"; a child list reads "from Customer #1151"; a collapsed level shows its selected row only when the level below is scoped to it. A composite key names every column, `#(Order 7, Line 2)`, instead of the route text.
- **A legacy `tbl` table reads the same on every screen.** `tblOrderHdr` showed as "Order Hdr" in the editor but as "Tbl Order Hdr" or `dbo.tblOrderHdr` in the desktop UI's ER diagram, query builder palette and canvas, form builder (table picker, form title, field and subform labels), chart and pivot table pickers and dashboard count labels. Every surface now uses one humanizer, `humanizeName` / `humanizeTableName` from `@bifrostql/react`, which drops the schema and a `tbl`/`TBL_` prefix; the form builder adds the schema only when two tables would read the same. A source scan (`examples/edit-db/src/lib/display-names-hygiene.test.ts`) fails on a second copy in any of the three client packages.
- **Money and decimals read the same on every screen; exports stay raw.** After the grid learned to show a `money` value of `5000.0000` as `5,000.00`, the form subform grid, grouped-grid group keys and sums, the `BifrostTable` component, the desktop UI's pivot cells, chart axes and tooltips, report cells, band headers and totals, and dashboard count and table tiles still printed the stored text. All of them now go through one formatter, `formatNumberForDisplay` / `formatCellForDisplay` from `@bifrostql/react`, which formats decimal text exactly (no rounding through a double). CSV exports keep the raw value, and the inline cell editor keeps decimal input with more than 15 significant digits as text. A source scan fails on an `Intl.NumberFormat` built anywhere else in the three client packages.
- **A collapsed panel gives its space back.** Two more layouts kept a hidden neighbour's track. Closing the editor's sidebar in a narrow window and then widening it left the sidebar unreachable: its grid column stayed `0px` at every width, and the toggle that reopens it is hidden on wide screens. The column is now `0px` only below the `md` breakpoint. Collapsing the detail panel under the grid hid its body but kept the split height, so the grid stayed short above an empty band; the region now shrinks to the panel's header and the resize handle hides until it is expanded again.
- **"Unsaved changes" means a value changed, not that a field was touched.** Three more places counted a touch: `@bifrostql/react`'s table editing marked a row dirty (and raised the leave-page prompt) as soon as a cell editor opened; the form runner treated a field typed back to its loaded value as an edit, so a refetch never re-seeded it and Save could write the old values over another client's change; and the query builder asked to discard an untouched design that the Visualize action had just seeded.
- **The address bar wins over remembered state.** Switching the API profile, the transport or a pane remounted the desktop editor on the first URL the window opened with, not the table the user had navigated to, and wrote that stale route back to the address bar; a later connection to another database now opens on the start page instead of the previous database's table. A shared grid link that sets only a page or a column filter no longer picks up the reader's own remembered sort and filters in `@bifrostql/react`'s table state: a URL that carries any table state describes the whole view.
- **Every data view can re-read data changed elsewhere.** After the grid's **Refresh rows** button, the other views still showed their first read until reopened: the form runner gains **Refresh record** (unsaved edits are kept), the row edit dialog reads the row again each time it opens instead of seeding from a 5-minute cache, and the desktop UI's chart, pivot, dashboard and report gain **Refresh** / **Re-run** buttons.
- **Form builder forms follow `bifrostui --vault`.** The form builder saved forms to the desktop window's browser `localStorage`, outside the vault folder the operator chose and invisible to every other window and to the form runner's saved-object list; only a one-time import ever copied them to the server. Forms are now saved objects (`type: form`) like saved queries, charts and dashboards. Forms an older build left in `localStorage` are imported on connect, including those saved after the first import ran.
- **A selected row stays with its own table.** Clicking an order's customer cell selected the order row and then opened the customer table, whose detail panel looked up the customer with the order's key and showed "No results". The selection now records its table, so another table opens with no row selected.

## 0.4.42 — 2026-12-06 (desktop UI fixes)

Tag `v0.4.42` · NuGet `0.4.916` · npm `@bifrostql/react`, `@bifrostql/types` and `@standardbeagle/edit-db` `0.4.916`.

### Fixed

- **Closing the desktop UI's table sidebar no longer blanks the grid.** On a narrow window (below 768 px, where the sidebar toggle shows), closing the sidebar set the table list to `display: none`, which took it out of the layout grid; the data panel then moved into the sidebar's zero-width column and disappeared. The closed sidebar now keeps its empty column.
- **The desktop editor no longer asks to discard a form whose edits were put back.** Closing the edit dialog prompted "Discard unsaved changes?" whenever any field had been touched, even after it was typed back to the loaded value. It now prompts only while a value differs from the record.
- **The desktop UI opens on the table a URL names.** The shell seeded the editor's route with `/` whatever the address bar held, so a deep link to `/<table>` (or a reload, after the editor had written its route to the address bar) landed on the start page of the restored session. The editor now starts on the address bar's path and query, so `/<table>?cf=…` opens that grid with its filters.
- **`bifrostui "<connection>"` opens on that database.** The server bound the command-line connection, but a fresh window opened on the welcome screen with no way to reach it: the shell entered the editor only from a connect it made itself or a restored tab session. `GET /api/health` now reports `startupConnection` (true while the bound database is still the command-line one, false after any later connect) and that database's `database` name, never the connection string. A window with no session of its own opens the editor on it, with the database name in the header; after Disconnect that tab stays on the welcome screen, also across a reload.
- **Legacy table names and money columns read like the rest of the editor.** A `tbl` prefix (`tblStock`, `tbl_order_hdr`) is dropped from table labels, so the table list, grid titles and detail tabs say "Stock" instead of "Tbl Stock"; column labels are unchanged. `money` and `decimal` columns with no `display-format` render grouped and without the database's scale padding: `5000.0000` reads `5,000.00`, a non-zero digit past the cent is kept (`1.2345`), and the stored value is the hover text. `display-format: raw` shows the stored text as before.
- **A table that vanishes because its policy lists no actions now says why.** A policy key without `policy-actions` (for example `policy-write-deny` alone) leaves the table's action allow-list empty, so every non-admin caller is denied every action and the table drops out of their schema; in the desktop UI it simply left the table list. That is the documented rule and it is unchanged. The model load now logs a warning per such table naming the keys set and the fix (`<schema>.<table> { policy-actions: read,create,update,delete }`). A table whose only policy is `:root { policy-default: deny }` is deliberate and gets no warning.
- **The editor grid has a Refresh control.** Nothing pushes changes made outside the editor (another window, another client, a script), and the editor keeps rows fresh for five minutes, so such a change stayed off the grid until the page was reloaded, even after navigating away and back. The grid toolbar now has a Refresh button (`Refresh rows`) that re-reads the rows in place, with the same reach as a write: joined labels and lookups refresh too, and staged cell edits are kept. Writes made in the editor itself already refreshed the grid (edit dialog, inline cell saves).

## 0.4.41 — 2026-12-06 (existence sort, ordered npm publishing)

Tag `v0.4.41` · NuGet `0.4.912` · npm `@bifrostql/react`, `@bifrostql/types` and `@standardbeagle/edit-db` `0.4.912`.

### Added

- **Sort by whether a related row exists: `<relationship>__exists_asc` / `_desc`.** Every table with a to-many relationship (a child's foreign key, or a polymorphic child) gets these sort enum members. The value is 1 when the row has at least one related row the caller can read, else 0, rendered as a correlated `CASE WHEN EXISTS (...)` scoped by the child table's read filters (tenant, `auto-filter`, soft delete, policy row scope) and, for a polymorphic link, its discriminator. With a policy row scope on the child (`person_id = {person_id}`), `sort: [clients__name_asc, pins__exists_desc, name_asc]` lists projects by client with the caller's own pinned projects first within each client. The child's key and type columns pass the column read guards like any sort column. An own column or a to-one member of the same name keeps it. See the queries guide, "Sorting by whether a related row exists".

### Changed

- **npm publishing is ordered: `@bifrostql/types` and `@bifrostql/react` first, then `@standardbeagle/edit-db`.** edit-db is moving onto `@bifrostql/react` as its data layer (issue #88), so its package must name a react version that is already on the registry. A tag's CI run now dispatches only `bifrostql-npm-publish.yml`; that workflow's last step dispatches `npm-publish.yml` (edit-db) with the same `0.4.<run>` version. `npm-publish.yml` waits (30 polls, 10 s apart) for `@bifrostql/react@<version>` on the registry before it publishes, so a manual dispatch is safe too; it stamps react's version as well as edit-db's, packs with `pnpm pack` (which rewrites `workspace:*` to that version), refuses the tarball if its `package.json` still holds a `workspace:` range, and publishes the tarball with `npm publish` (trusted publishing and provenance unchanged). A failed react publish now publishes no edit-db for that version.
- **Desktop UI ids come from `@bifrostql/react`'s `randomUuid`.** New saved queries, forms, charts, pivots, dashboards, dashboard tiles and native-bridge correlation ids used `crypto.randomUUID`, falling back to a `<kind>-<Date.now()>` id (or a `Math.random` composite for bridge requests) where it is missing. It is missing on a plain-HTTP LAN origin (`bifrostui --expose`), which is not a secure context, and two saves in one millisecond got the same id there. Every id is now a v4 UUID on every origin. `lib/saved-object-id.ts` (`newSavedObjectId`) is gone; the frontend depends on `@bifrostql/react` directly.

## 0.4.40 — 2026-12-05 (react at par with edit-db, typed gRPC, binary error codes)

Tag `v0.4.40` · NuGet `0.4.908` · npm `@bifrostql/react`, `@bifrostql/types` and `@standardbeagle/edit-db` `0.4.908`.

### Breaking

- **gRPC on PostgreSQL: integer, boolean, floating-point, date/time and `bytea` columns are typed proto fields, not `string`.** The proto mapper knew SQL Server's type names only, so every PostgreSQL column outside them fell into "anything else is a string": an `integer` arrived as `"1"`, and a filter literal of the column's own type was refused (`{"hospital_id":{"_eq":1}}` answered `INVALID_ARGUMENT` "Operator '_eq' on 'hospital_id' requires a string."). Each column now takes the proto type that holds it: `smallint` / `int2` and `integer` / `int4` `string` → `int32`; `bigint` / `int8` `string` → `int64`; `boolean` `string` → `bool`; `real` / `float4` `string` → `float`; `double precision` / `float8` `string` → `double`; `timestamp` and `timestamp with time zone` `string` → `google.protobuf.Timestamp` (`date` was already one; a `timestamp` without a zone is carried as the UTC instant of its wall-clock value, a `timestamptz` as its instant); `bytea` `string` carrying base64 text (since 0.4.39) → `bytes` carrying the bytes. `numeric`, `money`, `uuid`, `text`, `varchar`, `json`/`jsonb`, `time`, `interval`, enums and arrays stay `string`. Filters follow the field type: an integer column takes a number literal (`{"id":{"_eq":1}}`), a boolean `true`/`false`, and the quoted form (`"1"`) is now refused. Writes take the typed values too. A Timestamp holds 0001-01-01 to 9999-12-31 only, so a row holding PostgreSQL `infinity`, `-infinity` or a BC date can no longer be read over gRPC. SQLite columns declared `INTEGER`, `INT`, `SMALLINT`, `TINYINT`, `INT2`/`INT4`/`INT8`, `BOOLEAN` or `DOUBLE PRECISION` share these names; their entry follows. **Migration:** the field-number manifest pins each field's proto type, so a contract built from a checked-in manifest that pinned the old `string` fails at startup with `GrpcSchemaException` ("field 'patientsRow.id' is mapped to proto type 'int32' but the manifest pins it to 'string' at number 1. … Reserve number 1 and allocate a new number for the changed column."). For each field it names: move the number to the message's `reserved` list, delete the field's entry from `fields`, run `Reconcile` again (the column gets a new number), commit the manifest, then regenerate clients from the new `.proto`. With the default empty manifest (none checked in) the server reconciles on start; regenerate clients. Clients built from the old `.proto` read the renumbered fields as unknown until regenerated, and must send number literals in filters.
- **gRPC on SQLite: `BOOLEAN` is proto `bool`, every integer name `int64`, and `DOUBLE` / `DOUBLE PRECISION` `double`.** The proto mapper read SQL Server's names, so a SQLite `BOOLEAN` arrived as the string `"1"`/`"0"`, an `INTEGER` column (the rowid alias every SQLite table keys on) and a `DOUBLE` / `DOUBLE PRECISION` column as decimal text, and a filter literal of the column's own type was refused (`{"active":{"_eq":true}}` answered `INVALID_ARGUMENT` "requires a string"). `INT`, `SMALLINT` and `TINYINT` were `int32`, but SQLite stores every integer as 64 bits whatever the declared name, so a value past 2^31 failed List and Get with `INTERNAL`. Old → new: `BOOLEAN` `string` → `bool`; `INTEGER`, `INT2`/`INT4` `string` → `int64`; `INT`, `SMALLINT`, `TINYINT` `int32` → `int64`; `INT8` `string` → `int64` (`BIGINT` was already `int64`); `DOUBLE`, `DOUBLE PRECISION`, `FLOAT8` `string` → `double` (`REAL` and `FLOAT` were already `double`; `REAL` since 0.4.39). `TEXT`, `NUMERIC`/`DECIMAL`, `BLOB`, `DATETIME` and the rest are unchanged. A MySQL `DOUBLE` column, which shares the name, also changes `string` → `double`. Filters follow the field type: a boolean takes `true`/`false` and an integer a number literal; the quoted forms are now refused. **Migration:** as for PostgreSQL above: a checked-in field-number manifest that pinned the old type fails at startup with `GrpcSchemaException` naming the field; move its number to the message's `reserved` list, delete the field's entry, run `Reconcile` again, commit the manifest and regenerate clients. With the default empty manifest the server reconciles on start; regenerate clients.
- **Binary WebSocket: GraphQL errors carry their code in a field of their own, and an operation-id refusal's text is the GraphQL message.** The envelope's `errors` (field 6) are plain strings, so the binary wire had no `extensions.code`: a client could not tell an access denial from a fault, and an operation-id refusal was rewritten to lead with its code (`OPERATION_ID_REQUIRED: this write requires an operation id.`). A new repeated string field, `error_codes` (field 14), now carries each error's code index for index with `errors`, the same code the HTTP endpoint puts in `extensions.code` for the same request and identity (`""` for an error with none; the field is absent when no error has a code). A partial result's payload errors carry `extensions.code` too. Since the code has its own field, the operation-id text is now the same message HTTP returns. `@bifrostql/binary-client` decodes the field as `BifrostMessage.errorCodes` and resolves `query()`/`mutate()` with `errorCodes` aligned with `errors`; the desktop UI's binary transport rejects with each code on `extensions.code`, as over HTTP. Old clients ignore field 14. **Migration:** a binary client that matched `OPERATION_ID_*:` at the start of an error string reads `errorCodes[i]` (or field 14) instead. Error-frame `error_code` (field 13) is unchanged.

### Packages

- **npm `@bifrostql/react` (with `@bifrostql/types`) is no longer experimental: it is a full data layer for `@standardbeagle/edit-db`**, and makes breaking changes: `rowKey` no longer defaults to `'id'` (it comes from the schema), `createCrudHelpers` needs `primaryKeys`, previous rows stay on screen while a page loads, export pages up to 100,000 rows, error text changed, and a write refreshes every data query in its provider's scope. Additions: a pluggable `transport` (binary WebSocket), `useBifrostClient`, `randomUuid`, `useDbSchema`, `useBifrostDelta`, drill / by-id / rows-by-key builders, per-type filter operators, server grouping and a pluggable URL codec. The package's CHANGELOG lists each breaking change with its call-site update.

## 0.4.39 — 2026-12-05 (scenario-suite fixes, X-10, typed wire forms)

Tag `v0.4.39` · NuGet `0.4.904` · npm `@bifrostql/react`, `@bifrostql/types` and `@standardbeagle/edit-db` `0.4.904`. Tags `v0.4.35` to `v0.4.38` failed their release tests on CI (test-side races and MySQL connection exhaustion, fixed here) and published nothing; their changes are here.

### Breaking

- **PostgreSQL `bytea` reads as base64, like every other engine's binary column.** It read as PostgreSQL's `\x` hex text (`"\\x00ff"`) on GraphQL, the binary WebSocket, OData, MCP and RESP, because the dialect projected it through a text cast. It now reads as base64 (`"AP8="`), the form SQL Server, MySQL and SQLite binary columns read as and the form writes already take. gRPC, whose generated schema maps `bytea` to a proto `string` field, carries the same base64 in that field (the field type does not change, so no `.proto` regeneration is needed). pgwire still answers PostgreSQL's own `\x` text under the `bytea` OID. A RESP or S3 key on a `bytea` column now carries the base64 too, so an empty `bytea` key, whose base64 is empty, has no S3 object key, as an empty binary key on the other engines has none. **Migration:** a GraphQL, OData, MCP, RESP, binary-WebSocket or gRPC client that decoded the `\x` hex must decode base64 instead (`Convert.FromBase64String`, `atob`, `base64.b64decode`). A client that wrote the `\x` text it read back keeps working: a write still accepts a `\x` hex literal.
- **gRPC: a SQLite `REAL` column is proto `double`, not `float`.** SQLite stores `REAL` as an 8-byte double, and the contract carried it as a 4-byte `float`, so a value past ±3.4E38 came back as ±Infinity, one below 1.2E-38 as 0, and every other value lost digits. The contract now types it `double`; a `real` on SQL Server or PostgreSQL (`real`, `float4`) stays `float`. Upgrade: the field-number manifest pins each field's type, so a contract built from a checked-in manifest fails with "Reserve number N and allocate a new number." for each SQLite `REAL` column. Move that number to the message's `reserved` list, delete the field's entry, regenerate (the column gets a new number), commit the manifest and regenerate clients. A manifest kept by the server (none checked in) does this on the next start, and clients built from the old `.proto` read the field as unknown until regenerated. The type comes from the model's type mapper on each `VisibleTable` (`GrpcSchemaVisibility.ProjectAll` sets it); a host that builds a `VisibleTable` without `TypeMapper` keeps `float`.
- **SQLite: a `DATETIME` / `TIMESTAMP` value is stored with its fraction trimmed, and a typed date/time compares as an instant.** SQLite has no date/time storage: the column holds the text its writer sent and compares that text. A GraphQL write of the seven-digit form reads return (`0001-01-01T00:00:00.0000000`) did not equal the trimmed form an OData literal, a RESP key or a gRPC key carries (`0001-01-01T00:00:00`), so those lookups missed the row; a gRPC `Timestamp` key or a host's `DateTime` filter was bound in Microsoft.Data.Sqlite's spelling (`2024-03-10 02:30:00.1`), so equality missed rows stored with a `T` and a range ordered by spelling, not by instant. A write now stores the fraction without trailing zeros (`0001-01-01T00:00:00`, `2024-03-10T02:30:00.1`), and a text comparison trims both sides, so the padded and trimmed forms find the same row. A typed `DateTime` compares both sides as canonical text (separator `T`, fraction trimmed, a date alone at midnight), so any spelling of the instant matches; that comparison cannot use an index on the column. The separator in text is still the client's: `2024-03-10 02:30:00` and `2024-03-10T02:30:00` stay two RESP keys for two rows. Text with a zone, a date alone and other text are stored as sent. Migration: a row written after the upgrade reads back trimmed (`0001-01-01T00:00:00`, not `…00.0000000`); a client that compared the read text with the padded form should compare instants. Existing rows are unchanged and match either form.
- **A boolean column reads as `true`/`false` on OData, MCP, RESP and every other intent door, on every engine.** A column GraphQL types `Boolean` but that the driver returns as a number (SQLite `BOOLEAN`, MySQL `BIT(1)`) came back as `0`/`1` on OData, MCP, RESP, LDAP and feeds, and on a linked table's flattened columns, while GraphQL said `true`/`false`. These doors now emit `0` as `false` and `1` as `true`, a JSON boolean, which is the RESP form too (`GET`/`HGET` values are JSON literals). The columns are the ones GraphQL types `Boolean`, so every door agrees with the schema (on MySQL, `TINYINT(1)`/`BOOL` and `BIT(1)`); a number other than 0 or 1 in such a column stays the number it is. gRPC carries a SQLite `BOOLEAN` as proto `string` (unchanged type), and its text changes from `1`/`0` to `True`/`False`, as a PostgreSQL `boolean` already reads. Migration: a client that tested `== 1` or parsed the number should read a boolean; a gRPC client of a SQLite `BOOLEAN` field should compare with `True`.
- **MySQL: only `TINYINT(1)`/`BOOL` and `BIT(1)` are booleans; every other `TINYINT` is an integer, and `BIT(n>1)` an integer.** Every `TINYINT` (signed or unsigned, any width) and every `BIT` was typed GraphQL `Boolean`, so a value other than 0/1 failed to read (`INVALID_OPERATION`), was refused on write and in filters, and the binary WebSocket read faulted. The type is now decided from the column's display width, the way MySQL connectors decide it. Old form → new form: a `TINYINT` column is `Short` (a `TINYINT UNSIGNED` column `Byte`) and reads as a JSON number, not `true`/`false`; its filter input is `FilterTypeShortInput`/`FilterTypeByteInput`; OData advertises `Edm.Int16`/`Edm.Byte`, not `Edm.Boolean`. A `BIT(n)` column with n of 2 to 63 is `BigInt` (a decimal string), `BIT(64)` is `Decimal`. `TINYINT(1)`, `BOOL`/`BOOLEAN` and `BIT(1)` stay `Boolean`, and a `BIT(1)` value (which the driver reads as an unsigned integer) now serializes as `true`/`false` on GraphQL instead of failing. Migration: a client that sent or read `true`/`false` for a non-`(1)` `TINYINT` sends and reads the integer; a column meant as a flag can be declared `TINYINT(1)` (or `BOOL`) to keep `Boolean`.
- **MySQL: `SMALLINT UNSIGNED`, `MEDIUMINT UNSIGNED` and `INT UNSIGNED` take the next wider integer type.** `SMALLINT UNSIGNED` was `Short` and `INT UNSIGNED` was `Int`, so 65535 and 4294967295 overflowed on read (`OVERFLOW`) and were refused on write and in filters. The schema reader now reads the `UNSIGNED` attribute from `information_schema.columns.column_type`. Old form → new form: `SMALLINT UNSIGNED` and `MEDIUMINT UNSIGNED` are `Int` (OData `Edm.Int32`); `INT UNSIGNED` is `BigInt` (OData `Edm.Int64`), which GraphQL writes as a decimal string, not a JSON number. Server-side range validation now applies each type's own range (a signed `INT` refuses 4294967295 before the database does; `INT UNSIGNED` refuses -1). Migration: a client reading an `INT UNSIGNED` column parses the string (`BigInt` accepts a number or a string on input), and typed clients regenerate against the new scalar and filter input names (`FilterTypeBigIntInput`, `FilterTypeIntInput`).
- **MySQL `BIGINT UNSIGNED`: OData and RESP reach values above `long.MaxValue`.** OData advertised the column as `Edm.Int64`, so a `$filter` literal such as `k eq 18446744073709551615` was refused with 400 ("not an integer"), and RESP parsed a key segment as a long, so `GET big:18446744073709551615` answered "value is not valid for key segment" and SCAN's own keys for those rows did not read back. OData now advertises a column whose range passes `Int64` as `Edm.Decimal`, the EDM type that holds the whole unsigned range, and RESP binds such a segment as an unsigned 64-bit integer for a column the schema reader marked `UNSIGNED`. GraphQL keeps `BigInt`, which already carried the full range as a decimal string. Old form → new form (OData `$metadata`): `Edm.Int64` → `Edm.Decimal` for `BIGINT UNSIGNED` properties. Migration: an OData client generated from `$metadata` regenerates; values read the same.
- **gRPC on MySQL: column types follow the MySQL type, so List and Get no longer fail `Internal`.** The proto mapper read SQL Server's names only: a MySQL `TIMESTAMP` was `bytes` (SQL Server's rowversion), so encoding its `DateTime` faulted, and `INT UNSIGNED` / `BIGINT UNSIGNED` overflowed `int32` / `int64`. The mapper now asks the model's dialect whether `timestamp` is a rowversion, and reads MySQL's refined names. Old form → new form (proto field types, MySQL only): `TIMESTAMP` `bytes` → `google.protobuf.Timestamp`; `INT UNSIGNED` `int32` → `int64`; `BIGINT UNSIGNED` `int64` → `uint64`; `TINYINT(1)`/`BOOL` `int32` → `bool`; `BIT(2..63)` `bool` → `int64`, `BIT(64)` `bool` → `uint64`. `VisibleTable` gains an optional `TypeMapper`, which `SchemaReadVisibility.Project` and `GrpcSchemaVisibility.ProjectAll` fill in; `GrpcProtoTypeMapper.Map` takes it as an optional second argument. Migration: with the default empty manifest, clients regenerate from reflection. A checked-in `GrpcWireOptions.Manifest` that recorded the old type for such a column now fails startup with `GrpcSchemaException`; follow the documented path for an incompatible type change: move the old number to `reserved`, delete the field entry, rerun `Reconcile` to allocate a new number, commit the regenerated manifest, and regenerate clients.

### Security

- **MCP `bifrost_query` cursors are signed and bound to the caller.** A `nextCursor` was unsigned base64 JSON, so anyone holding one (a shared transcript or agent log) could replay it and anyone could forge one. It is now HMAC-SHA256 signed over the whole query and its issue time, and bound to the caller's identity and the endpoint it was issued on, like the gRPC, OData, RESP and LDAP continuation tokens. Another caller's cursor, a cursor carried to another endpoint, an edited cursor and one older than an hour are each refused with the invalid-cursor prompt, and no read runs. The key is per server process: cursors issued before an upgrade or a restart, or on another instance, are refused, and the agent starts the query again without `page.cursor`.
- **A deferred `undo` by a caller who may not write every table in the change set is refused whole, and no longer blocks the owner's undo.** Any caller in the same tenant could call `undo` on a colleague's change set. For a table they had no grant on, the inverse was refused per row (`ACCESS_DENIED`), but the undo still claimed the set, settled its held events (suppressed or compensated) and ended it in the final `partial` state, so the owner's own undo was then refused with "The deferred change set is not available for undo." Before anything runs, `undo` (and `rejectDeferredChangeSet`, which replays the same inverses) now puts each inverse to the table-level refusals a normal write meets: `policy-actions` grants, column write rules and `writable-values`, the tenant claim, and the claims `policy-write-scope` reads. If any table refuses, the undo answers `"The caller may not undo this deferred change set."` with `extensions.code` `ACCESS_DENIED`, naming no table. It runs no inverse, takes no claim, settles no held event and leaves the set's state as it was. Behaviour change: such an undo used to return `{ undoneRows, conflictRows }` with `ACCESS_DENIED` conflicts and end `partial`; it is now an error, and the set stays undoable by a caller with the grants. Row-level scopes are not checked up front: a row outside the caller's `policy-row-scope`, `auto-filter` or `policy-write-scope` is still reported per row (`CONFLICT`, or `ACCESS_DENIED` for the write scope) and still ends the set `partial`. See [Reversal rules and concurrency](/BifrostQL/guides/deferred-effects/#reversal-rules-and-concurrency).

### Added

- **A relationship filter can be one branch of an `or`.** `projects(filter: { or: [{ name: { _contains: "acme" } }, { clients: { name: { _contains: "acme" } } }] })` finds a project by its own name or its client's name; it was refused with "OR over relationship (nested-table) filters is not supported." Under an `or`, each relationship branch now renders as `<fk> IN (SELECT <parent key> FROM <parent> WHERE …)` instead of an `INNER JOIN`, on SQL Server, PostgreSQL, MySQL and SQLite; under `and` it is still the join. The parent table's own row scope (tenant, soft-delete, `policy-row-scope`) applies inside that sub-query as it does in the join, so a parent row the caller cannot read never satisfies the branch. `or` and `and` nest freely around it, and a branch may follow more than one link. One-to-many links stay outside the filter input, a composite-key link is still refused, and `updateWhere` and pivots still accept only the table's own columns. See [Queries](/BifrostQL/guides/queries/#filtering-through-relationships).
- **`@bifrostql/react`: table search through a to-one link.** A `searchFields` entry `link.column` (`searchFields={['name', 'code', 'clients.name']}` on `BifrostTable` or `useBifrostTable`) matches the parent's column and is sent as `{ clients: { name: { _contains: term } } }` inside the search's `or`; it used to go out as the flat key `"clients.name"`, which the server refused. The table reads its links from `_dbSchema` and throws at render for a path through a to-many or composite-key link or a name that is not a link, and before any request for a path through two links. Needs a server with the relationship-under-`or` support above. See [React hooks](/BifrostQL/guides/react-hooks/#search-including-a-related-table).

### Fixed

- **A schema reset that lands while a reload publishes no longer leaves a LISTEN open on the old database.** With a `schema-reload-channel`, the listener could handle a publish after a reset had already retired its model (the desktop UI switching connection in that instant), and start a listen, holding a connection to the database the user had left until the next load. The listener now acts only on a publish whose model is still served; a newer publish that overtook an older one is handled the same way.
- **A pgwire value the database cannot read as its column's type no longer ends a Npgsql session.** A statement whose value the backing database refused as its column's type (a malformed uuid or date, a number out of range: the `INVALID_VALUE` condition) answered `XX000 internal_error`. The server kept the session, but Npgsql breaks its connection on class `XX`, so every later command failed with "Connection is not open". It now answers `22000 data_exception` with the fixed message "a value could not be read as its column's type.", which does not echo the value, and the next statement runs on the same connection.

- **A pgwire `Bind` value its declared type cannot read answers `22P02` or `22003`, not `08P01`.** A text parameter such as `not-a-number` for an `int8`, or a number past the type's range, was refused with `08P01 protocol_violation` though the server kept the session. Npgsql breaks its connection on `08P01`, and the code told any client its frame was malformed when only the value was. It now answers what PostgreSQL answers: `22P02 invalid_text_representation`, or `22003 numeric_value_out_of_range` for a number out of range, with the same message. Malformed frames (a format-code count that fits no parameter list, an invalid `Describe` target) still answer `08P01`.

- **A pgwire statement the database times out no longer ends a Npgsql session.** A statement the backing database cancelled at its time limit (PostgreSQL `statement_timeout`, a driver command timeout) answered `XX000 internal_error`. The server kept the session, but Npgsql breaks its connection on class `XX`, so every later command failed with "Connection is not open". It now answers `57014 query_canceled` with PostgreSQL's own message "canceling statement due to statement timeout", and the next statement runs on the same connection.

- **A pgwire per-session cap refusal no longer ends a Npgsql session.** A `Parse`, `Bind`, `Describe` or `Execute` over `MaxPreparedStatements`, `MaxPortals`, `MaxSessionStatementBytes` or `MaxSessionPortalBytes` answered `53400 configuration_limit_exceeded`. The server kept the session, but Npgsql breaks its connection on any class-`53` code, so the refused statement cost the client its session and every later command failed with "Connection is not open". These refusals now answer `54000 program_limit_exceeded` with the same messages, and the next statement runs on the same connection. The caps bind exactly as before. A client that matched `53400` should match `54000` and tell the cap apart from the row ceiling by the message.

- **A MariaDB `CHECK` refusal answers `CHECK_VIOLATION`, not `DATABASE_ERROR`.** MariaDB reports a broken check as its own error 4025 (``CONSTRAINT `name` failed for …``, SQLSTATE `23000`), never MySQL's 3819, so the classifier left it unclassified. It now answers `CHECK_VIOLATION` with the constraint's name in `extensions.constraint`, so `constraint-messages` can word it, a host `IDatabaseErrorMapper` sees it as a check, and a deferred undo counts it as a refused row.
- **`enum-values` on a numeric column compares numbers.** The check compared the value's text with the listed text, so on a `DECIMAL` column listing `1` a client sending `1.0` was refused although the column stores the same number, and a list entry `1.50` refused `1.5`. On a column whose GraphQL field is `Int`, `Short`, `Byte`, `BigInt`, `Float` or `Decimal`, a value now matches a listed entry of the same numeric value. A text column still compares the text exactly (`"1.0"` is not a listed `"1"`), and an encrypted column, stored as text, too. `@bifrostql/react`'s `validateRow` applies the same rule, so client and server agree.
- **`constraint-messages` no longer words another table's constraint of the same name.** A constraint name is unique only per table on PostgreSQL and per schema on SQL Server, and the sentence was found by name alone, so a check or foreign key on one table answered with the sentence (and `extensions.columns`) another table listed for its own constraint of that name. The lookup now takes the table the database reports: the constraint must be listed on that table, or, for a foreign key, on either table of a key of that name the reported table is part of, so a key's sentence listed on its parent still words both the child's write and the parent's delete. Where the database names no table (MySQL, MariaDB, SQLite), a foreign key matches when the model knows its name on one key, and no sentence is used when several keys share it; a check keeps matching by name. SQL Server refusals now carry the table its message names: `DatabaseConstraintViolation.TableSchema`/`TableName` for a check and for a delete of a referenced row, and the new `ReferencedTableSchema`/`ReferencedTableName` for a write naming a missing parent.
- **A pgwire statement the backing database refuses no longer ends the client's session.** pgwire answered every database-side failure of a statement with `XX000 internal_error`. Npgsql treats class `XX` as connection-fatal and breaks the connection on it, though the server keeps the session open, so one failing statement (for example, a read of a column dropped in the database before the schema reload) cost a Npgsql client its session, and every later command failed with "Connection is not open". Such a statement now answers `HV000 fdw_error` with the fixed message "the database could not run the statement.", and the session runs the next statement. Genuine internal faults still answer `XX000`.

- **Two hosts draining one CDC outbox on SQL Server no longer deadlock.** The statement that stamps a pass's claim (`claimed_by`, `claimed_until`) on the rows it locked carried no `READPAST`. When SQL Server scanned the outbox for it, the statement waited on a row another host's claim had locked while holding its own rows' locks. The other host did the same, and SQL Server killed one pass as the deadlock victim, logged as "CDC outbox dispatcher drain pass failed" at Error. That pass's rows waited out the backoff. The claim statement now skips rows another transaction holds (`UPDLOCK, READPAST, ROWLOCK`, the hint the lock read already used). It still claims every row its own pass locked. Postgres and MySQL never wait on a row the claim does not name, so they were not affected. No schema change.
- **An MCP tool call that a schema reload overtook answers `schema_reloaded`, not `execution_error`.** The core's retryable stale-model refusal fell to the generic `execution_error`, whose text tells the agent that retrying the identical call is unlikely to help (the opposite is true), and it was logged at Error. The tool error now reads `schema_reloaded: The schema was reloaded while this request ran; send the request again.` and the refusal is logged at Debug. Nothing ran, so the identical call succeeds when sent again.

- **A gRPC read that a schema reload overtook answers `UNAVAILABLE`, not `INTERNAL`.** The core's retryable stale-model refusal reached `GrpcStatusMapper` without a mapping and was answered `INTERNAL`, which client retry policies do not retry. `List` and `Get` now answer `UNAVAILABLE` with "The schema was reloaded while this request ran; send the request again." Nothing ran, so the same call succeeds when sent again. `ABORTED` stays reserved for write conflicts.

- **An LDAP search that a schema reload overtook answers `busy` (51), not `operationsError`.** The core's retryable stale-model refusal fell to the search executor's catch-all, which answered `operationsError` and logged the refusal at Error as a server fault. It now answers `busy` with the diagnostic "The schema was reloaded while this request ran; send the request again." and logs at Debug. Nothing ran, so sending the search again succeeds. `unavailable` (52) was not chosen because it says a subsystem is offline.

- **A pgwire statement that a schema reload overtook answers SQLSTATE `40001`, not `XX000`.** The core's retryable stale-model refusal reached pgwire's error funnel without a mapping, so the client saw `XX000 internal_error`, which reads as a server fault and which drivers do not retry. It now answers `40001` (serialization_failure) with "The schema was reloaded while this request ran; send the request again." Nothing ran and the session stays usable. Npgsql and most ORMs already treat `40001` as transient. `57P01` was not chosen because it tells a driver the connection is ending.

- **A RESP read that a schema reload overtook answers `-TRYAGAIN`, not `-ERR internal error`.** An `MGET` across two tables reads each table against the model fetched when the command started. When a reload landed between the two reads, the core refused the second read with the retryable "The schema was reloaded while this request ran; send the request again." (code `SCHEMA_RELOADED`), but RESP's error funnel had no case for it and answered it as a server fault, `-ERR internal error`, so a client could not tell it from a crash, nor that sending the command again succeeds. RESP now answers `-TRYAGAIN` with the fixed reload text.

- **RESP `GET`, `MGET` and `HGETALL` serve a table with a `policy-read-deny` column instead of refusing every key with `-NOPERM`.** The row read named every column of the table, including the denied one. Under the default `deny-mode: refuse`, the policy refused the whole read, so no row of such a table could be read over RESP, while pgwire's `SELECT *` served the same rows. The read now selects the columns the caller may read, the same projection pgwire's `*` and the catalog use. The denied column is left out of the JSON and the hash, as the RESP guide says. A `GET` JSON object now carries only the columns the read returned: a column the caller may not read is absent, not `null`.

- **OData: a `$filter` date/time literal with no offset is no longer judged in the host's time zone.** The literal check read `'9999-12-31T23:59:59.9999999'` as host-local time. It overflowed on conversion to UTC, so on a host west of UTC a storable value was refused with 400. Year 0001's first instant failed the same way on a host east of UTC. A literal with no offset is now read as UTC for the check, and the bound value is unchanged.
- **SQL Server `date` and `uniqueidentifier`, and MySQL `date`, `year` and `char(36)` columns, read again through GraphQL.** These columns surface as GraphQL `String`, but the driver hands back a `DateTime` or `Guid`. GraphQL's String scalar refuses those, so every row failed with "Error trying to resolve field". A non-string value on a `String` column field is now written as invariant text: `yyyy-MM-dd` for a `date` column, ISO 8601 for other date/times, and lower-case `D` form for a uuid.
- **Server validation no longer refuses date/time values the column can store at the ends of its range.** SQL Server `smalldatetime` refused any time on 2079-06-06 after midnight. MySQL `DATETIME` refused the last second of 9999-12-31, and MySQL `TIMESTAMP` refused its first day (1970-01-01) and last day (2038-01-19). The windows now end where the engine's do. For `TIMESTAMP`, which is read in the session time zone, the window is widened by the furthest zones and the engine judges the edge.
- **PostgreSQL: a NULL in a column read as text now reads as `null`, not `""`.** Columns the Postgres dialect projects through a text cast (`uuid`, `bytea`, enums, `xml`, `citext`, arrays, `point`, dates and timestamps, …) used `format('%s', x)`, which turns NULL into an empty string. A NULL value came back as `""` on GraphQL, pgwire, gRPC and every other door, so a client could not tell an unset value from an empty one. The projection now keeps NULL.
- **A table whose every column the database fills no longer breaks the whole GraphQL schema.** A SQLite table with only an `INTEGER PRIMARY KEY` (a rowid alias), or a table with only an identity key and computed columns, emitted `input Insert_<t> {}`; GraphQL has no empty input object, so the schema failed to build and no table on the endpoint could be queried. Such a table now offers no `insert` form (and no `insert` in its `_batch`/`delta`); its `update`, `upsert` and `delete` forms are unchanged, and a table left with no form at all gets no mutation field.
- **A valid PostgreSQL bulk `_batch` that binary COPY cannot stage no longer drops to the per-row path because of an enum or date column.** The chunked staging load bound every value without a cast, and PostgreSQL refuses a text parameter for an enum or `date` column, so the batch logged "Bulk batch staging failed" and ran row by row. Each placeholder is now cast to its column's type, as the per-row insert's is.
- **A model its metadata validation refuses answers a configuration error, not "Database connection failed."** Every request to an endpoint whose metadata fails validation (a key on the wrong engine, a rule naming a missing column) now answers "The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.", and the validator's text is logged at Error with the exception. Faults while the schema loads that are not validation failures still answer "Database connection failed."
- **A bulk-sized `_batch` on a PostgreSQL table with a `date` column stays on the fast path.** A `date` arrives as a GraphQL String, and binary COPY refused text for a date column, so every such batch at or above `bulk-batch-threshold` logged "Bulk batch staging failed" and ran row by row (the chunked fallback's text parameters are refused too). The staging stream now converts the canonical `yyyy-MM-dd` form, as it already did a canonical uuid; any other form still falls back, and the per-row path decides whether PostgreSQL accepts it.
- **PostgreSQL enum columns can be written and filtered.** A column of a `CREATE TYPE … AS ENUM` type is reported as `USER-DEFINED`, and Npgsql binds a label as `text`, which PostgreSQL will not assign to or compare with an enum. An insert, an update, a `_batch` below `bulk-batch-threshold` and a `filter` on such a column all failed with `DATABASE_ERROR`. A bulk-sized `_batch` wrote, but only after its staging failed (binary COPY had no type for the enum column) and it fell back to the per-row path with a warning. The parameter is now cast to the column's own type (read from `udt_schema`/`udt_name`), binary COPY writes the label to the enum type, and a label the type lacks answers `INVALID_VALUE`.
- **`<table>Pivot` over a date column works on PostgreSQL, and its labels no longer depend on the host's culture.** The cross-tab bound each pivot value in its wire form, so a PostgreSQL `date` (read as a date, sent as its ISO string) failed with `DATABASE_ERROR` ("operator does not exist: date = text"); each value is now bound as the driver read it. Each label, the key of every row's `cells`, was the value's `ToString()`: a `date` column, which the SQL Server and MySQL drivers return as a date-time, came out as `3/3/2026 12:00:00 AM` on an en-US host and `03.03.2026 00:00:00` on a de-DE one, and a decimal took the culture's separator. A `date` column's label is now `yyyy-MM-dd`, any other date-time is ISO 8601 (`2026-03-03T10:15:00.0000000`), and numbers use `.`.
- **Inserting into a PostgreSQL table with a composite primary key no longer fails with `DATABASE_ERROR`.** The insert read its identity with `SELECT lastval()`, which throws "lastval is not yet defined in this session" on a pooled connection that has advanced no sequence, and returns another table's sequence value on one that has. An insert or `_batch` into such a table failed whenever the pool handed out the first kind. The insert now returns no identity for a composite or absent key; the written key columns name the row.
- **An OData read that straddles a schema reload answers 503 `SchemaReloaded`, not 500 `InternalError`.** The intent executor refuses such a read with the retryable "The schema was reloaded while this request ran; send the request again.", but the OData endpoint's catch-all turned it into the generic `InternalError` envelope and logged it at Error, so a client could not tell it to retry. The refusal now carries the error code `QueryIntentExecutor.StaleModelCode` (`SCHEMA_RELOADED`), and OData answers it with status 503, code `SchemaReloaded`, the retry text and `Retry-After: 1`.
- **A MySQL `ENUM` label the column does not list answers `INVALID_VALUE`.** MySQL refuses it with error 1265 under SQLSTATE `01000`, which answered the sanitized `DATABASE_ERROR`, unlike the same refusal on PostgreSQL. A `_batch` at or above `bulk-batch-threshold` whose set-based statement such a value refuses (an `INVALID_VALUE` on any engine) now runs again on the per-row path, as a constraint refusal does, so the error names the action in `extensions.actionIndex`.
- **A gRPC write refused by `policy-self-deny` or `policy-write-scope` answers `PERMISSION_DENIED` with the refusal's text.** It answered `UNIMPLEMENTED` ("Method is unimplemented.") for a method the caller had just used. It now answers `PERMISSION_DENIED` with "The caller may not change these fields on their own row." or "The write is outside the caller's write scope.", the text GraphQL returns, and the refusal pgwire (`42501`) and RESP (`-NOPERM`) give. Other authorization denials are unchanged: `NOT_FOUND` on a `Get`, `UNIMPLEMENTED` elsewhere, so a missing tenant claim or a policy write deny still answers like a table the caller cannot see, the same on reads and writes.
- **OData answers a `$filter` or `$orderby` on a masked column, and a key path, with `400`.** A predicate on a column the caller may select but not filter on (`deny-mode: null`, or an encrypted column) answered `404 "The requested entity set was not found."` for a set the caller had just read. It now answers `400 BadRequest` with "A $filter or $orderby term uses a property this identity may not filter or sort on.", naming no column. A key predicate (`/odata/Orders(1)`) or navigation path answered `501`; single-entity key reads stay unsupported, and these paths now answer `400 BadRequest` with "Only entity-set collection reads are supported; address one entity with $filter, e.g. Orders?$filter=id eq 1.", checked before the set is resolved so a set that does not exist answers the same. The OData endpoint no longer returns `501`.
- **PostgreSQL: `xml`, geometric (`point`, `line`, `lseg`, `box`, `path`, `polygon`, `circle`), `macaddr8`, `bit varying`, `tsvector` and `tsquery` columns can be written.** These columns surface as GraphQL `String`, and Npgsql binds a string as `text`, which PostgreSQL will not assign to them: every insert or update that set one failed with `DATABASE_ERROR` ("column is of type xml but expression is of type text"). The parameter is now cast to the column's type, as `date`, `uuid` and enum columns already were. `bit(n)` is left as it was: its catalog name carries no length, and a cast to `bit` would be `bit(1)`.
- **PostgreSQL: a year-0001 (or year-9999) date or timestamp value binds as itself, not as `-infinity` (`infinity`).** Npgsql sends `DateTime.MinValue`, `DateOnly.MinValue` and `DateTimeOffset.MinValue` as PostgreSQL's `-infinity`, and the MaxValues as `infinity`, unless the process sets `Npgsql.DisableDateTimeInfinityConversions`. A front door that decodes a typed value hit it: gRPC Get of a `0001-01-01` date key answered `NOT_FOUND`, and an adapter write of `DateTime.MinValue` stored `-infinity`. Those values now bind as the text PostgreSQL reads as the year-0001 or year-9999 value.
- **A NaN or infinity in a float column no longer breaks every JSON door.** JSON has no number for them, and System.Text.Json refused to write one, so a PostgreSQL or SQLite row holding one answered an empty body on GraphQL and an internal error on OData, MCP, RESP and the binary WebSocket. Every JSON door now writes them as the strings `"NaN"`, `"Infinity"` and `"-Infinity"`, and a write accepts the same strings for a float column: the GraphQL `Float` input takes them as a variable or a literal, and a write through any other door binds the double they name. The OData spellings `INF`/`-INF` are not used: one spelling serves every door.
- **A filter or key lookup on a binary column finds its row.** Binary columns read as base64, but a filter or key compared the column with the base64 text, so on every engine GraphQL `_eq`/`_in`, OData `eq`, RESP `GET`/`MGET` and gRPC Get on a binary key found nothing. A base64 value compared with a binary column (`=`, `<>`, ranges, `_in`, `_between`) now binds the bytes it names, as a write does. A value that is not base64 (a PostgreSQL `\x` literal) still reaches the engine as text.
- **A GraphQL float literal in a filter is bound with its own digits.** The query builder read every float literal as a double, so `_eq: 99999999999999.9999` on a `DECIMAL(18,4)` key bound 100000000000000. MySQL compares a DECIMAL column with it exactly and found nothing; SQL Server and PostgreSQL compare through a double, so they also matched the key's neighbours (99999999999999.9998). A literal that a decimal holds exactly is now bound as that decimal; a binary floating-point column (`float`, `real`, `double`) binds the same double as before. Variables were not affected.
- **MySQL `FLOAT` columns read back the single they store, on every door.** MySQL's text protocol prints a `FLOAT` with six significant digits, so 1.17549435E-38 read back as 1.17549E-38 through GraphQL, the binary WebSocket, OData, MCP, RESP, pgwire and gRPC alike. The read path now projects a `FLOAT` column as `x * 1e0`, a DOUBLE holding the stored single exactly (and its sign, so a stored -0 reads as -0), so each door returns the stored value (written with the digits a double needs, for example `1.1754943508222875E-38`).
- **MySQL: a negative zero written to a `FLOAT` or `DOUBLE` column is stored as -0.** It was stored as +0. The cause is the driver, not the SQL: MySqlConnector writes a `-0.0` parameter as the text `-0`, which MySQL reads as the integer 0 (a driver-only repro, `MySqlTypeRoundtripTests.Driver_BindsNegativeZeroAsPositiveZero_AndTheTextMinusZeroE0AsNegativeZero`, binds `-0.0` with no BifrostQL code and reads back `0`). The MySQL dialect now binds a negative zero as the text `-0e0`, which MySQL converts to -0.
- **SQL Server: a `datetime` or `smalldatetime` value with more than three fraction digits can be written and filtered.** Reads return seven fraction digits (`2024-11-03T01:30:00.0030000`), but SQL Server converts text to `datetime` or `smalldatetime` only with three or fewer, so writing back a value a read returned, or filtering on it with `_eq`, `_in` or a range, failed with `DATABASE_ERROR`. The value now goes through `datetime2(7)` and is converted to the column's type on the server, which rounds it the way the column stores it: `datetime` to 1/300 s (`.000`, `.003`, `.007`), `smalldatetime` to the minute (below 30 s rounds down, 30 s and above up). A filter value rounds the same way, so it matches the row a write of that value stored.
- **SQL Server: `_eq` and `_in` on a `real` column find the row.** A filter value was bound as `float(53)`, and SQL Server compares a `real` column with it after widening the column, so a value the column stores as the nearest single (`1.1754944E-38`) never equalled it and the filter found nothing. The parameter is now cast to `real`, as the column stores it.

### Docs

- **The pgwire guide states what Npgsql needs.** It listed Npgsql prepared statements among the clients that work as they are. pgwire is text-format only, and Npgsql asks for binary results and sends typed parameters in binary, both refused with `0A000`. The guide now has an [Npgsql section](/BifrostQL/guides/pgwire/#npgsql-net) with the three settings (`EnableTypeLoading(false)`, `AllResultTypesAreUnknown = true`, `NpgsqlDbType.Unknown` parameters) and a snippet to copy.
- **The RESP guide says what a write that names the tenant column does.** `SET`, `HSET` and `MSET` may name a table's `tenant-filter` column: it is overwritten with the caller's tenant, not refused, exactly as a GraphQL `update` or `insert` that supplies it, so the row never moves tenant. `HSET` still counts the field in its reply. The guide now says so.
- **A resumed deferred undo no longer reports a false conflict on a row it already reversed.** To skip a reversed row, the resume compared the stored values with the delta's before image as text: `Convert.ToString` of the value against the JSON value. Those differ for a datetime, a decimal's scale, a uuid or binary data, so the resume replayed the inverse against the bumped concurrency token and reported `CONFLICT`, leaving the change set `partial`. The resume now serializes the stored value the way the before image was written and compares that.
- **SQL Server: writing NULL to a binary column works.** A NULL value binds as an untyped parameter, which SqlClient sends as `nvarchar`, and SQL Server refuses an implicit `nvarchar` to `binary` conversion even for NULL. Inserting or updating a `binary`, `varbinary` or `image` column to NULL failed with `DATABASE_ERROR`. The dialect now converts the parameter to `varbinary(max)` for those columns.
- **SQL Server: deferrable tables accept writes.** The deferred change-set store read the new change set's id with `SCOPE_IDENTITY()` in a second command, outside the insert's batch, where SQL Server returns NULL. Every write to a `deferrable: enabled` table failed with "Deferred change-set store did not return its generated identity." The insert and the identity read now run in one batch, as the regular insert path already did.
- **gRPC: List and Get work on a table with a binary column.** The read path hands a binary value over as base64 text, and the gRPC codec cast it to `byte[]`, so every List and Get on such a table failed with `Internal`. The codec now writes the bytes the text names.
- **A binary column written through GraphQL stores the bytes its base64 names.** Binary columns read as base64, and validation already measured them that way, but writes bound the base64 text itself. SQL Server refused it (no implicit nvarchar to varbinary), MySQL refused `BINARY(n)` values as too long, and PostgreSQL silently stored the text's ASCII as the `bytea` value. Every write path now decodes a base64 string bound for a `binary`, `varbinary`, `image`, `bytea` or MySQL blob column. A string that is not base64, such as a PostgreSQL `\x` hex literal, still reaches the engine as before.
- **OData: a `$filter` date/time literal with no offset is no longer judged in the host's time zone.** The literal check read `'9999-12-31T23:59:59.9999999'` as host-local time. It overflowed on conversion to UTC, so on a host west of UTC a storable value was refused with 400. Year 0001's first instant failed the same way on a host east of UTC. A literal with no offset is now read as UTC for the check, and the bound value is unchanged.
- **SQL Server `date` and `uniqueidentifier`, and MySQL `date`, `year` and `char(36)` columns, read again through GraphQL.** These columns surface as GraphQL `String`, but the driver hands back a `DateTime` or `Guid`. GraphQL's String scalar refuses those, so every row failed with "Error trying to resolve field". A non-string value on a `String` column field is now written as invariant text: `yyyy-MM-dd` for a `date` column, ISO 8601 for other date/times, and lower-case `D` form for a uuid.
- **Server validation no longer refuses date/time values the column can store at the ends of its range.** SQL Server `smalldatetime` refused any time on 2079-06-06 after midnight. MySQL `DATETIME` refused the last second of 9999-12-31, and MySQL `TIMESTAMP` refused its first day (1970-01-01) and last day (2038-01-19). The windows now end where the engine's do. For `TIMESTAMP`, which is read in the session time zone, the window is widened by the furthest zones and the engine judges the edge.
- **PostgreSQL: a NULL in a column read as text now reads as `null`, not `""`.** Columns the Postgres dialect projects through a text cast (`uuid`, `bytea`, enums, `xml`, `citext`, arrays, `point`, dates and timestamps, …) used `format('%s', x)`, which turns NULL into an empty string. A NULL value came back as `""` on GraphQL, pgwire, gRPC and every other door, so a client could not tell an unset value from an empty one. The projection now keeps NULL.
- **A table whose every column the database fills no longer breaks the whole GraphQL schema.** A SQLite table with only an `INTEGER PRIMARY KEY` (a rowid alias), or a table with only an identity key and computed columns, emitted `input Insert_<t> {}`; GraphQL has no empty input object, so the schema failed to build and no table on the endpoint could be queried. Such a table now offers no `insert` form (and no `insert` in its `_batch`/`delta`); its `update`, `upsert` and `delete` forms are unchanged, and a table left with no form at all gets no mutation field.

## 0.4.34 — 2026-12-05 (bug-hunt fixes, schema reload, outbox claims)

Tag `v0.4.34` · NuGet `0.4.892`

### Breaking

- **An empty array claim in an `auto-filter` matches no rows instead of failing with `ACCESS_DENIED`.** A caller scoped to no values (an empty `tenant_ids`, a manager of nobody) now reads an empty list, and an `UPDATE` or `DELETE` reaches no row; an `INSERT` is still refused as outside the scope. The generated SQL uses `1 = 0`, which every dialect accepts. A missing or null claim still fails closed with `ACCESS_DENIED`. Migration: a client that treated `ACCESS_DENIED` as "this user has no scope" should check for an empty result instead, and an identity source that padded empty arrays with a placeholder value can stop.
- **The synchronous `IBifrostAuthContextFactory.CreateUserContext` refuses an authenticated caller whenever a model names `user-context-function`, or might: an endpoint that reads metadata from a file or database source counts as naming one until its model has loaded.** It cannot call the function without blocking. A host whose metadata comes only from configuration and names no function is unaffected. Every BifrostQL gate already awaits `CreateUserContextAsync`; a host adapter or factory decorator that calls the sync method should await `CreateUserContextAsync` instead.
- **A `CHECK` violation answers `CHECK_VIOLATION`, not `DATABASE_ERROR`.** A write a `CHECK` constraint refuses now answers `extensions.code: CHECK_VIOLATION` with the message "The change does not satisfy a rule the database checks." and the constraint's name in `extensions.constraint`, like the unique, foreign-key and exclusion kinds. It is recognized on every dialect: PostgreSQL SQLSTATE `23514`, MySQL error 3819, SQL Server error 547 with the engine's `CHECK constraint` wording, SQLite extended code 275. A client that matched `DATABASE_ERROR` to catch a check should match `CHECK_VIOLATION`. An `IDatabaseErrorMapper` that returns null for a check now keeps `CHECK_VIOLATION`, and on SQL Server, MySQL and SQLite a mapper now sees a check too (with the constraint's name, no table).
- **A write of a value outside a column's `enum-values` is refused.** GraphQL insert, update, upsert, `_batch`, `save` and `sync`, and `IMutationIntentExecutor` (so every protocol adapter), answer `<field> must be one of: a, b.` with `extensions.code: BIFROST_EXECUTION_ERROR`, joined with `"; "` to any other refusal, instead of storing the value. Before, only server-rendered forms and `@bifrostql/react` checked the list `_dbSchema` publishes as `enumValues`. The comparison is case-sensitive on the value's text; `null` on a nullable column is allowed. A table or column with `server-validation: off` is not checked. A model whose stored data or clients use values missing from the list must add them to `enum-values` first.
- **A foreign-key violation answers `FOREIGN_KEY_VIOLATION` on SQL Server, MySQL and SQLite, not `DATABASE_ERROR`.** Only PostgreSQL (SQLSTATE `23503`) was recognized. A write that a foreign key refuses, either way (the row names a parent that does not exist, or the delete removes a row still referenced), now answers `extensions.code: FOREIGN_KEY_VIOLATION` with the message "The change refers to a record that does not exist, or removes one that is still referenced." on every dialect: MySQL errors 1451 and 1452 (and their old forms 1216 and 1217), SQL Server error 547 with the engine's `FOREIGN KEY` / `REFERENCE constraint` wording, SQLite extended code 787. MySQL and SQL Server also put the constraint's name in `extensions.constraint`; SQLite names none. A client that matched `DATABASE_ERROR` to catch a foreign key should match `FOREIGN_KEY_VIOLATION`. A deferred undo needs this to tell a refused row from a server fault on those dialects.
- **Model load refuses `enum-labels` that do not pair with `enum-values`.** Labels map to values by position. `enum-labels` without `enum-values` on the same rule, or with more or fewer labels than values, used to be dropped from `_dbSchema` silently; it now fails model load naming the object (`dbo.widgets.status [enum-labels]: 'enum-labels' has 2 label(s) for 3 value(s) …`). Fix: give one label per value in the same order, or remove `enum-labels`.

### Added

- **Reload the schema without restarting the host.** After a migration, `POST /_schema-reload` (mounted by `UseBifrostSchemaReload()`, and by the BifrostQL host unless `BifrostQL:SchemaReload:Enabled` is `false`), `IBifrostSchemaReloader.ReloadAsync()` in host code, or `NOTIFY` on a PostgreSQL channel named by `:root { schema-reload-channel: bifrost_schema }` reads the schema again and builds the model, metadata, profiles in use, GraphQL schema and `_dbSchema` answer off to the side. They are swapped in only when every step succeeds: running requests finish on the old model, and every front door, open pgwire, RESP, LDAP, binary WebSocket and MCP sessions included, uses the new one from its next request. A failed reload (a SQL Server deadlock against running DDL included) keeps the old model, logs a server fault and answers `503 {"status":"failed"}`; success answers `200` with the new model's `schemaHash`. The HTTP trigger needs a JSON `POST` from a caller holding the model's `policy-admin-role` (401 anonymous, 403 otherwise; a model with no admin role admits nobody). Requests coalesce to one running reload plus one queued, at most one start per `BifrostSchemaReloadOptions.MinInterval` (2 s). The channel listener reloads once each time its `LISTEN` is in place, the first time included, and reconnects with backoff; model load refuses `schema-reload-channel` on SQL Server, MySQL and SQLite. The gRPC contract stays fixed until a restart. See [Reloading the schema](/BifrostQL/concepts/schema-generation/#reloading-the-schema).
- **Postmark email sink, set by configuration.** A `Cdc:Postmark` section (`ServerToken`, `From`, optional `AggregatePrefix` default `email.`, optional `MessageStream`) sends every outbox row whose `aggregate` starts with the prefix through Postmark's `/email/withTemplate`: the template alias is the rest of the aggregate, and `To`, `TemplateModel`, `Cc`, `Bcc`, `ReplyTo`, `Tag` and `MessageStream` come from the payload. Other rows still go to the webhook or NATS sink, if one is configured. A section with no `ServerToken` or `From` fails host startup. Postmark refusals that no retry can fix (422 with error code 300, 402, 403, 406, 1101, 1109, 1122 or 1123) dead-letter the row at once; 401, other 422 codes, 429, 5xx and network faults retry with the dispatcher's backoff. See [Postmark email sink](/BifrostQL/guides/cdc-events/#postmark-email-sink).
- **`EventDeliveryResult.PermanentFailure`.** A custom `IEventSink` can return it to dead-letter a row on the first attempt, without using up the attempt budget or backing off the dispatcher.
- **`@bifrostql/react` validates writes from `_dbSchema` before sending.** `validateRow(rules, row, mode)` checks a row against the rules the server publishes per column (`required`, `minLength`, `maxLength`, `min`, `max`, `step`, `pattern`, `patternMessage`, `precision`, `scale`, `enumValues`, `inputType`, and the column type) and returns each refusal per field, worded as the server's write validation words it. `useBifrostMutation`, `useBifrostDiff` and `useBifrostBatch` take a `validate` option and reject a bad row unsent with a `BifrostValidationError` shaped like the server's refusal (same message, same `extensions.code`) plus `fieldErrors`. `useBifrostTable` / `BifrostTable` check edited cells by default (`validateSchema: false` turns it off). `required` follows the server: an update need not repeat untouched required fields.
- **`BifrostTable` groups, selects, menus and searches a related table.** New props: `groupBy={{ field, renderGroup }}` (a group row whenever the value changes), `selectable` (a checkbox column; `renderToolbar` receives `selectedRows`), `rowActionsMenu` (row actions in one dropdown), `defaultExpanded` (child rows open on load), and `searchFields` / `searchVia={{ table, fields, key }}`, also on `useBifrostTable`. `searchVia` reads the matching child rows' keys and filters with `or: [<own fields>, { <rowKey>: { _in: keys } }]`, so the search and paging stay on the server; keys are de-duplicated, an empty `_in` is never sent, a child read past `limit` (default 1000) or the server's row ceiling sets `search.truncated`, and a composite `rowKey` needs `parentKey`. Breaking for hand-built themes: `TableTheme` gains six required keys (`groupRow`, `selectCell`, `actionMenu`, `actionMenuItem`, `searchInput`, `searchNotice`).
- **`policy-write-scope` scopes inserts, updates and deletes by row, through membership tables if needed.** Terms are joined with `|`, and a row is in scope when any term holds. Each term is `column = {key}` or `column in schema.table(member_col: filter_col = {key}[, flag_col])`, for example `person_id = {person_id} | project_id in public.project_people(project_id: person_id = {person_id}, manages)`. The check is SQL in the write's transaction, so membership rows written earlier in the same `_batch`, `save` or server operation count. That is something `auto-filter` cannot do, because it needs the value in a claim. An insert is checked after the statement, in its transaction, against the row as stored, so a key the database fills and a membership row an `AFTER INSERT` trigger writes both count. A delete checks the stored row, and an update both the stored row and the row it leaves, so a row cannot be moved out of scope. A row outside the scope answers `ACCESS_DENIED` and the whole write rolls back, trigger rows included, with no event. An update or delete of a key that matches no row stays a zero-row no-op, and a stale concurrency token still answers `CONFLICT`. Reads are untouched, but `_can { update delete }` on the table reports the scope per row, from the same predicate over the stored row evaluated in the read's own SQL: `false` on a row an update or delete would be refused, and `false` rather than an error when the caller's key is missing. `policy-write-scope-exempt: <grants>` and the model admin role bypass it. A missing key refuses the write, and an empty array key matches nothing. Every write path is covered: generated writes, upsert, `_batch`, `delta`, `save`/`sync`, server operations, and `IMutationIntentExecutor` (pgwire, OData, gRPC). A filtered set-update is refused on such a table, its batches take the per-row path, and its batch inserts are written one by one. A malformed term, or a table or column the model lacks, fails model load. See [Scope writes through a membership table](/BifrostQL/guides/authorization/#scope-writes-through-a-membership-table).
- **`JwtSettings:Mapper: google | microsoft365` registers that OIDC claim mapper for `JwtSettings:Authority`.** A host can sign people in with Google or Microsoft 365 from configuration alone; before, only `AddBifrostOidcClaimMappers` in C# filled the issuer-to-mapper table, so a config-only host never normalized provider claims into the shared identity shape. An unknown value, or a `Mapper` with no `Authority`, stops startup with a message naming the key and the accepted values. Mappers from code and from configuration compose into one issuer table; an issuer registered twice stops startup. `OidcClaimMapperBuilder.AddNamed` registers a built-in mapper by the same name.
- **A column's `label` reaches every caller in `_dbSchema`.** Non-admin callers got only `display-format` and `display-format-preview` in column `metadata`, so generated lists, forms and export headers showed them raw column names. Column `metadata` now also carries the `label` pair. A table's `label` stays admin-only, because it names the label column and that column may be hidden from the caller; read `labelColumn`, which already falls back to a column the caller can see.
- **`:root { user-context-function: public.sign_in_context }` loads the caller's user context from a SQL table function.** BifrostQL calls it with `(user_id, email)` each time it builds an identity, on every front door (GraphQL and the other HTTP mounts, binary WebSocket, gRPC, MCP, pgwire, RESP, LDAP). Each column of its one row becomes a user-context key, `tenant_id` included, so the tenant, the person id and array claims for `auto-filter` can come from the database; a `roles` or `permissions` column is unioned with the token's, so policy grants, transition brackets and bypass roles see it. No row refuses the caller (403 on HTTP, a refused login on the wire adapters); a failing call is logged as a server fault and refuses the caller, never falling back to the token's claims. A column named after an identity key (`user_id`, `id`, `sub`, `email`, …) refuses every caller, so the database cannot rewrite the subject. The email is passed only when the provider has not marked it unverified (`email_verified`). The call runs in its own short transaction that commits only for an admitted caller, so a first-sign-in binding persists only when the sign-in is accepted. Nothing is cached: it runs once per request, message or connection login, like the grant resolver. PostgreSQL and SQL Server only; model load refuses the key on SQLite and MySQL. See [Loading the user context from a SQL function](/BifrostQL/guides/authentication/#loading-the-user-context-from-a-sql-function-user-context-function).
- **`:root { db-error-passthrough: P0001 }` shows a trigger's own sentence.** A write that fails with a database error whose code the model lists answers `extensions.code: VALIDATION_FAILED` with the message the SQL wrote, word for word, and `extensions.constraint` from PostgreSQL's `RAISE ... USING CONSTRAINT`. An entry is a SQLSTATE (PostgreSQL `P0001`, MySQL `45000` for `SIGNAL`) or a dialect error number (SQL Server's `THROW` number such as `51000`, MySQL `1644`, SQLite `1811` for a trigger's `RAISE(ABORT, …)`), matched exactly. Unlisted codes keep the sanitized answer. It applies to every GraphQL field (generated writes, `_batch`, `save`/`sync`, server operations); other front doors keep the sanitized answer. `BifrostExecutionError.FromListedDatabaseError` is the classifier. See [Passing a trigger's message through](/BifrostQL/guides/mutations/#passing-a-triggers-message-through).
- **`JwtSettings:Bearer` accepts bearer tokens on a configuration-only host.** A `Bearer` section (`Authority` or, for tests and development only, `SigningKey` with `Issuer`; `Audience`; optional `Issuer` and `Mapper`) makes `AddBifrostQL` register JWT bearer validation and a bearer-or-cookie selector, so a request with `Authorization: Bearer` is authenticated by its token and any other by the login cookie. Before, only the cookie and OIDC schemes came from `JwtSettings`, and a valid token got `401` unless the host wrote its own `AddJwtBearer` and policy scheme. Tokens go through the same identity mapping as the OIDC login (a mapper for their issuer, else the local claim shape; an issuer no registered mapper matches is refused with `403`), and a bearer request is never issued a session cookie. A section that cannot validate tokens safely stops startup with a message naming the key, even with auth off; a `SigningKey` logs a startup warning. `BifrostQL.Host` skips its own bearer wiring when the section is present. Do not also call `AddJwtBearer()` for the default scheme. See [JWT bearer tokens](/BifrostQL/guides/authentication/#from-configuration-jwtsettingsbearer).
- **A sign-out route for the configuration-only OIDC login.** With auth on and `JwtSettings` present, `UseBifrostQL` and `UseBifrostEndpoints` map `POST {JwtSettings:SignOutPath}` (default `/auth/logout`) ahead of the login gate. A `POST` with `Content-Type: application/json` ends the login cookie and answers `204`; with `JwtSettings:SignOutOfProvider: true` it answers `200` with `{"redirect": "<end-session URL>"}` for the page to navigate to, and the provider returns the browser to `/` (a provider with no `end_session_endpoint`, such as Google, gets `204` and a logged warning). Any other method answers `405`, and any other content type `415` with nothing signed out (the CSRF guard local auth's `POST` endpoints use). Before, only local auth could sign out. When local auth's `LogoutPath` is the same path, local auth keeps it; that collision with `SignOutOfProvider: true` stops startup. An invalid `SignOutPath` or `SignOutOfProvider` stops startup. A host route at the sign-out path mounted after `UseBifrostQL` is no longer reached; move it or set `SignOutPath`. See [Signing out](/BifrostQL/guides/authentication/#3-signing-out).
- **`rowsToCsv`, `triggerDownload` and `neutralizeFormula` are exported from `@bifrostql/react`.** An app building its own export (an export-all button, a report) can write CSV with the table's quoting and formula neutralisation and save it the same way, instead of copying them.
- **Row actions can be hidden or disabled per row.** `RowAction` takes `visible: (row) => boolean`, which leaves the action off rows it does not apply to, and `disabled: (row) => string | false`, which shows it greyed out with the returned reason as its `title` and accessible description (`aria-disabled`, still focusable; a click does nothing and the menu stays open). Both apply to inline actions and to `rowActionsMenu`, on top of `permission`.
- **The table's search term is kept in the URL.** With `urlSync` on (the default), `useBifrostTable` writes the debounced search term to `<prefix>_search` and seeds the term from it on mount, so a reload or a shared link reopens the same search, on the page the URL names; `BifrostTable`'s search input shows it. `UrlTableState` has a `search` field: `writeToUrl` leaves the URL's term alone when `search` is not given and removes it for `''`. A term longer than 500 characters in the URL is ignored.
- **Export every row of a table's current query, with truncation reported.** `useBifrostTable` returns `serverQuery` (`{ filter, sort, fields }`, the query its rows come from, including `searchVia`'s `_in` branch, minus paging), and `BifrostTable`'s `renderToolbar` receives it as `query` along with `exportAll()`. `export.exportCsv(true)` (and `exportExcel`, `exportJson`, `copyToClipboard`, `downloadFile` with `allPages`) now reads every matching row in one request instead of writing the loaded page with a console warning, and `export.fetchAll()` hands those rows to your own export. The read asks for one row past `export.maxRows` (default 10000): when that row comes back, or the server's row ceiling cut the read short, the export holds the first `maxRows` rows and resolves `{ rows, truncated: true }`.
- **Table columns can read through a relation.** `BifrostTable` and `useBifrostTable` accept dotted selection paths in `fields`, `columns[].field`, `groupBy.field` and `renderCell`: `client.name` or `_can.update` is selected as `client { name }` / `_can { update }`, and cells, group rows and exports read the nested value. Every segment must be a GraphQL name, so a path cannot add text to the document. A nested column is read-only and is not offered as a sort: the server sorts by the table's own columns only, so sorting is limited to those until it sorts through relations.
- **`_icontains`, `_istarts_with` and `_iends_with` match text ignoring case on every database.** `_contains` and its family compile to `LIKE`, whose case rule is the engine's: PostgreSQL's is case-sensitive on `text`, so `{ name: { _contains: "smith" } }` missed "Smith" there. The new operators sit on every `String` column's filter input and escape `%`, `_` and `\` like `_contains`. PostgreSQL runs them as `ILIKE`; SQL Server, MySQL and SQLite as `LOWER(column) LIKE LOWER(pattern)`, which ignores case even on a case-sensitive collation (SQLite's `LOWER()` folds ASCII only). `ISqlDialect.CaseInsensitiveLike` is the per-dialect seam. The `@bifrostql/react` filter allow-list and `@bifrostql/types` `FieldFilter` accept them. See [Filter operators](/BifrostQL/guides/queries/#filter-operators).
- **Sort by a to-one relationship's column: `projects(sort: [clients__name_asc, name_asc])`.** Each table's sort enum gains `<relationship>__<column>_asc` / `_desc` for the columns of every single-link parent (the columns the parent's own sort enum lists), so a list can be ordered by its client's name and then its own. The value is read by a correlated sub-query ANDed with the parent table's own read filters (tenant filter, `auto-filter`, soft delete, policy row scope), so a parent the caller cannot see sorts as `NULL`; a masked, read-denied or encrypted parent column is refused as a sort input with `ACCESS_DENIED`, like an own one. The primary key stays the tie-breaker. An own column whose name equals a generated member keeps the name; polymorphic links get no members; `<table>History` refuses them. See [Sorting by a related row's column](/BifrostQL/guides/queries/#sorting-by-a-related-rows-column).
- **`auto-filter` alternatives: `person_id:visible_person_ids | project_id:managed_project_ids`.** `|` separates alternatives that are ORed; comma-separated mappings inside one alternative are still ANDed, so `a:x,b:y | c:z` is `(a AND b) OR c`. Every read path applies the OR (queries, nested collections, `_agg`, `<table>Aggregate`, pivots, history, MCP and the other front doors). Writes need one alternative that holds: an insert must satisfy every mapping of one alternative; an update that sets a mapped column is refused when no alternative admits the new values, and otherwise reaches the row only if it stays inside some alternative; a delete uses the read predicate. A missing or null claim in any alternative refuses the request with `ACCESS_DENIED` rather than dropping that alternative; an empty array claim makes its alternative `1 = 0`. A value without `|` behaves as before. An empty alternative fails model load. See [Alternatives](/BifrostQL/guides/modules/#alternatives-).
- **A `_batch` refusal names the action that caused it.** An error raised while one action of a `<table>_batch` runs carries `extensions.actionIndex`, that action's 0-based position in the `actions` list as sent: database refusals (`CONFLICT`, `FOREIGN_KEY_VIOLATION`, `CHECK_VIOLATION`, `EXCLUSION_VIOLATION`, `INVALID_VALUE`, a `db-error-passthrough` `VALIDATION_FAILED`, a host `IDatabaseErrorMapper`'s own code), transformer refusals such as `ACCESS_DENIED`, `INVALID_BATCH_ACTION`, and a duplicate key refused by `batch-duplicate-policy`. The index ignores earlier duplicates collapsing and carries no row data. On PostgreSQL, consecutive inserts that share one `INSERT … RETURNING` run under a savepoint, and a refusal retries them one at a time to name the row (one extra statement before and one after each shared insert). A set-based (`bulk-batch-threshold`) batch the database refuses on a constraint wrote nothing and is run again on the per-row path to name the action. `save`, `sync` and the non-GraphQL front doors carry no index; it is on `BifrostExecutionError.ActionIndex` server-side. `@bifrostql/react`'s `useBifrostBatch` reports it as `BatchError.failed.index`, mapped to the caller's operation index.
- **`constraint-messages` words a constraint refusal and ties it to fields.** A table lists `constraint_name[column, ...] = Sentence.` entries separated by `|` (`public.clients { constraint-messages: projects_client_fk = This client still has projects. | clients_email_unique[email] = Another client already uses this email. }`). A write refused by a listed unique, foreign-key, check or exclusion constraint answers with the sentence, keeps `extensions.code` and `extensions.constraint`, and adds `extensions.columns` with the GraphQL field names. A registered `IDatabaseErrorMapper` still wins. Model load refuses a malformed entry, an unknown column and a constraint listed twice. GraphQL only: other front doors keep their own refusal text. `BifrostExecutionError.Columns` carries the fields server-side. `@bifrostql/react`: `BifrostGraphQLError.fieldErrors` lists each named field in the `BifrostValidationError.fieldErrors` shape. See [Mutations](/BifrostQL/guides/mutations/#wording-a-constraint-refusal).
- **`:root { policy-extra-grants: … }` adds grants to the `_policyGrants` catalogue.** A grant checked only in SQL (row-level security, a view) or in server code is named by no policy key, so a profile editor listing `_policyGrants` could not offer it. List it at the root (`policy-extra-grants: reports.export, billing.refund`); the names join the catalogue de-duplicated and sorted. The key grants and gates nothing. Model load refuses a list naming no grant, the rule `policy-row-scope-exempt` and `policy-write-scope-exempt` follow. See [Authorization](/BifrostQL/guides/authorization/#ask-first).
- **`@bifrostql/react` sorts a table by a to-one link's column.** A `sortable` column `client.name` is sent as the server's `client__name_asc` sort member, and offered only when the table's sort enum has it. See [React hooks](/BifrostQL/guides/react-hooks/).

### Changed

- **Outbox rows whose `aggregate` names no table are delivered.** A row written straight into the outbox by SQL, a trigger or a scheduled job (for example `email.invitation`) is an application event: its CloudEvents `subject` is the outbox row id, and each such row is its own ordering key. Before, the dispatcher failed these rows as an unknown aggregate and dead-lettered them after 5 attempts.
- **A `pattern` failure on a column with `title` but no `pattern-message` answers with the title.** The server said `<field> is invalid.` while `_dbSchema` published the title as `patternMessage`, so a client and the server worded the same refusal differently. Both now come from one derivation, as the `title` key has always documented.
- **`defaultExpanded` and Expand All read a page's child rows in one request.** `BifrostTable` sent one `childQuery` read per parent row. It now sends one read per page (`childFilterField: { _in: [page keys] }`, or an OR of key equalities for a composite key) and splits the answer by key; `expansion.fetchChildDataForRows(rows)` does the same for a custom table. Every child read now asks for one row past `childQuery.limit` (default 1000) instead of relying on the server's row ceiling silently: a batch that gets the extra row reads each parent on its own, and a single parent with more children than the limit shows its first `limit` with `truncated: true` on `getChildData(rowId)` (`BifrostTable` says so under the rows). The `childFilterField` columns are always selected now, so the answer can be matched to its parent.
- **`useBifrostTable`'s export actions return a promise.** `exportCsv`, `exportExcel`, `exportJson` and `downloadFile` returned `void`; with `allPages` they read from the server first, so each now resolves to `{ rows, truncated }` (as does `copyToClipboard`, which resolved to `void`). A caller that ignores the result is unaffected; one with `no-floating-promises` linting should `void` or await the call.

### Fixed

- **A nested collection paged with an offset near `int.MaxValue` returns an empty page and the real total.** The per-parent window's bounds (`offset + 1`, `offset + limit`) were summed as 32-bit integers, so `posts_children(offset: 2147483647)` wrapped the lower bound negative: every parent's `total` read `0`, on every engine. The bounds are now summed as 64-bit integers.
- **A nested paged collection comes back in its sort order on MySQL.** Each parent's page is numbered by `ROW_NUMBER()` in the requested sort, but the windowed statement has no ORDER BY of its own, and MySQL returns the rows re-sorted by the parent alone (it evaluates the `COUNT(*) OVER (PARTITION BY parent)` window last). `customers { orders(sort: [amount_asc]) }` returned the right rows with the right `total`, in an order the sort never asked for; many-to-many collections did the same. Each parent's rows are now put in row-number order when they are read, on every engine.
- **`_agg(operation: Count)` over a row with no related rows is `0`, not `null`.** The aggregate statement joins with INNER JOIN, so a parent with nothing to count has no group row, and its count read `null` on every engine; MCP declared aggregate includes did the same. `Sum`, `Avg`, `Min` and `Max` of no rows stay `null`.
- **A `save` or `sync` child gets its parent's key in the columns of the link it is nested under, every column of it.** The child's key column was found by the parent's table, not the link: under `users { follows_by_followee: [...] }` a new follow got the user's key in `follower_id`, the column of the other link to `users`. And only one column was wired: a child of a composite link (`commit_parents` under `commits`, keyed `(repo_id, child_sha)`) got the parent's insert result in its first column and nothing in the others, so the insert failed with a database error or, on a tenant-scoped table, was refused as "A referenced row is not available.". Each column of the link is now copied from its parent column, from the parent row as submitted or, when the parent's own links resolve during the write, from that row once they have.

- **A migration and `NOTIFY` that land before the `schema-reload-channel` listener's first `LISTEN` are no longer lost.** The listener starts once the model has loaded and published, then connects and runs `LISTEN`. Only a reconnect reloaded to catch up; the first `LISTEN` did not, on the assumption that the gap was milliseconds. Under load it is seconds, and a `NOTIFY` in it reached nobody, so the host served the stale model until the next trigger. Every `LISTEN`, the first included, now reloads once, through the reloader and its coalescer like any other request, so it cannot storm. A host with a reload channel therefore reads the schema twice at startup.
- **Deferrable tables accept writes on SQL Server.** The change-set store inserted its `change_sets` row and read the generated id back with `SELECT SCOPE_IDENTITY()` in a second command. A parameterized INSERT runs inside `sp_executesql`, a scope of its own, so that read returned NULL and every insert, update or delete on a `deferrable` table failed with "Deferred change-set store did not return its generated identity." The INSERT and the identity read now run in one command, as every other insert path does. PostgreSQL (which uses `RETURNING`), MySQL and SQLite were not affected.

- **A refreshed bearer token no longer invalidates the caller's page tokens and cursors.** The bearer path copies every raw token claim into the user context, including `exp`, `iat`, `nbf` and `jti`, and the identity fingerprint that continuation tokens are bound to hashed them too. So one caller presenting a second access token (after a refresh, or a client that mints one per call) had its gRPC `page_token` (`INVALID_ARGUMENT`, "The page token provided is not valid.") and OData `$skiptoken`/`@odata.nextLink` refused as another caller's, and its feed ETags missed. The fingerprint now leaves those four per-token claims out. Every claim that says who the caller is (subject, roles, tenant, raw claims a row scope reads) still binds, so another principal's token is still refused.

- **A host with a fast clock no longer takes another host's live CDC outbox claim.** The outbox claim (`claimed_until`) was stamped and checked with each host's own UTC clock. A host whose clock ran ahead read other hosts' live claims as lapsed and delivered their rows again. A host whose clock ran behind left lapsed claims stranded. Claims are now stamped and compared with the database server's clock inside the claim statement (`SYSUTCDATETIME()` on SQL Server, `CURRENT_TIMESTAMP` on Postgres, `UTC_TIMESTAMP(6)` on MySQL), so hosts no longer need agreeing clocks. No schema change. Custom `ISqlDialect` implementations gain `UtcNowSql` and `UtcNowPlusSecondsSql`, whose defaults are SQL-standard `CURRENT_TIMESTAMP` arithmetic.

- **Several hosts can drain one CDC outbox without delivering an event twice or out of order.** Every host that registers BifrostQL runs the outbox dispatcher, and the dispatcher took no claim on the rows it read. Two hosts sharing one database both delivered the same events, and could deliver a key's later event before its earlier one. The outbox now takes two optional columns, `claimed_by` and `claimed_until`. With them, each pass locks the rows it is about to deliver, skipping rows another host is claiming at that moment (`FOR UPDATE SKIP LOCKED` on Postgres and MySQL 8, `UPDLOCK, READPAST, ROWLOCK` on SQL Server), and stamps them with a two-minute claim. A row another host holds also holds back the later events of its key. A pass renews a row's claim just before delivering it, so the rows of a host that stops are retried by another host once its claims lapse. Claims use the database server's clock, so host clocks need not agree.

  **Upgrade step for scaled-out deployments.** You create the outbox table, so add the two columns yourself (SQL Server `ALTER TABLE dbo.__outbox ADD claimed_by NVARCHAR(64) NULL, claimed_until DATETIME2 NULL;`, Postgres `ALTER TABLE public.__outbox ADD COLUMN claimed_by TEXT NULL, ADD COLUMN claimed_until TIMESTAMPTZ NULL;`, MySQL `ALTER TABLE __outbox ADD COLUMN claimed_by VARCHAR(64) NULL, ADD COLUMN claimed_until DATETIME(6) NULL;`). A single-host deployment needs no change. Without the columns the dispatcher keeps working as before and logs a warning once on SQL Server, Postgres and MySQL. Model load refuses an outbox that has only one of the two columns.

- **A held CDC event is no longer overtaken by a later event for the same row.** The outbox dispatcher read only dispatchable rows, so while a deferred change set held its event (`hold-events`), a later event for the same `aggregate` and primary key, from a change set already released or from a table that does not hold, was delivered first. On release the held event then arrived after it, out of `id` order. A held event now holds back its key's later events, the same way a failed delivery does, and other keys keep flowing. Release delivers the key's events in `id` order. An undone change set's discarded events block nothing.
- **A per-row `_agg` over a to-one link counts each row's parent once.** `employees { data { _agg(value: { companies: { column: revenue } } operation: Sum) } }` read each employee's company once per employee on the page who shares it: two employees of one company each got twice its revenue (and a `Count` of 2). The aggregate now reads each key once.

- **A group key named twice groups once.** `ordersAggregate(groupBy: [region, region])` and `ordersPivot(rowKeys: [region, region], …)` projected the column twice under one name, so the field failed with a database error on every engine. The repeat is now dropped (first wins), as for a sort that names a column twice.

- **A relationship in a host filter is scoped on every hop, not only on a direct read.** A filter transformer may scope a table through a relationship (`team_members` visible only through a visible `orgs` row). On a direct read the traversed table's own filters apply inside that relationship, but on three other paths they did not: a many-to-many junction, an `_agg` hop, and the parent read by a to-one sort (`clients__name_asc`). A row visible only through a parent the caller cannot see (a soft-deleted org) was listed, counted and sorted by on those paths. They now scope the traversal the same way.

- **A sort that names one column twice orders by its first token, on every engine.** `sort: [name_desc, name_asc]` (or `[id_desc, id_asc]`) failed on SQL Server with a database error ("A column has been specified more than once in the order by list") and ran on SQLite, PostgreSQL and MySQL. The later token for a column is now dropped, so the query orders by `name_desc` everywhere. A repeat could only break ties the first token already broke.

- **One stuck CDC key no longer stalls every other key once its backlog fills a batch.** The outbox dispatcher reads 100 rows per pass and holds back a key whose head row failed, so that key's later rows wait. When the stuck key had 100 or more pending rows, every pass read only those rows and no other key was reached until the stuck key's rows dead-lettered one at a time (about half a minute each at the default five attempts). That broke the documented promise that a transient failure blocks only its own key. When a key fails and the batch was full, the pass now reads the next batch, still skipping that key's rows, up to 1,000 rows per pass. A stuck key with more than 1,000 queued rows still delays the keys behind them.

- **A `save` whose root update or delete matches no row no longer raises a write event.** A `save` states each node's verb, so an update or delete whose key matches nothing (a missing row, or one a tenant or policy filter scopes away) is not an error. The resolver still told every `IMutationObserver` (workflow `on-mutation` triggers, engine metrics) that the root was written, with the caller's submitted data and no affected-row count. Observers now hear a `save` root only when it changed a row, with its verb and `AffectedRows`, the way `sync`, the single-row mutations and batches already did. This also applies to a `save` that records an operation id.
- **A pgwire JOIN reads the table it names, not a same-named table in another schema.** The translator matched the JOIN target to the FROM table's foreign keys by bare table name. With `dbo.users` and `archive.users` both present and `orders` linked only to `archive.users`, `SELECT … FROM orders o JOIN dbo.users u ON o.user_id = u.id` was accepted: the join-edge visibility check looked at `dbo.users`' columns, but the query read `archive.users`. The match now compares schema and name, so that JOIN is refused with `0A000 no schema relationship connects …`, like any unrelated table.

- **A feed keeps serving when a row holds a character XML cannot carry.** A title, body or link value with a control character (such as U+0001 or NUL) or a lone surrogate made the XML writer throw, so the whole feed answered 500 for every reader until the row changed. Anyone who could write a row could take the feed down. Each such character is now written as U+FFFD, and the rest of the feed is served.

- **Withdrawing `grpc-write: enabled` by schema reload closes the gRPC write methods.** Insert/Update/Delete are mapped at startup for tables that opt in. After a reload that removed the opt-in or the table, those methods kept writing until a restart. Each write now re-reads the opt-in from the live table first and answers `UNIMPLEMENTED` ("Method is unimplemented.") when it is gone, the same answer as a method that was never mapped. Writes then run on the live table, as reads already did.

- **gRPC and MCP writes reach a table whose name another schema shares.** The gRPC write methods and the MCP `bifrost_insert`/`bifrost_update`/`bifrost_delete` tools resolved the table, then handed the mutation executor its bare name. With `sales.orders` and `hr.orders` both present, the executor finds `orders` ambiguous, so gRPC answered `INTERNAL` and MCP `execution_error` even when the caller named the table in full. Both now pass the schema-qualified name, through the new public `MutationIntent.TableNameOf(IDbTable)`.

- **S3 signature checks accept object keys that need percent-encoding.** The verifier built the canonical URI from the request path's already-escaped form and escaped it again, so a key with a space, a non-ASCII character or `{`, `|` and similar characters (`a b.txt` became `a%2520b.txt`) always failed with `SignatureDoesNotMatch`, for header-signed and presigned requests alike. The decoded path is now encoded once, as AWS clients sign it.
- **An alias that takes a column name the engine reads is refused, not answered with another row's data.** A link is correlated by result-set column name: the parent's foreign-key column under its own name, and the child's `src_id`. A client alias with one of those names displaced the engine's column. `orders { customer_id: id customers { id } }` handed each order the customer whose id equals the order's id, and `customers { orders { data { src_id: id } } }` returned the customer's id as the order's. Such an alias (also one naming a key column an `_agg` or a provider computed column reads) now fails that field with "The alias '<name>' names a column the query reads to resolve a relationship or aggregate. Choose another alias." Other root fields are not affected.

- **A negative `offset` reads as no offset on every engine and surface.** It reached SQL as given: SQL Server refused `OFFSET -3 ROWS` with a database error, SQLite, PostgreSQL and MySQL dropped it, and a nested paged collection shrank its window by it (`posts(limit: 10, offset: -3)` returned 7 rows). It now reads as `0` everywhere, as `_table`'s `offset` already did.

- **A many-to-many collection respects the junction table's read filters.** The collection walks source → junction → target, and only the target's filters (tenant, soft-delete, auto-filter, policy row scope) were applied; the junction was joined bare. A soft-deleted membership row still linked its target: with `team_members { soft-delete: deleted_at }`, `teams { people { … } }` listed people whose membership was revoked, and counted them in `total`. The junction's combined filter is now applied in the bridge join, so a junction row the caller cannot see links nothing.

- **A two-hop `_agg` path joins its second hop on the right column.** An intermediate hop carried the first link's key column name forward instead of the second link's, applied to the wrong table. `customers { _agg(value: { orders: { products: { column: price } } }, operation: Sum) }` joined products on `orders.id` instead of `orders.product_id`, so it summed whatever products shared an order's id. A path through a to-one link first (`orders → customers → regions`) failed with a database error. Every hop now joins on the next link's own column.

- **Declarative MCP tools are checked again when the schema changes.** Host start refuses a model that breaks a tool in the `AddBifrostMcpTools` document, but a schema reload swapped such a model in. After that, `tools/list` failed for every tool with a bare "An error occurred.", and calls to the broken tool faulted. A reload now runs the startup checks on the new model before the swap. A model startup would have refused fails the reload, which is logged as a server error, and the previous model keeps serving. A model loaded after a schema reset (`ResetSchema`) is not reloaded, so nothing refuses it. In that case a tool the model breaks is left out of `tools/list`, logged at Warning, and answers "Tool '<name>' is unavailable: …" when called. The other tools keep serving.

- **`POST /_schema-reload` refuses an unacceptable credential with 403, like every other mount.** A credential the deployment cannot project (a token from an OIDC issuer with no claim mapper, a principal with no subject) got `401 Authentication is required.`, which tells the client to sign in again with the same credential. The GraphQL, frontend, binary, chat and workflow mounts answer `403 The caller identity is not accepted by this deployment.`, and the reload trigger now does too. An anonymous caller still gets 401.

- **The `schema-reload-channel` listener releases what it stops and lets reloads finish at shutdown.** Each listen's cancellation token source was cancelled but never disposed when a reload renamed the channel, a reset dropped the listen, or the host stopped, so a long-running desktop session leaked one per change. Each listen now disposes its source when its loop ends. `StopAsync` also returned while a reload started by a `NOTIFY` (or a reconnect) was still running, so the host could dispose services that reload was using. It now waits for those reloads to finish, for no longer than the host's shutdown token allows.

- **A schema reset closes the `schema-reload-channel` listen at once.** After `ResetSchema` (the desktop UI's connection switch), nothing is published for the endpoint until the next request loads a model. Until then, or for good if no request came, the listener kept its `LISTEN` connection open to the database the user had left. `PathCache` now raises `WasReset` for each path it clears, and the listener drops that endpoint's listen when it fires. The next load starts a fresh listen, which catches up once like every `LISTEN`.

- **A schema reset that overtakes a reload is reported as superseded, not as a server fault.** When `BifrostSetupOptions.ResetSchema` (the desktop UI's connection switch) landed while a reload ran, the reload correctly discarded its model, but it was logged as an Error-level server fault and reported as "The schema reload failed; the previous schema is still being served". That was untrue, because the reset had retired the previous schema. `SchemaReloadResult` now carries `Superseded = true` with the message "The schema was reset while the reload ran; the reloaded schema was discarded and the next request loads the schema again.", logged at Information (Debug for a notification-triggered reload). `POST /_schema-reload` answers `409 {"status":"superseded", …}`.

- **A protocol-adapter read that straddles a schema reload no longer runs under the old rules.** An adapter builds its query against the model `IQueryIntentExecutor.GetModelAsync` returns, then calls `ExecuteAsync`, which resolved the endpoint again. If a reload swapped models between the two calls, the read ran its old table, with that table's tenant, policy and soft-delete metadata, under the new model. A request served after a tightening reload (a new `tenant-filter`, say) still returned every tenant's rows. `ExecuteAsync` now refuses a query whose table is not the current model's table with a retryable error, `QueryIntentExecutor.StaleModelMessage` ("The schema was reloaded while this request ran; send the request again."), logged at Debug. Mutation intents name their table and resolve it with the model in one step, so they were not affected.

- **`@bifrostql/react`: `groupBy` through a to-many relation is refused.** A `BifrostTable` or `useBifrostTable` `groupBy` field such as `contacts.name` reads a list per row, and each list was a new value, so every row was put in a group of its own. It now throws an error naming the field; group by a column or a path through to-one relations.
- **`@bifrostql/react`: `useBifrostTable`'s `groupBy` groups by a dotted field (`client.name`).** `computeGroups` read the field as a flat key, so every row fell into one `undefined` group, while `BifrostTable`'s own `groupBy` read through the related object. Both now read the same way.
- **`@bifrostql/react`: client-side filtering applies `_nstarts_with`, `_nends_with`, `_nbetween`, `_like` and `_nlike`, and refuses an operator it cannot evaluate.** With `clientSideFilter` on, these operators fell through the operator switch and matched every row. They now filter as the server does (`_like` reads `%` and `_` as wildcards and a backslash as the escape, case-sensitive, as on PostgreSQL), and any other operator throws instead of matching everything. `@bifrostql/types` `FieldFilter` declares the five operators the server's string and range filter inputs already accept.
- **`@bifrostql/react`: client-side `_contains`, `_ncontains`, `_starts_with` and `_ends_with` are case-sensitive, like the server.** With `clientSideFilter` on (and for computed columns), these operators folded case, so `_contains: 'alice'` kept `Alice` where the server's `LIKE` (case-sensitive on PostgreSQL, and documented case-sensitive in `@bifrostql/types`) would not. Use `_icontains` / `_istarts_with` / `_iends_with` to ignore case.
- **`@bifrostql/react`: client-side sorting orders a dotted column (`client.name`).** With `clientSideSort` on, the table sends no sort to the server and sorts the fetched rows itself, but it read the sort field as a flat key (`row['client.name']`), which a nested row never has, so a sort on a to-one link's column left the rows in arrival order (in the table and in export-all). It now reads through the related object, as the cell does.
- **`@bifrostql/react`: client-side filtering applies `_icontains`, `_istarts_with` and `_iends_with`.** With `clientSideFilter` on, `useBifrostTable` filters fetched rows itself and does not send its column filters to the server, but its operator switch had no case for the three case-insensitive operators, so a filter such as `{ name: { _icontains: 'smi' } }` kept every row (and export-all exported them). They now match ignoring case, as the server does.
- **A schema reload that changes only metadata reports a new `schemaHash`.** The fingerprint a reload reports covered tables, columns and model-level metadata, but not table or column metadata. A reload that picked up a policy or tenant-filter change from an `IMetadataSource` answered `"changed": false` with the old hash, and two hosts serving different policies reported the same fingerprint, so a deployment could not use it to check that every instance had the change. The fingerprint now covers metadata at every level. A reload with nothing changed still reports the same hash.

- **gRPC reads follow a schema reload's policy, tenant and soft-delete metadata.** Each gRPC method was bound to the table object of the model loaded when `MapBifrostGrpcAsync` ran, and Get, List and Stream checked visibility, chose columns and ran the read pipeline on that object. A schema reload that tightened metadata from an `IMetadataSource` (a column denied with `policy-read-deny`, a table closed to a role, a new `tenant-filter`) took effect on GraphQL and every other front door, but gRPC kept answering under the startup rules until a restart: a denied column still came back in every row. The gRPC contract (methods and message fields) is still fixed until a restart, but each read now runs on the endpoint's live table with the same schema and name. A table the reload removed answers like a method that does not exist, and a dropped column is left out of each row.

- **The `schema-reload-channel` listener follows a switch to another database.** The listener kept a running `LISTEN` whenever a newly loaded model named the same channel, without checking which database it was listening on. After the desktop UI switched connections (which resets the schema cache), the next load from the new database named the same channel, so the listener stayed connected to the old database. A `NOTIFY` on the new database never reloaded anything, and a connection to the old one stayed open. The listener now restarts on the new database when the channel name matches but the database does not. A reload of the same database keeps the running listen. `PostgresNotificationListener` instances are equal when their connection strings match.

- **A SQL Server model load that deadlocks with concurrent DDL fails with an error that says so.** The SQL Server schema reader queried the `INFORMATION_SCHEMA` views, whose per-object metadata functions (`COL_NAME`, `COLUMNPROPERTY`, `OBJECT_ID`) take a schema-stability lock on each table while the read already holds a shared lock on its catalog row. A `CREATE` or `DROP TABLE` takes the same two locks in the opposite order, so a model load that overlapped a migration could be chosen as a deadlock victim (SQL Server error 1205) and failed with the driver's bare "Rerun the transaction". The reader now reads the `sys.*` catalog views joined by id, with no per-object metadata function, and returns the same schema. That makes the deadlock rarer but does not remove it, because the catalog views still take both locks. The read is not retried. A deadlocked read now fails the load with an `InvalidOperationException` naming the schema read and the concurrent DDL, with the driver's exception inside. The host logs it and loads again on the next request.

- **An LDAP or RESP session that was told it authenticated stays open past the pre-auth deadline.** The LDAP bind `Success` and the RESP `+OK` (to `AUTH` and to `HELLO … AUTH`) were written before the pre-auth deadline was retired, which happened only when the connection loop came round again. If `AuthenticationTimeout` ran out in that gap, the deadline still fired, and every later reply write on the session (bounded by that deadline) failed, so the server closed a session it had just accepted. The deadline now follows the bind or AUTH outcome before the response is written.
- **A model load no longer fails when another session creates or drops tables while it reads the schema.** The schema reader runs its catalog queries one after another, so a table created between the columns query and the tables query failed the load with `KeyNotFoundException`, and a table dropped in between left its columns without a table. A host starting while a migration runs hit it. PostgreSQL now reads every catalog query in one read-only `REPEATABLE READ` snapshot. MySQL and SQL Server catalogs give no snapshot across statements, so their readers leave out a table whose columns the read did not see and the columns of a table it did not list; the next model load picks the table up. On SQL Server a column whose table is being created or dropped mid-read is left out too, where it used to fail the load converting a NULL identity flag.
- **`policy-self-deny` no longer blocks rows whose self column is `NULL`, and refuses the caller's own row with `ACCESS_DENIED`.** The update carried `self_column <> @user_id`, which is never true for `NULL`, so a person who had never signed in (`auth_subject` NULL) could not be edited: the update matched no row, and on a `concurrency-token` table it answered `CONFLICT`. It now carries `(self_column IS NULL OR self_column <> @user_id)` on every database. An update that writes a self-deny column on the caller's own row answered with a silent zero-row result, or a misleading `CONFLICT` on a token table. It is now refused with `ACCESS_DENIED` and `The caller may not change these fields on their own row.` A row another tenant owns, or a key that matches nothing, keeps its zero-row answer. `_can.update` is computed from the same SQL, so it agrees with the write. See [Rules the admin cannot bypass](/BifrostQL/guides/authorization/#rules-the-admin-cannot-bypass).
- **`policy-self-deny` can no longer be sidestepped by moving a row onto the caller.** The rule judged only the stored row, and the self column (`user_id` by default) was an ordinary writable column. So a caller could set a denied field on a row that belonged to nobody and bind the row to themselves in the same update (`owner_id: <me>, permission_profile_id: 9`), or give their own row away, change the field, and take the row back. An update that writes the self column to the caller's own user id is now refused with `ACCESS_DENIED` and `The caller may not change these fields on their own row.` Writing it to anyone else's id, or to `NULL`, still works, and a self column that is the primary key never could be written. See [Rules the admin cannot bypass](/BifrostQL/guides/authorization/#rules-the-admin-cannot-bypass).
- **`policy-self-deny` now covers inserts, so a caller can no longer delete their own row and insert it again with new protected values.** The rule judged updates only. Any caller allowed to create rows could delete their own row (no rule stopped that) and insert it again with the protected field set (`id: <me>, permission_profile_id: <admin>`), or insert a new row bound to themselves. Each inserted row is now read back by its key in the write's transaction. If its self column holds the caller's user id, the insert is refused with `ACCESS_DENIED` and `The caller may not change these fields on their own row.` That happens when the insert wrote a self-deny column, or left one to a non-NULL default. It doesn't matter who filled the self column: the client, a `populate: created-by` audit column, a default or a trigger. This applies to the single insert, `_batch`, `save`, the insert half of an upsert, and the intent executor the adapters write through. Inserts into such a table now take one statement per row. An insert whose key can't be read back is refused. A row for someone else, or the caller's own row with no protected value, inserts as before. A caller who deletes their own row and then undoes the delete is now refused too, when the row carried a protected value. See [Rules the admin cannot bypass](/BifrostQL/guides/authorization/#rules-the-admin-cannot-bypass).
- **The `microsoft365` claim mapper reads the tenant from a bearer token.** `JwtSettings:Bearer` validates tokens with ASP.NET's default inbound claim mapping, which renames an Entra token's `tid` claim to `http://schemas.microsoft.com/identity/claims/tenantid`. The mapper looked only for `tid`, so a token mapped by `Bearer:Mapper: microsoft365` (or `JwtSettings:Mapper` on a host whose OIDC login maps claims the same way) projected no `tenant_id`, and a tenant-filtered table refused every bearer caller. The mapper now reads its tenant claim type under both names.
- **The OIDC claim mapper runs on BifrostQL's own OIDC login, and an unverified email stays out of the identity.** The mapper is picked by the id_token's `iss` claim, but ASP.NET's OpenIdConnect handler deletes `iss` by default, so on the login `AddBifrostQL` registers from `JwtSettings` neither `JwtSettings:Mapper` nor `AddBifrostOidcClaimMappers` ran: the principal was read through the local claim shape (provider `unknown`, no tenant or group mapping). That handler now keeps `iss`. A host that registers its own `AddOpenIdConnect` handler must call `options.ClaimActions.Remove("iss")` for a mapper to run on it. Once the mapper ran, the login gate re-issued the cookie without the raw `email_verified` claim, so an address the provider marked unverified reached the `user-context-function`. A mapped identity now has no email when the provider sends `email_verified` other than `true`, so the address is absent from the user context, `GET /auth/session` and grant resolvers too.
- **A `user-context-function` can no longer replace the claim a deployment configured as its `user-audit-key`.** The function's result was refused only for the default identity keys (`user_id`, `id`, `sub` and the rest). A model with `user-audit-key: oid` stamps every created-by/updated-by column and history actor from the caller's `oid` claim, and a function returning an `oid` column silently replaced it, so the database decided who authored every write. A function column named after the model's `user-audit-key` now refuses the caller, before the function's transaction commits, whenever the caller's identity already carries a value under that key. When the identity carries none, the function may still supply it (the documented `person_id` pattern). The user id key is not configurable (`user_id` is always reserved). See [Loading the user context from a SQL function](/BifrostQL/guides/authentication/#loading-the-user-context-from-a-sql-function-user-context-function).
- **`BifrostTable` shows the child rows `childQuery` reads.** An expanded row fetched its children and then rendered only `renderExpandedRow(row)`, which never saw them, so the read was wasted. `renderExpandedRow` now receives them as a second argument, `(row, { data, loading, error })`, and without a renderer a `childQuery` table lists the child rows in a nested table of `childQuery.fields`. Renderers that take one argument keep working.
- **Expanded rows' child rows refresh.** `useBifrostTable` cached each expanded row's children for the life of the table, so a refetch, a filter change or a write never reached them. Child reads are now query-cache entries under the usual bifrost keys: a write that invalidates the child table (`invalidateQueries: ['orders']`) re-reads them, and so does every refetch of the parent rows. Re-expanding a row whose read failed tries it again. `clearChildCache` still forgets a row's read.
- **A table's selection is cleared when its filters or search change.** `useBifrostTable` kept checked rows after a column filter, the controlled `filter` or the search term changed, so `renderToolbar`'s `selectedRows` could hand a bulk action rows the user could no longer see. The selection now clears whenever the set of rows the query matches changes; paging and sorting still keep it, and `selection.clearSelection()` is unchanged.
- **Table exports neutralise spreadsheet formulas.** A CSV, Excel (TSV) or clipboard export wrote cell text such as `=HYPERLINK(...)` or `@SUM(...)` as is, so opening the file in a spreadsheet ran it (CSV injection). A cell that starts with `=`, `+`, `-`, `@`, a tab or a carriage return now gets a leading `'`, per the OWASP guidance, headers included. Plain numbers such as `-5` are left alone.
- **MCP `bifrost_search` and LDAP substring filters ignore case on PostgreSQL.** Both promise a case-insensitive match but pushed a case-sensitive `LIKE` to the database, so on PostgreSQL `bifrost_search` for "acme" missed "Acme Corp", and an LDAP `(cn=*smith*)` hid "Smith" before the case-insensitive evaluator saw it. Both now push `_icontains` / `_istarts_with` / `_iends_with`. OData `contains()` stays case-sensitive, as the OData spec defines it, and pgwire `LIKE` keeps PostgreSQL's case-sensitive meaning (`ILIKE` is still refused as unsupported).
- **Undoing an insert deletes a row that has NULL columns.** The inverse delete matched the row on every captured column, and `col = NULL` matches nothing, so any imported row with a NULL column was reported in `conflictRows` and kept. It now matches the primary key and the captured concurrency token only, the drift check `deferrable` already requires. A direct SQL write that leaves the token unchanged is no longer seen as drift by an insert's undo; see [Reversal rules and concurrency](/BifrostQL/guides/deferred-effects/#reversal-rules-and-concurrency). Undoing an update already matched by key and token, and undoing a delete re-inserts the captured row; both write NULLs back, now pinned with NULL columns on SQLite and PostgreSQL.
- **A deferred undo goes on past a row the database refuses, and reports why.** An undo replays one inverse per row, each in its own transaction, and only `CONFLICT` counted as a conflict. Any other refusal (a client that now has projects, a `CHECK`, a trigger's listed refusal, a policy denial) threw midway, after earlier rows had committed, and the change set stayed `undoing`: every resume stopped on the same row again. A row refused with `CONFLICT`, `FOREIGN_KEY_VIOLATION`, `CHECK_VIOLATION`, `EXCLUSION_VIOLATION`, `VALIDATION_FAILED`, `ACCESS_DENIED` or `INVALID_VALUE` now counts in `conflictRows`, the undo goes on to the next row, and the set ends `partial`. A fault that is not about the row (`CONNECTION_FAILED`, `STATEMENT_TIMEOUT`, `DATABASE_ERROR`, any other error) still stops the undo and leaves the set `undoing`, to resume once the claim's 5-minute lease lapses; rows already undone are skipped. `DeferredUndoResult` (GraphQL `undo` and `rejectDeferredChangeSet`) gains `conflicts: [DeferredUndoConflict!]!`, one `{ table key reason }` per row left in place, with `reason` the refusal's code. See [Conflicts and refusals](/BifrostQL/guides/deferred-effects/#conflicts-and-refusals).
- **Undoing an insert no longer cascades away rows written since.** An undone insert is a delete, and the database cascaded it through `ON DELETE CASCADE` (or `SET NULL`) children added after the write: undoing a project import deleted the time entries tracked against it, and the concurrency token could not see it because the project itself never changed. The undo of an insert is now refused while any row of a table with a foreign key to it still references it, reported as a `FOREIGN_KEY_VIOLATION` conflict. Rows the same change set inserted do not block it, since they are undone first. Only foreign keys in the model count, not name-based relationships. See [Conflicts and refusals](/BifrostQL/guides/deferred-effects/#conflicts-and-refusals).
- **An update that sends only some columns of a composite foreign key is checked, not refused.** The tenant foreign-key check refused an update such as `time_entries(update: { id: 10, task_id: 2 })` on a `(project_id, task_id) → project_tasks` link, because the reference it writes mixes a sent value with a stored one. It now reads the row's stored link columns in the write's transaction under the update lock, fills in the missing ones and checks the merged reference against the caller's tenant. A stored `NULL` member references nothing and passes. A target row that is missing or belongs to another tenant is not read for the check, so the update answers as it does for any missing row. An update with no full primary key (`updateWhere`) must still send every column of the link.
- **A self-referencing foreign key on SQL Server answers `FOREIGN_KEY_VIOLATION`, not `DATABASE_ERROR`.** SQL Server words error 547 for a key that points at its own table (a `manager_id` referencing the same table's `id`) as `FOREIGN KEY SAME TABLE constraint` on an insert or update that names a missing row, which the classifier did not recognize. Such a write now answers `FOREIGN_KEY_VIOLATION` with the constraint's name, so `constraint-messages` can word it and a deferred undo counts it as a refused row. The delete side (`SAME TABLE REFERENCE constraint`) was already recognized.
- **Blank text no longer slips past `enum-values`.** A write of `""` or a whitespace-only string to a column with `enum-values` was stored: the rule that a blank value skips the declared rules (right for `pattern` and the lengths, as an empty HTML input) skipped the list too, though the column keeps the blank text and it is not a listed value. It is now refused with `<field> must be one of: a, b.`, on the server and in `@bifrostql/react`'s pre-send check. `null` on a nullable column still passes; blank text still skips length, range, pattern and input type.
- **A trigger refusal in a set-based `_batch` names its action.** A batch at or above `bulk-batch-threshold` (default 50) runs as set-based statements, which cannot say which row failed; a constraint refusal there is rerun on the per-row path so `extensions.actionIndex` names the action, but a trigger's refusal listed in `db-error-passthrough` was not, so it answered `VALIDATION_FAILED` with no `actionIndex`. It is now rerun the same way. Nothing is written before the rerun: the set-based statements' own transaction rolled back.
- **Empty binary-WS chunks count against the per-connection reassembly cap.** The 128 MiB cap across one `/bifrost-ws` connection counted chunk payload bytes only. A chunk the server holds while its transfer is incomplete costs memory even when it is empty, so a client could open transfers of empty chunks and grow the server's held state without ever reaching the cap. Each held chunk now also counts 64 bytes of bookkeeping (`ChunkReceiver.FragmentOverheadBytes`), released when the transfer assembles or is dropped; the reassembled payload stays charged until the request ends, as before.
- **pgwire session byte caps count what a session holds.** `MaxSessionStatementBytes` counted a named statement's SQL text only, and `MaxSessionPortalBytes` bound parameters and pinned SQL. A statement's parse tree (kept for reuse), its parameter type list, and the catalog rows a portal keeps for a `pg_catalog` / `information_schema` query were not counted, so one session could hold far more than either cap: a 3000-item `IN` list or 20000 parameter type OIDs cost a few bytes each. Both caps now count a conservative estimate of the text, parse tree, type OIDs and catalog rows. A Parse, Bind, Describe or Execute that would pass a cap is refused with SQLSTATE `53400`, so a session close to a cap may be refused sooner than before. The translated plan behind an open portal is still not counted.
- **A pgwire catalog query with a `$1` placeholder answers Describe and Execute alike.** The catalog responder (for `pg_catalog` / `information_schema` queries) takes no bound values. Describe consulted it anyway and described a catalog result, while Execute with a bound value skipped it and failed. A Bind with no value was served from the catalog and silently matched nothing. A catalog statement with placeholders now never goes to the catalog responder, so Describe, Execute and an unbound Execute all give the same error.
- **S3 `max-keys=0` returns an empty, untruncated page.** On a non-empty bucket the listing answered `IsTruncated=true` with a `NextContinuationToken` at the position the request started from, so a client that follows the token asked for the same empty page forever. It now answers as AWS does: no keys, `KeyCount` 0, `IsTruncated=false`, no token.
- **The chat request-body cap accepts a legal max-length message from any JSON encoder.** `MaxMessageLength` counts UTF-16 characters, and an encoder may write each one as a six-byte `\uXXXX` escape (System.Text.Json's default encoder does this for all non-ASCII text). The body cap was 4 bytes per character + 1 KiB, so a legal message in, say, Chinese from a .NET client was refused with 413. The cap is now 6 × `MaxMessageLength` + 1 KiB, the worst legal encoding.
- **RESP MGET and EXISTS agree with GET.** A multi-key read fetched every key's row in one query, then matched rows back to keys by comparing invariant strings. Where the database equates values those strings do not (a case-insensitive collation such as SQL Server's default or SQLite `COLLATE NOCASE`, a `uniqueidentifier` key in upper case, a datetime key in another format), GET found the row and MGET answered nil, and EXISTS undercounted. A key the batch could not match while the batch returned rows is now read on its own through GET's path, so the database decides. Integer and decimal keys match exactly and are unaffected.
- **LDAP filters on text attributes ignore case on every database.** The exact evaluator compares text with caseIgnoreMatch, and it is documented as the authority. The SQL pushdown sent text equality and ordering as plain `=` / `>=` / `<=`, which SQLite and PostgreSQL compare case-sensitively, so `(uid=ALICE)` found no `alice` and `(cn>=bob)` missed `Bob`. Text equality and `~=` now push a case-insensitive prefix match (the evaluator keeps only exact matches), and negated text equality and text ordering are evaluated without pushdown. `(objectClass~=…)` matched nothing; it is now equality, as the evaluator already treated it. Text equality no longer uses a plain index on the column.
- **MCP `bifrost_query` cursors name the table schema-qualified.** A cursor carried the bare table name, so with `sales.orders` and `hr.orders` both present, a query on `hr.orders` handed back a cursor naming the ambiguous `orders`, and following it failed as an invalid cursor. The cursor now carries the qualified name, and a `table` argument passed with it is compared by identity, so any accepted spelling of the same table continues. Cursors issued before this change for a table in a non-default schema are refused once; start the query again.
- **MCP `detail=full` and `bifrost_row_context` return the columns the caller may read.** Both selected every column of the table, so a caller allowed to read a table but denied one column got `access_denied` for the whole call. They now select the caller's readable columns; a denied column is never returned. `bifrost_row_context` also leaves out a parent or child table the caller cannot read, rather than failing or naming it.
- **A generated gRPC client can address a row whose key is `0` or `""`.** `Get`, `Update` and `Delete` key fields were declared without `optional`. Under proto3 implicit presence a generated client never writes a field's default value, so a key of `0` or `""` never reached the server, which answered `INVALID_ARGUMENT` (`Required primary-key field is missing.`). Key fields are now declared `optional` (explicit presence). The wire encoding is unchanged and existing clients keep working, but regenerated code changes shape (for example `has_id()` / `HasId` accessors), so regenerate clients from the new `.proto` or reflection.
- **RESP keys on datetime columns round-trip through SCAN, and SCAN pages them once each.** SCAN wrote each key part with the invariant `ToString()`. On SQL Server a `datetime2` key became `events:01/02/2024 03:04:05`: the `:` split it into extra segments, so `GET` refused the key SCAN had just emitted. The cursor also dropped the fraction of a second, so `SCAN … COUNT 1` over keys `.1`, `.2` and `.3` within one second resumed at the whole second and returned the first key forever. On PostgreSQL the key came out as ISO text (`2024-01-02T03:04:05.1`), with the same `:` problem. Datetime key parts now have a canonical form with no `:` and full precision (`events:20240102T030405.1`; `datetimeoffset` / `timestamptz` as the UTC instant with `Z`). SCAN emits it in keys and cursors, and `GET`, `MGET`, `EXISTS`, `HGET` and `HGETALL` read it back as the typed value. A datetime segment in any other spelling still reaches the database as text. Uuid and decimal keys already round-tripped, and are now covered by the same tests on SQL Server and PostgreSQL. `MGET` and `EXISTS` read a uuid or datetime key that misses the batch one by one, like `GET`.
- **pgwire `MaxSessionPortalBytes` counts the translated plan an open portal keeps.** Once a portal was described or executed, it kept its translated query (the query tree with every `IN (…)` value, the result columns and a copy of the user context) until `Sync` or `Close('P')`, and no budget saw it. Bind charged the statement the portal pinned, so an `IN` list with thousands of values was held twice and counted once. The plan is now charged when it is built. A `Describe` or `Execute` whose plan would cross the budget answers `53400` before any row is sent, and closing the portal refunds it.
- **RESP keys on a SQLite `DATETIME` primary key name one row each.** SQLite keeps a datetime as the text the writer chose. The canonical key form parsed that text and re-rendered it, so rows spelled differently but naming the same moment (`2024-01-02 03:04:05` from Microsoft.Data.Sqlite and `2024-01-02T03:04:05` from an ISO writer) got the same key. SCAN emitted it twice, and GET bound a typed value that matched only Microsoft.Data.Sqlite's spelling. A datetime the database returns as text now keeps its own spelling in the key, in ISO 8601 basic form: `-` and `:` removed, a space written as `_` (`logs:20240102_030405.1`, `logs:20240102T030405.100Z`). Every read command binds the extended text that segment stands for (`2024-01-02 03:04:05.1`). SQLite compares it with the stored text, and SQL Server, PostgreSQL and MySQL convert it at the column's precision. SCAN pages each row once, and every key it emits reads that row back with GET, HGET, MGET and EXISTS.

### Packages

- **npm `@bifrostql/types` and `@bifrostql/react` 0.4.2** (published 2026-12-01, signed with provenance): the client fixes and dependency updates on `main` since 0.4.1. `@bifrostql/react` 0.4.2 depends on `@bifrostql/types` 0.4.2. npm packages now publish through npm trusted publishing instead of a stored token.

## 0.4.33 — 2026-11-30 (set-based operation deltas and batch fixes)

Tag `v0.4.33` · NuGet `0.4.867` · npm `@bifrostql/react` and `@bifrostql/types` unchanged at `0.4.1` · npm `@standardbeagle/edit-db` `0.4.867` (published 2026-12-01, after the npm publish moved to trusted publishing)

### Breaking

- **A `_batch` action must name exactly one verb.** An action with none of `insert`, `update`, `delete` or `upsert` (`{}`), or with two of them, now refuses the whole batch before anything runs, with code `INVALID_BATCH_ACTION` and `Batch action <i> must contain exactly one of insert, update, delete or upsert, but contains <n>.` It used to be skipped silently, so the rest of the batch ran and the total was the only sign. Send one verb per action.

### Fixed

- **A batch that deleted, re-inserted and then updated one key lost the row.** Under the default `batch-duplicate-policy: last-wins`, `[delete k, insert k, update k]` collapsed the update into the delete and ran it after the insert, so the new row was deleted. An insert that names the full key now ends that key's collapse chain, and the three actions run in order. `reject` still refuses the batch.

### Added

- **`DeltaAsync` writes large deltas set-based, inside the operation.** On SQL Server, PostgreSQL and MySQL, a `BifrostOperationContext.DeltaAsync` of at least `bulk-batch-threshold` rows (default 50) on a table the fast-path rules allow is staged into a temp table and written as one statement per run of same-verb rows, on the operation's own transaction, where updates and deletes used to be one statement per row. A later throw in the operation still rolls everything back. A staging failure rolls back to a savepoint and writes the delta per row instead. The bulk executors gained `IBulkBatchExecutor.TryExecuteInTransactionAsync` for this; a third-party executor that does not implement it keeps the per-row path. GraphQL batches with an `_operationId` still run per row. See [Inside a server operation](/BifrostQL/reference/bulk-batch-performance/#inside-a-server-operation).
- **`MutationBatchIntent.ModuleArguments`.** A batch intent can now pass module arguments (for example `SoftDeleteModuleApi.HardDeleteKey`) that apply to every delete in the batch, as `_hardDelete` does on GraphQL `_batch`. Before, a batch intent's delete on a soft-delete table was always soft.

### Docs

- Batch mutations: the one-verb rule, the size cap's count, which actions write nothing without an error, `_hardDelete` on `_batch`, the duplicate-key refusal messages, what the batch intent does not support, and the set-based path inside operations. An invalid `batch-duplicate-policy` fails model load (the reference said it failed the batch).

## 0.4.32 — 2026-11-29 (.NET 11 and doc-verified fixes)

Tag `v0.4.32` · NuGet `0.4.858` · npm `@bifrostql/react` and `@bifrostql/types` unchanged at `0.4.1` · npm `@standardbeagle/edit-db` not published (expired token); its changes ship in `0.4.867`

### Added

- **.NET 11 is a target.** Every BifrostQL package now ships a `net11.0` build alongside `net9.0` and `net10.0`. Building BifrostQL from source needs the .NET 11 SDK, which `global.json` now pins. .NET 11 changed how a `double` converts to `decimal`, so on that runtime a `Decimal` field read from a floating-point cell (a SQLite REAL, or a SUM over one) came out as `19.989999999999998436805981328` instead of `19.99`. Every such conversion now rounds to 15 significant digits on every target, as it did before .NET 11.

### Added — consumer reference and skills

- **Generated reference pages, checked in CI.** Four site pages are regenerated from the code, and a `Category=ReferenceDocs` test fails when one drifts: [GraphQL API Contract](/BifrostQL/reference/graphql-api/) (per-table fields, filter operators, generated names, limits, every `extensions.code`), [Sample Generated Schema](/BifrostQL/reference/graphql-sample-schema/) (full SDL of a two-table database), [Metadata Key Reference](/BifrostQL/reference/metadata-keys/) (every key model load accepts, with its scopes) and [Host Options Reference](/BifrostQL/reference/host-options/) (every registration method and options class, with the defaults a new instance carries).
- **Claude Code plugin for consumers.** `/plugin marketplace add standardbeagle/BifrostQL`, then `/plugin install bifrostql@bifrostql`, adds the `bifrostql-client-contract`, `bifrostql-host-setup` and `bifrostql-verify-feature` skills. They cite the site pages, and a test checks every link.
- **XML documentation ships in the `BifrostQL.Abstractions`, `BifrostQL.Core`, `BifrostQL.Server` and `BifrostQL.Mcp` packages,** so IntelliSense shows the summaries the reference pages carry.
- **`BifrostExecutionError.DatabaseErrorCode`** (`"DATABASE_ERROR"`) is a public constant, like the other error codes.

### Docs

- Updated `guides/authentication.md`, `guides/compliance-controls.md`, `guides/desktop-app.md`, `guides/deferred-effects.md`, `guides/change-history.md`, `guides/profiles.md`, `guides/prometheus.md`, `guides/modules.md`, `guides/org-model.md`, `guides/authorization.md`, `case-studies/multi-tenant-saas.md`, `case-studies/two-tier-admin.md` and `case-studies/wpf-lob-admin.md` for the changes above, and regenerated `reference/host-options.md`.
- The `dotnet run` commands for `src/BifrostQL.Host` and `samples/HostedSpa` now pass `--framework net10.0`, which a multi-target project needs. The chat example's run command now passes `--no-launch-profile` so `ASPNETCORE_ENVIRONMENT=ChatDemo` takes effect, and the chat and MCP examples pass the SQLite database by absolute path so the host opens the database the commands created.
- The metadata-keys reference now states blank-value and precedence rules for `approval`, `policy-row-scope-exempt`, `history-table` with a plugin writer, `max-query-rows`, `hold-events`, `retain`, `ttl`, `batch-duplicate-policy` and `schema-excluded`, and lists the accepted `min-length` / `max-length` spellings.
- The WordPress guide and app-schema detection page no longer document the Action Scheduler `visibility: hidden` workaround or the warning against hiding signature tables; the retention, deferred-effects, Prometheus, `_dbSchema`, configuration and MCP declarative-tool pages describe the new load-time checks.
- The `reference/configuration` page's seven code blocks without a language now declare `text`, and the document-shape block on `reference/mcp-declarative-tools` is `jsonc` because it carries a comment.
- The pgwire BI smoke-test guide warns, above the sample, that it listens on every interface (`IPAddress.Any`) with passwords printed on the page, and says to return `BindAddress` to loopback after the test.
- The `reference/mcp-declarative-tools` and `guides/mcp-tool-authoring` pages describe aggregate includes as returned in `data` (they said the values were not populated), and `binary-transport` drops the `--endpoint` codegen flag.
- Corrected the chart, dashboard, ER diagram, pivot, report, form builder and `useBifrostTable` guides to describe the behaviour above.
- **Every site page was reviewed against the source and 95 were revised.** Each page was scored on accuracy, completeness, examples, API depth, SEO and AI-writing tells, then rewritten with only claims checked in `src/`: wrong defaults, error codes, option names and broken examples were corrected, titles and descriptions rewritten, and code fences tagged with a highlighted language. The RESP host-options summaries name every write command (`SET`/`MSET`/`HSET`/`DEL`) and say the auth-attempt limit is counted per peer IP, so reconnecting does not reset it.
- **The `join` metadata key is documented as having no effect.** Model load accepts it, but no relationship is built from it; the Metadata Key Reference, GraphQL API Contract and chat docs said otherwise, and the `chat-conversation-fk` validation error advised declaring one. Declare a foreign key, rely on name matching, or use `many-to-many` / `polymorphic-*`.
- **Encrypted columns need a text column type.** The field-encryption guide said ciphertext round-trips through `VARBINARY`, `BYTEA` and `BLOB`; the GraphQL write path stores the envelope as base64 text.
- **A [Request Profiles](/BifrostQL/guides/profiles/) guide** covers selecting a profile, the `BifrostQL:Profiles` settings, which modules a profile can switch, metadata overlays and the profile error messages. The Configuration Reference adds `MaxQueryDepth`, `MaxQueryComplexity` and `Profiles`, and says how the provider is detected when `Provider` is unset.
- **`storage` and `file` examples with more than one setting are wrapped in backticks.** Unquoted, the `;` between settings ended the metadata property, so the File Storage guide's own examples failed model load with `provider` or `maxSize` reported as unknown keys. The Configuration Reference's claim that a value cannot contain `;` is corrected.
- **The Queries guide said an omitted `limit` used a configured page size;** it is a fixed 100 rows, capped by `max-query-rows`. **The Mutations guide said `<table>_batch` returns the number of operations;** it returns the total rows affected.

- **The Configuration Reference named keys at scopes model load refuses.** `auto-join` and `default-limit` are model-only. The `update` column row named a key that does not exist and is removed. Keys model load accepts but nothing reads (`auto-join`, `foreign-joins`, `default-limit`, `de-pluralize`, `delete-type`, `readonly`, `audit-table`, `file-storage`, `max-size`, `accept`, `content-type-column`, `file-name-column`) are now marked as having no effect, and the `file` value's settings are documented.

### Security

- **Local storage refuses `..` in a stored file key when minting a file URL.** `LocalStorageProvider.GetPresignedUrlAsync` returned a `local://` reference for a row-persisted key containing a `..` segment, which could cancel the bucket's path prefix and name another tenant's file. It now refuses such a key with `INVALID_STORAGE_KEY`, like the provider's upload, download, delete and folder paths.
- **`<table>History` applies the tracked table's read action.** A caller whose `policy-actions` on the tracked table excludes `read` was served its trail (before/after images) because only the history target table's policy was checked. The trail is now refused with `ACCESS_DENIED` and "Access denied by authorization policy.". Column-only policies (`read-requires`, `policy-read-deny`) with no `policy-actions` now deny the trail as they already deny the table; add `policy-actions: read` to keep serving it.
- **`change_set_deltas` is no longer readable through the API.** The deferred-effects delta store held every change set's captured rows with no tenant or policy scope, so any caller could read other tenants' pending deltas via GraphQL or an adapter. Every API read of the store is now refused with `ACCESS_DENIED` when the model has a deferrable table; `change_sets` stays readable and the engine's own reads are unaffected.
- **Rate-limited MFA attempts are audited.** A 429 from any `/auth/mfa/*` endpoint now records an `mfa-failed` audit event with reason `rate-limited`, the subject (when known) and the source IP. Previously these refusals left no audit record (PCI DSS 10.2.1.4 gap).
- **`/auth/mfa/enroll` is rate-limited.** Each enrollment start writes a fresh pending secret and is now counted by `MaxMfaAttemptsPerSource` and `MaxMfaAttemptsPerAccount`, like the code-checking endpoints. An enrollment start now spends one attempt from the same per-account window.
- **Desktop UI: `POST /api/databases` and `GET /api/databases/peer-users` refuse non-loopback callers.** Under `bifrostui --expose` a LAN peer could make the server probe database servers with caller-supplied connection details and learn the OS user name. Both routes now answer 403 to any caller that is not on loopback, as `/api/sqlite/*` already did.
- **Expression computed columns are guarded by every column their tree reads.** The read guard and the column mask looked only at a computed column's declared `Dependencies`, so an expression over a refused or masked column that was not declared there evaluated over the denied value. The inputs are now the declared dependencies plus every column in the expression tree.
- **`auto-filter` scopes writes.** `auto-filter` filtered reads only, so a caller could update, delete or insert rows outside its claims by primary key; in the org-model that made `tenants` writable across membership. The new `AutoFilterMutationTransformer` (auto-registered, priority 1, lifted by `auto-filter-bypass-role`) adds the read predicate to `UPDATE`/`DELETE`, requires each mapped column of an `INSERT` to be inside the claim (a scalar claim fills an omitted column; an array claim must be matched by a supplied value), and refuses an `UPDATE` that sets a mapped column outside it, with `ACCESS_DENIED` and "The write is outside the caller's auto-filter scope.". Creating a `tenants` row through generated CRUD in the org-model is now refused for non-bypass callers.
- `_dbSchema` no longer lists a polymorphic link whose discriminator column the caller may not read; the link named that column as `polymorphicTypeColumn`.
- An `approval:` key with an empty value now fails model load. It used to load as no approval gate, applying the table's writes ungated.
- Approving or rejecting another tenant's pending change whose requester column is null now answers the same not-found error as a missing id. Before, it answered "missing its requester identity", which confirmed that the row exists.
- `/_app-metadata` always serves `workflows: []`. Workflow definitions name tables and step logic the caller may not read, and nothing filters them per caller.
- **A misspelled key in a `BifrostQL:Profiles` entry stops startup.** The binder read only `modules` and `requireRole` and ignored everything else, so `requireRol: admin` left the profile selectable by anyone. Profiles accept `modules`, `requireRole`, `label` and `metadata`, and any other key throws at `BindProfiles`.
- **A typo in a `storage` or `file` value fails model load.** The values were parsed only on the first upload, and the `file` parser ignored unknown settings, so `maxsise` silently kept the larger bucket cap.
- **`IPolicyGateAccessor.GetAsync(userContext, ct)` builds the gate from a context the endpoint already projected,** so the pre-flight gate and the write answer for one identity and the grant resolver runs once per request.
- **`IPolicyGateAccessor.GetAsync(userContext, ct)` answers for the identity the context holds at each call.** The build was keyed on the dictionary reference, so an endpoint that stripped a role or permission from its context and asked again got the gate built from the earlier, more privileged contents. The identity (user id, roles, permissions) is now read when you call, and a changed identity gets a new gate.
- **SQL Server pivot values are always bound parameters.** The native T-SQL `PIVOT` path, which wrote each label into its `IN` list as an escaped identifier, is removed; SQL Server runs the same parameterized `CASE WHEN` cross-tab as every other dialect, so a pivot value never appears in SQL text.
- **Saved-object owner partitions and plan-confirmation identities are keyed by the model's `tenant-context-key`,** not a fixed `tenant_id`. With `tenant-context-key: org_id`, two organisations whose identity providers issue the same subject shared one saved-object partition and could confirm each other's chat plans.
- **Plan confirmations compose the caller's tenant and user injectively.** A tenant or user value containing `|` could produce the same identity key as a different caller.
- **A multi-valued tenant claim is refused** with 401 on `/_saved-objects` and 403 on the chat confirmation route, instead of an unhandled 500.
- **RESP checks a frame's shape and size before authentication.** An unauthenticated peer could make the server decode and buffer up to `MaxFrameLength` (1 MiB) per connection, nested aggregates included. Until AUTH succeeds a frame must be a flat array of at most seven bulk strings within the new `RespWireOptions.MaxPreAuthFrameLength` (default 4 KiB); anything else gets `ERR Protocol error: unauthenticated command frame refused.` and the connection closes. Authenticated sessions, and doors with `RequireAuthentication` off, keep the regular caps.

### Breaking

- **.NET 8 is no longer a target.** .NET 8 reached end of life on November 10, 2026. Every BifrostQL package (`BifrostQL.Abstractions`, `BifrostQL.Core`, `BifrostQL.Server`, `BifrostQL.Mcp`, `BifrostQL.Aws`, the four dialect packages) now targets `net9.0` and `net10.0` only. A host still on .NET 8 stays on the previous package version; move it to .NET 10 (LTS) to take this one.
- **Protocol adapters run under the default profile.** Intents from pgwire, RESP, LDAP, gRPC, OData, S3 and MCP stamp no profile and used to run every named application-band module (priority 200 and up). `IQueryIntentExecutor` and `IMutationIntentExecutor` now apply the system default profile to an unstamped intent, as GraphQL does for a request that names no profile: security and data-integrity modules run, named application modules are off. `IQueryTransformerService.ForProfile` is new (default interface method returning the service itself).
- **The Prometheus scrape service identity runs `IGrantResolver`.** The scrape projected its service identity without a service provider, so a registered grant resolver never ran for it. Each row-scoped metric's projection now runs the resolver in its own DI scope on every scrape, and its grants join the identity's permissions as on every other front door. `PrometheusScrapeScopeResolver` takes an optional `IServiceProvider`.
- **`raw-sql` now fails model load on a value that is not a switch token.** A typo such as `raw-sql: enabeld` used to load with `_rawQuery` silently off. On tokens (`enabled`, `true`, `on`, ...) and off tokens (`disabled`, `false`, `off`, ...) behave as before. Breaking for a config that carries any other value.
- **`schema-excluded` now takes effect.** Every table in a schema listed in `:root { schema-excluded: ... }` leaves the API, as if it carried `visibility: hidden`. The key used to be accepted and ignored, so a model that set it publishes fewer tables after upgrading.
- **Tables the WordPress and Drupal detectors mark hidden now leave the GraphQL schema.** The four WordPress Action Scheduler tables and Drupal's cache, semaphore, queue, sessions and watchdog tables used to stay published because detection ran after the visible/hidden split. To keep one published, set your own `visibility` on it (for example `visibility: visible`); a key you set always wins over a detector's. Breaking for clients that query those tables.
- **`metric-count: <column>` now fails model load.** It used to load, then fail every Prometheus scrape because a per-column count is not supported. Use `metric-count: enabled` (`COUNT(*)`).
- **`hold-events: until-approved` now requires `approver-role`.** Without one, every approve and reject was refused, so held events could never be released. Model load now fails instead.
- **`hold-events` now requires the outbox's `change_set_id` and `state` columns at model load.** A table holding its events used to load against an outbox without them and fail every held write.
- **`retain` now requires `soft-delete-hard-role` at model load.** The purge is a hard delete, which a table with no hard-delete role refuses, so such a table loaded and never purged anything.
- **`retain` and `ttl` on a table with no primary key now fail model load.** The purge deletes rows by key, so the table used to load and then fail every sweep.
- **A retention anchor of type `timestamp` now fails model load on SQL Server.** There it is `rowversion`, a binary row counter, so the purge never matched a row. MySQL and SQLite `timestamp` columns are unaffected.
- **`batch-duplicate-policy` is now checked at model load.** A value other than `last-wins` or `reject` used to load and then fail the first batch with a repeated key.
- **A declarative MCP tool parameter with an unknown `type` now fails the document load.** Types other than `id`, `string`, `int`, `integer`, `number`, `bool`, `boolean` and `enum` used to load, skip the call-time type check and be advertised as strings.
- **Removed `BifrostQL.Core.QueryModel.VisualQuery.FkAutoJoin` and `BifrostQL.Core.Logging.BifrostLoggerExtensions`.** Nothing in BifrostQL called either: the desktop designer computes FK auto-joins client-side, and none of the 13 `[LoggerMessage]` methods (event IDs 1000-4001) was ever logged. Both were public, and nothing public replaces them; host code that called them should log through its own `ILogger` or an `IQueryObserver`.
- A declarative workflow's `audit` step writes as the engine, keeping the caller's tenant and identity claims. Its `audit_log` insert no longer needs the caller to hold `create`.
- **`search-language` is checked at model load.** A value that is not an unquoted identifier, optionally schema-qualified (`english`, `pg_catalog.simple`), now fails model load with a `ModelConfigValidationException`. Before, such a value failed each PostgreSQL `_search` query. Whether the named configuration exists is still not checked.
- **`bifrostql-codegen` no longer accepts `--endpoint` or `--header`.** `--endpoint` queried a `{ _proto }` field the server has never exposed, so it failed on every run after connecting. Both flags now exit 2 with a message naming the replacement: generate the `.proto` with `ProtoSchemaGenerator.GenerateProto(model)` and pass `--proto-file`.
- **`@standardbeagle/edit-db`:** `react` and `react-dom` are now peer dependencies instead of dependencies, so your app supplies the single React copy.
- **Model load now parses every `storage` and `file` value.** A config that loaded before can be refused if it carries an unknown `storage` setting (which used to fail only on upload) or an unknown `file` setting (which used to be ignored). A bare marker such as `file: json` still loads.
- **`generic-table` must be an on/off switch.** A value such as `maybe` used to load and leave `_table` off; it now fails model load.
- **Binary WebSocket messages no longer see the upgrade request's session or host features.** Each message's `HttpContext` carries the endpoint, a copy of the route values, the TLS handshake, headers, principal and a shallow copy of `Items`, all taken when the connection opens; `ISession` and features a host middleware installed are not copied. The objects stored in `Items` are shared, not cloned.
- **Host `AsyncLocal` state does not reach binary WebSocket messages.** Request tasks start without the connection's execution context, so OpenTelemetry Baggage, tenant or impersonation `AsyncLocal`s and logging scopes set by host middleware are absent; the current `Activity` and cultures are carried over. Put per-connection state in `HttpContext.Items` at upgrade instead.
- **`ISqlDialect.BuildNativePivot` is removed and `PivotSqlGenerator.GenerateCaseWhenPivot` is renamed `GeneratePivot`;** `GenerateEmptyPivot` is no longer public. Dialect authors call `PivotSqlGenerator.GeneratePivot`.
- **Saved objects stored under a renamed `tenant-context-key` get new owner tokens,** so objects saved before this change no longer appear for those callers. Deployments on the default `tenant_id` key keep their tokens.
- **Every front door refuses to start when the GraphQL endpoint it serves is ambiguous or unknown.** Saved objects, blobs, app metadata, binary WebSocket, chat, S3, OData, feeds, Prometheus, pgwire, RESP, LDAP and MCP over HTTP throw `InvalidOperationException` at startup when their endpoint option is unset on a host with several endpoints, or names no registered endpoint; before, the mount started and every request failed. `UseBifrostFrontend` / `UseBifrostGraphQL` at a path that is not a registered endpoint is refused the same way on a multi-endpoint host (one endpoint still serves any frontend path). The stdio MCP adapter names its endpoint with the new `McpAuthOptions.Endpoint`, which `AddBifrostMcpHttp` refuses (it takes its `endpoint` argument). Saved objects take the new `BifrostSavedObjectsOptions.GraphQlEndpoint`; `UseBifrostBinary()` needs `graphqlPath` on a multi-endpoint host; Prometheus's `Endpoint` defaults to `/graphql`, so a host whose endpoint lives elsewhere must set it.
- **`IChatConnector.ExecuteAsync` takes a `string? endpoint` before `authContext`,** `ChatToolSet.CreateExecutor` takes `(endpoint, authContext)`, and the built-in connectors drop their `endpoint` constructor parameter. The endpoint comes from `BifrostChatOptions.GraphQlEndpoint`.
- **`BifrostBlobMiddleware` no longer takes an `ILogger` constructor argument;** its read and model-load failures log through `BifrostErrorSink`, so a host sees them with the logger it attaches there (`BifrostErrorSink.Attach`), not through `ILogger<BifrostBlobMiddleware>`.
- **RESP clients whose `AUTH` / `HELLO … AUTH` frame exceeds 4 KiB must raise `MaxPreAuthFrameLength`,** and a RESP listener refuses to start unless `MaxPreAuthFrameLength` is between 512 and `MaxFrameLength`.
- **`BifrostExecutionError.ConnectionFailed`, `SchemaError` and `QueryError` report their code in `extensions.code`.** They used to put `CONNECTION_FAILED`, `SCHEMA_ERROR` or `QUERY_ERROR` under `extensions.errorCode`, a key no other error used, and the wire conversion never read it, so a client saw `BIFROST_EXECUTION_ERROR` and the gRPC, S3 and blob mappers missed the code. The factories now set `ErrorCode` (new constants `ConnectionFailedCode`, `SchemaErrorCode`, `QueryErrorCode`) and no longer add an `errorCode` entry to `Extensions`; host code that read `Extensions["errorCode"]` reads `ErrorCode` instead.

### Fixed

- **Retention purge now starts when a reload adds `retain` or `ttl`.** If the first model the host loaded declared no retention, the purge loop stopped for good, so retention added later by a schema or metadata reload never ran until the host restarted. The loop now idles without touching the database and picks up the new policy on its next pass.
- **`AddBifrostLocalAuth` works beside `AddBifrostQL`'s OIDC login.** With `JwtSettings` and `DisableAuth: false`, both registrations added the `Cookies` scheme and the host failed with "Scheme already exists: Cookies", so local auth was usable only under `DisableAuth: true`. The scheme is now registered once in either call order; local auth configures its cookie options on the shared scheme.
- **Mutation transformer filters may use `IN`.** `MutationTransformResult.AdditionalFilter` accepted only equality and inequality; an `IN` (from `TableFilterFactory.In`) is now rendered, which the array-claim `auto-filter` write scope needs.
- **A `BifrostLoggingConfiguration` registered before `AddBifrostQL` is no longer discarded.** `AddBifrostQL` used to replace it with one built from `BifrostQL:Logging` plus defaults. It now starts from your registration, and only the keys present in `BifrostQL:Logging` override it. `AddBifrostLogging(o => ...)` called after `AddBifrostQL` still applies its callback.
- **Mutation observer and state-transition observer failures are logged.** An observer that threw was swallowed with no log entry, because `AddBifrostQL` built both collections without a logger. Each failure now logs at Error with the observer's type and the exception.
- **The CDC outbox dispatcher no longer logs a model-load failure as a drain failure on every pass.** On any host, CDC or not, a model that would not load (for example, no database provider registered) logged "CDC outbox dispatcher drain pass failed" at Error every 5 seconds. The dispatcher now logs "could not load the endpoint's model" once per run of failures and retries quietly until a load succeeds.
- **`BindStandardConfig` reports a missing `BifrostQL` section by name.** The check could never fire, so a config without the section failed later with an unrelated message. It now throws `ArgumentOutOfRangeException` "Config is missing BifrostQL entry".
- **A `plan` chat connector on a table whose primary-key column is hidden is refused when the model loads.** Such a model used to load, and then every chat request failed with a 500 when the connector built its tools. Unhide the key column or remove the plan opt-in.
- **`UseBifrostBinary` refuses a `chunkThreshold` or `ackWindow` of zero or less at startup.** Before, the mount accepted the value and every WebSocket connection then failed. Startup now throws `ArgumentOutOfRangeException` naming the parameter.
- **Server validation providers receive the write's cancellation token.** `IServerValidationProvider.ValidateAsync` was always called with `CancellationToken.None`, so a lookup kept running after the client aborted the request.
- **Hiding a WordPress or Drupal signature table no longer turns app-schema detection off.** Detection now reads hidden tables too, so `visibility: hidden` on `wp_options` keeps the synthetic foreign keys, labels and `_meta` on the other tables.
- **WordPress serialized-PHP columns now carry their detector metadata.** `meta_value` on the meta tables and `wp_options.option_value` get `type: php_serialized` and `format: php`, visible to admin callers in `_dbSchema`. The detector computed this metadata but nothing applied it.
- **`"modules": []` in a profile now means no named modules.** The configuration binder read an empty array as null, which turns every module on.
- **`display-format-preview` is now an accepted column key and reaches non-admin callers.** The edit-db client reads it for foreign-key previews, but model load refused it as unknown and `_dbSchema` stripped it for non-admin callers.
- **The `AggregateOperations` enum no longer offers `None`.** It is not an operation, and `_agg(operation: None)` returned nothing useful.
- **`dbJoinSchema.metadata` can now be selected.** It was declared non-null but never filled, so selecting it failed the whole `_dbSchema` query. It is always an empty list.
- **`_dbSchema.singleJoins` no longer lists a foreign key to a lookup-table enum.** The GraphQL type has no navigation field for it, because the column is the enum.
- **The CDC outbox dispatcher no longer stops for good when the first model has no `outbox-table`.** It checks again every poll interval, so an outbox added by a schema reload drains without a restart.
- **Outbox rows a `subscription-*` key routes away now count toward a full batch.** A backlog of excluded rows drains back to back instead of 100 rows every 5 seconds.
- **A deferred change set leaves `held` on expiry or approval even when the outbox has no `state` column.** Before, it stayed held forever, and approving it answered `false`.
- **Rejecting an approval with a blank reason answers a client-safe error (`A rejection reason is required.`)** instead of an internal `ArgumentException`. The change stays pending.
- **The background retention loop logs each pass's outcome**: `Retention purge pass finished: … tables swept, … rows purged, … tables skipped, … rows failed, … sweeps failed.` It logs at Information, or at Warning when rows or sweeps failed. Before, the outcome was discarded.
- **`WorkflowScheduler.TickAsync` honours `intervalSeconds`.** A workflow runs on its first tick and then only once its interval has passed since its last run. `runOnTick` workflows still run on every tick. Breaking for hosts that relied on an interval workflow running on every tick: set `runOnTick: true` to keep that.
- **A workflow step whose executor throws `ArgumentException` ends the run as `step_failed`** instead of throwing out of `IWorkflowRunner.RunAsync`. Only `OperationCanceledException` propagates.
- **`audit_log { policy-actions: read }` no longer blocks the engine's own audit rows.** The state-transition audit row and a workflow `audit` step pass an action the allow-list omits, while client inserts are still refused. Before, the shipped org-model recipe silently dropped every state-transition audit row.
- **`AppMetadataLoader` loads the overlay's `workflows` array**, so workflows in the app-metadata file reach the cached `AppMetadataModel`. A composite source merges workflows by name, and the higher-priority source wins. A custom `IAppMetadataSource` can implement `LoadWorkflowsAsync`, which defaults to none.
- **A `sync` notifies mutation observers with the root's real verb and affected-row count.** An updated root is an `Update`, and a root the diff left unchanged raises no event. Before, every sync was notified as an `Insert` with no row count, including a no-op one.
- **A `sync` deeper than its depth bound (3) is refused with `Sync tree exceeds the maximum depth of 3.`** before anything is written. Before, the deeper nodes were dropped and the sync answered success. Breaking for clients that sent deeper trees and relied on the truncation.
- **`grid.defaultFilters` survives per-caller overlay filtering.** `/_app-metadata` tested each default filter expression as if the whole string were a column name, so a free-form filter such as `status = active` was dropped for every caller. An entry is now kept when its first identifier is a column the caller can read and no word in it names a column the caller cannot read.
- **`_between` / `_nbetween` refuse more than two bounds.** A list of three or more values used to run as a range over the first two and silently ignore the rest. It now fails with the same `requires exactly two values (lower and upper bound); got N.` error a one-value list already returned.
- **`uploadedAt` and `expiresAt` on `_fileUpload` / `_fileDownload` can be selected.** The schema typed them `String` while the server held a date, so selecting either returned `null` and an `INVALID_OPERATION` error. They are now `DateTime` (UTC, ISO 8601), as are `uploadedAt` on `FileMetadata`. A client that generated types from the old schema sees the type change from `String` to `DateTime`.
- **File storage refusals tell the client why.** An upload over `maxsize`, an upload with no `contentType` or a disallowed one, and a stored file key that leaves the bucket used to answer only `Error trying to resolve field '_fileUpload'.` with code `INVALID_OPERATION`. They now return their message with a stable `extensions.code`: `FILE_TOO_LARGE`, `CONTENT_TYPE_REQUIRED`, `CONTENT_TYPE_NOT_ALLOWED` or `INVALID_STORAGE_KEY` (constants on `BifrostQL.Core.Storage.FileStorageErrors`). Code that calls `FileStorageService.UploadFileAsync` or a storage provider directly and catches `InvalidOperationException` for these cases must catch `BifrostExecutionError` instead. The S3 front door answers these the same as before.
- **PostgreSQL `_search` can use its GIN index.** With `search-language` set, the configuration was sent as a bound parameter (`@p0::regconfig`), which PostgreSQL never matches to an index built on `to_tsvector('english', ...)`, so every search scanned the whole table. The configuration is now written into the query as the constant `'english'::regconfig`, and an index whose configuration and columns match `search` is used.
- **The visual query builder now reports a truncated result.** The builder's SQL asked for exactly 1,000 rows, the same number the executor stops at, so the executor never saw a row past the cap and `truncated` was always false. With no row limit, or one above 1,000, the builder now asks for 1,001 rows and the run shows `(truncated)` when the table holds more than it returned. A row limit at or below 1,000 returns exactly that many rows and is not reported as truncated. The generated SQL for an uncapped query now reads `LIMIT 1001` (or the dialect's equivalent).
- **The visual query builder has a row-limit control.** The saved query format carried `rowLimit`, but the designer had no way to set it, so every run asked for the server cap. A **Row limit** box in the toolbar sets it; clearing it returns to the server cap.
- **pgwire advertises the right types for PostgreSQL-backed columns.** A PostgreSQL database reports column types in their long form (`character varying`, `timestamp without time zone`, `timestamp with time zone`), and pgwire's type map knew only the short forms, so those columns were advertised as `text` (OID 25). They now map to `varchar`, `timestamp` and `timestamptz`. `json`, `jsonb`, `bytea`, `time` and SQL Server's `datetimeoffset` also get their own types instead of `text`, and those types appear in the emulated `pg_type`. A UTC timestamp value is now sent with a `+00` zone, matching PostgreSQL's own `timestamptz` text.
- **S3 can address tables with underscores in their names.** `_` is not legal in an S3 bucket name, and lowercasing was the only change applied to a table name, so a table such as `order_items` could not be reached over S3 at all. Its bucket is now `order-items` (each `_` becomes `-`). A table already named `order-items` keeps that bucket, and an `order_items` table next to it stays unreachable, so no existing bucket now points to a different table. Two tables that give the same bucket name make the bucket ambiguous and the request fails, as case-only collisions already did.
- **The server-side HTML builders address composite-key rows by their full key, and encode their URLs.** `BifrostFormBuilder`, `ListViewBuilder` and `DetailViewBuilder` built row URLs from the first key column only, so on a composite-key table the edit, delete and form-action URLs pointed at whichever row shared that first value. The form action was also not URL-encoded, so a table name with a space or a key value with `/` or `?` broke the route. Row URLs now carry one path segment per key column in declared order (`/edit/order_lines/A-1/2`), with the table name and each key value percent-encoded. Single-column keys with plain values produce the same URLs as before. A row missing a key value gets no row links. Breaking for composite-key tables: route handlers must now accept one segment per key column.
- **Declared MCP read tools return their aggregate include values.** An `include` with `aggregate` advertised `<as>_count`, `<as>_sum`, `<as>_avg`, `<as>_min` and `<as>_max` as required fields in the tool's output schema, but `data` never carried them: the aggregate statement ran and its result was dropped. `data` now carries each measure, computed over the related rows the include's `filter` and the caller's tenant, soft-delete and policy scope allow; a root row with no such related rows gets `null`, as on GraphQL `_agg`. Any `IQueryIntentExecutor` caller that sets `GqlObjectQuery.AggregateColumns` now gets the values in each row under the aggregate's name.
- **A declared MCP read tool reads each collection include once.** Every `fields` include was also joined into the root query, so its related table was read twice per call and the first result thrown away. The root query now carries only the aggregate includes.
- **A declared MCP write tool writes the schema-qualified table it declares.** `mutation.table` (`archive.orders`) was cut to its bare name before reaching the write pipeline, so a table name present in two schemas was refused as ambiguous, and the key arity used to split a `v1|v2` id came from whichever same-named table the model listed first.
- **Query designer criteria grid:** an operator picked in an empty criteria cell is now kept when you type the value, instead of falling back to equals.
- **`useBifrostTable` row keys:** a `rowKey` you pass is now always selected, so rows keep their identity even when no displayed column names a key column.
- **Dashboard count cards** now show the server's count instead of 0, and show the tile's `label` under the number.
- **Charts** now request 101 groups and show the "Too many categories" error when a chart has more than 100, instead of silently drawing the first 100.
- **ER diagram:** polymorphic relationships are drawn with a `polymorphic: <column> = <value>` label, edge labels render, the schema cluster filter groups by each table's real schema, and Export PNG includes the table boxes as well as the lines.
- **Reports:** a report with no filter or no grand totals no longer sends invalid GraphQL, and band subtotals are no longer blank past the first 100 groups. A group past the server's row ceiling is marked "subtotal unavailable (server group limit reached)".
- **Reports** gained an **Export CSV** button in the runner, capped at 100,000 rows with a notice when the cap is hit.
- **Pivot pane:** a pivot cut off at the server's row limit now shows a notice saying more rows exist, and a pivot over a saved query can be saved without picking a table.
- **Form builder:** **Run form** now applies the host's `/_app-metadata` field hints (`widget`, `readOnly`, `visible`) to the running form.
- **edit-db grid:** the "Group by" placeholder now shows while the grid is ungrouped.
- **`@bifrostql/react`:** the table hooks no longer crash under React Native, where `window` exists without `addEventListener`.
- **The org-model and membership-manager sample seeds carry metadata rules you can paste as they are.** Their header comments separated properties with `,` and named tables without a schema, so a pasted rule set nothing: `tenant-filter` swallowed the rest of the line as its value and `auto-filter` (and in membership-manager every `policy-*` key) was never applied. The rules now use `;` and `*.<table>` selectors, and a test loads each header through the metadata loader.
- **Connection strings with a `Port=` key are detected as MySQL.** The documented MySQL shape `Server=localhost;Port=3306;Database=mydb;User=root;Password=xxx` was detected as SQL Server unless it also used `Uid=`, `Pwd=` or `SslMode=`, and then failed in the SQL Server driver. SQL Server strings (`Server=host,1433`, `Data Source=`, `Initial Catalog=`, `Trusted_Connection=`) are detected as before.
- **Saved workbench forms keep their subforms.** Reopening a saved form after a reload lost its Related records section, because loading dropped the `subforms` list. Subforms and their grid/stacked mode now survive a reload; a malformed subform entry is dropped and the rest of the form still loads.
- **RESP answers the RESP3 Null on a `HELLO 3` session for `GET`, `MGET` and `SET`.** A `GET`/`MGET` miss and a `SET` that changed no row answered the RESP2 null bulk `$-1` even after the client negotiated RESP3; they now answer `_`, as `HGET` already did. RESP2 sessions still get `$-1`.
- **`auto-filter` claim values are converted to the filtered column's type,** as `tenant-filter` claims already were. A string `"42"` claim (raw principal claims arrive as strings) was bound as text against an integer column, which PostgreSQL refuses; it now binds as the column's type, each element of an array claim separately. A value that cannot be converted is refused with `ACCESS_DENIED` and "Tenant context value is invalid for the target column." instead of reaching the database.
- **PostgreSQL unique indexes follow the same column-privilege rule as keys.** A login that does not own the schema saw a unique index even when it could not see every column in it, so a granted column of a multi-column unique index was reported as unique; the index is now listed only when the login can see all of its key columns. Index columns are read in key order, and `INCLUDE` columns are no longer reported as part of the key.
- **`_dbSchema` no longer advertises a column marked `visibility: hidden`.** A table whose readable columns were all hidden was listed with empty `columns`, and `labelColumn` could name a hidden column, which is not a field of the generated GraphQL type. Such a table is now left out, like a table with no readable column, and `labelColumn` falls back to the first listed column.
- **An `upsert` with `_primaryKey` now inserts under the `_primaryKey` values.** `_primaryKey` already chose the row for the existence check and the update, but when no row existed the insert used the key columns of the input object, or a generated identity value, so the new row landed under a different key than the one asked for. Composite keys are handled column by column in declared key order.
- **Query observers now receive `QueryPhase.BeforeExecute`.** The phase was declared but never raised. It now fires on GraphQL table reads and protocol-adapter reads after the SQL is built and immediately before it runs, with `Sql` set. With `LogSql` on, the query logger writes its Debug `Query executing` entry with the statement.
- **Profile `metadata` and `label` set in configuration are applied.** `BindProfiles` dropped them, so a profile whose overlay was in `appsettings.json` served the base schema. Code-registered profiles (`AddProfile`) were not affected.
- **`:root { storage: ... }` is accepted.** The File Storage guide's model-wide default bucket was refused at load as an unknown model key. A file column on a table with no `storage` of its own now stores in it; the model bucket does not make other columns file columns.
- **`generic-table: true` (or `on`, `yes`, ...) works.** The schema published `_table` for any on switch, but the resolver treated only `enabled` as on, so the field refused every table. Both now read the switch through one parse.
- **`bifrost schema` and `export` point at `config-validate` only when metadata validation fails;** other build failures, such as a provider with no registered factory, no longer get that hint.
- **Binary WebSocket transport: concurrent requests on one connection no longer race on the shared upgrade `HttpContext`.** On a mount with no auth middleware the first read of `User` installed a feature concurrently, which could fail a request with "Malformed or unprocessable frame" and close the connection. Each message now gets its own `HttpContext`, a copy of the upgrade request taken when the connection opens; that copy is what `IHttpContextAccessor`, auth-context factories and hooks see. `Items` written during one message no longer carry over to the next.
- **Model-load metadata validation throws the new `ModelConfigValidationException`,** which derives from `InvalidOperationException`, so existing catches still work.
- **An `enum:` value column that does not exist is caught at model load** with the other config errors, and `bifrost schema` and `export` point at `config-validate` for it, instead of failing later in the schema build.
- **A binary WebSocket message releases its DI scope before the response is sent,** while `IHttpContextAccessor` still answers the message, so scoped services (database connections, unit-of-work handles) no longer stay alive while a slow client acknowledges the frame.
- **Chat tools (explore, media, plan) work on hosts with several GraphQL endpoints;** they asked for an unnamed endpoint and failed on every call.
- **A model that fails to load on `/_saved-objects` answers 503 with fixed text** instead of an unhandled 500; the driver detail goes to the log only.
- **`bifrost config-validate` reports a missing provider package or another load failure outside the file as `Validation failed: …`** (exit 1), not as an error in the config file. Only metadata validation failures are listed as config issues.
- **Server faults hidden from the wire are logged through the one error seam,** the new `BifrostErrorSink.ServerFault`, at Error with the exception attached and constant detail: a model that fails to load behind `/_saved-objects` or the blob mount, a blob read that fails, and a history writer that is not registered. The unregistered history writer logged only at Debug before. Refusals the client caused stay at Debug.
- **The engine's multi-endpoint error no longer points at `UseBifrostBinary`,** which cannot reach it; it says the path is not a registered endpoint and asks for the path of the endpoint to serve.
- **`/auth/session` answers an enrollment-only session with `200 {"status":"mfa-enrollment-required"}`** instead of 401, so a client reloaded mid-enrollment resumes the second-factor step rather than sending the user back to the password. No identity field is returned; no session and an expired one still answer 401.

## 0.4.31 — 2026-11-22 (async auth and filter operators)

Tag `v0.4.31` · NuGet `0.4.837` · npm `@bifrostql/react` and `@bifrostql/types` unchanged at `0.4.1`

### Security — async auth and identity projection

- **An `IPolicyGateAccessor` resolved from the root service provider (captured by a singleton) throws** instead of serving one caller's gate to every caller, in MS DI and in containers that cache a root-resolved scoped service, such as Autofac.
- **A grant resolver that throws any exception after the request is cancelled (for example `SqlException`) refuses the caller** instead of degrading to empty permissions; it surfaces as `OperationCanceledException`, so MCP handles it as a cancellation rather than an unhandled driver exception.

### Breaking — async auth and identity projection

- **No thread blocks on the grant resolver or the policy gate's model load.** `IPolicyGate` is no longer injectable: inject `IPolicyGateAccessor` and `await GetAsync(ct)`; the model loads only for requests that use the gate, so health checks and static routes never trigger a schema load. `HttpContext.GetBifrostUserContext()` is now `GetBifrostUserContextAsync()`. While an `IGrantResolver` is registered, the synchronous `IBifrostAuthContextFactory.CreateUserContext` refuses an authenticated principal instead of blocking; await `CreateUserContextAsync` instead, as every shipped transport does.
- **`MapBifrostGrpc()` is replaced by `await app.MapBifrostGrpcAsync()`,** which awaits the model load before mapping instead of blocking a thread at startup. A host that mapped inside a synchronous `Configure` callback moves to minimal hosting.
- **`PrometheusScrapeScopeResolver.ResolveScope` is now `ResolveScopeAsync`** and awaits the host auth factory's async projection.
- **An explicit `--config` path that names no file is refused** (`Config file not found: <path>`) by `serve`, `doctor`, `watch`, `schema`, `export`, `test` and `config-generate`; it used to be ignored silently.

### Fixed — async auth and identity projection

- **`bifrost config-validate` refuses every config file `serve` refuses** (for example `"Path": 5`, a non-boolean `DisableAuth`, a non-string connection string); both read through one function.
- **A host auth factory returning keys that differ only in case no longer fails the whole Prometheus scrape;** the affected row-scoped metrics are excluded and the detail is logged.
- **A host `IBifrostAuthContextFactory` decorator or a third-party protocol adapter can run the grant resolver:** await the new `IBifrostAuthContextFactory.CreateUserContextAsync`, which every shipped gate awaits.
- **A host auth factory that throws for the Prometheus service identity excludes only the row-scoped metrics** instead of faulting the whole scrape.
- **gRPC retries the contract build after a failed model load** instead of rethrowing the first fault for the life of the process.
- **Concurrent `IPolicyGateAccessor.GetAsync` calls in one request share one build,** and one caller's cancellation no longer faults the others.
- **`bifrost serve --connection-string … --config f.json` refuses the same wrong-shaped config files `config-validate` refuses.**
- **A host auth factory's internal timeout no longer faults the whole Prometheus scrape;** only the row-scoped metric is excluded.
- **A grant-resolver projection cut short by the caller's cancellation is refused** instead of served with empty permissions.
- **`bifrost doctor` refuses every config file `serve` and `config-validate` refuse,** checks `connectionStrings` even when `--connection-string` is given, and reports a file with no `connectionStrings.bifrost` with serve's message. It used to report "All checks passed" for a file serve then refused.
- **`bifrost watch`, `schema`, `export`, `test` and `config-generate` read `--config`.** They accepted the flag and ignored it; they now take `connectionStrings.bifrost` from the file when `--connection-string` is absent and refuse a file serve refuses.
- **`bifrost schema` and `export` build the model with the config file's metadata rules** through serve's own model build, so `schema --config` prints the schema `serve` would serve; a rule the database cannot satisfy is refused with exit 1 and the validator's message, pointing to `bifrost config-validate`. `bifrost config-generate` reads the database without the file's rules, so it bootstraps a fresh database and still detects tables the file hides.

### Fixed — filters

- **A column filter takes several operators at once.** `date: { _gte: "2026-11-16", _lte: "2026-11-22" }` failed with "unknown single-link relationship 'date'" wherever it appeared: at the top of a filter, beside another column, inside `or`, or inside a relationship sub-filter. Each operator is now its own predicate on the column, and they AND together.

## 0.4.30 — 2026-11-22 (link keys and operation-id reads)

Tag `v0.4.30` · NuGet `0.4.831` · npm `@bifrostql/react` and `@bifrostql/types` unchanged at `0.4.1`

### Fixed — link keys and operation-id reads

- **Links over a `uuid` key resolve on PostgreSQL.** A to-one link read null, and to-many and many-to-many links read empty with `total: 0`, over every key PostgreSQL reads as text: `uuid`, date and timestamp types, `bytea`, `money`, `inet` and enums. Row aggregates over such a key did not reach their rows either. A link's key is now read the way its parent row reads it.
- **A link over a composite key resolves when the query selects none of its key columns.** Every row failed with "join column not found."
- **A request repeating an operation id that another request is writing reads the record once.** It read it before and after waiting on the first request. A write now claims its id before it reads, so a new write reads nothing. A repeat of an already-committed id costs a refused claim plus one read, and on PostgreSQL the refused claim logs a unique-violation error.

### Security — fifth review pass

- **`bifrostui` on its loopback bind refuses requests whose Host header is not `localhost`, `127.0.0.1` or `[::1]`.** The desktop host had no Host filtering, so a DNS-rebinding page became same-origin and could reach `/api/sqlite/connect`, `/api/vault/*`, `/graphql` (auth disabled) and `/_bridge`. `--expose` keeps accepting any host.
- **Every `/_bridge` POST has its Content-Type checked and its body parsed, including chunked requests with no Content-Length.** Both checks were gated on `Content-Length > 0`, so a chunked POST skipped them and ran the handler with an empty payload.
- **pgwire `MaxSessionPortalBytes` also counts Bind parameter bytes and the SQL text each portal pins.** Bind values and the statements portals kept alive after a re-Parse were never charged, so `Bind p1..p200` with 1 MiB values and no Sync held hundreds of MiB per session. Close('P') and Sync refund them.
- **`type: url` columns in the generated detail view are links only for absolute http/https URLs.** HTML encoding left `javascript:` and `data:` schemes intact, so a stored value could run script when clicked. Other values render as plain text.
- **`SecretScrubber` masks single-quoted and doubled-quote-escaped `Password`/`Pwd`/`User Id`/`Uid` values.** `Password='ab;cd'` used to leak `cd'`.
- **A history row's `entity_id` stores key values as their column type.** A write addressed by `_primaryKey: ["5"]` recorded `{"id":"5"}` while the insert recorded `{"id":5}`, so a right-to-erasure purge by the typed key left the string-keyed rows, and their before-images, behind. Rows already written with string keys are not migrated.
- **A frontend that forwards client context can no longer set the model's `user-audit-key` and author a write.** The tenant key was identity-owned; the configured actor key was not, so a caller whose identity lacked it could name any author.
- **Wire context can no longer set `tenant_id` when `tenant-context-key` names another key, or suppress the state-transition audit row with a key that differs only in case (`User`).** The case twin made the audit observer's copy throw; the error was swallowed, so the transition committed unaudited.
- **CLI commands never print a provider's connection-string parse error.** A password containing an unquoted `;` was quoted back (`Keyword not supported: 'cd'`) by `config-validate`, `test`, `doctor` and `watch` (every poll). An unhandled CLI exception that is or wraps an `ArgumentException` or `DbException` is reported by type only; others print their message. Postgres/MySQL failures in `schema`, `export` and `config-generate` no longer crash.
- **A raw-claim tenant (`tenant-context-key` fed by a raw principal claim) is read as its single value everywhere.** Deferred change sets, pending changes, approvals and outbox rows recorded it as `"System.String[]"`, which merged every tenant: one org's review queue listed another's change sets, undo crossed tenants, and `pending_changes` reads returned other tenants' rows. A multi-valued tenant claim is refused, including by operations that touch no tenant table. Rows already stamped `"System.String[]"` match no caller and their approvals are refused; re-stamp them from `requester_context` or reject them.
- **`transition-not-by` compares actors as values.** A numeric actor claim (`42.0` against a stored `42`) or a non-invariant culture made the author look like a different actor, so the author could approve their own row. JSON-number actors that are not integers are refused.
- **`transition-not-by` no longer lets an author self-approve when the actor is a large number written in exponent form** (`1E+17` against `100000000000000000`).
- **A host `IBifrostAuthContextFactory` context is normalised to case-insensitive keys at every identity seam, so reads and writes agree; keys that differ only in case are refused.** Reads scoped by `Org_Id` while writes answered "Tenant context required", and on MCP twin keys crashed session setup instead of refusing.
- **`transition-not-by` compares exponent-form actors as doubles,** so a non-round large double (`1.2345678901234568E+17`) no longer lets its author self-approve.

### Breaking — fifth review pass

- **OData `$top` caps the total rows across all pages, not the page size.** `$top=10` returned 10 rows plus a nextLink that re-sent `$top`, so a client following nextLink walked the whole entity set. The end of the walk now travels in the signed `$skiptoken` (version `odatact2`); tokens minted before this change are refused with a 400. `ODataContinuationToken.Decode` returns `ODataPagePosition`.
- **Root fields bind to their own parsed node, and only the executing operation is parsed.** An unaliased field could pick up an aliased sibling's node (`{ a: users(filter:…) {…} users {…} }` returned only `a`'s rows), and with several operations in one document another operation's node could answer. `IBifrostFieldContext` adds `Operation`; `new SqlVisitor()` throws on a multi-operation document.
- **`_table` is bounded by `max-query-rows` as well as `generic-table-max-rows`, and `limit: 0` returns no rows.** It used to return up to `generic-table-max-rows` whatever the ceiling, and `limit: 0` meant the maximum.
- **A `key-ref` whose id ends in `v` and a whole number of 2 or more (for example `config:piiv2`) is refused at model load and by `EnvelopeKeyManager`.** Version N of `config:pii` is stored at `config:piivN`, so the two key-refs silently shared a data key. A deployment already using such a key-ref must re-encrypt under a new name.
- **Malformed `prefix-groups` entries, and prefixes that match no table, fail model load.** They were skipped silently.
- **`soft-delete-by` records the `user-audit-key` actor, the same value audit and history record.** It read a hardcoded `user_id` claim, so with `user-audit-key: email` the three disagreed. A host relying on the old claim adds `:root { user-audit-key: user_id }`; without it, model load fails (see below). `SoftDeleteMutationTransformer.UserIdContextKey` is removed.
- **State transitions and workflow triggers identify the row by its full key and the table by `schema.name`.** Transitions carried only the first key column, so composite-key rows were indistinguishable, and triggers matched the bare table name, so a workflow for `employee` fired for every schema. Triggers accept `schema.name`; a bare name matches only when it is unique. Trigger inputs replace `entityId` with `entityKey`, `entity` and `table` are schema-qualified, and the transition `audit_log` row's `entity_id` is the key as JSON. `StateTransitionInfo` carries the resolved table and `EntityKey`.
- **Model load fails when `soft-delete-by` or `populate: created-by`/`updated-by`/`deleted-by` is declared without a model-level `user-audit-key`.** Those columns were silently never stamped. The legacy `audit-user-key` was accepted but never read; it is now refused (see below). The shipped Host `appsettings.json` used it and is fixed.
- **`<table>Pivot` returns at most `max-query-rows - 1` rows; the last row fetched is the truncation check, as on every other capped surface.** It fetched one row past the ceiling, and a ceiling of `int.MaxValue` overflowed into a negative FETCH/LIMIT.
- **Model load refuses the retired `audit-user-key` and names its replacement, `user-audit-key`.** It was accepted and never read, so a model setting only it recorded a null actor in audit columns, history and state transitions.
- **`bifrost config-validate` parses with the server's metadata loader and, given `--connection-string`, runs model-load validation.** Its own parser disagreed with the runtime (comma selectors, `;` inside backticks, duplicate keys, malformed segments, `:auth`) and never ran model-load checks. The connection string is now optional. `ConfigValidator`, `ConfigValidationIssue` and `ConfigIssueSeverity` are removed with no public replacement; use `new MetadataLoader(rules)` and `DbModelLoader.LoadAsync`.
- **A write whose `user-audit-key` claim holds more than one value is refused.** Raw principal claims such as `sub` are copied as string arrays, so the actor bound an array or recorded `"System.String[]"`. Use `user_id`; the docs used `sub` and are corrected.
- **A metadata rule whose selector starts with `:` and is not `:root` (for example `:auth`) is refused at model load.** Such rules matched nothing and were dropped silently, typos included. The shipped Host `appsettings.json` loses its inert `:auth { enable-auth: false; }` rules.
- **`MetadataValidator.ValidateTableMetadata`, `ValidateColumnMetadata` and `ValidateDatabaseMetadata` are removed.** Nothing called them but their tests, and they had drifted from the load-time gate. Nothing public replaces them; `ModelConfigValidator` runs at model load.
- **A raw `tenant_id` token claim no longer supplies the tenant when the identity has none.** It filled the key the OIDC mapper had chosen not to project. Project the tenant through an `IOidcClaimMapper`, or name the claim with `tenant-context-key`.
- **`bifrost config-validate` reports a malformed connection string with constant text instead of naming the rejected keyword.**
- **`MetadataLoader(IConfiguration, string)` and `FileMetadataSource(IConfigurationSection, string)` are removed.** Use `new MetadataLoader(MetadataLoader.ReadMetadataRules(section))` or `new FileMetadataSource(MetadataLoader.ReadMetadataRules(section))`.

### Fixed — fifth review pass

- **A many-to-many field renamed to avoid a column (`roles` → `roles_2`) can be queried.** Its join was named after the target table, so reading it failed with "Unable to find queryField".
- **`<table>Pivot` honours `max-query-rows`, ordered by the row keys, and reports a cut with `truncated: true`.** It returned one row per group with no ceiling, so `rowKeys: [id]` read the whole table.
- **Pivot columns are aliased by position.** On PostgreSQL a label over 63 bytes was truncated as an identifier and its cells came back null; two labels sharing a 63-byte prefix failed the query. A missing pivot column now throws instead of reading as null.
- **`/_blob` answers 500 and logs at Error on a database fault.** Every `BifrostExecutionError`, outages included, answered an unlogged 404. Only access-denied and not-found still answer 404.
- **`/_blob` parses Range bounds and integer keys culture-invariantly.** `bytes=+0-` is ignored as malformed and `bytes=-0` answers 416, matching S3.
- **A pgwire numeric literal written with non-ASCII digits is refused with 42601.** It reached an unhandled `FormatException` and answered XX000 with a logged stack trace.
- **Name-based links inside a table prefix group resolve within the child table's schema first.** With `sales.app_*` and `archive.app_*`, `archive.app_order.customer_id` could link to `sales.app_customer`.
- **The junction in `many-to-many: Target:Junction` resolves in the source table's schema first and accepts `schema.table`.** It took the first table with that name in any schema; an ambiguous bare name now fails model load and lists the candidates.
- **Undoing a deferred change set replays its inverses newest first.** A TreeSync or batch that inserted a parent and then its children was undone parent first, hit a foreign-key violation, and stayed in `undoing` forever.
- **`policy-write-deny` (or `write-requires`) on the `tenant-filter` column no longer makes the table unwritable.** The policy check judged the tenant column the server had just stamped; it now runs first and judges only the columns the client wrote. A client that sends the tenant column itself is still refused.
- **Workflow `on-mutation` triggers receive the model.** No production call site set it on the observer context.
- **`limit: 0` returns an empty page with its total on SQL Server.** The root, link, flat-collection, grouped-aggregate and host read paths emitted `FETCH NEXT 0 ROWS ONLY`, which SQL Server rejects (error 10744). A zero window is now a `WHERE 1=0` statement on every dialect.
- **A fragment spread at the operation root (`query { ...F }`) resolves like the same fields written inline.** It threw while parsing and failed every root field in the document.
- **`_table(limit: null)` is treated as an omitted limit.** Only `limit: 0` returns an empty page.
- **SQL Server pivots on an empty label or one longer than 128 characters use the portable CASE WHEN path.** The native PIVOT named each label as an identifier and failed (errors 1038, 103).
- **History `entity_id`, outbox payload keys and the CloudEvents `subject` use one canonical form per key column type.** The first history key fix converted every unmodelled type through `string`, which rolled back writes on `datetimeoffset`/`time` keys and dropped fractional seconds from `DateTime` keys; the outbox recorded `_primaryKey` text as sent (`"05"`, `"5.0"`). Trail rows written before this release keep their old `entity_id` spelling and are not migrated, so an erasure by the canonical key does not reach them; purge those by their recorded spelling.
- **A workflow whose bare trigger table name exists in more than one schema is skipped with a warning.** The ambiguity threw inside the trigger loop and stopped the other workflows matching the same write.
- **A response key selected more than once (written twice, or inline plus a fragment spread, at the root or nested) returns the union of the selections.** The later occurrence's fields were dropped or failed with "Unable to find queryField".
- **A nested paged collection with `limit: 0`, or an offset past a parent's rows, reports that parent's real `total` with empty `data`.** It reported `total: 0`.
- **A SQL Server pivot whose labels differ only by trailing spaces uses the portable CASE WHEN path.** The native PIVOT failed with error 8156.
- **`bifrost config-generate` output with created-by/updated-by/deleted-by populators loads.** It now emits `:root { user-audit-key: id }` and asks you to confirm the claim.
- **The shipped Host config stamps actor columns from the `id` the identity mapper writes.** It named `username`, which no mapper writes, so every actor was NULL.
- **The ambiguous workflow trigger-table warning is logged once per workflow per model, not on every write.**
- **`pnpm test:js` builds the tested packages' workspace dependencies first,** so a stale `dist` no longer produces false failures.
- **`bifrost config-validate` reports malformed config JSON, non-string rules and a bad connection string as errors, and says when the model was not validated.** They crashed the tool with a stack trace. The connection string is never echoed.
- **Computed-column providers no longer run for the extra rows a nested paged collection fetches only to keep its total.**
- **SQL Server pivot labels equal only under accent, kana or width folding use the CASE WHEN form** instead of failing with error 8156 under an accent-insensitive collation.
- **Docs: `tenant-context-key` names the user-context key the tenant filter reads.** It does not rename the mapped `tenant_id`; a missing or multi-valued claim is refused. Under `DisableAuth` an unauthenticated write stamps NULL actors; no placeholder identity is assigned.
- **A host-supplied `JsonElement` under `user-audit-key` is refused when it is an array or object and stamped as its value when it is a scalar.** Every `JsonElement` reached the driver as a struct it could not bind.
- **The state-transition audit row records the tenant from the model's `tenant-context-key`.** It read a hard-coded `tenant_id`.
- **SQL Server pivots with non-ASCII labels no longer fail with error 8156 under invariant globalization.** Culture-aware folding is unavailable there, so a label set that may collide under some collation uses the CASE WHEN form.
- **`config-validate` and `doctor` name a wrong-shaped config file (non-object root or section, non-string metadata entry)** instead of calling it invalid JSON; `doctor` crashed on it.
- **`IGrantResolver` receives the identity's `TenantId` again.** An earlier fix in this pass made it always null.
- **The deferred review queue fails fast on a blank `tenant-context-key`** instead of scoping by `tenant_id`, matching the tenant filter.
- **Claim types that differ only in case no longer suppress the state-transition audit row or workflow triggers.** The HTTP user context is case-insensitive and merges such claims.
- **A scalar or object-shaped `BifrostQL:Metadata` fails startup and `config-validate`.** It was dropped silently, taking any tenant-filter rule with it. The Host, file metadata source and `config-validate` share one reader.
- **`doctor` and `serve` report a malformed or wrong-shaped config file** (including a non-object `connectionStrings` or non-string `bifrost` value) instead of crashing.
- **`<t>History` on a tenant-filtered table works when `tenant-context-key` is fed by a raw claim.** The trail bound the claim's array as the filter value and failed with a database error; a multi-valued claim is refused as access denied.
- **A tenant claim whose case differs from `tenant-context-key` resolves the same on every surface.** User-context copies dropped the case-insensitive comparer, so GraphQL reads refused what mutations accepted. Every copy goes through `UserContexts.Copy`.
- **`bifrost config-validate`, `doctor` and `serve` accept config files with comments and trailing commas, as the server does.**
- **Docs: `IGrantResolver` receives only the identity tenant (`tenant_id`), not the `tenant-context-key` value;** grants resolve before any endpoint's model is known.
- **The CLI (`serve`, `doctor`, `config-validate`) reads config keys case-insensitively, as the server does,** and refuses leaf keys that differ only in case. `"connectionstrings"` was reported missing and `"bifrostql"` was half-read.
- **`IGrantResolver` receives the principal's raw claims in `AppIdentity.Claims`,** so a per-tenant resolver can read a raw `org_id` claim on every transport.
- **`bifrost serve`, `doctor` and `config-validate` refuse a non-string connection string, `BifrostQL:Path` or `:Playground` in a config file, including colon-keyed properties such as `"ConnectionStrings:bifrost": 42`.** `"Path": 5` served the endpoint at `5`.
- **A host `IBifrostAuthContextFactory` that returns null gets the constant MCP authentication refusal,** and the affected Prometheus metric is excluded instead of the scrape faulting.
- **Docs: `AppIdentity.Claims` handed to `IGrantResolver` is the raw principal,** which can differ from the value the tenant filter scopes by; the guide names that value.

## 0.4.29 — 2026-11-22 (operation ids, set-based writes)

Tag `v0.4.29` · NuGet `0.4.819` · npm `@bifrostql/react` and `@bifrostql/types` `0.4.1`

### Security — silent fallbacks

- **An encrypted column on a table whose name exists in two schemas is masked again.** `CryptoReadProjector` looked the table up again by bare name. In a model with, say, `dbo.users` and `audit.users`, that lookup threw, and a catch-all returned the stored value unprojected: ciphertext, or legacy plaintext, went to callers who should have seen it redacted. `CryptoReadProjector.Project` now takes the resolved `IDbTable` instead of a table name.
- **A corrupt saved-object file fails the read instead of reading as absent.** `FileSavedObjectStore` treated a file it could not parse as missing. List and get hid it, and a version-0 create overwrote it with no conflict and no trace. Get, list and put now throw `InvalidDataException`, as `DbSavedObjectStore` already did for a corrupt row. `SavedObjectJson.TryDeserializeStored` is replaced by `DeserializeStored`.
- **An encrypted value that cannot be decrypted is still redacted, and now logged.** `CryptoReadProjector` redacted a value whose data key was not loaded or whose ciphertext failed to decrypt with no trace, so a missing key or corrupted column looked like an access rule. It now logs a warning through `BifrostErrorSink` once per column per read, naming the column and the reason (never the value). `BifrostErrorSink.Handled(site, detail, exception)` is the new seam for any failure handled by degrading.
- **A table or column hidden because its read policy failed to evaluate is now logged.** `SchemaReadVisibility` hid it fail-closed with a bare `catch`, so a policy that slipped past model validation made the table vanish from the schema with no explanation, even for an admin. It still hides it, and logs a warning naming the table (or column) through `BifrostErrorSink`.

### Breaking — silent fallbacks

- **The `JSON` scalar rejects text that is not valid JSON, in both directions.** A string variable or inline literal for a `JSON` argument must parse as JSON, or the request fails with a validation error; it used to be stored as-is. A stored value that does not parse now fails its field instead of being returned as a plain string, which a client could not tell apart from a real JSON string value. To store a JSON string, send it encoded (`"\"hello\""`).
- **`DbAuthConfig`, `DbAuthMode` and `DbAuthConnectionWrapper` are removed.** Nothing constructed them and no config key reached them, so the impersonation, per-user and session-context modes never ran. The wrapper also swallowed a failed `REVERT`, which would have handed a pooled connection back still impersonating the last user. No public replacement exists; per-request identity reaches SQL through the filter and mutation transformers.
- **`PhpSerializer` is removed.** Nothing called it: `EnablePhpSerialization` only marks PHP-serialized columns (`type: php_serialized`), and values were never decoded server-side. Its `Deserialize` also returned malformed input unchanged. `docs/WordPressSchemaBundle.md` claimed automatic decoding and now says to decode on the client, as the WordPress guide already did.

### Fixed — silent fallbacks

- **S3 `ListObjectsV2` logs a key it leaves out because its stored file pointer does not parse.** The object vanished from listings silently. `FileMetadata.FromJson` also catches only `JsonException` now, so a non-parse fault is no longer read as "no file".
- **A file upload whose row write fails, and whose orphan cleanup then fails too, logs the object left in storage.** `FileUploadResolver` swallowed the cleanup error. The caller still sees the original write error.
- **Tree sync logs each rerun after SQL Server picks it as a deadlock victim.** The retry was silent, so frequent deadlocks never showed up.

### Fixed — benchmark harness

- **`--bulk-paths` and `--transport` report a failing scenario and keep going.** Before, one throw (for example the MySQL floor without `AllowLoadLocalInfile`) aborted the rest of that provider's scenarios. Now a failed scenario prints a `FAILED` row, writes the error to stderr, and makes the process exit 1. The bulk harness also fails a bulk row that did not stream its staging load, adds `AllowLoadLocalInfile=true` to the MySQL connection string itself, and logs a failed drop of its throwaway database instead of swallowing it.

### Breaking — bulk staging visibility

- **`BulkBatchResult` gains a `StagingLoad` (`BulkStagingLoad`) member, and `StagedBulkBatchExecutorBase.LoadStagingAsync` is abstract and returns `Task<BulkStagingLoad>`.** A custom `IBulkBatchExecutor` reports whether it streamed its staging load, or why it did not. A subclass of the staged base streams through `LoadStreamingOrChunkedAsync`, passing a delegate that returns null on success or the reason the chunked load must run.

### Fixed — bulk staging visibility

- **A bulk batch that falls back from the streaming staging load now logs why.** Before, the MySQL and PostgreSQL streaming loads swallowed every failure and fell back silently, and a staging failure reran the batch on the per-row path silently. Now each case logs a warning under `BifrostQL.BulkBatch` (a successful stream logs at debug). The silence had hidden that the shared MySQL test container ran with `local_infile` off, so no test ever exercised MySQL streaming.
- **The MySQL test environment streams.** `docker-compose.test.yml` starts MySQL with `--local-infile=1`. CI sets `local_infile=1` at runtime. Both `BIFROST_TEST_MYSQL` strings (CI and `local-databases.runsettings`) carry `AllowLoadLocalInfile=true`. A new integration test fails on MySQL or PostgreSQL when the staging load does not stream. Recreate a running `bifrost-mysql` container to pick this up: `docker compose -f docker-compose.test.yml up -d mysql`.

### Security — write-path fixes

- An update or delete runs the mutation transformer chain before the pipeline answers by the request's shape. A caller the chain refuses used to get the shape's answer instead: `NO_UPDATE_COLUMNS` or `PARTIAL_PRIMARY_KEY` for a key-only or partial-key update, and a no-op `0` for an update with no key column (a keyless view) or a delete naming no column, which read as a write that ran. The chain's refusal is now the answer on the single-row, `_batch` and bulk paths; a write the chain passes is answered by its shape as before. An upsert that writes nothing (empty, or key-only on an existing row) and a batch upsert with a partial key run the update chain first too.
- An operation-id retry from a caller the policy now refuses gets the live `ACCESS_DENIED`, never `OPERATION_ID_REUSED`. The replay checked the recorded fingerprint before authorization, so a refused caller could tell which of its own ids held a record for another write.

### Breaking — write-path fixes

- The root table's `batch-max-size` (default 100) now bounds the writes of a `save` or `sync`, as it bounds a batch's actions. A larger tree is refused whole, before anything is written. Raise `batch-max-size` on the root table if your clients send larger trees.

### Added — write-path fixes

- `MutationTransformContext.Operation` names the server operation (`IBifrostOperation`) whose write this is, on every write a `BifrostOperationContext` makes, and is null on a generated write, including a sibling mutation field of the same request. Only the engine sets it, so a transformer can hold a rule for clients that an operation is exempt from (a column only an operation may set).
- `MutationTransformContext.MutationState` is the per-write bag both hook phases of that write receive as `MutationObserverContext.MutationState`, so a transformer that locked and loaded the row (`LoadRowForUpdateAsync`) hands it to the after-write hook instead of the hook reading it again. It is fresh per write: per field, per `_batch` action, per tree-sync node. `BifrostOperationContext.InsertAsync`, `UpdateAsync` and `DeleteAsync` take an optional `state` whose entries start that write's bag.
- `QueryTransformContext.Filter` is the node's own filter as the request gave it (`filter` merged with `_primaryKey`; null when it gave none), before any transformer adds to it, on top-level and nested nodes. A filter transformer can now refuse a read that pins one record outside the caller's scope (throw with its own code) instead of only narrowing it to an empty answer. The blind-index equality rewrite no longer edits the request's tree in place, so a transformer sees the column the client named; a history-trail read ANDs its entity pin after the transformer pass, so `Filter` there is the client's alone.
- `populate: host` column metadata marks a column the host's own mutation transformer stamps. A `NOT NULL` column so marked is optional in its table's insert input, so the schema keeps its constraint instead of going nullable to suit the generator; the audit module leaves it alone, the config validator accepts it, and an insert that reaches the database without a value fails on the constraint. `MetadataKeys.AutoPopulate.IsServerStamped` is the one rule both the schema generator and the validator read.
- `BifrostOperationContext.QueryAllAsync(table, where, columns, sort)` reads every row `QueryAsync` would (same caller, scope, guards, decryption, and the operation's transaction) with no row window, as one statement, so every row comes from one snapshot. `QueryAsync` and every client-reachable read keep `max-query-rows`.
- `:root { mutation-forms: … }` narrows every table's generated mutation surface to the listed write forms (`insert`, `update`, `upsert`, `delete`, `sync`, `save`, `delta`, `_primaryKey`, `batch`). An unlisted form's argument and input types leave the schema and `<table>_batch` exists only when `batch` is listed, so a client request naming one fails validation and writes nothing. Server writes (operations, `IMutationIntentExecutor`) are unaffected; without the key every form stays.
- `BifrostOperationContext.DeltaAsync(table, BifrostDelta)` writes many rows (`Inserted`, `Updated`, `Deleted`, the `delta` argument's shape) through the batch pipeline inside the operation's transaction, with no `BEGIN`/`COMMIT` of its own, and returns the rows affected. The transformer chain runs per row with the write's connection, a refusal of any row refuses the call, and `batch-max-size` / `bulk-batch-threshold` do not apply (they bound a client's request).
- `IInTransactionSetMutationHook`: an in-transaction hook called once per write with every written row's verb, data, key and `MutationState` (`MutationSetContext`, `MutationSetRow`), instead of once per row: one row for a single-row write, every changed row of a `<table>_batch`, a `delta` or a `DeltaAsync`. Per-row hooks keep their per-row calls, each before the next row's statement.
- On PostgreSQL the batch pipeline's per-row loop writes a run of adjacent inserts as one `INSERT … RETURNING` when no per-row in-transaction hook applies to the table, so a table whose hooks are all set-aware keeps its insert runs in one statement. Inserts that satisfy a self-referencing foreign key only together (`[insert child, insert parent]`) now pass on that loop too.
- `save` and `sync` write level by level: on PostgreSQL the new nodes of one table at one depth are one `INSERT … RETURNING`, keys mapped back to their own children, unless a per-row in-transaction hook applies to the table. Set-aware hooks are called once per level.

### Added — database errors

- A statement the database ends at its own time limit (PostgreSQL `statement_timeout`, SQLSTATE `57014`, or a driver command timeout) rolls its transaction back, and the GraphQL HTTP middleware throws `BifrostStatementTimeoutException` to the host with nothing written, in place of a `DATABASE_ERROR` under HTTP 200. That holds whether BifrostQL, a transformer or a hook issued the statement. A host middleware ahead of BifrostQL answers it with its own status (a 503, say); a request cancelled by its own token never raises it. Every other front door answers with the new code `STATEMENT_TIMEOUT` (`BifrostExecutionError.StatementTimeoutCode`). gRPC answers it `DEADLINE_EXCEEDED` with fixed text.
- A host answers a constraint violation with its own code and sentence: register an `IDatabaseErrorMapper` with `AddBifrostDatabaseErrorMapper<T>()`. The mapper gets the kind (unique, foreign key, check, exclusion, from the SQLSTATE), the constraint's name and the table, on every GraphQL mutation field (a generated write, a `_batch`, a tree write, a server operation). The error it returns replaces BifrostQL's answer, and a null keeps it. `BifrostExecutionError.ConstraintViolation` carries the violation server-side.

### Breaking — operation ids

- **The operation-id store gains a `field_name` column, and its unique key becomes `(tenant, caller, operation_id, field_name)`.** A record now belongs to one mutation field, keyed by the field's response name (its alias, else its name). One `Idempotency-Key` header can therefore cover a request of several mutation fields, and each field records and replays on its own; before, the second field answered `OPERATION_ID_REUSED` and wrote nothing. A retry must keep the fields' aliases. Model load refuses a store without the column or the key. To migrate, add `field_name` (text, not null; on MySQL `VARCHAR(128)` keeps the key under InnoDB's 3072 bytes), backfill existing rows with the field each one recorded (the table's field name, or `<table>_batch` for a batch), and widen the key.

### Added — operation ids

- `operation-id: none` opts a table out of operation ids, as no value does, so a later metadata rule can take a table out of a wildcard one: `public.* { operation-id: required }` then `public.operation_ids { visibility: hidden; operation-id: none }`. A hidden table accepts only `none`.
- `:root { operation-id: optional | required }` records every mutation server operation (`IBifrostOperation`) under the request's `Idempotency-Key`, in the operation's own transaction. A retry with the same arguments answers the recorded result (an object result included) and runs nothing; other arguments answer `OPERATION_ID_REUSED`; a run that throws records nothing. Under `required` an operation without a key is refused with `OPERATION_ID_REQUIRED` before it runs. Writes a recorded run makes reach an `operation-id: required` table.
- `@bifrostql/react`: `useBifrostMutation` sends an `Idempotency-Key` on every call and repeats it on the same instance's next call after an unanswered one (failed fetch or non-2xx status), so a lost response is not applied twice.

### Breaking — fourth review pass (LDAP, RESP)

- **RESP write intents name the table schema-qualified** (`dbo.users`, was `users`), so a write lands on the table the key resolved to when two schemas share a name. Custom `IMutationIntentExecutor` implementations that match on the bare name must resolve the qualified one through `IDbModel.TryGetTableFromClientName`.
- **RESP write errors no longer name the table or the stored column**: `-ERR unknown column '<name>'`, `-ERR column '<name>': ...`, `-ERR cannot set primary-key column '<name>'` echo only the name the client sent.
- **LDAP refuses a connection over `MaxConnections` with `busy` (51)**, was `unavailableCriticalExtension` (12), which reports an unsupported critical control.
- **The LDAP decoder refuses an undefined search `scope` or `derefAliases`** (`protocolError`). Out-of-range values were cast silently, so `2^32` read as `baseObject`.

### Security — fourth review pass (LDAP, RESP)

- LDAP and RESP writes are bounded. A peer that stops reading parked the response write forever, holding its admission slot: 100 such sockets filled the cap. Pre-auth writes now end with the pre-auth deadline, and every write after authentication ends at the new `WriteTimeout` (default 1 minute) on `LdapWireOptions` and `RespWireOptions`. The connection closes and its slot is released.
- Pre-auth replies no longer echo large client strings. RESP's unknown-command reply caps the echoed name and arguments at 128 characters and replaces CR/LF so an argument cannot forge a second reply; LDAP's unsupported extended operation answers a fixed text instead of the request OID.
- LDAP `member` / `memberOf` reads run under the model's row ceiling with a total ORDER BY. A membership leg cut by the ceiling ends the search with `adminLimitExceeded` instead of serving a short value list.
- LDAP StartTLS sessions send close_notify and dispose the `SslStream` when the session ends. The stream was never disposed, so the peer saw a truncated TLS stream.
- LDAP bind passwords are wiped from every buffer they pass through: the message body after decode, the array that body outgrew, the connection read buffer, and the decoded copy on every bind path, including a listener with bind authentication disabled.
- LDAP: a malformed stored password hash fails the bind as invalid credentials, on the same decoy verification path as an unknown user, and logs a warning. It used to throw out of the bind.
- RESP: peers with no known address share one rate-limit bucket instead of each getting a fresh one.

### Fixed — fourth review pass (LDAP, RESP)

- RESP `MGET` groups keys by the resolved table, not its name, so `MGET` across two same-named tables in different schemas reads each table its own keys.
- RESP read lookups filter by read visibility before checking ambiguity: a name shared by two schemas resolves to the only readable one, and answers `unknown table` when neither is readable.
- LDAP `sizeLimitExceeded` is reported with a cap+1 sentinel: a search returning exactly the size limit is complete, and only an entry past it marks the result partial.

### Breaking — third review pass

- **S3 errors are mapped by condition code, not exception type.** Only a missing or unreadable address (`NOT_FOUND`, `ACCESS_DENIED`) answers `404`; a write conflict (`CONFLICT`, `EXCLUSION_VIOLATION`) answers `409 OperationAborted`; anything else (pool exhaustion, a disposed service, a database fault) answers `500 InternalError` and is logged at Error. Before, every `InvalidOperationException` and `BifrostExecutionError` became `404` and was logged at Debug. `DeleteObject` no longer answers `204` when the row is visible but nothing was deleted: a zero-row write is `404`, a conflict `409`, a fault `500`. `FileObjectSeam` tags its own not-found conditions with the new `BifrostExecutionError.NotFoundCode` (`NOT_FOUND`) instead of throwing `InvalidOperationException`.
- **S3 SigV4 requires every `x-amz-*` request header to be signed.** A request carrying an unsigned `x-amz-*` header (including `x-amz-content-sha256`, `x-amz-copy-source`, `x-amz-meta-*`) is refused with `403 AccessDenied`. Clients that sign with the AWS SDKs or rclone already do this.
- **S3 continuation tokens expire** after `S3Options.ContinuationTokenTtl` (default 15 min). The token format changed (`s3ct2`), so tokens issued before the upgrade are refused once.
- **Stored-procedure config is removed.** BifrostQL never loaded or executed stored procedures; the keys were accepted and did nothing. `sp-include`, `sp-exclude` and `stored-procedure-role` are now unknown `:root` keys, so a model that still sets one fails at load: delete them. `IDbModel.StoredProcedures`, `DbStoredProcedure` and the unused `MultiDbConfig` / `DatabaseFieldConfig` / `CrossDbJoinConfig` types are removed, and the `DbModel.FromTables` overloads lose their stored-procedure parameter. Nothing public replaces them; multi-database hosting stays on `BifrostMultiDbOptions`.
- **`Decimal` is sent as a decimal string** (`"19.99"`), not a JSON number, so values past a double's 15–17 digits keep every digit. Input still accepts a number or a string. Clients that read `Decimal` fields as numbers must parse the string. On `<table>Aggregate`, `_sum`/`_avg`/`_min`/`_max` over a decimal column are typed `Decimal` instead of `Float`. The proto schema maps `decimal` to `string`, so `@bifrostql/codegen` emits `string` for it.
- **Per-row `_agg` returns `AggregateNumber`, not `Float`,** written by the same rule as `<table>Aggregate`: `count` is a JSON integer, and `sum`/`avg`/`min`/`max` over a decimal or bigint column is an exact decimal string (`"1029.98"`); other numeric columns stay JSON numbers. Typed `Float`, a bigint SUM past 2^53 or a NUMERIC(38,10) SUM reached the client rounded. Clients that read `_agg` over a decimal or bigint column as a number must parse the string. On `<table>Aggregate`, a bigint column's `_sum`/`_avg`/`_min`/`_max` field is now `Decimal` instead of `Float`, for the same reason.
- **`@bifrostql/codegen` maps proto `bytes` to a base64 `string`** (was `Uint8Array`), matching what the server writes into JSON.
- **Binary transport:** a client that stops acking a chunked response loses only that response, not the connection. `ChunkSender.DefaultAckTimeout` is now 60 s (was 30 s) and is the default for `UseBifrostBinary(ackTimeout:)`, the `BifrostBinaryMiddleware` constructors and `ChunkSender`. When it expires the server drops the stalled response with a `CHUNK_ACK_TIMEOUT` Error frame and keeps the connection open (it used to close it). To wait as long as the consumer takes, pass `ChunkSender.NoAckTimeout`.
- **EAV `_meta` is capped per parent, and the cut is reported on a sibling `_metaTruncated: Boolean` field.** `_meta` returns at most `max-query-rows - 1` attributes per parent, windowed in SQL, the first in key order; before, it returned every attribute row however many there were. `_metaTruncated` is true for a parent that has more. `_meta` reserves no key: the earlier unreleased build marked a cut with `"__truncated": true` inside `_meta` and refused an attribute keyed `__truncated`, which failed the whole page. Clients that looked for that key select `_metaTruncated` instead.
- **S3 `ListObjectsV2` seeks in key order in SQL, and `S3Options.MaxListMaterialize` is renamed `MaxInMemoryListKeys`.** Each page orders by the object key computed in SQL (binary collation, so UTF-8 order on every engine) and reads `max-keys + 1` rows after the resume position, instead of loading up to 10,000 rows and sorting them in memory. The SQL key matches the server's key byte for byte for every key type the engine can render exactly; rows without a file are filtered in the same query. A bucket whose keys sort in SQL lists completely at any size, and a full walk hands each row to the server about once. On SQLite in memory, page 1000, a full walk of 1000/5000/9999 rows went from 16/773/2678 ms to 10/80/183 ms. Without an index on the key expression the database computes it for every row on each seek; the S3 guide gives the index statements for PostgreSQL, MySQL and SQL Server (on PostgreSQL 16 the index took a 9999-row walk from 163 ms to 117 ms). **Float-key buckets still sort in .NET, bounded by `MaxInMemoryListKeys`**: SQL Server `float`/`real`, SQLite columns with REAL affinity, MySQL `FLOAT`, and decimals with a declared scale above 28 have no exact text in SQL, so the server picks the strategy from the key type when it loads the model: each page reads the bucket's keys (file rows only), formats them in C#, and sorts them, as every bucket did before. Such a bucket with more than `MaxInMemoryListKeys` file rows (default 10,000, narrowed by `max-query-rows`) is refused with `InvalidArgument`, never listed short. Rename `MaxListMaterialize` to `MaxInMemoryListKeys` in your `S3Options` setup; it no longer bounds buckets whose keys sort in SQL, and a value below 1 now fails at construction. A page with a delimiter runs at most 32 seeks and may come back short, even empty, with `IsTruncated=true`. Float keys need PostgreSQL 12+ and MySQL 8.0.14+; no other version floor.
- **`TreeSyncStateLoader.LoadAsync` takes an open `DbConnection`** instead of an `IDbConnFactory`; tree-sync now loads its diff inside the write transaction.
- **The AppMetadata, Blob and SavedObjects mounts inherit the endpoint's `DisableAuth`** through `MountAuthRequirement`. An anonymous endpoint now serves them anonymously unless `RequireAuth = true`; with no identifiable endpoint they fail closed.
- **Local auth keeps server-side sessions.** Cookies issued before the upgrade carry no session id, so every user signs in again once. Sessions end after 15 idle minutes by default (8 h absolute is unchanged). A role, tenant or household change ends the user's sessions instead of updating them.
- **`AddBifrostLocalAuth` needs DDL and write rights** for its `_bifrost_auth_*` tables, created at host start. Missing rights fail the start, not the first login. Register your own `ILocalAuthStateStore` to keep them elsewhere.
- **Local password hashes use PBKDF2-HMAC-SHA512 at 210,000 iterations** (2.1× the work per login). Existing hashes upgrade at the next sign-in.
- **`LocalAuthOptions.PasswordHashIterations` below 210,000 fails at startup** (was below 100,000). `MinPasswordHashIterations` now equals the OWASP figure, so configuration can no longer weaken the default. Tests that need cheap hashing pass an `IPasswordHasher<string>` to the `LocalUserStore` constructor.
- **Local auth requires a TOTP second factor by default** (`LocalAuthOptions.RequireMfa = true`; PCI DSS 8.4.2 / 8.5.1, HIPAA 164.312(d)). `AddBifrostLocalAuth` now fails at startup unless you either set `MfaKeyRef` (e.g. `"config:mfa"`) and register an `IRootKeyProvider` plus a durable `IDataEncryptionKeyStore` to seal the secrets, or opt out with `RequireMfa = false` (or require it only for some roles with `RequireMfaForRoles`). With MFA on, `POST /auth/login` returns `200` `{"status":"mfa-required","challenge":...}` with no cookie for an enrolled user, who finishes at `POST /auth/mfa/verify` with a code or recovery code; a user not yet enrolled gets `200` `{"status":"mfa-enrollment-required"}` and a session that reaches only `/auth/mfa/enroll`, `/auth/mfa/enroll/confirm` and logout (the binary WebSocket closes and a `/_chat` stream ends on it). Login clients must handle the `200` bodies. `POST /auth/password` for an enrolled user also needs `code` or `recoveryCode`. New endpoints: `/auth/mfa/enroll`, `/enroll/confirm`, `/verify`, `/disable`, `/recovery-codes`, and `{AdminPath}/reset-mfa`. Sessions record `amr` (`pwd`, `otp`, `recovery`) as claims. `ILocalAuthStateStore` gains MFA and challenge methods, so a custom store must implement them; two new tables, `_bifrost_auth_mfa` and `_bifrost_auth_mfa_challenges`, and two new `_bifrost_auth_sessions` columns (`amr`, `mfa_pending`) are created at host start. A development database whose sessions table predates them must drop `_bifrost_auth_sessions` once.
- **OData refuses Basic credentials on plain HTTP** with 403 ("Basic credentials are accepted only over HTTPS.") before reading them. Set `ODataOptions.AllowCleartextBasicAuth` to opt out (off by default; a startup warning when on). `X-Forwarded-Proto` counts only when the host configures ForwardedHeaders.
- **A read-denied table answers like a missing one** on RESP (`-ERR unknown table`, was `-NOPERM`), pgwire (42601 `relation "<name>" does not exist.`, was 42501), LDAP (`noSuchObject`, and subtree searches skip denied families; was `insufficientAccessRights`) and gRPC (UNIMPLEMENTED "Method is unimplemented.", was INVALID_ARGUMENT / PERMISSION_DENIED). OData, MCP, S3 and feeds already matched and are now pinned. GraphQL and the binary transport still differ: the schema is not filtered per identity.
- **SQL Server `timestamp` / `rowversion` columns are row versions, not date-times.** They are exposed as base64 binary, left out of insert input, and usable as a `concurrency-token`. Postgres, MySQL and SQLite `timestamp` keep their date-time meaning.
- **Field-encryption key APIs are async.** `IDataEncryptionKeyStore` has only `LoadAsync`/`StoreAsync`, so custom key stores must implement them. `EnvelopeKeyManager` key methods are `*Async` (`GetDataKeyAsync`, `RotateAsync`, …), `CryptoReadProjector` is built with `CreateAsync`, and `TableReadChain.For` is `ForAsync`. A key version minted by another process is picked up within about a second.
- **`RowScopeCompiler.Compile` takes an `ITypeMapper`**, so row-scope comparisons convert context values by the column's dialect type.
- **`AddBifrostMcpTools(Stream)` is replaced by `AddBifrostMcpTools(Func<CancellationToken, Task<Stream>> openStream, string description = "stream")`.** The removed overload copied the whole stream synchronously inside the source's constructor, at registration. The factory runs once, when the document loads at host start, and the loader disposes the stream it returns. `StreamDeclarativeToolDocumentSource` takes the same factory. Migrate `AddBifrostMcpTools(stream)` to `AddBifrostMcpTools(_ => Task.FromResult(stream))`, or better, open the stream inside the factory.
- **Declarative MCP tool documents load at host start, with async I/O.** `AddBifrostMcpTools` no longer reads the document; a missing or malformed one fails `StartAsync` instead of the registration call. `IDeclarativeToolDocumentSource.OpenRead()` is now `OpenReadAsync(CancellationToken)`, `DeclarativeToolDocumentLoader.Load()` is `LoadAsync(CancellationToken)`, and `DeclarativeToolDocument` is no longer a DI service: resolve `DeclarativeToolDocumentProvider` and await `GetAsync`.
- **A `DbSavedObjectStore` table name must be `_bifrost_saved_objects` or start with `_bifrost_saved_objects_`.** Any other configured name (including `_bifrost_saved_objectsx`) throws `ArgumentException` at construction. Rename a custom table, for example `_bifrost_saved_objects_tenant_a`.
- The SQL Server metadata tables (`_bifrost_config`, `_bifrost_app_metadata`) are hidden from every served model, except `_rawQuery`, which runs caller SQL and is opt-in (`raw-sql: enabled`) and role-gated (`raw-sql-role`). They sat in the served database, so a client could read or rewrite the tenant, soft-delete and policy metadata of the API it was calling. `DatabaseMetadataSource` and `DatabaseAppMetadataSource` now refuse a configured table name outside those families (breaking for custom names: rename the table to the family name or the family name plus `_`, e.g. `_bifrost_config_staging`). A family is the exact name or the name followed by `_`, so a user table such as `_bifrost_configuration` stays served.

- **gRPC: the gRPC routes answer only on `GrpcWireOptions.Port`, and that port serves only gRPC.** A gRPC call on any other listener, and any non-gRPC path (`/graphql`, OData, S3, …) on the gRPC port, gets HTTP 404. Hosts that reached gRPC through their main HTTPS port must point clients at the gRPC port.
- **gRPC status changes:** an authorization denial on `List`/`Stream`/writes is UNIMPLEMENTED "Method is unimplemented." (was PERMISSION_DENIED), so it answers like a table the caller cannot see; a write conflict (unique-key collision) is ABORTED (was INTERNAL); an `Update` with no non-key column is INVALID_ARGUMENT (was INTERNAL); protobuf framing that does not parse is INVALID_ARGUMENT (was INTERNAL with an Error log).
- **pgwire: portals close at `Sync` and on a simple query,** the end of the implicit transaction as in PostgreSQL. A row-limited `Execute` resumes only inside the same `Sync` batch; a later `Execute` of the portal answers 26000. Named prepared statements still live for the session.
- **pgwire: `SELECT *` omits read-denied columns,** and naming one answers 42703 `column "<name>" does not exist`, like a missing column (was 42501).
- **`ILocalAuthStateStore` has three new members** a custom store must implement: `RebindSessionCredentialStampAsync`, `ClearExpiredLockoutAsync` and `ClearFailuresUnlessLockedAsync`. The two clears are conditional: each deletes the lockout row only while it is still the one the caller checked, and says whether it did.
- **`LocalUserStore.VerifyCredentialsAsync` no longer rehashes.** The login endpoint (`POST /auth/login`) upgrades the hash after its lockout check. Nothing public replaces the old side effect: a host that verified credentials directly and relied on the upgrade signs users in through the endpoint.
- **`LocalAuthOptions.PasswordHistoryCount` counts the passwords before the current one.** N=4 refused the current password and only three before it; it now refuses the current one and the four before it (PCI DSS 8.3.7), so the history keeps N+1 hashes.
- **`LocalAuthOptions.SessionLifetime` and `LockoutDuration` above 3650 days (`LocalAuthOptions.MaxDuration`) fail at startup.** A larger value overflowed `DateTimeOffset` at the first sign-in or lock.

### Security — third review pass

- S3 listings project only the key and file columns the caller may read (via `SchemaReadVisibility`). A read-denied file column used to make the whole bucket fail while `ListBuckets` still showed it; now its objects are left out and the readable file columns list. A bucket whose key column or every file column is read-denied is hidden from `ListBuckets` and answers `NoSuchBucket`.
- S3 SigV4: an unsigned `x-amz-copy-source` could be added to a captured signed `PutObject` and replayed as a `CopyObject`. Every `x-amz-*` header must now be signed (see Breaking).
- S3 continuation tokens carry their issue time inside the MAC and expire (see Breaking).
- OData Basic refunds the attempt slot of a login whose password verifies, on both the per-source and per-account window. The caps now count only failures, so Power BI or Excel paging past 100 requests a minute is no longer refused with `429`, and a third party can no longer fill a user's account window from that user's own traffic. `ProtocolAuthAttemptLimiter` gains an atomic refund that only credits the window the slot was taken in.
- gRPC: the gRPC routes used to answer on every Kestrel listener that spoke HTTP/2, bypassing the gRPC port's loopback bind, TLS requirement and connection cap, and the gRPC port ran the whole host pipeline. Both directions are now refused by the accepting socket's local port, never the `Host` header. Registering the adapter also no longer unbinds the host's own URLs (`UseUrls`, `ASPNETCORE_URLS`): Kestrel drops them once a listener is declared in code, so they are now carried onto the server alongside the gRPC listener.
- gRPC: an anonymous call to an unregistered method answered UNIMPLEMENTED while one to a real table answered UNAUTHENTICATED, listing the tables to a caller with no credential. Unregistered methods now authenticate first.
- pgwire: new `WriteTimeout` (default 60 s) bounds every post-auth write. A client that sent a query and never read the result held its connection slot forever.
- pgwire: new `MaxSessionStatementBytes` (8 MiB of SQL) and `MaxSessionPortalBytes` (32 MiB of suspended rows) cap per-session memory by bytes. The count caps alone left the bytes loose: 200 statements of up to 1 MiB of SQL each, and a full cached result on every portal. Over a budget, 53400 and the session survives.
- pgwire: a length field of 0x7FFFFFFF in a SASL response (pre-auth) or a Bind value overflowed its bounds check and let `ArgumentOutOfRangeException` escape the connection handler. Both now answer 08P01.
- pgwire: an `SSLRequest` after TLS is up is refused with 08P01 instead of starting TLS inside TLS.
- pgwire: SCRAM validates the GS2 header (`n,,` or `y,,`, no authzid) and requires `c=` to echo it; a mismatch is 08P01 even with a valid proof.

- Credential rate limits are reserved atomically. The shared per-source and per-account limiter (pgwire, RESP, LDAP, OData Basic, local login) read and incremented each window as two steps, so concurrent attempts overshot the cap; 32 simultaneous guesses against an account cap of 2 were all admitted.
- Local auth: password history orders by insertion, not by timestamp, so the last-four reuse check holds when changes share a clock tick.
- GraphQL variables refuse a JSON number token longer than 1,024 characters (`ExactNumericScalars.MaxNumberTextLength`) with 400 "The request body could not be parsed." before parsing it, and a `BigInt` value longer than that is refused as invalid. `ExactNumberInputsJsonConverter` handed an all-digit token of any length to `BigInteger.Parse`, whose cost grows faster than the digit count, so the parse was bounded only by the request body size.
- The saved-object table is never a GraphQL table. `_bifrost_saved_objects` (and any configured `_bifrost_saved_objects_*` name) was exposed as a GraphQL table when the store shared the served database, so every owner's saved objects were readable through it. It is now hidden from every served model, like the `_bifrost_auth_*` tables. The exception is `_rawQuery`, which runs caller SQL and is opt-in (`raw-sql: enabled`) and role-gated (`raw-sql-role`): a caller allowed to use it can still `SELECT` these tables.
- LDAP: new `MaxMembershipValuesPerSearch` (default 10,000) caps member/memberOf values across one search; over it the search ends with `adminLimitExceeded` instead of cutting values.
- Local auth: logout, password change, disable, delete and admin action (`POST /auth/admin/revoke-sessions`) revoke sessions server-side; `MaxConcurrentSessions` caps them.
- Local auth: an account locks after 10 consecutive failed logins for 30 minutes (`LockoutThreshold`, `LockoutDuration`; null waits for `/auth/admin/unlock`). This is separate from the rate limiter.
- Local auth: `/auth/password` enforces at least 12 characters with a letter and a digit, refuses the current password and the 4 before it, and supports opt-in `MaxPasswordAge`.
- Local auth: sign-in, logout, lockout, password and session events go to an audit trail (`IAuthAuditSink`, log category `BifrostQL.Audit.Authentication`) with no secrets.
- Blob and chat-media size caps are measured in the database (`DATALENGTH` / `LENGTH`) before the value is read.
- New guide: [Compliance controls](/BifrostQL/guides/compliance-controls/) maps HIPAA, SOX and PCI DSS requirements to shipped controls and names each gap.
- Local auth: a session ended by logout, an administrator, a password or privilege change, or expiry stops an open binary WebSocket (`/bifrost-ws`) at its next message, closing it with PolicyViolation, and stops a `/_chat` stream before its next tool call with a `session-ended` error. Both kept running on the identity checked when they opened. All three surfaces run the one check, `LocalAuthEndpoint.RevalidateSessionAsync`.
- Local auth: the login rehash replaces only the hash it just verified (`AND password_hash = @verifiedHash`), runs after the lockout check, and keeps the user's other sessions. A rehash racing a password change could overwrite the new password, and a locked account's password was still upgraded.
- Local auth: an unknown login and a stored hash below the configured iteration count spend the same PBKDF2 work as a current hash, so response time no longer tells an unknown account or a legacy hash apart.
- Local auth: a lapsed lock is cleared only while it is still the lapsed one, and `AccountUnlocked` is audited only when a row was actually deleted. A correct password or password change no longer clears a lock taken a moment after its own lockout check.
- Local auth: rate-limited login and password-change refusals (429) are audited as failed attempts with reason `rate-limited`, without the login name typed.
- Binary WebSocket transport (`/bifrost-ws`): every frame the server sends now has a write deadline (`UseBifrostBinary(writeTimeout:)`, default 30 s). A peer that stops reading is aborted and its connection slot freed, where before it held the slot for ever. A client that floods `ChunkAck`s, or `ChunkNack`s a sequence past the last chunk, is closed with `ProtocolError` instead of blocking the reader or growing server state. A reassembled upload stays charged against the 128 MiB per-connection reassembly cap until its request ends, so 16 concurrent 64 MiB uploads can no longer hold about 1 GiB. A refused first upload chunk no longer takes one of the 16 pending-upload slots. The read deadline now sends the `PolicyViolation` close frame before dropping the peer (it used to abort the socket first), and the read, write, close-handshake and ack deadlines run on the registered `TimeProvider` (the upload-reassembly and retransmit-buffer expiry still use the system tick count).

### Fixed — third review pass

- S3 `PutObject` bodies between Kestrel's 30 MB default and `S3Options.MaxBodyBytes` (64 MiB) failed with `500`. The endpoint now raises the request's `IHttpMaxRequestBodySizeFeature` to `MaxBodyBytes`.
- S3 `max-keys` and `X-Amz-Expires`, and OData integer `$filter` literals, parse with an explicit `NumberStyles` and the invariant culture, so the thread culture cannot change what is accepted.
- Two concurrent resumes of the same deferred undo no longer both run: one claims the change set under a lease and the other gets `CONFLICT`.
- Tenant, row-scope and writable-values comparisons convert context values by the dialect's column type, so Postgres `int4` or SQL Server `money` bind as numbers instead of strings.
- The MCP bearer token exchange is awaited and honours the tool call's cancellation; `CreateServerOptions` accepts an async `userContextProviderAsync`.
- Field-encryption keys load once at the start of a request on the async path, so a DB- or KMS-backed key store no longer blocks request threads. The wire adapters' pipe stream no longer offers blocking sync reads and writes.
- gRPC insert reports the real `AffectedRows` (0 when a trigger drops the row), and write events fire only when rows land.
- Numbers inside native JSON columns (Postgres json/jsonb, MySQL json) keep their exact text on read and write.
- Per-row `_agg` over a decimal column answers a value no decimal holds (SQLite text such as `'N/A'` in a DECIMAL column, or a SUM/AVG past decimal's range) with an `AggregateNumber` serialization error that names no cell data, as `<table>Aggregate` refuses the same values. It threw a raw `FormatException` carrying the cell text, or an `OverflowException`.
- A `Decimal` output field (a column read, or `<table>Aggregate`'s `_sum`, `_max` and the rest) whose cell no decimal holds is refused with a serialization error that names no cell data, through the conversion `_agg` uses. Before, text such as SQLite's `'N/A'` in a DECIMAL column answered `Unable to convert 'N/A' value of type 'String' to the scalar type 'Decimal'`, carrying the cell, and a double past decimal's range (SQLite `1e300`) threw a raw `OverflowException`.
- A number in a `JSON` column variable with more digits than a decimal or double holds (`0.1234567890123456789012345678901234567891`) is stored as sent. GraphQL.SystemTextJson's variable reader parsed it to a decimal, rounding it to 28–29 digits; `AddBifrostQL` now registers `ExactNumberInputsJsonConverter`, which keeps such a number as its own JSON token. `Float` and `Decimal` variables still accept it and round it as before. A host that builds its own `GraphQLSerializer` adds the converter to keep the fix.
- Tree-sync reads the existing rows under an update lock inside its write transaction, so a concurrent writer can no longer change the diff between load and write.
- Binary transport: Error frames carry a machine-readable `error_code` (protobuf field 13); the client requeues concurrency refusals by code. A stream no longer times out while its consumer still holds received chunks. Requests over 4 MiB are sent as chunks the server reassembles (up to 64 MiB); larger ones are refused before sending.
- edit-db: grouping reports truncation under any `max-query-rows`, including ceilings below 1001, and names the real group count.
- edit-db: a Boolean key, filter or field value other than true/false/0/1 is refused with a clear error instead of being read by truthiness.
- edit-db: a composite foreign key's header filter selects one parent row and filters on every FK column; the `cf` URL parameter adds a `_fk_tuple` form and still reads old links.
- edit-db and `@bifrostql/react`: grouping, sort, aggregates and number/percent formats read `Decimal` strings exactly.
- Local auth: a login, password-change or administration request whose body is not JSON (another content type, or an undecodable charset) answers 415 instead of 500.
- Local auth: the administration endpoints refuse a `userId` longer than 128 characters with 400 before acting; it could not fit the audit column, so the action ran and the audit write failed after it.
- Local auth: the email claim is the login column's stored value, not the caller's spelling of it under a case-insensitive collation.
- SQL Server: a tree sync's child read takes `WITH (UPDLOCK, HOLDLOCK)` instead of `WITH (UPDLOCK)`. The update lock covered only the children it read, and a concurrent child INSERT's foreign-key check takes a shared lock on the parent, which an update lock does not block, so a new child could land between the sync's diff and its commit. The key-range lock now holds it until the sync commits. The lock covers the range the read's plan scanned: an index seek on the foreign key locks that parent's key range, and a scan (no such index, or a small table) locks the whole child table, so every child insert on that table waits for the sync. PostgreSQL and MySQL are unchanged. A sync chosen as a deadlock victim (SQL Server 1205, PostgreSQL 40P01, MySQL 40001) reruns its whole transaction, up to three runs, then fails with the last deadlock.

### Changed — third review pass

- EAV `_meta` reads a whole page's attributes in one query per 500 parents instead of one per row (1000 rows: 752 → 172 ms on SQL Server, 1099 → 132 ms on Postgres). New public seam `IBatchComputedColumnProvider`.
- Nested collections two or more levels deep restrict to the parent page's rows instead of every child of the root page (about 8–13× faster on a 3-level fixture).
- Parsed table policy and computed-column config are memoized per table and invalidated on any metadata write (about 48 µs → 0.5 µs per lookup).
- `DbTable`, `ColumnDto` and `DbModel` copy a plain dictionary handed to `Metadata` in an initializer instead of wrapping it, so a later write through the caller's reference no longer reaches the object (it used to, without invalidating the memo above). Write through `.Metadata` instead.
- GraphQL gains a root field `_maxQueryRows: Int!`, the model's row ceiling (`max-query-rows`, default 10000). edit-db grouping reads it with the schema and sizes its window from it (`min(1000, ceiling - 1)` groups, plus one sentinel group) instead of sending a second aliased GROUP BY shifted by `offset: 1` to infer the ceiling, so a grouped read is one statement again.
- edit-db: nullable text fields have an explicit "Set NULL" control in the form and grid cell, so clearing a field saves `''`.

### Breaking — second review pass

- **`BigInt` is sent as a decimal string.** The scalar now writes every value as a string; input still accepts a number or a string. A JSON number past 2^53 rounds in every browser's `JSON.parse`, so a bigint key shown or sent back could name a different row. Clients that read `BigInt` fields as numbers must accept strings. `Decimal` now follows the same rule (third review pass). `@bifrostql/codegen` maps 64-bit proto integers to `string` to match.
- **SQL Server `numeric`, `money` and `smallmoney` map to `Decimal`** (were `String`). Clients sending string literals for these columns must send numbers.
- **`UseBifrostHttp3` binds `127.0.0.1` by default.** Set `BifrostHttp3Options.ListenAddress` (Host key `BifrostQL:Http3:ListenAddress`) to widen it.
- **NATS CDC publishes through JetStream** and waits for the ack. It needs a stream bound to `bifrostql.>`; without one the publish fails as transient.
- **Validation patterns** run on the linear-time regex engine, fully anchored, compiled once. Patterns with lookaround or backreferences are rejected as invalid.
- **Removed options:** LDAP `MaxOutstandingOperations` (it was never enforced); the unused logging options `EnableConsole`, `EnableFile`, `MinimumLevel`, `FilePath`.
- **Implementers:** `IWorkflowDataExecutor` gains `TransitionAsync` and cancellation tokens; `IWorkflowRunner.RunAsync` takes an optional token. `BifrostEngine`'s constructor drops its transformer and observer parameters, and `BifrostRequest.RequestServices` is required.
- **`_rawQuery` past `raw-sql-max-rows` fails** instead of returning a cut list. The field is a bare list with no place for a truncation flag.
- **`max-query-rows` below 2 is rejected at model load.** A ceiling of 1 made OData and gRPC `List` return empty pages with no continuation.
- **Refused instead of answered wrong:** relationship filters, `_agg` paths and many-to-many collections over a composite key (they joined on one column pair); `_agg` below a nested link; a query intent with two single links to the same table (the second overwrote the first); tables whose generated GraphQL names collide (`orders_aggregate` next to `orders`).
- **`DbSavedObjectStore`** creates `NVARCHAR(128)`/`VARCHAR(128)` key columns so it works on SQL Server and MySQL; ids over 128 characters are refused. Existing tables are not migrated. Saved objects are capped at 1000 per owner (507) and 512 KiB per PUT (413).
- **Continuation tokens** (gRPC, OData, S3, RESP, LDAP, feeds) issued before this release are invalid once: the identity fingerprint they bind changed.
- **`@bifrostql/react`** (experimental): the query cache key includes the endpoint; `buildGraphqlQuery` returns `{ query, variables }` and sends filters as a typed `$filter` variable; diff refuses a key change; `useBifrostSubscription` is marked unsupported.

### Security — second review pass

- **`_rawQuery` is read-only.** It runs in a transaction that is always rolled back: read-only on PostgreSQL and MySQL, `query_only` on SQLite. SQL Server also parses the text and accepts one batch with one `SELECT` and no `INTO`. The lexer follows each engine's quoting (`$tag$`, MySQL backslash escapes).
- **Four-eyes approval** compares one identity (the policy subject) on both sides; `user-audit-key` no longer changes who counts as the requester.
- **Deferred `undo`** is scoped to the caller's tenant; another tenant's change set answers not found. The approval queue shows a change only to its requester and the table's approvers.
- **Local login** is throttled per source IP and per account before the password is checked. Sessions end 8 hours after login, and role, tenant and deletion changes apply within a minute. Weak hashes are upgraded on login.
- **pgwire** cleartext password auth and **OData** Basic auth are rate-limited per source and per account (OData: `MaxBasicAuthAttemptsPerSource` / `MaxBasicAuthAttemptsPerAccount` 100, `BasicAuthAttemptWindow` 1 min, 429 over the cap). Every limiter stores account keys hashed.
- **`bifrost serve`** no longer sends any-origin CORS headers and accepts only loopback Host names.
- **`BifrostQL:DevIdentity`** refuses to start outside Development and ChatDemo.
- **gRPC** Get, List and Stream return only columns the caller may read. RESP and pgwire shape errors on a read-denied table answer exactly like the denial. `_dbSchema` hides a many-to-many bridge that names a hidden column. `@skip`/`@include` are honoured, so an excluded field is neither projected nor policy-checked.
- **`/_app-metadata`** with `RequireAuth` refuses a principal that projects to an empty identity, like `/_blob` and `/_saved-objects`. `/_blob` checks `MaxBlobBytes` before decoding base64; chat media is capped at `MaxMediaBytes` (16 MiB, 413).
- **Binary WebSocket:** grants resolve per message; the reassembly cap counts received bytes; a corrupt client chunk is not acked. Endpoint and connection faults return the same constant text as HTTP.
- **Prometheus** no longer shares scrape-cache entries between identities that differ only in a list claim. The `EngineMetrics` scrape marker can't be forged.
- **Desktop UI:** WordPress discovery errors no longer echo `wp config list` output, including `DB_PASSWORD`.
- Declared frame lengths (pgwire, LDAP, RESP) no longer pre-allocate before the bytes arrive; pgwire refuses `$N` above 32767.

### Fixed — second review pass

- **Writes:** post-commit observers and workflows fire only when a row changed, on single, batch and filtered updates. A client abort during a batch rolls back and surfaces as cancellation. In-transaction hooks and workflow runs get the request token; a workflow is cancelled on client disconnect.
- **Workflow `transition`** writes only the key and the state column, and only while the row still holds `from`; a concurrent change fails with `conflict`. Tables with computed or blind-index columns no longer fail every transition.
- **Encrypted columns:** declared validation rules run on the plaintext; the re-encryption sweep no longer overwrites a value written after it read the row.
- **Deferred changes:** timestamps read as UTC on every host time zone; the review queue works without tenants. A blank `tenant-context-key` fails fast in the outbox and deferred hooks.
- **Retention** skips and counts poison rows (`RowsFailed`, `SweepsFailed`) and drains its backlog in one pass (up to 10,000 rows). **TreeSync** honours client aborts.
- **Reads:** one link or `_agg` under two aliases returns each alias's own data; nested collections page with a primary-key tie-break; `_table` filters support `_eq: null`, share the table fields' operators and casts, and page by key.
- **SQL Server:** PIVOT over `bit` and other non-text columns; tables whose names need quoting (`report.v2`) load identity and computed flags. **SQLite:** schema PRAGMAs bind the table name.
- **Model:** links are named clear of columns; bad relationship keys are reported, not dropped; the metadata many-to-many reverse link works and two junctions between one pair both produce links. `policy-row-scope` and `ldap-base-dn` are validated with the runtime parse. Feed, LDAP, retention and chat timestamps share one date/time type list.
- **gRPC** delete reports the real affected-row count. **RESP** `RESET` re-arms the pre-auth deadline; an ambiguous bare name in `SCAN MATCH` is refused. **S3** ranged GETs fetch only the range and unranged GETs stream (`IStorageProvider.OpenReadRangeAsync`, default member).
- **Binary client:** a request over 4 MiB is refused before sending; a 1002 close no longer replays in a loop; requests past 16 per connection queue; `stream()` yields payload bytes only and acks on consume. The never-supported cross-reconnect resume is removed: after a reconnect, queries are re-sent, mutations are refused.
- **Desktop UI:** opening a SQLite file connects the server to it; Quick Start offers every schema the host serves; SQL batches keep `BEGIN…END` bodies and stop on error; bridge requests run concurrently and a timeout cancels the query on the host; vault SSH tunnels stop when their connect fails or is replaced; designer saved queries map DB names to GraphQL names, so a second schema's table is no longer queried by mistake.
- **edit-db:** grouping applies the grid's header and column filters, reads at most 1,000 groups and says when it cuts off; BigInt group keys sort numerically and BigInt columns can be summed; the "number" and "percent" formats show BigInt exactly. JSON column values past 2^53 keep their digits in the content panel and on save. The date filter takes each day boundary's own UTC offset (DST days), and date-only columns show their own day. The edit form saves NULL as NULL, and tabbing through a NULL cell stages nothing. Drill grids keep their own filters, and use the flat filter path only when the join references the parent's single-column key. Form navigation stays inside a subform's parent. Form and subform deletes ask for confirmation and show failures. An M2M pick attaches once. Composite foreign-key columns get no first-column-only dropdown. A failed FK preview shows an error, not "Record not found". Quick search keeps other URL state. The edit dialog no longer reuses a record cached with other columns.
- **edit-db CSV export** leaves a numeric literal (`-5`, `+12.50`) alone instead of prefixing an apostrophe.
- **`@bifrostql/react`:** BigInt columns sort and aggregate exactly; edits made during a save are kept; composite keys identify rows; URL page size is clamped to the configured options.
- Removed the unreachable stored-procedure and cross-database resolvers.

### Changed — second review pass

- pgwire flushes once per result and parses each statement once. LDAP resolves `member`/`memberOf` only for returned entries. The outbox drains a backlog without waiting, held events release in bounded set-based batches, and the mutation transformer chain stops at the first refusal (only its errors come back). The binary receive buffer is pooled. Chat connector tools are built once per model.

### Fixed — tables with the same name in two schemas

Several places looked a table up by its bare DB name, so a database with the same table name in two schemas crashed at load, bound to the wrong table, or could not address one of them.

- **Model load:** WordPress and Drupal detection, and the synthetic foreign keys they add, no longer throw "An item with the same key has already been added" for two sites in two schemas. Each schema's tables get their own metadata and links.
- **GraphQL names:** an emitted table name always wins over a `schema_name` alias of another table, and an alias two tables share resolves to neither. The schema that gets no alias is `schema-prefix-default`, not a hard-coded `dbo`.
- **Lookup-table enums:** enums are keyed by schema and table, so a same-named lookup table in a second schema no longer fails the endpoint or rewrites the other table's filters. A bare `enum-ref` resolves in the column's own schema first; if two other schemas both define it, schema build fails and asks you to qualify it as `schema.table`.
- **Name-based relationships:** a parent inferred from a column name is looked up in the child's schema first, and is not inferred when two other schemas both define it.
- **Nested links:** a link two levels below a role-named link (`orders { billing_address { countries } }`) resolves from the parent's table instead of failing with "A requested field does not name a queryable table". A link or `_agg` nested under a collection now reads its key from its own parent row; before, a parent past the first could get another parent's related record.
- **MCP:** `describe_table`, table resources and every data tool accept `schema.name`. A bare name two readable tables share is refused and the prompt lists the qualified names.
- **Feeds:** the route and a scoped token's allow-list entries resolve to a table the same way, and the scope check compares the resolved table, not the route text. A bare name two schemas share is a not-found.
- **Desktop UI:** Copy DDL and Edit-as-query send `schema.name`. The DDL bridge resolves DB names only; a GraphQL name is now a not-found.
- `EnumTableConfig.MetadataKey` moved to `MetadataKeys.Enum.Table` (the key is still `enum`). `IQueryField.ToSqlData` takes the parent's `IDbTable?` instead of the parent field.

### Fixed — every front door reports a read the row ceiling cut, instead of truncating it

`max-query-rows` clamps every LIMIT inside SQL generation. Adapters that paged or capped a read set `Limit = page + 1` themselves and compared the row count with their own page, so they never saw that clamp: under a ceiling at or below the page, the database returned the ceiling, the count never passed the page, and a cut answer read as complete. Each surface now takes its LIMIT, page and "more" test from one shared window that applies the same clamp the SQL does, and reports a cut in its own envelope. The page is at most one below the ceiling, so the probe row still fits; a surface with a fixed cap therefore refuses one row earlier than before at the defaults.

- **pgwire:** a `SELECT` with no `LIMIT` now returns up to the ceiling instead of 100 rows. A result the ceiling cuts fails with SQLSTATE `54000` and `result exceeds the server row limit; add a LIMIT clause`, on both the simple and extended protocols.
- **OData:** under a ceiling below `$top`, the page narrows and still carries a `@odata.nextLink`. `$top=0` no longer emits a nextLink that resumed at the same offset forever; `$top=0&$count=true` still counts. A `$expand` collection the ceiling cut is refused with the existing fan-out 400.
- **gRPC:** `List` mints a page token from a probe row instead of "the page came back full", so a ceiling no longer ends paging early or hands out a token to an empty page. A `Stream` cut by its page size or the ceiling sets the response trailer `bifrost-truncated: true`; a complete stream carries none.
- **RESP:** `MGET` and `EXISTS` with more keys for one table than the default window no longer answer nil / uncounted for the keys past row 100. A batch over the ceiling is refused: `ERR too many keys for one table: <n> requested, at most <ceiling> per command`. `SCAN` pages under a ceiling below `COUNT` instead of returning cursor `0` after the first page; a ceiling of 1 is refused.
- **LDAP:** under a ceiling below `SearchBatchSize`, a search no longer ends each family after one short batch (unpaged: partial result with `success`; paged: the empty last-page cookie). A ceiling of 1 is refused with `adminLimitExceeded`. `SearchBatchSize` now means rows consumed per round trip; each fetch reads one more.
- **S3:** a listing over the scan cap is refused instead of reporting `IsTruncated=false` on the first 10,000 keys. The effective cap is `min(MaxListMaterialize, max-query-rows - 1)`.
- **Prometheus:** grouped aggregates carried no LIMIT and were cut to 100 groups before the cardinality check, so a metric over its bound was emitted partially and never marked capped. The collector now probes one past the bound and caps the metric; the effective cap is `min(cap, max-query-rows - 1)`.
- **GraphQL `_agg`:** the per-row aggregate statement read the parent table under its filter but not its window, so `orders(limit: 100) { data { _agg(...) } }` grouped every matching order. It now reads the same paged window as the root select (filter, sort, offset, limit). Root aggregates gain the window's ORDER BY.
- **MCP:** `aggregate` and declarative query tools take their truncation flag from the same window.

### Fixed — SQLite BOOLEAN and BIT columns read as booleans

A SQLite column declared `BOOLEAN` or `BIT` stores 0/1 and the driver returns it as an integer. The schema advertises it as `Boolean`, and the stock scalar rejected the integer, so every read of such a column failed with `Unable to convert '1' value of type 'Int64' to the scalar type 'Boolean'`. The `Boolean` scalar now maps 0 and 1 to `false` and `true`. Any other integer still fails the field rather than being coerced.

### Changed — the binary transport copies less per frame

- A binary response used to be copied about four times on its way to the socket, and a received
  payload twice. `BifrostMessage.ToBytes` now sizes the frame first and writes into one array,
  wrapping the payload without copying it. `FromBytes` keeps the array the parser already made.
  Result JSON is serialized through a pooled buffer instead of a growing `MemoryStream`. Measured
  allocation per `ToBytes` of a 1,000-row result: 1,549 KB to 262 KB.
- The server now writes the payload as the last field of a frame. A payload of 16 KiB or more goes
  out as a second fragment of the same WebSocket message, after the other fields, so it is never
  copied into a frame-sized array. Chunked results are cut straight from those two parts instead of
  from a serialized copy of the whole result. Protobuf readers accept fields in any order, and both
  shipped decoders (.NET `BifrostMessage.FromBytes`, `@bifrostql/binary-client`) already did; a
  custom client that reads one `ReceiveAsync` as one message must loop until `EndOfMessage`.
- Transport bench allocation per end-to-end 10,000-row query (process-wide, client included): 62 MB
  to 30 MB (HTTP allocates 23 MB); 1,000 rows: 3.4 MB to 3.0 MB.

### Changed — edit-db formats grid cells from a per-column formatter

- edit-db built a new `Intl.NumberFormat` for every number and percent cell, called
  `Date.toLocaleString` for every `DateTime` grid cell, and re-resolved each column's display
  format and enum labels per cell. Each column now gets one compiled formatter (`columnFormatter`),
  cached on the column object, and the grid's cells call it. Output is unchanged. Measured median
  per cell over a 1,000-cell page (`EDITDB_PERF=1` timing test, jsdom): number 273 → 7.2 µs,
  percent 603 → 9.3 µs, datetime column 65 → 28 µs, `DateTime` grid cell 26 → 12.6 µs.

### Changed — the binary transport runs requests concurrently

- One `/bifrost-ws` connection served one request at a time: a slow query held up every request
  behind it, and a request sent while a chunked response was in transit was refused with "A
  chunked response is in transit". The connection now has one reader, which routes each
  `ChunkAck`/`ChunkNack` to the transfer its `request_id` names, and one serialized writer, so
  requests run concurrently and their frames interleave. A connection runs at most
  `BifrostBinaryMiddleware.MaxConcurrentRequestsPerConnection` (16) requests; one past that, or one
  reusing the `request_id` of a request still in flight, is refused with an `Error` frame. Each
  message now runs in its own DI scope instead of the upgrade request's, so a scoped service (a
  grant resolver and the `DbContext` it reads) is no longer shared across a connection's requests.
  A client `Close` lets requests still executing send their answers before the server closes.
- Breaking: `ChunkSender.SendChunkedAsync` is removed. `ChunkSender.StartTransfer` returns a
  `ChunkTransfer`, whose `RunAsync` sends the chunks and waits for the acks handed to it through
  `Acknowledge`; it never reads the socket.

### Fixed — unique violations recognized by driver code

- A database error whose text quoted a uniqueness phrase was reported as `CONFLICT`. Drivers quote
  the caller's value in other errors (PostgreSQL 22P02, MySQL 1366, SQL Server 2628), so a value
  reading "duplicate key" turned an invalid-value or truncation error into a conflict, and the
  operation-id claim treated any such error as a lost claim. `BifrostExecutionError.IsUniqueViolation`
  now reads the driver's code: PostgreSQL `23505`, MySQL error 1062, SQL Server 2627/2601, SQLite
  extended code 2067/1555. An exception that is not a `DbException` is never a unique violation.
- A workflow step was reported as `conflict` when its error text contained BifrostQL's own conflict
  message, so a value quoting that message failed its step as a conflict. The runner now reads the
  `CONFLICT` error code. `IBifrostWorkflowExecutor` errors keep their joined message and now carry
  the GraphQL error (the conflict, when there is one) as `InnerException`.

### Security

- A caller whose roles included `admin` bypassed every policy grant, row scope, column deny and
  state-machine role check, and saw encrypted columns in plaintext, whatever the model said:
  the role was hard-coded at every seam. An identity provider issues `admin` for its own
  administrators, so any such login was a BifrostQL superuser. Constructor arguments on the
  policy transformers changed only the two seams that read them, and the documented escape hatch
  (registering them with a role nobody holds) left the rest open. No role bypasses policy now
  unless the model names one in `:root { policy-admin-role: <role> }`, which the load stamps onto
  every table so every seam reads the one declaration; a table declaring a different value fails
  model load. The state-transition audit row passes policy as the engine, through an in-process
  marker no request can supply. Breaking: `MetadataKeys.Policy.DefaultAdminRole` is removed;
  `PolicyEvaluator`, the policy and state-machine transformers and the row-capability and
  transitions providers lose their `adminRole` constructor parameter; `PolicyEvaluator.IsAdmin`
  takes the table policy (or a role) and `HoldsAnyGrant` the admin role;
  `StateMachineRoleGate.CanUseTransition` takes the admin role. A model that relied on `admin`
  adds `:root { policy-admin-role: admin }`.

### Added

- Operation ids. A table with `operation-id: optional` records an `insert`, `update`, `upsert`
  or `delete` that carries `_operationId` or an `Idempotency-Key` header: tenant, caller, id,
  table, verb, target key, input hash and result go into the hidden store named by
  `:root { operation-id-store: <table> }`, on the write's own transaction. A refused write
  leaves no record; a write without an id runs as before. An id on `sync`, `delta` or
  `updateWhere` is refused with `OPERATION_ID_UNSUPPORTED`. Model load checks the
  store exists, is `visibility: hidden`, carries every column and has a primary key or unique
  index over exactly `(tenant, caller, operation_id)`. See the mutations guide.
- Operation-id replay. A retry with the same id and the same request answers with the
  recorded result, generated key included, and runs no SQL write, transformer or hook. The
  retry still passes the table's policy for its verb, checked against the column names the
  policy declares, so a caller who lost the grant gets `ACCESS_DENIED`; an `upsert` retry must
  pass both the create and the update check.
- Operation ids on `_batch` and `save`. One id covers the whole batch or saved tree: the
  actions or nodes and the record commit in one transaction, so a failed batch leaves no record,
  and a retry answers the recorded result without a second write. A batch with an id runs row
  by row, never on the bulk path. A `save` whose tree reaches an `approval` table is refused with
  `OPERATION_ID_UNSUPPORTED`.
- Concurrent operation ids. Two requests with the same id at the same time commit one effect:
  the second waits for the first to commit and answers as a retry would (the recorded result,
  or `OPERATION_ID_REUSED` for a different request) instead of a `CONFLICT` on the store.
- `OPERATION_ID_REUSED`. A known id sent with a different table, verb, target key or arguments
  is refused with this code and writes nothing, so a client can tell a reused id from a
  `CONFLICT` on its own data.
- `operation-id: required`. A table with this mode records a write that carries an id and
  refuses every write without one with `OPERATION_ID_REQUIRED`, writing nothing. The check runs
  on every write path, so `sync`, `delta`, `updateWhere`, file, custom-operation, chat plan and
  protocol adapter writes cannot write the table. Model load
  refuses `required` beside `retain`, `ttl`, `deferrable`, an `encrypt` column or a chat table,
  whose engines write without an id, and refuses `operation-id` on a hidden table.
- Operation ids need a caller with a user id. A write that carries an id from a caller without
  one is refused with `OPERATION_ID_ANONYMOUS` and writes nothing: such callers would share one
  id space, so one could be answered with another's recorded result.
- Operation-id store retention. A `ttl` on the store (`ttl: 30d after created_at`) bounds it:
  the retention purge deletes older records, and a retry of a purged id runs as a fresh write.
  Without a `ttl` the store keeps every record.

### Changed

- `HistoryErasure.BuildTrailPurgeSql` now takes the history table and the `entity` /
  `entity_id` values, so each comparison can follow the trail column's type. Callers outside
  BifrostQL pass the resolved history `IDbTable` and the two values they bind.
- The chat module uses the Anthropic C# SDK 13, which speaks Claude API version `2026-10-21`
  and sends the API key as `Authorization: Bearer` instead of `X-Api-Key`. A `Chat:BaseUrl`
  gateway or proxy that reads `X-Api-Key` must read `Authorization` instead. `BifrostQL.Core`
  now depends on `Anthropic` 13.x (Apache-2.0; 12.x was MIT), so a host that references
  `Anthropic` 12 directly must move to 13.

### Fixed

- On MySQL, three or more requests racing one operation id whose first attempt rolled back could
  answer one of them with `DATABASE_ERROR`: the two waiting claims deadlocked (error 1213). The
  claim the database rolls back now runs once more and answers from the recorded result.
  The victim is recognized by its driver code (SqlState `40001`/`40P01`, SQL Server error 1205),
  never by its text, so an unrelated error that mentions a deadlock is not retried.
- gRPC answered a write refused for its operation id with `INTERNAL`, a status clients retry.
  A write to an `operation-id: required` table now gets `FAILED_PRECONDITION` with
  `OPERATION_ID_REQUIRED: this write requires an operation id.`; `OPERATION_ID_REUSED` maps to
  `ALREADY_EXISTS`. The text is fixed per code and names no table.
- RESP and MCP answered the same refusal with `ERR internal error` and `execution_error`. RESP
  now replies `-OPERATION_ID_REQUIRED this write requires an operation id.` and MCP
  `OPERATION_ID_REQUIRED: this write requires an operation id.`; the other `OPERATION_ID_*`
  codes are named the same way.
- The binary WebSocket transport (`/bifrost-ws`) answered the same refusal with the bare GraphQL
  message, `This write requires an operation id.`, dropping the code the HTTP wire carries in
  `extensions.code`. It now sends `OPERATION_ID_REQUIRED: this write requires an operation id.`,
  and the other `OPERATION_ID_*` codes the same way; every other error keeps its GraphQL message.
- A `visibility: hidden` table's `retain` or `ttl` was not checked at model load, although the
  purge sweeps hidden tables. An invalid one (bad duration, missing or non-timestamp anchor)
  loaded and the purge skipped the table with an error on every pass. Model load now refuses it,
  as it does for an exposed table.
- A `computed-expr` column read through a relationship wrote its column references unqualified,
  so a many-to-many read whose junction shares a column name with the target (a surrogate `id`)
  failed with an ambiguous-column error, and any join could bind the name to the wrong table.
  Expression columns now qualify every column with the joined table's alias, as plain and
  `computed` columns already did. Breaking for third-party dialects: `ISqlDialect.LowerExpression`
  gains an optional `tableAlias`, and the `SqlDialectBase` hooks `LowerDateAdd`, `LowerDateDiff`,
  `LowerDatePart` and `LowerJsonGet` now take `(node, Func<SqlExpr, string> lowerOperand)` instead
  of `(node, IDbTable, SqlParameterCollection)`. Lower each operand with `lowerOperand(node.X)`.

- On PostgreSQL a write refused by an exclusion constraint (SQLSTATE `23P01`) or a foreign key
  (`23503`) answered `DATABASE_ERROR`, and one refused by a unique constraint (`23505`) answered
  `CONFLICT`, none of them naming the constraint, so a client could not say which rule the write
  broke. Exclusion violations now answer `EXCLUSION_VIOLATION` and foreign-key violations
  `FOREIGN_KEY_VIOLATION`, each with a constant message, and all three carry the constraint's name
  in `extensions.constraint` (`BifrostExecutionError.ConstraintName`). The statement and the values
  stay off the wire. SQL Server, SQLite and MySQL report no such SQLSTATE and are unchanged.
- A before-commit or in-transaction mutation hook was called for every table's writes on the per-row
  path, whatever its `AppliesTo` said, while the bulk-batch and filtered-update paths skipped it for
  the same table. The composites now call a hook only for a table its `AppliesTo` accepts, so both
  paths agree and a hook no longer needs to repeat the table check in its body. A hook that
  overrides `AppliesTo` to refuse a table its body still acts on stops running for that table;
  widen its `AppliesTo` to the tables it acts on.
- A retention erasure of a history-tracked row failed on PostgreSQL when the trail used the
  documented `JSONB` `entity_id` column: the trail purge compared it to a text parameter and
  PostgreSQL has no `jsonb = text` operator, so the purge rolled back and no tracked row could
  expire. The purge now compares each trail column in its own type.

- Retention deleted a row that changed between the expiry read and the delete: a session
  refreshed in that window was still expired, and a soft-deleted row restored in it was still
  hard-purged. Each delete now matches only while the anchor holds the value the read saw.
- SQL Server: a `DateTime` value was bound as `datetime`, which SqlClient rounds to 1/300 s.
  Since compatibility level 130 that rounded value no longer equals a `datetime2` column's, so an
  `_eq` filter or a key that includes a `datetime2` column matched no row, and a write stored the
  value rounded (`.1234567` became `.1233333`). Values now bind as `datetime2`. A comparison
  against a `datetime` or `smalldatetime` column casts the parameter to that type, so it still
  matches the value a client spells.
- A server operation whose writes touched two or more `undo-window` tables opened one deferred
  change set per write, so a reviewer could approve or undo half of an all-or-nothing operation.
  Every write in an operation now shares one change set.
- `HistoryErasure.Marker` was a public static field, so any `IMutationIntentExecutor` caller could
  place it in an intent's `UserContext` and have an authorized delete erase the row's whole
  change-history trail. It is now internal, like the other engine-only capabilities. Breaking for
  out-of-tree code that read it; there is no public replacement by design — erasure runs only from
  the retention engine.
- The tenant foreign-key check treated a foreign-key column left out of an insert as `NULL`. When
  the column has a database default, the database writes that default, so `account_id DEFAULT 2`
  let a tenant-1 insert reference tenant 2's account. An insert that leaves out a defaulted or
  computed foreign-key column is now refused with `ACCESS_DENIED` unless another column of the same
  key is `NULL`; send the value explicitly.
- An insert that supplies no columns (`insert: {}`, valid since default-aware inserts made every
  column of such a table optional) rendered `INSERT INTO t() VALUES()` and failed with
  `DATABASE_ERROR` on SQL Server, PostgreSQL and SQLite; a `_batch` insert of `{}` was silently
  skipped. Both now insert a row from the columns' defaults (`DEFAULT VALUES`, or `() VALUES()` on
  MySQL). A batch holding such an insert uses the per-row path. `ISqlDialect` gains
  `EmptyInsertValues`, with a default implementation.
- A mutation operation whose own code threw an ordinary exception (a `FormatException` from bad
  input) was reported as `DATABASE_ERROR`. It now fails with `OPERATION_FAILED`
  (`BifrostOperationContext.OperationFailedCode`) and a constant message, with the exception kept
  as the inner exception. A statement that failed earlier in the operation still names the error.
- A table whose `history-writer` names no registered writer refused each write with a message that
  held the schema-qualified table and every registered writer name. The client now gets a constant
  message ("The table's history writer is not registered, so the change was refused."), and the
  detail goes to the server log at Debug level through `BifrostErrorSink`.
- `transition-not-by` accepted an author column the client could write, so an author could store
  someone else's name and then approve their own row. It also compared the actor and the author
  case-sensitively, so a uuid read back in lowercase did not match an uppercase IdP subject. The
  named column must now declare `populate: created-by`, or model load fails (breaking for a model
  that named any other column). The comparison ignores case, and two uuids compare as values.
- On a host with more than one endpoint, `approve`, `undo` and the deferred review queue's reject
  failed with "Multiple BifrostQL endpoints are registered", because their replay intent named no
  endpoint; the change stayed pending. The replay also named its table by bare `DbName`, which is
  ambiguous when another schema holds the same name. Each endpoint's inputs now carry its own path,
  and the replay names that endpoint and the schema-qualified table. `ApprovalDecisionService`,
  `DeferredUndoEngine` and `DeferredReviewQueue` gain an optional `endpoint` constructor argument
  (source-compatible; recompile callers), and `IBifrostContext` gains `Endpoint`, which defaults to
  `null`.
- The pgwire, RESP and LDAP auth-attempt limiters stopped counting new keys once their tracking map
  held 20,000 live counters, so a peer that first filled the map from many addresses could then
  guess a fresh account's password without limit. A source or account the full map cannot track now
  counts against one shared window for its axis, under the same cap. During such a flood, new
  callers share that budget and may be refused; already-tracked sources and accounts are unaffected.

## 0.4.28 — 2026-11-09 (least-privilege logins and operations)

Tag `v0.4.28` · NuGet `0.4.740` · npm `@bifrostql/react` and `@bifrostql/types` `0.4.0`

### Added

- `BifrostOperationContext.LockRowAsync(table, key)` locks a row until the operation's
  transaction ends, so concurrent operations that read to decide what to write run one after
  another. It stays inside the caller's `tenant-filter` tenant, so a row of another tenant raises
  the same `LOCK_ROW_NOT_FOUND` as a missing one. On MySQL and SQL Server the attempt waits while
  that tenant holds the row, so the delay can show the row exists. On MySQL a caught
  `LOCK_ROW_NOT_FOUND` also leaves locks that hold up other writers and inserts until the operation
  ends. Read policy does not apply and the lock grants nothing. A dialect with no row lock (SQLite)
  is refused with `ROW_LOCK_UNSUPPORTED` rather than running unserialized.
- `BifrostOperationContext.QueryAsync` takes `sort` (`<column>_asc` / `<column>_desc`, as a
  generated field does), and `where` can test `BifrostOperationContext.NotNull` or
  `BifrostOperationContext.LessThan(value)`. A `null` value is now documented as IS NULL. See "Reading rows" and "Serializing on a row" in the Server Operations
  guide.
- `@bifrostql/react` rejects with `BifrostGraphQLError`, which keeps the server's
  `extensions.code` as `code` and the whole list as `errors`, so a client can tell a conflict from
  a denial without matching message text. `BatchError` gains `code`.

### Changed

- **Recompile operations.** `BifrostOperationContext.QueryAsync` gained an optional `sort`
  parameter. That keeps source compatible, but the method's binary signature changed, so an
  operation assembly compiled against an earlier BifrostQL fails with `MissingMethodException`
  until it is rebuilt.
- A database error inside a mutation operation now ends the operation on every dialect, even if the
  operation catches it, and so does a write the policy or the validator refuses. The operation's
  transaction rolls back, the client gets an error carrying the first failure's code, and no observer fires. On
  PostgreSQL a caught read failure used to return success while COMMIT silently rolled the writes
  back. A refusal that comes before any statement runs does not end it and may still be caught:
  `LOCK_ROW_NOT_FOUND`, `PARTIAL_PRIMARY_KEY`, a read of a denied or unknown column, `LessThan(null)`,
  and a write to an approval-gated or unknown table.
- A value the validator refuses because of its column's type now has the code `INVALID_VALUE`: text
  it cannot read as a number, date or time (`"2.4"` for an integer), a typed decimal with a fraction
  on an integer column, a number outside the integer type's range, too many digits before the decimal
  point, a date outside the type's storable range, and a binary value longer than the column. A
  refusal that also breaks a declared rule keeps no code, as before.
- The set-based batch fast path merges only adjacent rows with the same verb, columns and filter,
  and applies each run in document order. It used to group a verb's rows wherever they sat in the
  document, so `[insert x, delete y, insert y]` ran both inserts first and failed with `CONFLICT`
  when the later insert reused a key the delete freed. Batches of one verb and one column set stay
  one statement. A batch of more than 8 runs now takes the per-row loop, which includes a batch that
  alternates verbs or an optional column on every row: those were set-based, in the wrong order, and
  10,000 of them now take about as long as the per-row path. See "How the fast path keeps document
  order" in the bulk batch performance reference, which also names where the two paths still differ.

- `@bifrostql/react` decides whether a GraphQL error is an auth failure by its `extensions.code`
  when it has one: only `UNAUTHENTICATED` and `UNAUTHORIZED` take the session flow. A coded refusal
  whose message says "unauthorized" used to log the user out. An operation that relied on that
  wording must set `ErrorCode = "UNAUTHENTICATED"`. An error with no code is read as before.

- A database error for a value its column cannot read (SQLSTATE `22P02`, `22007`, `22008`, `22003`)
  now has the code `INVALID_VALUE` instead of `DATABASE_ERROR`, with a generic message. Code that
  matched `DATABASE_ERROR` for these needs the new word. An out-of-range key sent as text on a
  PostgreSQL integer column now fails this way where it used to match no row.

### Fixed

- On PostgreSQL, a `uuid` key sent as text failed with `uuid = text` on generated updates, deletes
  and upserts, and on `UpdateAsync`, `DeleteAsync` and `LockRowAsync`. GraphQL can only send a uuid
  as a string, so this blocked every uuid-keyed table. A comparison now casts a value that binds as
  text to the column's type. Any other value binds bare and compares by the database's own rules, so
  `1.5` on an integer key matches no row on a delete or a read, and answers `LOCK_ROW_NOT_FOUND` on a
  lock. On an update the validator refuses it first with `INVALID_VALUE`, which ends a mutation
  operation. The text `"2.4"` fails with `INVALID_VALUE` on all four. The one exception to binding
  bare is a double or decimal on a `real` column, which is narrowed so it can find the value the
  column reads back. A value past `real`'s precision narrows onto another row: 16777217 finds the row
  holding 16777216, and an update or delete changes that row. A decimal or double on an integer key
  compares as that type, so PostgreSQL scans the whole table rather than using the key's index. A
  long, double or decimal on `money`, an int on a `boolean` and a bool on an integer column have no
  comparison and fail with `DATABASE_ERROR`. The cast covers the types `PostgresDialect.NeedsParameterCast` lists: a
  text key on an enum or `bit` column still fails with `operator does not exist`, and a `citext` key
  stays bare, so a lookup in another case finds no row. Batches with uuid text also lost the fast
  path without saying so, because binary COPY refuses a string for a uuid column; canonical text now
  stays on it.
- Two spellings PostgreSQL reads as one uuid (case, hyphens, braces) are now one key in a batch, on
  both paths. Compared as text they were two rows, so the fast path let the database pick a winner,
  the count read 2, and `batch-duplicate-policy: reject` never fired. A SQL Server `uniqueidentifier`
  is treated the same way, and that includes a hyphenless spelling SQL Server itself refuses, so a
  batch can collapse it before the database would have said so. SQLite keeps a column declared `UUID`
  as text and MySQL has no uuid type, so each spelling stays its own key there. A whitespace-wrapped
  uuid now fails with `INVALID_VALUE` on both paths; the fast path used to write it.
- A deferred undo on a PostgreSQL uuid-keyed table that was interrupted after its inverse committed
  failed with `uuid = text` on every retry and never left `undoing`.
- A PostgreSQL login that does not own the schema saw no primary, foreign or unique keys, because
  `information_schema.constraint_column_usage` only shows the owner. Updates through such a login
  found no key and changed nothing or failed with "has no primary key columns". Keys now come from
  `pg_constraint`, and composite keys keep their declared order. For an owner, the one visible
  change is that same-named constraints on different tables no longer pick up each other's columns.

## 0.4.27 — 2026-11-02 (history writer plugins)

Tag `v0.4.27` · NuGet `0.4.731`

### Added

- History writer plugins. `history-writer` (model or table level) picks the `IHistoryWriter`
  that stores each change `HistoryMutationHook` records. The default, `table`, is the
  existing `history-table` writer, now `HistoryTableWriter`. A host registers its own writer
  as an `IHistoryWriter` singleton to write an application-owned audit table in the change's
  transaction. Before, an app with an audit table of its own could not use the history
  module at all, because the target had to match the fixed `history-table` contract. A table
  on a plugin writer needs no `history-table` and gets no `<table>History` read field. See
  "Writing to your own audit table" in the Change History guide.

## 0.4.26 — 2026-11-02 (packaging)

Tag `v0.4.26` · NuGet `0.4.729`

### Added

- `BifrostQL.Tool` (the `bifrost` CLI) is published to nuget.org with every release, so
  `dotnet tool install -g BifrostQL.Tool` works. It was packable but never pushed.

### Fixed

- CLI examples in the README and docs used `--connection`; the tool only accepts
  `--connection-string`.
- The desktop app guide no longer tells users to `dotnet tool install -g BifrostQL.UI`; the
  desktop app is not a dotnet tool. It now documents building from source and the Windows
  installer script.

## 0.4.25 — 2026-11-01 (server-secured operations, approval hardening)

Tag `v0.4.25` · NuGet `0.4.727`. Made in `v0.4.24`, whose publish failed.

### Added

- Server operations: `IBifrostOperation` + `AddOperation<T>()` add application-defined root
  query and mutation fields to `/graphql`. Exposure and grants come from
  `:root { operations: name[grant,list] }`, the tenant rule from `operations-tenant`. Data access
  through `BifrostOperationContext` always acts as the caller, and a mutation operation's reads
  and writes share one transaction. See the Server Operations guide.
- `transition-not-by: from->to:column` on a state machine refuses a transition to the caller
  whose audit actor equals the row's author column (the "approver is not the author" rule).
- `UseBifrostQL(BifrostAuthGateScope.BifrostRoutes)` gates only the GraphQL endpoint and
  playground. The parameterless `UseBifrostQL()` still gates every route after it.

### Fixed

- GraphQL errors carry `BifrostExecutionError.ErrorCode` as `extensions.code` (`ACCESS_DENIED`,
  `PENDING_APPROVAL`, `CONFLICT`, …) instead of always `BIFROST_EXECUTION_ERROR`.
- Any `storage`/file metadata no longer breaks the schema: the `Upload` scalar is defined (a
  base64 string in JSON requests; multipart is still unsupported).
- With Bifrost auth enabled, a host's own default scheme (for example
  `AddAuthentication(JwtBearerDefaults.AuthenticationScheme)`) is kept in either registration
  order; previously a valid bearer token got 401.
- An update drops client-supplied `created-on`/`created-by` values.
- Docs, README and the sample host config no longer use the never-supported `update: none` key.

### Security

Maker-checker approval (`approval: enabled`). See the repository's security advisory.

- `approve` and `reject` decide a pending change only for a caller in the change's tenant; a
  change in another tenant answers exactly like an id that does not exist.
- `pending_changes` is read-only to every API (GraphQL, batch, sync, filtered update, file
  mutations, protocol adapters, MCP) once a table is approval-gated. `reject` and `ExpireAsync`
  record their own transition, so a store declared `policy-actions: read` keeps working.
- Every read of `pending_changes` is scoped to the caller's tenant (a caller with no tenant claim
  sees only changes queued without one).
- An approved replay stamps the requester, not the approver, into `created-by`/`updated-by`/
  `deleted-by` and the change-history actor. The approver is recorded on `pending_changes.approver`.

Upgrading: follow the advisory's guidance on reviewing existing `pending_changes` rows.

## 0.4.23 — 2026-10-19 (retention covers hidden tables and every endpoint)

Tag `v0.4.23` · NuGet `0.4.711`

### Fixed

- The retention purge now sweeps `visibility: hidden` tables. `DbModel` dropped
  hidden tables from `Tables`, and the purge only walked `Tables`, so a hidden
  table's `ttl`/`retain` never ran: `public.sessions { visibility: hidden;
  ttl: 1d after expires_at }` kept expired sessions forever. Hidden tables now
  sit in `IDbModel.HiddenTables`. Query and mutation intents reach them only
  when they carry `HiddenTableAccess`, which only Core can mint, so hidden
  tables stay off GraphQL, REST, MCP and every protocol adapter.
- The purge covers every endpoint, not just the first one. It ran
  `PurgeOnceAsync` on the first registered endpoint with no endpoint path,
  which the intent executors refuse once two endpoints exist. Each pass now
  sweeps each physical table (connection data source + database + schema +
  table) at most once across all endpoints (`PurgeEndpointsOnceAsync`). When
  endpoints that declare retention for a table disagree on windows, anchors,
  tenant column, soft-delete column or hard-delete role, the table is skipped
  and an error logged (fail-closed). Neither window wins. Purge deletes now
  name the table schema-qualified.

## 0.4.22 — 2026-10-17 (write-path transactions, mutation input requiredness)

Tag `v0.4.22` · NuGet `0.4.709`. Made in `v0.4.21`, whose publish failed.

### Added

- `MutationTransformContext` carries the write's `Connection`, `Transaction`,
  `Dialect` and `CancellationToken`. Every transformer chain on a write path
  (single-row insert/update/delete/upsert, per-row batch, `updateWhere`,
  tree-sync) now runs inside the write's transaction — insert, delete and
  `updateWhere` previously ran their chain before the transaction opened — so
  a host guard reads state that commits with the write instead of opening its
  own connection. `Transaction` is null on tree-sync (SQL-level `BEGIN`), and
  the bulk set-based batch fast path still transforms before its transaction
  exists (`Connection` null).
- `MutationTransformContext.LoadRowForUpdateAsync(table, columns, keyColumns)`
  reads one row in the write's transaction under the dialect's update lock.
- `IMutationTransformer.RequiresWriteTransaction(table)` (default `false`): a
  transformer that reads through the connection declares it per table, and
  that table stays off the bulk batch fast path.

### Changed

- Update input types are partial: only the primary key is required. An UPDATE
  sets only the columns supplied, so `orders(update: { id: 3, status: "paid" })`
  now passes validation on a table with other NOT NULL columns (it previously
  failed with "field … of required type … was not provided").
- Insert input requiredness honours column defaults: a field is required only
  when the column is NOT NULL, has no default, and is neither identity nor
  computed. Schema readers now report `ColumnDto.HasDefault` on all four
  dialects (SQL Server `COLUMN_DEFAULT` or `rowversion`; Postgres
  `column_default` or identity; MySQL `COLUMN_DEFAULT`, `auto_increment` or
  `DEFAULT_GENERATED`; SQLite `dflt_value`). Upsert keeps its key required and
  applies the insert rule to the other fields.
- Computed / generated columns are now excluded from write input types on all
  four dialects. Previously only SQLite reported `IsComputed` (7286a09c); SQL
  Server (`COLUMNPROPERTY … 'IsComputed'`), Postgres (`is_generated = 'ALWAYS'`)
  and MySQL (`generation_expression`) now do too, so those columns also leave
  the insert/update/upsert inputs and are read-only in `_dbSchema`.
- Computed columns are never write inputs. A host must not rely on a computed
  column being a required (or present) input as a write-deny mechanism; use
  `policy-write-deny`, which the policy transformer enforces by refusing
  write-denied keys on every write path.
- An update that supplies only the primary key is now refused with
  `NO_UPDATE_COLUMNS` ("An update must set at least one non-key column.")
  instead of returning `0` with no statement run. Partial update inputs made
  `update: { id: 3 }` pass validation, so a caller that forgot its fields saw
  the same answer as "row not found". Applies to single-row update, `_batch`
  (per-row and bulk paths, the whole batch rolls back) and
  `IMutationIntentExecutor`; decided on the caller's own fields, not on
  columns a transformer stamps. A key-only upsert of an existing row stays a
  no-op returning `0`. **Behaviour change** for callers that relied on the
  silent `0`.

### Fixed

- State-machine transitions are race-free. The current-state read now takes
  the dialect's update lock, and the `UPDATE` re-checks the state it was
  validated from (`state = <loaded state>`); if the row moved between read and
  write the update fails with `CONFLICT` and rolls back instead of silently
  applying a transition nobody validated. Behaviour change: a concurrent
  transition that used to "win" by overwriting now surfaces `CONFLICT` (code
  `CONFLICT`, the existing concurrency-conflict message).
- Security: a write can no longer point a foreign key at another tenant's
  row. `TenantMutationTransformer` pinned a row's own tenant column but never
  checked what it referenced, so a tenant-1 caller could insert or update a
  row whose FK named tenant 2's parent. The new auto-registered
  `TenantForeignKeyMutationTransformer` checks, inside the write transaction
  and under the dialect's update lock, that every database FK whose parent
  declares `tenant-filter` names an existing parent in the caller's tenant
  (all columns of a composite FK; NULL FKs and untenanted shared parents are
  skipped; no admin bypass). Covers single-row insert/update/upsert, batch,
  tree-sync and `updateWhere`; tables with such an FK leave the bulk batch
  fast path. Refusal is `ACCESS_DENIED` with one constant message, "A
  referenced row is not available.", for a missing and a foreign parent alike.
  **Behaviour change:** cross-tenant FK writes that used to succeed are now
  refused, and an update that sets only part of a composite tenant-scoped FK
  is refused. Existing rows are not re-validated.
- A transformer that throws a non-`BifrostExecutionError` exception on insert,
  delete or `updateWhere` now surfaces as the sanitized `DATABASE_ERROR`, as it
  already did on update, because the chain runs inside the transaction.
- Build: `BifrostQL.SqlServer` pins `System.Security.Cryptography.Pkcs` per
  TFM (8.0.2 / 9.0.21 / 10.0.13) and moves to `Microsoft.Data.SqlClient`
  7.0.2; the Pkcs versions SqlClient pulls fall inside CVE-2026-84008 and
  CVE-2026-70162 and failed the NuGet audit. The `dotnet new bifrost`
  template carries the same SqlClient and Pkcs pins, so a scaffolded SQL
  Server project restores clean.
- Model load kept column length, precision and scale. The per-build column
  clone in `DbModelLoader.BuildModel` (every `LoadAsync`, every per-profile
  build) dropped `CharacterMaxLength`, `NumericPrecision` and `NumericScale`,
  so in production schema-derived validation never refused an over-length
  string or an out-of-precision decimal, and `_dbSchema` advertised no length.
  The clone and `ColumnDto.WithGraphQlName` now share one structural copy, so a
  column property added later is carried by both.
- The implied `required` form/meta hint (`ValidationRules.RequiredImplied`,
  surfaced as `required` in `_dbSchema` validation rules) no longer marks a NOT
  NULL column that has a database default; it now agrees with the insert input
  type. Both read one predicate, `ColumnDto.RequiresInsertValue` (NOT NULL, no
  default, not identity, not computed).
- The SQL Server schema reader reports an `IDENTITY` column as having a default, as the
  PostgreSQL and MySQL readers already did (`INFORMATION_SCHEMA.COLUMNS.COLUMN_DEFAULT` is
  `NULL` for identity). Insert requiredness was already right through `IsIdentity`; only
  `ColumnDto.HasDefault` was wrong. Added in `v0.4.22`.

## 0.4.20 — 2026-09-21 (edit-db host options)

Tag `v0.4.20` · NuGet `0.4.688`. Reconstructed from the commit history.

### Added

- edit-db: the host chooses which column a grid's quick search starts on, and the sort each
  grid opens with.

### Fixed

- edit-db: select menus open beneath their trigger.

## 0.4.19 — 2026-09-17 (authorization epic)

Tag `v0.4.19` · NuGet `0.4.685`. Made in `v0.4.18`, whose publish failed.

### Added

- `bifrost-codegen --grants <response.json>` (alongside `--proto-file` or `--endpoint`) emits the policy grant catalogue as a typed `Grant` union and `GRANTS` constant in `grants.ts` beside the message files, re-exported from the generated barrel so `@bifrostql/types` consumers get it.

- Packages: `usePolicy` in `@bifrostql/react` and `@bifrostql/app-shell` reads the server's `_grants` and `_dbSchema` projection, cached per session identity; `ProtectedRoute` gates on `requiredGrants` and `FieldControl` on the column's `writable` flag.
- Packages: `BifrostTable` and `useBifrostTable` derive editing from the caller's `_dbSchema` projection. `editable` defaults to `'auto'` (edits iff `allowedActions` includes `update` and a write handler is wired; explicit `true` still requires `onRowUpdate`, `false` wins), a column takes an editor only when projected `writable`, a `readable: false` column renders `—` rather than empty, and a row's `_can { update delete }` overrides the table-level answer for inline editing and for row actions that declare a `permission`. The projection is fetched once per `identity` and shared with `usePolicy`; a projection failure leaves the table read-only with the error surfaced. New hook surface: `policy`, `rowCan`, `isColumnMasked`, `identity`.
- Scoped `IPolicyGate` for custom endpoints to reuse GraphQL table and column policy decisions.
- Per-row `_can { update delete }` capabilities for row-scoped and self-deny tables.
- `policy-row-scope-exempt` grants for tenant-filtered row-scope bypass.
- Column-level `writable-values` literal allow-lists for mutation policy.
- `policy-self-deny` to prevent callers, including administrators, changing
  protected columns on their own row.
- HostedSpa sample: the membership-manager guards (closed baseline, role-backed
  grants, officer-only deletion, finance-only money writes, masked reads, own-row
  scope with officer exemption, constrained status, self-protected role) are
  metadata lines in `appsettings.json`, with `AddBifrostGrantResolver` resolving
  roles to permissions (the seeded admin to every permission the catalogue names,
  so `_grants` matches what the admin bypass already allows); the sidecar workflow
  endpoints ask the scoped `IPolicyGate`
  before their first write. The authorization guide's guards-to-metadata table
  quotes the sample's lines and `HostedSpaPolicyTests` holds the two in step.

### Fixed

- `writable-values`: a supplied value that cannot be coerced to the column type
  is refused with the generic column-write `ACCESS_DENIED` message instead of the
  tenant-context wording, and a non-coercible literal now fails model load
  naming the key, column and literal.
- History before/after images now apply tracked-table read policies, preventing
  denied and masked values from bypassing authorization in the trail.
- Read-deny now takes precedence over `read-requires`; schema projections retain
  masked columns and omit refused columns, and contradictory metadata fails load.
- Approved mutations keep permission-only policy grants when they replay.

### Removed

- The unused `schema-permissions` metadata key; it was parsed but never enforced, creating a silent fail-open permission declaration.

### Changed — `_dbSchema` is caller-projected; raw metadata is admin-only (BREAKING, S8)

- `_dbSchema` now resolves **per caller**: the model is projected through the same policy evaluator every other catalog uses, so a table or column the caller may not read is absent, and each table carries `allowedActions: [String!]!` (subset of `read, create, update, delete` the caller may perform) while each column carries `readable: Boolean!` / `writable: Boolean!` (a masked column is `readable: false` yet stays selectable — the value is nulled). The raw `metadata` bag — which contains the `policy-*` rules themselves — is now served to **admin callers only**; non-admin consumers that read table or column `metadata` must migrate to the typed fields. `isEditable` is retained and means exactly "the table has a key". New root fields: `_grants: [String!]!` (the caller's roles+permissions union) and `_policyGrants: [String!]!` (every grant name referenced in the model's policy metadata, sorted and de-duplicated — the catalogue a profile editor lists). `bifrost-codegen` is unaffected: it reads the `.proto` type schema, not `_dbSchema` data.

### Added — per-action grants in `policy-actions`

- `policy-actions` tokens accept one grant bracket each: `main.projects { policy-actions: read, create, update[projects.manage], delete[projects.manage,invoices.manage] }`. A bracketed action passes when the caller holds ANY listed grant; a bracketless token is unconditional. The bracket grammar is the same tokenizer the state-machine `transitions` key uses. Unknown tokens and malformed brackets fail model load naming the valid actions.

### Changed — admin bypass no longer resurrects an unlisted action (BREAKING, D7)

- `PolicyEvaluator.CanAct`'s admin bypass now covers the *grant* requirement only. When a policy lists any actions at all, an action it omits is refused to admins too — the allow-list is a product surface, and an admin silently passing `delete` on a table whose policy lists only `read,create,update` made the lockdown unauditable. Empty-actions policies (column denies only, or `policy-default: deny` with no further metadata) keep the previous admin behavior, so administrative reads on deny-default models are unchanged. Migration: where an admin must perform the action, declare it — e.g. `delete[projects.manage,invoices.manage]`; the admin bypass covers the bracket once the action is listed.

### Added — read-side column grants with masking (`read-requires`, `deny-mode`)

- The policy engine's read side gains the grant dimension and a choice of enforcement. Column-selector rules like `main.members.cost_rate { read-requires: rates.view_cost }` gate reading that column to callers holding any listed grant; a caller holding none gets the column **masked to null** in selections — one query, per-caller nulls, instead of the request being refused. The new `deny-mode: null | refuse` key (column selector or table; column wins) picks the enforcement: `refuse` keeps the existing throw, `null` masks. Defaults preserve shipped behaviour — `policy-read-deny` still refuses unless `deny-mode: null` is set; `read-requires` masks unless `deny-mode: refuse` is set. Masking is selection-only: a masked column is still refused as a filter, sort, or aggregate input (`_agg`, grouped `<table>Aggregate`), so it cannot be used as a value oracle. The mask rides `IQueryIntentExecutor`, so pgwire/OData/gRPC/MCP inherit it; mask-able columns are emitted nullable in the GraphQL type even when the column is `NOT NULL`. A typo'd `deny-mode` value fails model load.

### Added — write-side column grants (`write-requires`, `policy-write-deny-roles`)

- The policy engine's write side gains a grant dimension. Column-selector rules like `public.users.cost_rate { write-requires: team.manage }` (or `public.*.cost_rate { … }`) gate writing that column to callers holding any listed grant. The gate is presence-keyed: an update that omits the column is unaffected, and sending the currently stored value still counts as a write. It never applies to deletes. Table-level `policy-write-deny-roles` now qualifies `policy-write-deny` exactly as `policy-read-deny-roles` qualifies the read deny. Schema consequence: a column write-denied for every caller (unconditional `policy-write-deny`, no roles) leaves the table's insert/update input types, so a NOT NULL server-maintained column no longer makes the table un-insertable; a grant-conditional column stays in the shared input type but becomes optional.

### Added — per-request grant resolver (`IGrantResolver`)

- Applications may register `AddBifrostGrantResolver<T>()` (scoped) or a delegate overload to load a user's capability set from the database at each user-context assembly (a JWT lives for weeks; a permission change now takes effect when made). The resolver runs at the single user-context assembly point shared by every transport, and its grants are unioned into the owned `permissions` context key before any security module reads it. Transport shape: per request on HTTP mounts (GraphQL, binary WebSocket, MCP); once per connection at login on pgwire, RESP and LDAP (a permission change takes effect on the client's next connection); never for the Prometheus scrape identity. Fail closed: a throwing resolver empties the permission set (token roles remain) and logs a warning; a null result is treated as empty. Nothing changes when no resolver is registered.

### Added — deny-by-default authorization

- Models may set `:root { policy-default: deny }`; every table without its own policy then denies all actions and disappears from schema surfaces. The default is stamped onto tables from the model's unified metadata, so it applies whether it arrives as a rule string or through the hosting API's root metadata. The admin role still bypasses it.

### Fixed — policy grants

- Authorization policies now evaluate grants, the case-insensitive union of roles
  and permissions. Every `-roles` policy key accepts either kind of grant.

### Fixed — typed tenant and row-scope claims (E8)

- Tenant and policy row-scope claims are now coerced to the target column type before binding predicates or tenant insert pins. String and one-element array claims such as `"42"` bind as `bigint` 42; invalid or multi-element values fail closed with `ACCESS_DENIED` instead of reaching PostgreSQL as text.

### Fixed — write path resolves schema-qualified table names (M11-w)

- `MutationIntent.Table` / `MutationBatchIntent.Table` (the `IMutationIntentExecutor` adapter write seam) and the `table` argument of `_fileUpload` / `_fileDelete` / `_fileDownload` now accept a schema-qualified `schema.name` and resolve it exactly; a bare name still resolves when it is unique across schemas. Previously every client-supplied name went through a bare-`DbName` lookup, so a table existing in two schemas (`sales.orders` + `archive.orders`) was unwritable through these surfaces — the write was refused fail-closed. An ambiguous or unknown name produces the same sanitized error (`BifrostErrorSink.LookupMiss`), byte-identical and carrying no table name. The resolution rule is the new `IDbModel.TryGetTableFromClientName`; the five keyed-write seams (`TableMutationPipeline`, `BatchMutationPipeline`, `BulkBatchPlanBuilder`, `FilteredUpdatePipeline`, `FilePointerAccess`) are unchanged — they receive the resolved `IDbTable`.

### Fixed

- PostgreSQL array-column insert and update parameters now cast known array types (such as `text[]` and `integer[]`) instead of binding string literals bare. Apps that relied on this failure as an accidental guard (Track did) must gate the column (S3/S4a) before upgrading.

- Lost-update `CONFLICT` errors no longer expose the database schema-qualified table
  name. The stable message remains actionable (reload and retry), while the full
  table detail is logged server-side. Breaking for a caller that string-matched the
  old `Update of '<schema>.<table>' was rejected: …` text: branch on
  `ErrorCode == "CONFLICT"` instead; the code is unchanged.
- The `ConcurrencyMutationTransformer` pre-write rejects (missing token, and a token
  whose type is unsupported or whose numeric value cannot be advanced) no longer expose
  the database schema-qualified table name. The two conditions remain distinguishable on
  the wire by their message text — `The update must include the concurrency token column
  '<col>' …` versus `The concurrency token '<col>' …` — and carry no `ErrorCode` (as before,
  they surface as a generic fault); the model-derived `schema.table` is logged server-side
  through `BifrostErrorSink`. Breaking for a caller that string-matched the old
  `Update of '<schema>.<table>' must include …` / `Concurrency token '<col>' on
  '<schema>.<table>' …` text — match the token-column name and condition wording instead.
- Tree-sync soft-delete of a scoped-away inferred target now fails the sync instead of committing. An INFERRED delete is one the reconcile diff derived itself — an orphan `TreeSyncEngine` just read — so zero affected rows means the statement silently did nothing; it now throws and rolls the whole tree back, matching the hard-delete arm. Client-addressed operations are unaffected: an explicit save-tree `_op: delete` and a tree update of an out-of-scope row still return tolerantly, exactly as the per-row seam does. Provenance is carried by `TreeSyncOperation.Inferred`, stamped only by the engine's orphan producer, so the decision no longer depends on a `MutationType` the soft-delete rewrite has already changed.
- Tree-sync updates carrying a concurrency token now raise `CONFLICT` on zero affected rows, where the tree-sync seam previously accepted the count. This aligns it with the per-row and batch pipelines: all three now route zero-row handling through the single `MutationCommandExecutor.EnsureAffectedRows` policy and raise the same `CONFLICT` message the bulk executors already used.

- Bulk batch deletes now match the per-row predicate/SET split: audit stamps no longer enter hard-delete predicates, and client soft-delete predicates no longer get written into rows. Bulk delete plans also honor `ConflictOnNoRows`.
- Bulk batch delete predicates are rekeyed from GraphQL field names to database column names before the predicate/SET split, matching `TableMutationPipeline` and `BatchMutationPipeline`; previously a column whose GraphQL name differed from its database name dropped out of the delete predicate. (Grouping of rows by predicate shape was already correct — it is now pinned by a test, not changed.)

### Changed

- The keyed-write contract now has one home for argument/key shaping and one home for statement rendering and zero-row policy; a source scan guards every transformer-chain caller against hand-built predicates and key splits.

### Breaking — MCP `FailClosed` refuses a caller with no identity

- **The MCP adapter's default `McpAuthMode.FailClosed` refuses a request that establishes no identity.** Before, `FailClosed` ran the request with an empty user context, which only stopped reads of tables with tenant metadata; every other table stayed readable by a caller who presented nothing. Both stdio and Streamable HTTP now answer such a request with the constant MCP authentication refusal. A deployment that relied on anonymous access must set `McpAuthOptions.Mode = McpAuthMode.AnonymousDev` deliberately, which logs a startup warning.

### Breaking — read-path filter builders take `IDbTable`, not a bare table name

- `TableFilter.FromObject`, `TableFilter.FromPrimaryKey` and the `TableFilterFactory` builders (`Equals`, `IsNull`, `IsNotNull`, `In`) now take the resolved `IDbTable` where they used to take a `string` table name, and `TableFilter` carries that table as `Table` (`TableName` remains, as a derived read-only `Table?.DbName` for SQL rendering only). The bare-name overloads are removed rather than kept as a fallback. A bare `DbName` does not identify a table: `DbModel` rejects a name that occurs in more than one schema, so a model carrying both `sales.orders` and `archive.orders` made every query, join, filter, grouped aggregate and pivot on *either* table fail. Every call site already held the `IDbTable`, so the fix is to pass it instead of `table.DbName`. Migration: replace `TableFilterFactory.Equals(table.DbName, col, value)` with `TableFilterFactory.Equals(table, col, value)` and `TableFilter.FromObject(filter, table.DbName)` with `TableFilter.FromObject(filter, table)`; where only a name is in hand, resolve it with the schema-qualified `IDbModel.GetTableFromDbName(schema, dbName)` / `TryGetTableFromDbName(schema, dbName, out …)`.

### Breaking — `TableFilter.ToSqlParameterized` removed; no public read-side render remains

- The single-fragment render that concatenated `{joins} WHERE {where}` is gone. Splicing that fragment after a hard `WHERE` produced `WHERE INNER JOIN ...` once already, and with zero production callers left it survived only as a trap for the next assembler. The engine renders filters through the internal `RenderParts` (separate `Joins` / `Where` / `Parameters`, each placed in its own clause); that seam is deliberately not public. Out-of-tree code that rendered a `TableFilter` to SQL itself has no replacement: hand the filter to the engine instead (`GqlObjectQuery.Filter` / `IQueryIntentExecutor`, or `MutationTransformResult.AdditionalFilter` on the write path). `RenderForMutation` stays public but accepts only the equality/IS NULL shapes mutation transformers produce. The same-named `GqlAggregateColumn.ToSqlParameterized` / `GroupedAggregateQuery.ToSqlParameterized` overloads are different types and are unchanged.

### Breaking — `PgLogin.Secret` replaced by a SCRAM verifier; `RespLogin.Secret` by `PasswordHash`

- The pgwire and RESP credential stores no longer hold plaintext secrets. `PgLogin` now carries `PgScramVerifier` (salt, iterations, StoredKey, ServerKey per RFC 5802 §3): the SCRAM path verifies the client proof against the StoredKey directly, and the cleartext path re-derives and constant-time compares via `PgScramVerifier.VerifyPassword`. `RespLogin` now carries `PasswordHash`, a one-way ASP.NET Core `PasswordHasher<string>` hash verified with `VerifyHashedPassword` (same contract as `LocalUserStore` and the OData Basic store). The unknown-user decoy work is unchanged in cost — a structurally identical decoy verifier on pgwire whose salt is derived from the username so it is stable across connections, a precomputed dummy hash on RESP — so the anti-enumeration timing invariant still holds. Migration: provision pgwire logins with `PgScramVerifier.Derive(password)` and RESP logins with `new PasswordHasher<string>().HashPassword(username, password)` at credential-creation time, and discard the plaintext. See `docs/src/content/docs/guides/pgwire.md` and `docs/src/content/docs/guides/resp.md`.

### Breaking — `ODataBasicCredential.Secret` replaced by `PasswordHash`

- The OData Basic-auth contract no longer carries a plaintext-equivalent shared secret. `ODataAuthenticator` used to compare `SHA256(secret)` to `SHA256(password)`, which forced every `IODataBasicCredentialStore` to hold the password itself. The record now carries `PasswordHash`, a one-way ASP.NET Core `PasswordHasher<string>` hash verified with `VerifyHashedPassword` (same contract as `LocalUserStore`); the anti-enumeration dummy work for unknown/disabled usernames is a precomputed hash verification. Migration: provision the hash at credential-creation time with `new PasswordHasher<string>().HashPassword(username, password)` and discard the plaintext. See `docs/src/content/docs/guides/odata.md`.

### Breaking — `_fileUpload.accessUrl` removed; presigned URLs are no longer stored

- File metadata no longer persists a presigned access URL. `FileMetadata.AccessUrl` and the `accessUrl` field on `FileUploadResult` are gone from the schema and from the stored column JSON, so a capability URL is no longer written into the database (and thence into history, CDC and audit copies). Rows that already carry a persisted `AccessUrl` still deserialize. Migration: mint a URL per read with `_fileDownload`; the removed field was either an expired 15-minute S3 URL or a server filesystem path.
- `_fileDownload`'s `expirationMinutes` is now clamped to a per-bucket maximum (`maxurlexpiry` / `maxPresignedUrlExpirationMinutes`, default 60). A caller value may only narrow the window; a non-positive value is rejected and `expiresAt` reports the clamped time.

### Breaking — `_join` / `_single` containers and `dynamic-joins` removed

- Every row type used to advertise `_join: <T>_join` and `_single: <T>_single` container fields whose `<table>(on: [String!])` members could never execute (the query builder only understood an `on: { column: { _eq: column } }` object and threw on the bare container). The containers, their `<T>_join`/`<T>_single` types, and the model-level `dynamic-joins` metadata switch (`MetadataKeys.Relationships.DynamicJoins`) are gone. `dynamic-joins` is now an unrecognized `:root` key, so a model that still declares it fails to load with the standard unknown-key error. Migration: delete `dynamic-joins` from `:root` metadata and use the FK-derived and `join`-declared relationship fields. The explicit `_join_<table>` query path now accepts only `_eq`/`_neq` as the `on` operator and reports every shape fault as an identifier-free `BifrostExecutionError`.
- The name producers for the removed containers are gone too: the two `_join_`-/`_single_`-prefixed field-name properties on `IDbTable` (and their `DbTable` implementations) are deleted. They had no remaining consumer after the container removal, and keeping them invited a future SDL emitter to re-wire a shape the query builder cannot execute. Breaking for out-of-tree `IDbTable` implementers only.

### Breaking — `_hardDelete` requires the `soft-delete-hard-role` opt-in

- `_hardDelete` is no longer generated on every soft-delete table. The schema emits it only on tables declaring `soft-delete-hard-role: <role>`, and the caller must hold that role; a programmatic mutation intent carrying `hard_delete` on a non-opted-in table is denied (`ACCESS_DENIED`). `retain` retention therefore requires the role declaration. Migration: add `soft-delete-hard-role` to each table that needs physical deletes. See `docs/src/content/docs/reference/changelog.md`.

### Fixed — zero-row update/upsert no longer returns the key

- A single-key `update` (and the update branch of `upsert`) whose row was scoped away by tenant/policy/soft-delete, or vanished, returned the supplied key as if it had been written. Both now answer `0` — the same not-found answer composite-key tables already gave — so a caller cannot learn a cross-tenant key from the response. Batch `TotalAffected` was already count-only.

## 0.4.17 — 2026-09-02

Tag `v0.4.17` · NuGet `0.4.597`. Reconstructed from the commit history.

### Security

- Blind-index columns are hidden from every read surface and are always server-derived; a
  client can no longer write one.

### Fixed

- The `tenant-filter` column is optional in mutation input types; the server fills it.
- `@bifrostql/react`: table-name `invalidateQueries` entries invalidate, the three write hooks
  share one invalidation helper, built queries use BifrostQL's paged `data { }` envelope, and
  the library build externalizes `react/jsx-runtime`.

## 0.4.16 — 2026-08-31

Tag `v0.4.16` · NuGet `0.4.590`. Reconstructed from the commit history.

### Added

- Query row limits are clamped to the model's `max-query-rows` ceiling.
- RESP refuses credentials on a cleartext transport, and gRPC takes its admission slot before
  the TLS handshake.
- `@bifrostql/react`: `fields` and `sort` are constrained to the row's keys (`FieldNameOf`).
- edit-db `saveFile` extension point, so a host intercepts every editor download. The desktop
  app adds Open in ERD and Copy DDL.

### Fixed

- A batch delete's `WHERE` uses only the predicate columns.
- Wire context can no longer fill keys that the security modules resolve.

### Removed

- The obsolete two-argument `SqlExecutionManager` constructor.

## 0.4.15 — 2026-08-24

Tag `v0.4.15` · NuGet `0.4.583`

### Fixed

- `BifrostQL.Abstractions` is packed and published with each release. This is its first
  NuGet build.

## 0.4.14 — 2026-08-24 (multi-model mutation surface)

Tag `v0.4.14` · NuGet `0.4.581`

### Added — multi-model mutation surface (generous save recipes)

- **`delta:`** collection-diff save on every table's mutation field: `{ inserted, updated, deleted }` flattens onto the batch pipeline in that order — one transaction, `batch-max-size`, `batch-duplicate-policy`, and the set-based bulk fast path unchanged. Returns the total affected count.
- **`save:`** explicit-ops graph save: every node of a nested `<t>_save` document states its own `_op` (`bifrost_save_op` enum), defaults are key-present-updates / key-absent-inserts, unlisted children are untouched (no orphan inference — that stays `sync:`'s reconcile semantic), root delete is legal, and no current-state load is needed. Executes on the TreeSync executor: per-node transformer chain, instance-scoped FK flow, one transaction.
- **`updateWhere:`** filtered set-update (`UPDATE ... SET ... WHERE`), **opt-in** via `filtered-update: enabled` table metadata with a `filtered-update-max-affected` cap (default 100, COUNT-prechecked in-transaction with rollback). The caller's `where` reuses the read-side filter grammar, ANDs into transformer row scope, and its columns clear the same column-permission guards as reads. Tables with hooks, state machines, or concurrency tokens refuse the set-based form.
- `TableFilter.CombineAnd` public combinator (converges three private copies).

## 0.4.13 — 2026-07-07 (hardening)

Tag `v0.4.13` · NuGet `0.4.494`. Reconstructed from the commit history; no entries were
written for this release.

### Security

- GraphQL depth and complexity limits on every endpoint, including the binary WebSocket
  transport. Maximum depth is 20 even when unconfigured; set `BifrostQL:MaxQueryDepth` and
  `BifrostQL:MaxQueryComplexity` (single database) or `BindQueryLimits(section)` (multiple
  databases).
- Policy results are no longer memoized across callers, which leaked one caller's row scope to
  another.
- The binary WebSocket transport enforces profile authorization, and profile filtering of
  security modules fails closed.
- Raw SQL validation checks the exact SQL that runs and closes comment and quote bypasses.
- Desktop app: CORS, SSH and vault credentials are no longer exposed on loopback.

### Fixed

- Aggregate correlation, pagination, filter and join SQL; a relationship filter with several
  predicates renders as one ANDed subquery.
- Cancellation reaches mutation writes and SQL, and a composite-key update returns its key.
- A null foreign key resolves to null or empty, and table lookups ignore case.
- Binary client and edit-db fixes: reconnects, the shared ack window, BigInt keys and
  URL-driven filters.

## 0.4.12 — 2026-07-05 (package split, validation on by default)

Tag `v0.4.12` · NuGet `0.4.484`. Reconstructed from the commit history; no entries were
written for this release.

### Breaking

- SQL Server support moved from `BifrostQL.Core` to `BifrostQL.SqlServer`: the dialect, type
  mapper, schema reader, `DbAuthConnectionWrapper` and the SQL Server-backed metadata sources.
  A SQL Server host must reference `BifrostQL.SqlServer`. Core's default type mapper is now
  `AnsiSqlTypeMapper`.
- The S3 storage provider moved from Core to `BifrostQL.Aws`, registered with
  `AwsStorageRegistration.Register()`. `BifrostQL.Aws` is not published to NuGet.
- Core references only the GraphQL engine. `BifrostQL.Server` carries the GraphQL server
  bundle and GraphiQL, so code that got ASP.NET Core through Core must reference it directly.
- Server-side validation runs on every insert and update. Declared rules (pattern, min/max,
  length) used to need `server-validation: enabled`; set `server-validation: off` on a table
  or column to opt out there.

### Security

- Tenant isolation is enforced on the mutation path, and aggregate join chains are scoped by
  the tenant and soft-delete filters.
- Raw database error messages no longer reach clients.
- OIDC tokens from unmapped issuers and unknown `policy-actions` tokens are rejected instead of
  failing open.
- The desktop app binds `127.0.0.1` by default; `--expose` opts into the LAN.

### Fixed

- Single-row mutations are transactional.
- Malformed metadata (numeric, boolean, enum, filter operator, workflow template) fails fast
  instead of being ignored.
- GraphQL field names map to database columns in mutation SQL, tree-sync and filters.
- The `bifrost` CLI registers every dialect.

## 0.4.11 — 2026-06-23

### Fixed — polymorphic child with no scalar columns crashed SQL generation

- A polymorphic (or child) collection selected with only the relationship — no scalar fields of its own — produced a malformed connected projection `SELECT [a].[src_id], FROM (...)` → `Incorrect syntax near ','`. The builder hardcoded `"{src}, {childColumns}"` and `childColumns` was empty. Now the child projection is appended only when non-empty.
- Regression: `PolymorphicJoinSqlTests.CompaniesNotes_NoChildColumns_EmitsValidProjection`.

### Added — generated-SQL parse validation in tests

- New `SqlSyntax` test helper validates generated SQL against each engine's real grammar: Microsoft ScriptDom (TSql160) for SQL Server, `SqlParserCS` (new test-only dependency) for Postgres, MySQL, and SQLite.
- `GeneratedSqlValidityTests` parses the actual `AddSqlParameterized` output (single-table, select+join, paged child) across all four dialects, so structural defects (stray commas, empty projections) fail fast instead of surfacing only against a live database.

## 0.4.10 — 2026-06-22

### Fixed — `time`/`date` columns crashed the String scalar

- SQL `time`/`date` columns map to the GraphQL `String` scalar, but ADO providers hand back `TimeSpan`/`TimeOnly`/`DateOnly` (SQL Server `time` → `TimeSpan`; Npgsql `time`/`date` → `TimeOnly`/`DateOnly`). GraphQL.NET's `StringGraphType.Serialize` throws on non-string values, so these columns failed serialization.
- Fix normalizes them to round-trippable ISO strings in `ReaderEnum.DbConvert` — the single choke point for every read path (top-level, sub-table, single-row). `DateTime`/`DateTimeOffset` are untouched (their own scalars handle them).
- Regression: `ReaderEnumDbConvertTests`.

### Changed — conservative many-to-many auto-detection

- Auto-detection no longer treats a two-FK table as a pure junction when it carries **real extra (non-key, non-FK) columns** — such a table is a first-class entity (e.g. `sessions → session_entries → participants`), not a link table.
- Auto-detection now also requires the junction name to reference **both** endpoint tables (the conventional `tableA_tableB` link-table naming, singular/plural tolerant).
- Either guard is overridden by explicit `many-to-many:` metadata, which still supports payload junctions.
- Regression: `ManyToManyLinkTests`, `MetaSchemaResolverManyToManyTests`.

### Added — uniform metadata activate/deactivate convention

- New `MetadataSwitch` vocabulary shared by every boolean toggle: on (`true/on/yes/enabled/1/active`) and off (`false/off/no/disabled/0/!`). Blank/unrecognized falls back to each switch's default. Routed through all `GetMetadataBool` readers plus the `raw-sql` / `enable-generic-table` checks, so `auto-join`, `foreign-joins`, `dynamic-joins`, `de-pluralize`, etc. all deactivate consistently.
- Many-to-many metadata accepts an inline `!` negation to prune a single auto-detected bridge while keeping the wide auto-detection net (e.g. `many-to-many: Groups:Memberships, !Roles`). A negation on either endpoint suppresses the whole pair.
- Regression: `MetadataSwitchTests`, `ManyToManyLinkTests`.

### edit-db (`0.3.87`)

- **Stacking-mode toggle**: a graphical switch beside the Columns selector toggles parent/child drill-down ("Stacked") vs a flat standard grid. Off collapses any open drill columns and renders FK/multi-join cells as plain values.
- **Pagination fix**: switching tables no longer strands the grid on an out-of-range page ("page 2 of 1"). The page index is clamped into range (`clampPageIndex`), which also repairs the empty-window fetch and the stuck pager.
- **JSON data support**: native `json`/`jsonb` columns (and `paramType: JSON`) now route to the content viewer with pretty-print + format/minify; object values from the GraphQL JSON scalar are serialized instead of rendering as `[object Object]`.
- **Create-flow routing fix**: opening the New-record dialog (`/:table/edit`) no longer fires a bogus get-by-id with `$id="edit"`. The router matched `/:table/:id` and captured the `edit` keyword as an id because `Routes` rendered every match and lacked a bare create route. `Routes` now renders the single most-specific match (literal segment beats `:param`), and the DataPanel block gained the missing `/:table/edit` route. Regression: `usePath.test.ts`.
- **Drill-stack scroll & collapse**: the multi-generational drill stack now shares one outer scrollbar with a per-table min-height instead of squishing. Ancestor generations auto-collapse to their selected row (the row drilled into the next level); the deepest level stays full and is badged "active". Any ancestor re-expands from its header chevron.

## 0.4.9 — 2026-06-19

### Fixed — same-table-via-two-paths join nulling

- A table reached through two different join paths in one query nulled the deeper path. Example: `board → client → users` (the lead) and `board → deliverable → users` (the owner) — both single-links carry the join field name `users`. The result reader resolved nested join fields against the root query's flattened `RecurseJoins` matched by name only, so the second path read the wrong (or empty) result set.
- Fix threads each level's `GqlObjectQuery` into `SubTableEnumerable`/`SingleRowLookup` and scopes `GetJoin`/`GetAggregate` to that level's direct `Joins`. Also repairs nested aggregate resolution, which shared the root-scoping flaw. The bug was in post-SQL result assembly, so it was dialect independent.
- Regression: `SqliteDualPathSameTableTests`.

## 0.4.8 — 2026-06-18

### Security — dependency bumps (Dependabot)

- Resolved 7 of 8 Dependabot advisories in the JS workspace: `astro` → 6.4.8 (2× high/moderate), `vite` → 7.3.5 (high/moderate), `form-data` → 4.0.6 (high), `js-yaml` → 4.2.0 (moderate, via pnpm override), `@babel/core` → 7.29.7 (low). `form-data`/`js-yaml` pinned through root `pnpm.overrides`.
- Deferred: `esbuild` (low, build-time only) stays at 0.27.7 — pinned transitively by `vite@7.3.5`; will clear when Vite bumps its esbuild range. Forcing 0.28.1 across vite/storybook/webpack risks the build for a low-severity dev-only advisory.
- All workspace builds (docs, edit-db) and JS test suites (1389 tests) pass on the updated tree.

## 0.4.7 — 2026-06-18

### Changed — edit-db navigator

- Nested records now edit **in place**. The edit dialog is prop-driven (`DataEditDialog`) and opened from each grid's local state instead of routing, so editing a child / grandchild / side-column row no longer rewrites the root route and collapses the drill context. Saved changes refetch in the grid you edited.
- Row action toolbar (edit/delete) now **overlays the row** — pinned to the row's right edge, vertically centered — instead of floating below it, so it's easy to reach. Dismisses on outside tap/click.
- Touch: the row action overlay opens on a **long-press (hold)** rather than hover; a finger move (scroll) cancels, and the follow-up click is suppressed so it doesn't also select the row.
- Many-to-many panel always shows the junction payload fields (removed the show/hide toggle).

### Changed — shared cell formatting

- All grid/detail/popover cells render through one `formatColumnValue` path. The m2m panel and the FK preview popover previously used their own renderers and missed locale-aware formatting; they now match the main grid.
- Added a secondary, context-specific format template: `display-format-preview` column metadata, which falls back to the main `display-format` when unset (used by FK preview popovers). Removed the now-dead `renderScalarValue` and the popover's private `formatValue`.

### Docs

- New guides: Extending BifrostQL (hooks & providers), React Hooks & Components, Embeddable Data Editor; new concept: EAV & the `_meta` field.
- Sidebar now surfaces the previously-orphaned concept pages (computed columns, lookup-table enums, pivot, visual query builder) and a Desktop Navigator section.
- Documented the new API surface: generic `Add*Transformer<T>` registration + metadata auto-registration, before-commit veto hooks, async `TransformAsync`/`ValidateAsync`, soft-delete `_onlyDeleted`/`_hardDelete` args, `_availableTransitions`, and `_agg` aggregates.

## 0.4.1 — 2026-05-18

### Added — composite foreign keys

- `TableLinkDto` carries `ChildIds`/`ParentIds` ordered column lists alongside the back-compat scalar `ChildId`/`ParentId`; `IsComposite` shortcut on both `TableLinkDto` and `TableJoin`.
- `ForeignKeyRelationshipStrategy` now resolves and links composite FKs across all four dialects (previously skipped).
- SQL emitter routes single-column joins through the historical `JoinId` / `src_id` aliases and composite joins through suffixed `JoinId_<i>` / `src_id_<i>` aliases. Multi-column ON-clauses AND every per-column equality.
- `ReaderEnum` resolves composite join keys via `JoinKeyValues.FromParentRow` + `JoinKeyMatcher.FilterRows`/`FindRow`. Both `Single` and `Join` query types pass through one path.
- New `JoinKeyNames` is the single source of truth for the join-alias convention.
- `TableJoin` owns its own SQL emission (`EmitJoinIdProjection`, `EmitSrcProjection`, `EmitOnClause`); `GqlObjectQuery` shrinks ~60 LOC and no longer knows the alias scheme.

### Added — local dev infra

- `docker-compose.test.yml` stands up sqlserver 2022 + postgres 16 + mysql 8.4 with the same images, ports, and creds as `.github/workflows/dotnet.yml`.
- `scripts/test-env.sh` exports `BIFROST_TEST_{SQLSERVER,POSTGRES,MYSQL}` matching CI byte-for-byte.

### Added — tests

- 8 new composite-FK integration tests (2 per dialect × sqlite/sqlserver/postgres/mysql) exercising child→parent and parent→children navigation against a `TenantInventory`→`TenantLocations` fixture with a colliding `LocationId=10` across tenants. A single-column join would crosswire those rows; the composite emission keeps them isolated.
- New `CompositeJoin_EmitsAndedOnClause_WithSuffixedJoinIds` Core unit test asserts the suffixed-alias SQL shape.
- `ForeignKey_Composite_IsSkipped` flipped to `ForeignKey_Composite_LinksWithFullColumnLists`.

## Before 0.4.1

Changes from `3c42a60` up to 0.4.1.

### Added — state-machine + workflow

- New `Auth/StateMachineConfigCollector`, `StateMachineDefinition`, `StateTransitionInfo`, and `StateTransitionAuditObserver` wire a metadata-driven state machine into the mutation pipeline.
- `Modules/StateMachineMutationTransformer` enforces role-qualified transitions; `MutationObservers` and `StateTransitionObservers` fire post-commit and are fail-soft (per-observer try/catch + `ILogger`).
- `Workflows/` runtime: `IWorkflowRunner`, `IWorkflowDataExecutor`, `WorkflowDefinition`, `WorkflowScheduler`, `WorkflowTriggerHost`, `WorkflowConfigCollector`. Membership-manager sample wires it via `HostedSpa`.
- `DbTableBatchResolver` collects a `BatchActionOutcome` per action and notifies the observer chain after the batch transaction commits — previously batch insert/update/delete/upsert produced no notifications.

### Added — lookup-table enums

- Lookup-table enums: tables marked `enum:` emit GraphQL enum types (`{Table}Values`); FK / `enum-ref` columns are typed, filterable, and writable as enums with value↔name mapping across all four engines (value-valued / Approach A). Soft-deleted lookup rows are excluded from membership; membership is per-connection (not tenant-scoped); the redundant FK navigation field is suppressed when its column is an enum. Drift reads as `null` with a logged warning. See `concepts/lookup-table-enums`.

### Added — dialect support

- `ISqlDialect.SupportsNativePivot` (default `false`, `true` on SqlServer). `PivotSqlGenerator.GeneratePivot` is the dialect-aware entry point that routes to SqlServer native PIVOT or the engine-agnostic CASE WHEN cross-tab.
- `ISchemaReader.SchemaData` carries an `IReadOnlyList<DbForeignKey> ForeignKeys`; all four schema readers (`Sqlite`, `SqlServer`, `Postgres`, `MySql`, plus the legacy Core copy of `SqlServerSchemaReader`) now load FK metadata from the catalog. Enables self-FK relationship detection across all engines.
- `_agg(value: { joinTable: { column: ... } } operation: ...)` SQL emission flows through `ISqlDialect.EscapeIdentifier` + `TableReference` (was bracketed for SqlServer only). Verified end-to-end on SqlServer, Sqlite, Postgres, MySQL for Count/Sum/Avg/Min/Max.

### Added — tests

- Integration tests against real `mcr.microsoft.com/mssql/server:2022-latest`, `postgres:16`, and `mysql:8.4` containers via the `.NET` workflow service definitions. Sqlite runs in-memory.
- `Aggregate_NestedJoin{Count,Sum,Avg,Min,Max}_ShouldReturn*` in each `*FullIntegrationTests` suite.
- `SelfReferencingTable_ShouldHaveSelfJoin` un-skipped for all four `*SchemaLoadingTests` (was deferred — the FK-loader gap is closed).
- `BareColumnAggregate_ThrowsWithClearError` codifies the contract for `_agg` without a nested-FK link.
- `PageBaseQuerySuccess` un-skipped: linked sub-queries now forward parent `Offset`/`Limit`/`Sort` when bounds are positive.
- `FakeSchemaLoadsWith{,out}DynamicJoins` un-skipped after aligning `GetFakeTables` fixture columns with the schema generator (every column now carries `GraphQlName`; non-identifier characters sanitized to `_`).

### Changed — production

- `PostgresDialect.ReturningIdentityClause` is now `null`; the resolver falls back to `SELECT lastval() ID`. The hardcoded `RETURNING id AS ID` clause assumed an `id` column on every table, which broke the common `<table>_id` convention.
- `SqlServerDialect.ReturningIdentityClause` is now `null`; the resolver falls back to `SELECT SCOPE_IDENTITY() ID`. The previous `OUTPUT INSERTED.id AS ID` clause sat in the wrong syntactic position (after `VALUES` rather than between the column list and `VALUES`).
- `TableLinkDto.GetSqlSource{Columns,TableRef}` / `GetSqlDestTableRef` take an `ISqlDialect` and route quoting through the dialect.
- `GqlObjectQuery.GetRestrictedSqlParameterized` forwards parent pagination into the linked DISTINCT sub-query when `Offset > 0` or `Limit > 0` (skips the `Limit == -1` "no limit" sentinel and `Offset == 0` to avoid `42P10` and MySQL "DISTINCT incompatible with ORDER BY").
- `GqlObjectQuery` sort-token switches throw `BifrostExecutionError` with the offending token and supported suffixes instead of bare `NotSupportedException()`.
- Deleted unimplemented `SimpleAggQuerySuccess`, `SimpleAggAndJoinQuerySuccess`, and `SimpleCountQuerySuccess` tests; the top-level `__agg_<table>` field they exercised was never wired into production.

### Fixed

- Sqlite/Postgres/MySql schema-loading tests use per-test-instance DB names so xunit fixtures don't collide on the shared cache.
- `SqlServerSchemaLoadingTests` GO-batch split uses a multi-line, case-insensitive regex on lines containing just `GO` (the previous substring split fired inside identifiers like `Orders`).
- `ListDatabasesTests` Postgres finalizer splits `pg_terminate_backend` + `DROP DATABASE` into two separate `ExecuteNonQuery` round-trips (Npgsql 9 implicitly pipelines multi-statement CommandText, and `DROP DATABASE` is rejected inside a pipeline with `25001`).
- `BifrostUITemplateTests` resolves `Program.cs` via `[CallerFilePath]` instead of a hardcoded absolute path that broke outside one developer's checkout.
- `ParseWpConfigOutput` reframes the "expected JSON array" branch to call out wrong-format JSON (was misleadingly labelled "non-JSON output").

### CI

- `.github/workflows/dotnet.yml`: bumped `actions/checkout` v3 → v4 and `actions/setup-dotnet` v3 → v4. `FORCE_JAVASCRIPT_ACTIONS_TO_NODE24=true` set on all three workflows ahead of the 2026-09-16 Node.js 20 runner removal.
- `SqlServer 2022`, `Postgres 16`, and `MySQL 8.4` services attached to the build job. `Test Integration` step exercises Sqlite (always), SqlServer, Postgres, MySQL via `BIFROST_TEST_*` env vars. MySQL `max_connections` raised to 500 to survive parallel xunit fixtures.
- Dependabot alerts: 0 open (was 20). `pnpm audit` clean. vitest 2 → 3, vite 5 → 7, `@vitejs/plugin-react-swc` 3 → 4 in workspace packages.

### Docs

- `docs/research/agg-dialect-survey.md` enumerates every `_agg` SQL emission path, flags hardcoded dialect tokens, and pins the gap list the cross-dialect work closed.
- `SKILL.md` placeholder for agent skill discovery.
- `docs/src/content/docs/guides/state-machines.md` and `docs/src/content/docs/guides/workflows.md` cover the new subsystems.

### Known gaps (tracked in worktrack workspace `bifrostql`)

- Pivot end-to-end coverage across the four engines (`PivotSqlGenerator` is not yet wired into the GraphQL execution pipeline).
- Composite-key foreign keys are resolved, linked, and emitted by `ForeignKeyRelationshipStrategy` since 0.4.1, but the heuristic detection strategies (name-based, many-to-many, polymorphic) still skip composite keys.
- E2E coverage for state-machine + workflow + AppMetadata subsystems is unit-level only.
- `BifrostDispatcher` per-pair `_join_<table>` / `_single_<table>` wiring is inconsistent with the schema generator output (silently harmless today).
- `BifrostQL.Host` has no integration smoke test.
- `FORCE_JAVASCRIPT_ACTIONS_TO_NODE24` override removable once Actions runner default flips to Node.js 24 (or upstream actions publish v5).
- Two separate WorkTrack stores (REST container vs local MCP) for the planning workspace — drifted multiple times, needs consolidation.
