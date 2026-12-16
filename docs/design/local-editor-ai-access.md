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

## Addendum: phase 2 capabilities

Every item below reuses the voice and video machinery unchanged: one capability id in `AiConfig`, one `IAiOperation` per mode (own key in `OwnKeyAi.cs`, cloud in `CloudAi.cs`), per-project and per-capability consent (`AiAccess`), estimate before start with `acceptedEstimate`, the spend cap, named refusals, in-memory job state, result in `<project>/AI/`, one runner settings section ("Voice and video" grows the new rows), one hosted DeviceCloud kind (`Services/DeviceCloud`), EN and IT guide pages, fake keys that read as fake, and no live provider call in any test.

| Feature | Engine and web need | Own key route | Cloud route | Size |
|---|---|---|---|---|
| Image generation (text to picture) | capability `image`; `OwnKeyImageOperation`; image kind in `AiJobs` (`.png` or `.jpg` by content, size cap); web: "Image" in the create menu, same dialog with prompt, size, count | OpenAI-compatible `/images/generations`; fal text-to-image | DeviceCloud `image/estimate` and `image/start`, hosted `IImageClient` with the platform provider and price book | L |
| AI picture edit of an existing picture | same capability, `mode: edit` with `sourceFileId`; engine reads the project file and sends bytes (no presigned URL locally); web: "Edit with AI" on a picture in the pool, instruction field | OpenAI-compatible `/images/edits`; fal edit endpoint | same cloud kind; the runner broker sends the source inside the signed request body (decoded cap 3,096,576 bytes, because the device body cap is 4 MiB and the base64 body must fit) and the hosted job stages it, never a public URL | M, on top of generation |
| Music and sound effects | capability `audio`; kinds music and sfx; result an audio file in `AI/` | fal audio endpoints (own fal key) | DeviceCloud `audio` kind, plan feature `audio_generation` | M |
| Audio cleanup (hosted ops) | local ops already run offline; add the hosted isolate and remove-music ops as capability `cleanup` over an existing clip; source consent text names the vendor | fal audio isolation | DeviceCloud `cleanup` kind, plan feature `audio_cleanup` | M |
| Video enhance (upscale, interpolate) | capability `enhance` over an existing clip; result a new file | fal upscale and interpolation | DeviceCloud `enhance` kind, plan feature `video_enhance` | M |
| Transcription through the cloud | engine `Transcription` gains a cloud mode next to the own key; same consent | existing (merged) | DeviceCloud `transcribe` kind, billed per audio second | S to M |
| AI helpers panel | `ai-helpers` feature on; chat or vision call per proposal, so provider kind chat; proposals and change sets routes in the local engine; panel in the local editor | OpenAI-compatible chat, Anthropic | DeviceCloud `assistant` kind, billed per call with a hold | XL, last |

Build order and why:

1. Image generation then picture edit (one capability, two modes): nothing local exists for pictures, so this is the first new surface and sets the pattern for the file-in, file-out kinds.
2. Music and sound effects: file-out only, no source upload.
3. Audio cleanup and video enhance: reuse the source-upload path built for picture edit.
4. Cloud transcription: small, reuses the consent and estimate of the own-key transcription.
5. AI helpers panel: depends on provider chat plumbing and has the largest surface.

Scope note for step 1: the local editor gets generation and edit as project files, not the layered picture document of the hosted editor (layers, mattes, erase, fill, expand, relight, replace background, remove background). Those operations stay `not_available_locally` with their named refusal until a later step, and the capability table says so.

Image estimate notes: OpenAI image models have no price-book entry, so an own-key estimate for them is "price not available" and the job never starts; fal and cloud estimates come from the price book per output megapixel.

Image rules settled in review:

- Result types: a result is stored under its sniffed type (`.png`, `.jpg`, `.webp` and the other common picture types); a paid result is never discarded for its format.
- Edit sources: PNG, JPEG and WebP; WebP is converted on the PC before it leaves, to JPEG, or to PNG if it has transparency. Cloud edit sources are capped at 3,096,576 bytes after conversion (the request body must fit the 4 MiB device limit once encoded); own-key edit sources at 12 MiB.
- Unpriced own-key models (every OpenAI image model) never start: estimate and start both answer `ai_price_unavailable`, also when no estimate was accepted.
- A picture edit asks for a per-use confirmation naming the destination, and the price is shown only after it.
- Cloud charge: the hold is sized from the model's documented output (or the source for edits); the customer is never charged above the credits accepted at start.
- Moderation: the hosted routes screen the prompt and a sample of the source; the local engine has no moderation of its own, so own-key edits go to the customer's own vendor unscreened.
