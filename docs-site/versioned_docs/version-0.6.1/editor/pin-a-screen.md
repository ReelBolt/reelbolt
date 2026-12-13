---
title: Pin a picture to a screen
sidebar_position: 20
description: Put a picture or a video onto a tracked screen in a clip, why the preview is approximate, and what render-required means.
---

# Pin a picture to a screen

If a clip shows a phone, a laptop screen, a television or a poster, the editor can replace what is on it with a picture or a video from your project. The screen keeps its own shape, including a curved or tilted surface.

## Before you start

The clip's file must have been analysed with screen detection turned on. If it has not, the control says **Screen analysis needed** and tells you to run the clip's video analysis with screen inserts turned on. Then come back to the clip.

## Pin a screen

1. Select the clip and choose **Pin a screen**.
2. Pick one of the clip's **tracked screens**. The control lists each one with the part of the clip where it shows.
3. Choose the content: a picture or video from the project, or type a content reference (`ProjectFile:id` or `StepResult:id`).
4. Set **Surface** (automatic, flat or mesh for a curved screen), **Matte** and **Reflections** (as the render does, or none), and **Fit** (whole picture, fill the screen or stretch). **Overscan** keeps a little margin around the edge.
5. Press **Pin screen**.

The result is one undoable action. If the timeline has no Inserts track, the editor adds one.

## The preview is approximate

The control draws the tracked screen's corners over the picture, marked **Approximate: the render resolves the screen exactly.** The insert carries only an intent — which screen, which content, and how — and the renderer works out the exact corners, the mesh on a curved screen, the matte and the reflections when it renders. That is why the insert has no editable corner handles of its own: dragging them would describe a different screen than the one the render uses.

An intent insert is marked **render-required**: the viewer cannot show its final geometry, so the finished video is the authority.

## If it refuses

- **That screen is not in this clip's analysis.** Pick another tracked screen, or analyse the clip again with screen detection on.
- **The screen is not inside the part of the clip the cut shows.** The screen only appears in a trimmed-away part; trim the clip back or pick another screen.
- **A timeline has no run step history.** Use a project file or a step result as the content; a run step cannot be referenced here.

## Ask the assistant

An assistant connected to ReelBolt can pin a screen with the same tool. It gives the same answers and creates the same kind of insert, so you can take over by hand afterwards.
