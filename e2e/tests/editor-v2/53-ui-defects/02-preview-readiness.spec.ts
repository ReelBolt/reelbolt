import { test, expect } from '../../../fixtures/editor-v2/lane-a-test';
import { nineTrackTimeline } from '../../../fixtures/editor-v2/nine-tracks';
import { runOn } from '../../../fixtures/editor-v2/rows';

test.use({ serviceWorkers: 'block' });
test.beforeEach(() => runOn('desktop', 'pixel7'));

test('T-053 #2 a finished preview leaves no "Preparing preview 100%" chip behind', async ({ freshTimeline, openEditor, api, seed }) => {
  const nine = await nineTrackTimeline(freshTimeline, api, seed);
  const ed = await openEditor(nine.timelineId);
  await ed.showTimeline();
  await ed.testId('program-canvas').waitFor({ state: 'visible' });
  await expect(ed.page.getByText(/Preparing preview\s*100%/)).toHaveCount(0);
  await expect.poll(async () => ed.page.getByText(/Preparing preview/).count(), { timeout: 45_000 }).toBe(0);
});
