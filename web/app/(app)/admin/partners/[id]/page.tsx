'use client';

import { useParams } from 'next/navigation';
import { Alert } from '@mantine/core';
import { PageHeader } from '@/components/shared/PageHeader';
import { PartnerDetail } from '@/components/admin/partners/PartnerDetail';
import { useT } from '@/i18n';
import { useAuth } from '@/lib/hooks/use-auth';

export default function AdminPartnerPage() {
  const { id } = useParams<{ id: string }>();
  const t = useT('adminPartners');
  const { isPlatformAdmin } = useAuth();
  return (
    <>
      <PageHeader
        title={t('detail.pageTitle')}
        breadcrumbs={[
          { label: t('breadcrumbAdmin'), href: '/admin' },
          { label: t('pageTitle'), href: '/admin/partners' },
          { label: t('detail.pageTitle') },
        ]}
      />
      {isPlatformAdmin ? (
        <PartnerDetail id={id} />
      ) : (
        <Alert color="red" variant="light" title={t('adminOnly.title')} data-testid="partners-admin-only">
          {t('adminOnly.body')}
        </Alert>
      )}
    </>
  );
}
