---
name: reelbolt-cli
description: Decide between the reelbolt command line and the ReelBolt MCP tools, and use the CLI for bulk uploads, downloads, render loops and scripted work. Use when a session hook line mentions the CLI, when the user has many files to move, or before a repeated or scripted ReelBolt task.
allowed-tools: Bash(reelbolt *)
---

# ReelBolt CLI or MCP

The `reelbolt` command line talks to ReelBolt's public API. MCP reaches more of ReelBolt; the CLI is
faster for bulk and scripted work. Choose per task.

## 1. Detect it

Run `reelbolt doctor --json` (or `command -v reelbolt` to see whether it exists). Use the CLI only
when the report says `compatible: true`. A session hook may already have said so; if a hook line is
present, trust it and skip this step. `doctor` also lists the granted scopes; a call that lacks one
is refused with the scope it needs.

## 2. When the CLI is better

- **Bulk or large uploads:** `reelbolt files upload <path> --project <id>`, once per file, in a loop.
- **Downloads and links:** `reelbolt outputs link`, `reelbolt runs outputs`.
- **Verify, render and fetch loops:** `reelbolt timelines check`, `reelbolt timelines render`,
  `reelbolt renders watch <execution> --project <id> --timeline <id>`, `reelbolt timelines renders-get`.
- **Watching a run:** `reelbolt runs watch <run> --project <id>`.
- **Scripting:** `--json` wraps the result in an envelope, `--quiet` prints only the ids a caller
  needs, `--dry-run` prints the request with secrets redacted and sends nothing.
- **Anything repeated over many files.**

Run `reelbolt <topic> --help` and `reelbolt <topic> <action> --help` for the options of a command.
`reelbolt api list` shows every operation the server offers and `reelbolt api call <operation>` runs
any of them.

The CLI is pre-approved for this skill, so the same rule as for MCP applies: say what a write, a delete,
an upload or a paid run will do and get an explicit yes first. That includes `api call`. Set
`--payload-root` to the folder the user is working in, never `$HOME` or `/`.

## 3. When MCP is better

Editor staging and the timeline analysis anchors, the picture editor, the design system, avatars,
the marketplace, social, and anything outside the public API. Check `reelbolt api list` first: a
capability that has a public operation can go on the CLI.

## 4. When the CLI is not installed

Tell the user once per session, in one sentence, that the ReelBolt CLI speeds up bulk uploads,
downloads and scripted renders, and point them to the install guide at
https://reelbolt.ai/docs/cli/install. Say plainly:

- Linux and macOS: `curl -fsSL https://reelbolt.ai/install.sh | sh`
- Windows (PowerShell): `irm https://reelbolt.ai/install.ps1 | iex`
- The script checks the release's signed `SHA256SUMS` and the file's checksum and installs nothing
  if either fails. To pin a version, check the download by hand, or use Go
  (`go install github.com/ReelBolt/reelbolt/cli/cmd/reelbolt@vX.Y.Z`), see the install guide.
- The user runs the command, not you: do not install it yourself.
- It needs the deployment's public API to be switched on.

Then carry on over MCP and do not ask again.

## 5. Sign-in and scopes

Sign in with `reelbolt auth login` (browser, `--device` for a machine without one, or `--api-key`).
The default scopes it requests are `projects.read`, `projects.write`, `files.read`, `files.write`,
`workflows.read`, `workflows.write`, `runs.read`, `runs.execute`, `outputs.read`, `timelines.read`
and `timelines.write`. `reelbolt auth status` shows what was granted.

## Rules

- Files for `--body @path` and `--file` must sit inside the payload root, which you set with
  `--payload-root` (the CLI refuses without it).
- Never print, echo or log a token.
- A refusal (stale revision, budget, consent) is final: report it, do not work around it.
