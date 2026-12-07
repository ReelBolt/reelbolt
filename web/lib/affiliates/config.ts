/**
 * Whether the affiliate partner surfaces exist, from `AFFILIATES_ENABLED`. Read per request on the
 * server and handed to the shell; `true` turns it on and anything else leaves the menu entries out and
 * the pages answering 404. It is a surface switch only: the API refuses every call itself when off.
 */
export function affiliatesEnabled(env: Record<string, string | undefined> = process.env): boolean {
  return env.AFFILIATES_ENABLED === 'true';
}
