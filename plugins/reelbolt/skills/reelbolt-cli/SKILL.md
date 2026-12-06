---
description: Use the reelbolt command line for ReelBolt projects, files, timelines, workflows, runs, outputs and webhooks. Use when the session hook says the CLI is compatible, or run the check below first when no hook line is present.
allowed-tools: Bash(reelbolt *)
---

# ReelBolt CLI

No hook line in this session: run `reelbolt doctor --json` first. Use the CLI only when its
`compatible` field is `true`; otherwise use the ReelBolt MCP tools.

Sign in with `reelbolt auth login`; the scopes should include `docs.read`. `doctor` does not check
scopes: `reelbolt auth status` shows the granted scopes, and a call that lacks one is refused with
the scope it needs.

## On the CLI (public API)

Projects, files, timelines, media, workflows, runs, outputs, webhooks, picture documents, styles, voices, pronunciations, sound effects, the avatar library. Any other public
operation is reachable with `reelbolt api list` and `reelbolt api call`.

## Stays on MCP tools

Design system, avatars (people, objects, clips), marketplace, social, change requests, history. Check `reelbolt api list` first: a capability with a public operation belongs on the CLI.

## Rules

- Files for `--body @path` and `--file` must sit inside the payload root, which you set with `--payload-root` (the CLI refuses without it).
- Never print, echo or log a token.
- A refusal (stale revision, budget, consent) is final: report it, do not work around it.
