import { spawn, spawnSync } from 'node:child_process';
import { createRequire } from 'node:module';
import { mkdirSync, mkdtempSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const repo = path.resolve(here, '..', '..', '..');
const enginePath = process.env.REELBOLT_ENGINE_PATH;
const uiDir = process.env.REELBOLT_EDITOR_UI_DIR;
const ffmpeg = process.env.REELBOLT_E2E_FFMPEG ?? 'ffmpeg';
const playwrightFrom = process.env.REELBOLT_E2E_PLAYWRIGHT_FROM ?? path.join(repo, 'e2e', 'package.json');
const requireFrom = createRequire(playwrightFrom);
const { chromium } = requireFrom('playwright');

const FREE_KINDS = ['silence', 'shots', 'motion', 'events'];
const FILE_STATE_TIMEOUT_MS = 90_000;
const REFUSED_AS_MISSING = 'no longer in the project';

function fail(code, detail) {
  throw new Error(`${code}: ${detail}`);
}

function step(name) {
  console.log(`step ${name}`);
}

function requireEnvironment() {
  if (!enginePath) fail('E2E_ENGINE_PATH_MISSING', 'set REELBOLT_ENGINE_PATH to the engine program or its .dll');
  if (!uiDir) fail('E2E_EDITOR_UI_DIR_MISSING', 'set REELBOLT_EDITOR_UI_DIR to the exported local editor');
}

function makeMedia(folder) {
  mkdirSync(folder, { recursive: true });
  const clip = path.join(folder, 'My Clip.mp4');
  const made = spawnSync(
    ffmpeg,
    [
      '-v', 'error', '-y',
      '-f', 'lavfi', '-i', 'color=c=red:s=320x180:r=25:d=2',
      '-f', 'lavfi', '-i', 'color=c=blue:s=320x180:r=25:d=2',
      '-f', 'lavfi', '-i', 'color=c=green:s=320x180:r=25:d=2',
      '-f', 'lavfi', '-i', 'sine=f=440:d=2',
      '-f', 'lavfi', '-i', 'anullsrc=r=44100:cl=mono:d=2',
      '-f', 'lavfi', '-i', 'sine=f=660:d=2',
      '-filter_complex', '[0:v][1:v][2:v]concat=n=3:v=1:a=0[v];[3:a][4:a][5:a]concat=n=3:v=0:a=1[a]',
      '-map', '[v]', '-map', '[a]', '-c:v', 'libx264', '-pix_fmt', 'yuv420p', '-c:a', 'aac', '-shortest', clip,
    ],
    { encoding: 'utf8' },
  );
  if (made.status !== 0) fail('E2E_MEDIA_NOT_MADE', `${ffmpeg} failed: ${made.stderr}`);
  const beat = path.join(folder, 'beat.wav');
  const song = spawnSync(
    ffmpeg,
    ['-v', 'error', '-y', '-f', 'lavfi', '-i', 'aevalsrc=exprs=0.9*sin(2*PI*110*t)*exp(-30*mod(t\\,0.5))*lt(mod(t\\,0.5)\\,0.2):s=22050:d=16', beat],
    { encoding: 'utf8' },
  );
  if (song.status !== 0) fail('E2E_MEDIA_NOT_MADE', `${ffmpeg} failed on the music: ${song.stderr}`);
  return { clip, beat };
}

function startEngine(root) {
  const isDll = enginePath.endsWith('.dll');
  const child = spawn(isDll ? 'dotnet' : enginePath, [...(isDll ? [enginePath] : []), 'serve', '--root', root, '--ui', uiDir, '--port', '0'], {
    stdio: ['ignore', 'pipe', 'pipe'],
  });
  let stderr = '';
  child.stderr.on('data', (chunk) => {
    stderr += chunk;
  });
  return new Promise((resolve, reject) => {
    let out = '';
    const timer = setTimeout(() => reject(new Error(`E2E_ENGINE_NO_HANDSHAKE: ${stderr}`)), 60_000);
    child.stdout.on('data', (chunk) => {
      out += chunk;
      const line = out.split('\n').find((l) => l.startsWith('{'));
      if (line) {
        clearTimeout(timer);
        const handshake = JSON.parse(line);
        resolve({ child, url: handshake.url, token: handshake.token });
      }
    });
    child.on('exit', (code) => reject(new Error(`E2E_ENGINE_EXITED: ${code} ${stderr}`)));
  });
}

async function stopEngine(engine) {
  engine.child.removeAllListeners('exit');
  engine.child.kill('SIGTERM');
  await new Promise((resolve) => engine.child.once('exit', resolve));
}

async function engineJson(engine, method, route, body) {
  const response = await fetch(engine.url + route, {
    method,
    headers: { Authorization: `Bearer ${engine.token}`, ...(body ? { 'Content-Type': 'application/json' } : {}) },
    body: body ? JSON.stringify(body) : undefined,
  });
  if (!response.ok) fail('E2E_ENGINE_REFUSED', `${method} ${route} answered ${response.status}`);
  return response.json();
}

async function openEditor(browser, engine, project, timeline, record) {
  const { code } = await engineJson(engine, 'POST', '/api/public/v1/ui/bootstrap-code');
  const context = await browser.newContext({ viewport: { width: 1600, height: 1000 } });
  const page = await context.newPage();
  page.on('response', (response) => {
    const url = response.url();
    if (url.includes('/api/') && !url.endsWith('/workflows/events')) record.push({ status: response.status(), method: response.request().method(), url: url.replace(engine.url, '') });
  });
  const next = `/app/editor/local/?project=${project}&timeline=${timeline}`;
  await page.goto(`${engine.url}/app/bootstrap?code=${encodeURIComponent(code)}&next=${encodeURIComponent(next)}`);
  await page.getByTestId('editor-workspace').waitFor({ timeout: 30_000 });
  const full = page.getByTestId('simple-intro-full');
  const analyseTab = page.getByTestId('tab-analyse');
  await full.or(analyseTab).first().waitFor({ timeout: 30_000 });
  if (await full.isVisible()) await full.click();
  await analyseTab.waitFor({ timeout: 30_000 });
  return { context, page };
}

async function addToEnd(page, tileIndex) {
  await page.getByTestId('media-tile-menu').nth(tileIndex).click();
  await page.getByRole('menuitem', { name: /Add to end/ }).click();
  await page.getByRole('alert').filter({ hasText: 'Placed on' }).first().waitFor({ timeout: 15_000 });
}

async function kindStates(page, fileId) {
  return page.locator(`[data-testid^="analyse-kind-${fileId}-"]`).evaluateAll((nodes) =>
    nodes.map((node) => ({ kind: node.getAttribute('data-testid').split('-').pop(), state: node.getAttribute('data-state'), text: node.textContent })),
  );
}

async function waitForKinds(page, fileId, kinds, state) {
  const deadline = Date.now() + FILE_STATE_TIMEOUT_MS;
  for (;;) {
    const states = await kindStates(page, fileId);
    if (kinds.every((kind) => states.some((s) => s.kind === kind && s.state === state))) return states;
    if (Date.now() > deadline) fail('E2E_KINDS_NOT_SETTLED', `wanted ${kinds.join(',')} ${state}, saw ${JSON.stringify(states)}`);
    await page.waitForTimeout(500);
  }
}

async function assertNoMissingFileMessage(page, where) {
  const text = (await page.locator('body').innerText()).toLowerCase();
  if (text.includes(REFUSED_AS_MISSING)) fail('E2E_REFUSED_AS_MISSING', `${where}: the editor says the file is not in the project`);
}

async function inPage(page, route, init) {
  return page.evaluate(
    async ([target, options]) => {
      const response = await fetch(target, options);
      const text = await response.text();
      return { status: response.status, body: text };
    },
    [route, init ?? {}],
  );
}

async function run() {
  requireEnvironment();
  const base = mkdtempSync(path.join(tmpdir(), 'reelbolt-e2e-analysis-'));
  const root = path.join(base, 'root');
  const folder = path.join(root, 'hwtest');
  const media = makeMedia(folder);
  const browser = await chromium.launch();
  let engine = await startEngine(root);
  const requests = [];
  try {
    const projects = await engineJson(engine, 'GET', '/api/public/v1/projects');
    const project = projects.data.find((p) => p.name === 'hwtest')?.id ?? fail('E2E_NO_PROJECT', 'the folder project is not listed');
    const timeline = (await engineJson(engine, 'POST', `/api/public/v1/projects/${project}/timelines`, { name: 'Timeline 1' })).id;

    step('open the editor and add the video and the music to the timeline');
    let editor = await openEditor(browser, engine, project, timeline, requests);
    await addToEnd(editor.page, 0);
    await addToEnd(editor.page, 1);

    step('analyse the video: silence, shots, motion, events');
    const files = JSON.parse((await inPage(editor.page, `/api/v1/projects/${project}/files`)).body);
    const song = files.find((f) => f.fileName === 'beat.wav').id;
    const clipId = files.find((f) => f.fileName === 'My Clip.mp4').id;
    await editor.page.getByTestId('tab-analyse').click();
    const videoRun = editor.page.getByTestId(`analyse-run-${clipId}`);
    await videoRun.waitFor({ timeout: 30_000 });
    await videoRun.click();
    const settled = await waitForKinds(editor.page, clipId, FREE_KINDS, 'ready');
    await assertNoMissingFileMessage(editor.page, 'after Analyse');
    const silence = settled.find((s) => s.kind === 'silence');
    if (!/[1-9]\d* quiet stretch/.test(silence.text)) fail('E2E_SUMMARY_WRONG', `silence says "${silence.text}" for a clip with two quiet seconds`);
    const shots = settled.find((s) => s.kind === 'shots');
    if (!/[1-9]\d* shot/.test(shots.text)) fail('E2E_SUMMARY_WRONG', `shots says "${shots.text}" for a clip with three scenes`);
    console.log(`kinds ${JSON.stringify(settled.map((s) => `${s.kind}:${s.state}`))}`);

    step('the transcript is refused in plain words and never as a missing file');
    const transcript = settled.find((s) => s.kind === 'transcript');
    if (transcript.state !== 'not_applicable') fail('E2E_TRANSCRIPT_STATE', `transcript is ${transcript.state}`);
    if (!/Add a transcription key in the ReelBolt app: Settings > AI keys\./.test(transcript.text)) fail('E2E_TRANSCRIPT_TEXT', transcript.text);

    step('beats of the music through Cut to the music');
    await editor.page.getByText('Cut to the music', { exact: true }).first().click();
    const deadline = Date.now() + FILE_STATE_TIMEOUT_MS;
    for (;;) {
      const states = JSON.parse((await inPage(editor.page, `/api/v1/projects/${project}/media/file:${song}/analysis`)).body);
      if (states.kinds.beats.state === 'ready') break;
      if (Date.now() > deadline) fail('E2E_BEATS_NOT_READY', JSON.stringify(states.kinds.beats));
      await editor.page.waitForTimeout(500);
    }
    await assertNoMissingFileMessage(editor.page, 'after Cut to the music');

    step('every kind answers its stored data in the shape the panels read');
    const shapes = { silence: 'ranges', shots: 'shots', motion: 'windows', events: 'events' };
    for (const [kind, key] of Object.entries(shapes)) {
      const answer = await inPage(editor.page, `/api/v1/projects/${project}/media/file%3A${clipId}/analysis/${kind}`);
      if (answer.status !== 200 || !Array.isArray(JSON.parse(answer.body)[key])) fail('E2E_DATA_SHAPE', `${kind}: ${answer.status} ${answer.body.slice(0, 120)}`);
    }
    const beats = await inPage(editor.page, `/api/v1/projects/${project}/media/file%3A${song}/analysis/beats`);
    if (beats.status !== 200 || !(JSON.parse(beats.body).bpm > 0)) fail('E2E_DATA_SHAPE', `beats: ${beats.status} ${beats.body.slice(0, 120)}`);

    step('derivatives and the preview source');
    const derivatives = await inPage(editor.page, `/api/v1/projects/${project}/media/file%3A${clipId}/derivatives`);
    const filmstrip = await inPage(editor.page, `/api/v1/projects/${project}/media/file%3A${clipId}/filmstrip`);
    const original = await inPage(editor.page, `/api/v1/projects/${project}/files/${clipId}/media`);
    console.log(`derivatives ${derivatives.status} ${derivatives.body}; filmstrip ${filmstrip.status}; original ${original.status}`);
    if (derivatives.status !== 200 || filmstrip.status !== 200 || original.status !== 200) fail('E2E_PREVIEW_SOURCE', 'the engine did not answer the derivative list, the filmstrip and the original');

    step('reload the page');
    await editor.page.reload();
    await editor.page.getByTestId('tab-analyse').click();
    await waitForKinds(editor.page, clipId, FREE_KINDS, 'ready');
    await assertNoMissingFileMessage(editor.page, 'after reload');

    step('restart the engine and open the same project again');
    await editor.context.close();
    await stopEngine(engine);
    engine = await startEngine(root);
    editor = await openEditor(browser, engine, project, timeline, requests);
    await editor.page.getByTestId('tab-analyse').click();
    await waitForKinds(editor.page, clipId, FREE_KINDS, 'ready');
    await editor.page.getByTestId(`analyse-run-${clipId}`).click();
    await waitForKinds(editor.page, clipId, FREE_KINDS, 'ready');
    await assertNoMissingFileMessage(editor.page, 'after the engine restarted');

    step('the folder changes: the video is renamed and keeps its reference, then deleted and is refused as not_found');
    renameSync(media.clip, path.join(folder, 'Renamed.mp4'));
    const renamedDeadline = Date.now() + FILE_STATE_TIMEOUT_MS;
    for (;;) {
      const list = JSON.parse((await inPage(editor.page, `/api/v1/projects/${project}/files`)).body);
      if (list.some((f) => f.fileName === 'Renamed.mp4') && !list.some((f) => f.fileName === 'My Clip.mp4')) break;
      if (Date.now() > renamedDeadline) fail('E2E_RENAME_NOT_SEEN', JSON.stringify(list.map((f) => f.fileName)));
      await editor.page.waitForTimeout(500);
    }
    const afterRename = await inPage(editor.page, `/api/v1/projects/${project}/media/file%3A${clipId}/analysis`);
    if (afterRename.status !== 200) fail('E2E_RENAME_LOST_THE_FILE', `a renamed file keeps its reference, saw ${afterRename.status} ${afterRename.body.slice(0, 160)}`);
    rmSync(path.join(folder, 'Renamed.mp4'));
    const goneDeadline = Date.now() + FILE_STATE_TIMEOUT_MS;
    for (;;) {
      const list = JSON.parse((await inPage(editor.page, `/api/v1/projects/${project}/files`)).body);
      if (!list.some((f) => f.id === clipId)) break;
      if (Date.now() > goneDeadline) fail('E2E_DELETE_NOT_SEEN', JSON.stringify(list.map((f) => f.fileName)));
      await editor.page.waitForTimeout(500);
    }
    const startOnGone = await inPage(editor.page, `/api/v1/projects/${project}/media/file%3A${clipId}/analysis`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ kinds: ['shots'] }),
    });
    if (startOnGone.status !== 404 || !/"code":"not_found"/.test(startOnGone.body)) fail('E2E_GONE_START', `${startOnGone.status} ${startOnGone.body}`);
    const dataOnGone = await inPage(editor.page, `/api/v1/projects/${project}/media/file%3A${clipId}/analysis/shots`);
    if (dataOnGone.status !== 404 || !/"code":"not_found"/.test(dataOnGone.body)) fail('E2E_GONE_DATA', `${dataOnGone.status} ${dataOnGone.body}`);

    const bad = requests.filter((r) => r.url.includes('/analysis') && r.status >= 500);
    if (bad.length > 0) fail('E2E_SERVER_ERROR', JSON.stringify(bad));
    const analysisCalls = requests.filter((r) => r.url.includes('/analysis')).map((r) => `${r.status} ${r.method}`);
    console.log(`analysis calls ${analysisCalls.length}: ${[...new Set(analysisCalls)].join(', ')}`);
    await editor.context.close();
    console.log('E2E_ANALYSIS_FLOW_OK');
  } finally {
    await browser.close();
    await stopEngine(engine).catch(() => undefined);
    rmSync(base, { recursive: true, force: true });
  }
}

run().catch((error) => {
  console.error(error.message);
  writeFileSync(path.join(tmpdir(), 'reelbolt-e2e-analysis-last-error.txt'), String(error.stack));
  process.exit(1);
});
