import { createHash } from 'node:crypto';
import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const BEGIN_MARKER = /^\/\/ local-target:begin replaces=(\d+) hash=([0-9a-f]{12})$/;
const END_MARKER = '// local-target:end';
const ALLOWED_LINES = [
  /^import \{ CapabilityGate \} from '@\/components\/editor\/local\/CapabilityGate';$/,
  /^import \{ useCapabilityOn \} from '(?:@\/lib\/editing\/|(?:\.\.\/)+(?:editing\/)?)local\/context';$/,
  /^<CapabilityGate feature="[a-z-]+"(?: fallback=\{null\})?>$/,
  /^<\/CapabilityGate>$/,
];
const GATE_OPERAND = /useCapabilityOn\('[a-z-]+'\) && /g;

export const hashLines = (entries) => createHash('sha256').update(entries.map((entry) => entry.text).join('\n')).digest('hex').slice(0, 12);

const meaningful = (source) =>
  source
    .split('\n')
    .map((text, index) => ({ text: text.trim(), line: index + 1 }))
    .filter((entry) => entry.text !== '');

export function compareSources(overlaySource, hostedSource) {
  const hosted = meaningful(hostedSource);
  let cursor = 0;
  let open = null;
  for (const { text, line } of meaningful(overlaySource)) {
    if (open) {
      if (text !== END_MARKER) continue;
      if (cursor + open.replaces > hosted.length) return `line ${open.line}: the block replaces more lines than the hosted file has`;
      const replaced = hosted.slice(cursor, cursor + open.replaces);
      if (hashLines(replaced) !== open.hash) {
        return `line ${open.line}: the hosted lines ${replaced[0].line}-${replaced[replaced.length - 1].line} under this block changed (hash ${hashLines(replaced)}, recorded ${open.hash})`;
      }
      cursor += open.replaces;
      open = null;
      continue;
    }
    const begin = BEGIN_MARKER.exec(text);
    if (begin) {
      const replaces = Number(begin[1]);
      if (replaces < 1) return `line ${line}: a marked block must replace at least one hosted line (replaces=${replaces})`;
      open = { line, replaces, hash: begin[2] };
      continue;
    }
    if (text === END_MARKER) return `line ${line}: local-target:end without a begin`;
    if (ALLOWED_LINES.some((allowed) => allowed.test(text))) continue;
    const expected = hosted[cursor];
    const actual = text.replace(GATE_OPERAND, '');
    if (!expected || expected.text !== actual) {
      return `line ${line}: differs from the hosted source${expected ? ` (hosted line ${expected.line}: ${expected.text})` : ' (the hosted file ended)'}`;
    }
    cursor += 1;
  }
  if (open) return `line ${open.line}: local-target:begin is never closed`;
  if (cursor < hosted.length) return `the overlay ends before hosted line ${hosted[cursor].line}`;
  return null;
}

export function overlayFiles(dir, base = dir) {
  const out = [];
  for (const name of readdirSync(dir)) {
    const full = path.join(dir, name);
    if (statSync(full).isDirectory()) out.push(...overlayFiles(full, base));
    else out.push(path.relative(base, full));
  }
  return out.sort();
}

export function findDrift(webDir) {
  const overlays = path.join(webDir, 'local-editor', 'overlays');
  const drifted = [];
  for (const relative of overlayFiles(overlays)) {
    const original = path.join(webDir, relative);
    if (!existsSync(original)) {
      drifted.push(`${relative} (the hosted original is gone)`);
      continue;
    }
    const difference = compareSources(readFileSync(path.join(overlays, relative), 'utf8'), readFileSync(original, 'utf8'));
    if (difference) drifted.push(`${relative}: ${difference}`);
  }
  return drifted;
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const webDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
  const drifted = findDrift(webDir);
  if (drifted.length > 0) {
    console.error(`LOCAL_OVERLAY_DRIFT: the hosted file changed and its overlay did not follow:\n${drifted.join('\n')}`);
    process.exit(1);
  }
  console.log('local overlays match their hosted originals');
}
