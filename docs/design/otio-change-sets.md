# Timeline change sets for OTIO

A change set is a proposed, ordered list of edits to one OpenTimelineIO (OTIO) timeline. It records who proposed it, why, which timeline state it was written against and which state it produces. A person or a tool can review it, accept or reject it in parts, apply it and undo it.

The object is `ReelBoltChangeSet.1`. It is written so it can be proposed upstream as a generic timeline-change schema, so the schema itself uses no product names. Product-specific operations live in a separate extension namespace (see [Extension operations](#extension-operations)). On upstreaming, the schema name becomes `TimelineChangeSet.1`; readers accept both names today.

Files:

- Schema: [otio-change-set.schema.json](otio-change-set.schema.json) (JSON Schema draft 2020-12).
- Examples: [otio-change-set-examples/](otio-change-set-examples/), five files, each valid against the schema.
- How timelines map to OTIO: the OTIO mapping spec. This page does not depend on it beyond the property names it assigns to item fields.

## Object

A change set is an OTIO `SerializableObject`: it has `OTIO_SCHEMA`, `name` and `metadata`, and serializes as JSON like any OTIO object.

| Field | Required | Meaning |
|---|---|---|
| `OTIO_SCHEMA` | yes | `ReelBoltChangeSet.1` (or `TimelineChangeSet.1`). |
| `name` | no | Short human title. |
| `metadata` | no | Free object. Readers keep unknown keys when they copy the object. |
| `id` | yes | Stable id of this change set. |
| `base` | yes | `{ digest, revision? }`: the timeline state the ops were written against. |
| `author` | yes | `{ kind: "agent" \| "human", name, model? }`. `model` is only meaningful for `agent`. |
| `created_at` | no | RFC 3339 date-time. |
| `rationale` | no | Why the whole set exists, in plain words. |
| `scope` | no | `{ range?, tracks? }`: the span and tracks the author worked on. Informational only; it never limits what an op may touch. |
| `ops` | yes | Ordered list of operations. Applied in order, each against the result of the one before. |
| `groups` | no | `[{ id, label?, rationale? }]`: the units of partial acceptance. |
| `after` | when accepted | `{ digest, revision? }`: the state the set produces. |
| `status` | yes | `pending`, `accepted`, `partially_accepted`, `rejected`, `refused` or `expired`. |
| `decisions` | when partial | `[{ group, decision: "accepted" \| "rejected", decided_by? }]`. |
| `refusal` | when refused | `{ code, op_index?, message? }`. |
| `inverse_of` | no | Id of the change set this one undoes. |

Every op carries `op` (its name) plus optional `id`, `group`, `rationale` (the per-op reason) and `metadata`.

## Timeline digest

`base.digest` and `after.digest` identify a timeline state. The format is `sha256:` followed by 64 lowercase hex digits. The value is the SHA-256 of the timeline's canonical JSON:

1. Take the OTIO JSON of the `Timeline.1` object.
2. Remove the `timeline_change_sets` key from the timeline's `metadata`, so embedding a change set does not change the digest of the timeline it describes.
3. Serialize with object keys sorted by Unicode code point at every depth, no whitespace outside strings, array order unchanged.
4. Write numbers in their shortest round-trip form (integers without a fraction or exponent, `1.5` not `1.50`). Do not add or drop `RationalTime` fields.
5. Encode as UTF-8 and hash the bytes.

`revision` is an optional hint from a system that numbers its saves. It speeds up a mismatch check but never replaces the digest: two states with equal digests are the same state.

## Addressing

Ops address OTIO objects with a `ref`:

```json
{ "id": "clp-intro" }
{ "path": "/tracks/children/0/children/3" }
{ "id": "clp-intro", "path": "/tracks/children/0/children/3" }
```

- `id`: a stable id stored on the OTIO object at `metadata.timeline_change.id`. Ids survive reordering, so they are the primary form.
- `path`: a JSON Pointer (RFC 6901) from the timeline root, used when an object has no stable id. It addresses the state at the moment that op runs, after earlier ops in the set.
- With both present, the `id` wins. If the `id` resolves to no object, the set is refused with `TARGET_NOT_FOUND`; the path is never used as a second chance, because it could silently hit a different object.

Times are `RationalTime.1` objects and ranges are `TimeRange.1` objects, exactly as in OTIO. A new item, track, marker or transition is a complete OTIO object with its own `metadata.timeline_change.id`.

## Operations

There are 28 generic operations and an extension form. The table maps each of the 34 existing editing operations to its change-set form. "Target" and "parent" are `ref`s; times are `RationalTime`.

| # | Editing op | Change-set op | Parameters |
|---|---|---|---|
| 1 | `insert` | `insert_child` | `parent` (track), `index`, `item` |
| 2 | `overwrite` | `replace_child` | `target`, `item` |
| 3 | `lift` | `remove_child` | `target`, `mode: "lift"` (leaves a gap) |
| 4 | `extract` | `remove_child` | `target`, `mode: "ripple"` |
| 5 | `trim` | `trim` | `target`, `edge` (`in`\|`out`), `mode` (`ripple`\|`roll`\|`slip`\|`slide`), `delta` |
| 6 | `blade` | `split` | `target`, `at`, `new_id` |
| 7 | `deleteGap` | `remove_gap` | `parent`, `at` |
| 8 | `closeGaps` | `close_gaps` | `parent` |
| 9 | `move` | `move_child` | `target`, `to_parent`, `to_start` |
| 10 | `setProperty` | `set_property` | `target`, `key`, `value` |
| 11 | `addMarker` | `add_marker` | `target` (timeline or item), `marker`, `index?` |
| 12 | `setMarker` | `set_marker` | `marker`, `patch` |
| 13 | `removeMarker` | `remove_marker` | `marker` |
| 14 | `append` | `append_child` | `parent`, `item` |
| 15 | `replace` | `replace_content` | `target`, `item` (id and range of `target` are kept) |
| 16 | `fitToFill` | `fit_to_range` | `target`, `range` |
| 17 | `placeOnTop` | `place_child` | `parent`, `item` (placed at its own range, never ripples) |
| 18 | `join` | `merge_with_next` | `target` |
| 19 | `nudge` | `nudge` | `target`, `delta` |
| 20 | `addTrack` | `add_track` | `index`, `track` |
| 21 | `removeTrack` | `remove_track` | `target` |
| 22 | `moveTrack` | `move_track` | `target`, `to_index` |
| 23 | `setColorGroup` | `x-reelbolt.set_color_group` | `params: { group_id, group? }` (omit `group` to delete) |
| 24 | `setTrackProperty` | `set_property` | `target` (track), `key`, `value` |
| 25 | `setTimelineSettings` | `set_properties` | `target` (timeline), `values` |
| 26 | `setInOut` | `set_property` | `target` (timeline), `key: "work_range"`, `value` (`TimeRange` or `null`) |
| 27 | `setKeyframe` | `set_keyframe` | `target`, `param`, `time`, `value`, `interpolation` |
| 28 | `removeKeyframe` | `remove_keyframe` | `target`, `param`, `time` |
| 29 | `moveKeyframe` | `move_keyframe` | `target`, `param`, `time`, `to_time` |
| 30 | `retime` | `set_rate` | `target`, `rate`, `duration` |
| 31 | `addTransition` | `add_transition` | `after`, `transition`, `in_offset`, `out_offset` |
| 32 | `removeTransition` | `remove_transition` | `transition`, `cut_time` |
| 33 | `setSequence` | `x-reelbolt.set_sequence` | `params: { sequence_id, sequence?, index? }` |
| 34 | `setBus` | `x-reelbolt.set_bus` | `params: { bus_id, bus?, index? }` |

Notes on the mapping:

- Frame counts in the editing ops become `RationalTime` values at the timeline's rate. `trim.delta`, `nudge.delta` and `at` are signed or absolute `RationalTime`.
- `set_property` keys follow the property names the OTIO mapping spec assigns. A key outside that table is a refusal (`OP_INVALID`), not a silent write to metadata.
- Keyframes are not an OTIO core concept. `set_keyframe`, `remove_keyframe` and `move_keyframe` address keyframe lists stored in the target's metadata, in the form the OTIO mapping spec defines. The op shape is generic; where the lists live is a mapping decision.
- Operations 3 and 4 share one op name, as do 10, 24 and 26: the editing catalogue splits by what is addressed, the change-set form splits by what is done.
- Where one editing op does not fit one generic op, nothing was merged or dropped. Every one of the 34 has a row.

### Extension operations

An op whose `op` matches `x-<namespace>.<name>` is an extension. It carries its arguments in `params` and may carry a `target`. The namespace owner defines its meaning.

- The three ReelBolt-specific ops (colour groups, sequences, audio buses) have no OTIO counterpart, so they use `x-reelbolt.*`. They are not part of the proposal to upstream.
- A reader that does not know the namespace refuses the whole set with `UNSUPPORTED_OP`. It does not skip the op, because later ops may depend on it.

## Applying a change set

1. Compute the digest of the current timeline. If it differs from `base.digest`, refuse with `BASE_MISMATCH`. Nothing is applied.
2. Resolve every `ref` and validate every op against the state left by the ops before it. A missing target is `TARGET_NOT_FOUND`; a precondition that fails (overlap, negative start, a `merge_with_next` of items that are not an exact continuation) is `OP_INVALID`; both carry `op_index`.
3. Apply all ops, or none. A set never leaves a timeline half edited.
4. Compute the digest of the result. If `after` is present and differs, refuse with `AFTER_MISMATCH` and discard the result. This catches an applier that disagrees with the author about what an op means.

### Refusal codes

| Code | Meaning |
|---|---|
| `BASE_MISMATCH` | The timeline is not the state the set was written against. |
| `TARGET_NOT_FOUND` | A `ref` resolves to no object (`op_index` says which op). |
| `OP_INVALID` | An op's parameters or preconditions fail (`op_index`). |
| `UNSUPPORTED_OP` | An extension op from an unknown namespace. |
| `AFTER_MISMATCH` | The result does not hash to `after.digest`. |
| `NOT_PENDING` | The set was already decided or has expired. |

A refused set keeps `status: "refused"` and a `refusal` object. See [example 4](otio-change-set-examples/example-4-refused-base-mismatch.json).

## Partial acceptance

`groups` partition the ops. Each op names its group in `group`; an op without one belongs to no group and is accepted or rejected with the whole set. A reviewer accepts or rejects whole groups, never single ops inside a group, so an author keeps dependent ops (a split and the transition that follows it) in one group.

When some groups are rejected:

- The accepted groups' ops are applied in their original order, without the rejected groups' ops.
- The applier re-runs the validation from step 2 above on that subset. If the subset does not hold (an accepted op addresses an item a rejected op would have created), the whole decision is refused with `OP_INVALID`.
- `status` becomes `partially_accepted`, `decisions` lists every group, and `after` is the digest of the state the accepted subset produced. The original `ops` list is left unchanged so the review stays readable.

If every group is accepted the status is `accepted`; if every group is rejected it is `rejected`. [Example 3](otio-change-set-examples/example-3-partial-acceptance.json) accepts two groups and rejects one.

## Inverse and undo

The inverse of an applied set is another change set:

- `base` is the original's `after`, and `after` is the original's `base`.
- `ops` are the inverse of each applied op, in reverse order. Most ops have a direct inverse (`trim` with the negated `delta`, `nudge` with the negated `delta`, `split` and `merge_with_next`, `insert_child` and `remove_child` with `mode: "lift"`). Ops that destroy information (`remove_child`, `remove_track`, `replace_child`, `set_property`) are inverted from the state before they ran, so the inverse carries the removed object or the old value.
- `inverse_of` holds the id of the original.

Producing the inverse needs the state the original ran against, so the applier builds it while applying and stores it. An inverse is applied under the same rules as any other set, including the base check: undo is refused with `BASE_MISMATCH` when the timeline changed after the original was applied. [Example 5](otio-change-set-examples/example-5-undo-of-change-set.json) undoes [example 1](otio-change-set-examples/example-1-tighten-intro.json).

## Relation to the existing proposals routes

The editor already stages agent proposals and tracks a decision for each. The routes live under `…/edit-timelines/{id}/proposals/change-sets` (see [editor.md](../editor.md)):

| Route | Change-set equivalent |
|---|---|
| `GET …/proposals/change-sets` | The pending sets for the timeline. |
| `GET …/proposals/change-sets/{changeSetId}` | One set, including whether it is stale. |
| `POST …/{changeSetId}/accept` | Records the outcome of an accept. `409 CHANGE_SET_STALE` when the timeline moved on since the base revision. `409 CHANGE_SET_NOT_PENDING` when it was already decided. |
| `POST …/{changeSetId}/reject` | Records a rejection. |

Mapping of the route's response fields: `baseRevision` becomes `base.revision`, `agent` becomes `author.name` with `author.kind` of `agent`, `state` becomes `status` (`pending`, `accepted`, `rejected`, `expired`; the route's `running` and `failed` states exist before a set is complete and have no change-set form), and `proposal` is expanded into `ops`. `CHANGE_SET_STALE` is the revision-based form of `BASE_MISMATCH`.

The routes can export their sets in this form. The route's stored proposal is an editing-op list in the 34-op catalogue; export translates it with the table above. The route keys on revision numbers; a change set also carries digests, so a set exported from one system can be checked by another that has no matching revision numbers. The routes do not need to change to adopt the format.

## Serializing inside an `.otio`

Two forms; both are valid and the digest rule makes them equivalent.

Embedded: an array under the timeline's `metadata`, key `timeline_change_sets`:

```json
{
  "OTIO_SCHEMA": "Timeline.1",
  "name": "Interview",
  "metadata": {
    "timeline_change_sets": [
      { "OTIO_SCHEMA": "ReelBoltChangeSet.1", "id": "cs-0001", "...": "..." }
    ]
  },
  "tracks": { "...": "..." }
}
```

Sibling file: `<timeline>.otio.changes.json`, a `SerializableCollection.1` whose `children` are change sets. Use it when a set should not travel with the timeline, for example a pending review.

Because `timeline_change_sets` is excluded from the digest, adding, removing or deciding a set never invalidates the other sets' `base` digests. A tool that does not know change sets keeps the metadata key unchanged when it copies the timeline, as OTIO requires of unknown metadata.

## Versioning

- The schema name carries an integer version, as every OTIO schema does: `ReelBoltChangeSet.1`.
- Adding an optional field, a new generic op name or a new `refusal.code` keeps version 1. A reader ignores unknown fields on the set, groups and decisions, and refuses an unknown op name with `UNSUPPORTED_OP`.
- Removing or renaming a field, changing the meaning of an op or of the digest rule increments the version to `.2`. Register an OTIO upgrade function from `.1` to `.2`, and a downgrade function only when the content survives the downgrade.
- A change in the digest rule is a breaking change, because it invalidates every stored `base` and `after`.
- The rename to `TimelineChangeSet.1` on upstreaming is a name change only, not a version change.
