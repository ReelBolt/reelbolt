# Engine binary

## ReelBolt.Engine.Core

`inference/src/ReelBolt.Engine.Core` is a plain net10.0 class library with no database, cloud or
provider dependencies. It holds everything the standalone engine needs to read, change, render and
analyse a video, and it is the base the engine binary is built on.

It contains:

- The edit-timeline document and the logic around it (`Editing/**`): the model, validator, ops
  applier, flattener, cut planning, colour, interchange, proposals and the JSON schema, plus the plain
  types that code needs (the editing enums, `OutputSchemas`, the video-analysis artifact, the
  `VideoEvents` readers and the step-config records for video compile, analyze, extract and timeline
  render).
- The renderer (`Services/Video/TimelineRender/**` and its filter builders), the ffmpeg and ffprobe
  runner (`FfmpegVideoToolRunner`) and the media probe (`FfprobeMediaProbe`).
- The provider-free analysis passes: shot detection, silence detection, audio extraction, the frame
  grid, keyframe and sharpness samplers, the frame signal sampler and event detector, the beat probe,
  and chroma and planar tracking. Each takes a plain `VideoEditingOptions` in its constructor, not an
  options wrapper, so the engine binary can build it without a dependency container. The hosted
  service builds them through factories that read the configured options.

What stays in the hosted workflow engine: everything that calls a model or a cloud service. That is
the inference providers, transcription, vision captioning, the event describer (`EventDescriber`),
segmentation and its clients, `ObjectTrackingService` and `VisionObjectLocator`, and the
object-store region cache (`ObjectStoreRegionCache`). Core exposes interfaces for the places where
the hosted service plugs in.

### Namespaces

Moving files changed the assembly only. Every type keeps its namespace (`ReelBolt.Shared.Editing.*`,
`ReelBolt.Shared.Workflows`, `ReelBolt.Shared.Data.Models`, and so on), so call sites did not change.
`ReelBolt.Shared` references `ReelBolt.Engine.Core`; Core never references Shared.

### Dependency allowlist

Core may reference only the .NET base class library (`System.*`, `netstandard`, `mscorlib`) and
`Microsoft.Extensions.Logging.Abstractions`. No Entity Framework, Npgsql, AWS, MassTransit, model
provider SDKs, data protection or ASP.NET Core. `EngineCoreDependencyTests` in
`inference/tests/ReelBolt.Engine.Core.Tests` fails if the Core assembly references anything else.

### Entity types

Database-mapped entities stay in `ReelBolt.Shared`. Where Core needs a fact from one, it depends on a
small interface instead: `ICompileEncodeSource` is implemented by `WorkflowStep`, and the app cost
class names live in `AppCostClassNames` in Core while `AppCostClass.Derive` stays in Shared.

## Protocol

`reelbolt-engine rpc` serves JSON-RPC 2.0 over stdin and stdout. Each message is framed LSP-style: a
`Content-Length: <bytes>` header, a blank line, then the UTF-8 JSON body. Stdout carries protocol
messages only; every log line goes to stderr. A message larger than 16 MiB is refused with the error
code `ENGINE_MESSAGE_TOO_LARGE` and the session ends.

The connection is bidirectional. Either side can send requests and notifications, and a response is
matched to its request by `id`. Requests run concurrently, so a slow request does not hold up a fast
one. `job.cancel` with `{id}` cancels the in-flight request that has that id; that request answers
`ENGINE_CANCELLED`.

| Method | Params | Result |
|---|---|---|
| `initialize` | `{hostName, scratchRoot, fontFile, captionFontsDir, threads, ffmpegPath?, ffprobePath?, protocolVersion?}` | `{engineVersion, protocolVersion, rendererVersion, capabilities[]}` |
| `timeline.validate` | `{document}` | `{ok, errors[{path, message}]}` |
| `timeline.applyOps` | `{document, ops[]}` | `{document, inverse[]}` |
| `render.timeline` | `{document, config, assets, outputPath, clearance, insertResolutions?, progressToken?, revision?, segmentationMasks?}` | the render report: the same fields the hosted render step reports, plus `outputPath`, `outputSha256` and `invocations` |
| `media.probe` | `{path}` | the probe of the file: `{durationSec, fpsNum, fpsDen, width, height, videoCodec, audioCodec, audioChannels, ...}` |
| `analysis.run` | `{path, passes[], options?}` | `{passes: {<pass>: {ok, version, result} or {ok: false, version?, code}}}` |
| `job.cancel` | `{id}` | null |
| `shutdown` | none | null; the engine exits after answering |

`timeline.validate` and `timeline.applyOps` answer before `initialize`. `media.probe` and `analysis.run` need it first and answer `ENGINE_NOT_INITIALIZED` otherwise. `initialize` may be sent once per engine: a second one answers `ENGINE_ALREADY_INITIALIZED` and changes nothing, so the settings an analysis uses cannot change while it runs. To change settings, start a new engine.

### Initialize checks

`initialize` takes one more optional path, `outputRoot`, with the same trust rules as `scratchRoot` except that it must already exist (the engine never creates it): an absolute existing directory, not a link, owned by the user running the engine, not writable by group or others, with trusted parent folders. A bad one is refused with `ENGINE_INVALID_PARAMS` and `data.field` `outputRoot`.

`initialize` validates the paths it is given and refuses a bad one with `ENGINE_INVALID_PARAMS` and the field name in `data.field`:

- `scratchRoot` must be an absolute path, and it must not be the filesystem root, a home folder or a folder that contains one (`ENGINE_INVALID_PARAMS`). The engine only ever clears a directory it created or adopted. If the directory does not exist, the engine creates it (the parent must exist) with owner-only permissions. If it exists, it must not be a symbolic link, must be owned by the user running the engine (Linux and macOS) and must not be writable by group or others. An existing directory is adopted only when it is empty, or when it already carries the engine marker file `.reelbolt-engine-scratch`. Adopting writes that marker (a small JSON file with the layout version, a random engine id and the creation time) and holds an exclusive lock on it for as long as the engine runs. A non-empty directory with no marker is refused with `ENGINE_SCRATCH_NOT_EMPTY` and nothing in it is touched. A marker that is not valid, is a link, or has a different layout version is refused with `ENGINE_SCRATCH_MARKER_INVALID`. A scratch root that another engine holds is refused with `ENGINE_SCRATCH_IN_USE`, and the first engine's files are left alone. The lock is released when the engine shuts down or exits.
  `scratchRoot` must be absolute and must not contain `.` or `..` components; a relative path or one with those components is refused with `ENGINE_INVALID_PARAMS`. The engine never uses `realpath` to repair a path. On Linux it walks the path from `/` one component at a time with a no-follow, directory-only `openat`, holds the handle of each folder, and checks that handle: the owner must be root or the user running the engine, and the folder must not be writable by group or others unless it has the sticky bit. A missing parent folder, a symbolic link among the parent folders (whether it leads somewhere trusted or not), or a folder that fails the owner or mode check is refused with `ENGINE_SCRATCH_PARENT_UNTRUSTED`, and `data.folder` and `data.reason` say which folder and why. The engine never creates a parent folder. Only the last component can be created: with `mkdirat` on the verified parent handle, mode 0700, failing if the name already exists, and the new directory is then checked on its own handle (a real directory, owned by the caller, mode 0700, empty). The root handle the engine keeps comes from this walk, not from opening the path again. A symbolic link planted at the last component, to a directory or to nowhere, is refused with `ENGINE_INVALID_PARAMS`.
  On macOS the engine checks each parent folder by path before use (it refuses a missing parent, a symbolic link, and a parent that fails the owner or mode check), creates a missing root with one `mkdir` that fails if the path exists, and then checks that the new directory is owned by the caller, mode 0700 and empty; it holds the marker lock through the file instead of a handle. Between a path check and its use a folder could be swapped, and clearing is by path; this race is not closed on macOS. Windows is supported on x64 only: on an arm64 or x86 system or process, including x64 emulation on arm64, `initialize` refuses with `ENGINE_PLATFORM_NOT_SUPPORTED` and `data.field` `scratchRoot`. On Windows the engine walks the path with handles, as on Linux, and checks owners and access lists instead of mode bits (see below). For the scratch root, use a private per-user location (for example a folder under the user's own application data), never `/tmp` or another shared folder.
  The engine works only inside `work` under the scratch root, and the seeded analysis passes work in `analysis` beside it (each request removes its own step directory; `analysis` is never cleared as a whole). On Linux it holds an open, no-follow handle of the root for its whole life, takes the lock through that handle, and clears `work` with `unlinkat` and `openat` calls relative to the handle, so a link, or a root swapped for another directory after creation, cannot redirect a delete. Before each analysis it checks that the path still names the directory it opened and that the marker is still the file it locked; if not, the call fails with `ENGINE_SCRATCH_LOST` and nothing is cleared. The analysis tool then creates its short-lived scratch entries under `work` by path (it only adds names it generates itself, and removes only those). On macOS the engine falls back to path-based creation, locking and clearing, because this build has no verified handle-relative primitives there; the marker, the empty-or-marked rule, the lock and the ancestor checks still apply. On Windows the engine opens the drive root and then every component with `NtCreateFile` relative to the previous handle, with `FILE_OPEN_REPARSE_POINT` so a symbolic link or junction is never followed, and refuses a reparse point on any component (`ENGINE_SCRATCH_PARENT_UNTRUSTED` for a parent, `ENGINE_INVALID_PARAMS` for the last component). A UNC, device (`\\.\`), drive-relative, reserved-name or alternate-stream path is refused with a named `WINDOWS_*` code in `data.pathCode`, and so is a path on a network drive. The owner of each parent folder must be the user running the engine, the owner of the engine's token, Administrators, SYSTEM or TrustedInstaller, and its access list must not allow any other principal (Users, Everyone, Authenticated Users, another account) a write, delete-child, change-permissions or take-ownership right. The one exception, for parent folders only, is the Unix sticky equivalent: other principals may be allowed to add files and sub-folders and nothing else (the access list of a drive root such as `C:\` allows Authenticated Users to add sub-folders). Entries that only apply to children (inherit-only) are not counted, deny entries are never credited, an object without an access list is refused, and a parent whose owner or access list cannot be read is refused. A folder on a volume without access lists (FAT, exFAT) therefore cannot hold a scratch root. A missing root is created by `NtCreateFile` on the verified parent handle with a protected, owner-only access list (one entry for the user, no inherited entries) and that list is read back and checked; an existing root must be owned by the user running the engine or the owner of its token, must have a protected access list, and must allow no principal other than the user, the token owner, SYSTEM and Administrators any access at all, read-only included (CREATOR OWNER only as an inherit-only entry, OWNER RIGHTS only for read-control; there is no create-only exception for the root, only for its parent folders). An elevated administrator's token owner is Administrators, so the owner check accepts either the user or the token owner, for a created root as well as an existing one; the created root still has the single protected full-control entry for the user alone. The same rule applies to `outputRoot`. The engine keeps the root handle with `FILE_SHARE_READ` and `FILE_SHARE_WRITE` but not `FILE_SHARE_DELETE`, so while the engine runs the root (and, because it holds a handle inside them, its parent folders) cannot be renamed, deleted or swapped. The marker is opened relative to the root handle with no sharing (`FileShare.None`), so another engine gets `ENGINE_SCRATCH_IN_USE` and nobody can delete, replace or read the marker while it is held. Before each analysis the engine compares the volume serial number and file id of the root and of the marker, as it holds them, with what the path names now; a difference fails the call with `ENGINE_SCRATCH_LOST`. Because the handles above are held without share-delete, a rename or swap of the root or an ancestor, a delete or replace of the marker, and a read of the marker are refused by the operating system itself (a sharing violation), so `ENGINE_SCRATCH_LOST` cannot be reached on Windows by renaming or swapping while the engine runs; that sharing violation is the Windows protection. It is proved by the Windows tests `A_claimed_root_cannot_be_renamed_deleted_or_swapped_while_the_engine_holds_it` (rename of the root, delete of the root, rename of an ancestor), `The_marker_cannot_be_deleted_replaced_or_read_while_the_engine_holds_it` and `The_windows_claim_clears_the_work_folder_by_handle_and_never_follows_a_junction_or_a_swapped_name` (a junction put in place of `work` is replaced, never followed). `work` is cleared with handle-relative opens (`FILE_OPEN_REPARSE_POINT`, then a delete disposition on the handle, ignoring read-only), so a link or junction inside it is removed itself and never followed, and a link or file named `work` is removed and replaced by a folder. The engine, not the analysis tool, clears `work` (`BridgeClearsWork` is false, as on Linux). `fontFile`, `captionFontsDir`, `ffmpegPath`, `ffprobePath` and `outputRoot` get the same owner and access-list rules (an output root must be private as described above, and its parent folders are checked like those of the scratch root). This is implemented and its decision rules are unit tested on Linux; it has not run on a Windows runner yet.
- `fontFile` must be an absolute path to an existing regular file, and `captionFontsDir` an absolute path to an existing directory. Both must be owned by root or the user running the engine and must not be writable by group or others. On Windows the owner must be the user, Administrators, SYSTEM or TrustedInstaller and no other principal may have a write right.
- `ffmpegPath` and `ffprobePath`, when given, must be absolute paths to regular executable files owned by root or the user running the engine, not writable by group or others, in a folder that passes the same check (no group or other write, unless sticky). The engine never searches `PATH` for a tool named in a request; when they are absent it follows the [packaged-install rule](#packaged-installs), and outside a packaged install uses `ffmpeg` and `ffprobe` from `PATH`, as `doctor` does. That fallback to `PATH` is a known weakness for a host that cannot trust its `PATH`; such a host should always pass both paths.

`rendererVersion` is the renderer's own version string. `capabilities` lists `media.probe`, `analysis.run` and one `analysis.pass.<name>` entry for each analysis pass that works.

### Media methods

`media.probe` and `analysis.run` take an absolute `path` to a regular file. A relative path, a directory, a symbolic link (including a loop), a device, a pipe, a socket or a missing file is refused with `ENGINE_INVALID_PARAMS` and `data.field` set to `path`. The probe and the passes run ffmpeg and ffprobe with an argument list (no shell) and the same input format and protocol allowlist the hosted service uses, so a playlist or a file that names other files is not opened as one. For `media.probe`, a file that cannot be read as media answers `ENGINE_MEDIA_FAILED`; `analysis.run` instead reports `PASS_FAILED` for each pass. The path is checked and then opened again by the tool, so a file swapped in between could be read; the engine only reads it, and this residual risk is low.

`analysis.run` runs each pass named in `passes` in order and reports each one on its own, so one pass that does not apply never fails the others. The passes are `silence`, `shots`, `frameGrid`, `beats` and `events`; their `result` has the same JSON shape as the matching result of the analysis the hosted service stores, and `version` names the pass version. A pass that did not produce a result has `ok: false` and a `code`: `NOT_APPLICABLE` (the file has no audio or no video), `PASS_FAILED` (including a file that cannot be read as media) or `SCRATCH_UNAVAILABLE`.

The passes `chroma` and `feature` are seeded: they need the host to say what to track, in an entry of the `options` object. `chroma` takes `{"color": "green"|"blue"|"magenta"}` plus optional `gridWidth`/`gridHeight` (`0` = derive from the source's aspect; otherwise 64..640 and 36..360), `sampleFps` (`0` = the source rate or an exact divisor of it; otherwise 0.5..30), `maxSampleFrames` (10..20000), `minAreaRatio`, `minTrackSeconds`, `maxRegions`, `maxPlatesPerFrame`, `measureCurvature` and `solveChromaKey`; it answers `{"regions": [...]}` where each region is the insert-region track the hosted analysis stores (`method: "chroma"`). `feature` takes `{"seeds": [{"region": {x0..y3}, "atSec"?, "label"?}], "sampleFps"?, "maxSide"?, "maxTracks"?}`; every seed is a placed region (the engine never calls a vision model, so a seed without a region is refused), `label` is at most 200 characters, and the answer is `{"regions": [...], "degraded": bool, "reason"?}` with `method: "feature"`.

Every seeded region carries the artifact identity the hosted per-source merge gives it: a contiguous `r{n}` id across the passes of one call (chroma's regions are numbered before feature's, whatever order they were requested in), `sourceIndex: 0`, and `shotId` = `s{n}` of the owning shot when `shots` was also requested (null otherwise). A host combining several sources renumbers the regions, exactly as the hosted executor does. Both passes run the same first-party tracking code as the hosted analysis, so the same source and seed produce the same tracks. A seeded pass requested without its `options` entry answers `PASS_NOT_AVAILABLE`. An `options` entry for a pass that was not requested, an unknown entry, or a value outside the ranges above is refused with `ENGINE_INVALID_PARAMS` and `data.field` naming it; no value is silently clamped, and `options` entries are refused for every non-seeded pass.

`job.cancel` on a running `analysis.run` stops the passes and kills the ffmpeg processes they started; the request answers `ENGINE_CANCELLED`.

`protocolVersion` is currently 1. A host that sends a `protocolVersion` the engine does not speak gets
an error whose `data.code` is `ENGINE_PROTOCOL_MISMATCH`. `capabilities` lists only the methods that
are implemented.

Errors use the JSON-RPC error object, with a stable name in `data.code`: `ENGINE_PARSE_ERROR` (-32700), `ENGINE_INVALID_REQUEST` (-32600),
`ENGINE_METHOD_NOT_FOUND` (-32601), `ENGINE_INVALID_PARAMS` (-32602), `ENGINE_BAD_FRAMING` (-32700), `ENGINE_BUSY` (-32000; more than 64 requests and notifications in flight), `ENGINE_OPS_REFUSED` (with `data.reason` and `data.op`),
`ENGINE_CANCELLED` (-32800), `ENGINE_INTERNAL` (-32603). A request id must be a string, a number or null; a boolean, object or array id is refused with -32600.
A notification (a message without an id) counts toward the 64 in-flight limit too; over the limit it is dropped and logged to stderr, because it has no reply channel.
A malformed reply from the host fails the matching call or is logged and ignored; it never ends the session. The
engine exits with a non-zero code when the session ends on a framing or read error, and with 0 after `shutdown` or end of input.
`timeline.validate` answers a missing `document` with `ENGINE_INVALID_PARAMS`, and a document that does not match the schema with `ok: false`.  More codes: `DOCUMENT_INVALID` (including a document that is over a render size limit), `ENGINE_CLEARANCE_UNSUPPORTED` and `CENSOR_NOT_CARRIED` are sent as -32602; all the others below, `SOURCE_INVALID` and the insert-intent codes included, are -32000: `CONTENT_BLOCKED`, `CONTENT_SCREEN_UNAVAILABLE`, `RENDER_FAILED`, `LUT_UNSUPPORTED`, `LUT_INVALID`, `ENGINE_NOT_INITIALIZED`, `ENGINE_MEDIA_FAILED`, `ENGINE_SCRATCH_NOT_EMPTY`, `ENGINE_SCRATCH_IN_USE`, `ENGINE_SCRATCH_MARKER_INVALID`, `ENGINE_SCRATCH_LOST` and `ENGINE_SCRATCH_PARENT_UNTRUSTED`.

### Render

`render.timeline` renders one stored editor timeline to a file. Its parameters:

- `document`: the timeline document, as the editor stores it. It is validated before anything runs; a document that fails answers `DOCUMENT_INVALID` (-32602).
- `config`: the render step config (`TimelineRenderStepConfig`, camelCase, enums as strings).
- `assets`: an object keyed `projectFile:<id>` or `stepResult:<id>`, one entry for every asset the flattened document reads: media clips, insert clips (also inside compound clips and multicam angles) and the LUT files its colour grades name. Each entry is `{localPath, fingerprint, probe}`; a LUT entry is only `{localPath, fingerprint}`, with no probe, exactly as the hosted step stages a LUT without probing it. `localPath` follows the same rules as a `media.probe` path (an absolute regular file, no link, device or pipe); `probe` is a `media.probe` result. Any asset with no entry (a media clip, an insert clip or a LUT) answers `DOCUMENT_INVALID`.
- `outputPath`: an absolute path with no `.` or `..` components, inside the scratch root or the `outputRoot` declared at `initialize`, in an existing folder with no symbolic link between the root and the file, where every folder below the root is owned by the user running the engine (or root) and is not writable by group or others. Its extension must be the render's container (`.mp4` for a picture render, `.m4a` for audio only), which is how the muxer is chosen; there is no free choice of format. The engine renders to a hidden temporary name in the same folder, then links it into place without replacing anything, and removes the temporary file after any failure or cancel, so a failed render leaves nothing at the final path. It never overwrites an existing file it did not write itself: it refuses with `ENGINE_INVALID_PARAMS` and `data.field` `outputPath`, before the render and again at the final step.
- `clearance`: one of two forms.
  - `{kind: "stored", textScreened?: bool}`: a stored editor timeline. It needs no clearance: the engine treats the render as uncensored. A document named like a run timeline (`Shadow timeline`) is refused with `CENSOR_NOT_CARRIED` (-32602), the code the hosted censor guard uses. `textScreened: true` is the host's statement that it already screened the document's title and caption text.
  - `{kind: "grant", grant, signature}`: a run timeline whose censoring the host settled. `grant` is the grant object (version 1, document id and digest, revision, canvas, censor windows and regions with their digests, asset digests, text-screened claim, not-before/expiry (at most ten minutes), nonce and `scope: "render"`); `signature` is the base64 signature over its canonical length-prefixed encoding (domain `reelbolt-censor-grant-v1`), ECDSA P-256 over SHA-256 with a fixed 64-byte P1363 signature. The engine recomputes the document digest from the document it will render, the windows/regions digests, the revision and every asset digest from the file it opens (the grant's canvas is the censor plan canvas the carried boxes are measured on: signed and checked to be a sane size (16..8192), not required to equal the document's settings); it verifies the signature with the key pinned at startup, checks expiry, scope and the nonce, and only then asks the one clearance factory to mint. Every refusal is `CLEARANCE_GRANT_INVALID` (-32602) with `data.reason` (`format`, `signature`, `expired`, `not_yet_valid`, `window`, `document_digest`, `asset_digest`, `document_id`, `revision`, `version`, `scope`, `window_digest`, `region_digest`, `replay`, `key`). A host that cannot sign a run timeline sends nothing the engine accepts: any other `kind` answers `CLEARANCE_GRANT_REQUIRED` (-32602), and a render that needs a grant while no key is pinned answers `CLEARANCE_GRANT_KEY_UNAVAILABLE`. The key comes from `ENGINE_GRANT_PUBLIC_KEY` (base64 of the P-256 public key in SubjectPublicKeyInfo form), read at startup and never from the wire; a bad value fails `initialize`. The hosted service's one signer (`CensorGrantIssuer`) builds the same canonical grant from the run's clearance and signs it with `ENGINE_GRANT_PRIVATE_KEY` (base64 PKCS#8 P-256); both are halves of the same key pair.
- `insertResolutions?`: an object keyed by `InsertIntentKey` — a hash of the intent's own fields, so an insert inside a compound or multicam clip resolves too and two identical intents share one answer — one entry for each insert intent in the document. Each value is `{keyframes: [{frameIndex, x0..y3}], mesh?: {rows, cols, keyframes: [{frameIndex, points: [[x, y], …]}]}, matte?: {r, g, b, similarity, blend, plateDominance?}, transferReflections?, contentFit?: {mode: contain|cover|stretch|auto, targetWidth, targetHeight}, contentOverscan?, canvasWidth, canvasHeight}`. Coordinates are pixels on the canonical canvas the host measured; the payload carries no path, storage key or filter text, and the engine rebuilds every string from these numbers and the content asset the request already staged. Every number is bounded by the engine (finite, inside the canvas's generous bounds, at most 5000 keyframes, at most 64 mesh cells, matte channels 0..255, fit box at most 32768 a side); a key that names no insert intent, a payload that does not match this shape, a value outside those bounds, or a `contain`/`cover` box that cannot pad or crop the content's probed size answers `INSERT_INVALID` with `data.field` naming it (the last one on `contentFit`, before any ffmpeg runs). A missing entry is asked of the host through `insert.resolve`; if the host answers `not_available` (or names no resolution) the render fails with `INSERT_UNRESOLVED`. Omitted numeric fields read as 0; `frameIndex` must lie inside the insert clip's own window and `recordIn + frameIndex` must not overflow. For a held (frozen) insert the host sends the held frame's quad as the first keyframe (the hosted resolver's held output); the engine freezes on it. The host stages only insert content it may stage: quarantine, clearance and moderation of the content file stay host-side, and the engine composites the content asset given to it. Because the wire is numbers only, no content-derived number can lie, and the engine does not re-probe the content to verify a size or aspect the host computed. The legacy insert-intent codes still apply when a host supplies analyses and a resolver instead.
- `progressToken?` (a string echoed in `$/progress`), `revision?` (echoed in the report) and `segmentationMasks?` (`[{analysisId, trackId, localPath, contentHash}]`).

The result is the report the hosted render step writes as its output (`status`, `preset`, `width`, `height`, `fps`, `durationFrames`, `regions`, `loudness`, `skippedItems`, `warnings`, `warningCodes`, `hdrToneMapped`, `invocationCount`), with the storage key fields null, plus `outputPath`, `outputSha256` and `invocations` (every ffmpeg argv, in order).

Errors keep the names the hosted step records: `CONTENT_BLOCKED`, `DOCUMENT_INVALID`, `LUT_UNSUPPORTED`, `LUT_INVALID`, `RENDER_FAILED`, `SOURCE_INVALID`, `INSERT_INVALID` (a resolved payload outside its bounds, naming `data.field`), `INSERT_UNRESOLVED` (no resolution for an intent), `CLEARANCE_GRANT_REQUIRED`, `CLEARANCE_GRANT_INVALID` (with `data.reason`) and `CLEARANCE_GRANT_KEY_UNAVAILABLE`. A host that supplies analyses and a resolver instead also sees the legacy insert-intent codes. A LUT failure also carries `fileId`, `expected`, `found` and `keyword` in `data` when they apply. `ASSET_OUTSIDE_PROJECT` has no meaning here (the engine has no project storage); an asset path that is not a plain file answers `ENGINE_INVALID_PARAMS`. `job.cancel` on a running render answers `ENGINE_CANCELLED` and kills the ffmpeg processes.

### Callbacks

While a render runs, the engine can call the host. A host that does not implement a callback answers with an error whose `data.code` is `not_available` (a JSON-RPC method-not-found also counts). `capabilities` lists a callback only when the engine uses it.

| Callback | Params | Result | Engine behaviour when not available |
|---|---|---|---|
| `cache.fetch` | `{projectId, recipeHash, destinationPath}` | `{hit: bool, sizeBytes, sha256}`; on a hit the host has written the file at `destinationPath`, inside the engine's scratch folder | a miss: the region is rendered. A hit whose size or SHA-256 does not match, or that carries neither, is refused, deleted, logged on stderr and treated as a miss |
| `cache.store` | `{projectId, recipeHash, localPath}` | null | ignored; storing is best effort |
| `text.screen` | `{text, kind: "text"}` | `{action: "allow" or "review" or "block", userMessage?, reasonCode?}` | the render fails with `CONTENT_SCREEN_UNAVAILABLE` |
| `insert.resolve` | `{intentKey, intent}` | the same resolved payload as an `insertResolutions` entry | the render fails with `INSERT_UNRESOLVED` |
| `$/progress` (notification, engine to host) | `{token, stage, percent}` | none | none |

Every callback has a 30 second timeout. A `cache.fetch` or `cache.store` that times out is a miss or a skipped store, a `text.screen` that times out fails with `CONTENT_SCREEN_UNAVAILABLE`, and a `$/progress` notification that cannot be written in time is dropped with a line on stderr. `job.cancel` also stops a waiting callback.

Title and caption text is generated content. The hosted service screens it and lets the render go ahead when the moderation service is down. The engine does not: it cannot tell whether the host is willing to allow unscreened text, so a document with title or caption text (including band-title subtext, and text inside compound clips at any depth, because the check runs on the flattened document) is rendered only after the host answers `text.screen` (a `block` answer fails with `CONTENT_BLOCKED` and the host's message), or when the host states `textScreened: true` in the clearance. A `review` answer is treated like the hosted gate treats it: the text is allowed and the host has queued its own audit, but the engine does not hide it: the report carries `textScreening.reviewAnswers` with the number of review answers. An answer the engine cannot read (an unknown action, a missing action, not an object) fails closed with `CONTENT_SCREEN_UNAVAILABLE`. A host that wants the hosted behaviour answers `allow` when its own moderation is down.

`insert.resolve` answers one insert intent the `insertResolutions` map did not carry. The params are the intent key and the intent itself (the same `InsertIntent` the document holds), so the host can answer without re-deriving the key. The host returns the same payload shape as an eager entry; the engine validates it the same way (`INSERT_INVALID` with `data.field`, for example `insert.resolve.keyframes[0].x0`, on a bad value) and, when the host answers `not_available` or returns nothing, fails the render with `INSERT_UNRESOLVED` rather than skipping the insert. The capability `callback.insert.resolve` is listed. The `insertResolutions` object is capped at 4 MiB of UTF-8 before it is deserialized, a document may hold at most 16 insert intents, and one render at most 80,000 corner and mesh keyframes in all.

### Packaged installs

The engine is in a packaged install when the desktop runner (`reelbolt-runner-desktop` or `reelbolt-runner`) is in its folder together with `ffmpeg`, `ffprobe` or `THIRD_PARTY_NOTICES.md`. A packaged install runs only the `ffmpeg` and `ffprobe` in that folder, never one from `PATH`. When one is missing, `doctor`, `serve` and `initialize` refuse with `PACKAGED_FFMPEG_MISSING` or `PACKAGED_FFPROBE_MISSING`; reinstall the app. A path given explicitly (`--ffmpeg`, `--ffprobe`, `ffmpegPath`, `ffprobePath`) is still used.

The desktop runner applies the same rule to its own folder and refuses with the same two codes. An engine archive on its own and the server containers are not packaged installs and keep using `PATH`.

### Doctor

`reelbolt-engine doctor` prints one JSON report to stdout: the engine and protocol versions, whether
`ffmpeg` and `ffprobe` were found (with path and version line), and whether the `zscale` and `tonemap`
filters are present in `ffmpeg -filters`. Tools are the packaged ones in a packaged install, otherwise looked up on `PATH`, or given with `--ffmpeg <path>`
and `--ffprobe <path>`. A missing tool is reported, not thrown; the exit code is non-zero when `ffmpeg`
is missing or a packaged tool is missing. A tool that hangs is killed with its child processes after 15 seconds, and tool output over 1 MiB is refused.

## Packaging

`infra/scripts/publish-engine.sh [--out DIR] [--version X.Y.Z[-pre]] [rid ...]` publishes `reelbolt-engine` as a self-contained single file for `linux-x64`, `linux-arm64`, `linux-musl-x64`, `win-x64`, `osx-arm64` and `osx-x64` (all six by default). Without `--out` the artifacts go into a fresh private directory made with `mktemp -d` (mode 700), and its path is printed; every component of `--out` is checked: a symbolic link anywhere in the path, a non-directory, the final directory not owned by the caller, a path containing `..`, an existing final directory writable by group or others, or an existing ancestor that is owned by neither root nor the caller, or that is writable by group or others without the sticky bit, makes the script exit 2 with `OUT_IS_SYMLINK`, `OUT_NOT_A_DIRECTORY`, `OUT_NOT_OWNED`, `OUT_INVALID_PATH`, `OUT_WRITABLE_BY_OTHERS` or `OUT_ANCESTOR_NOT_TRUSTED`. Relative paths are resolved against the working directory first, so its ancestors are checked too. Missing components are created one at a time with mode 700 and checked again after creation. The script runs `dotnet publish` from `inference/` so `global.json` applies, and prints the SDK version it used. Each rid gets `<out>/<rid>/reelbolt-engine[.exe]` with the `appsettings*.json` beside it, and an archive `reelbolt-engine_<version>_<rid>.tar.gz` (`.zip` for `win-*`) holding the binary, the appsettings files and `LICENSE`, with a `.sha256` file. The other rids cross-publish from Linux. Artifacts are never committed. What must be true before the binary ships on macOS, Windows and every platform (scratch adoption, platform checks, smoke runs, signing) is listed in [`engine-binary-distribution.md`](engine-binary-distribution.md). The publish is pinned by `inference/global.json` (SDK 10.0.400, rolling forward to later 10.0.x feature bands, no prereleases) and `inference/nuget.config` (nuget.org only, with source mapping), and fails on duplicate publish output files.

The publish settings live in `ReelBolt.Engine.Host.csproj` and apply when a runtime identifier is given: self-contained, `PublishSingleFile`, `IncludeNativeLibrariesForSelfExtract` (native libraries are unpacked on first start), no trimming and no debug symbols. Trimming is off because the engine relies on reflection-based JSON and dependency injection; embedded resources such as `EditTimeline.schema.json` stay in the bundled assemblies and load normally. The referenced workflow project is an executable, so the project drops its apphost from the bundle.

| rid | size |
|---|---|
| `linux-x64` | 168 MB |
| `win-x64` | 172 MB |
| `osx-arm64` | 179 MB |

`infra/scripts/tests/publish-engine.test.sh` runs the published `linux-x64` binary: `version`, `doctor` and an `rpc` session with `initialize`, `timeline.validate` and `shutdown` over real stdio. Set `ENGINE_BIN` to test an existing binary.

The binaries are not code signed on Windows and not signed or notarised on macOS yet, so Gatekeeper and SmartScreen will warn on first run. The `win-x64` binary runs on a Windows runner in the engine-windows workflow; the macOS artifacts have not been run on their own platform.

## The hosted switch

The hosted WorkflowEngine renders a timeline in process by default. Setting
`ENGINE_PROCESS_ENABLED=true` (`Engine:Process:Enabled`, `ENGINE_PROCESS_PATH` =
`Engine:Process:Path`, default `/app/engine/reelbolt-engine`) makes the timeline render step call
the engine binary over its JSON-RPC protocol instead. Off is byte-identical: the step calls the
in-process `TimelineRenderer` exactly as before, and a test pins which host the switch selects.

On, one long-lived `reelbolt-engine rpc` child is started per hosted replica and `initialize`d once
with the step's scratch root, font, caption fonts, thread count and (absolute) tool paths. Renders
are serialised through that child; a transport failure discards it and the next render starts a new
one. The request carries the document, config, staged assets (absolute path, fingerprint, probe;
LUTs without a probe), the output path, the clearance (`kind:"stored"` for a stored editor timeline,
or the signed `kind:"grant"` the hosted issuer made for a run), the `insertResolutions` the hosted
resolver produced for every intent, and the verified segmentation masks. The engine calls back for
the region cache (`cache.fetch`/`cache.store`), generated-text screening (`text.screen`, unless the
host states `textScreened`) and progress (`$/progress`); the report also carries `timelineResult`,
the full render result the step needs for its manifest and encode metering. The child is the
published binary copied into the workflow-engine image by its Dockerfile
(`/app/engine/reelbolt-engine`).

The switch is wired through `docker-compose.yml` and `.env.example` and changes nothing when off. On, it also needs both grant keys (`ENGINE_GRANT_PUBLIC_KEY` for the engine, `ENGINE_GRANT_PRIVATE_KEY` for the hosted issuer): a run timeline without a grant is refused, and the engine without the public key answers `CLEARANCE_GRANT_KEY_UNAVAILABLE`. The child is spawned with a scrubbed environment (PATH, temp, and only the public key) so it never inherits the private key, the database password or provider keys; the hosted process also calls `prctl(PR_SET_DUMPABLE, 0)` at startup on Linux, so a same-UID child cannot read them from `/proc/<ppid>/environ` on a ptrace-permitting host.

### Test notes: skips on Windows

The Engine.Host tests have no Unix-only duplicates left: each pair runs one test body with an explicit Windows branch. The tests that exercise FIFOs are skipped on Windows because Windows has no FIFOs; the same refusal of a non-regular file is covered there by the reparse-point and device-name tests.

## Conformance on Windows

The engine-windows workflow runs `EngineProtocolConformanceTests` against the published win-x64 binary (`REELBOLT_ENGINE_EXE`), so the golden-parity timelines are rendered through the real executable on a Windows runner. The test compares the ffmpeg argv of every render, with paths normalised, against `inference/tests/ReelBolt.WorkflowEngine.Tests/TestData/engine-conformance.linux.json`, which was recorded on Linux. It compares the output hash against the recorded one only when the ffmpeg build is the same as the recorded build, because encoders of different builds produce different bytes. To re-record after an intended argv change, run the test on Linux with `REELBOLT_RECORD_ENGINE_CONFORMANCE` set to the target path and copy the file over the committed one.
