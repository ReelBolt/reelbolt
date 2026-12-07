'use client';

import { useFormat } from '@/i18n';
import { minorToMajor } from './partner-model';

interface Amount {
  currencyCode: string;
  amountMinor: number;
}

export function Money({ amount }: { amount: Amount }) {
  const f = useFormat();
  return <>{f.currency(minorToMajor(amount.amountMinor, amount.currencyCode), amount.currencyCode)}</>;
}

export function MoneyList({ amounts }: { amounts: readonly Amount[] }) {
  return (
    <>
      {amounts.map((m) => (
        <div key={m.currencyCode}>
          <Money amount={m} />
        </div>
      ))}
    </>
  );
}
