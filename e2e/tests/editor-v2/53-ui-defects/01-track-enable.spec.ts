import { test, expect } from '../../../fixtures/editor-v2/lane-a-test';
import { nineTrackTimeline } from '../../../fixtures/editor-v2/nine-tracks';
import { runOn } from '../../../fixtures/editor-v2/rows';

test.use({ serviceWorkers: 'block' });
test.beforeEach(() => runOn('desktop', 'pixel7'));

test('T-053 #1 a disabled track is enabled again, on the desktop eye and on the phone Audio sheet', async ({ freshTimeline, openEditor, api, seed }) => {
  const nine = await nineTrackTimeline(freshTimeline, api, seed);
  const ed = await openEditor(nine.timelineId);
  const enabledOf = async (trackId: string) => (await ed.expectSaved()).document.tracks.find((t) => t.id === trackId)!.enabled as boolean;

  if (ed.isPhone) {
    await ed.tap(ed.testId('dock-audio'));
    await expect(ed.testId(`phone-audio-enable-${nine.audioTrackId}`)).toBeVisible();
    await ed.tap(ed.testId(`phone-audio-enable-${nine.audioTrackId}`));
    expect(await enabledOf(nine.audioTrackId)).toBe(false);
    await ed.tap(ed.testId(`phone-audio-enable-${nine.audioTrackId}`));
    expect(await enabledOf(nine.audioTrackId)).toBe(true);
    return;
  }

  await expect(ed.testId(`track-enable-${nine.disabledVideoTrackId}`)).toBeVisible();
  await ed.tap(ed.testId(`track-enable-${nine.disabledVideoTrackId}`));
  expect(await enabledOf(nine.disabledVideoTrackId)).toBe(true);
  await ed.tap(ed.testId(`track-enable-${nine.disabledVideoTrackId}`));
  expect(await enabledOf(nine.disabledVideoTrackId)).toBe(false);
});
