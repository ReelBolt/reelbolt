/**
 * Builds the timeline editor as a static export for the local app: `npm run build:local-editor`.
 *
 * EDITOR_TARGET=local is the build-time switch and the only supported value; any other value is refused
 * with EDITOR_TARGET_UNSUPPORTED. The hosted tree is never modified: web/ is copied into a staging directory
 * (<repo>/.local-editor-stage), node_modules is symlinked, the local layout, the one client route
 * (/app/editor/local/?project=&timeline=) and next.config.mjs from web/local-editor/ are overlaid, and
 * `next build` runs there with output: 'export'. The result is copied to web/.local-editor-out/.
 */
import { cpSync, existsSync, mkdirSync, readFileSync, realpathSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { spawnSync } from 'node:child_process';
import path from 'node:path';
import { findDrift } from './local-overlays.mjs';
import { fileURLToPath } from 'node:url';

const HOSTED_PAGE = "@/app/(app)/editor/[id]/timeline/[timelineId]/page";
const STAGED_PAGE_IMPORT = '@/local-staged/hosted-timeline-page';
const SKIPPED_TOP_LEVEL = new Set(['node_modules', '.next', '.local-editor-out', 'app', 'local-editor', 'proxy.ts', 'proxy.test.ts', 'next.config.ts', 'test', 'scripts', 'out']);
const APP_FILES = ['theme.ts', 'global.css'];

export class LocalBuildError extends Error {
  constructor(code, detail) {
    super(`${code}: ${detail}`);
    this.name = 'LocalBuildError';
  }
}

export function failWith(code, detail) {
  throw new LocalBuildError(code, detail);
}

const SECRET_FILE_NAMES = new Set(['.npmrc', '.netrc', '.pgpass']);

export function isSecretFile(name) {
  return name.startsWith('.env') || SECRET_FILE_NAMES.has(name) || /\.(pem|key)$/.test(name);
}

export function withStage(stageDir, work) {
  try {
    return work();
  } finally {
    rmSync(stageDir, { recursive: true, force: true });
  }
}

export function commonAncestor(a, b) {
  const left = a.split(path.sep);
  const right = b.split(path.sep);
  const shared = [];
  for (let i = 0; i < Math.min(left.length, right.length) && left[i] === right[i]; i += 1) shared.push(left[i]);
  return shared.join(path.sep) || path.sep;
}

export function isStagedFile(relative) {
  const parts = relative.split(path.sep);
  if (parts.length === 1 && SKIPPED_TOP_LEVEL.has(parts[0])) return false;
  if (parts.includes('__tests__') || parts.includes('node_modules')) return false;
  if (isSecretFile(parts[parts.length - 1])) return false;
  return !/\.test\.(ts|tsx)$/.test(parts[parts.length - 1]);
}

function stage(webDir, stageDir) {
  rmSync(stageDir, { recursive: true, force: true });
  mkdirSync(stageDir, { recursive: true });
  cpSync(webDir, stageDir, { recursive: true, filter: (source) => source === webDir || isStagedFile(path.relative(webDir, source)) });
  mkdirSync(path.join(stageDir, 'app', 'editor', 'local'), { recursive: true });
  for (const file of APP_FILES) cpSync(path.join(webDir, 'app', file), path.join(stageDir, 'app', file));
  cpSync(path.join(webDir, 'local-editor', 'root-layout.tsx'), path.join(stageDir, 'app', 'layout.tsx'));
  cpSync(path.join(webDir, 'local-editor', 'next.config.mjs'), path.join(stageDir, 'next.config.mjs'));
  const page = readFileSync(path.join(webDir, 'local-editor', 'route-page.tsx'), 'utf8');
  if (!page.includes(HOSTED_PAGE)) failWith('LOCAL_STAGE_DRIFT', 'the local route no longer imports the hosted timeline page');
  writeFileSync(path.join(stageDir, 'app', 'editor', 'local', 'page.tsx'), page.replace(HOSTED_PAGE, STAGED_PAGE_IMPORT));
  cpSync(path.join(webDir, 'local-editor', 'overlays'), stageDir, { recursive: true, force: true });
  mkdirSync(path.join(stageDir, 'local-staged'), { recursive: true });
  cpSync(path.join(webDir, 'app', '(app)', 'editor', '[id]', 'timeline', '[timelineId]', 'page.tsx'), path.join(stageDir, 'local-staged', 'hosted-timeline-page.tsx'));
}

function main() {
  try {
    build();
  } catch (error) {
    if (!(error instanceof LocalBuildError)) throw error;
    console.error(error.message);
    process.exit(1);
  }
}

function build() {
  const target = process.env.EDITOR_TARGET ?? 'local';
  if (target !== 'local') failWith('EDITOR_TARGET_UNSUPPORTED', `EDITOR_TARGET=${target}; only "local" is supported`);
  const webDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
  const stageDir = path.join(path.dirname(webDir), '.local-editor-stage');
  const outDir = path.join(webDir, '.local-editor-out');
  const modules = path.join(webDir, 'node_modules');
  if (!existsSync(modules)) failWith('LOCAL_BUILD_NO_DEPENDENCIES', 'run npm ci in web/ first');

  const drifted = findDrift(webDir);
  if (drifted.length > 0) failWith('LOCAL_OVERLAY_DRIFT', `overlay out of date: ${drifted.join(', ')}`);
  withStage(stageDir, () => {
    stage(webDir, stageDir);
    symlinkSync(realpathSync(modules), path.join(stageDir, 'node_modules'), 'dir');

    const env = {
      ...process.env,
      EDITOR_TARGET: 'local',
      NEXT_PUBLIC_EDITOR_TARGET: 'local',
      NEXT_TELEMETRY_DISABLED: '1',
      LOCAL_EDITOR_TURBOPACK_ROOT: commonAncestor(stageDir, realpathSync(modules)),
    };
    const tsc = spawnSync(process.execPath, [path.join(stageDir, 'node_modules', 'typescript', 'bin', 'tsc'), '--noEmit'], { cwd: stageDir, env, stdio: 'inherit' });
    if (tsc.status !== 0) failWith('LOCAL_BUILD_TYPES', 'the staged tree does not type-check');
    const nextBin = path.join(stageDir, 'node_modules', 'next', 'dist', 'bin', 'next');
    const result = spawnSync(process.execPath, [nextBin, 'build'], { cwd: stageDir, env, stdio: 'inherit' });
    if (result.status !== 0) failWith('LOCAL_BUILD_FAILED', `next build exited with ${result.status ?? result.signal}`);
    if (!existsSync(path.join(stageDir, 'out', 'editor', 'local', 'index.html'))) failWith('LOCAL_BUILD_NO_ROUTE', 'the export has no editor/local page');

    rmSync(outDir, { recursive: true, force: true });
    cpSync(path.join(stageDir, 'out'), outDir, { recursive: true });
  });
  console.log(`local editor written to ${outDir}`);
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) main();
