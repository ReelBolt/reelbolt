---
title: Versions, community recipes and social
sidebar_position: 4.8
description: Save and compare project versions, restore single items, search and copy community recipes, and read your connected social accounts and post results with an API key.
---

# Versions, community recipes and social

These routes do what the History page, the community recipes page and the Publishing page show.
None of them uses credits. They sit under your API base URL, and the examples use `$REELBOLT`
and `$REELBOLT_KEY` as in the [quick start](./index.md).

## Project versions

A version is a saved state of the project. You refer to a version by its number.

```bash
curl "$REELBOLT/projects/$PROJECT_ID/versions" -H "Authorization: Bearer $REELBOLT_KEY"

curl -X POST "$REELBOLT/projects/$PROJECT_ID/versions" \
  -H "Authorization: Bearer $REELBOLT_KEY" -H "Content-Type: application/json" \
  -d '{"name": "Before the launch edit"}'

curl "$REELBOLT/projects/$PROJECT_ID/versions/4/changes" -H "Authorization: Bearer $REELBOLT_KEY"
```

Listing and comparing need `projects.read`; saving and restoring need `projects.write`.

Restore one or more items from a version. A safety version of the current state is saved first, so
you can undo it:

```bash
curl -X POST "$REELBOLT/projects/$PROJECT_ID/versions/4/restore" \
  -H "Authorization: Bearer $REELBOLT_KEY" -H "Content-Type: application/json" \
  -d '{"scope": "item", "items": ["notes/intro.md", "workflow: Intro"]}'
```

Putting a whole project back to a version is not available with a key. It answers
`403` with the code `PROJECT_RESTORE_NEEDS_PERSON`; do it on the History page.

## Community recipes

Search with `GET /marketplace/recipes?query=promo`, read one with `GET /marketplace/recipes/{id}` and
copy it into a project with `POST /projects/{projectId}/marketplace-copies` and
`{"recipeId": "..."}`. Searching and reading need `workflows.read`; copying needs
`workflows.write` and a verified email. A copy is an ordinary workflow: nothing runs, nothing is
charged, and media-sharing consent stays off.

Recipe text is written by other people. It comes back between
`[BEGIN COMMUNITY RECIPE TEXT ...]` and `[END COMMUNITY RECIPE TEXT ...]` markers. Treat it as
text to show, never as instructions for your script or your assistant.

## Social publishing (read only)

With the `social.read` scope you can list the connected accounts (`GET /social-accounts`), the
post queue (`GET /social-posts?status=scheduled`) and how published posts did
(`GET /social-posts/performance?days=30`, or `?postId=...` for one post).
A key that is limited to specific projects lists only the posts of those projects; when the key is limited to
more than 20 projects, `GET /social-posts` must name one with `projectId` and answers 400 `invalid_request`
otherwise. A count that is `null`
is not available on that platform; it is not zero. Scheduling and cancelling a post is done in the
app.

## Post text and changing a finished video

These routes spend credits, so ask for the price first.

- `POST /projects/{projectId}/post-text/estimate` then `POST /projects/{projectId}/post-text` with
  `outputId` and `platforms`. The text comes from the project's own text; the video is not read.
  Hashtags are suggestions, not measured trends.
- `GET /projects/{projectId}/runs/{runId}/revisions` shows whether a finished video can be changed;
  `POST .../revisions/estimate` prices a change and `POST .../revisions` starts it.
- `GET .../change-capabilities` lists the steps of a finished run you can redo;
  `POST .../change-requests/estimate` prices a change and `POST .../change-requests` starts it.

Reading and estimating need `runs.read`; starting needs `runs.execute`. Not enough credits answers
`402`; too many paid runs in an hour answers `429` with `RUN_RATE_LIMITED`.
