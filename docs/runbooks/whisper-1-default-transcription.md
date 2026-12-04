# Runbook: whisper-1 as the default Transcription model

Adds the `whisper-1` model with the Transcription capability under the existing platform OpenAI provider
(`api.openai.com`, kind `OpenAICompatible`) and makes it the default. Needs a platform admin token. Replace `<base>`,
`<token>` and the ids; never paste a key into a command or a log.

1. Find the provider and any existing model:
   `GET <base>/api/v1/inference-providers` with `Authorization: Bearer <token>`. Note the OpenAI provider `id`
   (`<providerId>`). If a `whisper-1` model already exists under it, skip step 2 and use its id.
2. Add the model:
   `POST <base>/api/v1/inference-providers/<providerId>/models`
   `{"modelCode":"whisper-1","displayName":"Whisper","isEnabled":true}` -> note `id` (`<modelId>`).
3. Add the capability, as the default:
   `POST <base>/api/v1/inference-providers/<providerId>/models/<modelId>/capabilities`
   `{"capability":"Transcription","isDefault":true,"isEnabled":true}` -> note `id` (`<capId>`). A new platform capability is
   pre-priced from the price book (`AsrAudioSeconds`, 0.006 USD per minute for `OpenAICompatible` / `whisper-1`).
4. If another Transcription capability (Fish) was the default, confirm it is no longer: step 3 should have moved it. If not,
   `PUT .../capabilities/<otherCapId>` with `{"isDefault":false}` for it.
5. Test the capability: `POST .../models/<modelId>/capabilities/<capId>/test`. It must report ok. That test is a plain ping and does
   not show word timings, so also run the word check in the verification below before relying on it.

Verify afterwards:
- `GET <base>/api/v1/inference-providers`: exactly one Transcription capability has `isDefault: true`, and it is `whisper-1`;
  its price list shows an active `AsrAudioSeconds` price.
- Word check: run one short analysis of a speech clip with word timestamps on (the default, `wordTimestamps: true`) and confirm the
  artifact's `words` is not empty. A ping alone proves only that the key and model answer.
- Run one short analysis of a speech clip. The analysis artifact's `provenance.transcriptionProvider` names the OpenAI
  provider, `words` is not empty, and the usage rows carry `AsrAudioSeconds` at the `whisper-1` price.
- Roll back by setting the previous capability `isDefault: true` (`PUT`) and the new one `isDefault: false`.
