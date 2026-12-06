import { mediaClip, type EditorApi, type Item, type TimelineDocument, type Track } from './api';
import type { Seed } from './seed';

export type StackedNineTrackTimeline = {
  timelineId: string;
  /** V1–V3, each carrying a full-frame picture clip over the same 10 s. */
  pictureTrackIds: [string, string, string];
  /** V4, carrying one enabled caption over the full span. */
  captionTrackId: string;
  /** V5, carrying a transparent title over the full span. */
  titleTrackId: string;
  /** A1, the linked sound carrier. */
  audioTrackId: string;
  pictureItemIds: [string, string, string];
  captionItemId: string;
  titleItemId: string;
  soundItemId: string;
};

/** 10 s at the seed's 30 fps: clipA.mp4 is 12 s, so every picture layer has source frames for the whole span. */
export const STACKED_SPAN: readonly [number, number] = [0, 300];

/**
 * T-003: the nine-track fixture STACKED — V1–V3 each draw a full-frame picture, V4 an enabled caption,
 * V5 a transparent title over the same 10 s, with A1 carrying the linked sound. It is a separate helper
 * because the 53-* specs depend on `nineTrackTimeline` and on V4 being disabled there.
 *
 * No transparent SOURCE video exists in the seed, so V5 is a title clip: a 2D overlay that is transparent
 * everywhere the text is not. That is the transparent full-frame layer this fixture needs.
 */
export async function stackedNineTrackTimeline(
  freshTimeline: (from: 'blank' | 'seeded' | 'derush') => Promise<string>,
  api: EditorApi,
  seed: Seed,
): Promise<StackedNineTrackTimeline> {
  const timelineId = await freshTimeline('blank');
  const pictureTrackIds: [string, string, string] = [crypto.randomUUID(), crypto.randomUUID(), crypto.randomUUID()];
  const captionTrackId = crypto.randomUUID();
  const titleTrackId = crypto.randomUUID();
  const audioTrackId = crypto.randomUUID();
  const pictureItemIds: [string, string, string] = [crypto.randomUUID(), crypto.randomUUID(), crypto.randomUUID()];
  const captionItemId = crypto.randomUUID();
  const titleItemId = crypto.randomUUID();
  const soundItemId = crypto.randomUUID();

  const build = (doc: TimelineDocument) => {
    const video = doc.tracks.find((t) => t.kind === 'video')!;
    const audio = doc.tracks.find((t) => t.kind === 'audio')!;
    const [start, end] = STACKED_SPAN;

    const picture = (trackId: string, itemId: string): Track => ({
      ...structuredClone(video),
      id: trackId,
      enabled: true,
      items: [mediaClip(itemId, 'clipA.mp4', seed.files.clipA, start, end)],
    });
    const captions: Track = {
      ...structuredClone(video),
      id: captionTrackId,
      name: 'V4 captions',
      enabled: true,
      items: [{ type: 'caption', id: captionItemId, name: 'Captions', recordIn: start, recordOut: end, text: 'Stacked fixture captions', language: 'en', enabled: true } as Item],
    };
    const title: Track = {
      ...structuredClone(video),
      id: titleTrackId,
      name: 'V5 title',
      enabled: true,
      items: [{ type: 'titleClip', id: titleItemId, name: 'Stacked title', recordIn: start, recordOut: end, text: 'Stacked overlay', fontSize: 64, fontFamily: 'sans-serif', color: '#FFFFFF', enabled: true, provenance: null } as Item],
    };
    const sound: Track = {
      ...structuredClone(audio),
      id: audioTrackId,
      name: 'A1 linked sound',
      enabled: true,
      items: [mediaClip(soundItemId, 'clipA.mp4', seed.files.clipA, start, end, { linkId: 'stacked-av' })],
    };
    const extraAudio: Track[] = Array.from({ length: 3 }, (_, i) => ({
      ...structuredClone(audio),
      id: crypto.randomUUID(),
      name: `A${i + 2}`,
      enabled: true,
      items: [],
    }));

    doc.tracks = [picture(pictureTrackIds[0], pictureItemIds[0]), picture(pictureTrackIds[1], pictureItemIds[1]), picture(pictureTrackIds[2], pictureItemIds[2]), captions, title, sound, ...extraAudio];
  };

  await api.putDocument(seed.projectId, timelineId, build);
  return { timelineId, pictureTrackIds, captionTrackId, titleTrackId, audioTrackId, pictureItemIds, captionItemId, titleItemId, soundItemId };
}
