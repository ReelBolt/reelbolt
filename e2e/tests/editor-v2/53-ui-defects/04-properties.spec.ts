import { test, expect } from '../../../fixtures/editor-v2/lane-a-test';
import { nineTrackTimeline } from '../../../fixtures/editor-v2/nine-tracks';
import { runOn } from '../../../fixtures/editor-v2/rows';

test.use({ serviceWorkers: 'block' });
test.beforeEach(() => runOn('desktop', 'pixel7'));

test('T-053 #4 the phone offers no Properties entry that only switches a tab', async ({ freshTimeline, openEditor, api, seed }) => {
  const nine = await nineTrackTimeline(freshTimeline, api, seed);
  const ed = await openEditor(nine.timelineId);
  if (ed.isPhone) {
    await ed.selectClipAt(30, 0);
    await ed.tap(ed.testId('phone-action-more'));
    await expect(ed.testId('more-sheet')).toBeVisible();
    await expect(ed.page.getByText('Properties')).toHaveCount(0);
    await expect(ed.testId('phone-more-properties')).toHaveCount(0);
    return;
  }
  await expect(ed.testId('track-headers')).toBeVisible();
  const x = await ed.frameX(30);
  await ed.testId('track-headers').evaluate((el) => {
    for (let p = el.parentElement; p; p = p.parentElement) {
      if (p.scrollHeight > p.clientHeight + 1) { p.scrollTop = 0; break; }
    }
  });
  await ed.page.waitForTimeout(150);
  const header = await ed.testId(`track-header-${nine.pictureTrackId}`).boundingBox();
  expect(header).toBeTruthy();
  await ed.tapAt(x, header!.y + header!.height / 2);
  await ed.tap(ed.testId('clip-actions-open'));
  await expect(ed.testId('clip-action-properties')).toBeVisible();
});
