import { spawn, spawnSync } from 'node:child_process';
import { createRequire } from 'node:module';
import { existsSync, mkdirSync, mkdtempSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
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

const PREVIEW_READY_WITHIN_MS = 120_000;
const FILE_STATE_TIMEOUT_MS = 90_000;
const CLEANED_WITHIN_MS = 60_000;
const BADGE_WORDS = /lighter copy|Preparing preview/i;
const CLIPS = ['Main Clip.mp4', 'HDR Clip.mp4', 'Odd Clip.avi'];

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

function make(name, args) {
  const made = spawnSync(ffmpeg, ['-v', 'error', '-y', ...args], { encoding: 'utf8' });
  if (made.status !== 0) fail('E2E_MEDIA_NOT_MADE', `${name}: ${made.stderr}`);
}

function makeMainClip(folder, colour) {
  make('Main Clip', [
    '-f', 'lavfi', '-i', `${colour}=size=1920x1080:rate=25:duration=24`,
    '-f', 'lavfi', '-i', 'sine=f=440:d=24',
    '-c:v', 'libx264', '-preset', 'ultrafast', '-pix_fmt', 'yuv420p', '-c:a', 'aac', '-shortest',
    path.join(folder, 'Main Clip.mp4'),
  ]);
}

function makeMedia(folder) {
  mkdirSync(folder, { recursive: true });
  makeMainClip(folder, 'testsrc2');
  make('HDR Clip', [
    '-f', 'lavfi', '-i', 'testsrc2=size=1920x1080:rate=25:duration=12',
    '-c:v', 'libx264', '-preset', 'ultrafast', '-pix_fmt', 'yuv420p10le',
    '-color_primaries', 'bt2020', '-color_trc', 'arib-std-b67', '-colorspace', 'bt2020nc',
    path.join(folder, 'HDR Clip.mp4'),
  ]);
  make('Odd Clip', [
    '-f', 'lavfi', '-i', 'testsrc=size=640x360:rate=25:duration=12',
    '-f', 'lavfi', '-i', 'sine=f=330:d=12',
    '-c:v', 'mpeg4', '-c:a', 'pcm_s16le', '-shortest',
    path.join(folder, 'Odd Clip.avi'),
  ]);
  make('beat', ['-f', 'lavfi', '-i', 'sine=f=220:d=12', path.join(folder, 'beat.wav')]);
  writeFileSync(path.join(folder, 'Broken.mp4'), Buffer.alloc(4096));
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

async function openEditor(browser, engine, project, timeline, record) {
  const { code } = await engineJson(engine, 'POST', '/api/public/v1/ui/bootstrap-code');
  const context = await browser.newContext({ viewport: { width: 1600, height: 1000 } });
  const page = await context.newPage();
  page.on('response', (response) => {
    const url = response.url();
    if (url.includes('/api/') && !url.endsWith('/workflows/events')) {
      record.push({ at: Date.now(), status: response.status(), method: response.request().method(), url: url.replace(engine.url, '') });
    }
  });
  await page.addInitScript(() => {
    window.__badges = [];
    window.setInterval(() => {
      const chip = document.querySelector('[data-testid="readiness-chip"]');
      window.__badges.push({ at: Date.now(), text: chip ? chip.textContent : null, state: chip ? chip.getAttribute('data-state') : null });
    }, 200);
  });
  const next = `/app/editor/local/?project=${project}&timeline=${timeline}`;
  await page.goto(`${engine.url}/app/bootstrap?code=${encodeURIComponent(code)}&next=${encodeURIComponent(next)}`);
  await page.getByTestId('editor-workspace').waitFor({ timeout: 30_000 });
  const full = page.getByTestId('simple-intro-full');
  if (await full.isVisible().catch(() => false)) await full.click();
  await page.getByTestId('transport-play').first().waitFor({ timeout: 30_000 });
  return { context, page };
}

async function addToEnd(page, fileName) {
  const tile = page.getByTestId('media-tile-wrap').filter({ hasText: fileName });
  await tile.getByTestId('media-tile-menu').click();
  await page.getByRole('menuitem', { name: /Add to end/ }).click();
  await page.getByRole('alert').filter({ hasText: 'Placed on' }).first().waitFor({ timeout: 15_000 });
}

async function badgeLog(page) {
  return page.evaluate(() => window.__badges ?? []);
}

async function waitForNoBadge(page, where, since) {
  const deadline = Date.now() + PREVIEW_READY_WITHIN_MS;
  for (;;) {
    const log = (await badgeLog(page)).filter((entry) => entry.at >= since);
    const last = log[log.length - 1];
    if (last && last.text === null && log.length > 5) return Date.now();
    if (last && last.text !== null && !BADGE_WORDS.test(last.text) && log.length > 5 && last.state === 'failed') return Date.now();
    if (Date.now() > deadline) fail('E2E_BADGE_NEVER_ENDED', `${where}: the viewer still says "${last?.text}" after ${PREVIEW_READY_WITHIN_MS / 1000} s`);
    await page.waitForTimeout(250);
  }
}

async function derivativeStates(page, project, fileId) {
  const answer = await inPage(page, `/api/v1/projects/${project}/media/file%3A${fileId}/derivatives/state`);
  if (answer.status !== 200) fail('E2E_STATE_ROUTE', `${answer.status} ${answer.body}`);
  return JSON.parse(answer.body).kinds;
}

async function waitForSettled(page, project, fileId, within) {
  const deadline = Date.now() + within;
  for (;;) {
    const kinds = await derivativeStates(page, project, fileId);
    if (Object.values(kinds).every((k) => ['ready', 'failed', 'not_needed'].includes(k.state))) return kinds;
    if (Date.now() > deadline) fail('E2E_DERIVATIVES_NOT_SETTLED', JSON.stringify(kinds));
    await page.waitForTimeout(500);
  }
}

function derivativeFiles(root, name) {
  const base = path.join(root, '.reelbolt', 'derivatives');
  const found = [];
  const walk = (dir) => {
    if (!existsSync(dir)) return;
    for (const entry of readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, entry.name);
      if (entry.isDirectory()) walk(full);
      else if (entry.name === name || name === '*') found.push({ file: full, mtime: statSync(full).mtimeMs, size: statSync(full).size });
    }
  };
  walk(base);
  return found;
}

function probe(file) {
  const answer = spawnSync(process.env.REELBOLT_E2E_FFPROBE ?? 'ffprobe', ['-v', 'error', '-select_streams', 'v:0', '-show_entries', 'stream=codec_name,pix_fmt,height', '-of', 'default=nw=1', file], { encoding: 'utf8' });
  return answer.stdout;
}

async function run() {
  requireEnvironment();
  const base = mkdtempSync(path.join(tmpdir(), 'reelbolt-e2e-derivatives-'));
  const root = path.join(base, 'root');
  const folder = path.join(root, 'hwtest');
  makeMedia(folder);
  const browser = await chromium.launch();
  let engine = await startEngine(root);
  const requests = [];
  try {
    const projects = await engineJson(engine, 'GET', '/api/public/v1/projects');
    const project = projects.data.find((p) => p.name === 'hwtest')?.id ?? fail('E2E_NO_PROJECT', 'the folder project is not listed');
    const timeline = (await engineJson(engine, 'POST', `/api/public/v1/projects/${project}/timelines`, { name: 'Timeline 1' })).id;

    step('open the editor and put the clips on the timeline');
    let editor = await openEditor(browser, engine, project, timeline, requests);
    const startedAt = Date.now();
    for (const name of [...CLIPS, 'beat.wav']) await addToEnd(editor.page, name);

    step('see the badge and watch it end within two minutes');
    const endedAt = await waitForNoBadge(editor.page, 'first open', startedAt);
    const seen = (await badgeLog(editor.page)).filter((entry) => entry.at >= startedAt && entry.text !== null);
    console.log(`badge texts seen: ${[...new Set(seen.map((entry) => entry.text))].join(' | ') || 'none'}; ended after ${Math.round((endedAt - startedAt) / 1000)} s`);

    step('every kind of every file is ready, failed with a name, or not needed');
    const files = JSON.parse((await inPage(editor.page, `/api/v1/projects/${project}/files`)).body);
    const idOf = (name) => files.find((f) => f.fileName === name)?.id ?? fail('E2E_FILE_MISSING', name);
    const states = {};
    for (const name of [...CLIPS, 'beat.wav', 'Broken.mp4']) {
      await inPage(editor.page, `/api/v1/projects/${project}/media/derivatives/request`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ mediaRef: `file:${idOf(name)}`, requestedBy: 'e2e' }),
      });
      states[name] = await waitForSettled(editor.page, project, idOf(name), PREVIEW_READY_WITHIN_MS);
    }
    for (const name of CLIPS) {
      if (states[name].proxy.state !== 'ready') fail('E2E_PROXY_NOT_READY', `${name}: ${JSON.stringify(states[name].proxy)}`);
      if (states[name].filmstrip.state !== 'ready') fail('E2E_FILMSTRIP_NOT_READY', `${name}: ${JSON.stringify(states[name].filmstrip)}`);
    }
    if (states['Main Clip.mp4'].waveformPeaks.state !== 'ready') fail('E2E_WAVEFORM_NOT_READY', JSON.stringify(states['Main Clip.mp4'].waveformPeaks));
    if (states['Odd Clip.avi'].waveformPeaks.state !== 'ready') fail('E2E_WAVEFORM_NOT_READY', JSON.stringify(states['Odd Clip.avi'].waveformPeaks));
    if (states['HDR Clip.mp4'].waveformPeaks.code !== 'NO_AUDIO_STREAM') fail('E2E_NO_AUDIO_CODE', JSON.stringify(states['HDR Clip.mp4'].waveformPeaks));
    if (states['beat.wav'].waveformPeaks.state !== 'ready' || states['beat.wav'].proxy.code !== 'NO_VIDEO_STREAM') fail('E2E_AUDIO_STATES', JSON.stringify(states['beat.wav']));
    if (states['Broken.mp4'].proxy.state !== 'failed' || !/^DERIVATIVE_/.test(states['Broken.mp4'].proxy.code ?? '')) fail('E2E_BROKEN_NOT_NAMED', JSON.stringify(states['Broken.mp4'].proxy));

    step('a file that cannot be read ends in a named failure in the viewer, not in waiting');
    await addToEnd(editor.page, 'Broken.mp4');
    const brokenAt = Date.now();
    const failedChip = editor.page.getByTestId('readiness-chip');
    await failedChip.waitFor({ timeout: PREVIEW_READY_WITHIN_MS });
    await editor.page.waitForFunction(() => document.querySelector('[data-testid="readiness-chip"]')?.getAttribute('data-state') === 'failed', null, { timeout: PREVIEW_READY_WITHIN_MS });
    const failedText = await failedChip.textContent();
    if (!/failed/i.test(failedText ?? '')) fail('E2E_FAILURE_NOT_SHOWN', `the viewer says "${failedText}" for a file that cannot be read`);
    await failedChip.click();
    const reasons = await editor.page.getByTestId('readiness-list').innerText();
    if (!/DERIVATIVE_[A-Z_]+/.test(reasons)) fail('E2E_FAILURE_NOT_NAMED', `the clip list says "${reasons}"`);
    console.log(`broken file shows "${failedText}" after ${Math.round((Date.now() - brokenAt) / 1000)} s`);
    await editor.page.keyboard.press('Escape');

    step('the proxies are small H.264 files and the viewer fetched one');
    const proxies = derivativeFiles(root, 'proxy.mp4');
    if (proxies.length !== CLIPS.length) fail('E2E_PROXY_FILES', `${proxies.length} proxy files for ${CLIPS.length} clips`);
    for (const proxy of proxies) {
      const facts = probe(proxy.file);
      if (!/codec_name=h264/.test(facts) || !/pix_fmt=yuv420p\b/.test(facts)) fail('E2E_PROXY_FORMAT', `${proxy.file}: ${facts}`);
    }
    const proxyReads = requests.filter((r) => /\/media\/derivatives\/[^/]+\.proxy\.0\/content/.test(r.url) && (r.status === 200 || r.status === 206));
    if (proxyReads.length === 0) fail('E2E_VIEWER_DID_NOT_PLAY_THE_PROXY', 'no proxy content request was answered');

    step('play and scrub');
    const timecode = editor.page.getByTestId('timecode-field').first();
    const before = await timecode.inputValue();
    await editor.page.getByTestId('transport-play').first().click();
    await editor.page.waitForTimeout(2500);
    await editor.page.getByTestId('transport-play').first().click();
    const after = await timecode.inputValue();
    if (after === before) fail('E2E_DID_NOT_PLAY', `the timecode stayed at ${before}`);
    await timecode.fill('00:00:05:00');
    await timecode.press('Enter');
    await editor.page.waitForTimeout(500);
    if ((await timecode.inputValue()) === after) fail('E2E_DID_NOT_SCRUB', `the timecode stayed at ${after}`);

    step('reload the editor: nothing is made again');
    const proxiesBefore = derivativeFiles(root, '*');
    const reloadAt = Date.now();
    await editor.page.reload();
    await editor.page.getByTestId('transport-play').first().waitFor({ timeout: 30_000 });
    await waitForNoBadge(editor.page, 'after reload', reloadAt);
    const afterReload = derivativeFiles(root, '*');
    if (JSON.stringify(proxiesBefore.map((f) => [f.file, f.mtime])) !== JSON.stringify(afterReload.map((f) => [f.file, f.mtime]))) fail('E2E_REBUILT_ON_RELOAD', 'a derivative file was written again after a reload');

    step('restart the engine: the copies are reused');
    await editor.context.close();
    await stopEngine(engine);
    engine = await startEngine(root);
    const restartAt = Date.now();
    editor = await openEditor(browser, engine, project, timeline, requests);
    await waitForNoBadge(editor.page, 'after the engine restart', restartAt);
    const afterRestart = derivativeFiles(root, '*');
    if (JSON.stringify(proxiesBefore.map((f) => [f.file, f.mtime])) !== JSON.stringify(afterRestart.map((f) => [f.file, f.mtime]))) fail('E2E_REBUILT_AFTER_RESTART', 'a derivative file was written again after the engine restarted');
    const reused = await derivativeStates(editor.page, project, idOf('Main Clip.mp4'));
    if (reused.proxy.state !== 'ready') fail('E2E_NOT_REUSED', JSON.stringify(reused.proxy));

    step('change a file: its copy is made again');
    const oldProxy = proxiesBefore.find((f) => f.file.endsWith('proxy.mp4') && f.file.includes(idOf('Main Clip.mp4').replaceAll('-', '')));
    if (!oldProxy) fail('E2E_OLD_PROXY_MISSING', 'the first proxy of Main Clip is not on disk');
    makeMainClip(folder, 'rgbtestsrc');
    const changedDeadline = Date.now() + FILE_STATE_TIMEOUT_MS;
    for (;;) {
      const kinds = await derivativeStates(editor.page, project, idOf('Main Clip.mp4'));
      if (kinds.proxy.state === 'idle') break;
      if (Date.now() > changedDeadline) fail('E2E_CHANGE_NOT_SEEN', JSON.stringify(kinds.proxy));
      await editor.page.waitForTimeout(500);
    }
    const changeAt = Date.now();
    await editor.page.reload();
    await editor.page.getByTestId('transport-play').first().waitFor({ timeout: 30_000 });
    await waitForNoBadge(editor.page, 'after the file changed', changeAt);
    const rebuilt = await waitForSettled(editor.page, project, idOf('Main Clip.mp4'), PREVIEW_READY_WITHIN_MS);
    if (rebuilt.proxy.state !== 'ready') fail('E2E_NOT_REBUILT', JSON.stringify(rebuilt.proxy));
    const newProxy = derivativeFiles(root, 'proxy.mp4').find((f) => f.file === oldProxy.file);
    if (!newProxy || newProxy.mtime === oldProxy.mtime) fail('E2E_PROXY_NOT_REPLACED', 'the proxy of the changed file was not written again');

    step('delete a file: its copies are removed and the answer is a named not found');
    const goneId = idOf('Odd Clip.avi');
    rmSync(path.join(folder, 'Odd Clip.avi'));
    const goneDeadline = Date.now() + FILE_STATE_TIMEOUT_MS;
    for (;;) {
      const list = JSON.parse((await inPage(editor.page, `/api/v1/projects/${project}/files`)).body);
      if (!list.some((f) => f.id === goneId)) break;
      if (Date.now() > goneDeadline) fail('E2E_DELETE_NOT_SEEN', JSON.stringify(list.map((f) => f.fileName)));
      await editor.page.waitForTimeout(500);
    }
    const stateOnGone = await inPage(editor.page, `/api/v1/projects/${project}/media/file%3A${goneId}/derivatives/state`);
    if (stateOnGone.status !== 404 || !/"code":"not_found"/.test(stateOnGone.body)) fail('E2E_GONE_STATE', `${stateOnGone.status} ${stateOnGone.body}`);
    const cleanDeadline = Date.now() + CLEANED_WITHIN_MS;
    while (derivativeFiles(root, '*').some((f) => f.file.includes(goneId.replaceAll('-', '')))) {
      if (Date.now() > cleanDeadline) fail('E2E_NOT_CLEANED', 'the copies of the deleted file are still on disk');
      await editor.page.waitForTimeout(500);
    }

    const bad = requests.filter((r) => /\/media\/(derivatives|file)/.test(r.url) && r.status >= 500);
    if (bad.length > 0) fail('E2E_SERVER_ERROR', JSON.stringify(bad));
    const calls = requests.filter((r) => r.url.includes('/derivatives') || r.url.includes('/filmstrip')).map((r) => `${r.status} ${r.method}`);
    const missing = requests.filter((r) => r.status === 404 && /\/media\//.test(r.url)).map((r) => r.url.replace(/[0-9a-f-]{32,36}/g, 'ID'));
    console.log(`404 answers: ${[...new Set(missing)].join(' ; ') || 'none'}`);
    console.log(`derivative calls ${calls.length}: ${[...new Set(calls)].join(', ')}`);
    await editor.context.close();
    console.log('E2E_DERIVATIVES_FLOW_OK');
  } finally {
    await browser.close();
    await stopEngine(engine).catch(() => undefined);
    rmSync(base, { recursive: true, force: true });
  }
}

run().catch((error) => {
  console.error(error.message);
  writeFileSync(path.join(tmpdir(), 'reelbolt-e2e-derivatives-last-error.txt'), String(error.stack));
  process.exit(1);
});
