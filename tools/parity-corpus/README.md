# parity-corpus

Phase 2 report (docs/design/shared-project-engine.md, "Shadow timeline"): compares the shadow render
(`TimelineRenderer` on the run-timeline snapshot) with the compile output on the deterministic
render-quality facts and emits the parity list per `LineageConfigCoverage` row:
feature -> faithful / approximate / missing.

- Comparison core: `inference/src/ReelBolt.WorkflowEngine/Services/Video/Parity/ParityComparer.cs` (pure; duration and cut
  positions within one frame, loudness, frozen runs, contrast). Tolerances in `ParityTolerances`.
- `run.sh <facts-dir> <out-dir>`: runs the harness test, which for each `<run>.compile.json` / `<run>.shadow.json` pair in the facts directory, writes
  `<run>.parity.md`. Facts files hold the `ParityFacts` shape (camelCase). Fixture pairs live in `fixtures/`.
- Live runs: produce the facts files from the corpus runner (`corpus.sh` on
  the baseline-corpus branch of the shared-project-engine work) by measuring both outputs with the Quality helpers;
  this tool never starts a run itself.

Two-video mode: `run.sh --videos <compile.mp4> <shadow.mp4> <out-dir> [run-id]` measures both films with
`ParityFactMeasurer` (ffprobe duration, ebur128 loudness, shot-detector cuts, frozen runs and weakest contrast on a
sampled grid) and writes the facts JSON pair plus the parity list. Run it on an otherwise idle host, one test run at a time.

Grading rules (the parity list is read when judging whether VideoCompile can be retired, so a false faithful is the dangerous direction):
- Missing or failed evidence grades Missing, never Faithful: an unmeasured compile or shadow fact, a failed or timed-out
  loudness pass (reported with its reason), and any feature with no evidence of its own.
- A film-wide fact is not evidence for one feature. A feature is Faithful only on explicit `ParityFeatureEvidence` from the
  shadow snapshot (S12-S15 supply it by `LineageConfigCoverage` name). Listing a feature in `<run>.features.txt` (facts mode) or
  `PARITY_FEATURES=Name,Name` (two-video mode) says the run exercised it and grades it from the film-wide fact of its family,
  capped at Approximate. Every other non-irrelevant feature is Missing. Irrelevant rows are not_applicable.
- The frame contrast spread fact is the median frame-wide luma spread (95th over 5th percentile), not text contrast; a pair
  of flat films grades at most Approximate. An unknown frame rate grades duration and cuts Missing.
- Several pieces of evidence for one feature keep the worst verdict; evidence is capped by the film-wide fact its family depends
  on (a feature is never better than that fact).

Before the parity report relies on this (open conditions, not done here):
- An adapter from `TimelineActionKind` and `no_parity` drops to `LineageConfigCoverage` names. Evidence here is keyed by
  coverage name, so the shadow snapshot's own vocabulary has to be mapped to it.
- S12's `RegionArgv.Approximations` in a structured feature-to-reason shape. `ParityComparer.EvidenceFromApproximations`
  takes that shape (feature -> reason) and grades each Approximate with the reason; S12 does not produce it yet.
- The harness does not itself render a shadow snapshot with `TimelineRenderer` or call corpus.sh; it takes two finished films
  or measured facts. Wiring the live corpus runner waits on S04/S05 snapshots.

## Parity report (two films of one run)

`run.sh --report <edition-dir>` compares the TimelineRender film with the VideoCompile film of one run and prints a pass or fail per check with
the measured value against its bound: picture (SSIM, PSNR, frames, duration), sound (loudness, true peak, cue onsets), coverage (no_parity drops, open
`VideoCompileStepConfig` members from `VideoCompileParityInventory`) and cut quality (cut_inside_sentence, cut_mid_word). A bound no measured
data supports prints "uncalibrated". It is a measurement report: nothing is decided or switched by it, and nothing on a customer path calls it.
The directory holds `<edition>.compile.mp4` and `<edition>.render.mp4`; `<edition>.plan.json`, `.config.json`, `.drops.json` and
`.render.quality.json` are optional and a missing one prints "not measured". Code: `ParityCheck.cs`, `ParityCheckMeasurer.cs`, `ParityCorpusRunner.MeasureAndReportAsync`.
