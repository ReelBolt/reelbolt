export const CHECKED = '2026-12-06';
export const CLOUD_URL = 'https://reelbolt.ai/mcp';
export const MIRROR = 'ReelBolt/reelbolt-agent-plugin';
export const MIRROR_URL = 'https://github.com/ReelBolt/reelbolt-agent-plugin';
export const VERIFIED = 'structure only: not run in the client';
export const STDIO_ENTRY = '<path to your ReelBolt checkout>/mcp/dist/server.js';
export const API_ORIGIN = '<origin that serves /api/v1>';

export const STANDARDS = [
  {
    name: 'Agent Skills (SKILL.md)',
    url: 'https://agentskills.io/specification',
    checked: CHECKED,
  },
  { name: 'AGENTS.md', url: 'https://agents.md', checked: CHECKED },
  {
    name: 'Agent Plugins 1.0',
    url: 'https://agent-plugins.org/specification',
    checked: CHECKED,
  },
];

export const NOT_COVERED = [
  {
    name: 'Roo Code',
    reason: 'its documentation could not be read when this was researched, so nothing is claimed about it',
  },
  {
    name: 'JetBrains Junie',
    reason: 'its documentation could not be read when this was researched, so nothing is claimed about it',
  },
];

export const SELF_HOST_NOTE =
  'The address is the same one you sign in to, with `/mcp` on the end. The snippets use ReelBolt Cloud, ' +
  `\`${CLOUD_URL}\`. To use your own installation, change that one URL line and nothing else.`;

export const STDIO_NOTE =
  'Stdio runs the ReelBolt MCP server on your own machine. It is for a self-hosted ReelBolt only; ' +
  'ReelBolt Cloud does not need it. Build the server first (`npm ci && npm run build` inside `mcp/` of your ReelBolt checkout). ' +
  '`INFERENCE_API_URL` is the origin that serves `/api/v1` on your installation. ' +
  '`REELBOLT_MCP_TOKEN` is your own ReelBolt sign-in credential; a `POST` to `/api/v1/auth/token` returns it and it expires after 24 hours. ' +
  "Never commit it and never write its value into a file: pass it through the client's environment or secret mechanism. " +
  '`REELBOLT_MCP_PAYLOAD_ROOT` is optional and sets the folder payload files must stay inside (default: the current folder).';

export const CLI_NOTE = [
  "The `reelbolt` command line is better than the tools for bulk uploads, downloads and scripted renders, and the guidance in this package uses it when it is installed. It needs the deployment's public API to be switched on. Install it yourself (an agent will not):",
  '',
  '- Linux and macOS: `curl -fsSL https://reelbolt.ai/install.sh | sh`',
  '- Windows (PowerShell): `irm https://reelbolt.ai/install.ps1 | iex`',
  '',
  "The script checks the release's signed `SHA256SUMS` and the file's checksum, and installs nothing if either fails. Pinning a version, checking the download by hand and `go install` are in https://reelbolt.ai/docs/cli/install.",
].join('\n');

export const BEARER_NOTE =
  'A static `Authorization: Bearer` header is a fallback for when browser sign-in is not possible. ' +
  'The hosted `/mcp` endpoint reads the bearer value on every request and forwards it to the ReelBolt API, which decides whether it is valid, ' +
  'so your own sign-in credential (24 hour expiry) is what goes there. This was read from the server code and not run against a live endpoint. ' +
  'Reference it from an environment variable; never paste its value into a file.';

const stdioServer = (extra = {}) => ({
  command: 'node',
  args: [STDIO_ENTRY],
  ...extra,
});

const json = (file, obj, label) => ({ file, lang: 'json', label, text: JSON.stringify(obj, null, 2) });

export const CLIENTS = [
  {
    id: 'claude-code',
    name: 'Claude Code',
    status: 'plugin',
    route: 'Plugin from this repository',
    docs: [
      'https://code.claude.com/docs/en/plugins',
      'https://code.claude.com/docs/en/plugin-marketplaces',
      'https://code.claude.com/docs/en/mcp',
      'https://code.claude.com/docs/en/memory',
    ],
    matrix: { oauth: 'Yes', bearer: 'Yes', stdio: 'Yes', guidance: 'CLAUDE.md (may import AGENTS.md); plugin skills', skills: 'Plugin `skills/`; `.claude/skills`' },
    install: [
      '`claude plugin marketplace add ' + MIRROR + '`',
      '`claude plugin install reelbolt@reelbolt --config server_url=' + CLOUD_URL + '`',
      'Run `/mcp` in a session to sign in through your browser.',
    ],
    oauth: [
      {
        file: 'shell',
        lang: 'sh',
        label: 'Without the plugin',
        text: `claude mcp add --transport http reelbolt ${CLOUD_URL}`,
      },
    ],
    bearer: [
      json('.mcp.json', {
        mcpServers: {
          reelbolt: {
            type: 'http',
            url: CLOUD_URL,
            headers: { Authorization: 'Bearer ${REELBOLT_TOKEN}' },
          },
        },
      }),
    ],
    stdio: [
      json('.mcp.json', {
        mcpServers: {
          reelbolt: stdioServer({
            type: 'stdio',
            env: {
              INFERENCE_API_URL: API_ORIGIN,
              REELBOLT_MCP_TOKEN: '${REELBOLT_MCP_TOKEN}',
            },
          }),
        },
      }),
    ],
    guidance:
      'The plugin ships the skills; start with `start-here`. Outside the plugin, put the guidance in `CLAUDE.md`, or write `@AGENTS.md` in it. ' +
      'Claude Code reads `AGENTS.md` only when there is no `CLAUDE.md`. A `CLAUDE.md` at the root of a plugin is not loaded.',
    skills: 'Installed with the plugin. By hand: `~/.claude/skills/<name>/SKILL.md` or `.claude/skills/<name>/SKILL.md`.',
    caveats: [
      'Tools appear as `mcp__plugin_reelbolt_reelbolt__<ToolName>` when installed as a plugin.',
      'The plugin asks for `server_url` and has no default: the plugin never guesses an address.',
      '`claude -p` (non-interactive) cannot complete the browser sign-in; use the bearer fallback there.',
      'A project-scope `.mcp.json` server needs your approval the first time.',
    ],
    unconfirmed: [],
  },
  {
    id: 'codex',
    name: 'OpenAI Codex',
    status: 'plugin',
    route: 'Plugin marketplace file from this repository (install from the CLI unconfirmed)',
    docs: [
      'https://learn.chatgpt.com/docs/extend/mcp',
      'https://learn.chatgpt.com/docs/agent-configuration/agents-md',
      'https://learn.chatgpt.com/docs/build-skills.md',
      'https://learn.chatgpt.com/docs/build-plugins.md',
      'https://learn.chatgpt.com/docs/config-file/config-reference',
    ],
    matrix: { oauth: 'Yes (`codex mcp login`)', bearer: 'Yes', stdio: 'Yes', guidance: 'AGENTS.md', skills: '`.agents/skills`' },
    install: [
      '`codex plugin marketplace add ' + MIRROR + '`',
      'Enable it for a project in `.codex/config.toml` with the block below, or from the plugin list in the app.',
      'Sign in: `codex mcp login reelbolt`.',
    ],
    oauth: [
      {
        file: '~/.codex/config.toml',
        lang: 'toml',
        label: 'Config',
        text: `[mcp_servers.reelbolt]\nurl = "${CLOUD_URL}" # change this line to self-host`,
      },
      {
        file: '.codex/config.toml',
        lang: 'toml',
        label: 'Enable the plugin',
        text: '[plugins."reelbolt@reelbolt"]\nenabled = true',
      },
    ],
    bearer: [
      {
        file: '~/.codex/config.toml',
        lang: 'toml',
        text: `[mcp_servers.reelbolt]\nurl = "${CLOUD_URL}" # change this line to self-host\nbearer_token_env_var = "REELBOLT_TOKEN"`,
      },
    ],
    stdio: [
      {
        file: '~/.codex/config.toml',
        lang: 'toml',
        text:
          '[mcp_servers.reelbolt]\n' +
          'command = "node"\n' +
          `args = ["${STDIO_ENTRY}"]\n` +
          'env_vars = ["REELBOLT_MCP_TOKEN"]\n' +
          '\n' +
          '[mcp_servers.reelbolt.env]\n' +
          `INFERENCE_API_URL = "${API_ORIGIN}"`,
      },
    ],
    guidance: 'Put the guidance in `AGENTS.md` (project root up to the working folder, or `~/.codex/AGENTS.md`). Codex reads at most 32 KiB of it by default.',
    skills: '`.agents/skills/<name>/SKILL.md` in the project or its parents, or `~/.agents/skills`. Invoke with `$skill-name` or `/skills`.',
    caveats: [
      'The portable `mcp.json` cannot carry Codex-specific sign-in settings, so sign in with `codex mcp login reelbolt`.',
      'A public plugin submission may carry only one MCP server; this plugin has one.',
    ],
    unconfirmed: [
      'Installing a plugin from the Codex CLI. The documentation names the desktop app as the place local plugins are installed and tested.',
      'Whether a marketplace entry whose local path is `./` (the repository root) is accepted; the documented examples use a subfolder.',
      'Which redirect address `codex mcp login` registers by default; ReelBolt accepts only https or loopback http redirects.',
    ],
  },
  {
    id: 'cursor',
    name: 'Cursor',
    status: 'plugin',
    route: 'Agent Plugin from this repository (remote MCP in the plugin unconfirmed; use the config below)',
    docs: [
      'https://docs.grok.com/build/agents-window/mcp',
      'https://docs.grok.com/build/agents-window/rules',
      'https://docs.grok.com/build/agents-window/plugins',
    ],
    matrix: { oauth: 'Unconfirmed (redirect caveat)', bearer: 'Yes', stdio: 'Yes', guidance: 'AGENTS.md', skills: '`~/.cursor/skills`, `~/.agents/skills`' },
    install: [
      'Add this repository as a plugin source in Cursor. The exact menu path was not checked.',
      'If the plugin does not show the ReelBolt server, add the config below by hand.',
    ],
    oauth: [json('.cursor/mcp.json', { mcpServers: { reelbolt: { url: CLOUD_URL } } })],
    bearer: [
      json('.cursor/mcp.json', {
        mcpServers: {
          reelbolt: { url: CLOUD_URL, headers: { Authorization: 'Bearer ${env:REELBOLT_TOKEN}' } },
        },
      }),
    ],
    stdio: [
      json('.cursor/mcp.json', {
        mcpServers: {
          reelbolt: stdioServer({
            type: 'stdio',
            env: {
              INFERENCE_API_URL: API_ORIGIN,
              REELBOLT_MCP_TOKEN: '${env:REELBOLT_MCP_TOKEN}',
            },
          }),
        },
      }),
    ],
    guidance: 'Put the guidance in `AGENTS.md` at the project root (nested files are read too), or in a `.cursor/rules/*.mdc` rule with `alwaysApply: true`.',
    skills: 'A folder with `SKILL.md` under `~/.cursor/skills/` or `~/.agents/skills/`. Project-level skill folders were not confirmed.',
    caveats: [
      'ReelBolt registers OAuth clients only for https or loopback http redirect addresses. A client that registers a `cursor://` redirect cannot sign in with OAuth; use the bearer header or stdio instead.',
      'Cursor documents `https://www.cursor.com/agents/mcp/oauth/callback` and `http://localhost:8787/callback` as redirects for a pre-registered OAuth client. Both would be acceptable to ReelBolt, but ReelBolt does not offer a pre-registered client.',
    ],
    unconfirmed: [
      'Which redirect address Cursor desktop sends when it registers an OAuth client dynamically (a `cursor://` address would be refused by ReelBolt).',
      'Whether the remote server in a plugin `mcp.json` should use `type` `streamable-http`; the documentation shows only a stdio example.',
      'Project-level skill and command folders.',
    ],
  },
  {
    id: 'vscode',
    name: 'VS Code with GitHub Copilot',
    status: 'plugin',
    route: 'Agent plugin from this repository',
    docs: [
      'https://code.visualstudio.com/docs/agents/reference/mcp-configuration',
      'https://code.visualstudio.com/docs/agents/reference/custom-instructions-reference',
      'https://code.visualstudio.com/docs/agents/reference/agent-skills-reference',
      'https://code.visualstudio.com/docs/agents/reference/agent-plugin-reference',
    ],
    matrix: { oauth: 'Yes (browser on first connect)', bearer: 'Yes', stdio: 'Yes', guidance: 'AGENTS.md, `.github/copilot-instructions.md`', skills: '`.github/skills`, `.agents/skills`' },
    install: [
      'In chat run `/plugin marketplace add ' + MIRROR + '`.',
      'Then `/plugin install reelbolt`.',
      'Open the server list and sign in when VS Code opens your browser.',
    ],
    oauth: [
      json('~/.copilot/mcp-config.json', { mcpServers: { reelbolt: { type: 'http', url: CLOUD_URL } } }),
    ],
    bearer: [
      json('~/.copilot/mcp-config.json', {
        mcpServers: {
          reelbolt: { type: 'http', url: CLOUD_URL, headers: { Authorization: 'Bearer ${REELBOLT_TOKEN}' } },
        },
      }),
    ],
    stdio: [
      json('~/.copilot/mcp-config.json', {
        mcpServers: {
          reelbolt: stdioServer({
            type: 'stdio',
            env: {
              INFERENCE_API_URL: API_ORIGIN,
              REELBOLT_MCP_TOKEN: '${REELBOLT_MCP_TOKEN}',
            },
          }),
        },
      }),
    ],
    guidance: 'Put the guidance in `AGENTS.md` or `.github/copilot-instructions.md`.',
    skills: '`.github/skills/<name>/SKILL.md` (the name must match the folder), `~/.copilot/skills`, `.claude/skills` or `.agents/skills`.',
    caveats: [
      'The workspace file `.mcp.json` needs the experimental setting `chat.mcp.workspaceRootConfig.enabled`; the user file above does not.',
      'The older `.vscode/mcp.json` (top key `servers`) belongs to the legacy local agent, which the documentation says is deprecated and removed in February 2027. It is not used here.',
    ],
    unconfirmed: [
      'Whether a plugin `mcp.json` accepts `http` as well as the portable `streamable-http` for a remote server.',
      'The minimum VS Code version that installs agent plugins.',
      'Which manifest VS Code prefers when both a root `plugin.json` and `.claude-plugin/plugin.json` exist.',
    ],
  },
  {
    id: 'antigravity',
    name: 'Google Antigravity',
    status: 'plugin',
    route: 'Plugin from this repository',
    docs: [
      'https://antigravity.google/docs/mcp',
      'https://antigravity.google/docs/skills',
      'https://antigravity.google/docs/rules',
      'https://antigravity.google/docs/plugins',
      'https://antigravity.google/docs/build-plugins',
    ],
    matrix: { oauth: 'Yes (automatic)', bearer: 'Not offered', stdio: 'Yes', guidance: 'AGENTS.md, GEMINI.md', skills: '`.agents/skills`' },
    install: [
      '`agy plugin install ' + MIRROR_URL + '`',
      'Check a local copy with `agy plugin validate --strict ./`.',
      'Open the MCP list; Antigravity signs in on first use.',
    ],
    oauth: [
      json('~/.gemini/config/mcp_config.json', { mcpServers: { reelbolt: { serverUrl: CLOUD_URL } } }),
      {
        file: 'shell',
        lang: 'sh',
        label: 'Or from the command line',
        text: `agy mcp add --type http reelbolt ${CLOUD_URL}`,
      },
    ],
    bearer: [],
    stdio: [
      {
        file: 'shell',
        lang: 'sh',
        text: `agy mcp add -e INFERENCE_API_URL="${API_ORIGIN}" reelbolt -- node "${STDIO_ENTRY}"`,
      },
    ],
    guidance: 'The stdio command above does not pass the token: export `REELBOLT_MCP_TOKEN` in the shell that starts Antigravity (whether it reaches the server is unconfirmed), and do not use `agy mcp add -e REELBOLT_MCP_TOKEN=...`, which would write the value into the config file. Put the guidance in `AGENTS.md` or `GEMINI.md` (both always on). A file in `.agents/rules/` needs a `trigger` line in its frontmatter or it is silently ignored.',
    skills: '`<workspace>/.agents/skills/<name>/SKILL.md` or `~/.gemini/config/skills/`.',
    caveats: [
      'Antigravity uses `serverUrl` for a remote server. `httpUrl` and `sseUrl` are not supported.',
      'Header and environment values are stored literally in the config file, so a command that expands `$REELBOLT_TOKEN` writes the credential into that file. Prefer browser sign-in; if you use a credential, keep the file private and out of any repository.',
      'The OAuth redirect is `https://antigravity.google/oauth-callback`, an https address that ReelBolt accepts.',
    ],
    unconfirmed: [
      'Whether environment variables are expanded inside the config file.',
      'The shape of the `author` field in the plugin manifest, so the generated manifest omits it.',
    ],
  },
  {
    id: 'gemini-cli',
    name: 'Gemini CLI',
    status: 'plugin',
    route: 'Extension from this repository',
    docs: [
      'https://github.com/google-gemini/gemini-cli/blob/main/docs/tools/mcp-server.md',
      'https://github.com/google-gemini/gemini-cli/blob/main/docs/extensions/reference.md',
      'https://github.com/google-gemini/gemini-cli/blob/main/docs/cli/gemini-md.md',
      'https://github.com/google-gemini/gemini-cli/blob/main/docs/cli/skills.md',
    ],
    matrix: { oauth: 'Yes (`/mcp auth`)', bearer: 'Yes', stdio: 'Yes', guidance: 'GEMINI.md; AGENTS.md via the extension', skills: '`.gemini/skills`, `.agents/skills`' },
    install: [
      '`gemini extensions install ' + MIRROR_URL + '`',
      'In a session run `/mcp auth reelbolt` to sign in.',
    ],
    oauth: [
      json('~/.gemini/settings.json', { mcpServers: { reelbolt: { httpUrl: CLOUD_URL } } }),
      {
        file: 'shell',
        lang: 'sh',
        label: 'Or from the command line',
        text: `gemini mcp add --transport http reelbolt ${CLOUD_URL}`,
      },
    ],
    bearer: [
      json('~/.gemini/settings.json', {
        mcpServers: {
          reelbolt: { httpUrl: CLOUD_URL, headers: { Authorization: 'Bearer $REELBOLT_TOKEN' } },
        },
      }),
    ],
    stdio: [
      json('~/.gemini/settings.json', {
        mcpServers: {
          reelbolt: stdioServer({
            env: {
              INFERENCE_API_URL: API_ORIGIN,
              REELBOLT_MCP_TOKEN: '$REELBOLT_MCP_TOKEN',
            },
          }),
        },
      }),
    ],
    guidance: 'The extension sets `contextFileName` to `AGENTS.md`. Outside the extension, Gemini reads `GEMINI.md`, and reads `AGENTS.md` only if `context.fileName` lists it.',
    skills: '`.gemini/skills` or `.agents/skills` in the project, `~/.gemini/skills` or `~/.agents/skills` for you.',
    caveats: [
      'Gemini uses `httpUrl` for Streamable HTTP; `url` means the older SSE transport.',
      'Browser sign-in needs a local browser and a loopback callback (`http://localhost:<port>/oauth/callback`), which ReelBolt accepts. It does not work over a remote shell.',
      "Environment variables whose names contain TOKEN, KEY or SECRET are removed from a server's environment unless you list them in its `env`, as the stdio block does.",
      'Server names must not contain underscores.',
    ],
    unconfirmed: ['Whether `$VAR` is expanded inside `headers` (the documentation confirms it for `env`).'],
  },
  {
    id: 'windsurf-devin',
    name: 'Windsurf (Devin Desktop)',
    status: 'config',
    route: 'Config file',
    docs: [
      'https://docs.devin.ai/desktop',
      'https://docs.devin.ai/cli/extensibility/mcp/configuration.md',
    ],
    matrix: { oauth: 'Yes (`devin mcp login`)', bearer: 'Unconfirmed', stdio: 'Yes', guidance: 'AGENTS.md', skills: '`.devin/skills`, `.agents/skills`' },
    install: ['Add the file below to your project, then run `devin mcp login reelbolt`.'],
    oauth: [
      json('.devin/mcp_config.json', { mcpServers: { reelbolt: { url: CLOUD_URL, transport: 'http' } } }),
    ],
    bearer: [
      json('.devin/mcp_config.json', {
        mcpServers: {
          reelbolt: {
            url: CLOUD_URL,
            transport: 'http',
            headers: { Authorization: 'Bearer ${env:REELBOLT_TOKEN}' },
          },
        },
      }),
    ],
    stdio: [
      json('.devin/mcp_config.json', {
        mcpServers: {
          reelbolt: stdioServer({
            env: {
              INFERENCE_API_URL: API_ORIGIN,
              REELBOLT_MCP_TOKEN: '${env:REELBOLT_MCP_TOKEN}',
            },
          }),
        },
      }),
    ],
    guidance: '`AGENTS.md` is read as always-on guidance. Rules go in `.devin/rules/*.md` with a `trigger` line.',
    skills: '`.devin/skills/<name>/SKILL.md`, also `.agents/skills/`. The older `.windsurf/skills` is still read.',
    caveats: ['The product was renamed; the documentation now lives under docs.devin.ai.'],
    unconfirmed: [
      'The top-level key of `mcp_config.json` (`mcpServers` is the long-standing convention; the current page was read for the server fields only).',
      'Whether `${env:VAR}` is expanded in `headers` and `env`; the documentation confirms it only for the OAuth client fields.',
      'The older `~/.codeium/windsurf/mcp_config.json` location.',
    ],
  },
  {
    id: 'zed',
    name: 'Zed',
    status: 'config',
    route: 'Settings file',
    docs: ['https://zed.dev/docs/ai/mcp', 'https://zed.dev/docs/ai/instructions.md'],
    matrix: { oauth: 'Yes (no header set)', bearer: 'Yes', stdio: 'Yes', guidance: 'AGENTS.md', skills: 'Not documented' },
    install: ['Add the block below to your Zed settings. With no `Authorization` header set, Zed runs the MCP OAuth sign-in.'],
    oauth: [json('settings.json (Zed)', { context_servers: { reelbolt: { url: CLOUD_URL } } })],
    bearer: [
      json('settings.json (Zed)', {
        context_servers: {
          reelbolt: { url: CLOUD_URL, headers: { Authorization: 'Bearer ${REELBOLT_TOKEN}' } },
        },
      }),
    ],
    stdio: [
      json('settings.json (Zed)', {
        context_servers: {
          reelbolt: { command: 'node', args: [STDIO_ENTRY], env: { INFERENCE_API_URL: API_ORIGIN } },
        },
      }),
    ],
    guidance: 'Zed reads the first of `.rules`, `.cursorrules`, `.windsurfrules`, `.clinerules`, `.github/copilot-instructions.md`, `AGENT.md`, `AGENTS.md`, `CLAUDE.md`, `GEMINI.md` in the project.',
    skills: "Zed's documentation did not describe skill folders when this was read, so no skill path is given.",
    caveats: [
      'The stdio block passes only `INFERENCE_API_URL`: export the credential as `REELBOLT_MCP_TOKEN` in the environment Zed is started from. No value goes in the settings file.',
    ],
    unconfirmed: [
      'Whether `${VAR}` is expanded inside `headers`.',
      'Whether the server process inherits the environment Zed was started from.',
      'The OAuth redirect address Zed registers.',
    ],
  },
  {
    id: 'cline',
    name: 'Cline',
    status: 'config',
    route: 'Settings file',
    docs: ['https://docs.cline.bot/mcp/mcp-overview.md', 'https://docs.cline.bot/customization/cline-rules.md'],
    matrix: { oauth: 'Unconfirmed', bearer: 'Unconfirmed', stdio: 'Yes', guidance: 'AGENTS.md, `.clinerules`', skills: 'Not documented' },
    install: ['In Cline open MCP Servers, then Configure, and add the block below. Without a `type`, Cline assumes the older SSE transport.'],
    oauth: [json('cline_mcp_settings.json', { mcpServers: { reelbolt: { type: 'streamableHttp', url: CLOUD_URL } } })],
    bearer: [
      json('cline_mcp_settings.json', {
        mcpServers: {
          reelbolt: {
            type: 'streamableHttp',
            url: CLOUD_URL,
            headers: { Authorization: 'Bearer ${REELBOLT_TOKEN}' },
          },
        },
      }),
    ],
    stdio: [
      json('cline_mcp_settings.json', {
        mcpServers: {
          reelbolt: { command: 'node', args: [STDIO_ENTRY], env: { INFERENCE_API_URL: API_ORIGIN } },
        },
      }),
    ],
    guidance: 'Cline reads rules from `.clinerules/` or `.cline/rules/`, and reads `AGENTS.md`.',
    skills: "Cline's documentation did not describe skill folders when this was read, so no skill path is given.",
    caveats: [
      'The command-line Cline keeps this file in `~/.cline/data/settings/` (override with `CLINE_MCP_SETTINGS_PATH`).',
      'The stdio block passes only `INFERENCE_API_URL`; export `REELBOLT_MCP_TOKEN` in the environment Cline is started from.',
      'If Cline does not expand variables in `headers`, do not paste the credential into the file: use stdio instead.',
    ],
    unconfirmed: [
      'Whether Cline can run the MCP OAuth sign-in for a remote server.',
      'Whether `${VAR}` is expanded inside `headers`.',
      'Whether the server process inherits the environment Cline was started from.',
    ],
  },
  {
    id: 'continue',
    name: 'Continue',
    status: 'config',
    route: 'Config file',
    docs: ['https://docs.continue.dev/customize/deep-dives/mcp', 'https://docs.continue.dev/customize/deep-dives/rules'],
    matrix: { oauth: 'Unconfirmed', bearer: 'Unconfirmed', stdio: 'Yes', guidance: '`.continue/rules`', skills: 'Not documented' },
    install: ['Save the file below as `.continue/mcpServers/reelbolt.yaml`. MCP tools are available in agent mode only.'],
    oauth: [
      {
        file: '.continue/mcpServers/reelbolt.yaml',
        lang: 'yaml',
        text:
          'name: ReelBolt\n' +
          'version: 0.0.1\n' +
          'schema: v1\n' +
          'mcpServers:\n' +
          '  - name: reelbolt\n' +
          '    type: streamable-http\n' +
          `    url: ${CLOUD_URL} # change this line to self-host`,
      },
    ],
    bearer: [],
    stdio: [
      {
        file: '.continue/mcpServers/reelbolt.yaml',
        lang: 'yaml',
        text:
          'name: ReelBolt\n' +
          'version: 0.0.1\n' +
          'schema: v1\n' +
          'mcpServers:\n' +
          '  - name: reelbolt\n' +
          '    type: stdio\n' +
          '    command: node\n' +
          '    args:\n' +
          `      - "${STDIO_ENTRY}"\n` +
          '    env:\n' +
          `      INFERENCE_API_URL: "${API_ORIGIN}"\n` +
          '      REELBOLT_MCP_TOKEN: "${{ secrets.REELBOLT_MCP_TOKEN }}"',
      },
    ],
    guidance: 'Put the guidance in a file under `.continue/rules/`.',
    skills: "Continue's documentation did not describe skill folders when this was read, so no skill path is given.",
    caveats: ['Store `REELBOLT_MCP_TOKEN` as a Continue secret; the file only names it.'],
    unconfirmed: ['Whether Continue can run the MCP OAuth sign-in.', 'A header-based bearer fallback: no header field was found in the pages read, so none is offered.'],
  },
  {
    id: 'opencode',
    name: 'opencode',
    status: 'config',
    route: 'Config file',
    docs: ['https://opencode.ai/docs/mcp-servers/'],
    matrix: { oauth: 'Yes (default)', bearer: 'Yes', stdio: 'Yes', guidance: 'AGENTS.md', skills: 'Not documented' },
    install: ['Add the block below to `opencode.jsonc`. A remote server uses OAuth by default.'],
    oauth: [json('opencode.jsonc', { mcp: { servers: { reelbolt: { type: 'remote', url: CLOUD_URL } } } })],
    bearer: [
      json('opencode.jsonc', {
        mcp: {
          servers: {
            reelbolt: {
              type: 'remote',
              url: CLOUD_URL,
              oauth: false,
              headers: { Authorization: 'Bearer {env:REELBOLT_TOKEN}' },
            },
          },
        },
      }),
    ],
    stdio: [
      json('opencode.jsonc', {
        mcp: {
          servers: {
            reelbolt: {
              type: 'local',
              command: ['node', STDIO_ENTRY],
              environment: {
                INFERENCE_API_URL: API_ORIGIN,
                REELBOLT_MCP_TOKEN: '{env:REELBOLT_MCP_TOKEN}',
              },
            },
          },
        },
      }),
    ],
    guidance: 'opencode reads `AGENTS.md`.',
    skills: "opencode's documentation page read did not describe skill folders, so no skill path is given.",
    caveats: ['The documentation warns that a newer config layout (V2) does not put server names directly under `mcp`; the block above nests them under `mcp.servers`.'],
    unconfirmed: ['Whether `{env:VAR}` is expanded in `environment` (the documentation shows it for `headers`).', 'The redirect address opencode registers for OAuth.'],
  },
  {
    id: 'amp',
    name: 'Amp',
    status: 'config',
    route: 'Settings file',
    docs: ['https://ampcode.com/docs/customize/mcp'],
    matrix: { oauth: 'Unconfirmed', bearer: 'Unconfirmed', stdio: 'Yes', guidance: 'AGENTS.md', skills: 'Not documented' },
    install: ['Add the block below to `~/.config/amp/settings.json` or `.amp/settings.json`.'],
    oauth: [json('~/.config/amp/settings.json', { 'amp.mcpServers': { reelbolt: { url: CLOUD_URL } } })],
    bearer: [],
    stdio: [
      json('~/.config/amp/settings.json', {
        'amp.mcpServers': {
          reelbolt: {
            command: 'node',
            args: [STDIO_ENTRY],
            env: { INFERENCE_API_URL: API_ORIGIN, REELBOLT_MCP_TOKEN: '${REELBOLT_MCP_TOKEN}' },
          },
        },
      }),
    ],
    guidance: 'Amp reads `AGENTS.md`.',
    skills: "Amp's documentation page read did not describe skill folders, so no skill path is given.",
    caveats: [],
    unconfirmed: ['Whether Amp can run the MCP OAuth sign-in for a remote server.', 'A header-based bearer fallback: not found in the page read, so none is offered.'],
  },
  {
    id: 'goose',
    name: 'goose',
    status: 'config',
    route: 'Config file',
    docs: ['https://goose-docs.ai/docs/getting-started/using-extensions/'],
    matrix: { oauth: 'Unconfirmed', bearer: 'Unconfirmed', stdio: 'Yes', guidance: 'AGENTS.md', skills: 'Not documented' },
    install: ['Add the block below under `extensions:` in `~/.config/goose/config.yaml`.'],
    oauth: [
      {
        file: '~/.config/goose/config.yaml',
        lang: 'yaml',
        text:
          'extensions:\n' +
          '  reelbolt:\n' +
          '    name: ReelBolt\n' +
          '    enabled: true\n' +
          '    type: streamable_http\n' +
          `    uri: ${CLOUD_URL} # change this line to self-host`,
      },
    ],
    bearer: [],
    stdio: [
      {
        file: '~/.config/goose/config.yaml',
        lang: 'yaml',
        text:
          'extensions:\n' +
          '  reelbolt:\n' +
          '    name: ReelBolt\n' +
          '    enabled: true\n' +
          '    type: stdio\n' +
          '    cmd: node\n' +
          '    args:\n' +
          `      - "${STDIO_ENTRY}"\n` +
          '    envs:\n' +
          `      INFERENCE_API_URL: "${API_ORIGIN}"`,
      },
    ],
    guidance: 'goose reads `AGENTS.md`.',
    skills: "goose's documentation page read did not describe skill folders, so no skill path is given.",
    caveats: ['goose uses `uri`, not `url`, for a remote extension.', 'The stdio block passes only `INFERENCE_API_URL`; export `REELBOLT_MCP_TOKEN` in the environment goose is started from.'],
    unconfirmed: [
      'The keys `name` and `enabled` (the page read showed only `type`, `uri`, `cmd`, `args` and `envs`).',
      'Whether goose can run the MCP OAuth sign-in for a remote extension.',
      'Whether the server process inherits the environment goose was started from.',
    ],
  },
  {
    id: 'kiro',
    name: 'Kiro',
    status: 'config',
    route: 'Config file',
    docs: ['https://kiro.dev/docs/mcp/configuration/'],
    matrix: { oauth: 'Unconfirmed', bearer: 'Yes', stdio: 'Yes', guidance: 'AGENTS.md', skills: 'Not documented' },
    install: ['Add the block below to `.kiro/settings/mcp.json` (project) or `~/.kiro/settings/mcp.json` (user).'],
    oauth: [json('.kiro/settings/mcp.json', { mcpServers: { reelbolt: { url: CLOUD_URL } } })],
    bearer: [
      json('.kiro/settings/mcp.json', {
        mcpServers: {
          reelbolt: { url: CLOUD_URL, headers: { Authorization: 'Bearer ${REELBOLT_TOKEN}' } },
        },
      }),
    ],
    stdio: [
      json('.kiro/settings/mcp.json', {
        mcpServers: {
          reelbolt: {
            command: 'node',
            args: [STDIO_ENTRY],
            env: { INFERENCE_API_URL: API_ORIGIN, REELBOLT_MCP_TOKEN: '${REELBOLT_MCP_TOKEN}' },
          },
        },
      }),
    ],
    guidance: 'Kiro reads `AGENTS.md`.',
    skills: "Kiro's configuration page does not describe skill folders, so no skill path is given.",
    caveats: ["Environment variables named in the file must be approved in Kiro's settings before they are expanded."],
    unconfirmed: ['Whether Kiro can run the MCP OAuth sign-in for a remote server.'],
  },
  {
    id: 'copilot-cli',
    name: 'GitHub Copilot CLI',
    status: 'config',
    route: 'Config file',
    docs: ['https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/add-mcp-servers'],
    matrix: { oauth: 'Unconfirmed', bearer: 'Yes', stdio: 'Yes', guidance: 'Unconfirmed', skills: 'Unconfirmed' },
    install: ['Add the block below to `~/.copilot/mcp-config.json`, or to `.mcp.json` or `.github/mcp.json` in a project.'],
    oauth: [json('~/.copilot/mcp-config.json', { mcpServers: { reelbolt: { type: 'http', url: CLOUD_URL, tools: ['*'] } } })],
    bearer: [
      json('~/.copilot/mcp-config.json', {
        mcpServers: {
          reelbolt: {
            type: 'http',
            url: CLOUD_URL,
            headers: { Authorization: 'Bearer ${REELBOLT_TOKEN}' },
            tools: ['*'],
          },
        },
      }),
    ],
    stdio: [
      json('~/.copilot/mcp-config.json', {
        mcpServers: {
          reelbolt: {
            type: 'local',
            command: 'node',
            args: [STDIO_ENTRY],
            env: { INFERENCE_API_URL: API_ORIGIN, REELBOLT_MCP_TOKEN: '${REELBOLT_MCP_TOKEN}' },
            tools: ['*'],
          },
        },
      }),
    ],
    guidance: "Copilot CLI's own instruction files were not covered by the page read, so none is named.",
    skills: 'Not covered by the page read.',
    caveats: ['Copilot CLI does not read `.vscode/mcp.json`.'],
    unconfirmed: ['Whether Copilot CLI can run the MCP OAuth sign-in for a remote server.', 'Which instruction and skill files it reads.', 'Whether `${VAR}` is expanded in `headers` and `env`.'],
  },
  {
    id: 'claude-desktop',
    name: 'Claude Desktop',
    status: 'config',
    route: 'Connector in the app',
    docs: ['https://support.claude.com/en/articles/11175166'],
    matrix: { oauth: 'Yes (connector)', bearer: 'No', stdio: 'Not covered', guidance: 'Not applicable', skills: 'Not applicable' },
    install: [
      'Open Settings, then Connectors, and add a custom connector.',
      `Enter \`${CLOUD_URL}\` and sign in when asked.`,
    ],
    oauth: [],
    bearer: [],
    stdio: [],
    guidance: 'Not applicable: a connector gives the model the tools and their descriptions, not a guidance file.',
    skills: 'Not covered here.',
    caveats: [
      "The connection to a remote server is made from Anthropic's cloud, so the server must be public https on port 443. An installation on a private network cannot be reached this way.",
      "Not covered: running ReelBolt's server locally through a desktop extension (`.mcpb`) or `claude_desktop_config.json`. The location of that file was not confirmed.",
    ],
    unconfirmed: ['The location of `claude_desktop_config.json`.'],
  },
];
