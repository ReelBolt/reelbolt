# AI features in the local desktop editor

Status: design. Covers every editor feature that needs an AI provider when the editor runs on the local engine (`reelbolt-engine serve --ui`). Transcription with the customer's own key is already built (see `docs/local-engine.md`, "Transcription with your own key"); this document generalises it.

## Two ways to get a capability

For each capability the customer chooses one way, per capability, in the runner app (Settings > AI):

1. **Own key.** The engine calls the provider directly with the customer's key. The customer pays the provider. No credits.
2. **ReelBolt cloud.** The runner is signed in to a ReelBolt account. The engine asks the cloud to run the operation. Credits are held, the provider runs on the hosted side, the result comes back, and the hold is settled. The customer's plan and credit balance decide what is allowed.

Nothing falls back from one way to the other, and nothing falls back to "not configured" silently. A missing key, a missing sign-in, a plan that lacks the feature and a credit shortfall are each a named refusal with a plain message.

## Rules that apply to every capability

- **Estimate first.** No paid call starts before an estimate was shown and accepted. Own key: a provider-cost estimate from the price book, shown as an approximate provider charge (never credits). Cloud: the hosted estimate in credits, with the balance. Free local work shows no cost.
- **Consent.** Own key: one consent per project and capability, naming the provider host, bound to that host (as transcription does). Cloud: one consent per project and capability naming ReelBolt cloud as the destination. Material leaves the PC only after consent.
- **Spend cap per action** (own key only; cloud uses the plan and `maxSpendCredits`-style caps already hosted): the customer sets a maximum for one action; an estimate above it is refused with a named message.
- **Keys** live only in the OS credential store, reach the engine on its stdin, and never appear in files, logs, telemetry, responses or the environment.
- **No live provider call in tests.** Fakes and fixtures only.
- **Capability gate.** The engine reports one feature id per capability group (below) with `available`, a `mode` (`key`, `cloud`) and a named `reason` when unavailable. The editor hides or explains a feature from that answer and never calls a route the engine reports as unavailable.

## Cloud link

The runner pairs with the account by the existing device pairing flow (`POST /api/v1/runners/pair/start` and `/poll`, Ed25519 device identity in the OS credential store). The engine does not hold the device key.

- The runner exposes a local broker to its engine child only: a loopback URL and a one-time token handed over on the engine's stdin. The broker signs each request as the device (`X-ReelBolt-Device` headers, `docs/runner-protocol.md`) and forwards it to the hosted device cloud API. The device key never reaches the engine process.
- New hosted controller `DeviceCloudController` under `/api/v1/device/cloud`, authenticated by the existing `DeviceRequestAuthenticator`, acting as the pairing user with the same membership and edit checks as folder sync. It exposes: `GET account` (plan, credit balance, feature flags), `POST {capability}/estimate`, `POST {capability}/start`, `GET jobs/{id}` and `POST jobs/{id}/cancel`, `GET jobs/{id}/result` (streams the produced media). It reuses `INonWorkflowChargeService` (estimate, hold, settle, release), `IModelPriceService` and the existing provider services; the platform's own provider keys never leave the server.
- Source media a cloud operation needs (an image to edit, audio to clean) is uploaded by the broker to a short-lived staging object through a device-authenticated presigned upload, referenced by the job, and deleted when the job ends. Text-only operations (speech, text-to-video, image generation) upload nothing.
- No new payment surface: credits are bought in the web dashboard as today. A shortfall answers with the named `INSUFFICIENT_CREDITS` message and a pointer to the dashboard.

## Capability table

Group ids are the proposed new feature ids in `GET /api/v1/local/capabilities` (the seven existing ids stay).

| Group id | What it covers (editor entry point) | Key providers (own key) | Cloud route | Estimate | Consent text names | Build order |
|---|---|---|---|---|---|---|
| `transcription` | Analyse tab Transcript, subtitles, text-based editing | OpenAI-compatible speech-to-text (built); later fal ElevenLabs STT, Fish Audio | `POST /device/cloud/transcription/*` (audio staged, `AsrAudioSeconds`) | provider cost by audio seconds / credits | provider host / ReelBolt cloud | built (#2135-#2137), cloud in stage 2 |
| `voice` | Voice-over: type or paste text, choose a voice, add the audio to the project; voice library browse | OpenAI-compatible `/audio/speech` (OpenAI, local Kokoro), Fish Audio | `speech/*` (`SpeechSynthesis`) | by characters | provider host / ReelBolt cloud | stage 1 |
| `video-generation` | Generate a clip from a prompt (text-to-video; first/last frame later); subject and avatar clips follow | MiniMax, Higgsfield, self-hosted ComfyUI (no cost, own server), fal talking head | `video/*` (`VideoGeneration`, async job with polling) | by seconds and resolution | provider host / ReelBolt cloud | stage 1 |
| `image-generation` | Picture editor: generate, instruct (edit by words) | fal image models, OpenAI-compatible images | `image/*` (`ImageGeneration`, `ImageEdit`) | by image or megapixel | provider host / ReelBolt cloud | stage 2 |
| `image-editing` | Picture editor: erase, fill, expand, replace background, relight, upscale, remove background, subject cutouts | fal (`Segmentation`, `ImageErase`, `ImageFill`, `ImageExpand`, `ImageBackgroundReplace`, `ImageRelight`, `ImageUpscale`) | `image/*` with staged source picture | by megapixel | provider host / ReelBolt cloud | stage 2 |
| `audio-generation` | Music and sound effects from a prompt | fal (`MusicGeneration`, `SoundEffectGeneration`) | `audio/*` | by second | provider host / ReelBolt cloud | stage 3 |
| `audio-cleanup` | Clean audio: hum, wind, hiss, echo, basic voice (local, free, already needs no provider); isolate voice and remove music (provider) | local targets: none; hosted targets: fal `AudioIsolation` | `cleanup/*` for hosted targets only | local free; hosted by audio minute | provider host / ReelBolt cloud (hosted targets only) | stage 3 |
| `video-enhance` | Denoise, motion blur and local upscale (local, free); hosted upscale, interpolate, extend | hosted ops: fal `VideoUpscale`, `FrameInterpolation`, `VideoOutpaint` | `enhance/*` for hosted ops | local free; hosted by second | provider host / ReelBolt cloud | stage 3 |
| `ai-helpers` | Proposals (recut, graphics, grade, sound effects, review), the Analyse-driven helpers | chat and vision models: OpenAI-compatible, Anthropic, Gemini, DeepSeek | `proposals/*` (chat, billed per call) | by tokens with a floor | provider host / ReelBolt cloud | stage 3 |
| `avatars`, `object-effects`, `objects`, `anchors` | Existing ids; avatars and subject clips need person consent and media egress rules | as above (video, image) | as above | as above | per feature | after stage 3, each decided on its own |
| `billing` | Account balance, plan, buy credits | none | `GET /device/cloud/account`; buying credits stays in the web dashboard | none | none | stage 1 (read-only balance) |

Free local work stays free and keeps working with no key and no sign-in: local audio cleanup targets, local video enhance ops, silence/shots/motion/events/beats analysis.

## Local engine surface

- A provider-neutral operation layer in `Engine.Local.Bridge`: an `IAiOperation` per capability with `EstimateAsync`, `StartAsync`, `PollAsync` and `ResultAsync`, one implementation that calls provider clients from `ReelBolt.Shared.Inference` (own key) and one that calls the runner broker (cloud). The editor never knows which one ran.
- Local routes mirror the hosted ones the editor already calls (for example `…/image-documents/{doc}/operations`, `…/subject-clips`, `…/media/{ref}/cleanup`) so the web editor needs only the capability answer, not new code paths, wherever the hosted contract fits. Where it does not (voice-over), a small local route is added and documented in `docs/design/local-editor-contract.md`.
- Per-capability configuration is passed on stdin as one JSON document (providers, models, endpoints and keys); the engine validates endpoint rules (https or loopback, internal addresses refused at connect time) exactly as for transcription.
- Consent and caps are stored per project in the local store, bound to the provider host or to ReelBolt cloud.

## Build order and PR plan

Each item is its own PR (Security and QA verdicts each), stacked on the held transcription PRs.

1. Cloud link: hosted `DeviceCloudController` (account, estimate skeleton), runner pairing UI and broker, engine broker client, capability `mode`. Read-only balance in the editor.
2. `voice` (own key and cloud) and `video-generation` (own key and cloud), with the shared operation layer and estimate/consent/cap UI.
3. `image-generation` and `image-editing`.
4. `audio-generation`, `audio-cleanup` hosted targets, `video-enhance` hosted ops, `ai-helpers`.
5. Transcription through the cloud, then avatars and the remaining ids one at a time.

## Open points

- Whether voice-over has a hosted editor route to mirror; the web audit in PR 2 decides the local route.
- Provider terms for voice cloning and the voice library through a customer's own key; cloning stays out until reviewed.
- The hosted staging upload for source media needs its own retention and size limits, set in the cloud-link PR.
