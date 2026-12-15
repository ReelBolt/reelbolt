# Local editor: acceptance run against the real engine

This is the plan for the end-to-end run of the local editor against `reelbolt-engine serve --ui`. It exercises the routes in [`local-editor-contract.md`](local-editor-contract.md) with the real engine instead of the contract stub. No test code exists yet; this page fixes what each step does, which routes it hits and what it asserts, and lists the spec files.

## Setup

- A scratch project folder with two short clips (the two files from `web/scripts/make-contract-media.mjs`, copied in) and one edit timeline that places them back to back. The timeline is created through the engine's own route, not by writing a file.
- `reelbolt-engine serve --root <folder> --ui web/.local-editor-out --port 0`. The run reads the handshake line, sets the `reelbolt_engine_token` cookie on a fresh browser context, and opens `/app/editor/local/?project=<id>&timeline=<id>`.
- Browsers: Chromium for every spec; WebKit for the open and play specs, because the viewer's decode path differs there.
- Every spec starts its own engine and folder, so the specs can run in parallel.

## Steps

| Step | Routes hit | Assertion |
| --- | --- | --- |
| 1. Open | `GET /app/editor/local/`, `GET /api/v1/local/capabilities`, `GET .../edit-timelines/{t}`, `GET .../media`, `GET .../files`, `GET .../media/{ref}/derivatives`, `POST .../media/derivatives/request` (202), `GET .../media/{ref}/filmstrip`, `GET .../media/{ref}/analysis`, `GET /api/v1/editor/preferences`, `GET /api/v1/workflows/events` | The timeline name is in the header, both clips are on the track, both sources are in the pool with their probe data, no error panel is shown, and the page made exactly one `derivatives/request` per source with `timeline-open`. A request without the cookie answers `401` and the page shows no editor. |
| 2. Play | `GET .../files/{id}/media` with `Range: bytes=0-`, then further ranges | The first request is answered `206`, the viewer's current time advances while it plays, and the picture is not a flat colour (a pixel read of the viewer at two times differs). |
| 3. Edit | `PATCH .../edit-timelines/{t}` | Trimming the first clip by ten frames sends one PATCH with `baseRevision` 1, the save chip reads "Saved", the answer's `revision` is 2, and the timeline length is ten frames shorter. |
| 4. Undo | `PATCH .../edit-timelines/{t}` | Undo restores the length and sends a PATCH with `baseRevision` 2; the answer's `revision` is 3 and the document equals the one fetched in step 1. Redo applies the trim again (`revision` 4). |
| 5. Save and reload | `PATCH`, then `GET .../edit-timelines/{t}`, `GET .../history`, `GET .../versions` | After a hard reload the timeline shows the trim, `revision` equals the last PATCH answer, the history panel lists the saves in order, and no edit is lost when the reload happens within a second of the last edit. |
| 6. Stale save | `PATCH` answering `409` | A second tab saves first. The first tab's next PATCH is answered `409 { currentRevision }`, the editor fetches the timeline again, keeps its unsaved edit on top of it and saves without a second manual step; neither tab ends with a lost edit. |
| 7. Render | `POST .../render` (202), `GET .../renders` (polled), `GET /api/v1/workflows/events`, `GET .../files/{outputFileId}/content` | The render row goes `Queued`, `Running`, `Passed`; polling stops when it passes; the output file answers `206` for a range, has the timeline's length within one frame and the trimmed length, and the "Open in project files" action names a file that exists in the folder. A render of a source that was removed from the folder ends `Failed` with one plain sentence in `errorMessage`. |
| 8. Capabilities | `GET /api/v1/local/capabilities` | With the real engine's list, each feature the engine reports as unavailable is absent from the page: no AI tools button, no review-page link, no back link, and none of the requests listed in section 2.4 of the contract is made. A stopped engine shows the `LOCAL_CAPABILITIES_UNAVAILABLE` panel and Retry works once the engine is back. |
| 9. Phone | the same routes as steps 1, 3 and 5 | At 390 by 844 with touch, the editor opens, one edit is saved and survives a reload, and the overflow menu has no AI tools item when `ai-helpers` is unavailable. |
| 10. Static serving | `GET /app`, `GET /app/editor/local`, `GET /app/_next/static/**`, a path with `..` | `/app` and the slashless page answer `308` with the query kept; hashed files carry `immutable`, pages carry `no-store`; the escape attempts answer `403` or `404` and never a file. |

## Spec files to add

All under `e2e/tests/local-editor/`, with one config, `e2e/playwright.local-editor.config.ts`, that starts the engine in a global setup and does not need the docker stack.

| File | Steps |
| --- | --- |
| `open-and-play.spec.ts` | 1, 2 (Chromium and WebKit) |
| `edit-undo-save.spec.ts` | 3, 4, 5 |
| `stale-save.spec.ts` | 6 |
| `render.spec.ts` | 7 |
| `capabilities.spec.ts` | 8 |
| `phone.spec.ts` | 9 |
| `static-serving.spec.ts` | 10 (plain HTTP, no browser) |
| `helpers/engine.ts` | starts and stops the engine, creates the folder and timeline, returns the URL and cookie |

The contract stub and its fixtures stay the offline check for the editor's own tests; the acceptance run is the only place the real engine is involved.

## The lighter-copy flow of the release dry-run

`web/local-editor/e2e/derivatives-flow.mjs` runs in the release workflow as `e2e-editor-derivatives`, on every event, against the engine archive and the exported editor the same run built, with `ffmpeg` installed from the same script the analysis flow uses. It makes a 1080p video with sound, a 10-bit HLG video, an MPEG-4 file with PCM sound, a WAV file and a file `ffmpeg` cannot read, puts them on a timeline and checks, in a headless browser against the real engine: the viewer's "Preparing preview" appears and ends within two minutes; every kind of every file ends ready, failed with a `DERIVATIVE_` code or not needed with its code; the unreadable file shows "Preview failed" with its code; the proxies are H.264 `yuv420p` files and the viewer fetched one; play and scrub move the timecode; a reload and an engine restart write no derivative file again; a changed file has its proxy written again; a deleted file has its folder removed and answers `404 not_found`.

## What the run does not prove

Windows and WebView2, packaged builds, the auto-update path, and the green-frame behaviour on WebKit engines other than Playwright's build. Each needs its own check on that platform.
