'use client';

import { Alert } from '@mantine/core';
import { PageHeader } from '@/components/shared/PageHeader';
import { PartnersPanel } from '@/components/admin/partners/PartnersPanel';
import { useT } from '@/i18n';
import { useAuth } from '@/lib/hooks/use-auth';

export default function AdminPartnersPage() {
  const t = useT('adminPartners');
  const { isPlatformAdmin } = useAuth();
  return (
    <>
      <PageHeader
        title={t('pageTitle')}
        breadcrumbs={[{ label: t('breadcrumbAdmin'), href: '/admin' }, { label: t('pageTitle') }]}
      />
      {isPlatformAdmin ? (
        <PartnersPanel />
      ) : (
        <Alert color="red" variant="light" title={t('adminOnly.title')} data-testid="partners-admin-only">
          {t('adminOnly.body')}
        </Alert>
      )}
    </>
  );
}
