# ReelBolt

ReelBolt generates promo videos with [Remotion](https://www.remotion.dev/) through agentic workflows. You upload source code, footage, audio or documents to a project, run a workflow, and agents analyse the material, plan scenes, write and render a video.

ReelBolt is available in two ways:

| | Hosted | Self-hosted |
|---|---|---|
| Where | [reelbolt.ai](https://reelbolt.ai) | Your own machine or server, from this repository |
| Cost | Paid plans | The software is free to run; you pay your own infrastructure and model-provider bills |
| Operations | Managed for you | You run, update and back up the stack |

The source code is open source under the [AGPL-3.0](#licence). Hosting it as a service for others has conditions, so read that section first.

## What is in the repository

- Projects with file upload, folders, automatic text summaries and optional semantic search over text files.
- Workflows made of agent steps, with a starter "promo video from your code" workflow and templates for other jobs.
- Video editing steps built on ffmpeg, plus a timeline editor.
- Configurable model providers, set up by an administrator at runtime.
- Multi-user workspaces with an admin bootstrap account.

See [`docs/user-guide`](docs/user-guide/index.md) for what each of these does from a user's point of view.

## Architecture

```text
nginx :80 -> Go API (auth) | Web dashboard | Inference API -> RabbitMQ -> Workflow Engine -> PostgreSQL | model providers
```

| Directory | Component |
|---|---|
| `api/` | Go REST API: users and JWTs |
| `inference/` | .NET 10 Inference API and Workflow Engine |
| `web/` | Next.js dashboard, served at `/app` |
| `site/` | Next.js marketing site, served at `/` |
| `sandbox/` | Remotion template and render sandbox |
| `docs/user-guide/` | User documentation, published by `docs-site/` |

[`docs/architecture.md`](docs/architecture.md) goes deeper.

## Requirements

- Docker with Docker Compose v2.
- Enough free memory and disk for the full stack, which builds several images and includes local speech and embedding services. The compose file defines what runs; check it before you start on a small machine.
- API keys for the model providers you want to use. These are configured after first login, not required to start the stack.

## Install the command line, the local engine and the runner

The first public release ships the command line for macOS, Linux and Windows; the local engine for Linux (`linux-x64`, `linux-arm64`, `linux-musl-x64`) and Windows x64 (`win-x64`); and the desktop runner for Linux and Windows x64. The Windows runner package also holds the local engine and the local editor. The Windows downloads are unsigned. There is no macOS runner or engine.

The `engine/v*` and `runner/v*` releases do not exist until they are published, so those lists are empty until then. The existing `cli/v0.6.0` and `runner-v0.6.0` releases carry only the older signature and no cosign bundle, so the installers cannot verify them. Install the next version (for example `cli/v0.6.1`); until it exists, the installers cannot verify a download.

Each program has its own tag family on the [public releases](https://github.com/ReelBolt/reelbolt/releases), so there is no single "latest": open the list you need and take the newest entry.

| Program | Tag | List |
|---|---|---|
| `reelbolt`, the command line | `cli/vX.Y.Z` | [cli releases](https://github.com/ReelBolt/reelbolt/releases?q=cli%2Fv) |
| `reelbolt-engine`, the local engine | `engine/vX.Y.Z` | [engine releases](https://github.com/ReelBolt/reelbolt/releases?q=engine%2Fv) |
| ReelBolt Runner, the desktop app | `runner/vX.Y.Z` | [runner releases](https://github.com/ReelBolt/reelbolt/releases?q=runner%2Fv) |

Install the command line with one line (Linux), or in PowerShell (Windows):

```sh
curl -fsSL https://reelbolt.ai/install.sh | sh
```

```powershell
irm https://reelbolt.ai/install.ps1 | iex
```

To work locally, download `reelbolt-engine` and the runner, start the engine with `reelbolt-engine serve --root ~/ReelBolt --ui <editor-folder>` and open the local editor it serves, or use **Open editor** in the runner's tray menu on Linux or Windows x64 (Windows needs the Microsoft Edge WebView2 runtime). The steps, the requirements (the runner bundles `ffmpeg`; renders in the runner need Docker or Podman) and what stays on your machine are in [Run the local engine, the runner and the local editor](docs/user-guide/local-editor.md).

### Verify a download

Each release has a `SHA256SUMS` list and `SHA256SUMS.sigstore.bundle`, a Sigstore signature made by this repository's public build. Put them next to your files and run:

Replace `X.Y.Z` with the version number of the release you downloaded.

```sh
IDENTITY_CLI='https://github.com/ReelBolt/reelbolt/.github/workflows/cli-release.yml@refs/tags/cli/vX.Y.Z'
IDENTITY_ENGINE='https://github.com/ReelBolt/reelbolt/.github/workflows/engine-release.yml@refs/tags/engine/vX.Y.Z'
IDENTITY_RUNNER='https://github.com/ReelBolt/reelbolt/.github/workflows/runner-github-release.yml@refs/tags/runner/vX.Y.Z'
cosign verify-blob \
  --bundle SHA256SUMS.sigstore.bundle \
  --certificate-identity "$IDENTITY_CLI" \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  --certificate-github-workflow-repository ReelBolt/reelbolt \
  --certificate-github-workflow-trigger push \
  SHA256SUMS
sha256sum -c --ignore-missing SHA256SUMS
```

Use `$IDENTITY_CLI` for the command line, `$IDENTITY_ENGINE` for the engine and `$IDENTITY_RUNNER` for the runner.

The Windows programs are **not code-signed**. Windows SmartScreen warns when you run one ("Windows protected your PC"); the checks above are how you confirm the file is the one that was published.

## Quickstart (Docker Compose)

```bash
git clone https://github.com/ReelBolt/reelbolt.git reelbolt
cd reelbolt
cp .env.example .env
cp garage/garage.toml.example garage/garage.toml
```

Edit `.env` and set these values:

- `JWT_SIGNING_KEY`, `SANDBOX_API_TOKEN` and `IMPORT_WORKER_TOKEN`: required, each at least 32 characters. Generate each with `openssl rand -hex 32`. Compose will not start while any of them is empty.
- `MINIO_SECRET_KEY`: the object store rejects values under 16 characters. Generate one with `openssl rand -hex 20`.
- `POSTGRES_PASSWORD`, `RABBITMQ_PASSWORD` and `MINIO_ACCESS_KEY`: the defaults in `.env.example` are placeholders. Change them for anything that is not a throwaway local machine.

In `garage/garage.toml`, replace the `CHANGE_ME` placeholders: `rpc_secret` takes `openssl rand -hex 32`, `admin_token` and `metrics_token` take any long random string. The [self-hosting guide](docs/user-guide/self-hosting.md) has a copy-paste block for all of this, plus first sign-in, hardening and what is optional.

If port 80 or 443 is taken, set `APP_PORT` and `HTTPS_PORT` in `.env`. Plan for about 8 GB of free RAM; the first build takes 10 to 20 minutes.

Then start the stack:

```bash
docker compose up --build -d
```

To run the signed release images instead of building from source, see [Self-hosting from release images](docs/self-hosting-release-images.md).

Open <http://localhost> (the port is `APP_PORT`, default 80). Sign in with `ADMIN_EMAIL` (default `admin@reelbolt.local`). If `ADMIN_PASSWORD` is empty, a random password is printed once to the `go-api` logs on first boot, and you must change it at first login:

```bash
docker compose logs go-api
```

Useful commands:

```bash
docker compose logs -f <service>   # follow one service
docker compose down                # stop the stack
docker compose down -v             # stop and delete all data
```

Public signup is off by default (`SIGNUP_ENABLED=false`); the admin creates users. After signing in, configure a model provider as an administrator: see [inference providers](docs/user-guide/admin/inference-providers.md).

## Run it locally

ReelBolt can also run on your own computer, in two ways.

**A paired desktop runner** executes the media work of your hosted runs — video renders, compiles and analysis extraction — on a Windows or Linux machine you own. Work done there uses no ReelBolt credits; the AI steps, transcription and billing stay on the hosted service. Install it from [reelbolt.ai/runner](https://reelbolt.ai/runner), pair it with the short code it shows, and choose where media work runs in **Workspace → Settings → Where your work runs**.

**The local engine** (`reelbolt-engine`) is a self-contained binary that keeps a project and file index on your computer. A project is a folder; your media stays where it is and is never copied. It indexes footage in the background, stores edit timelines in a local SQLite database, renders them with the same renderer as the hosted product, and exposes the timeline tools over MCP. The `reelbolt` command line can target it instead of the hosted service.

What you need:

- `reelbolt`, the command line: `curl -fsSL https://reelbolt.ai/install.sh | sh` on Linux or macOS (`install.ps1` on Windows). See [the CLI guide](docs/user-guide/cli/install.md).
- `reelbolt-engine`, on your `PATH`. Download it from the [engine releases](https://github.com/ReelBolt/reelbolt/releases?q=engine%2Fv) (tag `engine/vX.Y.Z`), or build it from `inference/` with the .NET 10 SDK: `dotnet publish src/ReelBolt.Engine.Host -c Release -r linux-x64 --self-contained` (use `linux-arm64` for Arm).
- `ffmpeg` and `ffprobe` on your `PATH`, and the DejaVu Sans font at its usual Linux path for captions and titles.
- On Windows (x64 only), the runner package already holds the engine, the editor, `ffmpeg` and `ffprobe`. See [the Windows notes](docs/user-guide/local-editor.md#windows).
- A folder for the engine, for example `~/ReelBolt`.

Start the engine and point the CLI at it:

```bash
reelbolt target add local --kind local --root ~/ReelBolt
reelbolt target use local
reelbolt engine start

reelbolt projects list
reelbolt engine status
reelbolt engine logs --lines 100
```

Or run the engine directly:

```bash
reelbolt-engine serve --root ~/ReelBolt     # loopback HTTP; prints a handshake line
reelbolt-engine mcp --root ~/ReelBolt       # the timeline tools over stdio
```

`serve` listens on `127.0.0.1` only, and the CLI starts it on demand with a fresh per-run token. The local engine serves projects, files, footage analysis, timelines and their renders. Agent workflows, model calls, the assistant and billing are not served locally: on a local target the CLI stops with `NOT_AVAILABLE_LOCALLY` (exit 6) and the engine answers `404 not_available_locally`. Use a paired runner when you want a hosted run's media work on your own machine.

The full guide — install and pairing, MCP client setup, where files land and every limit — is [Run ReelBolt on your own machine](docs/user-guide/local-engine.md).

## Configuration

`.env.example` documents every variable. For admin tasks, see `docs/user-guide/admin/`: [providers](docs/user-guide/admin/inference-providers.md), [users](docs/user-guide/admin/users.md), [semantic search](docs/user-guide/admin/semantic-search.md). If something fails, see [troubleshooting](docs/user-guide/troubleshooting.md).

## Licence

ReelBolt is free software under the [GNU Affero General Public License, version 3](https://www.gnu.org/licenses/agpl-3.0.html) (AGPL-3.0). The full text is in the `LICENSE` file of the public repository. You can use, study, change and share it, including for commercial work. If you run a modified version for other people over a network, the AGPL requires you to offer them your modified source.

A **commercial licence** is available if the AGPL does not fit, for example to embed ReelBolt in a closed-source product. Contact **legal@reelbolt.ai**; see [COMMERCIAL.md](COMMERCIAL.md).

Contributions are accepted under a [Contributor License Agreement](CLA.md) that allows the dual licensing above; [CONTRIBUTING.md](CONTRIBUTING.md) explains how signing works. ReelBolt™ is a trademark of Tommaso Celano. The name and logo are not covered by the software licence, AGPL or commercial; see [TRADEMARK.md](TRADEMARK.md).

Copyright (c) 2026 Tommaso Celano.

The AGPL covers ReelBolt's own code. Remotion and the other third-party software below have their own licences.

## Remotion licence

ReelBolt renders its videos with [Remotion](https://www.remotion.dev/). Remotion is source-available software under its own licence; it is not open source, and ReelBolt's licence does not cover it.

- Remotion's Free License covers individuals, for-profit organisations of up to three people (three included), non-profits, and anyone evaluating it. An organisation of more than three people (four or more) needs a Company License. Remotion's "Remotion for Automators" option applies only to Company License users.
- If you run ReelBolt yourself, **you** are the Remotion licensee for that installation. Check which tier applies to your organisation at <https://www.remotion.dev/docs/license> before you run ReelBolt commercially. The hosted service runs under its own Remotion licence; that does not extend to your installation.
- The sandbox container images include Remotion's compositor (an FFmpeg built with GPL options and the non-free libfdk-aac), unmodified, from Remotion's own npm package, version 4.0.547. It is under the Remotion License, not ReelBolt's; see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) and [GPL-SOURCE-OFFER.md](GPL-SOURCE-OFFER.md). Running these images needs your own Remotion licence unless the Free License covers you.
- ReelBolt does not let anyone upload their own Remotion project to be rendered. Remotion's terms prohibit running a service that does.
- Code that ReelBolt's agents write is Remotion code. If you download it or share it, it is subject to Remotion's licence too, and anyone who receives it must check which tier applies to them. Remotion code you export or download must carry a "built with Remotion" notice that links to <https://www.remotion.dev/docs/license>. The notice is about the code, not about the videos it renders.

> Remotion confirmed to the project owner that this use is covered by its free licence. Remotion's team has also confirmed that redistributing its compositor in the container images is fine. Both confirmations were given to the project owner directly; they are not published Remotion documents, and the second concerns Remotion's own licence only, not the GPL or libfdk-aac components. The compositor contains a non-free codec (libfdk-aac); see [GPL-SOURCE-OFFER.md](GPL-SOURCE-OFFER.md).

## Third-party software

ReelBolt includes and uses third-party software, fonts and models under their own licences. Attributions and licence texts are in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

## Contributing, security and community

- [CONTRIBUTING.md](CONTRIBUTING.md): development setup and pull request flow.
- [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md): how we expect people to behave.
- [SECURITY.md](SECURITY.md): report vulnerabilities privately.
- [SUPPORT.md](SUPPORT.md): where to ask for help.
