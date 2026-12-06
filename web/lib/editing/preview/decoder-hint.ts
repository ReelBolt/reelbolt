/** A source whose shorter side is at least this many lines is asked for hardware decoding where the browser can do it. */
export const HARDWARE_MIN_LINES = 1080;

export type HardwareHint = 'prefer-hardware';

interface HintTrack {
  displayWidth?: number;
  displayHeight?: number;
  getDecoderConfig?: () => Promise<VideoDecoderConfig | null>;
}

interface ConfigSupport {
  isConfigSupported?: (config: VideoDecoderConfig) => Promise<{ supported?: boolean }>;
}

/**
 * The decoder hint for a source: `prefer-hardware` only for a source of at least {@link HARDWARE_MIN_LINES} lines whose
 * decoder config the browser reports as supported with that hint, otherwise null (the browser's default). A browser that
 * answers false (or throws) is left alone.
 */
export async function hardwareHintFor(track: HintTrack, decoder: ConfigSupport | undefined = (globalThis as { VideoDecoder?: ConfigSupport }).VideoDecoder): Promise<HardwareHint | null> {
  const shortSide = Math.min(track.displayWidth ?? 0, track.displayHeight ?? 0);
  if (!(shortSide >= HARDWARE_MIN_LINES) || !decoder?.isConfigSupported || !track.getDecoderConfig) return null;
  try {
    const config = await track.getDecoderConfig();
    if (!config) return null;
    const answer = await decoder.isConfigSupported({ ...config, hardwareAcceleration: 'prefer-hardware' });
    return answer.supported === true ? 'prefer-hardware' : null;
  } catch {
    return null;
  }
}
