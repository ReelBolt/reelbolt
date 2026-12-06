/** @vitest-environment node */
/** The adaptive picture size: skipped frames make the picture smaller (never drop an effect), and a pause is always full size. */

import { describe, expect, it } from 'vitest';
import { CLEAN_WINDOWS_TO_RECOVER, MAX_STEP_UP_BACKOFF, STEP_UP_CLEAN_WINDOWS, STEP_UP_TRUST_WINDOWS, fitRenderSize, MIN_LONG_SIDE, quantizeLongSide, ResolutionGovernor, SCALE_STEPS, STRIKES, WARMUP_SEC, WINDOW_SEC } from '../resolution-governor';

const FPS = 30;
const windowSlots = Math.ceil(FPS * WINDOW_SEC);
const warmupSlots = Math.ceil(FPS * WARMUP_SEC);

function governor(fullLongSide = 960) {
  const g = new ResolutionGovernor(() => FPS, () => fullLongSide);
  g.beginPlay();
  return g;
}
const warm = (g: ResolutionGovernor) => {
  for (let i = 0; i < warmupSlots; i++) g.record(0);
};
/** One window in which every third presented slot follows two skipped ones (well past the bad threshold). */
const badWindow = (g: ResolutionGovernor): boolean => {
  let changed = false;
  for (let slots = 0; slots < windowSlots; slots += 3) changed = g.record(2) || changed;
  return changed;
};
const cleanWindow = (g: ResolutionGovernor): boolean => {
  let changed = false;
  for (let i = 0; i < windowSlots; i++) changed = g.record(0) || changed;
  return changed;
};

describe('ResolutionGovernor', () => {
  it('starts at the full size and stays there while playback keeps up', () => {
    const g = governor();
    warm(g);
    for (let i = 0; i < 40; i++) expect(cleanWindow(g)).toBe(false);
    expect(g.scale).toBe(1);
  });

  it('does not judge the first second after Play', () => {
    const g = governor();
    for (let i = 0; i < warmupSlots / 3; i++) expect(g.record(2)).toBe(false);
    expect(g.scale).toBe(1);
  });

  it('steps down one level after sustained skips, and again if they continue', () => {
    const g = governor();
    warm(g);
    for (let i = 0; i < STRIKES - 1; i++) expect(badWindow(g)).toBe(false);
    expect(badWindow(g)).toBe(true);
    expect(g.scale).toBe(SCALE_STEPS[1]);
    for (let i = 0; i < STRIKES - 1; i++) badWindow(g);
    expect(badWindow(g)).toBe(true);
    expect(g.scale).toBe(SCALE_STEPS[2]);
  });

  it('one isolated stall, however long, is not a slow device', () => {
    const g = governor();
    warm(g);
    for (let w = 0; w < 6; w++) {
      g.record(20);
      for (let i = 0; i < windowSlots; i++) g.record(0);
    }
    expect(g.scale).toBe(1);
  });

  it('a good window between bad ones resets the strikes', () => {
    const g = governor();
    warm(g);
    for (let i = 0; i < 6; i++) {
      badWindow(g);
      cleanWindow(g);
    }
    expect(g.scale).toBe(1);
  });

  it('keeps what it learned for the next play when the clean run was too short to step up', () => {
    const g = governor();
    warm(g);
    for (let i = 0; i < STRIKES; i++) badWindow(g);
    for (let i = 0; i < STEP_UP_CLEAN_WINDOWS - 1; i++) cleanWindow(g);
    expect(g.scale).toBe(SCALE_STEPS[1]);
    g.beginPlay();
    expect(g.scale).toBe(SCALE_STEPS[1]);
  });

  it('a device that keeps dropping at the larger size gets the next play one level higher only after a long clean run', () => {
    const g = governor();
    warm(g);
    for (let i = 0; i < STRIKES; i++) badWindow(g);
    for (let i = 0; i < STEP_UP_CLEAN_WINDOWS; i++) cleanWindow(g);
    for (let i = 0; i < STRIKES; i++) badWindow(g);
    expect(g.scale).toBe(SCALE_STEPS[1]);
    for (let i = 0; i < CLEAN_WINDOWS_TO_RECOVER; i++) cleanWindow(g);
    expect(g.scale).toBeGreaterThanOrEqual(SCALE_STEPS[1]);
  });

  it('stops at the floor: the picture never gets a long side under the minimum', () => {
    const g = governor(MIN_LONG_SIDE * 1.5);
    warm(g);
    for (let i = 0; i < 12; i++) badWindow(g);
    expect(g.scale * MIN_LONG_SIDE * 1.5).toBeGreaterThanOrEqual(MIN_LONG_SIDE);
    expect(g.atFloor).toBe(true);
  });

  it('reaches the last level on a large picture and then reports the floor', () => {
    const g = governor(1920);
    expect(g.atFloor).toBe(false);
    warm(g);
    for (let i = 0; i < 20; i++) badWindow(g);
    expect(g.scale).toBe(SCALE_STEPS[SCALE_STEPS.length - 1]);
    expect(g.atFloor).toBe(true);
  });

  it('reset forgets the learned level', () => {
    const g = governor();
    warm(g);
    for (let i = 0; i < STRIKES; i++) badWindow(g);
    g.reset();
    expect(g.scale).toBe(1);
  });
});

describe('fitRenderSize', () => {
  it('draws no larger than the viewer shows the picture, in the timeline shape, with even sides', () => {
    expect(fitRenderSize(1920, 1080, 900, 1280)).toEqual({ width: 960, height: 540 });
    expect(fitRenderSize(1080, 1920, 700, 1280)).toEqual({ width: 450, height: 800 });
  });
  it('never exceeds the device ceiling or the timeline itself', () => {
    expect(fitRenderSize(1920, 1080, 3000, 1280)).toEqual({ width: 1280, height: 720 });
    expect(fitRenderSize(640, 360, 3000, 1280)).toEqual({ width: 640, height: 360 });
  });
  it('an unmeasured viewer uses the ceiling', () => {
    expect(fitRenderSize(1920, 1080, null, 854)).toEqual({ width: 854, height: 480 });
  });
  it('a tiny viewer still gets the minimum long side', () => {
    const size = fitRenderSize(1920, 1080, 40, 1280);
    expect(Math.max(size.width, size.height)).toBeGreaterThanOrEqual(160);
  });
  it('snaps the viewer size up to a step so a resize does not reallocate on every pixel', () => {
    expect(quantizeLongSide(801)).toBe(960);
    expect(quantizeLongSide(960)).toBe(960);
    expect(quantizeLongSide(10)).toBe(160);
  });
});

describe('ResolutionGovernor step-up within a play', () => {
  const stepDownOnce = (g: ResolutionGovernor) => {
    warm(g);
    for (let i = 0; i < STRIKES; i++) badWindow(g);
  };

  it('returns to a larger size after enough clean windows following a drop', () => {
    const g = governor();
    stepDownOnce(g);
    expect(g.scale).toBe(SCALE_STEPS[1]);
    let changed = false;
    for (let i = 0; i < STEP_UP_CLEAN_WINDOWS; i++) changed = cleanWindow(g) || changed;
    expect(changed).toBe(true);
    expect(g.scale).toBe(1);
  });

  it('does not step up before the clean run is complete', () => {
    const g = governor();
    stepDownOnce(g);
    for (let i = 0; i < STEP_UP_CLEAN_WINDOWS - 1; i++) cleanWindow(g);
    expect(g.scale).toBe(SCALE_STEPS[1]);
  });

  it('a window with a drop restarts the clean run', () => {
    const g = governor();
    stepDownOnce(g);
    for (let i = 0; i < STEP_UP_CLEAN_WINDOWS - 1; i++) cleanWindow(g);
    badWindow(g);
    for (let i = 0; i < STEP_UP_CLEAN_WINDOWS - 1; i++) cleanWindow(g);
    expect(g.scale).toBe(SCALE_STEPS[1]);
  });

  const downUpDown = (g: ResolutionGovernor, cleanWindows: number) => {
    for (let i = 0; i < cleanWindows; i++) cleanWindow(g);
    for (let i = 0; i < STRIKES; i++) badWindow(g);
  };

  it('a device that cannot hold the larger size waits twice as long after each failed step-up, up to a cap', () => {
    const g = governor();
    stepDownOnce(g);
    for (let round = 0; round < 6; round++) {
      const needed = STEP_UP_CLEAN_WINDOWS * Math.min(2 ** round, MAX_STEP_UP_BACKOFF);
      for (let i = 0; i < needed - 1; i++) cleanWindow(g);
      expect(g.scale, `round ${round}: one clean window short of ${needed}`).toBe(SCALE_STEPS[1]);
      cleanWindow(g);
      expect(g.scale, `round ${round}: ${needed} clean windows step up`).toBe(1);
      for (let i = 0; i < STRIKES; i++) badWindow(g);
      expect(g.scale, `round ${round}: bad windows step down again`).toBe(SCALE_STEPS[1]);
    }
  });

  it('a step-up that holds for a long clean stretch is trusted: the next drop starts the wait over', () => {
    const g = governor();
    stepDownOnce(g);
    downUpDown(g, STEP_UP_CLEAN_WINDOWS);
    for (let i = 0; i < STEP_UP_CLEAN_WINDOWS * 2 + STEP_UP_TRUST_WINDOWS; i++) cleanWindow(g);
    expect(g.scale).toBe(1);
    for (let i = 0; i < STRIKES; i++) badWindow(g);
    for (let i = 0; i < STEP_UP_CLEAN_WINDOWS - 1; i++) cleanWindow(g);
    expect(g.scale).toBe(SCALE_STEPS[1]);
    cleanWindow(g);
    expect(g.scale).toBe(1);
  });

  it('a step-down right after a step-up doubles the wait', () => {
    const g = governor();
    stepDownOnce(g);
    downUpDown(g, STEP_UP_CLEAN_WINDOWS);
    for (let i = 0; i < STEP_UP_CLEAN_WINDOWS * 2 - 1; i++) cleanWindow(g);
    expect(g.scale).toBe(SCALE_STEPS[1]);
  });

  it('a loop wrap or a seek during play keeps the learned wait', () => {
    const g = governor();
    stepDownOnce(g);
    downUpDown(g, STEP_UP_CLEAN_WINDOWS);
    g.resumePlay();
    warm(g);
    for (let i = 0; i < STEP_UP_CLEAN_WINDOWS * 2 - 1; i++) cleanWindow(g);
    expect(g.scale).toBe(SCALE_STEPS[1]);
    cleanWindow(g);
    expect(g.scale).toBe(1);
  });

  it('a loop wrap does not count the second after it, and keeps the clean run so far', () => {
    const g = governor();
    stepDownOnce(g);
    for (let i = 0; i < STEP_UP_CLEAN_WINDOWS - 1; i++) cleanWindow(g);
    g.resumePlay();
    warm(g);
    cleanWindow(g);
    expect(g.scale).toBe(1);
  });

  it('a new play from stopped starts the wait over but keeps the reduced size', () => {
    const g = governor();
    stepDownOnce(g);
    downUpDown(g, STEP_UP_CLEAN_WINDOWS);
    g.beginPlay();
    warm(g);
    for (let i = 0; i < STEP_UP_CLEAN_WINDOWS; i++) cleanWindow(g);
    expect(g.scale).toBe(1);
  });

  it('a discarded window is not a clean window', () => {
    const g = governor();
    stepDownOnce(g);
    for (let i = 0; i < STEP_UP_CLEAN_WINDOWS - 2; i++) cleanWindow(g);
    for (let i = 0; i < windowSlots - 1; i++) g.record(0);
    g.discardWindow();
    cleanWindow(g);
    expect(g.scale).toBe(SCALE_STEPS[1]);
    cleanWindow(g);
    expect(g.scale).toBe(1);
  });

  it('a discarded window does not break the clean run', () => {
    const g = governor();
    stepDownOnce(g);
    for (let i = 0; i < STEP_UP_CLEAN_WINDOWS - 1; i++) cleanWindow(g);
    g.discardWindow();
    cleanWindow(g);
    expect(g.scale).toBe(1);
  });

  it('the skip that reaches the governor when a hidden tab comes back is not judged', () => {
    const g = governor();
    stepDownOnce(g);
    for (let i = 0; i < STEP_UP_CLEAN_WINDOWS - 1; i++) cleanWindow(g);
    g.discardWindow();
    expect(g.record(300)).toBe(false);
    cleanWindow(g);
    expect(g.scale).toBe(1);
  });

  it('the return gap neither adds nor clears a strike', () => {
    const g = governor();
    warm(g);
    badWindow(g);
    g.discardWindow();
    g.record(300);
    badWindow(g);
    expect(g.scale).toBe(SCALE_STEPS[1]);
  });

  it('a discarded window does not add a strike', () => {
    const g = governor();
    warm(g);
    badWindow(g);
    for (let i = 0; i < windowSlots / 3 - 1; i++) g.record(2);
    g.discardWindow();
    g.record(2);
    expect(g.scale).toBe(1);
  });
});

describe('ResolutionGovernor excused skips', () => {
  it('does not let skips that the picture size cannot fix make a window bad', () => {
    const g = governor();
    warm(g);
    for (let w = 0; w < 40; w++) {
      for (let slots = 0; slots < windowSlots; slots += 3) expect(g.record(0, 2)).toBe(false);
    }
    expect(g.scale).toBe(1);
  });

  it('counts excused slots as time, so a clean run of them climbs back as fast as presented slots do', () => {
    const g = governor(960);
    warm(g);
    while (g.scale === 1) badWindow(g);
    const level = g.scale;
    let records = 0;
    let changed = false;
    while (!changed && records < 10_000) {
      changed = g.record(0, 2);
      records += 1;
    }
    expect(changed).toBe(true);
    expect(g.scale).toBeGreaterThan(level);
    expect(records).toBeLessThanOrEqual(Math.ceil((STEP_UP_CLEAN_WINDOWS * windowSlots) / 3) + 3);
  });

  it('counts excused slots toward the warm-up second', () => {
    const g = governor();
    for (let i = 0; i < warmupSlots; i += 3) g.record(0, 2);
    let stepped = false;
    for (let w = 0; w < STRIKES; w++) stepped = badWindow(g);
    expect(stepped).toBe(true);
  });

  it('does not count excused skips as drop events, so one real drop event per window is not enough to be bad', () => {
    const g = governor();
    warm(g);
    for (let w = 0; w < 40; w++) {
      expect(g.record(5)).toBe(false);
      for (let i = 0; i < 13; i++) expect(g.record(0, 2)).toBe(false);
    }
    expect(g.scale).toBe(1);
  });
});
