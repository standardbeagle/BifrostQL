---
title: "BifrostQL Case Studies: Admin, Multi-Tenant, Legacy"
description: "Three end-to-end BifrostQL walkthroughs: a web admin beside a legacy WPF app, a curated admin with a raw SQL console, and a multi-tenant SaaS back office."
---

Each case study takes an invented company and database and walks through a BifrostQL deployment from server setup to client code. The companies and schemas are simulated, and each walkthrough combines ASP.NET Core configuration, metadata rules, and React UI code to illustrate one deployment pattern.

If you have not installed BifrostQL yet, start with [Installation & Setup](/BifrostQL/getting-started/). For runnable projects in this repository, see [Example Projects](/BifrostQL/getting-started/examples/).

## Prerequisites

All three walkthroughs target ASP.NET Core on .NET 9, 10, or 11 (`BifrostQL.Server`) and a React front end using [`@standardbeagle/edit-db`](/BifrostQL/guides/embedded-editor/).

## Compare the case studies

| Case study | Database | Auth model | Key metadata rules | Client stack |
|---|---|---|---|---|
| [Web admin for a WPF LOB app](/BifrostQL/case-studies/wpf-lob-admin/) | SQL Server | Local auth (`AddBifrostLocalAuth` + TOTP MFA) | `visibility: hidden`, `policy-actions: read`, `populate`, `label`, `raw-sql: disabled` | `@standardbeagle/edit-db` |
| [Curated admin + raw SQL console](/BifrostQL/case-studies/two-tier-admin/) | SQL Server | Local auth (`app_users.roles`) | `soft-delete`, `soft-delete-by`, `populate`, `raw-sql`, `raw-sql-role`, `raw-sql-timeout`, `raw-sql-max-rows` | `@standardbeagle/edit-db` + custom SQL console |
| [Multi-tenant SaaS back office](/BifrostQL/case-studies/multi-tenant-saas/) | PostgreSQL | Local auth (`tenant_id` + `roles`) | `tenant-filter`, `soft-delete`, `soft-delete-by`, `populate` | `@standardbeagle/edit-db` + custom React screens |

## The case studies

### [Adding a web admin to an existing WPF LOB app](/BifrostQL/case-studies/wpf-lob-admin/)

*Meridian Supply Co.* runs a ten-year-old WPF order-management app against SQL Server. The desktop client stays untouched. BifrostQL adds a browser admin beside it with a schema-driven UI, server-populated audit columns, read-only history tables, and hidden internal tables, with no stored procedures and no changes to the existing tables.

### [Two admin sections: application API vs. raw SQL](/BifrostQL/case-studies/two-tier-admin/)

*Brightline Bookings* serves one SQL Server database through one admin portal with two sections. Support staff work in a curated admin backed by the generated GraphQL API, where soft deletes (`soft-delete`, `soft-delete-by`) and audit columns (`populate`) are enforced on the server. On-call engineers get an ops console powered by `_rawQuery` that is role-gated, row-capped, and time-boxed.

### [Multi-tenant field-service SaaS back office](/BifrostQL/case-studies/multi-tenant-saas/)

*Fieldstone* stores every customer's data in one PostgreSQL database, keyed by `tenant_id`. The walkthrough covers tenant scoping with `tenant-filter`, role-gated cross-tenant support access, soft delete with `soft-delete-by`, and server-populated audit columns so client code does not pass a tenant ID.

## Walkthrough structure and related guides

Each walkthrough covers the company and its constraints, the BifrostQL features chosen for them, the server and client setup in build order, and the boilerplate the setup avoids. Every page links to the matching guide or [Configuration Reference](/BifrostQL/reference/configuration/) the first time a feature appears.
