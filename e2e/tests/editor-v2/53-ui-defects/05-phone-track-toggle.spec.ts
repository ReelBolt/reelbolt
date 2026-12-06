import { test, expect } from '../../../fixtures/editor-v2/lane-a-test';
import { nineTrackTimeline } from '../../../fixtures/editor-v2/nine-tracks';
import { runOn } from '../../../fixtures/editor-v2/rows';

test.use({ serviceWorkers: 'block' });
test.beforeEach(() => runOn('pixel7', 'iphone14webkit', 'desktop'));

test('T-053 #5 the phone enables and disables a track directly, with the Attiva / Disattiva word', async ({ freshTimeline, openEditor, api, seed }) => {
  const nine = await nineTrackTimeline(freshTimeline, api, seed);
  const ed = await openEditor(nine.timelineId);
  const enabledOf = async (trackId: string) => (await ed.expectSaved()).document.tracks.find((t) => t.id === trackId)!.enabled as boolean;
  if (ed.isPhone) {
    await ed.tap(ed.testId('dock-audio'));
    const button = ed.testId(`phone-track-enable-${nine.disabledVideoTrackId}`);
    await expect(button).toBeVisible();
    const label = (await button.getAttribute('aria-label')) ?? '';
    expect(label).toMatch(/Enable|Disable|Attiva|Disattiva/);
    expect(label).toMatch(/Enable|Attiva/);
    await ed.tap(button);
    expect(await enabledOf(nine.disabledVideoTrackId)).toBe(true);
    expect(await button.getAttribute('aria-label')).toMatch(/Disable|Disattiva/);

    await ed.reload();
    await ed.tap(ed.testId('dock-audio'));
    await expect(ed.testId(`phone-track-enable-${nine.disabledVideoTrackId}`)).toHaveAttribute('aria-label', /Disable|Disattiva/);

    await ed.tap(ed.testId(`phone-track-enable-${nine.disabledVideoTrackId}`));
    expect(await enabledOf(nine.disabledVideoTrackId)).toBe(false);
    return;
  }
  await expect(ed.testId(`track-enable-${nine.disabledVideoTrackId}`)).toBeVisible();
});
