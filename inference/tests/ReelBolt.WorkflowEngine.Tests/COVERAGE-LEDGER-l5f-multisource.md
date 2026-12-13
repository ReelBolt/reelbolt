# Coverage ledger: l5f multi-source family

Status words: ported (test passes on the render), moot (compile plumbing only), env-gated (not runnable here).

The reference is now the plan: where the old test compared the compile's film, the port checks the rendered film against what the plan committed
(its resolved spans, its canvas, its graphics report) or against a film built by the same filter builders the compile used.
The planner in every port answers the `-filters` probe with the real ffmpeg's filter list (`AnswerWithTheRealFilterList`); the default
mock list has no xfade, which made every blend a dip and was the whole cause of the earlier mixed-seam failure.

| Old test | New home | Status |
| --- | --- | --- |
| MultiSpanLayout: A_film_cut_from_two_spans_keeps_every_channel (4 cases) | RunTimelinePlannerMultiSourceLayoutTests.cs | ported (4) |
| MultiSpanLayout: A_video_over_the_film_leaves_the_layout (2 cases) | RunTimelinePlannerMultiSourceOverlayTests.cs | ported (2) |
| MixedSeam: Different_seam_kinds_in_one_program | RunTimelinePlannerMultiSourceSeamTests.cs | ported |
| MixedSeam: A_timeline_made_from_other_seam_words_is_seen_as_different | none | moot: tested the parity measurement's own discrimination |
| ResolvedSpans (4 tests, 6 cases) | Video/Parity/ResolvedSpansRenderRealFfmpegTests.cs | ported (6) |
| VideoCompileResolvedSpansShadow: one clip per span + refold | RunTimelinePlannerResolvedSpansRenderTests.cs | ported |
| VideoCompileResolvedSpansShadow: refold without spans | RunTimelinePlannerResolvedSpansRenderTests.cs | ported |
| VideoCompileResolvedSpansShadow: not on the new engine | none | moot: the compile's non-shadow mode no longer exists |
| CutPlanning: 9 member families (22 cases) | RunTimelinePlannerCutPlanningRenderTests.cs | ported (22) |
| CutPlanning: Two_compiles_of_the_same_input | none | moot: baseline of the parity measurement |
| CutPlanning: Dropping_the_compiles_resolved_spans | RunTimelinePlannerCutPlanningRenderTests.cs | ported |
| ResolveRunTimelineCut (8 tests, 10 cases) | RunTimelinePlannerResolveCutRenderTests.cs | ported (10), the plan replaces the compile as the reference |
| FormatFit (2 tests, 4 cases) | RunTimelinePlannerFormatFitRenderTests.cs | ported (4) |
| CoveredRecipeDefaults (10 recipes) | Video/Parity/CoveredRecipeDefaultsRenderRealFfmpegTests.cs | ported (10) |
| VideoDerushSubShotRealFfmpeg (5) | RunTimelinePlannerDerushSubShotRenderTests.cs | ported (5) |
| VideoCompileRealFfmpegWorkspace: expected program inside the workspace | RunTimelinePlannerWorkspaceFilmRenderTests.cs | film properties ported; the session-directory argv checks are moot (compile executor's workspace plumbing) |
| VideoCompileRealFfmpegWorkspace: opaque webm dropped | RunTimelinePlannerWorkspaceFilmRenderTests.cs | ported |
| VideoCompileRealFfmpegWorkspace: remuxed ALPHA_MODE webm composited | RunTimelinePlannerWorkspaceFilmRenderTests.cs | ported |
| T012LiveEvidence (2) | none | env-gated: needs the captured trial responses (T012 trials variable), absent from the repo; the old test was T012TrialFact-gated the same way |
