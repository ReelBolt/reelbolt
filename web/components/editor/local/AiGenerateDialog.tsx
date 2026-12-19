'use client';

import React, { useCallback, useEffect, useRef, useState } from 'react';
import { Alert, Button, Checkbox, Group, Modal, NumberInput, Progress, Select, Stack, Text, Textarea, TextInput } from '@mantine/core';
import { useFormat, useT, type T } from '@/i18n';
import { ApiError } from '@/lib/api/client';
import {
  AI_JOB_TERMINAL,
  aiDestination,
  cancelAiJob,
  estimateAi,
  fetchAiJob,
  fetchAiStatus,
  grantAiConsent,
  isAiRefusalCode,
  startAi,
  type AiCapabilityKind,
  type AiEstimate,
  type AiJob,
  type AiParams,
  type ImageMode,
  type AiStatus,
} from '@/lib/editing/local/ai';
import { AiConsentDialog } from './AiConsentDialog';

const POLL_MS = 1500;
const POLL_RETRY_MS = 500;
const POLL_ATTEMPTS = 3;
const RESOLUTIONS = ['720p', '1080p'] as const;
const ASPECT_RATIOS = ['16:9', '9:16', '1:1'] as const;
const IMAGE_ASPECT_RATIOS = ['1:1', '16:9', '9:16', '4:3', '3:4'] as const;

type Phase = 'form' | 'estimating' | 'estimated' | 'starting' | 'running' | 'succeeded' | 'failed';

export interface AiGenerateDialogProps {
  projectId: string;
  capability: AiCapabilityKind;
  imageMode?: ImageMode;
  sourceFileId?: string;
  opened: boolean;
  onClose: () => void;
  onCreated: () => void;
  revealToken?: number;
  onBackground?: (background: boolean) => void;
}

export function AiGenerateDialog(props: AiGenerateDialogProps) {
  return props.opened ? <OpenDialog {...props} /> : null;
}

function sourceTooLargeText(t: T, engineMessage: string): string {
  const found = /(\d+(?:[.,]\d+)?)\s*MB\b/i.exec(engineMessage);
  if (found === null) return t('refusal.ai_image_source_too_large');
  return t('refusal.ai_image_source_too_large_limit', { mb: Number(found[1].replace(',', '.')) });
}

function refusalText(t: T, code: string | null | undefined, fallback: string): string {
  if (!isAiRefusalCode(code)) return fallback;
  switch (code) {
    case 'ai_not_configured':
      return t('refusal.ai_not_configured');
    case 'ai_consent_required':
      return t('refusal.ai_consent_required');
    case 'ai_not_signed_in':
      return t('refusal.ai_not_signed_in');
    case 'ai_spend_cap_exceeded':
      return t('refusal.ai_spend_cap_exceeded');
    case 'ai_estimate_changed':
      return t('refusal.ai_estimate_changed');
    case 'ai_estimate_not_accepted':
      return t('refusal.ai_estimate_not_accepted');
    case 'ai_download_refused':
      return t('refusal.ai_download_refused');
    case 'ai_resolution_unsupported':
      return t('refusal.ai_resolution_unsupported');
    case 'ai_busy':
      return t('refusal.ai_busy');
    case 'INSUFFICIENT_CREDITS':
      return t('refusal.INSUFFICIENT_CREDITS');
    case 'PLAN_NOT_ENTITLED':
      return t('refusal.PLAN_NOT_ENTITLED');
    case 'ai_image_source_too_large':
    case 'CLOUD_IMAGE_SOURCE_TOO_LARGE':
      return sourceTooLargeText(t, fallback);
    case 'ai_image_source_invalid':
    case 'CLOUD_IMAGE_SOURCE_INVALID':
      return t('refusal.ai_image_source_invalid');
    case 'CONTENT_BLOCKED':
      return t('refusal.CONTENT_BLOCKED');
    case 'ai_price_unavailable':
      return t('refusal.ai_price_unavailable');
    case 'ai_image_source_too_many_pixels':
      return t('refusal.ai_image_source_too_many_pixels');
    case 'ai_image_converter_busy':
      return t('refusal.ai_image_converter_busy');
  }
}

function jobErrorText(t: T, code: string | null | undefined): string {
  switch (code) {
    case 'PROVIDER_INSUFFICIENT_BALANCE':
      return t('jobError.PROVIDER_INSUFFICIENT_BALANCE');
    case 'PROVIDER_AUTH_FAILED':
      return t('jobError.PROVIDER_AUTH_FAILED');
    case 'PROVIDER_REJECTED':
      return t('jobError.PROVIDER_REJECTED');
    case 'PROVIDER_FAILED':
      return t('jobError.PROVIDER_FAILED');
    case 'ai_provider_failed':
      return t('jobError.ai_provider_failed');
    case 'ai_timed_out':
      return t('jobError.ai_timed_out');
    case 'ai_rate_limited':
      return t('jobError.ai_rate_limited');
    case 'ai_output_too_large':
      return t('jobError.ai_output_too_large');
    default:
      return t('jobFailed');
  }
}

function OpenDialog({ projectId, capability, imageMode = 'generate', sourceFileId, onClose, onCreated, revealToken = 0, onBackground }: AiGenerateDialogProps) {
  const t = useT('editorLocal.ai');
  const f = useFormat();
  const [status, setStatus] = useState<AiStatus | null>(null);
  const [text, setText] = useState('');
  const [durationSec, setDurationSec] = useState<number>(5);
  const [resolution, setResolution] = useState<string>('720p');
  const [aspectRatio, setAspectRatio] = useState<string>(capability === 'image' ? '1:1' : '16:9');
  const [freeResolution, setFreeResolution] = useState('');
  const [freeAspect, setFreeAspect] = useState('');
  const [phase, setPhase] = useState<Phase>('form');
  const [estimate, setEstimate] = useState<AiEstimate | null>(null);
  const [accepted, setAccepted] = useState(false);
  const [doneNote, setDoneNote] = useState<string | null>(null);
  const [pictureConfirmed, setPictureConfirmed] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const [consentOpen, setConsentOpen] = useState(false);
  const [consentBusy, setConsentBusy] = useState(false);
  const [consentError, setConsentError] = useState<string | null>(null);
  const [jobId, setJobId] = useState<string | null>(null);
  const revealKey = `${revealToken}:${sourceFileId ?? ''}`;
  const [hiddenKey, setHiddenKey] = useState<string | null>(null);
  const hidden = hiddenKey === revealKey;
  const hiddenRef = useRef(false);
  const backgroundRef = useRef(onBackground);
  useEffect(() => {
    backgroundRef.current = onBackground;
  }, [onBackground]);
  useEffect(() => {
    backgroundRef.current?.(hidden);
    return () => backgroundRef.current?.(false);
  }, [hidden]);
  useEffect(() => {
    hiddenRef.current = hidden;
  }, [hidden]);
  const closeRef = useRef(onClose);
  useEffect(() => {
    closeRef.current = onClose;
  }, [onClose]);
  const createdRef = useRef(onCreated);
  const createdPendingRef = useRef(false);
  const grantedRef = useRef(false);
  const afterConsentRef = useRef<'estimate' | 'start'>('estimate');
  useEffect(() => {
    createdRef.current = onCreated;
  }, [onCreated]);
  const closedRef = useRef(false);
  const activeJobRef = useRef<string | null>(null);
  const projectRef = useRef(projectId);
  useEffect(() => {
    projectRef.current = projectId;
  }, [projectId]);
  useEffect(() => {
    closedRef.current = false;
    return () => {
      closedRef.current = true;
      if (createdPendingRef.current) createdRef.current();
      const active = activeJobRef.current;
      if (active !== null) {
        activeJobRef.current = null;
        const project = projectRef.current;
        const created = createdRef.current;
        fetchAiJob(project, active).then(
          (job) => {
            if (job.state === 'succeeded') created();
            else if (!AI_JOB_TERMINAL.includes(job.state)) void cancelAiJob(project, active).catch(() => undefined);
          },
          () => void cancelAiJob(project, active).catch(() => undefined),
        );
      }
    };
  }, []);

  const failure = useCallback((error: unknown): string => (error instanceof ApiError ? refusalText(t, error.code, error.message) : t('requestFailed')), [t]);

  useEffect(() => {
    let cancelled = false;
    fetchAiStatus(projectId, capability).then(
      (answer) => {
        if (!cancelled) setStatus(answer);
      },
      (error: unknown) => {
        if (!cancelled) setMessage(failure(error));
      },
    );
    return () => {
      cancelled = true;
    };
  }, [projectId, capability, failure]);

  useEffect(() => {
    if (phase !== 'running' || jobId === null) return;
    let cancelled = false;
    let timer: ReturnType<typeof setTimeout> | null = null;
    const settle = (job: AiJob) => {
      activeJobRef.current = null;
      if (job.state === 'succeeded' && hiddenRef.current) {
        createdRef.current();
        closeRef.current();
        return;
      }
      hiddenRef.current = false;
      setHiddenKey(null);
      if (job.state === 'succeeded') {
        createdPendingRef.current = true;
        setDoneNote(job.messageCode === 'ai_result_format_unrecognised' ? t('jobNote.ai_result_format_unrecognised') : (job.message ?? null));
        setPhase('succeeded');
      } else {
        setMessage(refusalText(t, job.errorCode, isAiRefusalCode(job.errorCode) ? (job.message ?? '') : job.state === 'cancelled' ? t('cancelled') : jobErrorText(t, job.errorCode)));
        setPhase('failed');
      }
    };
    let failures = 0;
    const giveUp = (error: unknown) => {
      activeJobRef.current = null;
      void cancelAiJob(projectId, jobId).catch(() => undefined);
      hiddenRef.current = false;
      setHiddenKey(null);
      setMessage(failure(error));
      setPhase('failed');
    };
    const poll = () => {
      fetchAiJob(projectId, jobId).then(
        (job) => {
          if (cancelled) return;
          failures = 0;
          if (AI_JOB_TERMINAL.includes(job.state)) settle(job);
          else timer = setTimeout(poll, POLL_MS);
        },
        (error: unknown) => {
          if (cancelled) return;
          failures += 1;
          if (failures >= POLL_ATTEMPTS) giveUp(error);
          else timer = setTimeout(poll, POLL_RETRY_MS * 2 ** (failures - 1));
        },
      );
    };
    poll();
    return () => {
      cancelled = true;
      if (timer) clearTimeout(timer);
    };
  }, [phase, jobId, projectId, t, failure]);

  const params = (): AiParams => {
    if (capability === 'voice') return { text: text.trim() };
    if (capability === 'image') {
      return {
        mode: imageMode,
        prompt: text.trim(),
        ...(chosenAspect === '' ? {} : { aspectRatio: chosenAspect }),
        ...(imageMode === 'edit' && sourceFileId !== undefined ? { sourceFileId } : {}),
      };
    }
    return { prompt: text.trim(), durationSec, resolution: chosenResolution, aspectRatio: chosenAspect };
  };
  const destination = status ? aiDestination(status) : '';
  const cloud = status?.mode === 'cloud' || status?.cloud === true;
  const resolutionOptions: readonly string[] = status?.resolutions ?? RESOLUTIONS;
  const aspectOptions: readonly string[] = status?.aspectRatios ?? (capability === 'image' ? IMAGE_ASPECT_RATIOS : ASPECT_RATIOS);
  const noAspectRatios = capability === 'video' && status !== null && aspectOptions.length === 0;
  const freeAspectList = status?.aspectRatios === null && !cloud;
  const chosenAspect = freeAspectList ? freeAspect.trim() : aspectOptions.includes(aspectRatio) ? aspectRatio : (aspectOptions[0] ?? aspectRatio);
  const freeResolutionList = status?.resolutions === null && !cloud;
  const noResolutions = capability === 'video' && status !== null && resolutionOptions.length === 0;
  const chosenResolution = freeResolutionList ? freeResolution.trim() : resolutionOptions.includes(resolution) ? resolution : (resolutionOptions[0] ?? resolution);
  const priceUnavailable = estimate?.estimate != null && (estimate.estimate.low === null || estimate.estimate.high === null);
  const usable = status !== null && status.available;

  const edit = () => {
    setPhase('form');
    setEstimate(null);
    setAccepted(false);
    setMessage(null);
  };

  const runEstimate = async (notice: string | null = null) => {
    setPhase('estimating');
    setMessage(notice);
    try {
      const answer = await estimateAi(projectId, capability, params());
      if (answer.estimate === null && answer.code === 'ai_consent_required' && !grantedRef.current) {
        setStatus((current) => (current ? { ...current, consent: false } : current));
        afterConsentRef.current = 'estimate';
        setPhase('form');
        setMessage(null);
        setConsentOpen(true);
        return;
      }
      setEstimate(answer);
      setAccepted(false);
      if (!answer.affordable && answer.code !== 'ai_price_unavailable') setMessage(refusalText(t, answer.code, answer.message ?? t('notAffordable')));
      setPhase('estimated');
    } catch (error) {
      setMessage(failure(error));
      setPhase('form');
    }
  };

  const runStart = async () => {
    if (!estimate?.estimate || estimate.estimate.high === null) return;
    setPhase('starting');
    setMessage(null);
    try {
      const started = await startAi(projectId, capability, params(), { kind: estimate.estimate.kind, high: estimate.estimate.high });
      if (closedRef.current) {
        void cancelAiJob(projectId, started.jobId).catch(() => undefined);
        return;
      }
      activeJobRef.current = started.jobId;
      setJobId(started.jobId);
      setPhase('running');
    } catch (error) {
      if (error instanceof ApiError && error.code === 'ai_price_unavailable') {
        setMessage(null);
        setEstimate((current) => (current ? { ...current, affordable: false, code: 'ai_price_unavailable' } : current));
        setPhase('estimated');
        return;
      }
      if (error instanceof ApiError && error.code === 'ai_estimate_changed') {
        await runEstimate(failure(error));
        return;
      }
      setMessage(failure(error));
      if (error instanceof ApiError && error.code === 'ai_consent_required') {
        setStatus((current) => (current ? { ...current, consent: false } : current));
        afterConsentRef.current = 'start';
        setConsentOpen(true);
      }
      setPhase('estimated');
    }
  };

  const onEstimate = () => {
    grantedRef.current = false;
    if (status && !status.consent) {
      afterConsentRef.current = 'estimate';
      setConsentOpen(true);
    } else void runEstimate();
  };

  const onStart = () => {
    if (status && !status.consent) {
      afterConsentRef.current = 'start';
      setConsentOpen(true);
    }
    else void runStart();
  };

  const onConsent = async () => {
    setConsentBusy(true);
    setConsentError(null);
    try {
      setStatus(await grantAiConsent(projectId, capability));
      grantedRef.current = true;
      setConsentOpen(false);
      if (afterConsentRef.current === 'estimate') await runEstimate();
      else await runStart();
    } catch (error) {
      setConsentError(failure(error));
    } finally {
      setConsentBusy(false);
    }
  };

  const onCancelJob = async () => {
    if (jobId === null) return;
    try {
      await cancelAiJob(projectId, jobId);
    } catch (error) {
      setMessage(failure(error));
    }
  };

  const range = (figures: NonNullable<AiEstimate['estimate']>): string => {
    const { kind } = figures;
    const low = figures.low ?? 0;
    const high = figures.high ?? 0;
    const show = (n: number) => (kind === 'credits' ? f.number(n) : f.currency(n, 'USD'));
    return low === high ? show(low) : t('range', { low: show(low), high: show(high) });
  };

  const close = () => {
    if (phase === 'running' && jobId !== null) {
      hiddenRef.current = true;
      setHiddenKey(revealKey);
      return;
    }
    closedRef.current = true;
    activeJobRef.current = null;
    if (phase === 'running' && jobId !== null) void cancelAiJob(projectId, jobId).catch(() => undefined);
    if (createdPendingRef.current) {
      createdPendingRef.current = false;
      createdRef.current();
    }
    onClose();
  };

  const editsPicture = capability === 'image' && imageMode === 'edit';
  const formDisabled = phase !== 'form';
  const hasInput = text.trim().length > 0 && (capability !== 'video' || (chosenResolution !== '' && chosenAspect !== ''));

  const dialogTitle = capability === 'voice' ? t('voiceTitle') : capability === 'image' ? (imageMode === 'edit' ? t('imageEditTitle') : t('imageTitle')) : t('videoTitle');
  const inputLabel = capability === 'voice' ? t('voiceText') : capability === 'image' ? (imageMode === 'edit' ? t('imageEditPrompt') : t('imagePrompt')) : t('videoPrompt');

  return (
    <>
      <Modal opened={!hidden} onClose={close} title={dialogTitle} centered trapFocus returnFocus data-testid={`ai-dialog-${capability}`}>
        <Stack gap="sm">
          {status !== null && !status.available && (
            <Alert color="yellow" data-testid="ai-unavailable">
              {status.mode === 'off' ? t('turnedOff') : t('refusal.ai_not_configured')}
            </Alert>
          )}
          {usable && (
            <Text size="xs" c="dimmed" data-testid="ai-destination">
              {cloud ? t('runsOnCloud') : t('runsOnKey', { host: destination })}
            </Text>
          )}
          {capability === 'video' && (freeResolutionList || freeAspectList) && (
            <Text size="xs" c="dimmed" data-testid="ai-resolutions-unknown">
              {t('resolutionsUnknown')}
            </Text>
          )}
          {noAspectRatios && (
            <Text size="sm" c="red" role="alert" data-testid="ai-no-aspect-ratios">
              {t('noAspectRatios')}
            </Text>
          )}
          {noResolutions && (
            <Text size="sm" c="red" role="alert" data-testid="ai-no-resolutions">
              {t('noResolutions')}
            </Text>
          )}
          {capability === 'image' && imageMode === 'edit' && (
            <Text size="xs" c="dimmed" data-testid="ai-image-edit-note">
              {t('imageEditNote')}
            </Text>
          )}
          <Textarea
            label={inputLabel}
            value={text}
            onChange={(e) => setText(e.currentTarget.value)}
            minRows={3}
           
            disabled={formDisabled || !usable}
            data-autofocus
            data-testid="ai-input"
          />
          {capability === 'video' && (
            <Group grow align="flex-start">
              <NumberInput label={t('duration')} value={durationSec} min={1} max={30} onChange={(v) => setDurationSec(typeof v === 'number' ? v : 5)} disabled={formDisabled || !usable} data-testid="ai-duration" />
              {freeResolutionList ? (
                <TextInput label={t('resolution')} value={freeResolution} onChange={(e) => setFreeResolution(e.currentTarget.value)} disabled={formDisabled || !usable} data-testid="ai-resolution" />
              ) : (
                <Select label={t('resolution')} data={[...resolutionOptions]} value={chosenResolution} onChange={(v) => setResolution(v ?? '720p')} allowDeselect={false} disabled={formDisabled || !usable} data-testid="ai-resolution" />
              )}
              {freeAspectList ? (
                <TextInput label={t('aspectRatio')} value={freeAspect} onChange={(e) => setFreeAspect(e.currentTarget.value)} disabled={formDisabled || !usable} data-testid="ai-aspect" />
              ) : (
                <Select label={t('aspectRatio')} data={[...aspectOptions]} value={chosenAspect} onChange={(v) => setAspectRatio(v ?? '16:9')} allowDeselect={false} disabled={formDisabled || !usable} data-testid="ai-aspect" />
              )}
            </Group>
          )}
          {capability === 'image' && (
            <Group grow align="flex-start">
              {freeAspectList ? (
                <TextInput label={t('aspectRatio')} value={freeAspect} onChange={(e) => setFreeAspect(e.currentTarget.value)} disabled={formDisabled || !usable} data-testid="ai-aspect" />
              ) : (
                <Select label={t('aspectRatio')} data={[...aspectOptions]} value={chosenAspect} onChange={(v) => setAspectRatio(v ?? '1:1')} allowDeselect={false} disabled={formDisabled || !usable} data-testid="ai-aspect" />
              )}
            </Group>
          )}
          {editsPicture && usable && (
            <Checkbox
              size="sm"
              label={t('sendPicture', { destination: cloud ? t('consent.cloudName') : destination })}
              checked={pictureConfirmed}
              onChange={(e) => {
                setPictureConfirmed(e.currentTarget.checked);
                if (!e.currentTarget.checked && phase !== 'form') edit();
              }}
              disabled={phase === 'estimating' || phase === 'starting' || phase === 'running' || phase === 'succeeded'}
              data-testid="ai-send-picture"
            />
          )}
          {editsPicture && usable && !pictureConfirmed && (
            <Text size="sm" c="dimmed" data-testid="ai-confirm-for-price">
              {t('confirmForPrice')}
            </Text>
          )}
          {priceUnavailable && (phase === 'estimated' || phase === 'starting') && (
            <Text size="sm" c="red" role="alert" data-testid="ai-price-unavailable">
              {estimate?.code === 'ai_price_unavailable' ? refusalText(t, estimate.code, t('priceUnavailable')) : t('priceUnavailable')}
            </Text>
          )}
          {estimate?.estimate && !priceUnavailable && (phase === 'estimated' || phase === 'starting') && (
            <Stack gap={4} data-testid="ai-estimate">
              <Text size="sm" fw={600} data-testid="ai-estimate-amount">
                {estimate.estimate.kind === 'credits' ? t('estimateCredits', { amount: range(estimate.estimate) }) : t('estimateKey', { amount: range(estimate.estimate), host: destination })}
              </Text>
              {estimate.estimate.kind === 'credits' && estimate.estimate.balanceCredits !== undefined && <Text size="xs" c="dimmed">{t('balance', { amount: f.number(estimate.estimate.balanceCredits) })}</Text>}
              {estimate.estimate.kind === 'provider-usd' && status?.capUsd != null && <Text size="xs" c="dimmed">{t('cap', { amount: f.currency(status.capUsd, 'USD') })}</Text>}
              {estimate.affordable && (
                <Checkbox size="sm" label={t('accept')} checked={accepted} onChange={(e) => setAccepted(e.currentTarget.checked)} data-testid="ai-accept" />
              )}
            </Stack>
          )}
          {(phase === 'running' || phase === 'starting') && (
            <Stack gap={4} data-testid="ai-progress">
              <Progress value={100} animated size="sm" aria-label={t('working')} />
              <Text size="xs" c="dimmed">{t('working')}</Text>
            </Stack>
          )}
          {phase === 'succeeded' && (
            <Alert color="green" data-testid="ai-done">
              {t('done')}
              {doneNote && (
                <Text size="sm" data-testid="ai-done-note">
                  {doneNote}
                </Text>
              )}
            </Alert>
          )}
          {message && (
            <Text size="sm" c="red" role="alert" data-testid="ai-message">
              {message}
            </Text>
          )}
          <Group justify="flex-end" gap="xs">
            {phase === 'running' && (
              <Button variant="default" mih={44} onClick={() => void onCancelJob()} data-testid="ai-cancel-job">
                {t('cancelJob')}
              </Button>
            )}
            {(phase === 'estimated' || phase === 'failed') && (
              <Button variant="default" mih={44} onClick={edit} data-testid="ai-edit">
                {t('edit')}
              </Button>
            )}
            <Button variant="default" mih={44} onClick={close} data-testid="ai-close">
              {phase === 'succeeded' ? t('close') : phase === 'running' ? t('hide') : t('notNow')}
            </Button>
            {(phase === 'form' || phase === 'estimating') && (
              <Button mih={44} disabled={!usable || !hasInput || noResolutions || noAspectRatios || (editsPicture && !pictureConfirmed)} loading={phase === 'estimating'} onClick={onEstimate} data-testid="ai-estimate-button">
                {t('showEstimate')}
              </Button>
            )}
            {(phase === 'estimated' || phase === 'starting') && (
              <Button mih={44} disabled={!estimate?.affordable || priceUnavailable || !accepted || (editsPicture && !pictureConfirmed)} loading={phase === 'starting'} onClick={onStart} data-testid="ai-start">
                {t('start')}
              </Button>
            )}
          </Group>
        </Stack>
      </Modal>
      <AiConsentDialog
        opened={consentOpen}
        busy={consentBusy}
        capability={capability}
        imageMode={imageMode}
        cloud={cloud}
        destination={destination}
        error={consentError}
        onCancel={() => {
          setConsentOpen(false);
          setConsentError(null);
        }}
        onConfirm={() => void onConsent()}
      />
    </>
  );
}
