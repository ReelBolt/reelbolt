# The new engine resolves every run-timeline lane without a shadow compile

Status: design (2026-11-29). Background: on the new engine a run's film is `TimelineRender` of
the run timeline. Today the only steps that write that timeline are a `VideoCompile` that plans
and encodes nothing (`shadowOnly`) and the promo writer at the chain's review. Retiring
`VideoCompile` therefore needs a new owner for every lane, not only the cut.

Developer reference: [`../video-editing.md`](../video-editing.md) and the shared-project-engine.md design note (not in this
export) ("Rendering and the gap to close",
"The new engine switch", "Parity report").

## The problem

The run timeline is created by two writers:

- `ShadowTimelineWriter` (`Services/Video/Timeline/ShadowTimelineWriter.cs`), called from
  `VideoCompileStepExecutor.WriteShadowTimelineAsync` (`VideoCompileStepExecutor.cs` around line
  712). It builds `ShadowTimelineInputs` in one place, `VideoCompileStepExecutor.cs` around line
  3776, and passes it through `ShadowTimelineFamilies.All`.
- `PromoShadowTimelineWriter` (`Execution/PromoShadowTimeline.cs`), called from
  `ReviewLoopStepExecutor` at the end of the promo chain.

`ShadowTimelineFamilies.All` writes every lane in one batch order: `cut`, `grade`, `motion`,
`audio`, `captions`, `graphics`, `inserts`, `mediaOverlays`, `seams`, `mix`, `ramps`, `censor`.

The consumer side only knows this shape. `FootageAnchorsPart` reads `graphicWindows`,
`graphicLooks`, `mediaOverlayPlacements`, `programPlan`, `voiceMix` and `resolvedSpans` back from
the newest completed, unsuperseded `VideoCompile` result of the run. `TimelineRenderStepExecutor`
reads the same members plus the censor windows to decide whether the head document is whole.

On the new engine the compile is inserted only to plan and to write these batches; it encodes
nothing. It is the last film producer that the new engine still depends on, and the one piece
that cannot simply be deleted at the end.

A cut cannot be resolved at run start: the analysis artifact and the story-editor (or edit-room)
decision are produced by earlier steps of the run, and the cut is a function of both. Every other
lane has the same property. The resolving step therefore has to sit at the end of the decision
steps and before the render, and it has to own the kept-data format as well as the batches.

## Decisions at a glance

| Question | Decision | Why |
|---|---|---|
| Who resolves the run timeline on the new engine? | A **hidden `ResolveRunTimeline` step** in the run's own snapshot, inserted by the conversion where the compile used to plan, before the `TimelineRender` | It runs in the run's execution, so it sees the same step results, holds, lease and retry/resume rules as the compile; a separate execution would have a different run id and could not write this run's timeline |
| Why "hidden"? | The step type is **never offered by the builder and never authored**; `NewEngine.Apply` is the only producer, exactly as it is for `shadowOnly` today | The switch, not an author, decides the engine; a saved recipe cannot hold a resolving step while the switch is off |
| One step or one per lane? | **One step, all lanes**, the same `ShadowTimelineFamilies.All` order inside it | Lanes share inputs (the analysis, the cut, the voice lines) and must be committed in one fold order; separate steps would re-download and re-probe the same data and could interleave batches |
| Does it encode? | **No.** It writes batches and the kept-data members only | The film is the render's job; the resolving step is planning, like the shadow compile's plan stage |
| Who owns the kept-data output? | The **resolve step's own `Output`**, same member names and same writer types (`RunTimelineGraphics`, `RunTimelineMediaOverlays`, `RunTimelineProgramPlan`, `RunTimelineVoiceMix`, `RunTimelineResolvedSpans`, the censor members) | Both readers (`FootageAnchorsPart`, `TimelineRenderStepExecutor`) keep their parsing code and change only where they select the output from |
| What happens on a partial timeline? | The step **fails with a named code**: `RENDER_PART_UNSUPPORTED` for a deterministic gap (refunded, not retried) or `RENDER_NOT_WRITTEN` for a missing or transient write | Today's shadow silently drops a family; on the new engine a partial timeline must never be rendered or delivered as the film |
| Can the step be cached? | **Never**: it has side effects (timeline writes) and declares lanes | A cache hit would skip the only writer of the run timeline; the existing lane rule already refuses such a step |
| How do slices land? | **One family at a time**: the resolve step writes the moved families, the shadow compile keeps writing the rest until its list is empty | No big-bang; each slice has its own parity proof and can be rolled back on its own |

## Options

| Option | Verdict |
|---|---|
| **(a) A hidden `ResolveRunTimeline` step** in the run's snapshot, before the render, calling the shared cut planner and the lane resolvers and writing the kept-data format | **Chosen.** One named owner, one failure code, one retry unit, one cache rule, one place for the slice switch to live. Runs in the run's own execution, so fences, holds, lease and Resume are the ordinary ones. Cost: a new step type and its conversion/renumbering |
| **(b) Extend an existing step (an agent or a room) to emit the timeline** | Rejected as the owner. Recipes may hold no room, and the cut and the mix read data from several steps, so the owner would move with the recipe. Worse, the rooms are deterministic and cacheable: a cache hit would skip the only timeline write. It is the right shape for the rooms slice *inside* the resolve step: a room's decision is read by the resolver, never committed by the room |
| **(c) Keep the shadow compile for the lanes not yet moved** | Not an end state, but the **transitional mode inside (a)**: the resolve step and a `shadowOnly` compile run side by side until the compile's family list is empty. It keeps each slice independent, at the price of the compile (and its downloads/probes) living until the last family moves |
| A separate hidden one-step workflow (a new `WorkflowDefinitionKind`) | Rejected. A system workflow runs as its own execution with its own id; the run timeline is keyed to the run, validated against the run's lease and read by that run's render. A second execution would have to write another run's timeline, breaking the store's fence and the Resume/Retry rules |

**Recommendation: (a), with (c) only as the per-slice bridge.** The resolving step is the owner;
the shadow compile is a temporary co-writer for families that have not moved yet.

## The contract

### What the step reads

The same inputs the shadow compile resolves today, read from the run's step results rather than
from a compile's output:

- **Analysis**: the run's newest completed, unsuperseded `VideoAnalyze` result with an artifact
  key, under the same content-quarantine and output-hold rules `FootageAnchorsPart` uses.
- **The decisions**, by the type and step the compile resolves today: `VideoEditDecisionOutput`
  (story editor, edit room), `MotionGraphicsPlanOutput` (graphics planner, graphics room, pin
  insert), `ColorGradePlanOutput` (colour planner, colour room), `TakeSelectionOutput` (dailies
  room), the motion/dynamics plans, the voiceover lines, the music and sound effects the earlier
  steps registered, the seam/transition plan, the media-overlay plan and the censor labels.
- **Brief and style**: the run's target duration, output format, style words and language, through
  the same `RunSettingContext` the start check already builds.
- **The step's own config**: in the first slice the cut-planning members of
  `VideoCompileStepConfig` are carried on the resolve step's config, so the shared cut planner
  is called with the same values. As a lane moves, its settings move to the brief, the style or
  the decision output; no setting is dropped silently, and anything not carried yet is refused at
  run start with `RENDER_SETTING_UNAVAILABLE`, by name.

The non-pure work the compile holds today (artifact download, seam-bridge probes, the beat-sync
music probe, generated-clip resolution) moves behind a shared `RunTimelineInputResolver` service
that both callers use while the compile still exists. The shared cut planner extracts the pure
stages; this is the I/O half of the same seam, and it is the first slice's real cost.

### What the step writes

- **The run timeline**, through `IRunTimelineWriter`: one `Replace` batch keyed to the step
  (`WorkflowStepId = step id`), so a retry replaces its batch instead of stacking. The same
  families, the same order and the same fold/fold-validate-drop logic as `ShadowTimelineWriter`.
  A family that does not validate is not silently dropped: it becomes a failure (below).
- **The kept data in its own output**, the same members the readers already parse:
  `graphicWindows`, `graphicLooks`, `mediaOverlayPlacements`, `programPlan`, `voiceMix`,
  `resolvedSpans`, and the censor members `censorRegions`, `censorWindows`, `censorPlacements`,
  `censorPlacementsSha256`, `censorFps`, `censorTimelineComplete`; `timelineDrops` for the parity
  report. The writer and reader types do not change, so the formats cannot drift between the
  compile and the resolve step.
- **Caption text is data, never filter syntax.** The resolve step hands the fold caption words and
  windows as text only. At render time `CaptionBurnIn` sanitizes every part
  (`OverlayTextSanitizer.Sanitize`) and writes it to a per-caption text file that `drawtext` reads
  with `textfile=` and `expansion=none`; no caption text is ever interpolated into a filter
  string. The resolve step does not open a second path around that rule.
- **Both readers change their source selection only**: `FootageAnchorsPart` and
  `TimelineRenderStepExecutor` select the newest completed, unsuperseded `ResolveRunTimeline`
  result, then fall back to a `VideoCompile` result when there is none (an old snapshot or a run
  before this shipped). The parse code is untouched.

### Failure semantics

- A deterministic gap (a family refused by the fold or the validator, or an action the fold could
  not place) fails the step with `RENDER_PART_UNSUPPORTED`, class `PlatformInternal`: refunded,
  not retried, because the same drop comes again.
- A missing writer, a write that could not be committed, or a transient store failure fails with
  `RENDER_NOT_WRITTEN` and is retried. Exhausted retries refund through the ordinary classifier.
- A recipe that sets a lane setting the step does not carry yet is refused at run start with
  `RENDER_SETTING_UNAVAILABLE`, naming the setting.
- A censoring run whose resolved timeline is not whole fails before the render; the render's own
  `CENSOR_NOT_CARRIED` guard stays as the last line of defence.
- The step never publishes a successful result over a partial timeline. It commits what
  validates (for diagnosis), then fails; the retry's `Replace` batch cleans it up.

### Refusals the resolve step must keep

The new engine's refusals are how a run the timeline cannot make is stopped before it is
charged. The resolving step inherits them and must not weaken any:

- **Reach scoping.** `NewEngine.CheckStart` computes the step orders a run can reach
  (`StrictReachableStepOrders`) from the bound steps, the brief and the app manifest, and refuses
  a room the run can reach with `RENDER_NOT_SUPPORTED_YET`. A reach that cannot be read is judged
  as "every room", never as "none". The snapshot binds the same reach the API's start check used,
  so the two cannot disagree.
- **The room guard.** A reachable edit, graphics, colour-grade or dailies room is still a film
  producer the new engine refuses. `RENDER_NOT_SUPPORTED_YET` is `PlatformInternal` in
  `FailureClassifier`, so a hold taken before the refusal is refunded. The rooms slice lifts this
  only by making the rooms lane writers the resolve step reads.
- **Region effects.** `RegionEffects` stays `Open` in `VideoCompileParityInventory` until the
  labelled-region (censoring) slice carries it: the resolve step writes the blur, pixelate and
  cover masks and the render draws them. Until then a run that sets `RegionEffects` is refused
  at start with `RENDER_SETTING_UNAVAILABLE`, naming the member. After the shadow compile
  retires, `NewEngine.RenderTimeRefusal` reads the resolving step's config and output instead of
  the compile steps, so a film can never render without its blur.
- Any other `Open` inventory member the run sets is refused the same way; a member moves to
  `Parity` only with the test that proves the timeline draws it.

### Caching and schema

- The step is **never served from the step cache**. It declares lanes, and `StepCachePolicy`
  already refuses a step that does; a new step type is not in the cacheable table, and a test
  pins both facts.
- If the step ever became cacheable, its framing would be a step-cache schema bump, not a silent
  reuse. It does not today.
- The seed document's framing (width, height, frame rate, sample rate, aspect policy) is computed
  from the brief and style and stored in the run timeline head. A change to that computation is a
  `TimelineCompilerRevision.Current` bump, not a step-cache change.
- When a family leaves the compile's shadow list, the compile's output changes (its kept-data
  members and `timelineDrops` shrink), so `DeterministicStepRevisions` for `VideoCompile` gets a
  tag. When the last family moves, the compile's shadow tag is removed with the step.
- `VideoCompileParityInventory` members move `NotCarried` (cut planning, encoder, the two shadow
  switches) to `Parity` or disappear **only with a test** that the resolve step carries them; a
  member that is removed from the config with the compile leaves the inventory in the same change.

### How lanes move without a big-bang

Each slice does the same four things:

1. Add the family to the resolve step's translator list and to its input resolver.
2. Remove the family from the shadow compile's list (the compile keeps planning only the families
   left to it).
3. Move the settings that family needs from `VideoCompileStepConfig` to the resolve step's config
   and lift the corresponding start-check refusal.
4. Land the parity proof for that family (below), and update the inventory with a test.

A lane has exactly one writer at any release: the resolve step and the compile never both write
the same family. When the compile's list is empty, `NewEngine.Apply` stops producing a
`shadowOnly` compile at all and the run's snapshot holds the resolve step and the render only.

### Cross-batch fold order during the transition

The store assigns each batch `Sequence = head.NextSequence` when it appends it, and the fold
replays every live batch **in Sequence order**, not in family rank. With two writers that order
is therefore decided by which step commits first, and the two batches must concatenate to the
single writer's family order:

- **The resolve step commits first and owns a contiguous prefix of `ShadowTimelineFamilies.All`;
  the compile commits second and owns the suffix.** The resolve step's step order is directly
  before the compile's, so on every path (including a retry of either) it commits first. Within
  each batch the family order is unchanged, so the concatenation is exactly one writer's order.
- **`ramps`, and `censor` after it, are tail families and can only move when the compile's batch
  becomes empty.** Moving `ramps` into the earlier prefix would fold it before the compile's
  remaining clip-anchored families. So the first slice moves `cut` (and the `resolvedSpans` kept
  data, which is not a fold family), not `ramps`; `ramps` and `censor` move with the last slice
  that empties the compile.
- **A retry does not reorder.** A `Replace` batch takes the replaced batch's `Sequence` (the
  store replays the survivors in that position), so re-running either step keeps its place.

The first slice therefore runs the resolve step with `cut` only, then the compile with `grade`,
`motion`, `audio`, `captions`, `graphics`, `inserts`, `mediaOverlays`, `seams`, `mix`, `ramps`
and `censor`, in that order; each slice moves the next family from the compile's suffix into the
resolve step's prefix without changing the concatenated order.

## The staged plan

The order follows the slices that remain after the shared cut planner lands. The compile's
resolved output is the reference in every slice; the timeline is compared with it on the existing
real-ffmpeg harness (SSIM, PSNR, loudness, cue onsets, zero `no_parity` drops).

| Slice | What moves to the resolve step | Acceptance |
|---|---|---|
| **First slice: cut** (with the shared cut planner) | `cut` (a prefix of the family order) and the `resolvedSpans` kept data; the shared cut planner and its I/O resolver; the compile keeps the suffix, `ramps` included | `ResolvedSpansParityRealFfmpegTests` and the new `ResolveRunTimelineCutParityRealFfmpegTests` pass on a two-compile baseline; the resolved head document is byte-identical across two runs of the same inputs; the cut members leave `NotCarried` with a test |
| **Motion** | `motion` (reframes, follow, event moves, flash cues, cut-on-events, the dynamics plan) | A motion real-ffmpeg parity test compares the resolve-step fold with the compile film; cues land within one frame; the inventory's motion members move with tests |
| **Inserts** | `inserts` (plates, mesh, content refs, mattes, reflections, insert audio) | Insert parity real-ffmpeg test; every insert the compile placed is at the same output time; audio matches within the mix bound |
| **Generated clips and grade** | `grade` and the generated-clip/b-roll and seam-bridge inputs | Grade parity test closes `ApproxGrade`; generated clips are placed from the resolved list, not from the compile's output |
| **Censoring** | `censor` and the censor members | A censoring run resolves its windows and placements in the resolve step; the render's guard still holds; the round-trip test on `TimelineRenderCensorEndToEndTests` passes with no compile |
| **Rooms** | No new family: the edit, graphics, colour-grade and dailies rooms' decisions are read by type, as the solo agents' are | A room run's resolved timeline is identical to the same decision from a solo agent; the rooms stop being film producers |
| **Promo and avatar films** | The promo plan (`PromoShadowTimelineWriter`'s output) is resolved by the resolve step in the promo chain's shape; the composition render becomes one film item | `PromoShadowTimelineTests` and the promo parity tests pass from the resolve step; the review step no longer writes the timeline |

After the last slice the compile's shadow list is empty, the conversion no longer inserts a
`shadowOnly` compile, and D2 (the compile's removal) is a separate change with its own list.

## Risks

1. **Step ordering and branch shape.** The resolve step must come after every decision it reads
   and before the render that reads it. In a recipe whose branches each end in a film, a render
   follows each compile; after the compile leaves, that shape becomes "resolve, then render" and
   the conversion and `RendersFollowCompiles` rule must be re-derived from
   `WorkflowStepDependencyGraph`, not from a fixed index. A missed input shows up as an empty lane,
   never as a wrong time, because the fold drops what it cannot anchor.
2. **Retries, Resume and replay must be reproducible.** The step's output and actions are a pure
   function of the step results it reads: item ids come from `TimelineItemKeys`, never from a
   fresh `Guid`, and no timestamp enters an action. The batch id may be fresh because `Replace`
   keys on the step. A test runs the same inputs twice and requires a byte-identical head
   document; a Resume re-runs the step and replaces its batch.
3. **Snapshot binding.** The step exists only in a snapshot made with the switch on. An old
   snapshot keeps its `shadowOnly` compile and no resolve step, and the readers' fallback keeps
   it working. A snapshot is never rewritten after it is taken, so a saved workflow edited later
   cannot change a run that already started.
4. **Credit holds.** The resolve step calls no model and no vendor, so `StepCreditEstimation` must
   price it zero and take no hold. The I/O it does (downloads, probes) costs time, not credits; a
   lane that would need a paid service stays a separate paid step.
5. **The kept-data source moves twice.** During the transition the readers see a resolve step and
   a compile. They must prefer the resolve step for a family that moved and the compile for one
   that has not, by member, not by step. The fallback is per member, and a test covers the mixed
   case.
6. **D2 removal order.** `VideoCompileStepExecutor` cannot be deleted while an old run snapshot
   still holds a compile: Retry and Resume run that snapshot's steps. D2 needs either the
   old-run converter (X1) at Retry/Resume/revision, or a read-only compile kept for old
   snapshots. The two shadow switches (`ShadowTimeline`, `ShadowOnly`) leave the inventory only
   with the step that reads them, and the switch itself (`ENGINE_TIMELINE_RENDER_ENABLED`) is
   removed last, only when no snapshot and no saved workflow references the compile.
7. **Admission is byte-identical with the switch off.** `NewEngine.UsesNewEngineConfig` must
   refuse a recipe that holds the step type when the switch is off, exactly as it refuses
   `useRunTimeline` and `shadowOnly` today. Every slice keeps the existing switch-off golden
   tests unchanged.

## Test plan for the first slice (cut)

1. **Step contract** (`ResolveRunTimelineStepExecutorTests`): reads the artifact and the decision
   by type; writes one `Replace` batch keyed to the step; a retry replaces rather than stacks; a
   missing artifact fails with `RENDER_PART_UNSUPPORTED`; no writer registered fails with
   `RENDER_NOT_WRITTEN`; the step is not cacheable; the output carries `resolvedSpans` and
   `timelineDrops`.
2. **Kept-data source** (`KeptDataSourceTests`): `FootageAnchorsPart` and
   `TimelineRenderStepExecutor` read `resolvedSpans` from the resolve step, then from a compile
   when there is none; a mixed run reads each member from the step that wrote it.
3. **Switch-off is byte-identical**: the existing compile golden tests and the
   `NewEngine` conversion tests pass unchanged; a saved recipe with a resolve step is refused
   with `RENDER_SETTING_UNAVAILABLE` when the switch is off.
4. **Real-ffmpeg parity from a two-compile baseline**: the same run's decision is rendered twice,
   once by `VideoCompile` and once by `TimelineRender`, and compared on the parity report's bounds
   (SSIM at least 0.97, PSNR at least 35 dB, loudness within 0.5 LU, every planned cue onset
   within one frame, zero `no_parity` drops). The new `ResolveRunTimelineCutParityRealFfmpegTests`
   builds the head from both writers' batches: `cut` from the resolve step (committed first), then
   `grade`, `motion`, `audio`, `captions`, `graphics`, `inserts`, `mediaOverlays`, `seams`, `mix`,
   `ramps` and `censor` from the compile (committed second), folded in that Sequence order. The
   existing `ResolvedSpansParityRealFfmpegTests` and `SeamParityRealFfmpegTests` are the pattern to
   extend, and `VideoCompileNarrationAndFormatTests` holds the existing compile-versus-fold
   real-ffmpeg cases.
5. **Reproducibility**: two runs of the same inputs produce a byte-identical head document and
   the same action JSON (item ids only, no fresh ids, no clock).
6. **Drift guard**: a test that the compile's shadow list no longer holds `cut` when the resolve
   step is present, and that `VideoCompileParityInventory` still decides every config member
   (`ParityCheckTests` unchanged).
7. **Inventory**: the cut-planning members move from `NotCarried` to `Parity` with the test above;
   the encoder members stay `NotCarried` until D2.

## What this does not do yet

- The compile's own film is not compared byte for byte in production; parity is judged on the
  measured report, as every other edition is.
- Promo and avatar films need their composition render to become one film item before their plan
  can move; until then the promo writer still runs at the review.
- The old-run converter (X1) is a separate piece; without it, old snapshots keep the compile and
  D2 cannot remove it.
