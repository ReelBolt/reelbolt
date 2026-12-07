import { useBillingSummary } from './use-billing';

export const OPEN_BETA_MODE = 'openBeta';

/** True while the API reports the free open beta, where every workspace brings its own AI keys. */
export function useOpenBeta(enabled = true): boolean {
  const { data } = useBillingSummary(enabled);
  return data?.mode === OPEN_BETA_MODE;
}
