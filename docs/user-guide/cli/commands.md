---
title: Commands by topic
sidebar_position: 3
description: How the reelbolt commands are named, with the timeline, media, video event and workflow commands and what to expect when something changed on the server.
---

# Commands by topic

Every operation of the [API](../api/index.md) has a command: `reelbolt <topic> <action> [options]`. Run `reelbolt <topic> --help` to see the actions of a topic, and `reelbolt <topic> <action> --help` for its options, an example and the permissions it needs.

## How the names work

- The topic is the first word: `projects`, `files`, `timelines`, `pictures`, `media`, `workflows`, `runs`.
- A longer action is written with hyphens: `reelbolt timelines ops-apply`.
- An id is an option named after what it is: `--project`, `--timeline`, `--workflow`. Add `-id` if you prefer: `--project-id`. A file id is `--file-id`, because `--file` reads a request from a file.
- A request body comes from `--file`, `--stdin` or `--body`. Use `--file` for large bodies; the file must sit inside the folder given by `--payload-root`, which is required for file bodies.

## Targets

By default the command line talks to the hosted ReelBolt server. A named target can point it at the hosted service or at a local engine on your computer. `reelbolt target list`, `add`, `use` and `remove` manage them; `--target` or `REELBOLT_TARGET` picks one for a single command. See [Run ReelBolt on your own machine](../local-engine.md) for both, including the local engine's own commands (`reelbolt engine start`, `status`, `logs` and `stop`) and what it does not serve.

## Timelines

- `reelbolt timelines get --project <id> --timeline <id>` shows a timeline and its revision.
- `reelbolt timelines ops-apply --project <id> --timeline <id> --file ops.json` applies edits. The file must say which revision you read (`baseRevision`). If someone changed the timeline since, the command stops with the code `STALE_REVISION` and the current revision, and exits with 4. Read the timeline again and retry.
- `reelbolt timelines render` starts a render and `reelbolt renders watch <execution> --project <id> --timeline <id>` follows it.

## Media

- `reelbolt media beats --project <id> --media-ref <ref>` returns the beats of a clip. If the clip has not been analysed yet it stops with `analysis_not_ready` and exits with 4. Try again later; the command does not wait.
- `reelbolt media events-list` and `reelbolt media events-window` read video events.

## Pictures

The topic is `picture-documents`; `picture` and `pictures` work too.

- `reelbolt pictures list --project <id>` lists the pictures of a project, newest first. It takes `--limit` (default 50, at most 200) and `--cursor`; when there are more, the answer carries `nextCursor`, and you pass it as `--cursor`. `reelbolt pictures exports-list` pages the same way.
- `reelbolt pictures ops-apply --project <id> --document <id> --file ops.json` applies up to 100 edits as one change that either all happens or does not happen. The file must say which revision you read (`baseRevision`). The answer includes `inverse`; send it as the next `ops-apply` body to undo the batch. Like other body files, it must sit inside `--payload-root`.
- `reelbolt pictures check --project <id> --document <id>` is a free check for text that is off the canvas or hard to read, and hidden or empty layers.
- Other verbs: `create`, `get`, `canvas-update`, `duplicate`, `delete`, `layers-add-text`, `layers-add-from-file`, `layers-edit`, `layers-delete`, `layers-delete-many`, `layers-image`, `layers-matte-set`, `layers-matte-delete`, `exports-create`, `tools`, `look`, `operations-quote`, `operations-run`, `subjects-quote`, `subjects-cut-out`, `graphics-quote`, `graphics-create` and `graphics-get`. Run a quote verb before its paid counterpart.
- `reelbolt files picture-usage --project <id> --file-id <id>` says how many pictures show a file's photo.

## Workflows

- `reelbolt workflows get` reads a workflow and `reelbolt workflows update` saves changes to it.

## If a command is missing

A newer server can offer operations this version does not know yet. `reelbolt api list` shows every operation the server offers, and `reelbolt api call <operation>` runs any of them. `reelbolt doctor` says whether the commands your tools rely on exist on the server.
