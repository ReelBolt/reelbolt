import { createReadStream, existsSync, readFileSync, statSync } from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
export const FIXTURE_DIR = path.resolve(here, '..', 'lib', 'editing', 'local', '__fixtures__', 'contract');
export const TOKEN_COOKIE = 'reelbolt_engine_token';
export const CAPABILITY_MODES = ['available', 'unavailable', 'malformed', 'down', 'not-json'];

const MIME = {
  '.html': 'text/html; charset=utf-8',
  '.js': 'text/javascript',
  '.css': 'text/css',
  '.json': 'application/json',
  '.svg': 'image/svg+xml',
  '.png': 'image/png',
  '.woff2': 'font/woff2',
  '.mp4': 'video/mp4',
  '.ico': 'image/x-icon',
  '.txt': 'text/plain',
  '.map': 'application/json',
};

const fixture = (name) => JSON.parse(readFileSync(path.join(FIXTURE_DIR, `${name}.json`), 'utf8'));
const media = (name) => path.join(FIXTURE_DIR, 'media', name);

const sendJson = (res, status, body, extra = {}) => {
  res.writeHead(status, { 'content-type': 'application/json', 'cache-control': 'no-store', ...extra });
  res.end(JSON.stringify(body));
};

export function parseRange(header, size) {
  if (header === undefined || header === null) return null;
  const value = String(header).trim();
  if (!/^bytes=/i.test(value)) return null;
  const match = /^bytes=(\d*)-(\d*)$/i.exec(value);
  if (!match || size === 0 || (match[1] === '' && match[2] === '')) return { unsatisfiable: true };
  if (match[1] === '') {
    const last = Number(match[2]);
    if (last === 0) return { unsatisfiable: true };
    const start = Math.max(0, size - last);
    return { start, end: size - 1 };
  }
  const start = Number(match[1]);
  const end = match[2] === '' ? size - 1 : Math.min(Number(match[2]), size - 1);
  if (start >= size || (match[2] !== '' && Number(match[2]) < start)) return { unsatisfiable: true };
  return { start, end };
}

function sendFile(req, res, file, headers = {}) {
  const size = statSync(file).size;
  const base = { 'content-type': MIME[path.extname(file)] ?? 'application/octet-stream', 'accept-ranges': 'bytes', ...headers };
  const range = req.headers.range ? parseRange(req.headers.range, size) : null;
  if (range?.unsatisfiable) {
    res.writeHead(416, { ...base, 'content-range': `bytes */${size}` });
    return res.end();
  }
  if (range) {
    res.writeHead(206, { ...base, 'content-range': `bytes ${range.start}-${range.end}/${size}`, 'content-length': range.end - range.start + 1 });
    if (req.method === 'HEAD') return res.end();
    return createReadStream(file, { start: range.start, end: range.end }).pipe(res);
  }
  res.writeHead(200, { ...base, 'content-length': size });
  if (req.method === 'HEAD') return res.end();
  return createReadStream(file).pipe(res);
}

const readBody = (req) =>
  new Promise((resolve) => {
    const chunks = [];
    req.on('data', (chunk) => chunks.push(chunk));
    req.on('end', () => {
      try {
        resolve(JSON.parse(Buffer.concat(chunks).toString('utf8') || 'null'));
      } catch {
        resolve(null);
      }
    });
  });

export function createContractStub({ uiDir = '', capabilities = 'available', token = '' } = {}) {
  const base = fixture('edit-timeline');
  const files = fixture('files');
  const fileNames = new Map(files.map((entry) => [entry.id, entry.fileName]));
  const state = { timeline: structuredClone(base), history: [], renders: [], requested: new Map(), log: [], consent: null, ai: { voice: false, video: false }, jobs: new Map() };

  const capabilityAnswer = (res) => {
    if (capabilities === 'down') return sendJson(res, 503, { code: 'not_available_locally', message: 'The local engine is not ready.' });
    if (capabilities === 'not-json') {
      res.writeHead(200, { 'content-type': 'text/plain', 'cache-control': 'no-store' });
      return res.end('not json');
    }
    const name = capabilities === 'malformed' ? 'capabilities.malformed' : capabilities === 'unavailable' ? 'capabilities.unavailable' : 'capabilities.available';
    return sendJson(res, 200, fixture(name));
  };

  const authorised = (req) => {
    if (!token) return true;
    const cookies = String(req.headers.cookie ?? '').split(/;\s*/);
    return cookies.includes(`${TOKEN_COOKIE}=${token}`);
  };

  async function api(req, res, url) {
    const p = url.pathname;
    const method = req.method ?? 'GET';
    if (p === '/api/v1/local/capabilities' && method === 'GET') return capabilityAnswer(res);
    const project = /^\/api\/v1\/projects\/[0-9a-f-]{36}(\/.*)?$/.exec(p);
    const rest = project ? (project[1] ?? '') : null;
    if (rest !== null) {
      const timeline = /^\/edit-timelines\/[0-9a-f-]{36}(\/.*)?$/.exec(rest);
      if (timeline) {
        const sub = timeline[1] ?? '';
        if (sub === '' && method === 'GET') return sendJson(res, 200, state.timeline);
        if (sub === '' && method === 'PATCH') {
          const body = await readBody(req);
          if (!body || typeof body.baseRevision !== 'number' || !Array.isArray(body.ops) || typeof body.document !== 'object') {
            return sendJson(res, 400, [{ path: '$', message: 'baseRevision, ops and document are required' }]);
          }
          if (body.baseRevision !== state.timeline.revision) return sendJson(res, 409, { currentRevision: state.timeline.revision });
          state.history.push({ revision: state.timeline.revision + 1, createdAt: new Date().toISOString(), ops: body.ops, hasSnapshot: false });
          state.timeline = { ...state.timeline, revision: state.timeline.revision + 1, document: body.document, updatedAt: new Date().toISOString() };
          return sendJson(res, 200, state.timeline);
        }
        if (sub === '/history' && method === 'GET') {
          return sendJson(res, 200, { id: state.timeline.id, currentRevision: state.timeline.revision, entries: state.history, restorableRevisions: [state.timeline.revision] });
        }
        if (sub === '/versions' && method === 'GET') return sendJson(res, 200, fixture('edit-timeline-versions'));
        if (sub === '/renders' && method === 'GET') return sendJson(res, 200, state.renders);
        if (sub === '/render' && method === 'POST') {
          const accepted = fixture('render-accepted');
          state.renders = [{ ...fixture('render-passed'), revision: state.timeline.revision }];
          return sendJson(res, 202, { ...accepted, revision: state.timeline.revision });
        }
        if (sub === '/feature' && method === 'GET') return sendJson(res, 404, fixture('feature-refused'));
        return sendJson(res, 404, { code: 'not_available_locally', message: `${method} ${p} is not served by the contract stub` });
      }
      if (rest === '/edit-timelines' && method === 'GET') return sendJson(res, 200, fixture('edit-timelines'));
      if (rest === '/media' && method === 'GET') return sendJson(res, 200, fixture('media-pool'));
      if (rest === '/media/bins' && method === 'GET') return sendJson(res, 200, fixture('media-bins'));
      if (rest === '/media/annotations' && method === 'GET') return sendJson(res, 200, fixture('media-annotations'));
      if (rest === '/local/transcription' && method === 'GET') {
        return sendJson(res, 200, { ...fixture('transcription'), consent: state.consent !== null, consentedAt: state.consent });
      }
      if (rest === '/local/transcription-consent' && method === 'PUT') {
        state.consent = new Date().toISOString();
        return sendJson(res, 200, { ...fixture('transcription'), consent: true, consentedAt: state.consent });
      }
      if (rest === '/local/transcription-consent' && method === 'DELETE') {
        state.consent = null;
        return sendJson(res, 200, { ...fixture('transcription'), consent: false, consentedAt: null });
      }
      const aiRoute = /^\/local\/ai\/(voice|video)(\/.*)?$/.exec(rest);
      if (aiRoute) {
        const cap = aiRoute[1];
        const sub = aiRoute[2] ?? '';
        const status = () => ({ ...fixture('ai-status'), ...(cap === 'video' ? { mode: 'cloud', cloud: true, providerHost: null, capUsd: null } : {}), consent: state.ai[cap] });
        if (sub === '' && method === 'GET') return sendJson(res, 200, status());
        if (sub === '/consent' && method === 'PUT') {
          state.ai[cap] = true;
          return sendJson(res, 200, status());
        }
        if (sub === '/consent' && method === 'DELETE') {
          state.ai[cap] = false;
          return sendJson(res, 200, status());
        }
        if (sub === '/estimate' && method === 'POST') return sendJson(res, 200, cap === 'voice' ? fixture('ai-estimate') : { estimate: { kind: 'credits', low: 40, high: 60, balanceCredits: 500 }, affordable: true });
        if (sub === '/start' && method === 'POST') {
          const body = await readBody(req);
          if (!state.ai[cap]) return sendJson(res, 409, fixture('ai-refusal'));
          const accepted = body?.acceptedEstimate;
          if (!body || body.acceptEstimate !== true || !accepted || typeof accepted.high !== 'number') return sendJson(res, 409, { code: 'ai_estimate_not_accepted', message: 'Accept the estimate first.' });
          const started = fixture('ai-start');
          state.jobs.set(started.jobId, 0);
          return sendJson(res, 202, started);
        }
      }
      const aiJob = /^\/local\/ai\/jobs\/([0-9a-f-]{36})(\/cancel)?$/.exec(rest);
      if (aiJob && state.jobs.has(aiJob[1])) {
        if (aiJob[2] && method === 'POST') {
          state.jobs.delete(aiJob[1]);
          return sendJson(res, 200, { state: 'cancelled' });
        }
        if (!aiJob[2] && method === 'GET') {
          const polls = state.jobs.get(aiJob[1]) + 1;
          state.jobs.set(aiJob[1], polls);
          return sendJson(res, 200, polls < 2 ? { ...fixture('ai-job'), state: 'running', fileId: null } : fixture('ai-job'));
        }
      }
      if (rest === '/files' && method === 'GET') return sendJson(res, 200, fixture('files'));
      if (rest === '/media/derivatives/request' && method === 'POST') {
        const body = await readBody(req);
        const ref = typeof body?.mediaRef === 'string' ? body.mediaRef : '';
        state.requested.set(ref, (state.requested.get(ref) ?? 0) + 1);
        return sendJson(res, 202, { ...fixture('derivatives-request'), mediaRef: ref });
      }
      const mediaRoute = /^\/media\/(file(?::|%3A)[0-9a-f-]{36})\/(derivatives|filmstrip|analysis)$/i.exec(rest);
      if (mediaRoute && method === 'GET') {
        const names = { derivatives: 'media-derivatives', filmstrip: 'media-filmstrip', analysis: 'media-analysis' };
        const answer = fixture(names[mediaRoute[2]]);
        return sendJson(res, 200, mediaRoute[2] === 'analysis' ? { ...answer, mediaRef: decodeURIComponent(mediaRoute[1]) } : answer);
      }
      const content = /^\/files\/([0-9a-f-]{36})\/(media|content|download)$/.exec(rest);
      if (content && (method === 'GET' || method === 'HEAD')) {
        const name = fileNames.get(content[1]);
        if (!name) return sendJson(res, 404, { code: 'not_found', message: 'No such file.' });
        return sendFile(req, res, media(name), { 'cache-control': 'no-store' });
      }
    }
    if (p === '/api/v1/editor/preferences' && method === 'GET') return sendJson(res, 200, fixture('editor-preferences'));
    if (p === '/api/v1/workflows/events' && method === 'GET') {
      res.writeHead(200, { 'content-type': 'text/event-stream', 'cache-control': 'no-store' });
      return res.write(': ok\n\n');
    }
    return sendJson(res, 404, { code: 'not_available_locally', message: `${method} ${p} is not served by the contract stub` });
  }

  function serveUi(req, res, url) {
    const root = path.resolve(uiDir);
    if (!uiDir || !existsSync(root)) {
      res.writeHead(404);
      return res.end('no ui directory');
    }
    if (url.pathname === '/app') {
      res.writeHead(308, { location: '/app/' });
      return res.end();
    }
    const relative = decodeURIComponent(url.pathname.slice('/app'.length));
    let file = path.join(root, relative);
    if (file !== root && !file.startsWith(root + path.sep)) {
      res.writeHead(403);
      return res.end();
    }
    if (existsSync(file) && statSync(file).isDirectory()) {
      if (!url.pathname.endsWith('/')) {
        res.writeHead(308, { location: `${url.pathname}/${url.search}` });
        return res.end();
      }
      file = path.join(file, 'index.html');
    }
    if (!existsSync(file)) {
      res.writeHead(404);
      return res.end('not found');
    }
    const immutable = url.pathname.startsWith('/app/_next/static/');
    return sendFile(req, res, file, { 'cache-control': immutable ? 'public, max-age=31536000, immutable' : 'no-store' });
  }

  const server = http.createServer(async (req, res) => {
    const url = new URL(req.url ?? '/', 'http://localhost');
    if (url.pathname === '/__log') return sendJson(res, 200, state.log);
    if (url.pathname === '/__requested') return sendJson(res, 200, Object.fromEntries(state.requested));
    const isApi = url.pathname.startsWith('/api/');
    if (!isApi && !(url.pathname === '/app' || url.pathname.startsWith('/app/'))) {
      res.writeHead(404);
      return res.end();
    }
    if (!authorised(req)) return sendJson(res, 401, { code: 'unauthorized', message: 'The engine token is missing or wrong.' });
    state.log.push(`${req.method} ${url.pathname}${url.search}${req.headers.range ? ` [${req.headers.range}]` : ''}`);
    return isApi ? api(req, res, url) : serveUi(req, res, url);
  });

  return { server, state };
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const args = process.argv.slice(2);
  const option = (name, fallback) => {
    const at = args.indexOf(`--${name}`);
    return at >= 0 ? args[at + 1] : fallback;
  };
  const mode = option('caps', 'available');
  if (!CAPABILITY_MODES.includes(mode)) {
    console.error(`--caps must be one of ${CAPABILITY_MODES.join(', ')}`);
    process.exit(2);
  }
  const { server } = createContractStub({ uiDir: option('ui', ''), capabilities: mode, token: option('token', '') });
  server.listen(Number(option('port', 0)), '127.0.0.1', () => {
    const { port } = server.address();
    console.log(JSON.stringify({ url: `http://127.0.0.1:${port}`, caps: mode }));
  });
}
