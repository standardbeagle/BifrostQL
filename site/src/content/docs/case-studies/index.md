---
title: "BifrostQL Case Studies: Web Admin, Ops, and Multi-Tenant"
description: "Three BifrostQL walkthroughs: a new web admin for a legacy WPF desktop app, a two-tier ops portal with raw SQL, and a multi-tenant PostgreSQL back office."
---

Suppose you have an existing SQL database and need a web admin, an operations console, or a multi-tenant back office. BifrostQL turns a SQL database into a GraphQL API, and [metadata rules](/BifrostQL/reference/configuration/) control access and writes (such as hiding an internal table). Each walkthrough follows an invented company and database from server config and metadata rules to a React screen. If none of the three matches your setup, start with [Installation & Setup](/BifrostQL/getting-started/) or browse [Example Projects](/BifrostQL/getting-started/examples/).

## Compare the case studies

Every walkthrough uses ASP.NET Core on .NET 9, 10, or 11 (`BifrostQL.Server`) and a React front end with [`@standardbeagle/edit-db`](/BifrostQL/guides/embedded-editor/), BifrostQL's embeddable data editor. All three use built-in local authentication ([`AddBifrostLocalAuth`](/BifrostQL/guides/authentication/)), so you need an authenticator app for the sign-ins.

| Case study | Database | What decides access | What it shows |
|---|---|---|---|
| [Web Admin Portal for a Legacy WPF SQL Server App](/BifrostQL/case-studies/wpf-lob-admin/) | SQL Server | Hidden internal tables, a read-only history table, and raw SQL turned off. | The desktop app stays unchanged while a browser admin runs beside it; the walkthrough adds only a nullable column and new tables to the database the desktop app uses. Read this one if you need to add a web admin without touching an existing client. |
| [Admin Portal with a Role-Gated Raw SQL Console](/BifrostQL/case-studies/two-tier-admin/) | SQL Server | Role-gated raw SQL with row and timeout limits. | Support staff edit records through the generated GraphQL API where deletes mark rows instead of removing them, while on-call engineers run SQL directly in a console. Read this one if one portal must serve both guarded editing and ad-hoc SQL. |
| [Multi-Tenant SaaS Back Office with BifrostQL](/BifrostQL/case-studies/multi-tenant-saas/) | Written steps use PostgreSQL; the recording runs on SQL Server. | Per-tenant row isolation where a role never lifts the tenant filter; support staff reach other tenants through a separate path that the study sets up. | One shared database serves multiple customers, pairing the data editor with custom React screens. Read this one if you are building a multi-tenant SaaS back office. |

## The case studies

### [Web Admin Portal for a Legacy WPF SQL Server App](/BifrostQL/case-studies/wpf-lob-admin/)

*Meridian Supply Co.* runs a Windows Presentation Foundation (WPF) order-management app against SQL Server. Metadata rules hide `sync_state` and `app_users` with `visibility: hidden`, lock `price_history` to read-only with `policy-actions: read`, and keep raw SQL off with `raw-sql: disabled`. Other metadata rules set display labels with `label` and fill `updated_by` on writes with `populate`.

You don't add stored procedures or change existing columns. The walkthrough only adds a nullable `updated_by` column (`NVARCHAR(128)`) on `dbo.customers`, `dbo.orders`, and `dbo.products`, plus `dbo.app_users` and six `_bifrost_auth_*` tables for local authentication.

### [Admin Portal with a Role-Gated Raw SQL Console](/BifrostQL/case-studies/two-tier-admin/)

*Brightline Bookings* splits one SQL Server admin portal by the roles in `app_users.roles`. Support staff use the generated GraphQL API, where metadata rules mark rows deleted instead of removing them (`soft-delete`), record who deleted them (`soft-delete-by`), and fill audit columns on writes (`populate`).

On-call engineers get a second section with a SQL console powered by [`_rawQuery`](/BifrostQL/reference/metadata-keys/#raw-sql), BifrostQL's raw SQL GraphQL field. The walkthrough configures metadata rules to enable it (`raw-sql`), require a role (`raw-sql-role`), cap returned rows (`raw-sql-max-rows`), and set a query timeout (`raw-sql-timeout`).

### [Multi-Tenant SaaS Back Office with BifrostQL](/BifrostQL/case-studies/multi-tenant-saas/)

*Fieldstone* isolates each customer's rows in PostgreSQL by filtering on `tenant_id` with [`tenant-filter`](/BifrostQL/reference/metadata-keys/#security). Because `tenant-filter` has no bypass role, cross-tenant support access is an explicit exception using a role-gated `_rawQuery` or a separate endpoint.

The walkthrough configures the same `soft-delete`, `soft-delete-by`, and `populate` metadata rules as the previous study, and adds custom React screens beside `@standardbeagle/edit-db`.

## Related

- [Installation & Setup](/BifrostQL/getting-started/): Start here if you haven't installed BifrostQL yet.
- [Example Projects](/BifrostQL/getting-started/examples/): Browse runnable repository projects if you'd rather read working code first.
- [Configuration Reference](/BifrostQL/reference/configuration/): Look up the server options and metadata rule keys these walkthroughs configure.
