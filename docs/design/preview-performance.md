# Preview performance: where the time goes and what it takes to improve it

This record answers one question: how much of the hardware can a browser preview use, and what is left to gain. The live preview itself is described in [`../editor.md`](../editor.md#the-program-viewer-plays-the-timeline-not-the-last-mp4); this page does not repeat it.

## Summary

- Decode throughput is not the limit in the bare browser loop: on the Vulkan path it decodes 1280x720 H.264 at 1070 (`prefer-software`) and 1084 (`no-preference`) frames/s without uploads and at 463 and 502 with a texture upload per frame (recorded run below), far above the 30 fps a timeline needs.
- Per-frame JavaScript medians in the compositor are small (stage p50s from 0 to 0.5 ms, with overlayRaster at 20.7 ms in one single-sample run), but the tail is not: p95 reaches 5.4 ms for upload and 8.4 ms for composite, and decode waits reach 1276.3 ms in the last recorded run.
- The low fps on the stacked fixture is not explained by these runs: no run with a recorded load was quiet (24.11 to 97.9) and most runs did not record their load (quiet-machine re-measure: open). The fixture is a valid check of draw, upload and draw-call counts; its fps is not a benchmark until then.
- One change reduces work measurably: occlusion culling (drawn layers 5 to 3, draw calls 4 to 2, uploads 1.88 to 1.00 per frame in the first measurement; 0.63 to 1.37 across later cull-on runs).
- Whether a decoded frame is hardware-backed cannot be read from the browser: WebCodecs exposes no such flag, so engagement is reported as `unknown`.

Measured values below carry their environment. "Vulkan renderer" means `ANGLE (AMD, Vulkan 1.4.335 (AMD Radeon AI PRO R9700 (RADV GFX1201) (0x00007551)), radv)` and "EGL renderer" means `ANGLE (AMD, AMD Radeon AI PRO R9700 (radeonsi gfx1201 ACO), OpenGL ES 3.2)`. All runs use headless `/usr/bin/google-chrome` with `--use-angle=vulkan --enable-features=Vulkan --ignore-gpu-blocklist --enable-gpu-rasterization` unless a row says otherwise.

## Where the time goes in a frame

For each frame the compositor does these steps; the figures are p50 and p95 per recorded cull-on run on the stacked fixture, Vulkan renderer (minimum to maximum across runs).

| Stage | p50 | p95 | Note |
|---|---|---|---|
| Scheduler (which layers cover this frame) | 0 to 0.1 ms | 0.1 to 0.2 ms | pure function, no browser state |
| Prewarm of upcoming clips | 0 ms | 0.1 ms | |
| Texture upload to the GPU | 0 to 0.4 ms | 1.0 to 5.4 ms | 0.63 to 1.37 uploads per frame (the 1.37 run drew 3.95 layers per frame) |
| Composite (shader work per layer) | 0.2 to 0.5 ms | 2.0 to 8.4 ms | the p95 reaches about a quarter of a 33 ms slot |
| Decode wait | 0.1 to 0.2 ms | 0.7 to 1276.3 ms | the large cost; varies run to run |
| Overlay raster | 0.1 to 0.2 ms (20.7 in a one-sample run) | 0.3 to 20.7 ms | a cull-off run shows p50 8.5 ms and p95 57.5 ms; the failed-context EGL runs reach p95 37 ms |
| Overlay run signature | not timed | not timed | runs outside every timed stage |

The cost sits in waiting for decoded frames and in occasional spikes, not in the median per-frame JavaScript. Load averages were not recorded for most run sets; the exceptions are named where they appear.

### Decode ceiling and hardware decode support (recorded run)

Output of `decode-ceiling.spec.ts`, reproduced from its attached JSON. Support is not proof that a frame is hardware-backed: WebCodecs exposes no such flag, so engagement stays `unknown`. The collector reports the same probe as `decode.support`.

### Path `vulkan`: `ANGLE (AMD, Vulkan 1.4.335 (AMD Radeon AI PRO R9700 (RADV GFX1201) (0x00007551)), radv)`, load average (1, 5, 15 min) 97.86, 84.15, 81.47, 32 logical CPUs

isConfigSupported at 1920x1080, prefer-hardware / no-preference / prefer-software:

| codec | prefer-hardware | no-preference | prefer-software |
|---|---|---|---|
| avc1.640028 | false | true | true |
| avc1.4d401f | false | true | true |
| vp09.00.10.08 | false | true | true |
| av01.0.08M.08 | false | true | true |
| hev1.1.6.L93.B0 | false | false | false |

Bare decode of 450 frames of 1280x720 H.264:

| hint | texImage2D per frame | decoded | frames/s | error | context lost |
|---|---|---|---|---|---|
| prefer-hardware | no | 0 | - | Unsupported configuration. Check isConfigSupported() and separately verify the description (if required) prior to calling configure(). | no |
| prefer-hardware | yes | 0 | - | Unsupported configuration. Check isConfigSupported() and separately verify the description (if required) prior to calling configure(). | no |
| no-preference | no | 450 | 1084 | - | no |
| no-preference | yes | 450 | 463 | - | no |
| prefer-software | no | 450 | 1070 | - | no |
| prefer-software | yes | 450 | 502 | - | no |

### Path `egl`: `ANGLE (AMD, AMD Radeon AI PRO R9700 (radeonsi gfx1201 ACO), OpenGL ES 3.2)`, load average (1, 5, 15 min) 94.59, 83.70, 81.34, 32 logical CPUs

isConfigSupported at 1920x1080, prefer-hardware / no-preference / prefer-software:

| codec | prefer-hardware | no-preference | prefer-software |
|---|---|---|---|
| avc1.640028 | true | true | true |
| avc1.4d401f | true | true | true |
| vp09.00.10.08 | true | true | true |
| av01.0.08M.08 | true | true | true |
| hev1.1.6.L93.B0 | true | true | false |

Bare decode of 450 frames of 1280x720 H.264:

| hint | texImage2D per frame | decoded | frames/s | error | context lost |
|---|---|---|---|---|---|
| prefer-hardware | no | 18 | - | Decoding error. | no |
| prefer-hardware | yes | 0 | - | webgl2 context could not be created | yes |
| no-preference | no | 14 | - | Decoding error. | no |
| no-preference | yes | 0 | - | webgl2 context could not be created | yes |
| prefer-software | no | 450 | 1583 | - | no |
| prefer-software | yes | 0 | - | webgl2 context could not be created | yes |

- On the Vulkan path a bare decode runs at 1070 (`prefer-software`) and 1084 (`no-preference`) frames/s without uploads and at 463 (`no-preference`) and 502 (`prefer-software`) with a `texImage2D` per frame; on the EGL path `prefer-software` runs at 1583 without uploads. All are far above the 30 fps a timeline needs. The browser's decode throughput is not the limit in these runs.
- On the EGL path `prefer-hardware` and `no-preference` fail with `Decoding error.` after 18 and 14 frames. Every EGL row with a texture upload, including `prefer-software`, reports `webgl2 context could not be created`. The cause (a VA-API fault, a lost context) is not recorded in the attachment and is not claimed.
- `hev1.1.6.L93.B0` reports `prefer-hardware` supported on the EGL path and not on the Vulkan path.
- Why the live preview waits for frames while the bare loop is fast is not established: no run with a recorded load was quiet (24.11 to 97.9), and the load of the other runs was not recorded. Quiet-machine re-measure: open.

### The EGL path draws nothing here

In the frame-budget runs on the EGL path the report reads `context: failed` with 0 uploads and 0 draw calls (fps 9.42, 9.6, 10.59, 13.36; one earlier failed-context run on the llvmpipe software renderer read 6.66), so those fps values are not a measured draw path. The recorded decode run shows the decoding error above and, for every row that uploads a texture, a WebGL context that could not be created. The root cause (a VA-API fault, a `CONTEXT_LOST_WEBGL` event) was not captured in a recorded attachment, so none is claimed here.

## What each change bought

### Occlusion culling (done)

The compositor skips layers that a provably opaque full-frame clip covers. Layers below the cover are not decoded, uploaded or drawn; layers above it (titles, captions, adjustments) stay. On the draw path nothing is culled when the probe is missing or the cover's lane is not ready and holding the frame; prewarm and preroll cut by the predicate alone.

Stacked 9-track fixture, `?perf=1`, headless system Chrome, Vulkan renderer (these runs did not record a load average):

| | cull off | cull on |
|---|---|---|
| Layers active per frame | 5 | 5 |
| Layers drawn per frame | 5 | 3 to 3.95 |
| Texture uploads per frame | 1.88 | 0.63 to 1.37 (the 1.37 run drew 3.95 layers per frame) |
| Draw calls per frame | 4 | 2 to 2.95 |
| fps | 9.2 | 4.62, 5.38, 6.27, 10.05 (first measurements) |

The counts separate cleanly; fps does not, so no fps win is claimed for the cull. An earlier cull-off run on the SwiftShader software renderer (not the GPU) drew 5 layers with 1.82 uploads and 4 draw calls per frame at 5.53 fps; it is not part of the table. Click-through alpha reads, added in the same change, were not measured for cost; they run one single-pixel offscreen readback per covering candidate on a click or tap and none while playing.

### Resolution governor step-up (done, correctness only)

The governor steps the render size back up after a run of clean windows. A step-up followed by a step-down doubles the wait, up to 8 times the base run, so a device that cannot hold the larger size cycles ever more slowly. A step-up that holds 20 clean windows is trusted and the wait starts over. A loop wrap or a seek during play keeps the learned wait; a play that starts from stopped starts it over. A hidden tab discards the window being filled and the large skip seen on return: neither counts as clean or bad and neither clears a strike or the clean run. A transient drop therefore no longer pins the rest of a play to the lowest size.

Vulkan renderer:

| Run set | fps per run | governor scale at the end | step-downs | load average (1 min) |
|---|---|---|---|---|
| cull on | 7.63, 17.94, 15.03 | 0.375, 0.5, 0.375 | 3, 2, 3 | not recorded |
| plus governor step-up | 5.38, 11.17, 5.27 | 0.5, 0.375, 0.375 | 2, 3, 3 | not recorded |
| step-up, frame-budget spec | 5.9 | 0.375 | 3 | not recorded |
| step-up with backoff kept across loop wraps | 5.74, 9.19 | 0.5, 0.5 | 2, 2 | not recorded |
| same, with the load recorded by the spec | 7.68 | 1 | 0 | 24.11 before, 40.65 after |

The runs range from 4.62 to 17.94 fps with one to three runs per set, so a gain or a regression from the step-up cannot be told apart from run-to-run spread. It ships as a correctness change. The last row is a single run and the only one for which the spec recorded the load; it is not a comparison. Quiet-machine re-measure: open.

### The governor sees the drop kind (done, not measured)

A smaller canvas only helps when the GPU fill is the limit, and each size step costs a resize and a redraw of every held layer. The skipped slots are therefore classified before the size governor sees them, with the same rule as `drops.byCause`, now evaluated on every tick and not only when the collector is on. Only `other` (late tick, session work of a quarter slot or more in the previous frame) is a bad-window event. A `phase` skip, a `mainThread` stall, and a gap that a long-animation-frame (or long task, where that entry type is missing) overlapped while the session's own work stayed under one slot, are passed to the governor as excused slots: they advance the window and the warm-up like presented time, but are not drops. A gap overlapped by a long frame in which the session's own work was a whole slot or more stays `other`, because the session's own draw can itself be the long frame. The dropped-frame ledger, the frame-rate governor and `drops.byCause` still count every skipped slot, so counts stay exact. Phase skips used to count as drops for the size governor and are now excused, so a device that only ever skipped on phase no longer steps down; with no late tick and no long-frame signal, every other skip is classified as before. Not measured: a GPU-backpressured device whose own work stays under a quarter slot may be classed `mainThread` and so step down later than it should; the thresholds are to be set from captures, and none have been taken. Unit tests cover the classifier, the excused-slot windows and the session wiring; no capture was taken, so the effect on step-downs and resize hitches on real hardware is not measured.

### Collector and telemetry (done)

The perf collector and the sampled aggregate summary ([`editor.perf_summary`](../product-events.md#editor-performance-summaries)) make the numbers above reproducible. The collector also reports `decode.support`.

### Measured and discarded

- Prewarm scan: p95 0 to 0.1 ms in every recorded run; discarded.
- Overlay run signature (`JSON.stringify` of the run's items in `overlayRunsOf`): not timed. It runs outside every timed stage, so no figure covers it. It remains a suspect.
- Overlay raster spikes: they do not reproduce as a fixed cost, so no change was made.
- Hardware decode hint: mediabunny exposes `hardwareAcceleration` and this build leaves it unset. It is not changed, because hardware decode is only reported on the EGL path, where the compositor does not draw in this environment.

## What is left

These items have not been measured. The "would buy" column is an estimate or an option, not a result.

| Item | What it would buy | Status |
|---|---|---|
| Quiet-machine re-measure (load average under 16) | A valid fps baseline; the load of most runs was not recorded and none with a recorded load was quiet | open |
| A timed stage for `overlayRunsOf` | Settles whether the per-frame signature costs anything | not measured |
| Decode workers per source | Less decode waiting for clips with long keyframe distance | not instrumented; estimate only |
| Keyframe-distance seeks | Faster seeks on long-GOP sources | not instrumented; estimate only |
| Per-frame allocations | Fewer GC pauses | not measured |
| Redundant uploads | Uploads are 0.63 to 1.37 per frame (the 1.37 run drew 3.95 layers per frame), so the headroom looks small | not measured further |
| Hardware decode engaged on a machine where the EGL path draws | Lower CPU use per decoded frame | cannot be verified from the browser: no portable engagement signal |

## What a browser cannot do

- WebCodecs gives no portable signal that a frame is hardware-backed.
- WebGL2 readback is synchronous, so alpha reads for click-through are limited to clicks and never run while playing.
- A browser cannot schedule decode threads by hand the way a native editor can.
- `requestAnimationFrame` is throttled in background tabs, so a hidden preview does not hold its frame rate.

Hardware decode with GPU compositing is a realistic target. Per-frame stage medians are small (0 to 0.5 ms, with overlayRaster at 20.7 ms in one single-sample run), but the p95s of upload and composite reach 5.4 and 8.4 ms and decode waits reach 1276.3 ms in the worst recorded run, so the tail rather than the median decides whether slots are lost.

## A field report from an Intel Arc laptop

A report captured with `?perf=1` on an Intel Arc laptop (ANGLE D3D11 hardware WebGL, hardware VP9 decode listed, display 1536x864 at 1.25 scaling, 60 Hz) after about 62 s of playback showed `frames.presented` 0, an empty sample list, one decode wait of 3093.6 ms, a governor scale of 1 with no step-downs, and a collector start time of 119358 ms after page load, while the picture's size visibly dropped on screen. These figures are as reported from the field (the report itself is not in this repository, so they are not reproduced here); nothing here was measured on that machine.

What the code shows, and what is inferred:

- The collector only records a presented frame while playing (`recordFrame` runs when the frame is not a scrub). A collector with `presented` 0 and 3 scheduler samples belongs to a session that only showed paused frames.
- Each live session used to create its own collector and assign it to `window.__rbPreviewPerf`, so a session created later replaced the one that was playing. The start time of 119358 ms after page load fits a session created late, and the replacement is the working hypothesis. It is an inference: the Simple preview (a `<video>` over the proxy) creates no collector, so a page that played in it would also leave `presented` at 0.
- The size drop can come from the resolution governor or from the viewer's display size (`setDisplayLongSide`); the report did not say which.

What changed: `window.__rbPreviewPerf` is now one hub over every live session the page created. `report()` answers for the session that is playing, else for one that presented frames (the most recently active), else the latest; a session that never played is never chosen over one that did. Disposed sessions stay reported, up to 8, dropping the ones that never presented first. `report().session` carries `id`, `path` (always `live`: only the live session has a collector), `startedAt`, `playing`, `disposed` and the size changes by source (`governor`, `display`); `report().sessions` lists every live session with its presented-frame count. Unit tests reproduce the replacement and the pause-and-rebuild cases and fail without the hub; none of this is confirmed on the original machine, which needs a new capture.

Decode, from the code and the report:

- mediabunny's `VideoSampleSink` accepts a `hardwareAcceleration` hint; the preview passes only `optimizeForLatency`, so the decoder runs with the browser's default (`no-preference`), which the report shows as `hardwareAcceleration` null. The hint was not changed: no recorded run shows that `prefer-hardware` helps, and where `isConfigSupported` answers false for it (the Vulkan path in the decode-ceiling run) a forced hint makes `configure` fail.
- The report's codec (`vp09.00.40.08.01.02.02.02.00`), configured size of 1920x1080 and first frame of 960x544 do not describe one source. The standard edit proxy is H.264 (`libx264`), never VP9, and its target is 540 pixels on the source's short side (720 from 2160 up) with the other side derived, so a 1920x1080 source gives 960x540. The first frames recorded in this repository's own runs are 960x546 (I420, 20 reports) and 960x540 (BGRA, 2 reports); a 960-wide first frame fits a proxy, but that does not prove which source produced it. The collector kept one decode record (the last source opened) beside the first decoded frame (from whichever source decoded first). `decode.sources` now lists every distinct decoder the session opened, with its own `isConfigSupported` answers per hint.
- Proxy keyframes: the proxy is built with a keyframe interval of `round(fps * 0.5)` frames and no scene-cut keyframes, so a seek decodes at most that many frames before the target (15 frames at 30 fps; by construction, not measured). The original file of a source has no such bound.
- Whether a worker `VideoDecoder` on Windows with an Intel GPU falls back to software when the hardware decoder fails, and how long the first decode of a source takes there, cannot be known from this code or from the specification; it needs a capture on that machine. The single 3093.6 ms wait in the report is the only decode wait it contains.

## Capturing a field report

1. Open the editor on the timeline in the browser that shows the problem and add `?perf=1` to the address (then reload, so the collector exists before the viewer opens).
2. Press Play at normal speed with Loop on and let it run for about 60 seconds, with the tab visible and nothing else heavy running. Note whether the picture's size visibly drops while it plays.
3. Pause, open the browser console and run `copy(JSON.stringify(window.__rbPreviewPerf.report()))`, then paste the result into the report. Check that `frames.presented` is above 0 and that `session.id` is the session that played (`sessions` lists every live session with its `presented` count). If `window.__rbPreviewPerf` is undefined, the page ran the Simple preview, which has no collector: say so and note the viewer's session label.
4. Open `edge://gpu` (or `chrome://gpu`) and copy these lines: the Graphics Feature Status block (Canvas, Rasterization, Video Decode, WebGL, WebGL2), the `GL_RENDERER` / ANGLE line under Driver Information, and the Video Acceleration Information profile list.
5. Add the display size, the scaling factor, the refresh rate and the power mode (battery or plugged in).
6. State the timeline's frame rate (the report carries it as `clock.timelineFps`) and whether Loop was on or off, and run once with Loop on and once with it off: a loop wrap is a seek, and its stall shows up in `seeks`.
7. The display rate as measured is `clock.rafHz`, the median interval between animation-frame callbacks while playing; quote it next to the refresh rate the operating system reports.

### What the report adds (collector on only)

Everything below is counts, milliseconds and enums; nothing is recorded or computed when the collector is off.

- `drops.byCause`: every skipped slot is counted once as `phase` (the tick came within 1.5 slots of the previous one, so the clock merely landed two slots on), `mainThread` (the tick came later than that and the session's own work in the previous frame took under a quarter of a slot) or `other` (late, and the session's own work was long). `repeat` counts frames where a layer's exact source frame was not decoded and the previous picture was drawn again. The classification now also decides what the size governor sees (next section); the dropped-frame ledger and the frame-rate governor still read every skipped slot.
- `clock`: `timelineFps`, `rafHz`, `rafGapP95Ms`, `rafGapMaxMs` over the animation-frame gaps while playing.
- `longFrames`: `count`, `totalBlockingMs` and the five longest entries with only where the first script came from (`same-origin`, `extension`, the host of a third-party script, or `unknown`; never a path, query or fragment), from a `long-animation-frame` observer, or `longtask` where that is missing. The observer runs only while playing; a browser with neither leaves it at zero.
- `decode.opens[]`: one entry per source opened (the last 64): `assetKind`, `openMs` (request to opened, including any wait for a worker), `firstFrameMs` (request to the first decoded frame; null until it arrives), `reused` (a parked lane taken back), `workerBooted` (a worker had to be created for this open), `restarts` (reader restarts so far, read when the first frame arrived). `assetKind` is `proxy` when the track's shorter side is at most 576 pixels, `original` above that and `unknown` when the container did not say; it is a size rule, not a lookup of the file's role. `decode.sources[]` entries also carry `assetKind` and `keyframeDistanceSec` (first keyframe to the next, from the container's index; null when it cannot say).
- `decode.lateFrames`: `count`, `p50Ms`, `p95Ms` of the time from the tick that found a frame missing to that frame's arrival, taken while playing.
- `decode.lanes`: averages over one reading per live lane per presented frame: `bufferedAvg`, `inFlightAvg`, `oldestInFlightMsP95`, and the largest `evictedUndisplayed` of any lane.
- `seeks[]` (the last 64): `kind` is `user` for a seek while paused, `loop` for a seek made while playing (the viewer's loop does this, and so does a click on the ruler during play) and `wrap` for the clock reaching the end of the timeline; `stallMs` is the time to the paused present, `prerollMs` and `timedOut` the wait for the look-ahead before play resumed (750 ms is the limit).
- `audio`: `buffers`, `secondsDecoded`, `bytesFetched` for the audio loads, `clockResyncs`, the number of times the smoothed audio clock was pulled back to the device's, and `fullFile`, the number of sources that took the whole-file fallback instead of a span decode.
- `resizes`: `count` and `msP95` of canvas resizes (governor steps and display changes).
- `stages.overlaySignature`: the time spent building the overlay run signatures each frame.

### Trying a smaller look-ahead

`?perf=1&lookAhead=N&ceiling=M` sets the decoder look-ahead and the per-lane ceiling for that page load (defaults 12 and 18). It is read once when the session is created, only with `?perf=1`, and is ignored (not clamped; the page runs with the defaults) unless both are whole numbers with `lookAhead <= 60`, `ceiling <= 120` and `ceiling >= lookAhead + 2` (giving one of them alone keeps the default of the other). Compare `decode.lanes`, `decode.lateFrames` and `frames.repeated` at 12/18, 6/9 and 4/7.

### Audio span decode (W9, done, not measured)

A clip's audio is no longer fetched and decoded as a whole file. Each clip decodes only the source span it uses (its `sourceIn` for its length at its playback rate) plus half a second on each side, through the demuxer's audio sample sink on the main thread (async; no worker yet), cached per `(url, span)`. The decoded buffer remembers the source time of its first sample, and the start offset, the late-join offset and the reversed copy are all computed against that origin, so a clip starts at the same source sample as before. A source that cannot be span-decoded (no `AudioDecoder`, no decodable audio track, a thrown error) or a clip with a speed ramp takes the old whole-file path, and every such load is counted in `audio.fullFile`. Memory and network savings are not measured yet; compare `audio.secondsDecoded` and `audio.bytesFetched` before and after on a long source.

### Decode workers

While a clip plays, no decode worker is created: a source that needs one takes a booted spare, waits up to 1.5 s for one to be released, and otherwise leaves its layer a hole until the pool retries. Spares are booted while paused, sized from the document as the distinct sources on screen in the next 6 seconds plus two (at least two, at most eight). `decode.opens[].workerBooted` is the check: it should be false for every open that starts while playing.

## Measure it yourself

1. Open the editor with `?perf=1`, or set `window.__rbPreviewPerf = true` before the viewer opens. `window.__rbPreviewPerf` then becomes a hub over the page's live preview sessions; call `window.__rbPreviewPerf.report()` for the figures of the session that played.
2. Run the stacked-fixture spec `e2e/tests/editor-v2/21-preview-perf/frame-budget.spec.ts`. It asserts counts, not fps: context live, layers drawn between 2.5 and 3.5, uploads per frame at least 0.2 and at most the layers drawn, draw calls at least 1 and at most layers drawn plus one. Recorded runs on the Vulkan renderer are listed in the governor table above; the spec attaches `perf-load` (load average before and after) so each new run carries its own.
3. Point it at a system browser and vary the flags:

   ```bash
   EDITOR_E2E_PERF_CHROME=/usr/bin/google-chrome \
   EDITOR_E2E_PERF_ARGS="--use-angle=vulkan --enable-features=Vulkan --ignore-gpu-blocklist" \
   <your e2e runner> e2e/tests/editor-v2/21-preview-perf/frame-budget.spec.ts
   ```

4. Read the `perf-gl` annotation for the renderer and the `perf-frames` annotation for the per-run figures.
5. Record `uptime` with every fps figure. The spec attaches `perf-load` itself.

For the `--use-gl=angle --use-angle=gl-egl` path, give `EDITOR_E2E_PERF_ARGS` a complete list without `--use-angle=vulkan`: `--use-gl=angle --use-angle=gl-egl --enable-features=VaapiVideoDecoder,VaapiVideoDecodeLinuxGL,VaapiIgnoreDriverChecks --ignore-gpu-blocklist --enable-gpu-rasterization`. On a headless setup with this VA-API decode, expect the draw-nothing result described above.

`decode-ceiling.spec.ts` (same folder) records the bare `VideoDecoder` rates, the `isConfigSupported` table, the renderer string and the load average as an attached JSON.
