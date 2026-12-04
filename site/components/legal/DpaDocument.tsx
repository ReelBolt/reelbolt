import { DPA_TEXTS, type DpaLanguage } from '@/lib/dpa';

// The Data Processing Agreement, rendered from lib/dpa.ts. English sits inside the Privacy Policy
// (Section 15, anchor #dpa); the Italian translation is its own page. Legal copy: not part of the i18n
// message catalogs (legal pages stay out of them).
const p = 'mt-4 font-sans text-ink-muted';

export function DpaDocument({ lang }: { lang: DpaLanguage }) {
  const t = DPA_TEXTS[lang];
  return (
    <div lang={lang}>
      <p className="font-mono text-xs uppercase tracking-eyebrow text-ink-muted">{t.versionLabel}</p>
      <p className={p}>{t.intro}</p>
      {t.clauses.map((c) => (
        <div key={c.id} id={`dpa-${c.id.replace('.', '-')}`}>
          <h3 className="mt-8 font-display text-base font-bold text-ink">
            {c.id} {c.title}
          </h3>
          <p className={p}>{c.text}</p>
        </div>
      ))}
      <h3 id="dpa-appendix-a" className="mt-8 font-display text-base font-bold text-ink">
        {t.appendixAHeading}
      </h3>
      <div className="mt-4 overflow-x-auto">
        <table className="w-full min-w-[560px] border-collapse text-left text-sm text-ink-muted">
          <thead>
            <tr className="border-b border-line-strong text-ink">
              {t.appendixAColumns.map((col) => (
                <th key={col} className="py-2 pr-4 font-semibold">
                  {col}
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            {t.subprocessors.map((row) => (
              <tr key={row.name} className="border-b border-line align-top">
                <td className="py-2 pr-4 font-semibold text-ink">{row.name}</td>
                <td className="py-2 pr-4">{row.activity}</td>
                <td className="py-2 pr-4">{row.location}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      <h3 id="dpa-appendix-b" className="mt-8 font-display text-base font-bold text-ink">
        {t.appendixBHeading}
      </h3>
      <ul className="mt-4 list-disc space-y-2 pl-5 font-sans text-ink-muted">
        {t.measures.map((m) => (
          <li key={m}>{m}</li>
        ))}
      </ul>
    </div>
  );
}
