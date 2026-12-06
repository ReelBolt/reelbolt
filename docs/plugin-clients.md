# ReelBolt plugin in other MCP clients

Developer note for `plugins/reelbolt/`. The plugin is public (it is mirrored to a public repository), so nothing under it may name internal people, tickets, tooling or process. This note is for this repository only and is not published.

## What is generated

One source feeds every client. The sources are:

- `plugins/reelbolt/.claude-plugin/plugin.json`: name, version, description, author, homepage, repository, license, keywords. It also holds the Claude Code MCP server as an inline `mcpServers` map, so the portable manifests never carry a `${user_config}` value (VS Code also accepts `.claude-plugin/plugin.json`, but there the entry is the Claude one by design). `.claude-plugin/marketplace.json` stays hand-written; the generator checks that its version and description equal `plugin.json`.
- `plugins/reelbolt/skills/*/SKILL.md`: the skills (Agent Skills standard). The generator validates each one: the folder name is a valid skill name, a `name` field if present equals the folder, the description is 1 to 1024 characters, and the file is under 500 lines.
- `plugins/reelbolt/guidance/core.md`: the client-neutral guidance (120 lines at most).
- `plugins/reelbolt/guidance/clients.mjs`: one entry per client with its snippets, paths, caveats, unconfirmed items and source URLs.

`node plugins/reelbolt/scripts/build-clients.mjs` writes, and `--check` verifies, these files (all relative to `plugins/reelbolt/`): `AGENTS.md`, `plugin.json`, `mcp.json`, `mcp_config.json`, `.antigravity-plugin/plugin.json`, `gemini-extension.json`, `.agents/plugins/marketplace.json`, `clients/README.md` and `clients/<id>/README.md`. It works from any directory. `--check` fails on any difference or on a stale file in a generated folder, and prints the first differing lines. The Markdown files carry a generated-file banner; the JSON files do not (the format has no comments), and `clients/README.md` lists them.

Run the generator after any change to a skill, `core.md`, `clients.mjs` or the manifest, and commit the result. CI runs `plugins/reelbolt/test/*.test.mjs`, which includes `clients.test.mjs` (the check, schema fields, one version everywhere, snippet parsing, no token-like value, no internal words, and a mutated skill failing the check).

## Adding a client

1. Read the client's own documentation and write down the exact config path, the remote and stdio shape, how it signs in, and where it reads guidance and skills. Do not guess: put anything you could not confirm in the entry's `unconfirmed` list and do not ship a file that depends on it.
2. Add an entry to `CLIENTS` in `guidance/clients.mjs` (`status` is `plugin` when it installs from this repository, otherwise `config`). Keep the credential out of every snippet: refer to an environment variable or secret mechanism.
3. If the client has a plugin format of its own, add its file to `buildAll()` in `scripts/build-clients.mjs` and extend the schema checks in `test/clients.test.mjs`.
4. Run the generator, then the tests, and add the client to the list in `plugins/reelbolt/README.md`.

## Re-check cadence

The client landscape moves quickly (during this research Cursor, Codex and Windsurf documentation had all changed host). Re-read the sources below every quarter and whenever a client ships a plugin or MCP change, update `CHECKED` in `clients.mjs`, and regenerate. When a client is run for real, change its `VERIFIED` wording on its page from "structure only".

## Sources

All read on 2026-12-06. Cursor's pages now live on docs.grok.com, Codex's on learn.chatgpt.com and Windsurf's on docs.devin.ai (the old hosts redirect there).

- Standards: https://agentskills.io/specification, https://agents.md, https://agent-plugins.org/specification
- Claude Code: https://code.claude.com/docs/en/plugins, /plugin-marketplaces, /mcp, /memory
- Codex: https://learn.chatgpt.com/docs/extend/mcp, /agent-configuration/agents-md, /build-skills.md, /build-plugins.md, /config-file/config-reference
- Cursor: https://docs.grok.com/build/agents-window/mcp, /rules, /plugins
- VS Code: https://code.visualstudio.com/docs/agents/reference/mcp-configuration, /custom-instructions-reference, /agent-skills-reference, /agent-plugin-reference
- Antigravity: https://antigravity.google/docs/mcp, /skills, /rules, /plugins, /build-plugins
- Gemini CLI: https://github.com/google-gemini/gemini-cli (docs/tools/mcp-server.md, docs/extensions/reference.md, docs/cli/gemini-md.md, docs/cli/skills.md)
- Windsurf (Devin Desktop): https://docs.devin.ai/desktop, https://docs.devin.ai/cli/extensibility/mcp/configuration.md
- Zed: https://zed.dev/docs/ai/mcp, /instructions.md
- Cline: https://docs.cline.bot/mcp/mcp-overview.md, /customization/cline-rules.md
- Continue: https://docs.continue.dev/customize/deep-dives/mcp, /rules
- opencode: https://opencode.ai/docs/mcp-servers/
- Amp: https://ampcode.com/docs/customize/mcp
- goose: https://goose-docs.ai/docs/getting-started/using-extensions/
- Kiro: https://kiro.dev/docs/mcp/configuration/ (page dated 2026-11-27)
- GitHub Copilot CLI: https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/add-mcp-servers
- Claude Desktop: https://support.claude.com/en/articles/11175166

Roo Code and JetBrains Junie are not covered: their documentation could not be read.

## How sign-in interacts with ReelBolt

ReelBolt's `/oauth/register` accepts only https or loopback-http redirect addresses. A client that registers a custom-scheme redirect (Cursor desktop's `cursor://` is the known candidate, unconfirmed) cannot use OAuth against it; the client pages give the bearer-header and stdio fallbacks. The hosted `/mcp` endpoint reads the bearer value per request and forwards it to the API (`mcp/src/httpTransport.ts`), so a static header should work, but it was not run against a live endpoint.

The stdio server (`mcp/dist/server.js`, built by `npm run build` in `mcp/`) needs `INFERENCE_API_URL` (the origin that serves `/api/v1`) and `REELBOLT_MCP_TOKEN`; `REELBOLT_MCP_PAYLOAD_ROOT` is optional.

## Open items

- No client was run. Every snippet and manifest was checked for structure only, against documentation. The first real run of each (Claude Code is the exception: `claude plugin validate` passes and a local install lists the server) should update that client's page.
- Unconfirmed items are listed per client under "Unconfirmed" in `clients/<id>/README.md`. The ones that matter most: Codex plugin install from the CLI and a `./` local path; Cursor's OAuth redirect and remote `type` in a plugin `mcp.json`; VS Code's `http` versus `streamable-http` in a plugin and its preferred manifest; Antigravity's `author` shape; Windsurf's header and environment expansion.
- A table cell for a skill shows the skill description's first sentence, so a skill description should open with a sentence that stands alone.
- The Claude Code manifest still names the mirror repository `reelbolt-agent-plugin`. Renaming it is not done here.
- The guidance gives the user the CLI one-line installers from the install guide (https://reelbolt.ai/docs/cli/install); the agent never runs them itself.
