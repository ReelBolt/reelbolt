import { test, expect } from '../../../fixtures/editor-v2/lane-a-test';
import { nineTrackTimeline } from '../../../fixtures/editor-v2/nine-tracks';
import { runOn } from '../../../fixtures/editor-v2/rows';

test.use({ serviceWorkers: 'block' });
test.beforeEach(() => runOn('desktop'));

test('T-053 #3 turning the audio badge off mutes the linked sound clip, not the picture', async ({ freshTimeline, openEditor, api, seed }) => {
  const nine = await nineTrackTimeline(freshTimeline, api, seed);
  const ed = await openEditor(nine.timelineId);
  await ed.showTimeline();
  await expect(ed.testId('track-headers')).toBeVisible();
  const canvas = ed.testId('timeline-canvas');
  const canvasBox = (await canvas.boundingBox())!;
  await ed.testId('track-headers').evaluate((el) => {
    for (let p = el.parentElement; p; p = p.parentElement) {
      if (p.scrollHeight > p.clientHeight + 1) { p.scrollTop = 0; break; }
    }
  });
  await ed.page.waitForTimeout(150);
  const header = await ed.testId(`track-header-${nine.pictureTrackId}`).boundingBox();
  expect(header).toBeTruthy();
  const badgeX = canvasBox.x + 60 * 2 - 10;
  const badgeY = header!.y + 18 + 2 + 7;
  await canvas.evaluate((el, pt) => el.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, clientX: pt.x, clientY: pt.y })), { x: badgeX, y: badgeY });
  await expect(ed.testId('ctx-badge-toggle-audio')).toBeVisible();
  await ed.tap(ed.testId('ctx-badge-toggle-audio'));
  const saved = await ed.expectSaved();
  const sound = saved.document.tracks.flatMap((t) => t.items).find((i) => i.id === nine.soundItemId)!;
  const picture = saved.document.tracks.flatMap((t) => t.items).find((i) => i.id === nine.pictureItemId)!;
  expect(sound.audio).toBe('muted');
  expect(picture.audio).toBeUndefined();
});
