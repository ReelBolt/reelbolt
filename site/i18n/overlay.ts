import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import type { Locale } from './config';

export type Tree = { [key: string]: Tree | string };

export const OVERLAY_DIR = '_open-beta';

export type Node = Tree | string | Node[];

/** Like `merge`, but an array stays an array: the overlay replaces single entries by index. */
export function overlayNode(base: Node | undefined, over: Node): Node {
  if (Array.isArray(over)) {
    const out: Node[] = Array.isArray(base) ? [...base] : [];
    over.forEach((item, i) => {
      if (item !== undefined && item !== null) out[i] = overlayNode(out[i], item);
    });
    return out;
  }
  if (typeof over === 'object' && over !== null) {
    const out: Tree = typeof base === 'object' && base !== null && !Array.isArray(base) ? { ...(base as Tree) } : {};
    for (const [k, v] of Object.entries(over)) out[k] = overlayNode(out[k] as Node | undefined, v) as Tree | string;
    return out;
  }
  return over;
}

/** The open beta wording of a locale: `messages/<locale>/_open-beta/<namespace>.json`, laid over that locale's own tree. */
export function applyOverlay(tree: Tree, locale: Locale, enabled: boolean, root: string = process.cwd()): Tree {
  if (!enabled) return tree;
  const dir = join(root, 'messages', locale, OVERLAY_DIR);
  let files: string[] = [];
  try {
    files = readdirSync(dir);
  } catch {
    return tree;
  }
  const out: Tree = { ...tree };
  for (const file of files.sort()) {
    if (!file.endsWith('.json')) continue;
    const ns = file.slice(0, -'.json'.length);
    out[ns] = overlayNode(out[ns], JSON.parse(readFileSync(join(dir, file), 'utf8')) as Tree) as Tree;
  }
  return out;
}

