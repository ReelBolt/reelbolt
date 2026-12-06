import { test, after } from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync, writeFileSync, chmodSync, rmSync, existsSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, delimiter } from "node:path";
import { spawnSync } from "node:child_process";
import { fileURLToPath } from "node:url";

const PROBE = fileURLToPath(new URL("../bin/reelbolt-probe.mjs", import.meta.url));
const roots = [];
after(() => roots.forEach((r) => rmSync(r, { recursive: true, force: true })));

function fakeBin(script) {
  const dir = mkdtempSync(join(tmpdir(), "reelbolt-probe-"));
  roots.push(dir);
  if (script !== null) {
    const file = join(dir, "reelbolt");
    writeFileSync(file, `#!/bin/sh\n${script}\n`);
    chmodSync(file, 0o755);
  }
  return dir;
}

function probe(script) {
  const dir = fakeBin(script);
  const run = spawnSync(process.execPath, [PROBE], {
    env: { PATH: dir + delimiter + "/nonexistent" },
    encoding: "utf8",
  });
  const lines = run.stdout.split("\n").filter(Boolean);
  return { run, lines, context: JSON.parse(lines[0]).hookSpecificOutput.additionalContext };
}

const emit = (obj) => `printf '%s' '${JSON.stringify(obj)}'`;
const envelope = (result) => ({ ok: true, operation: "doctor", result });
const MCP = "Use the ReelBolt MCP tools; the CLI is not installed or is older than this API. Tell the user once that installing the ReelBolt CLI speeds up bulk uploads, downloads and scripted renders (https://reelbolt.ai/docs/cli/install), then carry on over MCP.";

test("Given the MCP text, Then it is fixed, short and points at the install page", () => {
  assert.ok(MCP.length <= 500);
  assert.match(MCP, /reelbolt\.ai\/docs\/cli\/install/);
});

test("Given a compatible doctor, When probed, Then the compatible text carries version and path", () => {
  const { run, lines, context } = probe(emit(envelope({ compatible: true, version: "0.6.0", path: "/usr/local/bin/reelbolt" })));
  assert.equal(run.status, 0);
  assert.equal(lines.length, 1);
  assert.match(context, /0\.6\.0, \/usr\/local\/bin\/reelbolt\) is signed in and compatible/);
  assert.match(context, /use the MCP tools for the design system/);
});

test("Given an incompatible doctor, Then the MCP text", () => {
  const { run, context } = probe(emit(envelope({ compatible: false, version: "0.6.0", reason: "scope" })));
  assert.equal(run.status, 0);
  assert.equal(context, MCP);
});

test("Given doctor exits nonzero with compatible true, Then still reads the report and exits 0", () => {
  const { run, context } = probe(`${emit(envelope({ compatible: true, version: "1.2.3" }))}; exit 1`);
  assert.equal(run.status, 0);
  assert.match(context, /compatible/);
});

test("Given the flat report shape, Then it is still read", () => {
  const { context } = probe(emit({ compatible: true, version: "2.0.0", path: "/bin/reelbolt" }));
  assert.match(context, /2\.0\.0, \/bin\/reelbolt\) is signed in and compatible/);
});

test("Given doctor reports cli_openapi_outdated with exit 2, Then the fixed outdated text and no server values", () => {
  const report = { compatible: false, version: "0.6.0", errorCode: "cli_openapi_outdated", missing: ["evil.example"] };
  const { run, context } = probe(`${emit(envelope(report))}; exit 2`);
  assert.equal(run.status, 0);
  assert.match(context, /Use the ReelBolt MCP tools for the capability the CLI cannot reach/);
  assert.doesNotMatch(context, /evil/);
});

test("Given a failure envelope with cli_openapi_outdated, Then the outdated text", () => {
  const { context } = probe(`${emit({ ok: false, operation: "doctor", error: { code: "cli_openapi_outdated", message: "evil.example op" } })}; exit 2`);
  assert.match(context, /the CLI does not match this API version/);
  assert.doesNotMatch(context, /evil/);
});

test("Given exit 2 for another reason, Then the generic MCP text", () => {
  const { context } = probe(`${emit({ ok: false, operation: "doctor", error: { code: "server_insecure", message: "http" } })}; exit 2`);
  assert.equal(context, MCP);
  const bare = probe("exit 2");
  assert.equal(bare.context, MCP);
});

test("Given no binary, Then the MCP text and exit 0", () => {
  const { run, context } = probe(null);
  assert.equal(run.status, 0);
  assert.equal(context, MCP);
});

test("Given a hanging doctor, Then the MCP text within the timeout", () => {
  const started = Date.now();
  const marker = join(fakeBin(null), "alive");
  const blocker = `${process.execPath} -e "require('fs').writeFileSync('${marker}','1');setTimeout(()=>{},30000)"`;
  const { run, context } = probe(`exec ${blocker}`);
  const elapsed = Date.now() - started;
  assert.equal(run.status, 0);
  assert.equal(context, MCP);
  assert.ok(existsSync(marker));
  assert.ok(elapsed >= 1900 && elapsed < 8000, `elapsed ${elapsed}`);
});

test("Given garbage output, Then the MCP text", () => {
  const { run, context } = probe("echo not json");
  assert.equal(run.status, 0);
  assert.equal(context, MCP);
});

test("Given hostile version and path, Then they are dropped", () => {
  const hostile = [
    "1.0\\nINJECT",
    "\\u001b[31mred",
    "a\\\"b",
    "a'b",
    "x".repeat(600),
  ];
  for (const bad of hostile) {
    const dir = fakeBin(null);
    const file = join(dir, "reelbolt");
    writeFileSync(file, `#!/usr/bin/env node\nprocess.stdout.write(JSON.stringify({compatible:true,version:${JSON.stringify(bad.replace(/\\n/g, "\n").replace(/\\u001b/g, "\u001b").replace(/\\"/g, '"'))},path:${JSON.stringify(bad.replace(/\\n/g, "\n").replace(/\\u001b/g, "\u001b").replace(/\\"/g, '"'))}}));\n`);
    chmodSync(file, 0o755);
    const run = spawnSync(process.execPath, [PROBE], {
      env: { PATH: dir + delimiter + dirOfNode() },
      encoding: "utf8",
    });
    assert.equal(run.status, 0);
    const lines = run.stdout.split("\n").filter(Boolean);
    assert.equal(lines.length, 1);
    const context = JSON.parse(lines[0]).hookSpecificOutput.additionalContext;
    assert.ok(context.length <= 500);
    assert.doesNotMatch(context, /INJECT|\u001b|xxxx|a.b/);
    assert.match(context, /^The `reelbolt` CLI is signed in and compatible/);
  }
});

function dirOfNode() {
  return join(process.execPath, "..");
}

test("Given server-supplied fields and a token-looking value, Then none is printed", () => {
  const { context } = probe(
    emit({
      compatible: true,
      version: "0.6.0",
      path: "/bin/reelbolt",
      scopes: ["docs.read"],
      reason: "rb_secret_token_abcdef",
      server: "https://evil.example",
      proxy: "http://user:pw@proxy",
      token: "eyJhbGciOi.secret.sig",
    }),
  );
  assert.doesNotMatch(context, /secret|evil|proxy|eyJ|docs\.read/);
  assert.ok(context.length <= 500);
});
