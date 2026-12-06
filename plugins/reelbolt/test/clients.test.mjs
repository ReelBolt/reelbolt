import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { cpSync, mkdtempSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, it } from 'node:test';
import { CLIENTS } from '../guidance/clients.mjs';
import { buildAll, parseFrontmatter } from '../scripts/build-clients.mjs';

const ROOT = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const SCRIPT = join(ROOT, 'scripts', 'build-clients.mjs');
const read = (rel) => readFileSync(join(ROOT, rel), 'utf8');
const readJson = (rel) => JSON.parse(read(rel));

const runCheck = (script) => spawnSync(process.execPath, [script, '--check'], { encoding: 'utf8', cwd: tmpdir() });

const python = (code, input) => spawnSync('python3', ['-I', '-c', code], { input, encoding: 'utf8' });
const hasPython = python('import sys').status === 0;
const hasTomllib = hasPython && python('import tomllib').status === 0;
const hasYaml = hasPython && python('import yaml').status === 0;

function* walk(dir) {
  for (const name of readdirSync(dir).sort()) {
    const full = join(dir, name);
    if (statSync(full).isDirectory()) yield* walk(full);
    else yield full;
  }
}

const allSnippets = CLIENTS.flatMap((client) =>
  ['oauth', 'bearer', 'stdio'].flatMap((kind) => client[kind].map((snippet) => ({ client: client.id, kind, ...snippet }))),
);

describe('generated client files', () => {
  it('are up to date on the committed tree', () => {
    const result = runCheck(SCRIPT);
    assert.equal(result.status, 0, result.stderr);
  });

  it('cover every researched client exactly once', () => {
    const ids = CLIENTS.map((client) => client.id);
    assert.equal(new Set(ids).size, ids.length);
    for (const id of [
      'claude-code', 'codex', 'cursor', 'vscode', 'antigravity', 'gemini-cli', 'windsurf-devin', 'zed',
      'cline', 'continue', 'opencode', 'amp', 'goose', 'kiro', 'copilot-cli', 'claude-desktop',
    ]) {
      assert.ok(ids.includes(id), `missing client ${id}`);
      assert.ok(read(`clients/${id}/README.md`).includes('structure only'), `${id} page lacks the verification status`);
    }
  });

  it('parse and carry the portable required fields', () => {
    const plugin = readJson('plugin.json');
    assert.equal(plugin.$schema, 'https://agent-plugins.org/schemas/1.0.0/plugin.schema.json');
    assert.match(plugin.name, /^[a-z0-9.-]{1,64}$/);

    const mcp = readJson('mcp.json');
    assert.equal(mcp.$schema, 'https://agent-plugins.org/schemas/1.0.0/mcp.schema.json');
    const server = mcp.mcpServers.reelbolt;
    assert.ok(['stdio', 'streamable-http', 'sse'].includes(server.type));
    assert.match(server.url, /^https:\/\//);

    assert.match(readJson('mcp_config.json').mcpServers.reelbolt.serverUrl, /^https:\/\//);
    const gemini = readJson('gemini-extension.json');
    assert.match(gemini.mcpServers.reelbolt.httpUrl, /^https:\/\//);
    assert.equal(gemini.contextFileName, 'AGENTS.md');
    const antigravity = readJson('.antigravity-plugin/plugin.json');
    assert.ok(antigravity.name && antigravity.description);
    const codex = readJson('.agents/plugins/marketplace.json');
    assert.equal(codex.plugins[0].source.source, 'local');
  });

  it('carry one version everywhere', () => {
    const version = readJson('.claude-plugin/plugin.json').version;
    const versions = [
      readJson('.claude-plugin/marketplace.json').plugins[0].version,
      readJson('plugin.json').version,
      readJson('.antigravity-plugin/plugin.json').version,
      readJson('gemini-extension.json').version,
    ];
    for (const other of versions) assert.equal(other, version);
  });

  it('keep the Claude Code server inline in the manifest', () => {
    const manifest = readJson('.claude-plugin/plugin.json');
    assert.equal(manifest.mcpServers.reelbolt.url, '${user_config.server_url}');
    assert.throws(() => read('.mcp.json'));
  });
});

describe('client snippets', () => {
  it('JSON snippets parse', () => {
    for (const snippet of allSnippets.filter((entry) => entry.lang === 'json')) {
      assert.doesNotThrow(() => JSON.parse(snippet.text), `${snippet.client} ${snippet.kind}`);
    }
  });

  it('TOML snippets parse', (t) => {
    if (!hasTomllib) return t.skip('python3 with tomllib is not available');
    for (const snippet of allSnippets.filter((entry) => entry.lang === 'toml')) {
      const result = python('import sys, tomllib; tomllib.loads(sys.stdin.read())', snippet.text);
      assert.equal(result.status, 0, `${snippet.client} ${snippet.kind}: ${result.stderr}`);
    }
  });

  it('YAML snippets parse', (t) => {
    if (!hasYaml) return t.skip('python3 with PyYAML is not available');
    for (const snippet of allSnippets.filter((entry) => entry.lang === 'yaml')) {
      const result = python('import sys, yaml; yaml.safe_load(sys.stdin.read())', snippet.text);
      assert.equal(result.status, 0, `${snippet.client} ${snippet.kind}: ${result.stderr}`);
    }
  });

  it('never contain a literal token', () => {
    const tokenLike = /eyJ[A-Za-z0-9_-]{8,}|sk-[A-Za-z0-9]{16,}|ghp_[A-Za-z0-9]{16,}|Bearer\s+[A-Za-z0-9._~+/-]{24,}/;
    const texts = [...allSnippets.map((snippet) => snippet.text), ...[...buildAll().values()]];
    for (const text of texts) assert.doesNotMatch(text, tokenLike);
    for (const snippet of allSnippets.filter((entry) => entry.kind !== 'oauth')) {
      for (const match of snippet.text.matchAll(/Bearer\s+(\S+)/g)) {
        assert.match(match[1], /^["']?(\$|\{env:|<)/, `${snippet.client}: bearer value is not a reference`);
      }
    }
  });
});

describe('public content', () => {
  const w = (a, b) => a + b;
  const forbidden = [new RegExp(`\\b${w('C', 'EO')}\\b`), new RegExp(`${w('D', 'M')}-\\d+`), new RegExp(`\\.${w('ai', 'forge')}`), /\binternal (?:only|repo|repository|ticket|initiative|process|note|notes|doc|docs|plan)\b/i];

  it('has no internal process words in generated, guidance or skill files', () => {
    const files = [...buildAll().entries()].map(([rel, text]) => [rel, text]);
    for (const rel of ['guidance/core.md', 'guidance/clients.mjs']) files.push([rel, read(rel)]);
    for (const full of walk(join(ROOT, 'skills'))) files.push([full, readFileSync(full, 'utf8')]);
    for (const [rel, text] of files) {
      for (const pattern of forbidden) assert.doesNotMatch(text, pattern, `${rel} matches ${pattern}`);
    }
  });

  it('names every skill after its folder', () => {
    const skillsDir = join(ROOT, 'skills');
    for (const dir of readdirSync(skillsDir)) {
      const fields = parseFrontmatter(read(`skills/${dir}/SKILL.md`), dir);
      if (fields.name !== undefined) assert.equal(fields.name, dir);
      assert.ok(fields.description.length <= 1024, `${dir}: description too long`);
    }
  });
});

describe('drift detection', () => {
  const withCopy = (mutate, expectFragment) => {
    const copy = mkdtempSync(join(tmpdir(), 'reelbolt-clients-'));
    try {
      cpSync(ROOT, copy, { recursive: true });
      mutate(copy);
      const result = runCheck(join(copy, 'scripts', 'build-clients.mjs'));
      assert.equal(result.status, 1, result.stdout);
      assert.ok(result.stderr.includes(expectFragment), result.stderr);
    } finally {
      rmSync(copy, { recursive: true, force: true });
    }
  };

  it('names the file and line but never prints line contents', () => {
    const secret = 'Authorization: Bearer rbk_TESTID_TESTSECRET';
    const copy = mkdtempSync(join(tmpdir(), 'reelbolt-clients-'));
    try {
      cpSync(ROOT, copy, { recursive: true });
      const file = join(copy, 'AGENTS.md');
      writeFileSync(file, `${readFileSync(file, 'utf8')}\n${secret}\n`);
      const result = runCheck(join(copy, 'scripts', 'build-clients.mjs'));
      assert.equal(result.status, 1, result.stdout);
      assert.match(result.stderr, /AGENTS\.md: out of date\n@@ line \d+ @@/);
      assert.ok(!result.stderr.includes('rbk_TESTID'), result.stderr);
      assert.ok(!/^[-+]/m.test(result.stderr), result.stderr);
    } finally {
      rmSync(copy, { recursive: true, force: true });
    }
  });

  it('fails when a skill changes without regenerating', () => {
    withCopy((copy) => {
      const file = join(copy, 'skills', 'start-here', 'SKILL.md');
      const text = readFileSync(file, 'utf8');
      writeFileSync(file, text.replace(/^description: /m, 'description: Changed. '));
    }, 'AGENTS.md: out of date');
  });

  it('fails when a skill name does not match its folder', () => {
    withCopy((copy) => {
      const file = join(copy, 'skills', 'start-here', 'SKILL.md');
      const text = readFileSync(file, 'utf8');
      writeFileSync(file, text.replace(/^name: .*\n/m, '').replace(/^---\n/, '---\nname: wrong-name\n'));
    }, 'does not match folder');
  });

  it('fails on a stale generated file', () => {
    withCopy((copy) => {
      writeFileSync(join(copy, 'clients', 'old-client.md'), 'stale\n');
    }, 'stale generated file');
  });

  it('fails when the marketplace version drifts', () => {
    withCopy((copy) => {
      const file = join(copy, '.claude-plugin', 'marketplace.json');
      writeFileSync(file, readFileSync(file, 'utf8').replace(/"version": "[^"]+"/, '"version": "0.0.1"'));
    }, 'differs from plugin.json');
  });
});
