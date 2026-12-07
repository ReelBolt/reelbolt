package openapi

var nameOverrides = map[string]string{
	"GET /me":    "me.get",
	"GET /usage": "usage.get",

	"GET /step-catalog": "steps.catalog",
	"GET /step-schemas": "steps.schemas",

	"GET /projects/{projectId}/readiness":    "projects.readiness",
	"PUT /projects/{projectId}/organization": "projects.organization.set",

	"POST /projects/{projectId}/workflows/{workflowId}/runs":     "runs.start",
	"POST /projects/{projectId}/workflows/{workflowId}/estimate": "runs.estimate",
	"POST /projects/{projectId}/workflows/validate":              "workflows.validate-draft",
	"GET /projects/{projectId}/runs/{runId}/outputs":             "runs.outputs",

	"POST /projects/{projectId}/files/import":         "files.import",
	"GET /projects/{projectId}/files/{fileId}/lines":  "files.lines.list",
	"POST /projects/{projectId}/files/{fileId}/lines": "files.lines.append",

	"GET /webhooks/{id}/deliveries": "webhooks.deliveries",

	"POST /projects/{projectId}/timelines/{timelineId}/renders/{executionId}/output/link": "timelines.renders.link",
}
