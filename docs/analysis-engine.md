# Analysis engine: screening kinds

What the analysis of an uploaded video can tell an agent that cannot watch it, beyond the stored kinds described in [`video-editing.md`](video-editing.md) ("Analysis at upload") and [`editor.md`](editor.md). Each `##` section stands alone.

## Screening kinds switch

One operator switch, `MEDIA_ANALYSIS_SCREENING_ENABLED` (configuration key `MediaAnalysis:Screening:Enabled`, default `false`), gates the screening analysis kinds `screening`, `audio`, `transitions` and `cutpoints`. They are not part of the stored kinds the editor lists.

- **Off.** Every request, response, tool and stored row is what it was, except that a request or a read that names `screening` or a screening kind it produces — `audio`, `transitions`, `cutpoints` (REST request, REST read, the `GetMediaAnalysis` tool, the local engine routes) — is refused with the code `screening_disabled`. `shot_captions`, `shot_look` and `subtitle_track` keep the answer they gave before: the screening reader names them only while the switch is on. An engine that has the switch off answers the same code if a request for a screening kind reaches it.
- **On.** The screening kinds are recognised, and so are `shot_captions`, `shot_look` and `subtitle_track` on the readers that do not name them today. A kind with no implementation answers `screening_kind_not_built`; it never answers an empty result.
- **Where it is read.** The Inference API and the workflow engine through `MediaAnalysis:Screening:Enabled`, the local engine (serve, the stdio MCP and the RPC runtime) through the environment variable at start. All three use `ScreeningOptions.ParseEnabled`: exactly `true` or `false`, ignoring case and spaces; anything else (empty, `1`, `yes`) is `false` and never throws. `docker-compose.yml` passes it to the `inference` and `workflow-engine` services.

## Hardening rules for the layers

- **Access first.** `MediaAnalysisReader` opens project and media access before it looks at a screening kind, on every path (REST read, public API, the `GetMediaAnalysis` tool), switch on or off. A caller without access gets exactly the answer an existing kind gets. An `IScreeningKindReader` is only called after that, and receives the opened access as `ScreeningReadContext.Opened`.
- **Built kinds.** With the switch on, a REST start or estimate of a screening kind with no producer is refused at the API: 409 `screening_kind_not_built`, nothing queued. The API cannot see the engine's producers, so a producer layer registers its kind by adding one class in `ReelBolt.Shared/Analysis/BuiltKinds/` that implements `IBuiltScreeningKind`; a test pins that this list equals the producers' kinds.
- **Metering.** A screening kind that calls a paid provider is added to `MediaAnalysisKinds.MeteredScreening`. `MediaAnalysisKinds.IsMetered(kind, screeningEnabled)` answers true for it only while the switch is on; `IsMetered(kind)` and every answer with the switch off are unchanged.

## The screening read and the readable stored kinds

With the switch on, `shot_captions`, `shot_look` and `subtitle_track` are readable kinds of `GetMediaAnalysis` and of the REST read (`MediaAnalysisReader` and the local `AnalysisReader`), windowed with `fromSec`/`toSec` and paged with `cursor`/`limit` like the others. Their items are the stored entries as they are stored (`startSec`, `endSec`, then every stored field, so a field added to the stored result is read with no change here). `shot_captions` is metered to make; the other two are free. A kind that was never made answers `notAnalysed` with the way to ask for it, never an empty list.

The `screening` kind is one time-ordered read of the whole film, a pure join in `ReelBolt.Shared.Analysis.ScreeningJoin` that the cloud reader and the local reader both call, so the same stored inputs give the same bytes. It joins whatever kinds are stored (shots, shot captions, shot look, transcript with its measured gaps, silence, motion, events, beats, subtitle track) **by time overlap, never by shared ids**: a caption or look goes to the shot it overlaps most, and only when that overlap is at least half the shot (otherwise the shot is stated as `"caption":"none"`); a word, gap, event or subtitle line goes to the shot that holds its middle.

- **Rows, in time order.** One `header` row, then `shot` rows (`{"shot":"s3",...}`) with a `cut` row (`{"cut":"s2|s3",...}`) between every two consecutive shots. Every page starts with the header, so a missing field is always read against the input states.
- **Header.** `film` (`durationSec` and where it came from, `fps`, `frames`, and `times`: `frame exact` when a stored `transitions` kind supplies the shot edges, `approximate` when they come from the shots detector), `shots`, `inputs` (`ready`, `incomplete`, `notMeasured`, `failed` and `unreadable`, each name with its reason or code), `speech` (`words`, or first and last words per line when the film is too long), `counts`, `cutpoints` (how many usable and risky candidates are not listed in the rows, and the no-cut ranges), `audio` (what the spans were found from and the tempo line), `text` (lines read and unreadable), `outsideShots` (what lies outside every shot), `trimmed` (what the read gave up to fit one page), `page` (on a paged read, which rows this page holds), `legend` (the same on every page). An input with no stored row is `notMeasured: not stored`; a stored row that cannot be parsed is `unreadable` with a named code (`<kind>_result_unreadable`, e.g. `cutpoints_result_unreadable`; the same code a single-kind read answers with), never listed as absent.
- **Not measured is never "found nothing".** An input that is `ready` and found nothing in a row leaves the field out; an input that is `notMeasured` or `failed` is named in the header. Frame numbers are left out, and the header says why, when no events analysis gave the frame rate.
- **Shot row.** `shot` (anchor `s{n}`, 1-based in the stored shots order, as `GetMediaAnalysis shots` and the anchor catalogue count them), `t` seconds, `f` frames, then fields grouped by where the value came from: `vis` (vision model: every stored caption field, e.g. `summary`, `subjects`, `mood`, plus `range` when the stored caption does not match the shot's own times), `px` (pixels: `look`, `motion` as class shares then mean, `events`, `otherEvents`), `asr` (speech recognition: `speech` lines `"w4-w9 12.3-15.1 text"` with the first and last word id and time, and the longest `gaps`), `aud` (`silence` ranges with their `g{n}` id) and `file` (the file's own `subtitles`). The stored `cutpoints`, `audio` and `text` kinds add `cp` (the clean cut candidates inside the shot, each `id time grade score window reasons`), `nc` (no-cut ranges clipped to the shot, `from-to reason`), `aud.bed` (the audio spans under the shot, with times when a span does not cover it) and `aud.lm` (landmarks: sections, rises, drops, hits), and `txt` (on-screen text that starts in the shot, `[from, to, role, text]`).
- **Cut row.** `t` and `f`, and only what continues across it: `speechAcross` (a string `w17 10.46-10.52 text`: the word id, its times and the word), `gap` (a measured pause of a quarter of a second or more around it), `silence`, `beat` (`n` and `offsetMs` of a beat within 80 ms), `subtitle` (a caption line across it), `uncovered` (a hole between two shots), `transition` as a string (`cut 0.89`, or `dissolve f179-190 0.80` with the first and last frame) when the transitions layer is stored, and `cp`: the stored cut candidate at that boundary of any grade (`id grade score window reasons`), or `none` when no candidate is stored there.
- **Ids are the other kinds' anchors.** Shots `s{n}`, words `w{n}` (1-based in start order, blank words skipped, as `ReadProjectTranscript` and the anchor catalogue count them), silences `g{n}`, events as stored (`e12`), beats by their 1-based position.
- **One page, honestly.** The default page is up to 200 rows and 16,000 characters, counted as the tool path returns them (with the `<untrusted>` fences), never splitting a row. Seconds are given to 10 ms, frames exactly. If the read of the requested window fits one page only with less detail, it gives up detail in a fixed order and names each step in `trimmed`: the counts of unlisted events (`otherEvents`), caption `subjects`, `look`, the no-cut ranges (`noCutRanges`, still counted in the header), the audio landmarks (`audioLandmarks`), and last the words of long speech lines (first and last words and ids stay). If it does not fit one page even so, nothing is given up: the read is paged at full detail, every page starts with the same header (inputs, legend) plus `page` (`rows 8-20 of 57`), and the cursor is the number of the next row, so a page always ends at a row boundary. A 30-shot, 90 second film with every input at the density of a dense edit (220 words, 60 texts, 150 cut candidates, 80 no-cut ranges, 15 audio spans) is two pages; a 12-shot film with every input is one. A narrower `fromSec`/`toSec` window gets the detail back. The `shot_captions` and `shot_look` kinds always read in full.
- **Strong events.** An event is listed when its strength is at least 0.75 of the detector's 0..1 scale, up to six per shot (the strongest, in time order); the rest are counted by type. A `beat` event is only counted (the beats kind is the grid) and a `transition` with no span at a shot's own start only restates the cut.
- **What it does not carry.** Nothing measured per word beyond the transcript, no loudness curve, no pixels. It also states nothing the detectors did not measure: a shot with no caption is stated as such, a gap the recogniser did not report is not inferred, and an input with no stored row is named in the header, not left out silently.
- **Read-only.** `screening` has no producer. A REST start or estimate of it, and a start that reaches an engine, is refused with 409 `screening_kind_read_only`; it is never queued.
- **Access.** The dispatcher opens project and media access once, before a reader runs; the readers use `ScreeningReadContext.Opened` and never check again.
- **Untrusted text.** On the tool path (`GetMediaAnalysis` on the cloud and the local stdio MCP) caption, subtitle and speech text is fenced as `<untrusted>...</untrusted>`: every text field of `shot_captions`, the `text` of `subtitle_track`, and in `screening` the `vis` fields, the `asr.speech` lines, the `file.subtitles` text, the `speechAcross` string and the text of each `txt` entry. Ids, times, detector words and the `"caption":"none"` marker are not fenced. The REST reads return the stored text raw, as they do for every existing kind. The local stdio tool carries the same description addendum as the cloud tool while the switch is on.
- **Refusals.** Off: `screening_disabled`. A project the caller cannot see, a media token outside the project or a held output answer as for every other kind. The screening read of a media with no shots is `notAnalysed` with a header-only answer that names the missing input.

## Caption fields and speakers kept

With the screening switch on, the captioner's full answer is stored on a `shot_captions` row (`action`, `setting`, `shotScale`, `cameraAngle`, `onScreenText`, `tags`, `timeOfDay`, `lighting`, `visualStyle`, `framing`, `technicalIssues`) and the recogniser's speaker label is stored on each transcript word (`speaker`), normalised per chunk, with `speakerLabelsProvided` on the transcript. Every new field is null and left out of the stored JSON when not set, so a row written with the switch off is byte-identical to one written before.

The screening read carries them:

- **Caption fields.** Every stored caption field present is carried in the shot row's `vis` group under its own name; a field that is absent leaves nothing.
- **Speech lines.** A speaker change splits a speech line, and a line shows its speaker as `[A]` when it differs from the line before it in the same shot.
- **Header `speakers`.** `N speakers` or `1 speaker` when the recogniser labelled words; `labels not provided` when it labelled none (not the same as one speaker); `not recorded` for a transcript stored before labels were kept.

## The transitions kind

Every shot boundary of a file as a person sees it, frame exact and typed. The stored `shots` kind is not changed.

- **Frames.** One ffmpeg pass decodes every frame as a 32x18 grey thumbnail with `-fps_mode passthrough`, so frame N is the Nth decoded frame. `firstFrame` is the last frame that still shows the outgoing picture and `lastFrame` the first frame that shows the incoming one: a cut is two adjacent frames, a dissolve spans its blend. `startSec` and `endSec` are those frames' times, `streamStartTime + frame * fpsDen / fpsNum`, so a stream whose `start_time` is not zero is shifted correctly. When ffprobe gives no start time the answer lists `streamStartTime` in `notMeasured`.
- **Types.** `cut`, `dissolve`, `fade-in`, `fade-out`, `dip-to-black`, `dip-to-white`, `flash`, `wipe`, `whip`, `unknown`. Each boundary carries `confidence` (0 to 1), its `evidence` measures and `splitsShot`. A flash that gives the picture back is one boundary with `splitsShot: false`, never two shots. A fade-in at the head or a fade-out at the tail trims the first or last shot instead of splitting.
- **Shots.** `shots` is the resulting list, `startFrame` to `endFrame` inclusive. A gradual transition's blend frames belong to neither shot.
- **Read.** `GetMediaAnalysis` with kind `transitions` returns the boundaries and the shots as items ordered by `startSec`, each with an `entry` of `boundary` or `shot`, paged by time window like every other kind. The hosted and the local reader return identical items. The local indexer does not produce this kind: a local file with no stored result answers `notAnalysed` with the code `transitions_not_produced_locally`.
- **Refusals by name.** `transitions_source_too_long` (more than 216,000 frames, two hours at 30 fps; nothing is decoded or degraded), `transitions_no_picture` (not applicable), `transitions_no_frame_rate`, `transitions_decode_failed`, `transitions_result_unreadable` (a stored result that cannot be read; a read answers `degraded` with it).
- **Thresholds and why.** None is fitted to a film; each is a ratio or a physical quantity and has a synthetic test in `TransitionTyperTests` or `TransitionsDetectionTests`.
  - A cut moves at least 6% of full scale between adjacent frames, stands out 3x from the local median step (so sustained camera motion is not a cut), is quiet on at least one side (2x the quieter neighbour, so one frame of a ramp is not a cut) and moves the histogram or is overwhelming (20%).
  - A jump cut inside a static shot (a punch-in) is a cut from 2% of full scale (5 grey levels over the thumbnail, above compression noise) when it is 6x the quiet local median and 3x every step within three frames; its confidence is 0.5.
  - Two changes closer than 0.2 s (the shortest shot a viewer reads as a shot) are one effect: a flash when the frames either side differ by under half of the flash's own steps, otherwise a whip.
  - A gradual transition is a run of at least 3 steps above 1.6x the local baseline and 0.6% of full scale, at most 2 s long, whose end-to-end change is at least 8% and adds up coherently (end-to-end change over the sum of the steps is at least 0.5, which a wandering pan does not). Black or white at one end is a fade; a V in the brightness is a dip; a hold of at most 1.5 s between a fade-out and a fade-in of the same colour is one dip. The spread of mid-transition progress across the pixels that differ separates a wipe (done or not done, spread 0.3 or more) from a dissolve (all half done). A run that changes the picture without adding up coherently is a `whip`.
- **Known limits.** A blend over 2 s is not a transition. A transition into near-black picture ends where its steps fall into the noise. A frame-rate that varies inside the file shifts times by the average rate. The decode writes 124 MB of thumbnails to the scratch file at most, and the producer holds two such copies in memory at peak — the read buffer and the typer's signal copy — plus the per-frame arrays, so about 264 MB.

The screening read uses a stored `transitions` kind when there is one. The `transitions` input of its header says whether it is ready, not stored or failed. The boundary row between two shots carries `transition` (a string: the type, for a gradual one `f` and its first and last frame, and the confidence), and a shot row carries `transitions` for the boundaries that do not split it (a flash). When the stored transitions result has a shot list, the shot rows are that list, frame exact, and the header says `shotsFrom: transitions: frame exact`; otherwise they are the stored `shots` and the header says `shotsFrom: shots`. Shot ids `s{n}` count the list `shotsFrom` names, so with `transitions` they can differ from the ids of the `shots` kind. The reader of the `transitions` kind uses the access opened by the dispatcher, like every other screening reader, and the kind is registered as built by `BuiltKinds/TransitionsBuiltKind.cs`.

## The cutpoints kind

Knowing what is in a shot is not knowing where to cut. The `cutpoints` kind answers one question: at which moments is a cut clean, and which stretches must not be cut. It is a screening kind: it exists only while the screening switch is on, and it is refused with `screening_disabled` while off.

**What it reads.** The media's already stored kinds for the same file digest and the same organization, read only (`media_analysis_results`, never another organization's): `transcript` (words and the recogniser's measured gaps), `silence`, `shots`, `motion`, `events`, `beats`, and the screening kinds `transitions`, `audio` and `text` when present. It adds one decode of 16 kHz mono PCM, measured as a 10 ms energy envelope (the mean square of each 10 ms block, smoothed 1-2-1 with its neighbours, in dBFS floored at -80). Nothing else is run or billed. A kind that is not stored is named `notMeasured`, one that is stored but unreadable `failed`, and the result lowers what it claims: with no transcript the kind answers from acoustics and picture and says speech was not measured. If the run's organization is unknown nothing stored is read and the result says so. A file with neither sound nor picture is not applicable; a file longer than two hours is refused with `cutpoints_source_too_long`; a run in which nothing could be measured is refused with `cutpoints_nothing_to_measure`. The local engine does not produce this kind: a file with no stored result answers `notAnalysed` with the code `cutpoints_not_produced_locally`.

**Why word edges alone are not enough.** The recogniser's word edges are off by 0.16 s at the median and 0.46 s at the 90th percentile against a careful reference, so a cut placed on one is often audibly inside the word. The acoustic envelope decides where a word really ends; the recogniser says which pause belongs to which words. The two are reported together, and when they do not coincide the disagreement is reported (`agreement`: `agree`, `disagree` with `disagreementMs`, or `recogniserOnly`).

**Relative to the local level.** The film may have continuous music, so silence never happens. At every 10 ms the reference level is the 90th percentile of the envelope over the surrounding 3 s (1.5 s each side): it tracks how loud the passage is while active and ignores the pauses themselves. A moment is in a dip when it sits at least 6 dB under that reference, and the reference must itself be above -55 dBFS. A dip is a run of such moments at least 80 ms wide; the candidate sits at the minimum (the middle of the bottom plateau), not at a recogniser edge.

### Result shape

The stored result is one JSON object: `version` (`cutpoints-1`), `mediaKey` (the first 16 hex characters of the file digest, the same key the anchor catalogue uses), `durationSec`, `fps`, `inputs` (`name`, `state` ready / notMeasured / failed, optional `note`), `candidates`, `noCut`, `counts` (per grade, number and seconds of no-cut ranges, share of the film covered, candidates suppressed because they fell inside a no-cut range) and `notes`.

A candidate: `id` (`c1`, `c2`... in time order), `timeSec`, `frame` (when the frame rate is known), `score` in [0,1], `grade` (`clean` from 0.60, `usable` from 0.30, otherwise `risky`), `sides` (`audio`, `picture` or `both`: which side of the edit it is safe for; a shot boundary in the middle of a word is `picture`, a picture cut that needs the sound carried across), `reasons` and `anchors`. Reasons carry the measured values and leave out what was not measured or is false: `gapMs` (recogniser gap), `dipDb`, `widthMs`, `silenceMs`, `sentenceEnd`, `phraseEnd`, `shotBoundary` with `transitionType`, `beatOffsetMs` with `downBeat`, `afterMovement`, `agreement`, `disagreementMs`. `anchors` are ids of the anchors the candidate coincides with, in the existing anchor catalogue's scheme `{kind}:{mediaKey}:{local id}` with the `mediaKey` left out: `word:w12` is the catalogue id `word:<mediaKey>:w12` (words are numbered over the non-blank words in start order), `shot:s3`, `silence:g2`, `beat:5`. An agent acts through the existing anchor and snapping surface with the full id.

A no-cut range: `startSec`, `endSec`, `reason`, `scope` (`audio`, `picture`) and `sure` (0 to 1, how sure the range is real), plus `count` for merged words. A candidate never lies inside a range of a side it claims; a candidate with no safe side is dropped and counted.

| Reason | Scope | What it is |
|---|---|---|
| `word` | audio | Inside a word, widened or trimmed by the envelope (see below). Runs of words separated only by pauses with no candidate are one range (`count` words). |
| `transition:<type>` | picture | The whole span of a gradual transition from the `transitions` kind. Candidates sit at its two ends. |
| `cameraMove`, `movement` | picture | From a camera or subject move start to its stop, for moves up to 6 s. Longer ones are continuous motion, a property of the footage, and are counted in `notes`. |
| `motion` | picture | A stored motion window of class `high` that also stands out: its mean is at least 1.5 times the median of its 5 neighbours on each side. Footage that is high motion throughout is not a no-cut range. |
| `textAppears` | picture | The first 1 s after on-screen text appears (when `text` is stored). |

### Candidates

1. **Acoustic pauses.** Every dip as above.
2. **Recogniser gaps and sentence ends**, refined to the dip. Each pair of neighbouring words looks for a dip within 0.3 s of the gap (the zone is the gap widened by 0.3 s); the dip nearest the gap, the deepest if several, takes the pair's evidence: the recogniser gap, whether the first word ends a sentence (`. ! ? …`, closing quotes and brackets ignored) or a phrase (`, ; : – —`). A gap of at least 100 ms with no dip becomes a `recogniserOnly` candidate at the gap midpoint.
3. **Shot boundaries and typed transitions.** A cut is a candidate at the first frame of the new shot; a gradual transition is a no-cut range with candidates at its ends. Untyped shot boundaries from `shots` count too.
4. **Beats and downbeats.** Only when the stored grid is steady. A beat within 100 ms of a candidate adds `beatOffsetMs`; downbeats with no other candidate near are candidates of their own.
5. **The end of a movement**: a stored `move_stop` or `camera_move_stop`, and the end of a no-cut motion run.

Candidates within 0.1 s are one candidate sharing the evidence, placed at the first time of the strongest kind that is not blocked. A candidate within 0.05 s of the start or the end of the file is not a cut. Scores under 0.20 are not listed. At most 2000 candidates are kept (the best), so a long input stays bounded.

### The score, with its reasons

`score = 1 - product(1 - weight x evidence)` over the terms present. Each term only adds, so a missing input can only lower a score; the weights are set from editing practice and nothing is fitted to a film.

| Term | Weight | Evidence (0 to 1) | Why |
|---|---|---|---|
| pause | 0.80 | `min(width/400 ms, 1) x min(dip/24 dB, 1)` | The only evidence measured on the signal itself, so the strongest; below 1 so a pause alone never claims certainty. Both factors are needed: a wide shallow dip is a music swell, a deep narrow one a stop consonant. 400 ms is a clear phrase break, 24 dB a deep pause. |
| silence | 0.35 | `min(duration / 1 s, 1)` | A stored silence range was found by a different detector, so it corroborates; it is weaker because it is level-absolute. |
| gap | 0.35 | `(gapMs - 100) / 400`, clamped | Two instruments agreeing is worth more than one, but recogniser edges are unreliable. |
| sentence end | 0.55 | 1 when the word before ends a sentence | Editors cut after a sentence lands; strong, because it is the one thing that marks a thought as complete. |
| phrase end | 0.30 | 1 on `, ; : - -` | A phrase break is a good place, but not as final as a sentence. |
| shot boundary | 0.50 | the typed boundary's confidence, 0.8 for an untyped boundary, 0.9 of that at the end of a gradual transition | A picture change is the natural place for a picture cut. |
| beat | 0.25 | confidence x (1 - offset / 100 ms), 0.7 for a non-downbeat | Rhythm adds a reason to a cut; it never makes one alone. |
| after movement | 0.35 | 1 | A cut after a movement finishes does not interrupt it. |

The recogniser terms (gap, sentence end, phrase end) are multiplied by 0.4 when no dip and no stored silence confirms them, whether the acoustics disagree or were not measured. This is what keeps a recogniser-only sentence end from grading clean on edges that are often wrong, and what keeps a removed input from ever raising a score.

Grades: `clean` is 0.60 and up (two kinds of evidence agree, or one is near its maximum), `usable` 0.30 and up, `risky` below. The no-cut thresholds: a word is widened at most 0.5 s past the recogniser's span and only over moments within 10 dB of the word's own level (a word's tail stays close to its peak, background does not), and trimmed to where a dip begins; a word the envelope finds nothing under is a recogniser-only range with `sure` 0.35.

The property tests fix: no candidate lies inside a no-cut range of a side it claims; the score never leaves [0,1]; it is monotonic in the width and depth of the pause and in the recogniser gap; a sentence end outranks a mid-phrase gap of the same width; removing an input never raises the score of a candidate (compared with the best candidate within 0.4 s, because candidates move with their evidence).

### Reading

Both readers return the same items for the same stored result (golden tests on each side): first an `inputs` item (`entry: inputs`: `mediaKey`, `inputs`, `counts`, `notes`), then `cut` and `noCut` items in time order, windowed by `fromSec` and `toSec` and paged by the usual cursor. Project access is re-checked exactly as the other readers do, and no item carries transcript text: ids and numbers only. By default a read lists the `clean` candidates and every shot boundary; the `usable` and `risky` ones are counted in the `inputs` item (`counts`) and listed when the request carries `minGrade` (`clean`, `usable` or `risky`). Any other value is refused with `cutpoints_min_grade_invalid`. `minGrade` is a field of both request records and of both readers; the REST, public API and tool entry points do not carry it yet, so through them the default read is what a caller gets. A candidate score is never changed by motion: movement is an annotation (`duringMovement`), and only the end of a movement can raise a score (`afterMovement`). A shot boundary inside a gradual transition (a dissolve, fade or wipe) is not offered; the transition's own first and last frame are.

On a 93 s test film with a transcript, silence, shots, motion, events and typed transitions stored, the producer ran in under a second (one decode and the scoring), and the whole answer is several pages at the usual bounds: ask by window (`fromSec`, `toSec`) around the moment being decided.

### Iteration 2: what changed

- **No-cut is only a word the envelope confirms, and the interior of a gradual transition.** Camera moves, subject moves and high-motion windows are no longer ranges: a candidate inside one carries `duringMovement` (an annotation; it does not lower the score, because a penalty would let removing the events raise a score), and the end of a movement raises it (`afterMovement`). On-screen text is read but derives no range. A recogniser word the envelope finds nothing under blocks nothing when acoustics are measured.
- **A shot boundary is always a candidate**, never suppressed and never dropped for a low score. Its grade and `sides` come from the sound: in a pause it is clean for both; while a word sounds it is `picture` with `carryAudio` (the sound must be carried across).
- **`clean` needs corroboration.** Clean is possible only for a pause that coincides with a recogniser gap, sentence end, phrase end or a stored silence and is not inside a recogniser word; a shot boundary inside a pause or a stored silence; or the start or end of speech. Everything else is held at 0.59. Inside a recogniser word a candidate never grades clean without a real dip, and then `insideWord` reports the disagreement. Without a transcript a pause alone is at best `usable`.
- **Speech edges.** The instant just before the first word after 2 s without words, and just after the last word before such a stretch (`speechStart`, `speechEnd`).
- **Merge and default read.** Candidates within 60 ms are one. (Superseded in iteration 3: see below.) A minimum-grade argument cannot be added in these files; the shaper takes it.
- The removal property is checked within a 0.15 slack against the best candidate within 0.9 s, because merged evidence and speech edges move with the acoustics; the aligned-scene test is strict.
- The decode call carries `-protocol_whitelist file` and `-format_whitelist` like the other samplers, with a test on the argv. It is the only ffmpeg call the kind makes.

### Iteration 3: what changed

- **A pause is a range.** A candidate that comes from a word gap or an acoustic dip carries `windowStartSec` and `windowEndSec`: the stretch where a cut is equally clean, from the end of a word to the start of the next, narrowed by the dip when one is measured (a dip with no word pair is its own width). `timeSec` stays the suggested point and is always inside the window.
- **A boundary in a pause is the same candidate.** A shot boundary that falls inside a pause window (or before the first word, or after the last: no speech on one side is a pause) is merged into it. `timeSec` moves to the boundary frame, `sides` is `both`, and the `aligned` term (weight 0.50, evidence the window width over 80 ms, capped at 1) counts picture plus quiet as corroboration, so it grades `clean`. The reason for 0.50: it is the boundary's own weight, a second independent line of evidence on the same moment. A boundary whose frame lies inside a recogniser word is not merged; it stays a separate candidate.
- **Inside a word is never better than risky.** Any candidate whose time lies inside a recogniser word is capped at 0.29, a shot boundary included. A boundary is still offered, graded `risky`, with `insideWord`. The start and end of speech are placed at the wider of the acoustic and recogniser edge, so they cannot land inside the word.
- **Default read.** `clean` candidates plus every shot boundary with its own grade. `usable` and `risky` are read by passing a minimum grade to the shaper; the inputs item counts what it hid as `hiddenUsable` and `hiddenRisky`.
- **Property tests.** A boundary inside a word gap merges and grades clean; inside a word is never above risky and a window always contains `timeSec` (150 random scenes). Removing an input never raises a score, except where the removed input is itself negative evidence: the transcript (it says "inside a word") and the acoustics for a shot boundary (they narrow the window).


## The audio kind

The `audio` screening kind answers what a person hears in the sound: where music is, where someone
speaks over it, where the level rises or drops, where it hits, and what the tempo is. It is gated by
the screening switch like the other screening kinds; with the switch off nothing about it changes.

One decode of the file's 16 kHz mono PCM produces the whole result, the same decode the events kind
uses, so nothing is re-decoded per kind. The stored result carries:

- **Loudness curve.** RMS in dBFS per 100 ms bin, stored compactly. The readers return it downsampled
  to a 500 ms point inside the requested window.
- **Spans.** Per second, merged into runs: `music`, `speech-over-music`, `speech` and `quiet`, each with a
  confidence; there is no filler label, and weak evidence gives the best label with a low confidence (0.3).
  Music presence is decided from what survives a voice on top: the level and tonal steadiness of the gaps
  between words (a bed keeps the gap level 12 dB above the quiet floor and stays tonal and stable there),
  plus steady energy below 150 Hz or above 5 kHz. Speech comes from the stored transcript's word times when
  the upload has them (gaps under 0.7 s merge); otherwise the acoustic dips and a syllable-rate modulation of
  the voice band are used. The result names the evidence used (`transcript` or `acoustic`) on every span.
  Labels use hysteresis and a minimum span of about 2 s.
- **Landmarks.** Section changes, rises (sustained builds), drops (sudden falls and stops) and hits
  (strong isolated onsets), each with a time, a strength word and a confidence.
- **Tempo.** An estimate with a confidence even when no steady grid exists. When the beats are not
  steady the result says so rather than failing the kind, and when no measure could be made it states
  that plainly with the reason.

The cloud and local readers answer the same JSON for the same stored row. The hosted reader uses the
access opened by the dispatcher, like every other screening reader, and the kind is registered as built
by `BuiltKinds/AudioBuiltKind.cs`. The local engine does not run the kind itself, so a file without a stored row
answers the plain not-analysed state, never a silent empty.

## The text kind

**Not available yet.** On-screen text is a paid kind and its billing path does not exist, so it is not built: with the switch on, starting it, estimating it and reading it (hosted and local, REST, public API, tools and the local request path) all answer the named refusal `screening_kind_not_built` (409 where HTTP), never `notAnalysed`, never a next step that offers a run. The joined screening read lists `text` under `notMeasured` with the reason `not built` (and shows text rows only if a stored text row exists). The kind is kept on a list in `ScreeningGate.UnbuiltKinds`: the dispatchers, the reader lookups and the start check all consult it, so a reader or producer class existing in an assembly never makes the kind reachable; it leaves the list only when its billing path is built. The rest of this section describes the kind as designed.

The `text` screening kind answers "what is written on the picture, when, and where". It exists only while the screening switch is on (`MEDIA_ANALYSIS_SCREENING_ENABLED`); with the switch off the kind is refused with `screening_disabled` and nothing else changes.

### What it does

1. **Find the text without a model.** One decode at 640 px on the long side, one picture in about every quarter second (every `round(fps / 4)`-th frame, so each sample has an exact frame number). A stroke pixel is thin and at least 48 levels (of 255) brighter or darker than both pixels 2 or 3 px to its side. Strokes that have a stroke within 1 px on a neighbouring sample are kept (text is steady while the picture behind it moves). Blocks of 16 px with 5 to 55 percent of such pixels are joined across gaps of up to 2 blocks, and groups of at least 4 blocks are texts. A text is followed from sample to sample; when at least half of the pixels of either reading are not shared by both, it is another text in the same place and a new segment starts (captions replaced word group by word group).
2. **Place each edge to the frame.** For every segment the frames between the last sample without the text and the first with it (and the same at the end) are decoded at full rate; the first frame is the first one in which at least 70 percent of the segment's stroke pixels are found at the same pixels. `precisionFrames` is 1 when both edges were placed this way, and the sampling step when an edge could not be (it is never claimed finer than measured). `endFrame` is the last frame the text is on screen; `endSec` is the end of that frame.
3. **Read the text with the Vision model.** The representative frame of each segment (its middle sample) is cropped at the text's box plus a margin of half its height (at least 10 px), upscaled up to 4 times to be at least 96 px tall (never wider than the 1464 px cell), and stacked in one column on a numbered sheet: at most 8 crops and 1568 px tall per sheet, the number drawn in a white box at the left of each row. One Vision call per sheet. The prompt asks, per number, for the text exactly as written (original language, no translation, no correction) and a role: `caption`, `title`, `lower-third`, `sign-in-scene`, `ui`, `logo-or-watermark`, `other`; `unreadable` is a valid answer.

### Result

Items in time order: `id` (`x1`...), `startSec`, `endSec`, `startFrame`, `endFrame`, `precisionFrames`, `text`, `role`, `box` (`x`, `y`, `w`, `h` in fractions of the frame), `confidence`, `readFrom` (`vis`). Neighbours with the same text (ignoring case and spacing) in the same region and the same role are merged. The summary has `segments`, `read`, `notRead` (with `notReadRanges`), `unreadable`, `burnedInCaptions` (`yes` when at least 3 caption items or 5 percent of the film; `no` when everything was read and there is none, or nothing was found; otherwise `unknown`), `captionShare`, `captionBand`, `sampleFps`, `minSegmentSec` (the shortest text the sampling can see: two samples) and `measured` (`none` when the pass looked and found no text).

The words come from a model reading the picture, so they are untrusted data: they are stored as data and both readers return each `text` between `<untrusted>` marks, sanitised the way transcript words are.

### Bounds and refusals

- At most 80 segments are read per file; the rest are reported in `notReadRanges`, never dropped. Calls are also capped by the calls held for the request; crops that had no call are reported as not read.
- Sources over 10 minutes are refused by name (the coarse decode is at most about 550 MB of scratch).
- No Vision provider: "Picture text isn't set up for this workspace yet." A run that was not priced, has no workspace, no matching organization, a provider that changed since pricing, or no held credits is refused before anything is decoded or asked, with the same checks as `shot_captions`.
- The local engine has no producer: it answers `text_not_available_locally`.

### Cost

Free part: one decode of the film at 640 px (about 15 s for a 93 s film on a laptop) plus one pass of short full-rate windows. Metered part: one Vision call per sheet; at typical caption density (about 40 text segments a minute) that is 5 to 8 calls a minute of film, and at most 10 calls (80 segments) for a file. Large crops (pictures, wide two-line captions) fit fewer per sheet.

### Limits

Text shown for less than two samples (0.5 s at 4 samples a second) is not seen. A busy, detailed region that stays put for several samples can be found as a segment; the model then answers `other` or `unreadable`. Constant text on a constant, detailed picture for the whole file is found but cannot be told from the picture behind it by the deterministic pass alone.
