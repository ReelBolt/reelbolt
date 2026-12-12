---
title: ReelBolt Runner
sidebar_position: 1
description: What the ReelBolt Runner is, when to use it, what your computer needs, and where to go to install, pair, update and remove it.
---

# ReelBolt Runner

The **ReelBolt Runner** is a small app you install on your own Windows or Linux computer. Once it is paired with your workspace, video work that can run on that computer runs there instead of in the cloud. Work done on your computer uses **no ReelBolt credits**.

## When to use it

- You render a lot of video and want to stop spending credits on the heavy part.
- You have a computer that is idle most of the day and can do the work.
- You want the video files to be produced on a machine you control.

The AI thinking, model calls, transcription and billing always stay on ReelBolt. The Runner only takes the media work: video renders, video compiles and video analysis. If your computer is off, your workspace can fall back to the cloud, depending on the compute setting described on the [Desktop runner](../account/desktop-runner.md) page.

## What you need

- Windows 10 or 11 (64-bit), or a 64-bit Linux desktop.
- A ReelBolt account and a workspace where you are the Owner or an Admin, or your own Personal workspace.
- An internet connection. The Runner only makes outgoing connections to ReelBolt; you do not open any port.
- For video renders (Remotion), Docker or Podman. Without one, the Runner still takes the simpler video work and tells ReelBolt that it cannot take renders. See [Troubleshooting](troubleshooting.md).

## The steps

1. Download the installer from [reelbolt.ai/download](https://reelbolt.ai/download) or from the [ReelBolt releases on GitHub](https://github.com/ReelBolt/reelbolt/releases) (releases tagged `runner/vX.Y.Z`).
2. Install it: [Windows](install-windows.md) or [Linux](install-linux.md).
3. [Pair it](pairing.md) with your workspace.
4. Leave it running. A Windows build made as an unsigned release can fetch updates itself from a signed manifest; otherwise [download and install the newer version](updates.md).

Other pages: [verify a download](verify-download.md), [privacy](privacy.md), [troubleshooting](troubleshooting.md) and [uninstall](uninstall.md).

If you want to work without the dashboard, or point an MCP client at your own footage, see [Run ReelBolt on your own machine](../local-engine.md). The paired Runner and the local engine are different: the Runner executes the media steps of a hosted run, while the local engine keeps its own project index and timelines on your computer.
