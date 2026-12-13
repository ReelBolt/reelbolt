---
title: Trim the silences
sidebar_position: 19
description: Cut, shorten, pad or mute the quiet stretches in your clips, and the limits that keep a very long trim fast and safe.
---

# Trim the silences

The editor can find the quiet stretches in your footage and remove them, shorten them, keep a little air around the speech, or mute them. Every mode is applied as one undo step.

## Before you start

The silences come from the file's own analysis. If a clip has not been analysed, the editor says so and offers to analyse the file first; the quiet stretches appear here once the analysis has finished. See [Clean your audio](./clean-your-audio.md).

## Remove silence

Select a clip and choose **Remove silence**. The dialog lists the measured silences on the clip's track and lets you set how many frames to keep on each side of the speech and how short a gap may be before it is ignored. The summary says how many cuts, how many frames, and whether the linked sound is cut with the picture. Press **Remove** and the whole trim is one undo.

**Trim silence** in the clip's menu offers four modes:

| Mode | What it does |
| --- | --- |
| **Remove the silence** | Cuts the quiet stretches out. |
| **Cap long silences** | Shortens a silence longer than the cap you set. |
| **Keep a little air** | Keeps a set amount of air on both sides of the speech. |
| **Mute the sound** | Silences the sound and leaves the picture where it is. |

You can set the shortest silence to act on, the air to keep, the longest silence for Cap, and whether to act on all silences, only those before speech or only those after. **Only the selected clips' sources** narrows the trim to the clips you selected. Nothing changes until you apply, and the result is reported afterwards.

## The limits

A trim is planned against a bounded list of gaps, so a very long source cannot make the editor or the server work without end:

- **20,000 gaps per source.**
- **50,000 gaps per request.**

If your selection is over either limit, the trim is refused **before any work is done**. The answer is a `422` that names the limit and the number of gaps (`SILENCE_TRIM_TOO_MANY_GAPS`), and nothing is cut. A list that was itself capped reports the limit without a count. The gaps are never quietly truncated.

If removing this many stretches would make the timeline document too large, the trim stops and is refused the same way, with `SILENCE_TRIM_TOO_LARGE` naming the document limit.

The per-source limit is generous: an hour of dense speech has a gap about every half-second, roughly 7,200 gaps, so 20,000 covers about two and a half hours of one source.

## Undo

Every mode is one action in the History list. **Undo** puts the whole trim back, including the linked sound it cut or muted.
