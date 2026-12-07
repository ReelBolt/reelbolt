import { expect, test } from '@playwright/test';
import { chromium } from '@playwright/test';
import * as os from 'os';

/**
 * Decode ceiling of the browser itself, independent of the preview pipeline: encodes 90 frames of 1280x720 H.264 in the
 * page, then decodes 450 of them with a bare `VideoDecoder` per hardware hint, with and without a `texImage2D` upload of
 * every frame, on each graphics path. It also records the `isConfigSupported` answers. Results are attached as JSON with
 * the renderer string and the machine load average; nothing is asserted about speed, only that the software path decodes.
 *
 * Needs `EDITOR_E2E_PERF_CHROME` (the browser to launch, e.g. /usr/bin/google-chrome).
 */

const CHROME = process.env.EDITOR_E2E_PERF_CHROME;

const PATHS: Record<string, string[]> = {
  vulkan: ['--use-angle=vulkan', '--enable-features=Vulkan', '--ignore-gpu-blocklist', '--enable-gpu-rasterization'],
  egl: ['--use-gl=angle', '--use-angle=gl-egl', '--enable-features=VaapiVideoDecoder,VaapiVideoDecodeLinuxGL,VaapiIgnoreDriverChecks', '--ignore-gpu-blocklist', '--enable-gpu-rasterization'],
};

const HINTS = ['prefer-hardware', 'no-preference', 'prefer-software'] as const;
const CODECS = ['avc1.640028', 'avc1.4d401f', 'vp09.00.10.08', 'av01.0.08M.08', 'hev1.1.6.L93.B0'];

interface DecodeRow {
  hint: string;
  upload: boolean;
  ok: boolean;
  error: string | null;
  decoded: number;
  fps: number | null;
  contextLost: boolean;
}

test('decode ceiling: bare VideoDecoder per hardware hint and graphics path', async ({ baseURL }, testInfo) => {
  test.skip(!CHROME, 'EDITOR_E2E_PERF_CHROME is not set');
  test.setTimeout(240_000);
  const results: Record<string, unknown> = {};
  for (const [name, args] of Object.entries(PATHS)) {
    const browser = await chromium.launch({ executablePath: CHROME, headless: true, args });
    try {
      const page = await browser.newPage();
      await page.goto(`${baseURL}/app/`);
      const outcome = await page.evaluate(
        async ({ hints, codecs }) => {
          const gl0 = document.createElement('canvas').getContext('webgl2');
          const ext = gl0?.getExtension('WEBGL_debug_renderer_info');
          const renderer = gl0 && ext ? String(gl0.getParameter(ext.UNMASKED_RENDERER_WEBGL)) : 'no webgl2';
          const support: Record<string, boolean | string> = {};
          for (const codec of codecs) {
            for (const hint of hints) {
              try {
                support[`${codec}/${hint}`] = (await VideoDecoder.isConfigSupported({ codec, codedWidth: 1920, codedHeight: 1080, hardwareAcceleration: hint })).supported === true;
              } catch (error) {
                support[`${codec}/${hint}`] = String(error);
              }
            }
          }
          const W = 1280;
          const H = 720;
          const N = 90;
          const chunks: EncodedVideoChunk[] = [];
          let config: VideoDecoderConfig | undefined;
          const encoder = new VideoEncoder({
            output: (chunk, meta) => {
              if (meta?.decoderConfig) config = meta.decoderConfig;
              chunks.push(chunk);
            },
            error: (error) => {
              throw error;
            },
          });
          encoder.configure({ codec: 'avc1.640028', width: W, height: H, bitrate: 6e6, framerate: 30 });
          const source = new OffscreenCanvas(W, H);
          const draw = source.getContext('2d')!;
          for (let i = 0; i < N; i++) {
            draw.fillStyle = `hsl(${i * 4},80%,50%)`;
            draw.fillRect(0, 0, W, H);
            draw.fillStyle = '#fff';
            draw.fillRect(i * 10, 100, 200, 200);
            const frame = new VideoFrame(source, { timestamp: i * 33333 });
            encoder.encode(frame, { keyFrame: i % 30 === 0 });
            frame.close();
          }
          await encoder.flush();
          const rows: DecodeRow[] = [];
          for (const hint of hints) {
            for (const upload of [false, true]) {
              const canvas = document.createElement('canvas');
              canvas.width = 640;
              canvas.height = 360;
              const gl = canvas.getContext('webgl2');
              if (upload && !gl) {
                rows.push({ hint, upload, ok: false, error: 'webgl2 context could not be created', decoded: 0, fps: null, contextLost: true });
                continue;
              }
              let contextLost = false;
              canvas.addEventListener('webglcontextlost', () => {
                contextLost = true;
              });
              if (gl) gl.bindTexture(gl.TEXTURE_2D, gl.createTexture());
              let decoded = 0;
              let failure: string | null = null;
              const started = performance.now();
              try {
                const decoder = new VideoDecoder({
                  output: (frame) => {
                    decoded += 1;
                    if (upload && gl) {
                      gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, frame);
                      gl.finish();
                    }
                    frame.close();
                  },
                  error: (error) => {
                    failure = error.message;
                  },
                });
                decoder.configure({ ...config!, hardwareAcceleration: hint });
                for (let repeat = 0; repeat < 5; repeat++) for (const chunk of chunks) decoder.decode(chunk);
                await decoder.flush();
              } catch (error) {
                failure = failure ?? String(error);
              }
              const elapsed = performance.now() - started;
              rows.push({ hint, upload, ok: failure === null, error: failure, decoded, fps: failure === null ? Math.round((decoded * 1000) / elapsed) : null, contextLost });
            }
          }
          return { renderer, support, rows };
        },
        { hints: [...HINTS], codecs: CODECS },
      );
      results[name] = { ...outcome, loadAverage: os.loadavg(), cpus: os.cpus().length };
    } finally {
      await browser.close();
    }
  }
  const json = JSON.stringify(results, null, 2);
  await testInfo.attach('decode-ceiling.json', { body: json, contentType: 'application/json' });
  console.log(`DECODE-CEILING ${JSON.stringify(results)}`);
  const vulkan = results.vulkan as { rows: DecodeRow[] };
  expect(vulkan.rows.find((row) => row.hint === 'prefer-software' && !row.upload)?.ok, 'software decode works on the Vulkan path').toBe(true);
});
