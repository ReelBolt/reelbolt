# Coverage ledger: l5f planner family (RunTimelinePlannerTests main file members)

Status: COMPLETE. Ported ones live in `RunTimelinePlannerTests.RenderPort*.cs` (test names prefixed `Render_port_`). Plan-to-render harness: `PlanToRenderHarness` (one additive `Entitlements` property).

Words: ported = new test passes; moot = compile plumbing; not ported = still owed.

| Old test | New test / status |
|---|---|
| Out_of_order_keep_spans_are_sorted_and_reported | ported: Render_port_out_of_order_keep_spans_are_sorted_and_reported |
| Overlapping_keep_spans_are_merged_and_reported | ported: Render_port_overlapping_keep_spans_are_merged_and_reported |
| Padding_is_clamped_at_media_boundaries... | ported: Render_port_padding_is_clamped_at_media_boundaries... |
| Spans_shorter_than_MinSegmentMs_are_dropped | ported: Render_port_spans_shorter_than_MinSegmentMs_are_dropped |
| MaxSegments_caps_the_number_of_compiled_segments | ported: Render_port_MaxSegments_caps_the_number_of_rendered_segments |
| Encoder_select_filter_uses_half_open_gte_lt... | ported as frame-exact clip length: Render_port_each_kept_span_is_exactly_its_own_length_with_no_extra_frame (gte/lt text itself moot: compile select expression) |
| Source_with_no_audio_stream_produces_a_video_only_filtergraph... | ported: Render_port_source_with_no_audio_stream_renders_without_an_audio_graph_and_reports_why |
| No_overlay_compile_with_many_segments_stays_on_the_inline_filter_complex_path | ported (render completes, 50 NTSC clips): Render_port_fifty_segments...; inline-vs-script argv choice is moot |
| Music_input_is_the_last_ffmpeg_input... | ported via music plan: Render_port_music_is_the_last_audio_input_mixed_with_the_dialogue_branch |
| (config-named music, same member's setup) | ported: Render_port_a_music_track_named_by_config_alone_reaches_the_render |
| MuteSourceAudio_drops_the_clips_own_sound... | ported: Render_port_MuteSourceAudio_...; limiter assertion ported: Render_port_music_that_is_the_whole_soundtrack_goes_through_a_peak_limiter |
| MusicGainDb_zero_passes_the_track_through... | ported: Render_port_MusicGainDb_zero_... |
| LoudnessTarget_adds_a_sentence... | ported (timeline Program.Loudness + loudnorm I=-14): Render_port_LoudnessTarget_reaches_the_run_timeline...; explanation sentence ported: Render_port_LoudnessTarget_adds_a_sentence_saying_what_was_done_or_why_not |
| GeneratedClipAudio_decides_whether... | ported: Render_port_GeneratedClipAudio_decides...; Mute case ported |
| GeneratedClipAudio_Keep_leaves_the_music... | ported: Render_port_GeneratedClipAudio_Keep_...; Mute row ported |
| Source_with_no_audio_stream_and_music_uses_the_music_track_alone... | ported: Render_port_source_with_no_audio_stream_and_music_... |
| LoopToFit_with_a_track_shorter... | ported: Render_port_LoopToFit_... |
| PlayOnce_with_a_track_shorter... | ported: Render_port_PlayOnce_... |
| EnableColorGrade_false..., Warm_grade_plan..., Grade_plan_with_look_None... | ported: RenderPortGrade (3 tests) |
| Overlay_whose_full_window..., Overlay_already_starting..., Overlay_window_is_clamped... | ported as title clip windows: RenderPortGraphics |
| Valid_rendered_asset_overlay..., Plain_text_overlay_and_rendered_asset_overlay... | ported |
| Rendered_asset_overlay_with_unrecognized_extension... | moot: the compile's local scratch file naming |
| Applied_insert_adds_its_own_input..., A_one_keyframe_insert..., InsertContentProjectFileId..., A_planned_insert_may_name..., A_curved_plate..., A_FLAT_plate... | ported: RenderPortInserts. Render warps a full-canvas alpha layer, so the compile's alphamerge / [sia0] window-origin text is moot (asserted perspective, eval=frame, rgba, split/no-split instead) |
| A_planned_insert_naming_its_own_render_registers..., A_Step_reference_that_does_not_resolve..., A_StepResult_analysis_source_outside_the_project... | already present as plan-level tests in RunTimelinePlannerTests.cs; no render counterpart (harness DB has no registrar; drops happen before the timeline) |
| Output_policy_caps..., ..._emits_no_filter_at_all..., No_organization_means_no_output_policy... | ported via planCap in render report: RenderPortOutputPolicy |
| Output_policy_composites_the_watermark... | ported |
| Output_policy_is_recorded_as_skipped_when_the_compile_is_a_stream_copy | moot: stream-copy mode no longer exists |
| Timeline_provenance_records_the_applied_output_policy | moot: the compile's v1 timeline manifest sidecar |
| Planned_cue_is_resolved_delayed..., Source_with_no_audio_stream_and_no_music_mixes_the_cue... | ported: RenderPortSfx |
| Timeline_manifest_cut_rationales_follow... | ported: Render_port_cut_rationales_follow... |
| Explicit_step_order_decision_reference..., Successful_compile_resolves_ProjectFile_source... | ported: RenderPortSources |
| Encode_is_metered..., A_failed_encode_records_no_encode_usage, Encode_failure_still_uploads_the_edl_once..., Successful_compile_sets_ArtifactStorageKey_and_OutputStorageKey..., Successful_compile_sets_TimelineStorageKey, TimelineStorageKey_survives_cache_hit_rerun, VideoCompileStep_generates_and_uploads_timeline_manifest... | moot: compile encode metering, EDL upload, storage keys and manifest sidecar |
| Timeline_video_track_carries_the_upstream_agents_real_name_and_provider, Unresolvable_provenance_step_degrades..., A_bare_mocked_scope_factory..., Room_sourced_decision_provenance_* (2), Each_room_kind_falls_back_to_its_own_builtin_director | moot: provenance of the v1 manifest (run timeline items carry no Provenance) |
| T5_Voiceover_and_generated_clips_together... | ported: Render_port_T5_voiceover_and_generated_clips_together_play_the_generated_clip_and_both_lines. The refusal is kept as Render_port_T5_lines_whose_voice_is_unknown_are_refused_for_consent (passes) |
| BeatSyncTests: pure BeatSyncPlanner / MusicBeatProbe members (12) | unchanged: still in BeatSyncTests.cs (no compile involved) |
| BeatSyncTests: With_no_measurement, Narration_over_muted_clips, A_failed_loudness_measurement, implicit loudness, A_beat_synced_program_with_auto_transitions, Off_adds_nothing | plan-level assertions still in BeatSyncTests.cs; remaining compile-only assertions were loudness measure passes (moot: compile loudness pass) |
| BeatSyncTests.Cuts_land_on_the_bars_and_the_drop... | ported: Render_port_cuts_land_on_the_bars_and_the_drop_of_the_measured_track |
| BeatSyncTests.Without_music_nothing_moves... | ported: Render_port_without_music_nothing_moves |
| BeatSyncTests.A_target_length_survives_cutting_to_the_beat | ported: Render_port_a_target_length_survives_cutting_to_the_beat |
| BeatSyncTests.A_cut_snapped_to_the_beat_stays_on_the_beat_through_speech_safe_cuts | ported: Render_port_a_cut_snapped_to_the_beat_stays_on_the_beat_through_speech_safe_cuts |
| VideoCompileProgramPlanShadowTests.A_new_engine_compile_with_program_fades... | ported: Render_port_program_fades_reach_the_run_timeline_and_the_render |
| VideoCompileResolvedSpansShadowTests.The_compiles_own_timeline_holds_one_clip_per_resolved_span... | ported: Render_port_one_clip_per_resolved_span_with_the_blend_on_the_edge_of_the_two_clips |
| VideoCompileResolvedSpansShadowTests.A_refold_without_the_kept_spans... | moot: tested the compile's shadow FoldingWriter refold with spans withheld |
| VideoCompileResolvedSpansShadowTests.A_compile_that_is_not_on_the_new_engine... | moot: the off-engine compile path no longer exists |
| PinnedPlan (5 incl. 3 theory rows) | ported: Render_port_a_PinInsert_plan_composites..., Render_port_a_model_written_plan_naming_the_same_key..., Render_port_a_PinInsert_plan_key_outside_the_project_or_not_media_is_dropped (3) |
| SpeechSafeCutsTests.The_compile_cuts_no_word_when_snapping_is_on_and_reports_it | ported: Render_port_the_plan_cuts_no_word_when_snapping_is_on_and_reports_it |
| UnitLengthFit.A_word_timed_compile_fits_the_target_at_unit_ends_and_reports_it | ported: Render_port_a_word_timed_plan_fits_the_target_at_unit_ends_and_reports_it |
| CustomFilmWorkflowParityTests.A_custom_three_step_workflow... | moot: old-path vs new-path parity measurement; conversion covered by CustomFilmWorkflowConversionTests |
| EditTimelineLineageEngineTests.The_seeded_multi_cut_chain... | moot: seeds from v1 TimelineManifest sidecars only the compile wrote |
