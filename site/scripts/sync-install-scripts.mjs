// Copies the command line's installers (cli/install.sh, cli/install.ps1) into public/ so that
// reelbolt.ai/install.sh and reelbolt.ai/install.ps1 are byte-identical to the ones in the release.
// The site's Docker build context is ./site, which has no ../cli, so a missing source is skipped
// with a notice rather than failing the image build. No dependencies: plain node.
//
//   node scripts/sync-install-scripts.mjs           copy the installers into public/
//   node scripts/sync-install-scripts.mjs --check   exit 1 if a copy is missing or differs (CI gate)
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

const siteDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const cliDir = path.resolve(siteDir, '..', 'cli');
const FILES = ['install.sh', 'install.ps1'];
const check = process.argv.includes('--check');

if (!existsSync(cliDir)) {
  console.log('install scripts: ../cli is absent (site image build context); skipping');
  process.exit(0);
}

let drift = 0;
for (const name of FILES) {
  const source = path.join(cliDir, name);
  const target = path.join(siteDir, 'public', name);
  if (!existsSync(source)) {
    console.error(`install scripts: ${source} is missing`);
    drift++;
    continue;
  }
  const want = readFileSync(source);
  const have = existsSync(target) ? readFileSync(target) : null;
  if (have !== null && want.equals(have)) continue;
  if (check) {
    console.error(`install scripts: public/${name} ${have === null ? 'is missing' : 'differs from cli/' + name}`);
    drift++;
    continue;
  }
  mkdirSync(path.dirname(target), { recursive: true });
  writeFileSync(target, want);
  console.log(`install scripts: copied cli/${name} -> public/${name}`);
}
if (drift > 0) {
  console.error('run `node scripts/sync-install-scripts.mjs` in site/ to refresh the copies');
  process.exit(1);
}
