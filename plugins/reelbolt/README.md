# ReelBolt for Claude Code

Connect Claude Code to ReelBolt, so you can work with your ReelBolt projects, workflows and
pictures from your terminal instead of switching to the dashboard.

Sign-in happens in your browser. **There is no token to create or paste.** The optional run watcher
(below) needs Node.js 22 or later; everything else needs nothing beyond the plugin itself.

## What it connects to

This plugin connects Claude Code to the ReelBolt platform assistant's MCP endpoint. It contains no
tool logic and no server: every ReelBolt tool has one implementation, on your ReelBolt deployment,
which also decides on every call whether you may use it.

| Where your ReelBolt runs | `server_url` |
|---|---|
| ReelBolt Cloud (<https://reelbolt.ai>) | `https://reelbolt.ai/mcp` |
| An installation you or your team runs | `https://<your-domain>/mcp` |

The address is always the one you sign in to, with `/mcp` on the end.

## Requirements

- **Claude Code**.
- **A ReelBolt account**. If you self-host, the address of your deployment.

- **Node.js 22 or later**, only for the run watcher. Without it Claude Code checks a run with
  `GetExecutionStatus` instead.

There is no build step, no API key and no signing key.

## Use ReelBolt in other MCP clients

ReelBolt is not tied to Claude Code. The same tools and skills work in any client that speaks MCP.
[`clients/README.md`](./clients/README.md) has the matrix, and each client has its own page under
`clients/<client>/README.md` with the exact settings, where the guidance and skills go, and what was
not confirmed. Every page says what its files were checked against: the structure was checked
against each client's published documentation, and none of it was run in the real client.

This repository carries the three portable standards, generated from one source:

- **Agent Skills**: the `skills/` folders, each with a `SKILL.md`.
- **AGENTS.md**: the client-neutral guidance plus a skill index, at the root of this repository.
- **Agent Plugins 1.0**: a root `plugin.json` and `mcp.json`.

| You use | How you get ReelBolt |
|---|---|
| Claude Code, Codex, Cursor, VS Code with Copilot, Google Antigravity, Gemini CLI | Install the plugin (or extension) from this repository; see the client's page |
| Windsurf (Devin Desktop), Zed, Cline, Continue, opencode, Amp, goose, Kiro, GitHub Copilot CLI | Add a few lines of config; see the client's page |
| Claude Desktop | Add a custom connector in the app |

The files the portable clients read (`AGENTS.md`, `plugin.json`, `mcp.json`, `mcp_config.json`,
`gemini-extension.json`, `.antigravity-plugin/`, `.agents/plugins/` and `clients/`) are generated; do
not edit them. They carry ReelBolt Cloud's address, `https://reelbolt.ai/mcp`: to self-host, change
that one line in the file your client reads.

## Install

```bash
# 1. Add this repository as a plugin marketplace.
claude plugin marketplace add ReelBolt/reelbolt-agent-plugin

# 2. Install the plugin. `reelbolt@reelbolt` is <plugin>@<marketplace>.
claude plugin install reelbolt@reelbolt

# 3. Confirm it is installed.
claude plugin list
```

When Claude Code asks for the plugin's one option, `server_url`, enter the address from the table
above — `https://reelbolt.ai/mcp` for ReelBolt Cloud. To install non-interactively in a single
command:

```bash
claude plugin install reelbolt@reelbolt --config server_url=https://reelbolt.ai/mcp
```

Inside a session you can use `/plugin` instead of the shell commands: install `reelbolt@reelbolt`
from the marketplace you just added, then set its option under **Configure options**. To change the
option after installation:

```bash
echo '{"server_url":"https://reelbolt.ai/mcp"}' \
  | claude plugin configure reelbolt@reelbolt --values-stdin
```

Then start a session, or run `/reload-plugins`.

### Signing in

The first time Claude Code calls ReelBolt it:

1. Registers itself with your deployment automatically.
2. Opens your browser at ReelBolt, asking you to sign in if you are not already.
3. Shows a consent screen naming what is being asked for, and who is asking.
4. Stores the credential it is given and uses it from then on.

You approve once, in the browser. Nothing is copied by hand and no value is exported. If the
connection is later revoked, you connect again the same way.

`server_url` is required and deliberately has **no default**: a missing or wrong address fails
visibly rather than leaving the plugin pointing somewhere you did not choose.

### Working in the ReelBolt source repository

If you have a checkout of the ReelBolt source, the same plugin also installs directly from it:

```bash
claude plugin marketplace add ./plugins/reelbolt
claude plugin install reelbolt@reelbolt
```

and you can load it for one session without installing anything:

```bash
claude --plugin-dir ./plugins/reelbolt
```

## What Claude Code can do

Once connected, Claude Code gets the assistant's tools, without the few that only work inside a chat.
Broadly, it can:

- **Look things up** — your projects, a project's files and agents, its workflows, and the steps of
  one workflow.
- **Check on runs** — recent runs, and one run's per-step status, duration, credits and errors.
- **Draft and change workflows** — validate a set of steps, then save the change in one call once you
  agree.
- **Make small edits and copies** — change one setting or rename a step of an existing workflow
  without resending it, copy a workflow into the same or another project, and set up a green-screen
  insert from a clip and the content to show on its screen (no AI model; only processing time is
  charged).
- **Build from a recipe** — list the built-in workflow recipes that fit a goal, check what a project
  has and lacks, price a run before it starts, and create a workflow from a recipe with optional
  patches. A custom graph is the fallback.
- **Start a run and follow it without blocking** — subject to the same hourly limit the dashboard
  assistant has. A run can take its brief from a text file in the project. Claude Code checks a run
  with the plugin's run watcher under its Monitor tool (see below), an immediate status call, or a
  run-resource subscription.
- **Look at results** — get a download link for a render, ask what is on screen in it, save a render
  as a project file, upload a file or import one from a link, and check the credit balance.
- **Read and change the brand design system** — colours, fonts, tagline and product profile as a
  draft, and reject or decide pending changes. Approving a brand change is always done by you, in the
  app.
- **Work with the picture open in the picture editor** — read what it is made of, look at what it
  actually shows, and make changes such as adding text, moving or deleting layers, changing the
  canvas, or running a paid picture tool.
- **Create an edit timeline and stage changes on it** — a blank timeline or one from a run's step
  result; then the spoken lines, shots, quiet gaps and moments in the footage, keeping lines,
  removing items, trimming silence with a policy, adding a title, setting the look, placing a sound
  and leaving a note. Changes are staged for you to accept in the editor; nothing is written to the
  film by Claude Code.
- **Work with voices and sound** — list and add library voices, save pronunciations, place a sound
  on a moment, and use the free sound library. Cloned voices and hosted audio cleanups stay in the
  app.
- **Make objects and clips with avatars** — object avatars from files or a video, variants, imports
  from the workspace library, and a generated clip showing up to three subjects. Making or changing
  a person's avatar stays in the app.
- **Keep and restore project versions, and copy community recipes** — save a restore point, name
  what changed, restore named items, and copy a marketplace recipe into a project.
- **Write the text to post with a finished video** — one version per platform, from the project's
  own text; scheduling and publishing stay in the app.

The footage-sharing permission on a step ("allow the footage to be sent") is yours to give, in the
app. Claude Code cannot grant it and is refused if it tries.

Your Claude Code client asks you before it calls a tool that writes or spends money, and nothing is
written until you confirm. Starting a run, deleting something, and anything that
costs money always come back to you first. The server does not show a confirmation card of its own,
so Claude Code asks you itself before every write, run or paid action.

**Admin tools are off by default.** Nine entries over MCP (thirteen tools in the app) manage the
deployment's own AI provider settings, agent skills and decision calibration, and require
administrator rights. Unless they have been enabled for your account,
the catalog does not include them at all — they cannot be called by accident or by a cleverly worded
request. When they are enabled they are listed, and they still check your own permissions on every
call. Enabling them is a setting on your own account: switch on admin tools for MCP in your user
settings in the ReelBolt web app, then reconnect. Claude Code cannot turn it on for itself.

## What stays in the app

The timeline works end to end over MCP: create, read, stage, accept or reject, undo with the
editor's own edit ops, trim silence with a policy, attach to anchors, pin a screen, render and fetch. A few actions are
deliberately the person's own, in the app:

- **Scheduling or cancelling a social post.** It speaks in your name on a public channel, so it
  needs your own click; Claude Code writes the text and you publish it.
- **Creating, re-attesting, revoking or deleting a person's avatar**, and cloning a voice. Both need
  the person's consent, given only in the app.
- **Live collaboration, team steering, and exporting a timeline to another editing format.**

The skills say which of these applies in each case, in plain words, before you hit it.

## What it costs

ReelBolt records every call Claude Code makes — what was asked for, whether it was allowed, and how
long it took — so usage is visible and unusual activity can be seen. A record is not a charge.

Credits are drawn only where the work itself costs ReelBolt money, exactly as in the dashboard:

- Looking around — projects, files, workflows, run history, a picture's layers — is free.
- Looking at publishing — `ListSocialAccounts`, `ListScheduledPosts`, `GetPostPerformance` — is free
  and read-only. Scheduling or cancelling a post is **not** available here: it speaks in your name on
  a public channel, so it needs your own click on the in-app assistant's card (or the Publishing
  page); Claude Code is refused and should say so.
- **Starting a run** spends credits as the run's steps use paid services.
- **Paid picture tools** and designed graphics spend credits when applied; Claude Code is shown the
  estimated cost when it makes one, so it can tell you before you agree.
- **Estimates** (`EstimateWorkflowRun`), readiness checks and the credit balance are free.
- **AI-generated video clips** are the most expensive item, which is why Claude Code refuses to run
  a workflow containing them until you have chosen whether to reuse the clips from last time (free)
  or generate new ones (paid).

## Tool names, and the `context` argument

`/mcp` lists the server as `plugin:reelbolt:reelbolt`, and its tools are named
`mcp__plugin_reelbolt_reelbolt__<ToolName>` in permission rules and hook matchers.

The tool set is the platform assistant's, not one invented here, and `tools/list` from the server is
the source of truth rather than this README. The names this plugin's skills use:

`ListProjects`, `GetProject`, `ListProjectFiles`, `ListAgents`, `ListStepSchemas`, `GetStepCatalog`,
`ListWorkflows`, `GetWorkflow`, `ListWorkflowTemplates`, `GetWorkflowTemplate`, `GetProjectReadiness`,
`EstimateWorkflowRun`, `CreateFromTemplate`, `ValidateWorkflow`, `SaveWorkflow`, `PatchWorkflow`,
`CloneWorkflow`, `ExecuteWorkflow`, `ListWorkflowExecutions`, `GetWorkflowExecution`,
`GetExecutionStatus`, `GetCreditBalance`, `GetOutput`, `LookAtOutput`, `GetDesignSystem`,
`ListDesignChanges`, `SaveDesignSystem`, `DecideDesignChange`, `ListVideoEvents`,
`DescribeVideoWindow`, `WritePostText`, `SaveOutputAsFile`, `ListProjectVersions`,
`GetProjectChanges`, `SaveProjectVersion`, `RestoreProjectVersion`, `SearchMarketplaceRecipes`,
`GetMarketplaceRecipe`, `CopyMarketplaceRecipe`.

The **timeline** family is published alongside them, 31 tools in all: `CreateEditTimeline`,
`CreateEditTimelineFromRun`, `ReadTimeline`, `DescribeTimelineItem`, `ListTimelineChanges`,
`CheckTimeline`, `ApplyTimelineChanges`, `RejectTimelineChanges`, `ApplyTimelineOps`,
`RenderTimeline`, `GetTimelineRender`, `GetMediaAnalysis`, `ReadProjectTranscript`, `KeepSpans`,
`RemoveSpan`, `PlaceMusic`, `PlaceSound`, `AddTitle`, `AddGraphicAsset`, `PinScreen`,
`ApplySilenceTrim`, `SetLook`, `AddMove`, `FollowSubject`, `AddRamp`, `AddFlash`,
`ApplyRegionEffect`, `ReviseItem`, `RemoveItem`, `AddNote`, and the metered `AskSpecialist`. These
take an optional `editTimelineId` to pick one timeline of the project.

The tool set is the platform's, not one invented here, and `tools/list` from the server is the
source of truth rather than this README. All seventeen timeline staging tools work today; accepting,
rejecting, the editor's own edit ops with undo, silence trim, the analysis reads, anchors, screen
pins and render/fetch are published too. See `skills/edit-timeline/SKILL.md`,
`skills/cut-from-footage/SKILL.md`, `skills/render-and-fetch/SKILL.md`,
`skills/snapping-points/SKILL.md` and `skills/pin-a-screen/SKILL.md`.

Publishing is read-only over MCP: `ListSocialAccounts`, `ListScheduledPosts` and `GetPostPerformance`
(a count that comes back null is "not available", never 0). There is no schedule or cancel tool in the
catalog.

`WaitForExecution` no longer exists; `GetExecutionStatus` answers at once and never waits. The
Propose/Apply names the dashboard assistant uses (`ProposeWorkflow` / `ApplyWorkflow`, and the rest)
are not MCP tools: over MCP each pair is the single name above, and the server runs both halves in
one call.

Project-scoped tools read the project from a single optional `context` object (`projectId`,
`workflowId`, `imageDocumentId`), which the MCP layer sends alongside the tool's own arguments; most
also accept an explicit `projectId` argument. See [`skills/inspect-run/SKILL.md`](./skills/inspect-run/SKILL.md).

## Skills

| Skill | Invoke with | What it does |
|---|---|---|
| `start-here` | `/reelbolt:start-here` | The entry point: project, timeline, run and output explained; your first calls; which skill next |
| `edit-timeline` | `/reelbolt:edit-timeline` | Creates or reads a timeline, stages changes, accepts or rejects the set, and applies the editor's ops with an undo |
| `cut-from-footage` | `/reelbolt:cut-from-footage` | Cuts a recording down from its analysis, with lines, the editor's blade/trim/gap ops and `ApplySilenceTrim` (Remove/Cap/Pad/Mute) |
| `snapping-points` | `/reelbolt:snapping-points` | Reads the analysis anchors and attaches items so a re-cut carries them; unplaced anchors |
| `pin-a-screen` | `/reelbolt:pin-a-screen` | Pins content into a tracked screen, intent only, on a curved, reversed or held clip |
| `render-and-fetch` | `/reelbolt:render-and-fetch` | Renders the revision you read and returns the short-lived film link |
| `captions-and-subtitles` | `/reelbolt:captions-and-subtitles` | Burn-in, sidecar and translated subtitles through the `languages` recipe |
| `voice-and-dubbing` | `/reelbolt:voice-and-dubbing` | Voices, the library, pronunciation, dubbing, redoing one spoken line, and the narration-gap refusals that are our side |
| `music-and-sound` | `/reelbolt:music-and-sound` | The free sound library, placing a sound, music through a recipe, audio cleanup |
| `motion-graphics-and-overlays` | `/reelbolt:motion-graphics-and-overlays` | Titles, overlays, screen inserts, object effects, and the editor-only motion tools |
| `avatars-and-objects` | `/reelbolt:avatars-and-objects` | Objects, not people; the object statement; library import; clips with avatars |
| `pictures` | `/reelbolt:pictures` | The picture and thumbnail editor: layers, canvas, paid AI tools, designed graphics |
| `author-workflow` | `/reelbolt:author-workflow` | Recipe first, then validate → confirm → save in one call; small patches and clones |
| `run-and-watch` | `/reelbolt:run-and-watch` | Starts a run and waits without blocking or polling in a loop |
| `inspect-run` | `/reelbolt:inspect-run` | Reads a project's workflows, one run's status or detail, its outputs and the credit balance; relays the run page's renderer sentence and the narration-gap refusals |
| `outputs-and-publishing` | `/reelbolt:outputs-and-publishing` | Output links, keeping a render, shapes, post text, social reads, versions |
| `design-system` | `/reelbolt:design-system` | Reads the brand design system, saves a draft, decides pending changes |
| `consent-and-budget` | `/reelbolt:consent-and-budget` | Footage-sharing consent, approvals, paid work, credits, limits and sign-in |
| `what-it-costs` | `/reelbolt:what-it-costs` | Free versus paid tools, pricing a run, holds and refunds, the limits |
| `when-something-refuses` | `/reelbolt:when-something-refuses` | The refusal codes an MCP call returns and what to do next |

## Self-hosted deployments

Point `server_url` at your own deployment:

```
https://<your-domain>/mcp
```

The endpoint must be reachable over HTTPS and serve the MCP OAuth discovery documents on the same
origin:

- `/.well-known/oauth-protected-resource`
- `/.well-known/oauth-authorization-server`

A local development instance served on your own machine is `http://localhost/mcp`. Use `https://` for
any deployment reachable across a network: the sign-in credential is sent to this address, and plain
`http://` would carry it in the clear.

This plugin registers the remote HTTPS endpoint only. Running the MCP bridge as a local stdio
process is a separate setup that ships with the ReelBolt server, not with this plugin; the
settings for each client are in `clients/<client>/README.md`, under "Stdio (self-hosted ReelBolt
only)".

## Run watcher

A workflow run takes minutes. The plugin includes a small command, `bin/reelbolt-watch.mjs`, that
Claude Code starts under its Monitor tool. It prints a line each time the run changes and
`finished: ...` when it ends, so Claude Code tells you about progress without polling.

The watcher has its own one-time sign-in, separate from the MCP connection. The first time you
watch a run, Claude Code tells you to run this yourself (in your terminal, or in Claude Code with
the `!` prefix):

```bash
node <plugin folder>/bin/reelbolt-watch.mjs login --server https://reelbolt.ai/mcp
```

Use your own `server_url` if you self-host. Your browser opens and shows a page that names the
workspace; approve it. There is nothing to paste back.

What the credential is:

- It can read the status of runs and nothing else: no tools and no changes. A status answer holds the
  run's progress, the credits charged so far, step labels, any failure message and the ids of its
  outputs.
- It is its own sign-in, which you can revoke, and it is stored in `watch-credentials.json` in
  `$REELBOLT_WATCH_HOME`, else `$XDG_CONFIG_HOME/reelbolt`, else `~/.config/reelbolt` (on Windows
  `%APPDATA%\reelbolt`). On macOS and Linux the folder and file are readable only by you, and the
  watcher refuses a file others can read. Windows relies on your profile folder's own permissions.
- It is only ever sent to the ReelBolt address you signed in to.

To check or revoke it, run `reelbolt-watch.mjs status` or `reelbolt-watch.mjs logout` the same way.
`logout` revokes the sign-in on the server and deletes the file. An access token lasts one hour.

## Security notes

- **No secret is shipped anywhere in this repository.** There is no default or example key or
  token, and no `userConfig` option declares one.
- **Nothing installed on your machine can mint a ReelBolt credential.** A browser sign-in is the
  only way one is created, and it is issued by your deployment. The run watcher's sign-in is
  read-only for run status.
- **In Claude Code there is no fallback for `server_url`.** The plugin never guesses an address, so
  an unset option is a visible failure rather than a silent misdirection. The portable manifests
  for other clients are different: they carry ReelBolt Cloud's address, and you edit that one line
  to self-host.
- **Never give this plugin, or a server you run for it, a platform signing key.** It never asks for
  one, and a signing key is the secret that mints tokens for every account.
- Read-only inspection and anything that writes are separate flows. A write tool such as
  `SaveWorkflow` mints and consumes its confirmation token inside the one server call; the token is
  never sent to Claude Code.

## Troubleshooting

- **Claude Code says it needs to sign in.** Run the connection again; the browser step has to be
  completed by a person. Nothing connects silently.
- **Claude Code cannot see ReelBolt's tools.** Check that `server_url` ends in `/mcp` and that the
  session is signed in, then reconnect the server.
- **Calls are refused with a permissions message.** The tool exists but your account may not use
  it, or admin tools are not enabled for you. Refusals like this are answers, not crashes — they
  say what to do next.
- **The watcher says `not signed in`.** Run the `login` command from the Run watcher section once,
  then ask Claude Code to watch again.
- **The watcher says `sign-in expired`.** Run `login` again. Sign-ins expire if unused for a long
  time or after `logout`.
- **The watcher says `sign-in unusable`.** The saved file is damaged or readable by others. Run
  `logout`, then `login`.
- **`node` is not found, or is older than 22.** Install Node.js 22 or later. Until then Claude
  Code checks runs with `GetExecutionStatus`, waiting `retryAfterSeconds` between looks.
- **A change is refused because of footage sharing.** The permission to send footage to an outside
  service is given by you in the app, on the step. Switch it on there, then ask again.
- **A brand change is not approved.** Approving a design change over MCP is always refused; use the
  Design system page or the dashboard assistant's card. Rejecting works from Claude Code.
- **A run is refused for credits.** The message says how many more credits are needed. Add credits
  or choose a cheaper recipe; Claude Code can price a run first with `EstimateWorkflowRun`.
- **A run is refused because of too many runs.** The dashboard assistant and Claude Code share an
  hourly limit per person per project. The message says how many you used and how long to wait.
- **The connection stopped after ReelBolt restarted.** Claude Code reconnects by itself; if it does
  not, reconnect the server.

## Where this comes from

This repository is the **published mirror** of ReelBolt's Claude Code plugin. The authoritative copy
lives in ReelBolt's source repository at `plugins/reelbolt/`; changes are made there and published
here. See [`PUBLISHING.md`](./PUBLISHING.md). The mirror repository is still named for Claude;
renaming it is a separate step that has not been done. Please do not send changes to this repository
directly — open an issue instead.

## License

MIT. See [`LICENSE`](./LICENSE).
