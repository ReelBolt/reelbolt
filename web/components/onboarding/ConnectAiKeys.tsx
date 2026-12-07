'use client';

import { useState } from 'react';
import { Alert, Anchor, Button, Group, PasswordInput, Stack, Text, Title } from '@mantine/core';
import { createProvider, getProviders, testProviderConfig } from '@/lib/api/inference-providers';
import { plainErrorMessage } from '@/lib/api/network-error';
import { useAuth } from '@/lib/hooks/use-auth';
import { KIND_DEFAULT_ENDPOINT } from '@/components/admin/provider-catalog';
import { PROVIDER_PRESETS, heldDefaultCapabilities, presetModels, type ProviderPreset } from '@/lib/onboarding/provider-presets';
import { useT } from '@/i18n';

const PRESET_CAPABILITIES = [...new Set(PROVIDER_PRESETS.flatMap((p) => p.models.flatMap((m) => m.capabilities)))];

const TARGET = { minHeight: 44 } as const;

const endpointOf = (preset: ProviderPreset): string => KIND_DEFAULT_ENDPOINT[preset.kind] ?? preset.endpoint;

/**
 * The guided "Connect your AI keys" step: a preset creates the provider, its models and their
 * capability rows through the workspace's own inference-providers API, after a successful test.
 * Owner and Admin only; everyone else is told to ask the workspace owner.
 */
export function ConnectAiKeys({ onDone }: { onDone: () => void }) {
  const t = useT('onboarding.connectKeys');
  const { isOrgAdmin } = useAuth();
  const [preset, setPreset] = useState<ProviderPreset | null>(null);
  const [apiKey, setApiKey] = useState('');
  const [tested, setTested] = useState(false);
  const [busy, setBusy] = useState<'testing' | 'saving' | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [connected, setConnected] = useState<string[]>([]);

  if (!isOrgAdmin) {
    return (
      <Stack gap="sm" data-testid="connect-keys-member">
        <Title order={2} size="h3">{t('title')}</Title>
        <Text size="sm">{t('askOwner')}</Text>
        <Button style={TARGET} onClick={onDone}>{t('continue')}</Button>
      </Stack>
    );
  }

  const choose = (next: ProviderPreset) => {
    setPreset(next);
    setApiKey('');
    setTested(false);
    setError(null);
  };

  const test = async () => {
    if (!preset) return;
    const first = preset.models[0]!;
    setBusy('testing');
    setError(null);
    try {
      const result = await testProviderConfig(
        { kind: preset.kind, endpoint: endpointOf(preset), apiKey: apiKey.trim(), modelCode: first.modelCode, capability: first.capabilities[0]! },
        'org',
      );
      if (result.ok) setTested(true);
      else setError(result.error || t('testFailed'));
    } catch (err) {
      setError(plainErrorMessage(err));
    } finally {
      setBusy(null);
    }
  };

  const heldDefaults = async (): Promise<Set<string>> => {
    try {
      return heldDefaultCapabilities(await getProviders('org'));
    } catch {
      return new Set(PRESET_CAPABILITIES);
    }
  };

  const save = async () => {
    if (!preset || !tested) return;
    setBusy('saving');
    setError(null);
    try {
      await createProvider(
        { name: preset.name, kind: preset.kind, endpoint: endpointOf(preset), apiKey: apiKey.trim(), isEnabled: true, personalOAuthMode: false, models: presetModels(preset, await heldDefaults()) },
        'org',
      );
      setConnected((c) => [...c, preset.name]);
      setPreset(null);
      setApiKey('');
      setTested(false);
    } catch (err) {
      setError(plainErrorMessage(err));
    } finally {
      setBusy(null);
    }
  };

  return (
    <Stack gap="sm" data-testid="connect-keys">
      <Title order={2} size="h3">{t('title')}</Title>
      <Text size="sm">{t('body')}</Text>
      <Group gap="xs" role="group" aria-label={t('presets')}>
        {PROVIDER_PRESETS.map((p) => (
          <Button
            key={p.id}
            style={TARGET}
            variant={preset?.id === p.id ? 'filled' : 'default'}
            disabled={busy !== null}
            onClick={() => choose(p)}
            data-testid={`preset-${p.id}`}
          >
            {p.name}
          </Button>
        ))}
      </Group>
      {preset && (
        <Stack gap="xs">
          <Anchor href={preset.keyUrl} target="_blank" rel="noopener noreferrer" size="sm">{t('getKey', { name: preset.name })}</Anchor>
          <PasswordInput
            label={t('keyLabel', { name: preset.name })}
            value={apiKey}
            onChange={(e) => { setApiKey(e.currentTarget.value); setTested(false); }}
            autoComplete="off"
          />
          <Group gap="xs">
            <Button style={TARGET} variant="default" loading={busy === 'testing'} disabled={!apiKey.trim() || busy !== null} onClick={() => void test()} data-testid="connect-test">
              {t('test')}
            </Button>
            <Button style={TARGET} loading={busy === 'saving'} disabled={!tested || busy !== null} onClick={() => void save()} data-testid="connect-save">
              {t('save')}
            </Button>
          </Group>
          {tested && <Text size="sm" c="green" data-testid="connect-tested">{t('testOk')}</Text>}
        </Stack>
      )}
      {error && <Alert color="red" data-testid="connect-error">{error}</Alert>}
      {connected.length > 0 && <Text size="sm" data-testid="connect-connected">{t('connected', { list: connected.join(', ') })}</Text>}
      <Group gap="xs">
        <Button style={TARGET} variant={connected.length > 0 ? 'filled' : 'subtle'} disabled={busy !== null} onClick={onDone} data-testid="connect-continue">
          {connected.length > 0 ? t('continue') : t('later')}
        </Button>
      </Group>
    </Stack>
  );
}
