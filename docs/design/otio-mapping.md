# OTIO mapping: EditTimeline to OpenTimelineIO and back

This page specifies how a ReelBolt `EditTimeline` (document `schemaVersion` 2) maps to native OpenTimelineIO (OTIO) objects, and how any OTIO file maps back. It is the written oracle for the mapper tests: every row below becomes a fixture or an assertion.

Today's writer (`Shared/Editing/Interchange/TimelineInterchange.cs`) emits real OTIO only for media clips, gaps and a dissolve per transition. Everything else rides in one blob, `metadata.reelbolt.document`. This specification replaces that with native objects and keeps the blob for one release.

## 1. Principles

1. **Native objects first.** Every concept OTIO can express is written as the OTIO object for it: `Timeline.1`, `Stack.1`, `Track.1`, `Clip.1`, `Gap.1`, `Transition.1`, `Marker.2`, `LinearTimeWarp.1`, `FreezeFrame.1`, `Effect.1`, `ExternalReference.1`, `MissingReference.1`, `GeneratorReference.1`.
2. **`metadata.reelbolt` holds only what OTIO has no slot for.** Each `metadata.reelbolt` object is versioned: `{"v": 1, ...}`. A reader that sees a higher `v` than it knows ignores the keys it does not know and keeps the object opaque (section 6.4).
3. **Unknown effects survive in other apps.** ReelBolt features with no OTIO equivalent (grade, mask, keyer, region effects, whips, and the rest) are written as `Effect.1` objects named `reelbolt.<kind>` with their parameters in the effect's `metadata.reelbolt`. Other applications keep an effect they do not recognise and write it back unchanged; ReelBolt reads it again on import.
4. **The whole-document blob stays for one release.** `metadata.reelbolt.document` (the full `EditTimeline` JSON) and `metadata.reelbolt.schemaVersion` are still written on the root `Timeline.1`. On import the blob is read in preference to the native objects when it is present, so every file written before this change re-imports exactly. After one release the blob is dropped and the native objects are the only source.
5. **Nothing internal leaks.** Storage keys, bucket names and signed URLs never appear in a file. Media is named by `reelbolt://` URL or by a package-relative path (section 5).
6. **Both directions are defined for every row.** A row without a reverse rule is a defect in this page.

### 1.1 Conventions used in the tables

- **Property names** under `metadata.reelbolt` and inside effect parameters use the document's own JSON names (camelCase, for example `fadeInFrames`, `playbackRate`). Values are copied as the document stores them unless a row says otherwise.
- **Keyframed values** (`Keyframed<T>`) are written as `{"value": T, "keys": [{"frame": n, "value": T, "interp": "linear"}]}`, with `keys` omitted when there are none. `frame` and `interp` are copied verbatim; `interp` is one of `linear`, `easeInQuad`, `easeOutQuad`, `easeInOutQuad`, `easeInCubic`, `easeOutCubic`, `easeInOutCubic`, `step`, `smoothstep`.
- **Effect naming.** `effect_name` is `reelbolt.<kind>`. The `name` of the effect object is the same string. Parameters live in the effect's `metadata.reelbolt` next to `"v": 1`. A disabled effect carries `"enabled": false` there (OTIO's `Effect.1` has no enabled flag).
- **Effect order.** On a clip, effects are written in this fixed order, then in list order inside a group: time warp (`LinearTimeWarp.1` or `FreezeFrame.1`), `reelbolt.stabilize`, `reelbolt.reframe`, `reelbolt.cornerPin`, `reelbolt.crop`, `reelbolt.transform`, `reelbolt.fade`, `reelbolt.gain`, `reelbolt.grade`, `reelbolt.mask`, `reelbolt.keyer`, `reelbolt.effect.<type>` (one per `effects[]` entry), `reelbolt.region.<effect>` (one per `regionEffects[]` entry), `reelbolt.border`, `reelbolt.blend`, `reelbolt.sourceRotation`, `reelbolt.whip` (one per whip), `reelbolt.overlay`. The reader matches by `effect_name`, never by position, except where several effects share a name: those keep their relative order.
- **Clip identity.** Every `Clip.1`, `Stack.1` (compound) and `Track.1` carries `metadata.reelbolt.id` (the document GUID in `D` format). The reader uses it to keep ids stable; without it the reader derives ids the way today's reader does (a SHA-256 of timeline id, track index, item index and kind).
- **Frame counts** in this page are frames at the timeline rate unless a row says otherwise.

## 2. Time model

| Concept | OTIO form | Rule |
|---|---|---|
| Timeline rate | `rate` of every `RationalTime.1` | `settings.rate` is `{num, den}`. The OTIO rate is `num / den` as a double with full precision (`30000/1001` is `29.97002997002997`). The exact pair is kept in `Timeline.metadata.reelbolt.settings.rate`; the reader prefers it, and otherwise rebuilds the pair from the double (29.97, 23.976 and 59.94 map to `30000/1001`, `24000/1001`, `60000/1001`; any other value rounds to a whole rate with `den` 1). |
| Rational values | `{"OTIO_SCHEMA":"RationalTime.1","rate":R,"value":V}` | `value` is an integer frame count at `rate`. The writer never emits fractional values. The reader converts a value at another rate with `round(value * timelineRate / valueRate)`. |
| Ranges | `TimeRange.1` `{start_time, duration}` | Both members are `RationalTime.1` at the timeline rate. |
| Start timecode | `Timeline.global_start_time` | `RationalTime(settings.startTimecodeFrames, rate)`. The reader sets `startTimecodeFrames` from `global_start_time.value` converted to the timeline rate (0 when absent). |
| Record position | position of the child in its `Track.1` | Items on a track do not overlap and are sorted by `recordIn` (the validator enforces it). The writer fills each space between items, and before the first item, with a `Gap.1` whose `source_range` is `{start_time: 0, duration: gapFrames}`. `recordIn` and `recordOut` are not stored: they follow from the gaps and the durations. |
| Source range | `Clip.source_range` | `start_time` is `sourceIn`; `duration` is `round(recordFrames * |rate|)` where `recordFrames` is `recordOut - recordIn` plus the transition extension below and `rate` is the clip's effective speed (section 4.4). The range is in media time, before any time warp, as OTIO defines it. |
| Transitions | `Transition.1` `in_offset` / `out_offset` | OTIO overlaps a transition with the two clips around it; the document gives a transition a span of its own. Both agree once the outgoing clip is extended by `in_offset` and the incoming clip starts `out_offset` earlier. For a transition of `span = recordOut - recordIn` frames, `in_offset = floor(span / 2)` and `out_offset = span - in_offset`. The outgoing clip's `source_range.duration` grows by `in_offset` (scaled by its speed); the incoming clip's `start_time` moves back by `out_offset` (scaled by its speed, not below 0) and its duration grows by `out_offset`. The reader trims exactly those amounts back off and re-creates the transition span. This is what today's writer and reader do. |
| Available range | `ExternalReference.available_range` | `{start_time: 0, duration: max(1, round(probedDurationSec * rate))}` at the timeline rate. Omitted when the media has no probed duration. |
| Gaps in the reader | `Gap.1` | A gap advances the cursor by its `source_range.duration`. A gap resets transition pairing. |
| Overlapping tracks | one `Track.1` per document track | Tracks are siblings in `Timeline.tracks` (a `Stack.1`); stack order is document order. |

## 3. Document, settings and tracks

### 3.1 Timeline and settings

| ReelBolt field | OTIO object and property | Reverse |
|---|---|---|
| `id`, `projectId` | not written | The importing project supplies new ids. |
| `name` | `Timeline.1.name` | `name` of the new timeline (the request may override it). |
| `schemaVersion` | `Timeline.metadata.reelbolt.schemaVersion` | Kept for the blob; native read produces `2`. |
| `settings.rate` | rate of every `RationalTime.1`; exact pair in `metadata.reelbolt.settings.rate` | Section 2. |
| `settings.startTimecodeFrames` | `Timeline.global_start_time` | Section 2. |
| `settings.width`, `height`, `sampleRate`, `pixelAspect`, `aspectPolicy` | `Timeline.metadata.reelbolt.settings` (`width`, `height`, `sampleRate`, `pixelAspect` as `{num, den}`, `aspectPolicy` as `fit`, `fill` or `stretch`) | Copied. When absent (foreign file): 1920 x 1080, 48000 Hz, pixel aspect 1:1, `fit`. |
| `settings.program` (loudness, transition, voice-over mode, duck depth and ramp, transition frames, seam audio, grade, fades, audio layout) | `Timeline.metadata.reelbolt.settings.program` | Copied; absent when null. |
| `inOut` | `Timeline.tracks` stack `source_range` set to `{start_time: inFrame, duration: outFrame - inFrame}`; exact pair in `Timeline.metadata.reelbolt.inOut` | From `metadata.reelbolt.inOut` when present; otherwise from the stack `source_range` when set; otherwise null. |
| `seed` (`executionId`, `version`, `warning`) | `Timeline.metadata.reelbolt.seed` | Copied. |
| `colorGroups` (`id`, `name`, `clipIds`, `grade`, `lookGroupId`) | `Timeline.metadata.reelbolt.colorGroups` | Copied. Each member clip also carries `metadata.reelbolt.colorGroupId`. |
| `buses` | section 3.3 | section 3.3 |
| `sequences` | section 4.9 | section 4.9 |
| `annotations` | section 4.10 | section 4.10 |
| `markers` | section 4.10 | section 4.10 |

The tracks stack is `Timeline.tracks`: a `Stack.1` named `tracks`.

### 3.2 Tracks

| ReelBolt field | OTIO object and property | Reverse |
|---|---|---|
| `id` | `Track.metadata.reelbolt.id` | Keeps the id; otherwise derived. |
| `kind` (`Video`, `Audio`) | `Track.1.kind` (`"Video"`, `"Audio"`) | A kind other than `Audio` (case-insensitive) is `Video`. |
| `name` | `Track.1.name` | An empty name becomes `V<n>` or `A<n>` with the 1-based track index. |
| `color` | `Track.metadata.reelbolt.color` | Copied. |
| `height` | `Track.metadata.reelbolt.height` | Copied; default 100 (video) or 64 (audio). |
| `locked` | `Track.metadata.reelbolt.locked` | Copied; default false. |
| `enabled`, `mute` | `Track.1.enabled` is `enabled && !mute`; exact flags in `Track.metadata.reelbolt.enabled` and `.mute` | From the metadata flags when present; otherwise `enabled` from `Track.enabled` and `mute` false. |
| `solo` | `Track.metadata.reelbolt.solo` | Copied; default false. |
| `busId` | `Track.metadata.reelbolt.busId` | Copied. |
| `gainDb` (Keyframed), `pan`, `eq` (`lowCutHz`, `highCutHz`, `bands[]` of `frequencyHz`, `gainDb`, `q`), `dynamics` (`compressor`, `limiter`, `gate`, `deesser`), `denoise`, `leveler` | `Track.metadata.reelbolt.audio` with those keys | Copied. A foreign track gets gain 0, pan 0 and no processing. |
| `duck` (Keyframed) | `Track.metadata.reelbolt.duck` | Copied. |
| `mutedSpans[]` (`startFrame`, `endFrame`) | `Track.metadata.reelbolt.mutedSpans` | Copied. |
| `items[]` | children of the `Track.1` | Section 4. |

A track that holds only captions is written as one `Track.1` with `metadata.reelbolt.role = "captions"`. A track that mixes captions with other items has its captions moved to an extra `Track.1` of kind `Video` named `Captions` written right after it, with `metadata.reelbolt.captionsOf` set to the source track's id; the captions keep their exact record positions through gaps (section 4.8). The reader moves the captions of a `captionsOf` track back into the source track.

### 3.3 Buses and ducking

OTIO has no mix bus. Buses are interchange-only metadata.

| ReelBolt field | OTIO form | Reverse |
|---|---|---|
| `buses[]` (`id`, `name`, `gainDb`, `pan`, `eq`, `dynamics`, `denoise`, `leveler`, `outputBusId`) | `Timeline.metadata.reelbolt.buses`, an array of the same objects | Copied. |
| `track.busId` | `Track.metadata.reelbolt.busId` | Copied; a reference to an unknown bus is dropped. |
| `track.duck`, `track.mutedSpans`, `settings.program.duckDepth`, `.duckRamp` | section 3.2 and 3.1 | Copied. |
| Audio of a clip | the clip's own `Clip.1` on its audio track; clip gain as `reelbolt.gain` (section 4.4) | Copied. |

Other applications see the audio tracks and clips with their cuts and `enabled` state; levels, buses, ducking and processing are not applied by them (section 7).

## 4. Items

The nine item types of the document and their OTIO form:

| Item `type` | OTIO object | Section |
|---|---|---|
| `mediaClip` | `Clip.1` with `ExternalReference.1` or `MissingReference.1` | 4.4 |
| `transition` | `Transition.1`, or `Gap.1` when it has no clip neighbours | 4.7 |
| `titleClip` | `Clip.1` with `GeneratorReference.1`, `generator_kind` `reelbolt.title` | 4.8 |
| `adjustmentClip` | `Clip.1` with `GeneratorReference.1`, `generator_kind` `reelbolt.adjustment` | 4.8 |
| `generatorClip` | `Clip.1` with `GeneratorReference.1`, `generator_kind` `reelbolt.generator.<generatorType>` | 4.8 |
| `insertClip` | `Clip.1` with `ExternalReference.1` (or `GeneratorReference.1` without an asset) | 4.8 |
| `caption` | `Clip.1` with `GeneratorReference.1`, `generator_kind` `reelbolt.caption` | 4.8 |
| `compoundClip` | nested `Stack.1` inside the track | 4.9 |
| `multicamClip` | flattened program plus disabled angle tracks | 4.9 |

### 4.1 Fields shared by every item

| ReelBolt field | OTIO object and property | Reverse |
|---|---|---|
| `id` | `metadata.reelbolt.id` | Keeps the id; otherwise derived. |
| `name` | `name` of the `Clip.1`, `Stack.1`, `Transition.1` or `Gap.1` | Copied; an empty clip name becomes `Clip`. |
| `recordIn`, `recordOut` | position in the track (section 2) | Rebuilt from gaps and durations. |
| `enabled` | `Clip.1.enabled` (`Transition.1` and `Gap.1` have no flag: stored as `metadata.reelbolt.enabled`) | `Clip.enabled`, or the metadata flag; default true. |
| `provenance` (`origin`, `stepResultId`, `agentDefinitionId`, `providerId`, `offeredId`, `rationale`, `editedByUser`, `agentName`, `providerName`) | `metadata.reelbolt.provenance` | Copied. A clip with no provenance (foreign file) gets `origin: "Imported"`. |
| `intent` (`kind`, `anchorId`, `text`) | `metadata.reelbolt.intent`; plus one `Marker.2` on the clip when `anchorId` is set (section 4.10) | From the metadata; the marker is a courtesy view and is ignored when the metadata is present. |

### 4.2 Written clip layout

The writer produces, for each `mediaClip`, a `Clip.1` in this shape: `name`, `enabled`, `source_range`, `media_reference` (section 5), `effects` (4.1 order), `markers` (intent and event markers), `metadata.reelbolt` (the keys in 4.4). The sections below give each field's exact destination.

### 4.3 Grouping of clip fields

Section 4.4 lists media clip fields, 4.5 to 4.7 detail keyframes, grade and transitions, 4.8 covers the other generated items, 4.9 nesting and 4.10 markers.

### 4.4 MediaClip

| ReelBolt field | OTIO object and property | Reverse |
|---|---|---|
| `assetRef` | `Clip.media_reference` (section 5) | Section 5 and 6.2. |
| `sourceIn` | `Clip.source_range.start_time` | Section 2. |
| `playbackRate` (speed) | `LinearTimeWarp.1` with `effect_name: "LinearTimeWarp"`, `time_scalar: playbackRate`. Written only when the effective scalar is not 1. A rate of 0 or below is written as 1. | `time_scalar` > 0 gives `playbackRate = time_scalar`. A foreign `time_scalar` outside the range the validator accepts is clamped to it and a marker `Clamped: <name>` is added. |
| `reverse` | the same `LinearTimeWarp.1` with a negative `time_scalar` (`-playbackRate`). | `time_scalar` < 0 gives `reverse: true` and `playbackRate = abs(time_scalar)`. |
| `hold` | `FreezeFrame.1` (`effect_name: "FreezeFrame"`, `time_scalar: 0`) in place of the time warp. `source_range` is `{start_time: sourceIn, duration: recordFrames}` (one frozen frame shown for the span). The document's `playbackRate` is kept in `metadata.reelbolt.playbackRate`. | `FreezeFrame.1` or `time_scalar` 0 gives `hold: true`; `playbackRate` from the metadata, otherwise 1. |
| `speedRamp` (`fromRate`, `toRate`, `easing`) | `reelbolt.speedRamp` effect with `fromRate`, `toRate`, `easing`, plus a `LinearTimeWarp.1` whose `time_scalar` is the mean rate over the clip (source frames consumed divided by record frames). `source_range.duration` is the number of source frames the ramp consumes, rounded. | The `reelbolt.speedRamp` effect gives `speedRamp`; the `LinearTimeWarp.1` next to it is then ignored for `playbackRate` (the metadata `playbackRate` is used, default 1). Without the `reelbolt.speedRamp` effect it is a plain speed change. |
| `retimeQuality` | `Clip.metadata.reelbolt.retimeQuality` (default `frame`) | Copied. |
| `fadeInFrames`, `fadeOutFrames`, `fadeOutSec` | `reelbolt.fade` effect: `inFrames`, `outFrames`, `outSec` (each omitted when absent or 0) | Copied back; the effect is dropped when all are absent. |
| `transform` (`positionX`, `positionY`, `scale`, `scaleY`, `rotation`, `opacity`, each Keyframed) | `reelbolt.transform` effect with those keys | Copied. |
| `crop` (`left`, `top`, `right`, `bottom`) | `reelbolt.crop` effect with those keys | Copied. |
| `gainDb` (Keyframed) | `reelbolt.gain` effect: `gainDb` | Copied. |
| `channelMap` | `Clip.metadata.reelbolt.channelMap` (default `stereo`) | Copied. |
| `audio` | `Clip.metadata.reelbolt.audio` | Copied. |
| `grade` (`enabled`, `nodes[]`) | `reelbolt.grade` effect: the whole stack (section 4.6) | Copied. |
| `mask` (`ShapeMask`) | `reelbolt.mask` effect: the mask object, written as the document writes it (a rectangle or ellipse mask, or `kind: "segmentation"` with `analysisStepResultId`, `trackIds`, `invert`, `featherPx`) | Copied; a segmentation mask keeps its `analysisStepResultId` and `trackIds`. |
| `keyer` (`color`, `similarity`, `blend`, `spill`, `plateDominance`) | `reelbolt.keyer` effect with those keys | Copied. |
| `effects[]` (`type`, `amount`, `enabled`; `type` is `blur`, `sharpen`, `vignette`, `grain`, `pixelate`, `mono`) | one `reelbolt.effect.<type>` effect per entry, with `amount`, `enabled` | Each effect gives one entry, in the order found. |
| `regionEffects[]` (`effect`, `strength`, `mask`, `enabled`, `fromId`, `toId`, `opacity`; `effect` is `blur`, `pixelate`, `highlight`, `spotlight`, `colorpop`, `outline`, `flash`, `glow`) | one `reelbolt.region.<effect>` effect per entry, with `strength`, `mask`, `enabled`, `fromId`, `toId`, `opacity` | Each effect gives one entry. Region effects bound to segmentation tracks keep the mask's `analysisStepResultId` and `trackIds`. |
| `stabilize` | `reelbolt.stabilize` effect (no parameters); written only when true | Present gives true. |
| `reframe` (`x`, `y`) | `reelbolt.reframe` effect with `x`, `y` | Copied. |
| `reframeZoompan` (`startSec`, `endSec`, `keys[]` of `atSec`, `zoom`, `centerX`, `centerY`, `easing`) | the same `reelbolt.reframe` effect, key `zoompan`. A clip with zoompan and no `reframe` gets `x`, `y` omitted. | Copied. |
| `cornerPin` (`topLeft`, `topRight`, `bottomRight`, `bottomLeft` as `{x, y}`) | `reelbolt.cornerPin` effect with those four keys | Copied. |
| `blendMode` (`normal`, `multiply`, `screen`, `overlay`, `softLight`, `hardLight`, `darken`, `lighten`, `add`, `difference`) | `reelbolt.blend` effect: `mode`; written only when not null and not `normal` | Present gives the word; unknown words are dropped. |
| `border` (`width`, `color`, `radius`) | `reelbolt.border` effect with those keys | Copied. |
| `sourceRotation` (degrees, integer) | `reelbolt.sourceRotation` effect: `degrees` | Copied. |
| `inputProfile` | `Clip.metadata.reelbolt.inputProfile` | Copied. |
| `linkId` | `Clip.metadata.reelbolt.linkId` | Copied; the linked clips on other tracks share it. |
| `purpose` | `Clip.metadata.reelbolt.purpose` | Copied. |
| `whips[]` (`side` `in` or `out`, `frames`, `fromOffset`, `toOffset`, `blurSigma`, `easing`) | one `reelbolt.whip` effect per entry, with those keys | Each effect gives one whip. |
| `overlay` (`form`, `anchor`, `size`, `opacity`, `audio`, `safeMargin`) | `reelbolt.overlay` effect with those keys | Copied. |
| `intent` | section 4.1 | section 4.1 |
| group membership | `Clip.metadata.reelbolt.colorGroupId` | Rebuilds nothing by itself; `colorGroups` in the timeline metadata carries the membership. |

### 4.5 Keyframed values

A `Keyframed<T>` appears inside effect parameters (`transform`, `gain`, `grade` windows, `duck`, track and bus gain, insert quads). It is never expanded into OTIO time-varying parameters: OTIO has no animated parameter type. The encoding is in section 1.1. The reader reads it back verbatim. Key frames are in the same frame basis as the document.

### 4.6 Grade stack

The whole `GradeStack` is the parameter set of one `reelbolt.grade` effect:

```json
{"v": 1, "enabled": true, "nodes": [
  {"id": "<guid>", "name": "Correction", "enabled": true,
   "primaries": {"lift": {"r": 0, "g": 0, "b": 0, "master": 0}, "gamma": {}, "gain": {}, "offset": {},
                 "contrast": 1, "pivot": 0.5, "saturation": 1, "hue": 0, "temperature": 0, "tint": 0, "exposure": 0},
   "curves": {"y": [{"x": 0, "y": 0}], "r": [], "g": [], "b": []},
   "lut": {"file": {"kind": "ProjectFile", "projectFileId": "<guid>"}, "intensity": 1},
   "qualifier": {"hueCenter": 0, "hueWidth": 180, "satMin": 0, "satMax": 1, "lumMin": 0, "lumMax": 1, "softness": 0.1, "invert": false},
   "window": {"shape": {}, "offsetX": {"value": 0}, "offsetY": {"value": 0}}}
]}
```

| Part | Rule |
|---|---|
| Node order | Array order is node order. |
| `primaries`, `curves`, `lut`, `qualifier`, `window` | Copied as the document writes them; omitted when null. |
| `lut.file` | An asset reference. It is rewritten the same way media references are (section 5): in a hand-off the LUT file is part of the package and the value is `{"url": "media/<name>"}`; otherwise the `reelbolt://` URL string. The reader maps it back by the matching rules of section 6.2. A LUT that does not resolve is dropped and a marker `Offline: <node name> LUT` is added. |
| `window.shape` | A `ShapeMask`, written as in `reelbolt.mask`. |
| Color group grade | `colorGroups[].grade` is a `GradeStack` written the same way, in `Timeline.metadata.reelbolt.colorGroups`. |
| Adjustment clips | An adjustment clip's `grade` is written as the same effect, on the adjustment `Clip.1`. |

A colour correction is not converted to ASC CDL or a LUT: other applications keep the effect and do not apply it (section 7).

### 4.7 Transition

`Transition.1` is written when the transition abuts a clip on each side (the outgoing item's `recordOut` equals the transition's `recordIn`, the incoming item's `recordIn` equals its `recordOut`, and its span is above 0). Both neighbours must be items that map to a `Clip.1` (media, title, generator, adjustment, caption or insert). The neighbours are extended as in section 2.

| Property | Value |
|---|---|
| `OTIO_SCHEMA` | `Transition.1` |
| `name` | the item's `name` |
| `transition_type` | `SMPTE_Dissolve` for the two words in the table below, otherwise `Custom_Transition` (the string of OTIO's `Custom` constant) |
| `in_offset`, `out_offset` | section 2 |
| `metadata.reelbolt` | `{"v": 1, "id": "<guid>", "transitionType": "<word>", "easing": "<easing>", "audioRamp": "<value>", "enabled": true}` (`audioRamp` and `enabled` only when set or false) |

The document's `transitionType` is one of 56 words, the closed catalogue `EditTimelineValidator.TransitionTypes`. The mapping is a function of the word:

| `transition_type` | Words |
|---|---|
| `SMPTE_Dissolve` (2) | `fade`, `dissolve` |
| `Custom_Transition` (54) | `fadeblack`, `fadewhite`, `fadegrays`, `distance`, `pixelize`, `wipeleft`, `wiperight`, `wipeup`, `wipedown`, `wipetl`, `wipetr`, `wipebl`, `wipebr`, `slideleft`, `slideright`, `slideup`, `slidedown`, `smoothleft`, `smoothright`, `smoothup`, `smoothdown`, `circlecrop`, `rectcrop`, `circleopen`, `circleclose`, `vertopen`, `vertclose`, `horzopen`, `horzclose`, `diagtl`, `diagtr`, `diagbl`, `diagbr`, `hlslice`, `hrslice`, `vuslice`, `vdslice`, `radial`, `zoomin`, `squeezev`, `squeezeh`, `hblur`, `coverleft`, `coverright`, `coverup`, `coverdown`, `revealleft`, `revealright`, `revealup`, `revealdown`, `hlwind`, `hrwind`, `vuwind`, `vdwind` |

Today's writer marks every transition `SMPTE_Dissolve` and keeps the word in `metadata.reelbolt.transitionType`; this specification changes the `transition_type` of the 54 non-dissolve words to `Custom_Transition`.

A transition that does not have a clip on each side is written as a `Gap.1` named after the item, with `source_range {0, span}` and `metadata.reelbolt` `{"v": 1, "id", "itemType": "transition", "transitionType", "easing", "audioRamp", "enabled"}`. The reader turns it back into a `transition` item.

Reverse direction:

| OTIO | Result |
|---|---|
| `Transition.1`, `transition_type` `SMPTE_Dissolve`, no `metadata.reelbolt.transitionType` | `transitionType: "dissolve"`, `easing: "linear"`, name `Dissolve` |
| `Transition.1` with `metadata.reelbolt.transitionType` in the catalogue | that word, with the stored `easing` and `audioRamp` |
| `Transition.1` with another `transition_type` (a foreign custom or `SMPTE_*` word) and no catalogue word | `dissolve`; the original `transition_type` and metadata are kept in the extras (section 6.4) |
| `Transition.1` whose neighbours are not both clips | dropped; the clips keep their extents; a marker `Dropped: transition <name>` is added |

### 4.8 Titles, adjustment clips, generators, inserts and captions

All five are a `Clip.1` with `source_range {0, recordFrames}` and a `GeneratorReference.1` (the insert uses an `ExternalReference.1` when it has an asset, below). A `GeneratorReference.1` has `name` (the item name), `generator_kind`, `parameters` (an object), `available_range` (`{0, recordFrames}`). Parameters hold the item's fields under the document's own names; they are not wrapped in `metadata.reelbolt` because the reference carries `generator_kind` and parameters natively. Each reference also has `metadata.reelbolt {"v": 1}`.

| Item | `generator_kind` | `parameters` | Reverse |
|---|---|---|---|
| `titleClip` | `reelbolt.title` | `text`, `fontSize`, `fontFamily`, `color`, `template`, `position`, `box` (`color`, `opacity`, `padding`, `widthPct`, `heightPct`), `sizePolicy`, `legibilityFloor`, `band` (`x`, `y`, `w`, `h`, `edge`, `textHeight`), `subtext`, `fadeMs` | Copied. The title's `transform` is a `reelbolt.transform` effect on the clip. |
| `adjustmentClip` | `reelbolt.adjustment` | none | A clip with this `generator_kind` becomes an adjustment clip. Its `grade` and `effects` are the clip's `reelbolt.grade` and `reelbolt.effect.<type>` effects. |
| `generatorClip` | `reelbolt.generator.<generatorType>` (for example `reelbolt.generator.tint`, `reelbolt.generator.flash`) | the item's `generatorConfig` object, verbatim | `generatorType` is the text after `reelbolt.generator.`; `generatorConfig` is `parameters`. `opacity` (Keyframed) is a `reelbolt.transform` effect with only `opacity`; `purpose` is `Clip.metadata.reelbolt.purpose`. |
| `insertClip` | `reelbolt.insert` (used only without an `assetRef`) | see below | see below |
| `caption` | `reelbolt.caption` | `text`, `language`, `look`, `position`, `style`, `fontSizePx`, `fontColor`, `boxColor`, `boxX`, `boxY`, `boxW`, `boxH`, `textPadX`, `highlight`, `highlightColor`, `font` | Copied. |

**Insert.** An insert fills a tracked quad on a surface with other media. With an `assetRef`: the clip's `media_reference` is the `ExternalReference.1` of that asset (section 5). In both cases the fields are one `reelbolt.insert` effect on the clip: `quad` (a `Keyframed<QuadCorners>`), `matte` (a keyer object), `surface` (`kind`, `columns`, `rows`, `points[]`, `frames[]`), `reflections` (`strength`, `blur`), `contentFit` (`targetWidth`, `targetHeight`, `mode`, `overscan`), `contentDips`, `insertIntent` (`mediaRef`, `regionId`, `content` with its `from` and ids, `surface`, `matte`, `reflections`, `fit`, `overscan`, `sourceIndex`, `minConfidence`, `maxMeshCells`, `meshTolerancePx`, `minCurvature`). Each `plates[]` entry (`assetRef`, `quad`) is an extra media reference on the clip with key `plate.<index>` (0-based) and the quad in that reference's `metadata.reelbolt.quad`; the active reference key stays `DEFAULT_MEDIA`. Asset references inside `insertIntent.content` are rewritten like every other asset reference (section 5). Reverse: the `reelbolt.insert` effect gives the fields; the active reference gives `assetRef`; `plate.<n>` references give `plates`.

**Caption look and position.** `look` and `position` are copied as words. For a caption whose `look` is null the reader writes `look: null`. Captions are also written as SRT and WebVTT sidecars in the hand-off package (not inside the OTIO). Sidecar text is `caption.text.trim()`, enabled non-empty captions only, sorted by `recordIn` then `recordOut`, as today.

**Caption track placement.** Captions are written in the `Captions` track described in section 3.2 when they share a track with other items; otherwise in their own track.

### 4.9 Compound clips, sequences and multicam

**Compound clip and sequences.**

| ReelBolt | OTIO | Reverse |
|---|---|---|
| `compoundClip` (`sequenceId`, `sourceIn`) | a `Stack.1` as a child of the host track (OTIO allows a stack inside a track), named after the item; `source_range {start_time: sourceIn, duration: recordFrames}`; `metadata.reelbolt` `{"v": 1, "id", "kind": "compound", "sequenceId": "<guid>"}` | A `Stack.1` inside a track becomes a `compoundClip` with a new `EditSequence`; the stack's `Track.1` children become the sequence's tracks. A stack with `metadata.reelbolt.sequenceId` reuses that id. |
| `sequences[]` (`id`, `name`, `tracks[]`) | the children of each referencing `Stack.1` are the sequence's tracks, written exactly like top-level tracks (section 3.2). Two compounds of the same sequence each get their own copy. | Copies with the same `sequenceId` collapse to one `EditSequence` (the first copy is read; later copies must have the same tracks or the reader keeps the first and adds a marker `Sequence differs: <name>`). |
| A sequence no compound references | `Timeline.metadata.reelbolt.unreferencedSequences`: an array of the `EditSequence` objects as the document writes them | Copied. |
| Nested depth | Nesting follows the validator's `MaxNestingDepth`. | Deeper content is dropped with a marker `Dropped: nested content <name>`. |

A disabled compound, or one whose sequence does not exist, is written as a `Gap.1` with `metadata.reelbolt` `{"v": 1, "id", "itemType": "compoundClip", "sequenceId", "sourceIn", "enabled"}`; the reader rebuilds the item.

**Multicam clip.** Other applications see what the program shows, plus the angles they can mute and unmute.

| ReelBolt | OTIO | Reverse |
|---|---|---|
| `multicamClip` program (`activeAngleId`, `cuts[]`, `sourceIn`, `angles[].offsetFrames`) | the program is flattened exactly as `TimelineFlattener.ExpandMulticam`: one `Clip.1` per angle run, named `<clip name> · <angle name>`, from `recordIn` to the first cut with the active angle and then from cut to cut, each reading `offsetFrames + sourceIn + (runStart - recordIn)` (not below 0) of its angle's source. The first run of each clip carries `metadata.reelbolt` `{"v": 1, "id", "kind": "multicam", "multicamId": "<clip id>", "run": 0}`, each later run `run: n`. | When the clips of a track carry the same `multicamId`, the reader merges them into one `multicamClip` using the `multicam` block below; without that block the runs stay separate media clips. |
| `angles[]` (`id`, `name`, `assetRef`, `offsetFrames`, `inputProfile`) | one extra `Track.1` per angle, kind `Video`, `enabled: false`, named `<clip name> · <angle name>`, holding a `Clip.1` over the clip's whole span that reads the angle's source from `offsetFrames + sourceIn`. `metadata.reelbolt` `{"v": 1, "kind": "multicamAngle", "multicamId", "angleId", "offsetFrames", "inputProfile"}` | A disabled `multicamAngle` track is read into the `angles[]` of the matching multicam clip and is not a track of its own. |
| `cuts[]` (`atFrame`, `angleId`), `activeAngleId`, `audioSource`, `gainDb`, `enabled` | `metadata.reelbolt.multicam` on the first run: `{"v": 1, "activeAngleId", "cuts", "audioSource", "gainDb", "sourceIn"}` | Copied. |

### 4.10 Markers, annotations, comments and events

All of these that have a position become `Marker.2`. `Marker.2` has `name`, `marked_range`, `color`, `comment` and `metadata`. Timeline markers sit in the `markers` list of the `Timeline.tracks` stack; clip-bound markers sit in the clip's `markers`.

`metadata.reelbolt` on every marker: `{"v": 1, "kind": "<kind>", "id": "<id>"}` plus the keys in the table.

| ReelBolt | OTIO | Reverse |
|---|---|---|
| `markers[]` (`id`, `frame`, `name`, `color`, `note`, `durationFrames`) | `Marker.2` on the tracks stack: `name`, `marked_range {start_time: frame, duration: durationFrames ?? 0}`, `color` = nearest OTIO color name of `color` (`RED`, `PINK`, `ORANGE`, `YELLOW`, `GREEN`, `CYAN`, `BLUE`, `PURPLE`, `MAGENTA`, `BLACK`, `WHITE`; `GREEN` when `color` is null), `comment` = `note`. `metadata.reelbolt`: `kind: "marker"`, `id`, and `color` (the document's own value, exact). | `frame` = `marked_range.start_time`; `durationFrames` = the duration when above 0, else null; `color` = `metadata.reelbolt.color`, else the lower-case OTIO color name; `note` = `comment` when non-empty. Marker order is by frame. A marker name that is empty gets `Marker`. |
| Review comments (`body`, `frame`, `durationFrames`, resolved state, replies one level deep) | `Marker.2` per thread root: `name` = first 80 characters of `body`, `comment` = full `body`, `color` `YELLOW` open or `GREEN` resolved. `metadata.reelbolt`: `kind: "comment"`, `id`, `resolved`, `replies`: array of `{id, body}`. Authors and timestamps are not exported. Written only when the export is a hand-off or the request asks for comments. | Comments are rows outside the document, so the reader does not create comments. A `kind: "comment"` marker becomes a timeline `marker` with `name` = marker name, `note` = `comment`, `color` as above. |
| Events `e{n}` (analysis anchors: `provenance.offeredId`, `intent.anchorId`, `annotations[].anchor.offeredId`) | The ids stay inside the objects that name them (`metadata.reelbolt.provenance`, `.intent`, the annotation). In addition, an item whose `intent.anchorId` matches `e<digits>` gets a `Marker.2` on its clip: `name` = `intent.text` or the id, `marked_range {start_time: source_range.start_time, duration: 0}`, `color` `CYAN`, `metadata.reelbolt` `{"v": 1, "kind": "event", "id": "<anchorId>"}`. A non-event anchor id gets `kind: "intent"`. | The marker is a view only; the owning object's metadata is read. A foreign marker with `kind: "event"` becomes an ordinary timeline marker. |
| `annotations[]` (`id`, `kind`, `anchor` with `offeredId`, `sourceIndex`, `sourceInFrame`, `sourceOutFrame`, `text`, `byRole`) | `Timeline.metadata.reelbolt.annotations`: the array as the document writes it. An annotation is anchored to a source, not to a timeline position, so it has no `Marker.2`. | Copied. |
| Offline marker | `Marker.2` named `Offline: <clip name>`, color `RED`, `comment` `Media missing. Place the file here to relink.`, `marked_range` the clip's span. `metadata.reelbolt`: `kind: "offline"`, `id`. | Written by the import rule (section 6.3); when exporting such a marker it is an ordinary marker. |

Event markers, comment markers and annotation arrays are the only places an `e{n}` id leaves the document. The ids are opaque strings.

## 5. Media references

| Case | OTIO object | Properties |
|---|---|---|
| Resolved project file | `ExternalReference.1` | `target_url` `reelbolt://project-file/{guid}`; `name` = file name; `available_range` from the probe (section 2); `metadata.reelbolt` `{"v": 1}` |
| Resolved render (step result) | `ExternalReference.1` | `target_url` `reelbolt://step-result/{guid}`; the rest as above |
| Hand-off package | `ExternalReference.1` | `target_url` `media/<name>` (percent-encoded, no directory other than `media/`, `<name>` from `HandOffNaming`); `name` = the safe file name; `available_range` when the duration is known; `metadata.reelbolt` `{"v": 1, "assetUrl": "reelbolt://...", "sizeBytes": n}`. No `reelbolt://` URL appears outside `metadata.reelbolt`. |
| Unresolved asset (the file is gone, belongs to another project, or the resolver returns nothing) | `MissingReference.1` | `name` = clip name; `metadata.reelbolt` `{"v": 1, "assetUrl": "reelbolt://..."}` (plain export) or `{"v": 1, "assetUrl": "...", "reason": "notFound"}` |

The `reelbolt://` URL is a stable name for this deployment's media; it is not a storage key and never carries a bucket, path or signature.

Reverse direction, per clip, in order (the order `ImportMediaMatcher` applies):

1. A `reelbolt://` URL (in `target_url`, or in `metadata.reelbolt.assetUrl`) whose id the importing project owns resolves to that asset (`how: id`).
2. Otherwise the file name: the last path segment of `target_url` (or the reference `name`), percent-decoded, either slash kind, NFC, compared case-insensitively with the project's files.
3. If `available_range` is present, the project file's probed duration must agree within one frame at the clip's rate; a file that was never probed matches by name.
4. If several files match, the unique one that agrees on duration wins (`how: nameAndDuration`), then on `metadata.reelbolt.sizeBytes`. If it is still more than one, nothing is guessed (`ambiguous`).
5. `MissingReference.1`, a clip without a reference, or a `GeneratorReference.1` that is not a `reelbolt.*` kind resolves to nothing.

The reasons an unresolved clip reports are `notFound`, `ambiguous` and `durationMismatch`.

## 6. Importing OTIO from any application

### 6.1 Accepted input

`POST import` takes a `.otio` JSON document whose root `OTIO_SCHEMA` starts with `Timeline.`, and an `.otioz` archive. An `.otioz` is a zip with `content.otio` at the root and the media under `media/`; the `target_url` values are relative paths into it. The importer reads `content.otio`, treats each `media/<name>` as a candidate for matching (section 5 rule 2), and does not add archive media to the project. Any other root schema is an error: `the root OTIO_SCHEMA is not a Timeline`.

### 6.2 Object mapping

| OTIO | Result |
|---|---|
| `Timeline.1` | A new timeline. Rate: `settings.rate` from `metadata.reelbolt.settings.rate`, else the rate of `global_start_time`, else the first clip's `source_range.duration.rate`, else 30. |
| `Stack.1` as `Timeline.tracks` | The track list. A `Stack.1` that is a child of a `Track.1` becomes a compound clip (section 4.9), up to the nesting depth the validator allows. |
| `Track.1` | A track (section 3.2). A `kind` other than `Audio` is video. |
| `Clip.1` with `ExternalReference.1` | A `mediaClip` (section 4.4). Missing fields take the document defaults. |
| `Clip.1` with `GeneratorReference.1` and `generator_kind` `reelbolt.*` | The item of section 4.8. |
| `Clip.1` with any other `GeneratorReference.1` | A `Gap` of its duration, a marker `Unsupported: <name>`, and the object kept in the extras (6.4). |
| `Clip.1` with `MissingReference.1` or none | Offline (6.3). |
| `Gap.1` | Space. A gap with `metadata.reelbolt.itemType` rebuilds that item (sections 4.7, 4.9). |
| `Transition.1` | Section 4.7. |
| `LinearTimeWarp.1`, `FreezeFrame.1` | Section 4.4. |
| `Effect.1` named `reelbolt.*` | The native field of section 4.4 or 4.8. |
| Any other `Effect.1`, `TimeEffect`, or schema ReelBolt does not know | The extras (6.4). |
| `Marker.2` (or `Marker.1`) | A marker (section 4.10). Colour `RED`, `PINK`, `ORANGE`, `YELLOW`, `GREEN`, `CYAN`, `BLUE`, `PURPLE`, `MAGENTA`, `BLACK`, `WHITE` maps to the lower-case word. A clip-bound marker moves to the timeline at the clip's record position plus its offset into the source range. |
| Whole-document blob | When `metadata.reelbolt.document` is present and parses, it is restored (the whole document, re-stamped with the importing project's ids), and its assets are matched by section 5; the native objects are not read. This is the case for any file this application wrote before native export. |

Foreign media rates, ranges and units differ from the timeline's: every value is converted with the rule of section 2. A `source_range` start below 0 is clamped to 0. A clip of duration 0 or below is given 1 frame.

### 6.3 Offline media and strict mode

- **Lenient (default):** a clip whose media does not resolve is removed (its time stays a gap), and a timeline marker `Offline: <clip name>` (color `red`, note `Media missing. Place the file here to relink.`, duration the clip's span, id = the item id) is added at its record position. The response lists `offline[]` with `reason` and a plain `message`, `matched[]` with how each file matched (`id`, `name`, `nameAndDuration`), and `ambiguous[]` with candidates. A clip without any media reference reports `This clip has no media reference.`
- **`?strict=true`:** the first unresolved reference refuses the whole import with `400` and the list `unresolvedUrls`. Nothing is written.

### 6.4 Opaque preservation (extras)

Items and tracks have no slot for foreign data. Anything the reader cannot map is kept as an `extras` object per imported timeline, outside the document: `{"v": 1, "items": {"<item id>": {"effects": [...], "metadata": {...}, "schema": "..."}}, "tracks": {...}, "timeline": {...}}`. The object is stored with the timeline (no revision, no undo step, not part of the validated document). The exporter reads it and re-attaches each entry to the object with the same id, verbatim, after the `reelbolt.*` effects and before the markers. A `metadata` key that is not `reelbolt` is preserved on its own object; `metadata.reelbolt` with a higher `v` than the reader knows is preserved whole. An object that is deleted from the timeline drops its extras. (Storage of the extras is a decision for the mapper implementation tickets.)

## 7. Lossy and non-representable

What another application sees when it opens a file this specification writes:

| ReelBolt content | What another application shows |
|---|---|
| Cuts, gaps, record positions, source ranges, clip names, enabled flags, track order, track kind | Preserved natively. |
| Speed and reverse | Preserved natively as a time warp; applications that ignore `LinearTimeWarp.1` play at 1x. |
| Hold | `FreezeFrame.1`: shown held in applications that support it, otherwise as the first frame at normal speed. |
| Speed ramps | Shown as a constant mean speed. |
| `fade`, `dissolve` transitions | Shown as a dissolve. |
| The 54 other transitions | Shown as a transition of unknown type; most applications fall back to a dissolve or a cut. The word is in the metadata. |
| Fades, transform, crop, blend mode, border, rotation, reframe, corner pin, stabilize, whips, overlay | Kept as unknown effects; not applied. The picture is the unmodified source. |
| Colour grade, masks, keyer, effects, region effects, segmentation masks | Kept as unknown effects; not applied. A grade is not converted to CDL or LUT. |
| Titles, captions, generators (tint, flash and others), adjustment clips, inserts | Appear as clips over a generator (often shown as a placeholder or an empty clip); their text and look are in the generator parameters. Captions are also in the SRT and WebVTT sidecars of a hand-off. |
| Compound clips | A nested stack in applications that support it; otherwise flattened or dropped. |
| Multicam | The program as ordinary clips and the angles as disabled tracks; no switching. |
| Audio gain, pan, EQ, dynamics, denoise, levelling, ducking, muted spans, buses | Metadata only; not applied. Track `enabled` shows mute. |
| Track colour, height, lock, solo | Metadata only. |
| Markers | Preserved (name, range, colour family, comment). Colours outside the OTIO list use the nearest. |
| Comments | Markers on a hand-off; replies are in the marker metadata only. Authors and times are not exported. |
| Annotations, colour groups, provenance, intent, link ids, settings (size, sample rate, pixel aspect, fit policy, program intent) | Metadata only. |
| Edits made in another application after export | Lost when the file is read back and carries the whole-document blob, because the blob is read in preference to the native objects (principle 4). This ends when the blob is dropped. |

What ReelBolt loses when reading a foreign file: anything in section 6.4 stays in the extras and is not editable; foreign effects, colour data, per-clip metadata and generators have no ReelBolt equivalent; the document defaults are used for size, sample rate and pixel aspect (6.2); media is matched by name and duration, so renamed media is offline.

## 8. Golden fixtures and canonical form

Each document of the contract corpus (`web/lib/editing/__fixtures__/contract/*.json`) has one hand-checked expected OTIO file:

```text
inference/tests/ReelBolt.WorkflowEngine.Tests/Interchange/Otio/expected/<documentKey>.otio
inference/tests/ReelBolt.WorkflowEngine.Tests/Interchange/Otio/expected/index.json
```

- `<documentKey>` is the corpus file name without `.json`.
- `index.json` is an array of `{"document": "<key>", "file": "<key>.otio", "sourceFixture": "<corpus file name>", "features": ["<tag>", ...], "notes": "<text>"}`, in `document` order. `features` lists the sections of this page the fixture exercises.
- The expected files are written by a later change; this page fixes the convention so the tests and the files agree.
- The mapper test maps each corpus document with a fixed resolver (every asset resolves to `reelbolt://project-file/<guid>` or `reelbolt://step-result/<guid>`; probed durations are the fixture's own) and compares its canonical output byte for byte with the expected file.

**Canonical JSON.**

- UTF-8, `\n` line endings, a final newline, no byte order mark.
- 2-space indent; `": "` after keys; one array element or object member per line; empty arrays and objects as `[]` and `{}`.
- Object keys in OTIO order: `OTIO_SCHEMA` first, then the other keys sorted ascending by ordinal comparison (the order OTIO's own writer produces). `metadata` objects are sorted the same way at every depth.
- Rationals are `{"OTIO_SCHEMA":"RationalTime.1","rate":N,"value":N}` (written on three lines under the indent rule), `rate` a number, `value` an integer.
- Numbers: integers without a decimal point; other numbers in the shortest form that round-trips. GUIDs in `D` format, lower case.
- Arrays keep document order; effects in the order of section 1.1.
- No timestamps, no machine names, no absolute paths.

The mapper round trip is also checked: corpus document, to OTIO, back to a document, equal to the original and validator-clean; and OTIO, to a document, to OTIO, equivalent.

### 8.1 Conventions the golden set fixes

Where the sections above leave a detail open, the golden files and the mapper follow these rules. They override any looser wording above.

1. **Document blob.** The golden files omit `metadata.reelbolt.document` and keep `schemaVersion`. The mapper test removes `document` from the actual output before it compares; the blob has its own round-trip test.
2. **Null and default values.** Optional fields that are null or at their default are omitted: track `color`, `busId`, `linkId`, `safeMargin`, `quad`, `audioSource`, `seed`, `inOut`, a null marker `color`, `retimeQuality` `frame`, `channelMap` `stereo`, `playbackRate` 1, and empty collections inside `metadata.reelbolt`. Two exceptions: every item's `metadata.reelbolt` carries `provenance` (`null` when the item has none, so a reader never invents `Imported`), and an Effect parameter object carries `enabled` only when it is `false`.
3. **OTIO's own fields** are written as OTIO's writer writes them: `source_range` of a Track or Stack and `available_range` of a reference are `null` when unset; `children`, `effects`, `markers` are always arrays; `enabled`, `name`, `metadata` are always present.
4. **`ExternalReference.name`** is `""`. **`LinearTimeWarp.1`** has `name` `"LinearTimeWarp"` and `metadata` `{}`.
5. **Speed ramp.** Source frames are rounded half away from zero (`MidpointRounding.AwayFromZero`). `time_scalar` is the document `playbackRate`; the clip's `metadata.reelbolt` also carries `playbackRate`. The `reelbolt.speedRamp` effect comes immediately after the `LinearTimeWarp`.
6. **Plated inserts.** A clip with plate references is a `Clip.2` with `media_references` (`DEFAULT_MEDIA`, `plate.<n>`) and `active_media_reference_key`; every other clip stays `Clip.1`.
7. **Compound sequences.** The compound Stack's `metadata.reelbolt` carries `sequenceName`.
8. **Multicam.** Run 0 carries the clip id, the `multicam` block and `provenance`. Later runs carry `{v, kind, multicamId, run}` and no id. Angle tracks (kind `Video` even on an audio host, no id, color or height) follow the host track and its Captions track, in angle order; their clips carry only `{"v": 1}`.
9. **Captions track.** Its `metadata.reelbolt` is `{v, captionsOf, role: "captions"}`, no id.
10. **Insert intent assets.** A `ProjectFile:<guid>` media reference becomes the `reelbolt://project-file/<guid>` string; `content` `{from, projectFileId}` becomes `{from, url}`.
11. **Event and annotation markers.** A marker `comment` is `""` when the note is null.
12. **Canonical form exception.** An array whose elements are all numbers or strings is written on one line, so a 4096-key quad stays small. Every other array and object follows section 8.
13. **Track metadata defaults.** `locked` false, `enabled` true, `mute` false, `solo` false and `height` 100 are omitted; the track `id` is kept (not on multicam angle tracks or the Captions track).
14. **Provenance placement.** `Transition.1` items carry `provenance` like clips; `Gap.1` items are synthesized and carry no `metadata.reelbolt`. Multicam later runs and angle clips follow rule 8.
15. **Effect parameters.** `reelbolt.mask` carries the mask keys flat beside `v`; a region effect carries its `mask` as a nested object. An effect with no parameters is still written as `{"v": 1}`.
16. **One-line arrays** separate elements with `", "`, no space inside the brackets.
17. **Size-bound documents.** `plate-quad-4096-keys-accepted` exists to test the validator's key limit, not the mapping; it has no golden file (its 4096 keys would make it megabytes). Its `index.json` entry has `"file": null` and a note. `insert-quad-256-keys-accepted` keeps its golden.

## 9. Real-app import checks

Filled in when the native export has been opened in real applications. A row is added per application, version and file; a check that failed is recorded as failed with what was seen.

| App | Version | Who | Date | Result |
|---|---|---|---|---|
