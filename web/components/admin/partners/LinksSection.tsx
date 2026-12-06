'use client';

import { useState } from 'react';
import { Alert, Badge, Button, Card, Group, Stack, Table, Text, TextInput, Title } from '@mantine/core';
import { useFormat, useT } from '@/i18n';
import { affiliateErrorCode, createPartnerLink, patchPartnerLink } from '@/lib/api/affiliate-partners';
import { usePartnerLinks, useRevalidatePartners } from '@/lib/hooks/use-affiliate-partners';

const CODE_PATTERN = /^[a-z0-9][a-z0-9-]{1,39}$/;

export function LinksSection({ partnerId, archived }: { partnerId: string; archived: boolean }) {
  const t = useT('adminPartners');
  const f = useFormat();
  const { data } = usePartnerLinks(partnerId);
  const revalidate = useRevalidatePartners();
  const [placement, setPlacement] = useState('');
  const [destinationPath, setDestinationPath] = useState('/');
  const [code, setCode] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const submit = async () => {
    const trimmedCode = code.trim();
    if (placement.trim() === '' || !destinationPath.startsWith('/') || (trimmedCode !== '' && !CODE_PATTERN.test(trimmedCode))) {
      setError(t('errors.invalid'));
      return;
    }
    setBusy(true);
    setError(null);
    try {
      await createPartnerLink(partnerId, {
        placement: placement.trim(),
        destinationPath,
        ...(trimmedCode !== '' ? { code: trimmedCode } : {}),
      });
      setPlacement('');
      setCode('');
      await revalidate();
    } catch (e) {
      setError(affiliateErrorCode(e) === 'link_code_taken' ? t('errors.link_code_taken') : t('errors.generic'));
    } finally {
      setBusy(false);
    }
  };

  const toggle = async (linkId: string, nextArchived: boolean) => {
    try {
      await patchPartnerLink(partnerId, linkId, { archived: nextArchived });
      await revalidate();
    } catch {
      setError(t('errors.generic'));
    }
  };

  return (
    <Card withBorder data-testid="links-section">
      <Stack>
        <Title order={3} size="h4">
          {t('links.heading')}
        </Title>
        {!archived ? (
          <Group align="flex-end" wrap="wrap">
            <TextInput label={t('links.placement')} value={placement} onChange={(e) => setPlacement(e.currentTarget.value)} />
            <TextInput label={t('links.destination')} value={destinationPath} onChange={(e) => setDestinationPath(e.currentTarget.value)} />
            <TextInput
              label={t('links.code')}
              description={t('links.codeHint')}
              value={code}
              onChange={(e) => setCode(e.currentTarget.value)}
            />
            <Button onClick={submit} loading={busy} data-testid="link-submit">
              {t('links.create')}
            </Button>
          </Group>
        ) : null}
        {error ? (
          <Alert color="red" variant="light" data-testid="links-error">
            {error}
          </Alert>
        ) : null}
        {data && data.length === 0 ? <Text c="dimmed">{t('links.empty')}</Text> : null}
        {data && data.length > 0 ? (
          <Table.ScrollContainer minWidth={640}>
            <Table>
              <Table.Thead>
                <Table.Tr>
                  <Table.Th>{t('links.code')}</Table.Th>
                  <Table.Th>{t('links.placement')}</Table.Th>
                  <Table.Th>{t('links.clicks')}</Table.Th>
                  <Table.Th>{t('links.signups')}</Table.Th>
                  <Table.Th>{t('links.paying')}</Table.Th>
                  <Table.Th />
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {data.map((link) => (
                  <Table.Tr key={link.id} data-testid="partner-link-row">
                    <Table.Td>
                      <code>{link.code}</code> {link.archivedAt !== null ? <Badge color="gray">{t('status.archived')}</Badge> : null}
                    </Table.Td>
                    <Table.Td>{link.placement}</Table.Td>
                    <Table.Td>{f.number(link.clicks)}</Table.Td>
                    <Table.Td>{f.number(link.signups)}</Table.Td>
                    <Table.Td>{f.number(link.payingCustomers)}</Table.Td>
                    <Table.Td>
                      <Button size="xs" fz="xs" variant="subtle" onClick={() => toggle(link.id, link.archivedAt === null)}>
                        {link.archivedAt !== null ? t('links.unarchive') : t('links.archive')}
                      </Button>
                    </Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>
          </Table.ScrollContainer>
        ) : null}
      </Stack>
    </Card>
  );
}
