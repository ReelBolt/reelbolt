import { buildMetadata } from '@/lib/seo';
import { Link } from '@/i18n/link';
import { DpaDocument } from '@/components/legal/DpaDocument';
import { DPA_IT } from '@/lib/dpa';

// The Italian translation of the DPA. The English text sits in Privacy Policy Section 15 and prevails; this
// page is kept so the translation stays available (legal pages are English-only otherwise).
export const metadata = buildMetadata({
  title: 'Accordo sul trattamento dei dati (DPA), versione italiana',
  description: 'Testo italiano dell’accordo sul trattamento dei dati personali (art. 28 GDPR) di ReelBolt.',
  path: '/legal/dpa-it',
  noIndex: true,
});

export default function DpaItalianPage() {
  return (
    <>
      <h1 className="font-display text-3xl font-bold text-ink sm:text-4xl">{DPA_IT.heading}</h1>
      <p className="mt-4 font-sans text-ink-muted" lang="en">
        This is the Italian translation of the Data Processing Agreement. The English text prevails and is in{' '}
        <Link href="/legal/privacy#dpa" className="text-accent-ink hover:text-accent">
          Section 15 of the Privacy Policy
        </Link>
        .
      </p>
      <DpaDocument lang="it" />
    </>
  );
}
