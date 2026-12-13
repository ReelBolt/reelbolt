import { describe, it, expect } from 'vitest';
import { STEP_CONFIG_SCHEMAS } from './workflow-step-configs';
import { validateStepConfig } from './schema-form';
import { createDefaultVideoAnalyzeStepConfig } from '@/components/workflows/VideoAnalyzeStepConfig';
import { OBJECT_TRACK_METHODS } from '@/lib/types/workflow';

/**
 * prompted-region-effects T-006 — the schema half.
 *
 * Two families of assertions, both load-bearing:
 *  - the NEW members are bounded and closed exactly as plan §4 (and T-001's Validate()) says, so the
 *    editor, the assistant's ListStepSchemas payload and the server agree;
 *  - a config written BEFORE the feature existed still validates UNCHANGED, because every new member
 *    is optional. A regression here is a saved step whose Apply can never succeed.
 */

/** A VideoAnalyze config as it was persisted before this feature: the factory minus `expect` (a pre-existing null/$ref mismatch, pinned by the other schema suite). */
const legacyAnalyzeConfig = (): Record<string, unknown> => {
  const config = { ...(createDefaultVideoAnalyzeStepConfig() as unknown as Record<string, unknown>) };
  delete config.expect;
  return config;
};

describe('VideoAnalyze — tracked objects and the segmentation knobs', () => {
  const props = STEP_CONFIG_SCHEMAS.VideoAnalyze.properties as Record<string, Record<string, unknown>>;

  it('takes the method list from the one shared member list, as a closed enum', () => {
    const items = props.trackObjects.items as { properties: Record<string, Record<string, unknown>> };
    expect(items.properties.method.enum).toEqual([...OBJECT_TRACK_METHODS]);
    expect(OBJECT_TRACK_METHODS).toEqual(['Feature', 'Segmentation']);
    // Closed on purpose: a member the UI cannot render must never reach a saved config.
    expect(items.properties.method.type).toBe('string');
  });

  it('bounds the four segmentation knobs exactly as plan §4 does', () => {
    expect(props.maxSegmentationSeconds).toMatchObject({ minimum: 1, maximum: 600, default: 60 });
    expect(props.segmentationDetectionThreshold).toMatchObject({ minimum: 0.01, maximum: 1, default: 0.5 });
    expect(props.maxSegmentationObjects).toMatchObject({ minimum: 1, maximum: 16, default: 4, type: 'integer' });
    expect(props.segmentationTimeoutSeconds).toMatchObject({ minimum: 60, maximum: 3600, default: 900 });
  });

  it('declares the consent flag as a boolean and the provider as a nullable id', () => {
    expect(props.allowSourceMediaEgress.type).toBe('boolean');
    expect(props.segmentationProviderId.type).toEqual(['string', 'null']);
  });

  it('requires none of the new members, so a config written before the feature still validates', () => {
    const required = STEP_CONFIG_SCHEMAS.VideoAnalyze.required as string[];
    for (const field of [
      'trackObjects',
      'segmentationProviderId',
      'allowSourceMediaEgress',
      'maxSegmentationSeconds',
      'segmentationDetectionThreshold',
      'maxSegmentationObjects',
      'segmentationTimeoutSeconds',
    ]) {
      expect(required).not.toContain(field);
      expect(props).toHaveProperty(field);
    }

    const legacy = legacyAnalyzeConfig();
    for (const field of ['trackObjects', 'allowSourceMediaEgress', 'maxSegmentationSeconds']) {
      expect(legacy).not.toHaveProperty(field);
    }
    expect(validateStepConfig('VideoAnalyze', legacy)).toEqual({ valid: true, errors: [] });
    // Validated twice: AJV must not inject a default into the object it was handed.
    expect(validateStepConfig('VideoAnalyze', legacy)).toEqual({ valid: true, errors: [] });
    expect(legacy).not.toHaveProperty('maxSegmentationSeconds');
  });

  it('accepts Feature, Segmentation and an absent method, and rejects anything else', () => {
    const base = legacyAnalyzeConfig();
    const withTargets = (trackObjects: unknown[]) => validateStepConfig('VideoAnalyze', { ...base, trackObjects });

    expect(withTargets([{ label: 'speedometer' }])).toEqual({ valid: true, errors: [] });
    expect(withTargets([{ label: 'speedometer', method: 'Feature' }])).toEqual({ valid: true, errors: [] });
    expect(withTargets([{ label: 'speedometer', method: 'Segmentation' }])).toEqual({ valid: true, errors: [] });
    expect(withTargets([{ label: 'plate', atSec: 2.5, region: { x0: 0, y0: 0, x1: 0.2, y1: 0, x2: 0, y2: 0.2, x3: 0.2, y3: 0.2 } }]).valid).toBe(true);
    // Unknown members never validate: they would be written by a form that cannot render them back.
    expect(withTargets([{ label: 'speedometer', method: 'Auto' }]).valid).toBe(false);
    expect(withTargets([{ label: 'speedometer', method: 'Tracked' }]).valid).toBe(false);
    // A quad corner outside 0..1 is not a position on the frame.
    expect(withTargets([{ label: 'plate', region: { x0: 1.5, y0: 0, x1: 0.2, y1: 0, x2: 0, y2: 0.2, x3: 0.2, y3: 0.2 } }]).valid).toBe(false);
  });

  it('rejects every out-of-range knob and accepts the inclusive endpoints', () => {
    const base = legacyAnalyzeConfig();
    for (const [field, value] of [
      ['maxSegmentationSeconds', 0.5], ['maxSegmentationSeconds', 601],
      ['segmentationDetectionThreshold', 0.009], ['segmentationDetectionThreshold', 1.01],
      ['maxSegmentationObjects', 0], ['maxSegmentationObjects', 17],
      ['segmentationTimeoutSeconds', 59], ['segmentationTimeoutSeconds', 3601],
      ['maxSegmentationObjects', 2.5],
    ] as const) {
      expect(validateStepConfig('VideoAnalyze', { ...base, [field]: value }).valid).toBe(false);
    }

    expect(validateStepConfig('VideoAnalyze', {
      ...base,
      maxSegmentationSeconds: 1,
      segmentationDetectionThreshold: 0.01,
      maxSegmentationObjects: 1,
      segmentationTimeoutSeconds: 60,
      allowSourceMediaEgress: true,
      segmentationProviderId: '11111111-1111-1111-1111-111111111111',
    })).toEqual({ valid: true, errors: [] });

    expect(validateStepConfig('VideoAnalyze', {
      ...base,
      maxSegmentationSeconds: 600,
      segmentationDetectionThreshold: 1,
      maxSegmentationObjects: 16,
      segmentationTimeoutSeconds: 3600,
    }).valid).toBe(true);
  });
});
