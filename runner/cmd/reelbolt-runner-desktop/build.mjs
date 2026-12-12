#!/usr/bin/env node
// Build the window and put it where the Go embed can find it.
//
//   node runner/cmd/reelbolt-runner-desktop/build.mjs
//
// It runs the frontend's own build (Vite) and copies dist/ here, because
// go:embed cannot reach outside its own package directory. dist/ is NOT
// committed: only its .gitkeep, so a checkout that has never run this still
// compiles and says so in the window.
import { cpSync, existsSync, rmSync } from "node:fs";
import process from "node:process";
import { execFileSync } from "node:child_process";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));
const frontend = join(here, "..", "..", "frontend");

if (!existsSync(join(frontend, "package.json"))) {
  console.error("frontend not found at " + frontend);
  process.exit(1);
}

// Node refuses to spawn npm.cmd without a shell, and a shell is not needed:
// run npm's own entry script with this node. The arguments are fixed.
function npmCommand(args) {
  if (process.platform !== "win32") {
    return { file: "npm", args };
  }
  const cli = join(dirname(process.execPath), "node_modules", "npm", "bin", "npm-cli.js");
  if (!existsSync(cli)) {
    console.error("BUILD_NPM_NOT_FOUND: npm-cli.js is not next to node at " + cli);
    process.exit(1);
  }
  return { file: process.execPath, args: [cli, ...args] };
}

// The build runs tsc and vite from the frontend's own node_modules. Say so by
// name when they are not installed instead of letting the shell fail.
if (!existsSync(join(frontend, "node_modules", "typescript")) || !existsSync(join(frontend, "node_modules", "vite"))) {
  console.error("BUILD_DEPS_MISSING: run `npm ci --ignore-scripts` in " + frontend + " first");
  process.exit(1);
}

const npm = npmCommand(["run", "build"]);
execFileSync(npm.file, npm.args, { cwd: frontend, stdio: "inherit" });

const from = join(frontend, "dist");
const to = join(here, "dist");
rmSync(to, { recursive: true, force: true });
cpSync(from, to, { recursive: true });
console.log("copied " + from + " -> " + to);
