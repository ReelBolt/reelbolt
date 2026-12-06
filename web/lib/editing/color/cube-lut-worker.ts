/**
 * The `.cube` parse a worker runs. It is hosted by the decode worker's module (`preview/decode-worker.ts`), not by a
 * worker entry of its own: the production bundle gives every worker entry the same bootstrap and runtime chunk, so a
 * second entry booted the decode module and never ran this one.
 */

import { CubeLutError, parseCubeLut, type CubeLut, type CubeLutErrorCode, type CubeLutErrorDetails } from './cube-lut';

export type CubeLutWorkerResponse =
  | { ready: true }
  | { ok: true; lut: CubeLut }
  | { ok: false; code: CubeLutErrorCode | 'unknown'; details?: CubeLutErrorDetails };

/** Parses `text` and returns the reply plus the buffers to transfer with it. */
export function answerCubeLut(text: string): { reply: Exclude<CubeLutWorkerResponse, { ready: true }>; transfer: Transferable[] } {
  try {
    const lut = parseCubeLut(text);
    return { reply: { ok: true, lut }, transfer: [lut.data.buffer, ...(lut.oneD ? [lut.oneD.data.buffer] : [])] };
  } catch (err) {
    const code = err instanceof CubeLutError ? err.code : 'unknown';
    const details = err instanceof CubeLutError ? err.details : undefined;
    return { reply: { ok: false, code, ...(details ? { details } : {}) }, transfer: [] };
  }
}
