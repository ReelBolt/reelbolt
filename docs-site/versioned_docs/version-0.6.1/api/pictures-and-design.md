---
sidebar_label: Pictures and design
description: Picture documents, styles and the design system through the public API, with the scopes and permissions each needs.
---

# Pictures, styles and the design system

Picture documents live under `/projects/{projectId}/picture-documents`. They use the `projects.read` and `projects.write` scopes and the same project permissions as the dashboard; a project of another workspace answers 404.

| Operation | Route |
|---|---|
| `pictureDocuments.create` | `POST /projects/{projectId}/picture-documents` (from `sourceFileId`, or blank with `width` and `height`) |
| `pictureDocuments.get` | `GET /projects/{projectId}/picture-documents/{documentId}` |
| `pictureDocuments.canvas.update` | `PATCH /projects/{projectId}/picture-documents/{documentId}` |
| `pictureDocuments.layers.addText` | `POST .../{documentId}/layers/text` |
| `pictureDocuments.layers.edit` | `PATCH .../{documentId}/layers/{layerId}` |
| `pictureDocuments.layers.delete` | `DELETE .../{documentId}/layers/{layerId}` |
| `styles.list`, `styles.save` | `GET /styles`, `POST /styles` (a `styleId` in the body replaces your own style) |
| `pictureDocuments.tools` | `GET .../{documentId}/tools` (the AI tools, whether each is available, and its price) |
| `pictureDocuments.operations.run` | `POST .../{documentId}/operations`; first `POST .../operations/quote` with the same body to get the credits and an `estimateToken`, then send that token with the run (`estimateToken` is required: 400 `ESTIMATE_REQUIRED`) |
| `pictureDocuments.graphics.create`, `.get` | `POST .../{documentId}/graphics` (quote first at `.../graphics/quote`; answers 202 and the graphic is added when done), `GET .../graphics/{graphicId}` |
| `pictureDocuments.look` | `POST .../{documentId}/look` (a priced look at the picture) |
| `pictureDocuments.layers.deleteMany` | `POST .../{documentId}/layers/delete` with `layerIds` (every id is checked first, so an unknown id deletes nothing; if a delete is refused midway the error lists the layers already deleted in `error.deleted`) |
| `pictureDocuments.layers.image` | `GET .../layers/{layerId}/image` streams the layer's pixels (range requests supported) |
| `pictureDocuments.ops.apply` | `POST .../{documentId}/ops`: up to 100 edits as one all-or-nothing batch (`projects.write`). `baseRevision` is required; a stale one answers a revision conflict and changes nothing. The receipt carries the new revision, one line per step and `inverse`; send the inverse as a new batch to undo |
| `pictureDocuments.check` | `GET .../{documentId}/check`: free structural check (off-canvas or tiny text, unreadable contrast, hidden or empty layers) (`projects.read`) |
| `pictureDocuments.list`, `.duplicate`, `.delete` | `GET /projects/{projectId}/picture-documents` (pages by `limit`, default 50 and at most 200, and `cursor`; answers `{data, nextCursor}`), `POST .../{documentId}/duplicate`, `DELETE .../{documentId}` |
| `pictureDocuments.layers.addFromFile` | `POST .../{documentId}/layers/from-file` |
| `pictureDocuments.layers.matte.set`, `.delete` | `PUT` and `DELETE .../layers/{layerId}/matte` |
| `pictureDocuments.subjects.cutOut` | `POST .../{documentId}/subjects`; quote first at `.../subjects/quote` (`runs.execute`) |
| `pictureDocuments.exports.create`, `.list` | `POST` and `GET .../{documentId}/exports`; the list pages like the pictures list (`limit`, `cursor`, `{data, nextCursor}`), and an export whose file is not available to read shows no file id |
| `files.pictureUsage` | `GET /projects/{projectId}/files/{fileId}/picture-usage` |
| `projects.designSystem.save` | `POST /projects/{projectId}/design-system/drafts` creates an unapproved draft |
| `projects.designSystem.save` | `POST /projects/{projectId}/design-system/drafts` creates an unapproved draft |
| `projects.designSystem.get` | `GET /projects/{projectId}/design-system` |
| `projects.designSystem.changes.list` | `GET /projects/{projectId}/design-system/changes` |
| `projects.designSystem.changes.decide` | `POST /projects/{projectId}/design-system/changes/{changeId}/decision` |

Paid picture routes (AI operations, cut-outs, designed graphics) use the `runs.execute` scope, the one that already spends credits. They answer 402 `INSUFFICIENT_CREDITS` when the workspace cannot pay, 429 `GRAPHIC_RATE_LIMITED`, 409 `GRAPHIC_NOT_REVISABLE`, and 409 `ESTIMATE_STALE` when the quote no longer matches. Sending a project's avatar or object pictures to an AI service is never allowed over the API: such a call is refused 403 `MEDIA_EGRESS_NOT_ALLOWED` until the project allows it in the app.

A key limited to specific projects reaches only the styles of those projects. Saving a style with that key must pin it to a project (`projectId`): an unpinned style is answered 400 `invalid_request`, and a `projectId` outside the key's project list is answered 404 `not_found`.

A refusal keeps the editor's code and message. Deciding a design change accepts `reject`; `approve` is answered 403 `HUMAN_APPROVAL_REQUIRED` because a brand change is approved by a person on the Design system page.

