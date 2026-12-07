// @vitest-environment jsdom
import { describe, it, expect } from 'vitest';
import { ApiError } from '@/lib/api/client';
import { insufficientCredits } from '@/lib/api/billing';
import { planRefusalOf, planRefusalFromBody, failedRunPlanRefusal } from '@/lib/utils/plan-refusal';
import { notifyInsufficientCredits } from '@/components/billing/insufficientCreditsNotification';
import { creditsRefusalOf } from '@/components/assistant/AssistantCreditsNotice';
import { describeSubjectRefusal } from '@/lib/editor/subject-refusal';
import { describeRenderRefusal } from '@/components/editor/deliver/render-refusal';
import { refusedFeature } from '@/components/avatars/variants/variant-errors';
import { runBlockDetailOf } from '@/lib/telemetry/run-events';

const serverError = new ApiError('boom', 500, [], { message: 'boom' });
const notFound = new ApiError('not found', 404, [], undefined);
const insufficientBody = { code: 'INSUFFICIENT_CREDITS', required: 12, balance: 5 };
const planBody = { code: 'PLAN_NOT_ENTITLED', feature: 'video_generation', unlockPlan: 'pro', unlockPlanName: 'Pro' };

describe('open beta: the plan and credit handlers stay compiled and cannot misfire', () => {
  it('insufficientCredits answers null for anything the open beta can send, and still reads a real 402', () => {
    expect(insufficientCredits(serverError)).toBeNull();
    expect(insufficientCredits(notFound)).toBeNull();
    expect(insufficientCredits(new Error('x'))).toBeNull();
    expect(insufficientCredits(new ApiError('no', 402, [], insufficientBody))?.shortfall).toBe(7);
  });

  it('notifyInsufficientCredits shows nothing for a non-billing error', () => {
    expect(notifyInsufficientCredits(serverError)).toBe(false);
    expect(notifyInsufficientCredits(notFound)).toBe(false);
  });

  it('planRefusalOf answers null for a non-402 and for a body without the plan code, and still reads the gate', () => {
    expect(planRefusalOf(serverError)).toBeNull();
    expect(planRefusalOf(new ApiError('no', 402, [], insufficientBody))).toBeNull();
    expect(planRefusalOf(new ApiError('no', 402, [], planBody))?.feature).toBe('video_generation');
  });

  it('planRefusalFromBody ignores a body that is not a gate', () => {
    expect(planRefusalFromBody(undefined)).toBeNull();
    expect(planRefusalFromBody({ message: 'x' })).toBeNull();
    expect(planRefusalFromBody({ planGate: planBody })?.unlockPlanName).toBe('Pro');
  });

  it('failedRunPlanRefusal is null for a run that failed for any other reason', () => {
    const execution = { stepResults: [{ status: 'Failed', failureCode: 'NO_CHAT_PROVIDER', stepType: 'Script' }] } as Parameters<typeof failedRunPlanRefusal>[0];
    expect(failedRunPlanRefusal(execution)).toBeNull();
    const gated = { stepResults: [{ status: 'Failed', failureCode: 'PLAN_NOT_ENTITLED', stepType: 'VideoGenerate' }] } as Parameters<typeof failedRunPlanRefusal>[0];
    expect(failedRunPlanRefusal(gated)).not.toBeNull();
  });

  it('the assistant credits refusal is null for other data parts and still reads INSUFFICIENT_CREDITS', () => {
    expect(creditsRefusalOf(undefined)).toBeNull();
    expect(creditsRefusalOf([{ name: 'other', data: { code: 'X' } }])).toBeNull();
    expect(creditsRefusalOf([{ name: 'credits', data: { code: 'INSUFFICIENT_CREDITS', balance: 3 } }])).toEqual({ code: 'INSUFFICIENT_CREDITS', balance: 3 });
  });

  it('the avatar and object refusal is null without a body and reads the plan code when subjects were sent', () => {
    expect(describeSubjectRefusal(serverError, true)).toBeNull();
    expect(describeSubjectRefusal({ status: 402 }, true)).toBeNull();
    expect(describeSubjectRefusal({ status: 402, body: planBody }, false)).toBeNull();
    expect(describeSubjectRefusal({ status: 402, body: { code: 'PLAN_NOT_ENTITLED', feature: 'avatars' } }, true)).toEqual({ kind: 'plan', feature: 'avatars' });
  });

  it('the render refusal never claims a credit shortfall for a server error and still words a 402', () => {
    expect(describeRenderRefusal(serverError).message).toContain('problem on our side');
    expect(describeRenderRefusal(serverError).planLink).toBeUndefined();
    expect(describeRenderRefusal(new ApiError('no', 402, [], { ...insufficientBody, missing: 7 })).missingCredits).toBe(7);
    expect(describeRenderRefusal(new ApiError('no', 402, [], planBody)).planLink).toBe(true);
  });

  it('a variant refusal names no feature for a body without one', () => {
    expect(refusedFeature(undefined)).toBeNull();
    expect(refusedFeature({ message: 'x' })).toBeNull();
    expect(refusedFeature(planBody)).toBe('video_generation');
  });

  it('a run start that fails for a non-billing reason is never counted as blocked by credits or plan', () => {
    expect(runBlockDetailOf(serverError)).toBe('other');
    expect(runBlockDetailOf(new ApiError('no', 402, [], insufficientBody))).toBe('credits');
    expect(runBlockDetailOf(new ApiError('no', 402, [], planBody))).toBe('plan');
  });
});
