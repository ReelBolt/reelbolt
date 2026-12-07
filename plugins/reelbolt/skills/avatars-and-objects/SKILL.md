---
name: avatars-and-objects
description: Make and use avatars and object avatars in ReelBolt over MCP - what an agent may create (objects, never a person), the object statement, importing from the library, making a clip with avatars, and the consent rules. Use when asked for an avatar, a talking clip, a product or vehicle avatar, or a clip with a person or object in a scene.
---

# Avatars and objects

An **avatar** is a consented likeness of a person or an **object** (a product, a vehicle, a
building). Over MCP an agent may work with both kinds, but **may create only objects**. A person's
avatar is made, attested and revoked by the person in the app.

Your client shows each tool name with its own prefix; this skill uses the bare `<ToolName>`.

## Read first

- `ListProjectAvatars` (`projectId`): people and objects, with `kind`, whether it covers pictures,
  variants, builds in progress, recent clips, and whether the project has media consent.
- `ListAvatarLibrary` (`projectId`): the workspace's avatar library; a variant is listed under its
  original's name.

Use names, never ids, in what you say. The tools take names for variants, imports and clips.

## What an agent may do

| Tool | Makes | Cost |
|---|---|---|
| `CreateObjectAvatar` | an object from pictures and short videos of the project, named by path | free |
| `ExtractObjectFromVideo` | an object pulled out of a project video, in the background | free with whole frames; paid when an object-finding model cuts it out |
| `CreateAvatarVariant` | a variant of an **object**, from other files (free) or by the picture model changing its pictures (paid) | free or paid |
| `ImportLibraryAvatar` | brings a workspace library item into the project as a linked import | free |
| `GenerateSubjectClip` | a generated clip showing 1–3 avatars or objects (at most one person) | paid |

You **cannot** create, re-attest, revoke or delete a person's avatar; delete an object or a library
item; or save to the workspace library. There is no tool for those. Send the person to the Avatars
tab or the library settings.

## The object statement

`CreateObjectAvatar`, `ExtractObjectFromVideo` and `CreateAvatarVariant` need the user's object
statement:

1. Call the tool with the object's name and files (or video) and **no** `statement`.
2. The tool answers with the statement text to show and the `locale` it needs.
3. Show it to the user. If they accept it, call again with `statement` **verbatim** as they read it
   and `locale` set to the language it was shown in.
4. Never paraphrase, edit or invent the statement. It is the evidence of the user's acceptance.

Every picture of an object is checked for people first. A picture that shows a person is refused
(`object_reference_shows_person`). The check is mandatory: a project with no Vision service is
refused `409 VISION_PROVIDER_REQUIRED`, never skipped. Images and videos come from the project by
path, not from the user's computer: upload them first with `BeginUpload`/`CompleteUpload`.

## Make a clip with avatars

1. `ListProjectAvatars`; choose names. At most three subjects, at most one a person.
2. `GenerateSubjectClip` (`subjects` names, `prompt`, optional `model`, `durationSeconds`, `ratio`,
   `resolution`, `takes`, `speech`, `subjectMode`). It returns an `executionId` and does not wait.
3. Watch it with `run-and-watch`; each take is added to the project's files as a video.
4. To show the subjects in a still picture, use `RunPictureTool` `generate` with `subjects`; see
   `pictures`.

A person in a clip needs the avatar generation switch on for the workspace. When it is off for the
caller, the API refuses `AVATAR_GENERATION_DISABLED`; say so and offer an object or a still picture.
An object needs only the objects switch.

## Consent

- A person's avatar carries the person's consent, given in the app. Nothing an agent does can grant,
  renew or revoke it.
- Sending an avatar's pictures or videos to a service is a separate permission. The project records
  it once in the Avatars tab. For one call, `allowMediaEgress: true` on `GenerateSubjectClip`,
  `ExtractObjectFromVideo`, `CreateAvatarVariant` and `RunPictureTool` counts **only** while the
  user has let connected tools send media: Settings > Security > "Media and connected tools (MCP)".
  The flag never records the project's agreement. If neither the project's consent nor that
  per-call grant applies, the call is refused; relay the message and send them to the editor or
  that setting.
- Workflow steps that use an avatar keep their own `allowSourceMediaEgress` switch; the assistant
  never turns it on.

## Cost and plans

Objects and imports are free. A generated clip is paid per take and per model; over MCP there is no
pre-spend estimate (the proposal half is collapsed). `GenerateSubjectClip` starts the run and its
answer reports `credits` after it starts; the hold applies. Tell the user it will spend and that the
app shows the estimate before the same clip. Extracting an object with a model is paid; whole frames
are free. A variant by the picture model is paid; a variant from files is free. Avatar features
depend on the plan: avatars of people need a higher plan than objects; a refusal is
`PLAN_NOT_ENTITLED` with the feature named.

## What is not available over MCP yet

Making, re-attesting, revoking or deleting a person's avatar; deleting an object; saving to the
workspace library; editing an avatar's saved statement. Those stay in the app.
