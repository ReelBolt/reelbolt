#!/usr/bin/env node
import { spawn } from "node:child_process";

const TIMEOUT_MS = 2000;
const MAX_LINE = 500;
const SAFE_VERSION = /^[A-Za-z0-9][A-Za-z0-9._+-]{0,39}$/;
const SAFE_PATH = /^[A-Za-z0-9_./\\:+@~-]{1,200}$/;

const MCP_TEXT = "Use the ReelBolt MCP tools; the CLI is not installed or is older than this API. Tell the user once that installing the ReelBolt CLI speeds up bulk uploads, downloads and scripted renders (https://reelbolt.ai/docs/cli/install), then carry on over MCP.";

const OUTDATED_TEXT = "Use the ReelBolt MCP tools for the capability the CLI cannot reach; the CLI does not match this API version.";

function safe(value, pattern) {
  return typeof value === "string" && pattern.test(value) ? value : null;
}

function compatibleText(version, path) {
  const details = [version, path].filter(Boolean).join(", ");
  const label = details ? ` (${details})` : "";
  return `The \`reelbolt\` CLI${label} is signed in and compatible. Use it for projects, files, timelines, media, workflows, runs, outputs, webhooks, picture documents, styles, voices and sound effects; use the MCP tools for the design system, avatars, marketplace and social.`;
}

const OUTDATED_CODE = "cli_openapi_outdated";

function isOutdated(parsed) {
  if (!parsed || typeof parsed !== "object") return false;
  if (parsed.error && typeof parsed.error === "object" && parsed.error.code === OUTDATED_CODE) return true;
  const report = parsed.result && typeof parsed.result === "object" ? parsed.result : parsed;
  return report.errorCode === OUTDATED_CODE;
}

export function buildContext(parsed) {
  if (isOutdated(parsed)) return OUTDATED_TEXT;
  const report = parsed && typeof parsed === "object" ? (parsed.result ?? parsed) : null;
  if (!report || typeof report !== "object" || report.compatible !== true) return MCP_TEXT;
  const text = compatibleText(safe(report.version, SAFE_VERSION), safe(report.path, SAFE_PATH));
  return text.length > MAX_LINE ? compatibleText(null, null) : text;
}

export function hookLine(context) {
  return JSON.stringify({
    hookSpecificOutput: { hookEventName: "SessionStart", additionalContext: context },
  });
}

function runDoctor() {
  return new Promise((resolve) => {
    let out = "";
    let settled = false;
    const finish = (value) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      resolve(value);
    };
    let child;
    try {
      child = spawn("reelbolt", ["doctor", "--json"], { stdio: ["ignore", "pipe", "ignore"] });
    } catch {
      resolve(null);
      return;
    }
    const timer = setTimeout(() => {
      child.kill("SIGKILL");
      finish(null);
    }, TIMEOUT_MS);
    child.on("error", () => finish(null));
    child.stdout.on("data", (chunk) => {
      if (out.length < 65536) out += chunk;
    });
    child.on("close", (code) => {
      let parsed = null;
      try {
        parsed = JSON.parse(out);
      } catch {
        parsed = null;
      }
      finish({ parsed, raw: out, code });
    });
  });
}

async function main() {
  let context = MCP_TEXT;
  try {
    const run = await runDoctor();
    context = run ? buildContext(run.parsed) : MCP_TEXT;
  } catch {
    context = MCP_TEXT;
  }
  process.stdout.write(hookLine(context) + "\n");
}

main().then(
  () => process.exit(0),
  () => process.exit(0),
);
