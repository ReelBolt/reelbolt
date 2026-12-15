---
title: Run ReelBolt on your own machine
sidebar_position: 12.5
description: Install and pair a desktop runner, install the command line and the local engine, start the engine, choose a local target, run work on your machine, find the files and know what is not available locally.
---

# Run ReelBolt on your own machine

For the short path (what to download, how to check it, how to open the local editor) start with [Run the local engine, the runner and the local editor](local-editor.md).

You can keep ReelBolt's media work on a computer you own, without giving up the hosted service. This page covers both ways of doing that: a **paired desktop runner**, which takes the heavy media steps of your hosted runs, and the **local engine**, which keeps a project index, footage analysis, edit timelines and renders on your own disk and can be driven by the command line or an MCP client.

## Two ways to work locally

| | Paired desktop runner | Local engine |
| --- | --- | --- |
| What it is | A small app that pairs your computer to a ReelBolt workspace | A self-contained program that runs its own project and file index |
| Needs the hosted service | Yes: the run, the AI steps and billing stay on ReelBolt | No: it works on its own, on `127.0.0.1` |
| What runs there | The media steps of a hosted run: renders, compiles and analysis extraction | Projects, footage analysis, timelines, renders, the timeline MCP tools |
| ReelBolt credits | None for the work done on the machine | Nothing is billed locally |
| Platforms | Windows (x64) and Linux (x64 or arm64); no macOS | Windows (x64 only) and Linux (x64, arm64, musl x64); no macOS download |
| Best for | Making hosted runs cheaper and faster | Working with your own footage and your own agents, offline, without the dashboard |

You can use both. A paired runner needs a workspace and the hosted service. The local engine needs a folder and the command line or an MCP client.

## Install the desktop runner

1. Download the installer from [reelbolt.ai/runner](https://reelbolt.ai/runner), or from the [ReelBolt releases](https://github.com/ReelBolt/reelbolt/releases).
2. Install it: [Windows](runner/install-windows.md) or [Linux](runner/install-linux.md).
3. Check the download if you like: [verify a download](runner/verify-download.md).
4. For video renders the computer needs Docker (24 or newer) or Podman (5 or newer). Without a container runtime the runner still takes the lighter media work and tells ReelBolt that it cannot render.

The runner never listens on a port. It makes outgoing connections only.

## Pair the desktop runner

Pairing starts on the machine, not in the dashboard.

1. Start the ReelBolt Runner. It shows a short code, eight characters such as `7HQD-4M2R`, and opens the approval page with that code in the address.
2. In the workspace, open **Runners → Pair a device**, or type the code on the **Pair a runner** screen.
3. Check the code matches the machine character for character, choose the workspace, and approve. You can approve into your Personal workspace or into a Team where you are an Owner or an Admin.
4. Every Owner of the workspace is emailed about the approval, so a mistake is visible afterwards.

Only approve a code shown on a machine you own. The full walk-through is on [Pair the Runner](runner/pairing.md). To stop a machine later, revoke it on **Runners**; to use it again, pair it afresh from the machine.

## Choose where media work runs

On **Workspace → Settings**, under **Where your work runs**, an Owner or Admin chooses what media work does when a paired machine is available:

- **Automatic** (the default) uses a paired machine when one is online, otherwise ReelBolt runs the step.
- **Never use my machines** always uses ReelBolt.
- **Prefer my machines** uses a paired machine whenever one is online and able to take the step, otherwise ReelBolt runs it.
- **Only my machines** runs media work only on paired machines. If none is online and able to take the step, the step fails with `NO_RUNNER_ONLINE` and the run stops; it does not quietly fall back to ReelBolt.

AI model calls, transcription, captioning, object tracking, input screening and billing always stay on ReelBolt, whichever choice you make. The rest of the runner settings and the privacy details are on [Desktop runner](account/desktop-runner.md).

## Install the command line and the local engine

Install `reelbolt`, the command line, with the one-line installer on [Install the command line](cli/install.md).

The local engine is a separate program, `reelbolt-engine`. Download `reelbolt-engine_<version>_<rid>.tar.gz` (`linux-x64`, `linux-arm64` or `linux-musl-x64`) or, on Windows x64, `reelbolt-engine_<version>_win-x64.zip` (there is no macOS engine in the first release) from the [engine releases](https://github.com/ReelBolt/reelbolt/releases?q=engine%2Fv) (tag `engine/vX.Y.Z`), check it as shown in [Run the local engine, the runner and the local editor](local-editor.md#check-what-you-downloaded), and put the program on your `PATH`, or keep its path for the target you add below.

To build it yourself instead, run this in the `inference/` folder of the source tree with the .NET 10 SDK:

```bash
cd inference
dotnet publish src/ReelBolt.Engine.Host -c Release -r linux-x64 --self-contained
```

The result is one file, `reelbolt-engine`, under `src/ReelBolt.Engine.Host/bin/Release/net10.0/linux-x64/publish/`. Use `linux-arm64` instead of `linux-x64` for Arm.

The engine needs `ffmpeg` and `ffprobe` on your `PATH`. Captions and titles use DejaVu Sans at `/usr/share/fonts/dejavu/DejaVuSans.ttf`, the usual Linux path. On Windows, the engine uses the font in the `fonts` folder beside the program: see [fonts on Windows](local-editor.md#windows-fonts). Check both tools before you start:

```bash
reelbolt-engine doctor
```

## Start the local engine

Run the engine directly:

```bash
reelbolt-engine serve --root ~/ReelBolt
```

`serve` scans every project under the root, then listens on `127.0.0.1` only. With no `--port` it picks a free port. It prints one line and writes the same JSON to `~/ReelBolt/.reelbolt/engine.json`:

```json
{"url":"http://127.0.0.1:PORT","token":"...","pid":1234}
```

The token is new on every start, and the file is readable only by you. Stop the engine with `Ctrl+C`; it removes the handshake file on a clean shutdown. `reelbolt-engine version` prints the version.

The command line can also start and stop it for you. A local target starts the engine on demand the first time you use it:

```bash
reelbolt target add local --kind local --root ~/ReelBolt
reelbolt engine start
reelbolt engine status
reelbolt engine logs --lines 100
reelbolt engine stop
```

If `reelbolt-engine` is not on your `PATH`, add `--engine /path/to/reelbolt-engine` to `target add`. The command line checks the engine's identity before it sends the token, and it refuses a handshake file that is not private.

## Point the command line at the local engine

A target names where the command line talks to. Add both a hosted and a local target, then choose one:

```bash
reelbolt target add cloud --kind hosted --server https://reelbolt.ai
reelbolt target add local --kind local --root ~/ReelBolt
reelbolt target use local

reelbolt target list
reelbolt projects list
```

The target is chosen by `--target`, then `REELBOLT_TARGET`, then the default in the config file. So all of these do the same thing:

```bash
reelbolt --target local projects list
REELBOLT_TARGET=local reelbolt projects list
reelbolt projects list            # when "local" is the default
```

The config file is `~/.config/reelbolt/config.toml` on Linux and macOS, and `%APPDATA%\reelbolt\config.toml` on Windows. It looks like this:

```toml
default = "local"

[targets.cloud]
kind = "hosted"
server = "https://reelbolt.ai"

[targets.local]
kind = "local"
root = "~/ReelBolt"
```

On a local target there is no sign-in: `reelbolt auth login` and `reelbolt auth logout` refuse with `auth_not_applicable_locally`, and no command reads an API key. The engine token is the only credential. Commands that the engine does not serve stop before sending anything, with `NOT_AVAILABLE_LOCALLY` and exit code 6. `reelbolt api list` shows only the operations your target serves.

## Run a workflow on your machine

**On the hosted service, with a paired runner.** Start the run as usual, in the dashboard or with the command line against your hosted target:

```bash
reelbolt --target cloud runs create --project <id> --workflow <id>
```

With the compute setting above, the run's media steps execute on the paired machine and the AI steps stay on ReelBolt. `reelbolt runs watch <run> --project <id>` follows the run, and `reelbolt runs get` shows the result. A step that ran on your machine is marked in the run's step details.

**With the local engine.** The local engine does not run the hosted agent workflows, the assistant or billing; those commands answer `NOT_AVAILABLE_LOCALLY` on a local target. What it does run is the local work: the folder index, provider-free footage analysis, edit timelines and their renders. The shortest first job is:

```bash
# A project is a folder under the root.
reelbolt projects create --body '{"name":"Demo"}'
reelbolt projects list

# Copy your media into ~/ReelBolt/Demo. The engine indexes it and analyses it in the background.
reelbolt files list --project <id>

# Read what the analysis found, once it is ready.
reelbolt media events-list --project <id>
reelbolt media analysis-get --project <id> --media-ref file:<fileId> --kind shots

# A blank timeline, then an edit. The edit itself comes from the local editor or an MCP client.
reelbolt timelines create --project <id> --body '{"name":"First cut"}'
reelbolt timelines render --project <id> --timeline <id>
reelbolt timelines renders-get --project <id> --timeline <id> --execution <executionId>
reelbolt files content --project <id> --file-id <outputFileId> > film.mp4
```

Files are never uploaded to a local project: put them in the project folder, or create the project with `projects create` and copy the media in. A render is queued and runs in the background; poll `timelines renders-get` until it finishes, then download the output through `files content` (there is no short-lived download link locally). If you have the local editor build, `reelbolt-engine serve --root ~/ReelBolt --ui <editor-folder>` also serves it at `http://127.0.0.1:PORT/app` for editing a timeline in a browser.

## Connect an MCP client

`reelbolt-engine mcp` speaks MCP over stdio, so an MCP client starts it and talks to the same local projects. For Claude Code, add a server to `.mcp.json` in your project, or run the equivalent `claude mcp add`:

```json
{
  "mcpServers": {
    "reelbolt-local": {
      "command": "reelbolt-engine",
      "args": ["mcp", "--root", "/home/you/ReelBolt", "--project", "Demo"]
    }
  }
}
```

`--root` defaults to `~/ReelBolt`. `--project` is optional and picks one project by id or name; without it, the server uses the project of the timeline in the call, then the newest timeline, then the newest project. The tools are the timeline tools: read the timeline, read the footage analysis, stage cuts, titles, sounds, music, looks, moves, ramps, flashes and notes, accept or reject the staged change set, and create a timeline. The changes wait for you to accept them; nothing overwrites a timeline on its own.

The hosted assistant and the hosted MCP endpoint are a different connection; see [Using ReelBolt from Claude Code](assistant/claude-code.md).

## Where your files land

| Path | What it holds |
| --- | --- |
| `<root>/<project-name>/` | One folder per project. Your media stays here and is never copied. Folders and files whose names start with a dot are skipped. |
| `<root>/<project-name>/renders/` | Finished renders, registered as project files. An existing name gets ` (2)`, ` (3)` and so on; nothing is overwritten. |
| `<root>/.reelbolt/engine.db` | The SQLite database: projects, files, analysis results, timelines, change sets and render jobs. |
| `<root>/.reelbolt/engine.json` | The running engine's handshake: loopback address, token and process id. Removed on a clean shutdown. |
| `<root>/.reelbolt/engine.log` | The engine log written by the command line when it starts the engine. |
| `<root>/.reelbolt/scratch/` | Scratch space for a render; removed after it. |
| `<root>/.reelbolt/derivatives/<project-id>/<file-id>/` | The lighter copies the editor plays and draws from: a small H.264 preview video, the waveform and the filmstrip of each video or audio file. They are made on demand, reused while the file is unchanged, and deleted when the file changes or leaves the project. |
| `<root>/.reelbolt/cache/regions/<project-id>/` | The render cache. It is best effort and never breaks a render. |
| `~/.config/reelbolt/config.toml` | The command line's targets (`%APPDATA%\reelbolt\config.toml` on Windows). |

The engine never modifies your media files. It reads them, hashes them, probes them and writes only under `.reelbolt/` and to a project's `renders/`.

A paired runner keeps its own files elsewhere: its settings are in `runner.json` in your user configuration folder, and its job scratch files are in the user cache folder, deleted when the job ends. See [Desktop runner](account/desktop-runner.md).

## What works locally, and what does not

The local engine serves only part of the hosted API. Anything outside that part answers `404 not_available_locally`; on the command line the same command stops with `NOT_AVAILABLE_LOCALLY` and exit code 6 before sending anything.

| Area | On the local engine |
| --- | --- |
| Projects, indexed files, file content | Yes |
| Footage analysis: shots, silence, motion, events, beats | Yes, provider-free and offline |
| Transcripts and word timings | Yes, with your own transcription key, allowed per project: [Transcribe with your own key](local-editor.md#transcribe-with-your-own-key). Without a key the editor says where to add one |
| Picture descriptions | No: they need a model provider, and answer `not_available_locally` |
| Timelines: create, read, edit, history, versions, change sets | Yes |
| Renders of a stored timeline | Yes, on the machine |
| Download links for a render | No: download the output file itself |
| Agent workflows, the assistant, proposals and suggestions | No |
| Billing and credits | No: nothing is billed locally |
| Avatars, object effects, objects and anchors | No |
| Import from a URL, file uploads | No: put files in the project folder |
| Export to OTIO, EDL or FCPXML, and the hand-off package | No |
| Preview renders | No: delivery renders only |
| Lighter copies for the editor: preview video, waveform, filmstrip | Yes, made one at a time at low priority with the engine's own `ffmpeg` |

The MCP server publishes the timeline tools. Eight of them are refused by name because they need the hosted service or its analysis: `AskSpecialist`, `CreateEditTimelineFromRun`, `RenderTimeline`, `GetTimelineRender`, `FollowSubject`, `ApplyRegionEffect`, `PinScreen` and `ApplySilenceTrim`. `ReadProjectTranscript` also answers `not_available_locally` until a transcription provider exists locally. The other timeline tools work, including reading the analysis, staging changes, accepting or rejecting them, cutting, titles, sounds, music, looks, moves, ramps and flashes. Undoing an accepted change set is not available over MCP yet (`UNDO_NOT_AVAILABLE_LOCALLY`); with the command line, `timelines update` can undo it with the stored inverse.

## Troubleshooting

- **`ENGINE_NOT_FOUND`.** The command line could not find `reelbolt-engine`. Put it on your `PATH`, or add `--engine /path/to/reelbolt-engine` when you add the target.
- **`ENGINE_NOT_STARTED`.** The engine exited before it was ready, or did not answer in time. `reelbolt engine logs --lines 100` prints the end of its log, with the token removed.
- **`ENGINE_HANDSHAKE_INSECURE` or `ENGINE_STATE_INSECURE`.** `.reelbolt/`, `engine.json` or `engine.log` is not private, or not owned by you. On Linux and macOS the folder must be mode 700, the files must be yours and must not be readable or writable by group or others. Fix the permissions, or start from a fresh root.
- **`NOT_AVAILABLE_LOCALLY`.** The command needs the hosted service. Switch to your hosted target with `--target <name>`.
- **`analysis_not_ready`.** The footage analysis has not finished. The answer names the state (`working`, `notAnalysed` or `failed`); try again later. The command does not wait.
- **`FFPROBE_NOT_FOUND`.** `ffprobe` is not on the `PATH` the engine runs with. Install it, or start the engine from a shell where it is found, and run `reelbolt-engine doctor` again.
- **`NO_RUNNER_ONLINE`.** A hosted run needs a paired machine under **Only my machines**, and none was online and able to take the step. Start the machine, or change the compute setting.
- **A port is already in use.** Pass `--port` to `serve`, or let it pick one with `--port 0`. A handshake from an older run is replaced on the next start.

## Next

- [Install the command line](cli/install.md) and [commands by topic](cli/commands.md).
- [ReelBolt Runner](runner/index.md), [pairing](runner/pairing.md) and [desktop runner](account/desktop-runner.md).
- [Using ReelBolt from Claude Code](assistant/claude-code.md) for the hosted assistant connection.
- [Self-hosting ReelBolt](self-hosting.md) when you want the whole service on a server rather than one machine.
