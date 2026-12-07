'use client';

import Link from 'next/link';
import { Anchor, Text } from '@mantine/core';
import { useAuth } from '@/lib/hooks/use-auth';
import { CONNECT_PROVIDERS_HREF, providerCodeCapability } from '@/lib/utils/provider-codes';
import { useT } from '@/i18n';

/** The one "Connect <capability>" action for a named no-provider code; people who cannot connect are told who can. */
export function ConnectCapabilityAction({ code }: { code: string | null | undefined }) {
  const t = useT('org.connect');
  const { isOrgAdmin } = useAuth();
  const capability = providerCodeCapability(code);
  if (!capability) return null;
  if (!isOrgAdmin) return <Text size="sm" data-testid="connect-ask-owner">{t('askOwner')}</Text>;
  return (
    <Anchor component={Link} href={CONNECT_PROVIDERS_HREF} size="sm" style={{ display: 'inline-flex', alignItems: 'center', minHeight: 44 }} data-testid="connect-capability">
      {t('action', { capability: t(`capability.${capability}`) })}
    </Anchor>
  );
}
