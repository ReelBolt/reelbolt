---
title: "All operations"
sidebar_position: 1
description: "Every operation of the ReelBolt API by name, method, path and scope, with links to the generated reference pages."
---

# All operations

This page is generated from the published API description (164 operations). Do not edit it by hand.

Each row links to the operation on its resource page. The same names are the command names of the `reelbolt` command-line tool.

## Agents

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`agents.list`](./agents.md#agentslist) | `GET /agents` | `workflows.read` |

## Avatar library

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`avatarLibrary.list`](./avatar-library.md#avatarlibrarylist) | `GET /projects/{projectId}/avatar-library` | `projects.read` |

## Current key

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`me.get`](./me.md#meget) | `GET /me` |  |

## Files

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`files.content`](./files.md#filescontent) | `GET /projects/{projectId}/files/{fileId}/content` | `files.read` |
| [`files.delete`](./files.md#filesdelete) | `DELETE /projects/{projectId}/files/{fileId}` | `files.write` |
| [`files.downloadLink.get`](./files.md#filesdownloadlinkget) | `GET /projects/{projectId}/files/{fileId}/download-link` | `files.read` |
| [`files.edit`](./files.md#filesedit) | `PATCH /projects/{projectId}/files/{fileId}/content` | `files.write` |
| [`files.get`](./files.md#filesget) | `GET /projects/{projectId}/files/{fileId}` | `files.read` |
| [`files.import`](./files.md#filesimport) | `POST /projects/{projectId}/files/import` | `files.write` |
| [`files.insert`](./files.md#filesinsert) | `POST /projects/{projectId}/files/{fileId}/lines` | `files.write` |
| [`files.lines`](./files.md#fileslines) | `GET /projects/{projectId}/files/{fileId}/lines` | `files.read` |
| [`files.list`](./files.md#fileslist) | `GET /projects/{projectId}/files` | `files.read` |
| [`files.outline`](./files.md#filesoutline) | `GET /projects/{projectId}/files/{fileId}/outline` | `files.read` |
| [`files.pictureUsage`](./files.md#filespictureusage) | `GET /projects/{projectId}/files/{fileId}/picture-usage` | `projects.read` |
| [`files.replace`](./files.md#filesreplace) | `PUT /projects/{projectId}/files/{fileId}/content` | `files.write` |
| [`files.upload.begin`](./files.md#filesuploadbegin) | `POST /projects/{projectId}/files/uploads` | `files.write` |
| [`files.upload.complete`](./files.md#filesuploadcomplete) | `POST /projects/{projectId}/files/uploads/{uploadId}/complete` | `files.write` |
| [`files.write`](./files.md#fileswrite) | `POST /projects/{projectId}/files/text` | `files.write` |

## Marketplace

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`marketplace.recipes.get`](./marketplace.md#marketplacerecipesget) | `GET /marketplace/recipes/{recipeId}` | `workflows.read` |
| [`marketplace.recipes.list`](./marketplace.md#marketplacerecipeslist) | `GET /marketplace/recipes` | `workflows.read` |

## Media

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`media.analysis.get`](./media.md#mediaanalysisget) | `GET /projects/{projectId}/media/{mediaRef}/analysis/{kind}` | `files.read` |
| [`media.beats`](./media.md#mediabeats) | `GET /projects/{projectId}/media/{mediaRef}/beats` | `files.read` |
| [`media.events.list`](./media.md#mediaeventslist) | `GET /projects/{projectId}/media/video-events` | `files.read` |
| [`media.events.window`](./media.md#mediaeventswindow) | `POST /projects/{projectId}/media/video-events/window` | `files.read` |
| [`media.transcript.get`](./media.md#mediatranscriptget) | `GET /projects/{projectId}/media/{mediaRef}/transcript` | `files.read` |

## Outputs

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`outputs.link.create`](./outputs.md#outputslinkcreate) | `POST /projects/{projectId}/outputs/{stepResultId}/link` | `outputs.read` |

## Pictures

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`pictureDocuments.canvas.update`](./picture-documents.md#picturedocumentscanvasupdate) | `PATCH /projects/{projectId}/picture-documents/{documentId}` | `projects.write` |
| [`pictureDocuments.check`](./picture-documents.md#picturedocumentscheck) | `GET /projects/{projectId}/picture-documents/{documentId}/check` | `projects.read` |
| [`pictureDocuments.create`](./picture-documents.md#picturedocumentscreate) | `POST /projects/{projectId}/picture-documents` | `projects.write` |
| [`pictureDocuments.delete`](./picture-documents.md#picturedocumentsdelete) | `DELETE /projects/{projectId}/picture-documents/{documentId}` | `projects.write` |
| [`pictureDocuments.duplicate`](./picture-documents.md#picturedocumentsduplicate) | `POST /projects/{projectId}/picture-documents/{documentId}/duplicate` | `projects.write` |
| [`pictureDocuments.exports.create`](./picture-documents.md#picturedocumentsexportscreate) | `POST /projects/{projectId}/picture-documents/{documentId}/exports` | `projects.write` |
| [`pictureDocuments.exports.list`](./picture-documents.md#picturedocumentsexportslist) | `GET /projects/{projectId}/picture-documents/{documentId}/exports` | `projects.read` |
| [`pictureDocuments.get`](./picture-documents.md#picturedocumentsget) | `GET /projects/{projectId}/picture-documents/{documentId}` | `projects.read` |
| [`pictureDocuments.graphics.create`](./picture-documents.md#picturedocumentsgraphicscreate) | `POST /projects/{projectId}/picture-documents/{documentId}/graphics` | `runs.execute` |
| [`pictureDocuments.graphics.get`](./picture-documents.md#picturedocumentsgraphicsget) | `GET /projects/{projectId}/picture-documents/{documentId}/graphics/{graphicId}` | `projects.read` |
| [`pictureDocuments.graphics.quote`](./picture-documents.md#picturedocumentsgraphicsquote) | `POST /projects/{projectId}/picture-documents/{documentId}/graphics/quote` | `runs.execute` |
| [`pictureDocuments.layers.addFromFile`](./picture-documents.md#picturedocumentslayersaddfromfile) | `POST /projects/{projectId}/picture-documents/{documentId}/layers/from-file` | `projects.write` |
| [`pictureDocuments.layers.addText`](./picture-documents.md#picturedocumentslayersaddtext) | `POST /projects/{projectId}/picture-documents/{documentId}/layers/text` | `projects.write` |
| [`pictureDocuments.layers.delete`](./picture-documents.md#picturedocumentslayersdelete) | `DELETE /projects/{projectId}/picture-documents/{documentId}/layers/{layerId}` | `projects.write` |
| [`pictureDocuments.layers.deleteMany`](./picture-documents.md#picturedocumentslayersdeletemany) | `POST /projects/{projectId}/picture-documents/{documentId}/layers/delete` | `projects.write` |
| [`pictureDocuments.layers.edit`](./picture-documents.md#picturedocumentslayersedit) | `PATCH /projects/{projectId}/picture-documents/{documentId}/layers/{layerId}` | `projects.write` |
| [`pictureDocuments.layers.image`](./picture-documents.md#picturedocumentslayersimage) | `GET /projects/{projectId}/picture-documents/{documentId}/layers/{layerId}/image` | `projects.read` |
| [`pictureDocuments.layers.matte.delete`](./picture-documents.md#picturedocumentslayersmattedelete) | `DELETE /projects/{projectId}/picture-documents/{documentId}/layers/{layerId}/matte` | `projects.write` |
| [`pictureDocuments.layers.matte.set`](./picture-documents.md#picturedocumentslayersmatteset) | `PUT /projects/{projectId}/picture-documents/{documentId}/layers/{layerId}/matte` | `projects.write` |
| [`pictureDocuments.list`](./picture-documents.md#picturedocumentslist) | `GET /projects/{projectId}/picture-documents` | `projects.read` |
| [`pictureDocuments.look`](./picture-documents.md#picturedocumentslook) | `POST /projects/{projectId}/picture-documents/{documentId}/look` | `runs.execute` |
| [`pictureDocuments.operations.quote`](./picture-documents.md#picturedocumentsoperationsquote) | `POST /projects/{projectId}/picture-documents/{documentId}/operations/quote` | `runs.execute` |
| [`pictureDocuments.operations.run`](./picture-documents.md#picturedocumentsoperationsrun) | `POST /projects/{projectId}/picture-documents/{documentId}/operations` | `runs.execute` |
| [`pictureDocuments.ops.apply`](./picture-documents.md#picturedocumentsopsapply) | `POST /projects/{projectId}/picture-documents/{documentId}/ops` | `projects.write` |
| [`pictureDocuments.subjects.cutOut`](./picture-documents.md#picturedocumentssubjectscutout) | `POST /projects/{projectId}/picture-documents/{documentId}/subjects` | `runs.execute` |
| [`pictureDocuments.subjects.quote`](./picture-documents.md#picturedocumentssubjectsquote) | `POST /projects/{projectId}/picture-documents/{documentId}/subjects/quote` | `runs.execute` |
| [`pictureDocuments.tools`](./picture-documents.md#picturedocumentstools) | `GET /projects/{projectId}/picture-documents/{documentId}/tools` | `projects.read` |

## Project folders

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`projectFolders.create`](./project-folders.md#projectfolderscreate) | `POST /project-folders` | `projects.write` |
| [`projectFolders.list`](./project-folders.md#projectfolderslist) | `GET /project-folders` | `projects.read` |

## Project tags

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`projectTags.create`](./project-tags.md#projecttagscreate) | `POST /project-tags` | `projects.write` |
| [`projectTags.list`](./project-tags.md#projecttagslist) | `GET /project-tags` | `projects.read` |

## Projects

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`projects.avatars.createObject`](./projects.md#projectsavatarscreateobject) | `POST /projects/{projectId}/avatars/objects` | `projects.write` |
| [`projects.avatars.extractObject`](./projects.md#projectsavatarsextractobject) | `POST /projects/{projectId}/avatars/extract-object` | `runs.execute` |
| [`projects.avatars.extractObject.estimate`](./projects.md#projectsavatarsextractobjectestimate) | `POST /projects/{projectId}/avatars/extract-object/estimate` | `runs.execute` |
| [`projects.avatars.import`](./projects.md#projectsavatarsimport) | `POST /projects/{projectId}/avatars/import` | `projects.write` |
| [`projects.avatars.list`](./projects.md#projectsavatarslist) | `GET /projects/{projectId}/avatars` | `projects.read` |
| [`projects.avatars.variants.create`](./projects.md#projectsavatarsvariantscreate) | `POST /projects/{projectId}/avatars/{avatarId}/variants` | `runs.execute` |
| [`projects.avatars.variants.estimate`](./projects.md#projectsavatarsvariantsestimate) | `POST /projects/{projectId}/avatars/{avatarId}/variants/estimate` | `runs.execute` |
| [`projects.changes.get`](./projects.md#projectschangesget) | `GET /projects/{projectId}/versions/{fromVersion}/changes` | `projects.read` |
| [`projects.create`](./projects.md#projectscreate) | `POST /projects` | `projects.write` |
| [`projects.delete`](./projects.md#projectsdelete) | `DELETE /projects/{projectId}` | `projects.write` |
| [`projects.designSystem.changes.decide`](./projects.md#projectsdesignsystemchangesdecide) | `POST /projects/{projectId}/design-system/changes/{changeId}/decision` | `projects.write` |
| [`projects.designSystem.changes.list`](./projects.md#projectsdesignsystemchangeslist) | `GET /projects/{projectId}/design-system/changes` | `projects.read` |
| [`projects.designSystem.get`](./projects.md#projectsdesignsystemget) | `GET /projects/{projectId}/design-system` | `projects.read` |
| [`projects.designSystem.save`](./projects.md#projectsdesignsystemsave) | `POST /projects/{projectId}/design-system/drafts` | `projects.write` |
| [`projects.get`](./projects.md#projectsget) | `GET /projects/{projectId}` | `projects.read` |
| [`projects.list`](./projects.md#projectslist) | `GET /projects` | `projects.read` |
| [`projects.marketplaceCopies.create`](./projects.md#projectsmarketplacecopiescreate) | `POST /projects/{projectId}/marketplace-copies` | `workflows.write` |
| [`projects.media.cleanup`](./projects.md#projectsmediacleanup) | `POST /projects/{projectId}/media/{mediaRef}/audio-cleanup` | `runs.execute` |
| [`projects.media.cleanup.estimate`](./projects.md#projectsmediacleanupestimate) | `POST /projects/{projectId}/media/{mediaRef}/audio-cleanup/estimate` | `runs.execute` |
| [`projects.media.enhance`](./projects.md#projectsmediaenhance) | `POST /projects/{projectId}/media/{mediaRef}/video-enhance` | `runs.execute` |
| [`projects.media.enhance.estimate`](./projects.md#projectsmediaenhanceestimate) | `POST /projects/{projectId}/media/{mediaRef}/video-enhance/estimate` | `runs.execute` |
| [`projects.organization.set`](./projects.md#projectsorganizationset) | `PUT /projects/{projectId}/organization` | `projects.write` |
| [`projects.postText.estimate`](./projects.md#projectsposttextestimate) | `POST /projects/{projectId}/post-text/estimate` | `runs.read` |
| [`projects.postText.write`](./projects.md#projectsposttextwrite) | `POST /projects/{projectId}/post-text` | `runs.execute` |
| [`projects.pronunciations.save`](./projects.md#projectspronunciationssave) | `PUT /projects/{projectId}/pronunciations/{term}` | `projects.write` |
| [`projects.readiness`](./projects.md#projectsreadiness) | `GET /projects/{projectId}/readiness` | `projects.read` |
| [`projects.soundEffects.add`](./projects.md#projectssoundeffectsadd) | `POST /projects/{projectId}/sound-effects` | `files.write` |
| [`projects.subjectClips.create`](./projects.md#projectssubjectclipscreate) | `POST /projects/{projectId}/subject-clips` | `runs.execute` |
| [`projects.subjectClips.estimate`](./projects.md#projectssubjectclipsestimate) | `POST /projects/{projectId}/subject-clips/estimate` | `runs.execute` |
| [`projects.subjectClips.get`](./projects.md#projectssubjectclipsget) | `GET /projects/{projectId}/subject-clips/{executionId}` | `runs.read` |
| [`projects.update`](./projects.md#projectsupdate) | `PATCH /projects/{projectId}` | `projects.write` |
| [`projects.versions.create`](./projects.md#projectsversionscreate) | `POST /projects/{projectId}/versions` | `projects.write` |
| [`projects.versions.list`](./projects.md#projectsversionslist) | `GET /projects/{projectId}/versions` | `projects.read` |
| [`projects.versions.restore`](./projects.md#projectsversionsrestore) | `POST /projects/{projectId}/versions/{versionNumber}/restore` | `projects.write` |
| [`projects.voices.addLibrary`](./projects.md#projectsvoicesaddlibrary) | `POST /projects/{projectId}/voices` | `projects.write` |
| [`projects.voices.list`](./projects.md#projectsvoiceslist) | `GET /projects/{projectId}/voices` | `projects.read` |

## Run requests

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`runRequests.cancel`](./run-requests.md#runrequestscancel) | `POST /projects/{projectId}/run-requests/{requestId}/cancel` | `runs.execute` |
| [`runRequests.get`](./run-requests.md#runrequestsget) | `GET /projects/{projectId}/run-requests/{requestId}` | `runs.read` |
| [`runRequests.list`](./run-requests.md#runrequestslist) | `GET /projects/{projectId}/run-requests` | `runs.read` |

## Runs

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`runs.changeOptions`](./runs.md#runschangeoptions) | `GET /projects/{projectId}/runs/{runId}/change-capabilities` | `runs.read` |
| [`runs.changeRequests.create`](./runs.md#runschangerequestscreate) | `POST /projects/{projectId}/runs/{runId}/change-requests` | `runs.execute` |
| [`runs.changeRequests.estimate`](./runs.md#runschangerequestsestimate) | `POST /projects/{projectId}/runs/{runId}/change-requests/estimate` | `runs.read` |
| [`runs.changeRequests.list`](./runs.md#runschangerequestslist) | `GET /projects/{projectId}/runs/{runId}/change-requests` | `runs.read` |
| [`runs.create`](./runs.md#runscreate) | `POST /projects/{projectId}/workflows/{workflowId}/runs` | `runs.execute` |
| [`runs.get`](./runs.md#runsget) | `GET /projects/{projectId}/runs/{runId}` | `runs.read` |
| [`runs.list`](./runs.md#runslist) | `GET /projects/{projectId}/runs` | `runs.read` |
| [`runs.outputs`](./runs.md#runsoutputs) | `GET /projects/{projectId}/runs/{runId}/outputs` | `outputs.read` |
| [`runs.resume`](./runs.md#runsresume) | `POST /projects/{projectId}/runs/{runId}/resume` | `runs.execute` |
| [`runs.retry`](./runs.md#runsretry) | `POST /projects/{projectId}/runs/{runId}/retry` | `runs.execute` |
| [`runs.revisions.create`](./runs.md#runsrevisionscreate) | `POST /projects/{projectId}/runs/{runId}/revisions` | `runs.execute` |
| [`runs.revisions.estimate`](./runs.md#runsrevisionsestimate) | `POST /projects/{projectId}/runs/{runId}/revisions/estimate` | `runs.read` |
| [`runs.revisions.list`](./runs.md#runsrevisionslist) | `GET /projects/{projectId}/runs/{runId}/revisions` | `runs.read` |
| [`runs.stop`](./runs.md#runsstop) | `POST /projects/{projectId}/runs/{runId}/stop` | `runs.execute` |

## Sign-in tokens

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`oauth.deviceCode.create`](./oauth.md#oauthdevicecodecreate) | `POST /oauth/device/code` |  |
| [`oauth.revoke`](./oauth.md#oauthrevoke) | `POST /oauth/revoke` |  |
| [`oauth.token.create`](./oauth.md#oauthtokencreate) | `POST /oauth/token` |  |

## Social accounts

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`socialAccounts.list`](./social-accounts.md#socialaccountslist) | `GET /social-accounts` | `social.read` |

## Social posts

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`socialPosts.list`](./social-posts.md#socialpostslist) | `GET /social-posts` | `social.read` |
| [`socialPosts.performance`](./social-posts.md#socialpostsperformance) | `GET /social-posts/performance` | `social.read` |

## Sound effects

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`soundEffects.search`](./sound-effects.md#soundeffectssearch) | `GET /sound-effects` | `files.read` |

## Step catalog

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`catalog.stepSchemas`](./catalog.md#catalogstepschemas) | `GET /step-schemas` | `workflows.read` |
| [`catalog.steps`](./catalog.md#catalogsteps) | `GET /step-catalog` | `workflows.read` |

## Styles

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`styles.list`](./styles.md#styleslist) | `GET /styles` | `projects.read` |
| [`styles.save`](./styles.md#stylessave) | `POST /styles` | `projects.write` |

## Templates

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`templates.get`](./templates.md#templatesget) | `GET /templates/{templateKey}` | `workflows.read` |
| [`templates.list`](./templates.md#templateslist) | `GET /templates` | `workflows.read` |

## Timelines

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`timelines.changes.apply`](./timelines.md#timelineschangesapply) | `POST /projects/{projectId}/timelines/{timelineId}/changes/apply` | `timelines.write` |
| [`timelines.changes.list`](./timelines.md#timelineschangeslist) | `GET /projects/{projectId}/timelines/{timelineId}/changes` | `timelines.read` |
| [`timelines.changes.reject`](./timelines.md#timelineschangesreject) | `POST /projects/{projectId}/timelines/{timelineId}/changes/reject` | `timelines.write` |
| [`timelines.check`](./timelines.md#timelinescheck) | `POST /projects/{projectId}/timelines/{timelineId}/check` | `timelines.read` |
| [`timelines.create`](./timelines.md#timelinescreate) | `POST /projects/{projectId}/timelines` | `timelines.write` |
| [`timelines.createFromRun`](./timelines.md#timelinescreatefromrun) | `POST /projects/{projectId}/timelines/from-run` | `timelines.write` |
| [`timelines.follow`](./timelines.md#timelinesfollow) | `POST /projects/{projectId}/timelines/{timelineId}/follow` | `timelines.write` |
| [`timelines.get`](./timelines.md#timelinesget) | `GET /projects/{projectId}/timelines/{timelineId}` | `timelines.read` |
| [`timelines.items.get`](./timelines.md#timelinesitemsget) | `GET /projects/{projectId}/timelines/{timelineId}/items/{itemId}` | `timelines.read` |
| [`timelines.objectEffects.create`](./timelines.md#timelinesobjecteffectscreate) | `POST /projects/{projectId}/timelines/{timelineId}/object-effects` | `runs.execute` |
| [`timelines.objectEffects.estimate`](./timelines.md#timelinesobjecteffectsestimate) | `POST /projects/{projectId}/timelines/{timelineId}/object-effects/estimate` | `runs.execute` |
| [`timelines.ops.apply`](./timelines.md#timelinesopsapply) | `POST /projects/{projectId}/timelines/{timelineId}/ops` | `timelines.write` |
| [`timelines.pins.create`](./timelines.md#timelinespinscreate) | `POST /projects/{projectId}/timelines/{timelineId}/pins` | `timelines.write` |
| [`timelines.proposals.create`](./timelines.md#timelinesproposalscreate) | `POST /projects/{projectId}/timelines/{timelineId}/proposals` | `timelines.write` |
| [`timelines.regionEffects.create`](./timelines.md#timelinesregioneffectscreate) | `POST /projects/{projectId}/timelines/{timelineId}/region-effects` | `timelines.write` |
| [`timelines.render`](./timelines.md#timelinesrender) | `POST /projects/{projectId}/timelines/{timelineId}/render` | `timelines.write` |
| [`timelines.renders.get`](./timelines.md#timelinesrendersget) | `GET /projects/{projectId}/timelines/{timelineId}/renders/{executionId}` | `timelines.read` |
| [`timelines.renders.outputLink.create`](./timelines.md#timelinesrendersoutputlinkcreate) | `POST /projects/{projectId}/timelines/{timelineId}/renders/{executionId}/output/link` | `timelines.read` |
| [`timelines.silenceTrim.create`](./timelines.md#timelinessilencetrimcreate) | `POST /projects/{projectId}/timelines/{timelineId}/silence-trim` | `timelines.write` |
| [`timelines.update`](./timelines.md#timelinesupdate) | `PATCH /projects/{projectId}/timelines/{timelineId}` | `timelines.write` |

## Usage

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`usage.get`](./usage.md#usageget) | `GET /usage` | `usage.read` |

## Voices

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`voices.library.search`](./voices.md#voiceslibrarysearch) | `GET /projects/{projectId}/voices/library` | `projects.read` |

## Webhooks

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`webhooks.create`](./webhooks.md#webhookscreate) | `POST /webhooks` | `webhooks.manage` |
| [`webhooks.delete`](./webhooks.md#webhooksdelete) | `DELETE /webhooks/{id}` | `webhooks.manage` |
| [`webhooks.deliveries.list`](./webhooks.md#webhooksdeliverieslist) | `GET /webhooks/{id}/deliveries` | `webhooks.manage` |
| [`webhooks.deliveries.redeliver`](./webhooks.md#webhooksdeliveriesredeliver) | `POST /webhooks/{id}/deliveries/{deliveryId}/redeliver` | `webhooks.manage` |
| [`webhooks.get`](./webhooks.md#webhooksget) | `GET /webhooks/{id}` | `webhooks.manage` |
| [`webhooks.list`](./webhooks.md#webhookslist) | `GET /webhooks` | `webhooks.manage` |
| [`webhooks.rotateSecret`](./webhooks.md#webhooksrotatesecret) | `POST /webhooks/{id}/rotate-secret` | `webhooks.manage` |
| [`webhooks.test`](./webhooks.md#webhookstest) | `POST /webhooks/{id}/test` | `webhooks.manage` |
| [`webhooks.update`](./webhooks.md#webhooksupdate) | `PATCH /webhooks/{id}` | `webhooks.manage` |

## Workflows

| Operation | Method and path | Scopes |
| --- | --- | --- |
| [`workflows.clone`](./workflows.md#workflowsclone) | `POST /projects/{projectId}/workflows/{workflowId}/clone` | `workflows.write` |
| [`workflows.create`](./workflows.md#workflowscreate) | `POST /projects/{projectId}/workflows` | `workflows.write` |
| [`workflows.delete`](./workflows.md#workflowsdelete) | `DELETE /projects/{projectId}/workflows/{workflowId}` | `workflows.write` |
| [`workflows.estimate`](./workflows.md#workflowsestimate) | `POST /projects/{projectId}/workflows/{workflowId}/estimate` | `runs.read` |
| [`workflows.get`](./workflows.md#workflowsget) | `GET /projects/{projectId}/workflows/{workflowId}` | `workflows.read` |
| [`workflows.list`](./workflows.md#workflowslist) | `GET /projects/{projectId}/workflows` | `workflows.read` |
| [`workflows.patch`](./workflows.md#workflowspatch) | `PATCH /projects/{projectId}/workflows/{workflowId}` | `workflows.write` |
| [`workflows.steps.mediaOverlay.set`](./workflows.md#workflowsstepsmediaoverlayset) | `POST /projects/{projectId}/workflows/{workflowId}/steps/{stepOrder}/media-overlays` | `workflows.write` |
| [`workflows.validate`](./workflows.md#workflowsvalidate) | `POST /projects/{projectId}/workflows/validate` | `workflows.read` |
| [`workflows.validateStored`](./workflows.md#workflowsvalidatestored) | `POST /projects/{projectId}/workflows/{workflowId}/validate` | `workflows.read` |
