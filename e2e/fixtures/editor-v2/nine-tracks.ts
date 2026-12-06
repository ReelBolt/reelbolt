import { mediaClip, type EditorApi, type TimelineDocument, type Track } from './api';
import type { Seed } from './seed';

export type NineTrackTimeline = {
  timelineId: string;
  /** V4, shipped disabled in the document. */
  disabledVideoTrackId: string;
  /** The video track that carries the linked picture clip. */
  pictureTrackId: string;
  /** A1, the sound track that carries the linked companion. */
  audioTrackId: string;
  pictureItemId: string;
  soundItemId: string;
};

/**
 * T-053: a blank timeline grown to nine tracks (five video, four audio) with V4 disabled and one linked
 * picture + sound pair on V1/A1: a 9-track timeline with a disabled track, the shape the defect report used.
 */
export async function nineTrackTimeline(
  freshTimeline: (from: 'blank' | 'seeded' | 'derush') => Promise<string>,
  api: EditorApi,
  seed: Seed,
): Promise<NineTrackTimeline> {
  const timelineId = await freshTimeline('blank');
  let disabledVideoTrackId = '';
  let pictureTrackId = '';
  let audioTrackId = '';
  let pictureItemId = '';
  let soundItemId = '';

  const build = (doc: TimelineDocument) => {
    const video = doc.tracks.find((t) => t.kind === 'video')!;
    const audio = doc.tracks.find((t) => t.kind === 'audio')!;
    const videos: Track[] = Array.from({ length: 5 }, (_, i) => ({
      ...structuredClone(video),
      id: crypto.randomUUID(),
      name: `V${i + 1}`,
      enabled: true,
      items: [],
    }));
    const audios: Track[] = Array.from({ length: 4 }, (_, i) => ({
      ...structuredClone(audio),
      id: crypto.randomUUID(),
      name: `A${i + 1}`,
      enabled: true,
      items: [],
    }));
    videos[3]!.enabled = false;
    pictureItemId = crypto.randomUUID();
    soundItemId = crypto.randomUUID();
    videos[0]!.items = [mediaClip(pictureItemId, 'clipA.mp4', seed.files.clipA, 0, 60, { linkId: 'l1' })];
    audios[0]!.items = [mediaClip(soundItemId, 'clipA.mp4', seed.files.clipA, 0, 60, { linkId: 'l1' })];
    disabledVideoTrackId = videos[3]!.id;
    pictureTrackId = videos[0]!.id;
    audioTrackId = audios[0]!.id;
    doc.tracks = [...videos, ...audios];
  };

  await api.putDocument(seed.projectId, timelineId, build);
  return { timelineId, disabledVideoTrackId, pictureTrackId, audioTrackId, pictureItemId, soundItemId };
}
