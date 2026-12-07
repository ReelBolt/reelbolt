/**
 * The free open beta switch for the marketing site. Build time: `NEXT_PUBLIC_OPEN_BETA=true` is
 * inlined into the bundle, so changing it needs a rebuild of the `site` image. With it unset or any
 * other value, every surface renders exactly as it did before the switch existed.
 *
 * The value is read through the literal `process.env.NEXT_PUBLIC_OPEN_BETA` expression and handed
 * to the function as its default, for the same reason `site-config` does it for the signup switch:
 * Next only inlines that exact member expression. The parameter stays for the tests.
 */
const OPEN_BETA_FROM_ENV = process.env.NEXT_PUBLIC_OPEN_BETA;

export function openBetaOn(
  env: Record<string, string | undefined> = { NEXT_PUBLIC_OPEN_BETA: OPEN_BETA_FROM_ENV },
): boolean {
  return env.NEXT_PUBLIC_OPEN_BETA === 'true';
}

export const OPEN_BETA = openBetaOn();

