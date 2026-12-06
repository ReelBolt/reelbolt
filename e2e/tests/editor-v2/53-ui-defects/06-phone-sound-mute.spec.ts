import { test, expect } from '../../../fixtures/editor-v2/lane-a-test';
import { nineTrackTimeline } from '../../../fixtures/editor-v2/nine-tracks';
import { runOn } from '../../../fixtures/editor-v2/rows';

test.use({ serviceWorkers: 'block' });
test.beforeEach(() => runOn('pixel7', 'iphone14webkit'));

test('T-053 #6 the phone mute on a picture clip writes its linked sound clip', async ({ freshTimeline, openEditor, api, seed }) => {
  const nine = await nineTrackTimeline(freshTimeline, api, seed);
  const ed = await openEditor(nine.timelineId);
  await ed.selectClipAt(30, 0);
  await ed.tap(ed.testId('phone-action-more'));
  await ed.tap(ed.testId('phone-more-volume'));
  await expect(ed.testId('volume-sheet')).toBeVisible();
  await expect(ed.testId('phone-volume-mute')).toHaveCount(0);
  const mute = ed.testId('phone-volume-audio-mute');
  await expect(mute).toHaveCount(1);
  await expect(mute).toHaveText(/Mute|Muta|Silenzia/i);
  await ed.tap(mute);
  const saved = await ed.expectSaved();
  const sound = saved.document.tracks.flatMap((t) => t.items).find((i) => i.id === nine.soundItemId)!;
  const picture = saved.document.tracks.flatMap((t) => t.items).find((i) => i.id === nine.pictureItemId)!;
  expect(sound.audio).toBe('muted');
  expect(picture.audio).toBeUndefined();
  await expect(ed.testId('phone-volume-audio-mute')).toHaveText(/Unmute|Riattiva/i);
});
