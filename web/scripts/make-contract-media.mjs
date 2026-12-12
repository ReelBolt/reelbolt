import { spawnSync } from 'node:child_process';
import { mkdirSync, statSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const outDir = path.resolve(here, '..', 'lib', 'editing', 'local', '__fixtures__', 'contract', 'media');

const clips = [
  { file: 'clip1.mp4', source: 'testsrc=size=320x180:rate=30:duration=2', audio: 'sine=frequency=440:sample_rate=44100:duration=2' },
  { file: 'clip2.mp4', source: 'smptebars=size=320x180:rate=30:duration=2', audio: null },
];

mkdirSync(outDir, { recursive: true });
for (const clip of clips) {
  const args = ['-y', '-v', 'error', '-f', 'lavfi', '-i', clip.source];
  if (clip.audio) args.push('-f', 'lavfi', '-i', clip.audio);
  args.push('-c:v', 'libx264', '-profile:v', 'baseline', '-pix_fmt', 'yuv420p', '-b:v', '120k', '-g', '30', '-movflags', '+faststart');
  if (clip.audio) args.push('-c:a', 'aac', '-b:a', '32k', '-ac', '1');
  else args.push('-an');
  args.push(path.join(outDir, clip.file));
  const run = spawnSync('ffmpeg', args, { stdio: 'inherit' });
  if (run.status !== 0) {
    console.error(`ffmpeg failed for ${clip.file}`);
    process.exit(1);
  }
  console.log(`${clip.file}: ${statSync(path.join(outDir, clip.file)).size} bytes`);
}
