# Editing style, project voice and project avatar endpoints

Moved verbatim from `CLAUDE.md`. Index: [README.md](README.md).

### Editing Style Endpoints (Inference API)

See [`docs/editing-styles.md`](../../editing-styles.md). A run carries ONE style (`styleId`, `stylePresetKey` or inline `style`), `outputFormat` (`Original`/`Vertical`/`Square`/`Landscape`/`Portrait`, or `9:16`/`1:1`/`16:9`/`4:5`) and optional `outputResolution` (`Auto`/`720p`/`1080p`/`2160p`, short side; above plan `MaxOutputHeight` → `402 PLAN_NOT_ENTITLED` feature `resolution`, before any credit check). Style notes are sanitized and quoted, never privileged. Owner-scoped.

| Method | Path | Auth | Description |
|--------|------|------|-------------|
| `GET` | `/api/v1/styles/presets` | Authenticated | Built-in presets |
| `GET`/`POST` | `/api/v1/styles` | Owner | List (`?projectId=`) / create |
| `GET`/`PUT`/`DELETE` | `/api/v1/styles/{id}` | Owner | Read / replace / delete (past runs keep snapshot) |

### Project Voice Endpoints (Inference API)

Owner-scoped. `ProjectVoice.IsSelectable(now)` is the single rule: consent attested, not revoked, within retention; `Library` always. See [`docs/voiceover.md`](../../voiceover.md).

| Method | Path | Description |
|--------|------|-------------|
| `GET` | `/api/v1/projects/{projectId}/voices[/{id}]` | List with `selectable`/`unselectableReason` / one |
| `GET` | `…/voices/library?q=&language=&page=` | Browse the resolved SpeechSynthesis provider's public library (Fish only; View; cached 10 min; else `404 voice_library_not_supported`; no preview audio proxied) |
| `POST` | `…/voices` | Register `Library` voice by vendor id (no consent) |
| `POST` | `…/voices/clone` | Clone via `IVoiceCloningClient` (Fish only; else `400 cloning_not_supported`). `consentStatement` must equal `RequiredConsentStatement` verbatim; `consentSubjectName` required; refs ≤20, ≤50 MiB; `retentionDays` 1..730 |
| `POST` | `…/voices/{id}/revoke-consent` | Unselectable from now; attestation kept |
| `DELETE` | `…/voices/{id}` | Deletes vendor model, refs and row; reports each outcome |

`ProjectVoiceRetentionService` sweeps every 6 h. Web: **Voices** tab (`ProjectVoicesTab`).

### Project Avatar Endpoints (Inference API)

Project-scoped like voices (`ProjectAvatarsController`, in `ReviewedProjectRouteControllers`; another org or project = `404`). **Every route is `404` while neither `Avatars:Enabled` (people, env `AVATARS_ENABLED`) nor `Avatars:Objects:Enabled` (objects, env `AVATAR_OBJECTS_ENABLED`) is on** (both default false); a row of a kind whose switch is off is absent (delete still works); the web hides the Avatars tab then. Plan features `avatars` (`avatarsAllowed`, Pro and up) and `avatar_objects` (`avatarObjectsAllowed`, Creator and up; both off on Trial; `402 PLAN_NOT_ENTITLED` on create). See [`docs/avatars.md`](../../avatars.md), design [`docs/design/avatars.md`](../../design/avatars.md).

| Method | Path (under `/api/v1/projects/{projectId}`) | Access | Description |
|--------|------|--------|-------------|
| `GET` | `/avatars/requirements` | View | Statement (en, it) + version, limits, MIME types, roles, bases, labels, `entitled`, moderation/CSAM flags; `kinds`, object statement/roles/limits, `personCheck`, `mediaConsent`, `library` |
| `GET` | `/avatars[/{id}]` | View | List / one, with `selectable`/`unselectableReason`, references (`state` ok/missing/changed/held) |
| `POST` | `/avatars` | Edit, verified email, plan | Create: statement, locale, subject name, basis `Self`/`WrittenPermission`, adult, references `[{projectFileId, role}]`, `retentionDays` 1..730 (365); `subjectKind: "Object"` takes name, description, the object statement, 1..8 pictures (`Front`/`Angle`/`Detail`) + 0..3 videos (`Motion`), Vision person check (`400 object_reference_shows_person`, `503 OBJECT_PERSON_CHECK_UNAVAILABLE`, skipped without Vision), 20 per kind; `variantOfAvatarId`/`variantLabel`/`variantDescription` = a variant (≤10 per original) |
| `PATCH` | `/avatars/{id}` | Edit | Name, description, voice link, disclosure label (`MetadataOnly` needs `disclosesOtherwise`) |
| `PUT` | `/avatars/{id}/references` | Edit | Re-attestation: full list + statement again; retention restarts |
| `POST` | `/avatars/{id}/revoke-consent` | Edit | Idempotent; unselectable at once |
| `DELETE` | `/avatars/{id}` | Delete | Vendor assets, reference files, consent document, stills (phase 3), row; per-outcome report (`stills {deleted, failed}`) |
| `GET` | `/avatars/{id}/usage` | View | Runs/takes from the ledger `avatar_id`, editor pictures using a reference, `picturesGenerated` |
| `GET`/`PUT`/`DELETE` | `/avatars/media-consent` | View/Edit/Edit | Project consent to send avatar and object media from the editors and the assistant (`projects.subject_media_consent_at`); UI only, no tool; workflow steps keep their own switch |
| `POST` | `/avatars/{id}/variants[/estimate]` | Edit | Objects only: the picture model changes the original's pictures (+ `includeVideos`) → `202 {jobId}`; `409 CONSENT_REQUIRED`/`VARIANT_PROVIDER_MISSING`/`VARIANT_MODEL_UNSUPPORTED` |
| `POST` | `/avatars/extract-object` | Edit | An object pulled out of a video (≤6 moments, segmentation only with the media permission, else whole frames) → `202 {jobId}` |
| `GET`, `POST` | `/avatars/builds[/{jobId}]`, `…/{jobId}/cancel` | View / Edit | `avatar_build_jobs` (`variant`/`extraction`), hidden kind `AvatarBuild` |
| `POST` | `/avatars/import` | Edit, verified email | `{libraryItemId}` → `201` linked import (files copied; `PATCH` voice only, `PUT references`/`revoke-consent` `409 AVATAR_FROM_LIBRARY`) |
| `POST` | `/subject-clips/estimate`, `/subject-clips` | Edit (start: verified email) | A clip with 1..3 avatars and objects (one person at most) outside any workflow (`ISubjectClipService`, shared with `GenerateSubjectClip`): estimate writes nothing (`unavailableCode` for consent, model, still, `AVATAR_GENERATION_DISABLED`); start → `202 {executionId}`, one hidden `SubjectClip` (9) run, `MaxSpendCredits` = the estimate, takes registered as project files. `409 CONSENT_REQUIRED`/`AVATAR_NOT_SUPPORTED_BY_MODEL` (+ `sibling`)/`AVATAR_GENERATION_DISABLED` (a person while `Avatars:Generation` is `Off`, or `PlatformAdminOnly` and the caller is no platform admin; the API reads the engine's key), `402`, `429` |
| `GET`, `POST` | `/subject-clips/{executionId}`, `…/{executionId}/cancel` | View / Edit | `{state, outputFileIds, failureCode, subjects[{name, kind}]}` / stop (`409 SUBJECT_CLIP_ALREADY_FINISHED`) |

- Statements in `ReelBolt.Shared/Avatars` (never edited in place; a change is a new version): person `avatar-consent-2026-12` (current, covers videos AND pictures; `2026-11` rows keep video and get `409 AVATAR_CONSENT_NO_PICTURES` in a picture until re-attested), object `avatar-object-2026-11`, workspace `avatar-consent-workspace-2026-11` / `avatar-object-workspace-2026-11`. The first person statement, `avatar-consent-2026-11`, compared ordinally to the locale's text (else `400 consent_statement_required` with both). en: "I confirm that I am the person shown and heard in these files, or that I have that person's written permission; that the person is 18 or older; that they have given informed consent to their face, body and voice being used to generate AI videos in this project, and to these files being sent for that purpose to the AI providers this project uses; that I will keep a record of that consent; and that I will revoke or delete this avatar if they withdraw it." it: "Confermo di essere la persona che si vede e si sente in questi file, oppure di avere il permesso scritto di quella persona; che la persona ha almeno 18 anni; che ha dato il proprio consenso informato all'uso del suo volto, del suo corpo e della sua voce per generare video con l'intelligenza artificiale in questo progetto, e all'invio di questi file, a tale scopo, ai provider di intelligenza artificiale usati da questo progetto; che conserverò una prova di tale consenso; e che revocherò o eliminerò questo avatar se la persona ritira il consenso."
- Minors refused (`subject_must_be_adult`); a public figure only with basis `Self` (`public_figure_requires_self`). Attach checks fail closed (`AvatarReferenceChecks`: own unquarantined files only, no connected-source files, kinds/roles/counts/sizes, `409 AVATAR_REFERENCE_PENDING`/`_MODERATION_ERROR`/`_UNSCANNED`, `PROJECT_CONTENT_QUARANTINED`).
- A referenced file cannot be deleted, replaced or rewritten by a user path: `409 FILE_IN_USE_BY_AVATAR {message, avatarId, avatarName, fileId, avatars}` (`AvatarFileUse`); background paths keep the file.
- `ProjectAvatarRetentionService`: every 6 h, at most 200 avatars per sweep, deletes past `retention_until` or revoked more than 30 days ago; 7-day `avatar_retention` warning (per-user switch `avatarRetention`, default on; [`docs/notifications.md`](../../notifications.md)); `project_avatar_events` purged after 3 years; staging switch `ProjectAvatars:RetentionSweepEnabled`.
- Web: **Avatars** tab next to Voices (`components/avatars/`, `?tab=avatars`), three-step create (statement fetched, never typed), re-attest, revoke, delete report, usage; reference files badged "Avatar: <name>" in Files. People / Objects switch, variant chips, "Being made" builds, the media consent row and one shared consent dialog.
- Workspace avatar library: `/api/v1/avatar-library` (`AvatarLibraryController`, org-scoped; list/preview any member, publish/rename/reconfirm/revoke/delete Owner or Admin in the app; 100 items per kind, 50 imports per item); storage `organizations/{org}/avatar-library/…`; web Settings > Avatar library (`/app/settings/avatar-library`). Variants in the library (migration `AddAvatarLibraryVariants`): one level, ≤10 per item (`409 LIBRARY_VARIANT_LIMIT_REACHED`/`LIBRARY_VARIANT_LABEL_TAKEN`); a published project variant becomes a variant of its original's item, an imported variant item regroups under the project's import of its original.
- Picture editor: `generate`/`instruct` take `subjectIds` (≤3, one person), see [`docs/editor.md`](../../editor.md). Timeline editor: the media pool's **Avatars** tab and "Generate clip" (`SubjectsPanel`/`SubjectClipDialog`) use the `/subject-clips` routes. Not built: [`docs/avatars.md`](../../avatars.md) "Avatar objects: not built yet".
