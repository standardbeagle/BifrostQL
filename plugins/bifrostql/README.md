# BifrostQL skills for Claude Code

Skills for teams that build on BifrostQL. They point Claude at the verified reference on the
[BifrostQL site](https://dev.standardbeagle.com/BifrostQL/), not at BifrostQL's source.

| Skill | Use it to |
|---|---|
| `bifrostql-client-contract` | Plan, spec or write a client against a BifrostQL GraphQL API |
| `bifrostql-host-setup` | Set up a host, write metadata rules, pick options and front doors |
| `bifrostql-verify-feature` | Check whether a feature, key or option exists, and in which version |

## Install

```
/plugin marketplace add standardbeagle/BifrostQL
/plugin install bifrostql@bifrostql
```

## What the skills rely on

The reference pages they cite (GraphQL API Contract, Sample Generated Schema, Metadata Key
Reference, Host Options Reference) are generated from BifrostQL's code, and CI fails when a page
drifts. Every site link in these skills is checked against the site's pages by the same test run.
