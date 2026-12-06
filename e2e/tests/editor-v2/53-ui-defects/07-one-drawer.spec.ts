import { test, expect } from '../../../fixtures/editor-v2/lane-a-test';
import { nineTrackTimeline } from '../../../fixtures/editor-v2/nine-tracks';
import { runOn } from '../../../fixtures/editor-v2/rows';

test.use({ serviceWorkers: 'block' });
test.beforeEach(() => runOn('pixel7'));

test('T-053 #7 opening a second phone drawer closes the first, leaving exactly one open', async ({ freshTimeline, openEditor, api, seed }) => {
  const nine = await nineTrackTimeline(freshTimeline, api, seed);
  const ed = await openEditor(nine.timelineId);
  await ed.tap(ed.testId('dock-audio'));
  await expect(ed.testId('phone-sheet')).toBeVisible();
  await ed.selectClipAt(30, 0);
  await ed.tap(ed.testId('phone-action-more'));
  await expect(ed.testId('phone-action-sheet-more')).toBeVisible();
  await expect(ed.testId('phone-sheet')).toHaveCount(0);
  await ed.tap(ed.testId('dock-audio'));
  await expect(ed.testId('phone-sheet')).toBeVisible();
  await expect(ed.testId('phone-action-sheet-more')).toHaveCount(0);
  await expect(ed.page.locator('[data-testid="phone-sheet"], [data-testid^="phone-action-sheet-"]')).toHaveCount(1);
});
