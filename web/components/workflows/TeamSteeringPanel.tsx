'use client';

import { useCallback, useEffect, useMemo, useState } from 'react';
import { Alert, Button, Card, Group, Stack, Text, Textarea } from '@mantine/core';
import { useT } from '@/i18n';
import { ApiError } from '@/lib/api/client';
import {
  extendTeam,
  finishTeam,
  getTeamExtensionQuote,
  listTeamMessages,
  pauseTeam,
  postTeamMessage,
  type TeamExtensionQuote,
  type TeamMessage,
} from '@/lib/api/team-steering';
import type { ExecutionStreamEvent } from '@/lib/hooks/use-execution-stream';
import { openQuestion, stopHereNoteKey, teamLines } from '@/lib/team-steering-events';

const MAX_LENGTH = 2000;

/**
 * Stop here and Finish now are not applied by the engine yet (slice S27 reads them at each turn boundary: that is now built). Before it landed the two
 * controls are disabled with a "coming soon" note: the page must not promise what does not happen. S27 sets this to true.
 */
const TEAM_CONTROLS_READY = true;

export interface TeamSteeringPanelProps {
  projectId: string;
  executionId: string;
  /** The run is Running: only then can the team be steered. */
  running: boolean;
  events: readonly ExecutionStreamEvent[];
  /** An item the customer clicked in the preview or the list; sent as the direction's anchor (an offered id, never a time). */
  anchor?: { itemId: string; revision?: number; label: string } | null;
  onClearAnchor?: () => void;
}

/**
 * The customer in the room: the team's live conversation, a direction box with an optional anchor, Stop here,
 * Finish now and the extension card. Hidden entirely while the `TeamSteering` switch is off on the server (the routes answer
 * 404). Text shown here is already names and prose from the relay; a customer message is a request, never a control.
 */
export function TeamSteeringPanel({ projectId, executionId, running, events, anchor, onClearAnchor }: TeamSteeringPanelProps) {
  const t = useT('teamSteering');
  const [available, setAvailable] = useState<boolean | null>(null);
  const [hasCleanRender, setHasCleanRender] = useState<boolean | undefined>(undefined);
  const [sent, setSent] = useState<TeamMessage[]>([]);
  const [text, setText] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [quote, setQuote] = useState<TeamExtensionQuote | null>(null);
  // The question (by sequence) the last answer was sent to: after the team asks, only the next message is the answer.
  const [answeredSequence, setAnsweredSequence] = useState<number | null>(null);

  const lines = useMemo(() => teamLines(events), [events]);
  const latestQuestion = useMemo(() => openQuestion(lines), [lines]);
  const question = latestQuestion && latestQuestion.sequence !== answeredSequence ? latestQuestion : null;

  useEffect(() => {
    let cancelled = false;
    void listTeamMessages(projectId, executionId)
      .then((list) => {
        if (cancelled) return;
        setAvailable(list !== null);
        if (list) {
          setSent(Array.isArray(list.messages) ? list.messages : []);
          setHasCleanRender(typeof list.hasCleanRender === 'boolean' ? list.hasCleanRender : undefined);
        }
      })
      .catch(() => { if (!cancelled) setAvailable(false); });
    return () => { cancelled = true; };
  }, [projectId, executionId]);

  const fail = useCallback((e: unknown) => {
    if (e instanceof ApiError && e.status === 429) setError(t('errors.rate'));
    else if (e instanceof ApiError && e.status === 409) setError(t('errors.notRunning'));
    else if (e instanceof ApiError && e.status === 422) setError(t('errors.policy'));
    else setError(t('errors.generic'));
  }, [t]);

  const send = async () => {
    const body = text.trim();
    if (!body || busy) return;
    setBusy(true);
    setError(null);
    setNotice(null);
    try {
      const message = await postTeamMessage(projectId, executionId, {
        text: body,
        kind: question ? 'answer' : 'direction',
        ...(anchor ? { anchor: { itemId: anchor.itemId, revision: anchor.revision } } : {}),
      });
      setSent((prev) => [...prev, message]);
      if (question) setAnsweredSequence(question.sequence);
      setText('');
      onClearAnchor?.();
    } catch (e) {
      fail(e);
    } finally {
      setBusy(false);
    }
  };

  const control = async (run: () => Promise<unknown>, done: string) => {
    setBusy(true);
    setError(null);
    setNotice(null);
    try {
      await run();
      setNotice(done);
    } catch (e) {
      fail(e);
    } finally {
      setBusy(false);
    }
  };

  const loadQuote = async () => {
    setBusy(true);
    setError(null);
    try {
      setQuote(await getTeamExtensionQuote(projectId, executionId));
    } catch {
      setError(t('extension.unavailable'));
    } finally {
      setBusy(false);
    }
  };

  // Literal keys so the catalogue checks see both texts used.
  const stopNote = stopHereNoteKey(hasCleanRender) === 'stopping' ? t('stopping') : t('stopNoCleanRender');

  if (!available) return null;

  return (
    <Card withBorder shadow="sm" radius="lg" padding="lg" data-testid="team-steering">
      <Stack gap="sm">
        <Text fw={600}>{t('title')}</Text>
        <Text size="sm" c="dimmed">{t('intro')}</Text>

        {lines.length === 0 && sent.length === 0 ? (
          <Text size="sm" c="dimmed">{t('empty')}</Text>
        ) : (
          <Stack gap={6} data-testid="team-conversation">
            {lines.map((line) => (
              <Text key={line.sequence} size="sm" fw={line.kind === 'question' ? 600 : undefined}>
                {line.author ? <Text span fw={600}>{line.author}: </Text> : null}
                {line.kind === 'preview' ? line.title || line.text : line.text}
              </Text>
            ))}
            {sent.map((message) => (
              <Text key={message.id} size="sm" c="dimmed">
                <Text span fw={600}>{message.mine ? t('you') : message.authorName}: </Text>{message.text}
              </Text>
            ))}
          </Stack>
        )}

        {question ? <Alert color="blue" variant="light">{t('question', { text: question.text })}</Alert> : null}

        {running ? (
          <>
            {anchor ? (
              <Group gap="xs">
                <Text size="xs" c="dimmed">{t('anchor', { label: anchor.label })}</Text>
                <Button size="compact-sm" fz="sm" variant="subtle" onClick={onClearAnchor}>{t('anchorClear')}</Button>
              </Group>
            ) : null}
            <Textarea
              value={text}
              onChange={(e) => setText(e.currentTarget.value.slice(0, MAX_LENGTH))}
              placeholder={question ? t('answerPlaceholder') : t('placeholder')}
              minRows={2}
              autosize
              aria-label={t('placeholder')}
            />
            <Group justify="space-between" wrap="wrap">
              <Group gap="xs">
                <Button variant="default" size="sm" fz="sm" disabled={busy || !TEAM_CONTROLS_READY} onClick={() => void control(() => pauseTeam(projectId, executionId), stopNote)}>
                  {t('stopHere')}
                </Button>
                <Button variant="default" size="sm" fz="sm" color="red" disabled={busy || !TEAM_CONTROLS_READY} onClick={() => void control(() => finishTeam(projectId, executionId), t('finishing'))}>
                  {t('finish')}
                </Button>
                <Button variant="subtle" size="sm" fz="sm" disabled={busy} onClick={() => void loadQuote()}>{t('extension.open')}</Button>
                {!TEAM_CONTROLS_READY && (
                  <Text size="sm" c="dimmed">{t('controlsComingSoon')}</Text>
                )}
              </Group>
              <Button size="sm" fz="sm" loading={busy} disabled={!text.trim()} onClick={() => void send()}>
                {question ? t('answer') : t('send')}
              </Button>
            </Group>
            <Text size="xs" c={hasCleanRender === true ? 'dimmed' : 'orange'} data-testid="team-stop-note">{t('stopHere')}: {stopNote}</Text>
            <Text size="xs" c="dimmed">{t('limits')}</Text>
          </>
        ) : (
          <Text size="sm" c="dimmed">{t('notRunning')}</Text>
        )}

        {quote ? (
          <Alert color="gray" variant="light" title={t('extension.title')} data-testid="team-extension">
            <Stack gap="xs">
              <Text size="sm">
                {quote.billingEnabled && quote.creditsMillis !== null
                  ? t('extension.price', { credits: quote.credits ?? Math.ceil(quote.creditsMillis / 10) / 100 })
                  : t('extension.free')}
              </Text>
              {quote.affordable ? (
                <Button
                  size="sm" fz="sm"
                  disabled={busy}
                  onClick={() => void control(async () => { await extendTeam(projectId, executionId, quote.billingEnabled ? (quote.credits ?? 0) : 0); setQuote(null); }, t('extension.done'))}
                >
                  {t('extension.accept')}
                </Button>
              ) : (
                <Text size="sm" c="red">{t('extension.insufficient')}</Text>
              )}
            </Stack>
          </Alert>
        ) : null}

        {notice ? <Text size="sm" c="teal">{notice}</Text> : null}
        {error ? <Text size="sm" c="red" role="alert">{error}</Text> : null}
      </Stack>
    </Card>
  );
}
