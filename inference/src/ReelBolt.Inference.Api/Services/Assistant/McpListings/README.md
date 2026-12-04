# MCP directory listings: tool classification data (schema v1)

Two data files decide which MCP tools each connector directory's endpoint serves.
The Inference API enforces them on `GET /api/v1/assistant/tool-catalog` and
`POST /api/v1/assistant/tool-call`; nothing is only hidden. Deny by default.

## `mcp-tool-classification.json`

One entry per tool the MCP catalog publishes (the collapsed MCP name, e.g. `SaveWorkflow`,
not `ProposeSaveWorkflow`). A drift test fails when a published MCP tool has no entry or an entry has an empty or unknown
category. An entry for a tool the catalog does not publish (yet) is allowed and harmless: the tool cannot be called, so
nothing is served; the test lists such entries in its output.
A tool with no entry is served by no listing.

```json
{
  "schemaVersion": 1,
  "tools": {
    "<McpToolName>": {
      "categories": ["<category>", "..."],
      "note": "one line: what in the tool earns each category"
    }
  }
}
```

Categories (closed set; a new category is additive and needs no schema bump, but the code must learn it). Tag EVERY one that applies:

| Category | Means the tool can... |
|---|---|
| `read` | read project, workflow, run or account data; changes nothing |
| `edit` | create, change or delete the customer's own content (files, workflows, timelines, settings) without generating media |
| `run` | start or stop a workflow run, a render or a background job (the run may itself generate media; tag those too) |
| `generate-video` | produce video with a generative AI model (text/image-to-video, talking heads, subject clips), directly or by starting a run that may |
| `generate-audio` | produce speech, music or sound effects with a generative AI model (TTS, voices, music, SFX) |
| `generate-image` | produce or alter pictures with a generative AI model |
| `likeness` | use a real person's face, body or voice (avatars of people, voices) |
| `media-egress` | send the customer's media to a third-party AI provider |
| `open-world` | fetch from or reach an arbitrary outside URL or web search |
| `spend` | spend credits or vendor money |
| `admin` | a platform- or organization-admin gated tool |
| `social` | publish or schedule posts to social networks |
| `library-voice` | add or use a public library voice (a voice we hold no consent record for) |

An entry may also carry `"runGate": true` (additive within schema v1; omitted means false). For a `runGate` tool the
categories `generate-video`, `generate-audio`, `generate-image`, `likeness` and `library-voice` are NOT applied statically:
the tool is served at the listing and the run-time gate checks the actual workflow, step change or template on every call.
Its other categories (`run`, `spend`, `media-egress`, `edit`, ...) still apply statically. Fail closed: a `runGate` tool at a
listing that excludes any of those five categories is refused at call time unless the run-time gate approves the run.
A tool that generates directly (e.g. `GenerateSubjectClip`) is never `runGate`; it stays static.

`run` tools that can start ANY workflow (e.g. `ExecuteWorkflow`) carry every generate-* category
the run could reach; the listing gate then also checks the actual workflow at call time.

## `mcp-listings.json`

```json
{
  "schemaVersion": 1,
  "listings": {
    "<listingId>": {
      "excludeCategories": ["<category>", "..."],
      "excludeTools": ["<McpToolName>"],
      "policySource": "docs/mcp-directories.md#<anchor>"
    }
  }
}
```

A tool is served at a listing only if it has an entry, none of its categories is excluded and
it is not in `excludeTools`. Listing ids are a closed set: `claude`, `chatgpt`, `microsoft`,
`gemini`, `cursor`, `vscode`, `community`. An unknown listing id serves nothing.
