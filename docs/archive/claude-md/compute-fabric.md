# Compute fabric

Moved verbatim from `CLAUDE.md`. Index: [README.md](README.md).

**Compute fabric: opt-in, default `Local`.** `Compute:Mode` defaults to `Local` and is absent from shipped engine `appsettings.json`; `ComputeTargetSelector` answers `Local` before any DB or gateway read. `Compute:Mode=Fabric` enables it, with `Compute:InternalToken`/`RUNNER_INTERNAL_TOKEN` shared with the gateway. Targets: `Local`/`CloudPool`/`OrgRunner`.

- `RunnerOnly` with no runner: step fails `NO_RUNNER_ONLINE`; never falls back to cloud billing.
- Gateway unreachable or `503 internal_api_disabled`: `ComputeFabricUnavailableException`; step stays local except under `RunnerOnly`; never fails a step.
- `IMediaWorkspaceFactory` is the only place an executor obtains a workspace. Runner output reaches `projects/{p}/outputFiles/...` only through `IOutputVerifier`.
- `runner_sessions` partial `UNIQUE(execution_id) WHERE closed_at IS NULL`: one session lease per execution; then `RUNNER_SESSION_BUSY`.
- **CloudPool enrolment:** the pool waker (off by default, [`docs/pool-waker.md`](../../pool-waker.md)) enrols on-demand nodes through the gateway; with `Compute:LocalWhenPoolEmpty` (default `true`) a `CloudPool` decision with no pool worker online runs `Local` on the engine host, and `RunnerOnly` still fails `NO_RUNNER_ONLINE`. `TrackObjects` stays local (`RunnerEligible: false`). `runner_jobs.priority` never written.
- Pool go-live (`docs/pool-waker-go-live.md`): `Compute:CloudPoolJobTypes` (comma list, empty = all), `Compute:OrgRunnersEnabled` (false = pool-only), `Compute:RequirePublicStorageForPool` (default true: no pool job unless `MinIO:PublicEndpoint` is public https) narrow `Fabric`; the waker is the `pool-waker` control-box compose service (mTLS to the gateway) behind profile `poolwaker` (token via `HCLOUD_TOKEN_FILE`, gateway key `RUNNER_POOL_TOKEN_KEY`). Nodes join the private network in their own subnet (`HCLOUD_NETWORK` + `HCLOUD_NETWORK_SUBNET`), dial the `pool-edge` nginx (`/v1/connect` only), and `infra/scripts/pool-isolation.sh` (chain `RB-POOL-ISOLATION`, both boxes) must be applied before any node exists; see the runbook in the go-live doc.
- `x-max-priority` on `workflow-execution` is a queue argument; drain and delete the old queue, or set `WORKFLOW_QUEUE_MAX_PRIORITY=0`. See [`docs/compute-fabric.md`](../../compute-fabric.md) and [`docs/runner-protocol.md`](../../runner-protocol.md).
