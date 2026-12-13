(() => {
  if (window.__probeStarted) return;
  const cfg = window.__probeCfg;
  if (!cfg) return;
  const trimSlash = (value) => String(value).replace(/\/+$/, '');
  const onEditor = () => trimSlash(location.pathname).indexOf(trimSlash(cfg.editorPath)) === 0;
  const beacon = (phase) =>
    fetch(`${cfg.receiver}/phase?t=${encodeURIComponent(cfg.token)}`, { method: 'POST', mode: 'no-cors', body: JSON.stringify({ phase }) }).catch(() => {});
  if (!onEditor()) {
    beacon('script-seen-off-editor');
    return;
  }
  window.__probeStarted = true;
  const failure = (message) =>
    fetch(`${cfg.receiver}/error?t=${encodeURIComponent(cfg.token)}`, { method: 'POST', mode: 'no-cors', body: JSON.stringify({ message }) }).catch(() => {});
  window.addEventListener('error', (e) => failure(String(e.message)));
  window.addEventListener('unhandledrejection', (e) => failure('rejection: ' + String(e.reason)));
  const consoleError = console.error.bind(console);
  console.error = (...args) => { failure(args.map(String).join(' ')); consoleError(...args); };

  const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
  const stageLimitMs = 30000;
  const withLimit = (promise, ms) =>
    Promise.race([promise, new Promise((_, reject) => setTimeout(() => reject(new Error('timed out after ' + ms + 'ms')), ms))]);
  const attempt = async (fn, ms = stageLimitMs) => {
    try {
      return await withLimit(Promise.resolve().then(fn), ms);
    } catch (error) {
      return { error: String(error && error.message ? error.message : error) };
    }
  };
  const post = (kind, body) =>
    fetch(`${cfg.receiver}/${kind}?t=${encodeURIComponent(cfg.token)}`, { method: 'POST', mode: 'no-cors', body: JSON.stringify(body) }).catch(() => {});

  const capabilities = async () => {
    const caps = {};
    const canvas = document.createElement('canvas');
    const gl = canvas.getContext('webgl2');
    caps.webgl2 = !!gl;
    caps.webgl2Renderer = null;
    if (gl) {
      const info = gl.getExtension('WEBGL_debug_renderer_info');
      caps.webgl2Renderer = info ? gl.getParameter(info.UNMASKED_RENDERER_WEBGL) : gl.getParameter(gl.RENDERER);
      caps.webgl2Software = /swiftshader|llvmpipe|softpipe|software|basic render/i.test(String(caps.webgl2Renderer));
    }
    caps.videoDecoderApi = typeof VideoDecoder !== 'undefined';
    caps.audioDecoderApi = typeof AudioDecoder !== 'undefined';
    caps.videoDecoderH264 = false;
    if (caps.videoDecoderApi) {
      const result = await attempt(() => VideoDecoder.isConfigSupported({ codec: 'avc1.42E01E', codedWidth: 640, codedHeight: 360 }));
      caps.videoDecoderH264 = !!(result && result.supported);
      if (result && result.error) caps.videoDecoderH264Error = result.error;
    }
    caps.audioDecoderAAC = false;
    if (caps.audioDecoderApi) {
      const result = await attempt(() => AudioDecoder.isConfigSupported({ codec: 'mp4a.40.2', sampleRate: 44100, numberOfChannels: 2 }));
      caps.audioDecoderAAC = !!(result && result.supported);
      if (result && result.error) caps.audioDecoderAACError = result.error;
    }
    caps.mediaSource = typeof MediaSource !== 'undefined' && MediaSource.isTypeSupported('video/mp4; codecs="avc1.42E01E,mp4a.40.2"');
    const video = document.createElement('video');
    caps.canPlayH264 = video.canPlayType('video/mp4; codecs="avc1.42E01E"');
    caps.canPlayAAC = video.canPlayType('audio/mp4; codecs="mp4a.40.2"');
    caps.videoFrameApi = typeof VideoFrame !== 'undefined';
    caps.offscreenCanvas = typeof OffscreenCanvas !== 'undefined';
    caps.sharedArrayBuffer = typeof SharedArrayBuffer !== 'undefined';
    caps.crossOriginIsolated = !!self.crossOriginIsolated;
    return caps;
  };

  const playClip = async () => {
    const video = document.createElement('video');
    video.muted = true;
    video.playsInline = true;
    video.crossOrigin = 'anonymous';
    video.src = cfg.mediaUrl;
    video.style.cssText = 'position:fixed;left:0;top:0;width:2px;height:2px;opacity:0.01;pointer-events:none';
    document.body.appendChild(video);
    const outcome = { played: false, currentTime: 0, readyState: 0, width: 0, height: 0, frameUpload: false, frameUploadVia: null };
    await attempt(() => video.play());
    for (let i = 0; i < 40 && video.currentTime < 0.5; i++) await wait(100);
    outcome.currentTime = video.currentTime;
    outcome.readyState = video.readyState;
    outcome.width = video.videoWidth;
    outcome.height = video.videoHeight;
    outcome.played = video.currentTime >= 0.5 && video.videoWidth > 0;
    const gl = document.createElement('canvas').getContext('webgl2');
    if (gl && outcome.played) {
      const upload = await attempt(() => {
        const frame = new VideoFrame(video);
        const texture = gl.createTexture();
        gl.bindTexture(gl.TEXTURE_2D, texture);
        gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, frame);
        const glError = gl.getError();
        frame.close();
        return glError === gl.NO_ERROR ? { ok: true } : { error: `gl error ${glError}` };
      });
      outcome.frameUpload = !!upload.ok;
      outcome.frameUploadVia = upload.ok ? 'VideoFrame' : null;
      if (upload.error) outcome.frameUploadError = upload.error;
    }
    video.pause();
    video.remove();
    return outcome;
  };

  const sendKey = (key, code) => {
    for (const type of ['keydown', 'keyup']) {
      const init = { key, code, bubbles: true, cancelable: true };
      (document.activeElement || document.body).dispatchEvent(new KeyboardEvent(type, init));
    }
  };

  const timecodePattern = /^\d{2,}:\d{2}:\d{2}:\d{2,3}$/;
  const readTimecode = () => {
    for (const selector of ['[data-testid="timecode-field"]', '[data-testid="status-timecode"]']) {
      const element = document.querySelector(selector);
      const text = element ? String('value' in element ? element.value : element.textContent).trim() : '';
      if (timecodePattern.test(text)) return text;
    }
    return null;
  };

  const previewIsReady = () =>
    readTimecode() !== null &&
    !!document.querySelector('[data-testid="program-viewer"]') &&
    !document.querySelector('[data-testid="viewer-skeleton"], [data-testid="readiness-chip"]') &&
    !document.body.innerText.includes('Preview not ready');

  const waitUntil = async (ready) => {
    const since = Date.now();
    while (!ready() && Date.now() - since < cfg.editorWaitMs) await wait(250);
    return ready();
  };

  const sampleEveryMs = 500;

  const editorPlayback = async () => {
    await waitUntil(() => !!document.querySelector('canvas'));
    await wait(1500);
    const previewReady = await waitUntil(previewIsReady);
    await post('phase', { phase: 'editor-loaded' });
    await wait(cfg.shotSettleMs);
    const timecodeBefore = readTimecode();
    sendKey(' ', 'Space');
    await post('phase', { phase: 'playing' });
    const timecodeDuring = [];
    const startedAt = Date.now();
    while (Date.now() - startedAt < cfg.playMs) {
      await wait(sampleEveryMs);
      timecodeDuring.push(readTimecode());
    }
    sendKey(' ', 'Space');
    return {
      canvases: [...document.querySelectorAll('canvas')].map((c) => `${c.width}x${c.height}`),
      previewReady,
      timeDisplayFound: timecodeBefore !== null,
      timecodeBefore,
      timecodeDuring,
    };
  };

  (async () => {
    const result = { startedAt: new Date().toISOString(), userAgent: navigator.userAgent };
    await post('phase', { phase: 'boot' });
    await post('phase', { phase: 'capabilities' });
    result.capabilities = await attempt(capabilities);
    await post('phase', { phase: 'clip' });
    result.clip = await attempt(playClip, 60000);
    await post('phase', { phase: 'editor' });
    result.editor = await attempt(editorPlayback, 2 * cfg.editorWaitMs + cfg.shotSettleMs + cfg.playMs + stageLimitMs);
    result.finishedAt = new Date().toISOString();
    await post('result', result);
  })();
})();
