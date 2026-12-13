# Coverage ledger: l5f captions, overlays, titles, motion, camera profile, generated clips

Status key: ported (passing) | moot (compile plumbing) | not ported (no budget reached it).

## CaptionCompileTests -> CaptionsRenderTests.cs
| Old | New | Status |
|---|---|---|
| EnableCaptions_false_leaves_the_voiceover_filtergraph... | EnableCaptions_false_leaves_the_voiceover_graph_and_summary_shape_untouched | ported |
| Subtitle_captions_are_burned... | same name | ported |
| With_libass_the_captions_are_one_ass_filter... | Karaoke_captions_sit_at_the_top_in_the_styles_automatic_font... | ported; the ASS script itself is moot (the render burns captions with drawtext) |
| A_missing_fonts_directory_falls_back_to_DejaVu... | same name | ported |
| A_caption_colour_outside_the_allowlist... | same name | ported |
| Karaoke_without_word_alignment_degrades... | same name | ported |
| ReplaceDialogue_gates_the_dialogue_cut... | same name | ported |
| Transcript_captions_need_no_voiceover_and_write_SRT_and_VTT... | same name | ported |
| Transcript_captions_with_drawtext_only_still_burn... | Transcript_captions_burn_through_textfiles_and_the_caption_text_never_enters_the_argv | ported |
| A_translation_replaces_the_words... | same name | ported |
| The_latest_run_of_the_translation_step_is_the_one_burned | same name | ported |
| A_config_tuned_for_a_narrow_burned_style... | same name | ported |
| An_unreadable_translation_keeps_the_original_words... | same name | ported |
| Transcript_captions_without_a_transcript_fail..., The_default_voiceover_source_has_no_transcript_keys..., A_blocked_caption_fails..., Captions_proceed_on_allow_review_and_unavailable, EnableCaptions_with_stream_copy... | CaptionPlanTests.cs (already restored) | ported earlier |
| EnableCaptions_false_does_not_call_the_gate... | CaptionPlanTests.cs gate cases | ported earlier (graph half covered by the first row) |

## VideoCompileMediaOverlayTests -> MediaOverlayRenderTests.cs
| Old | New | Status |
|---|---|---|
| Off_changes_nothing_on_the_single_source_path / segmented_path | same names | ported |
| A_card / An_inset on the single source path and the segmented path (4) | same names | ported |
| Card_audio_keep_leaves_the_program_audio_untouched | same name | ported |
| Card_audio_mute_ramps_to_silence... | same name | ported (render ramps in dB over two frames, not the compile's 50 ms expression) |
| The_brief_card_audio_choice_overrides_the_card | same name | ported |
| A_mixed_video_overlay_now_mixes_its_audio... | same name | ported |
| Overlay_inputs_sit_after_sources_and_before_music_voiceover_and_sfx | none | moot as written (the compile's global input numbering; the render builds one argv per region); the all-stages-together film is not ported |
| the config-failure and plan-miss members | RunTimelineMediaOverlayTests.cs (already restored) | ported earlier |

## VideoCompileMediaOverlayShadowTests
| Old | New | Status |
|---|---|---|
| A_new_engine_compile_with_a_card_and_an_inset... (2 cases) | A_new_engine_run_with_a_card_and_an_inset_puts_both_on_the_run_timeline_and_a_refold_matches (2 cases) | ported |
| A_compile_that_is_not_on_the_new_engine_writes_nothing_new... | none | moot (compile-vs-engine switch) |

## VideoCompileMediaOverlayRealFfmpegTests -> MediaOverlayRenderRealFfmpegTests.cs
| Old | New | Status |
|---|---|---|
| A_card_and_a_half_opacity_inset_composite_onto_the_real_program | same name | ported |
| A_play_once_inset_ends_early_and_the_film_shows_after_it | same name | ported |
| A_card_with_CardAudio_Keep_leaves_the_program_audio_audible | same name | ported |

## Parity FadesOverOverlay -> Video/Parity/FadesOverOverlayRenderRealFfmpegTests.cs
| Old | New | Status |
|---|---|---|
| The_program_fades_play_over_a_picture... (still, video) | The_program_fades_play_over_a_picture_shown_over_the_film (2 cases, absolute picture and sound levels) | ported |
| A_speed_ramp_over_a_still_card_plays_as_the_compile_plays_it | A_speed_ramp_over_a_still_card_plays_with_the_card_and_the_fades | ported |
| A_timeline_without_the_fades_is_seen_as_different (2), A_timeline_without_the_speed_ramp_is_seen_as_different | none | moot (negative controls of the parity comparison) |

## Parity TitleOverlay -> Video/Parity/TitleOverlayRenderRealFfmpegTests.cs
| Old | New | Status |
|---|---|---|
| The_title_box_draws_as_the_compile_draws_it (3) | The_title_box_draws_its_colour_inside_the_band_and_nothing_outside_the_window (3) | ported |
| The_title_text_draws_as_the_compile_draws_it (3) | The_title_text_draws_in_its_colour_where_its_anchor_puts_it (3) | ported |
| Windows_and_fades_draw_as_the_compile_draws_them (3) | Windows_and_fades_show_each_title_only_inside_its_window (3) | ported |
| A_plan_member_changes_the_compiles_film_and_the_timeline_follows_it (7) | A_plan_member_changes_the_rendered_film (7) | ported |
| A_plain_title_without_the_compiles_look_does_not_match, The_unchanged_look_stays_inside_the_limits..., One_changed_value_fails_the_comparison (11) | none | moot (parity measurement: they test the comparison, and the compile drawtext reference is gone) |

## Trial watermark and configured music (RunTimelinePlannerTests B8b and music members) -> MusicAndWatermarkRenderTests.cs
| Old | New | Status |
|---|---|---|
| Output_policy_composites_the_watermark_when_a_raster_is_configured_and_present | A_trial_plan_composites_the_watermark_on_the_capped_frame_from_its_own_input | ported |
| Output_policy_emits_no_filter_at_all_when_the_plan_caps_nothing | A_plan_without_the_watermark_never_reads_the_configured_raster | ported |
| Deterministic_music_track_is_applied..., Music_input_is_the_last_ffmpeg_input... | Music_named_only_by_the_config_is_applied_and_mixed_into_the_render | ported |
| MuteSourceAudio_drops_the_clips_own_sound_and_plays_the_music_alone | Music_that_is_the_whole_soundtrack_plays_through_the_peak_limiter | ported |
| Timeline_provenance_records_the_applied_output_policy | none | moot (compile manifest node) |

## Parity OverlayRealFfmpegTests -> Video/Parity/OverlayRenderRealFfmpegTests.cs
Four tests, already render-direct (RegionFilterGraphBuilder plus real ffmpeg); restored with the fact measurer replaced by an ffprobe helper. ported.

## Parity BandTitleEditRenderRealFfmpegTests -> Video/Parity/BandTitleRenderRealFfmpegTests.cs
One theory (four cases), render-direct; restored. ported.

## VideoCompileMotionTests -> MotionRenderTests.cs
| Old | New | Status |
|---|---|---|
| Motion_plan_applies_through_the_primitives... | same name (and renders each applied cue) | ported |
| With_motion_off_a_plan_renders_no_zoom_or_motion_filters | same name | ported |
| A_plan_flash_renders_the_same_graph_as_the_hand_written_flash | same name | ported (the render draws the flash as a white alpha layer, not drawbox) |
| Motion_off_is_byte_identical_even_with_a_plan_configured | Motion_off_renders_byte_identical... | ported |
| Hand_written_moves_ramps_and_flashes_are_exempt_from_reasons | Hand_written_moves_ramps_and_flashes_render_without_reasons | ported |
| follow, event-move, no-reason, cue cap, unreadable plan | RunTimelineMotionTests.cs (already restored, plan level) | ported earlier |

## SourceCameraProfileCompileTests -> CameraProfileRenderRealFfmpegTests.cs
| Old | New | Status |
|---|---|---|
| An_explicit_profile_converts_the_source_tags_the_output... | same name | ported |
| An_hdr_source_ignores_the_profile_with_a_warning... | same name | ported |

## VideoCompileGeneratedClipsTests -> GeneratedClipsRenderTests.cs
| Old | New | Status |
|---|---|---|
| EnableGeneratedClips_false_is_byte_identical... | same name | ported |
| Unsupported_purposes_degrade... | same name (graphs, not argv) | ported |
| Cutaway_whose_anchor_was_cut_away_degrades... | same name | ported |
| Cutaway_replaces_picture_only... | same name | ported |
| SeamBridge_is_spliced..., WholeShots_chooses..., ColdOpen_and_EndCard..., At_most_MaxGeneratedClips..., GeneratedClipAudio_Auto... | same names | ported |
| A_bridge_whose_anchor_the_whole_shot_fit_dropped... | same name | ported or GEN-failing, see the run; passed |
| GeneratedClipAudio_Mute... | same name | ported |
| ScreenContent_is_composited... | same name | ported |
| The_music_bed_spans... (muted), Lift_windows_planned_for_the_body... | The_music_bed_spans..., Lift_windows_planned_for_the_body_do_not_run_past_the_program_end | ported |
| EnableGeneratedClips_false_is_byte..., deferred/TakeSelection/stream-copy/manifest members | RunTimelineGeneratedClipsTests.cs (already restored) | ported earlier |

## Harness additions
`PlanToRenderHarness.ArgvProbeFor` (one optional property used by the render probe fake). `PlanToRenderHarness.Entitlements` and `WatermarkAssetPath` (the run's plan and the render's raster). Everything else is in the new `FamilyRenderFixture.cs`.

On l1 the harness cannot see the anchors a commit folded with (`TimelineCommitRequest.Anchors` is L5-only), so the two `A_new_engine_run_with_a_card_and_an_inset...` refold cases fail there with a NullReferenceException on `PlannedAnchors`: a harness gap on l1, not a product bug.
