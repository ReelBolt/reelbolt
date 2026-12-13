# Coverage ledger, lane l5f-voice: voiceover, voice mix, narration, channel layout

Old tests are from `311372ad2a`. New tests are `RunTimelinePlannerTests` members (partial files `RunTimelinePlannerTests.VoiceFamily*.cs`, helpers in `RunTimelinePlannerTests.VoiceFamily.cs` and `VoiceFamilyRealMedia.cs`) run through `PlanToRenderHarness`. Voiceover facts (`fit`, `lineCount`, `sourceSpeechGuard`, `voiceMix`) live on the plan output, which is what the render reads; each ported test also requires the render to complete. Parity-only members (compile vs timeline) are ported as absolute assertions on the delivered film.

Status: ported, moot (reason).

## RunTimelinePlannerVoiceoverFitTests
| Old | New | Status |
|---|---|---|
| Narration_line_that_runs_into_the_next_lines_shot... | Voice_fit_a_narration_line_that_runs_into_the_next_lines_shot... | ported |
| Narration_line_carries_over_a_cut... | Voice_fit_a_narration_line_carries_over_a_cut... | ported |
| Narration_lines_that_fit_their_containing_shots... | Voice_fit_narration_lines_that_fit_their_containing_shots... | ported |
| A_narration_line_whose_start_rounds_onto_its_shots_end... | Voice_fit_a_narration_line_whose_start_rounds_onto_its_shots_end... | ported |
| No_resolved_narration_lines_records_no_resolved_lines... | Voice_fit_no_resolved_narration_lines_records_no_resolved_lines... | ported |
| Empty_narration_plan_reports_zero_declared_lines... | Voice_fit_an_empty_narration_plan... | ported |
| Partially_applied_narration_reports_the_declared_line_count... | Voice_fit_partially_applied_narration... | ported |
| EnableVoiceover_false_emits_no_voiceover_node_and_an_argv_and_EDL_untouched... | Voice_fit_EnableVoiceover_false_emits_no_voiceover_node_and_a_render_graph_untouched... | ported (render graph and inputs instead of EDL bytes; the EDL no longer exists) |

## RunTimelinePlannerTests.VoiceoverSourceSpeechGuard
| Old | New | Status |
|---|---|---|
| Guard_narrated_film_drops_source_sound_exactly_like_MuteSourceAudio_and_warns | Voice_guard_a_narrated_film_drops_source_sound_exactly_like_MuteSourceAudio_and_warns | ported |
| Guard_speech_on_camera_footage_only_warns_and_leaves_argv_untouched | Voice_guard_speech_on_camera_footage_only_warns... | ported |
| Guard_source_without_speech_changes_nothing | Voice_guard_a_source_without_speech_changes_nothing | ported |
| Guard_unreadable_speech_facts_change_nothing | Voice_guard_unreadable_speech_facts_change_nothing | ported |
| Guard_never_fires_when_the_mode_or_mute_is_explicit (3 cases) | Voice_guard_never_fires_when_the_mode_or_mute_is_explicit (3 cases) | ported |

## RunTimelinePlannerTests.VoiceoverGuardQa
| Old | New | Status |
|---|---|---|
| QA_guard_case_a_argv_differs_from_the_unmuted_compile | Voice_guard_case_a_render_graph_differs_from_the_unmuted_film | ported |
| QA_guard_case_a_headroom_matches_explicit_mute | Voice_guard_case_a_headroom_matches_an_explicit_mute | ported |

## VideoCompileVoiceMixShadowTests
| Old | New | Status |
|---|---|---|
| A_duck_dialogue_compile_hands_its_line_and_gate_to_its_own_fold_and_a_refold_matches | Voice_mix_a_duck_dialogue_plan_lays_its_line_and_gate... | ported (refold checked as stored-anchor facts equal planned-anchor facts) |
| A_line_running_past_the_last_picture_puts_a_hold_clip... | Voice_mix_a_line_running_past_the_last_picture... | ported |
| A_compile_that_is_not_a_timeline_edition_keeps_no_voice_mix_and_registers_no_lines | Voice_mix_a_line_the_registrar_cannot_file_refuses_by_name... | ported in part; the non-edition arm (ShadowOnly off, `NARRATION_LINE_NOT_PLACED`) is moot: the compile-plus-advisory-shadow split no longer exists, every run plans a run timeline; the refusal of an unfiled line is asserted with `NARRATION_LINE_HAS_NO_FILE` |
| A_line_spoken_in_a_project_voice_is_registered_under_it_and_kept_with_that_voice | Voice_mix_a_line_spoken_in_a_project_voice... | ported |

## Parity: VoiceLineMix
| Old | New | Status |
|---|---|---|
| The_lines_sit_in_the_mix_as_in_the_compile... | Voice_levels_the_lines_sit_in_the_mix... | ported (absolute levels: film -3 dB program gain, voice, pickup alone, first frames) |
| A_line_one_frame_off_is_seen_as_different (2 cases) | same test (first-two-frames and before-the-line windows pin the frame) | ported |
| A_timeline_that_was_not_given_the_lines_is_seen_as_different | Voice_levels_a_plan_that_was_given_no_lines... | ported |

## Parity: VoiceoverWholeSourcesShadow
| Old | New | Status |
|---|---|---|
| A_shadow_only_whole_sources_compile_lays_every_line_and_films_like_the_old_compile | Voice_whole_sources_a_muted_whole_sources_plan... | ported (lines at their frames, length, silence and line levels) |
| A_whole_sources_compile_whose_lines_are_not_registered_refuses_by_name... | Voice_whole_sources_lines_that_cannot_be_registered_refuse_by_name... | ported (code is `NARRATION_LINE_HAS_NO_FILE`; ShadowOnly-off arm moot as above) |

## Parity: NarrationHold
| Old | New | Status |
|---|---|---|
| The_last_picture_is_held_as_long_as_the_compile_holds_it (2 cases) | Voice_hold_the_last_picture_is_held... (2 cases) | ported |
| A_timeline_that_was_not_given_the_hold_is_seen_as_different | Voice_hold_a_line_that_fits_the_picture_adds_no_hold | ported as the no-hold control |
| A_hold_that_is_a_different_length_is_seen_as_different | none | moot: pure compile-vs-timeline parity negative control |

## Parity: ChannelLayout
| Old | New | Status |
|---|---|---|
| The_timeline_delivers_the_layout_loudness_and_true_peak_the_compile_delivers (7 cases) | Voice_layout_the_render_delivers_the_source_layout... (7 cases) | ported |
| A_timeline_forced_to_stereo_is_seen_as_different (2 cases) | none | moot: parity negative control |
| A_program_with_a_music_bed_mixed_in_is_stereo_on_both_paths | Voice_layout_a_mono_film_with_a_music_bed... | ported |
| A_mono_film_with_one_voice_over_line_is_stereo... | Voice_layout_a_mono_film_with_one_voice_over_line... | ported |
| A_mono_film_with_more_than_sixty_four_audio_only_seams_is_mono... | Voice_layout_a_mono_film_with_more_than_sixty_four... | ported (the compile's `audioRampSkipped` assertion is moot: compile plumbing) |
| A_film_with_seams_keeps_its_source_layout... (3 cases) | Voice_layout_a_film_with_seams... (3 cases) | ported |
| A_mono_film_forced_onto_the_segmented_path_with_hard_cuts... | Voice_layout_a_mono_film_on_the_segmented_path... | ported |
