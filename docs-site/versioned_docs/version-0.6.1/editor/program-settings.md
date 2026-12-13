---
title: "Program settings: fades, loudness and output fit"
sidebar_position: 22
description: Set the fades at the start and end of the whole film, check its loudness, understand render-only overlays, and choose how the picture fits the frame.
---

# Program settings: fades, loudness and output fit

These settings apply to the whole timeline, not to one clip. Open **Settings** on the timeline page.

## Program fades

**Program fades** put a fade at the start and the end of the finished film, with picture and sound set apart:

- **Picture in** and **Picture out**, in milliseconds.
- **Sound in** and **Sound out**, in milliseconds.
- **Picture fade colour**: no colour, black or white.

Each fade is 0 to 600,000 ms, and 0 is none. A longer or negative value is refused in the field with its own message. **Apply** writes one undoable change. A ranged render, such as a preview of part of the timeline, has no start or end of its own and draws no program fades.

## Loudness

The Audio page measures the loudness of the whole mix, not the live meter, and compares it with a target for where the film will be heard: online streaming, broadcast or social.

- **Match target** moves the track faders by the difference and measures again. It is one undo step.
- The timeline can carry a loudness word: off, streaming, broadcast or social.
- **Normalise loudness** on the Deliver page sets the target for that render.

The finished render reports its measured loudness, true peak and range. See [Clean your audio](./clean-your-audio.md) for the mixer itself.

## Overlays

A media overlay, such as a card or a picture-in-picture, is composed in the render. The viewer shows it approximately (or marks the clip render-required) and the finished film is the exact result. To add one, use **Place over** as described in [Layer one video over another](./layer-videos.md); the overlay's audio and opacity are set on the clip.

## Output fit

**Aspect policy** says what happens when a clip's shape differs from the timeline's frame:

| Choice | What it does |
| --- | --- |
| **Fit (letterbox)** | Shows the whole picture and adds bars at the sides or top and bottom. |
| **Fill (crop)** | Covers the frame and cuts the edges. |
| **Stretch** | Squeezes or stretches the picture to the frame. |

The choice is one undoable change. The compositor previews the new size; the render is the authority. Resolution and frame rate are set on the same page.
