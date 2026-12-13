---
title: Anchors, snapping and unplaced items
sidebar_position: 18
description: What a clip can be attached to, how snapping finds the same points, and what the Unplaced tag means.
---

# Anchors, snapping and unplaced items

An anchor is a point in your footage that an item can be attached to: a shot, an event, a word, a beat, a silence gap or a marker. Attaching a title, a sound or a graphic to an anchor keeps it on that moment when the cut around it changes.

## Snap to an anchor

With snapping on (`N`), a clip edge, the playhead and the in and out points jump to nearby anchors as you drag, and a label names what they caught. The timeline snaps to clip edges, markers, the playhead, the in and out points, and the events lane's marks when it is shown. See [Pages and panels](./pages-and-panels.md) and [The events lane](./events-lane.md).

An item an assistant or a script attaches to an anchor lands on the same frame a person snaps to, so you can carry on editing by hand.

## What happens when the cut moves

- **The anchor survives.** The item moves with the anchor and keeps its place in the edit.
- **The anchor is cut away.** The item stays exactly where you put it and is marked **Unplaced**. Nothing moves it automatically.

## The Unplaced tag

A clip with an Unplaced tag shows it on the timeline. Select the clip and open its properties: the inspector says that the anchor is no longer in this cut, names the anchor, and says the item stays where it is. The same list is in the timeline's `unplacedAnchors` answer.

To place the item again, cut the anchor back into the timeline. The tag disappears on the next save; you do not have to edit the item.

## On a phone

**Snapping** is in the clip's **More** sheet. The Unplaced tag shows on the clip when there is room for it; open the clip's properties to read why it is unplaced.
