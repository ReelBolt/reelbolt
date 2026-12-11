/** True for WebKit engines: Safari, every iOS browser (all run on WebKit), and WebKit webviews; not Chromium-based browsers (their user agent also says WebKit). */
export function isWebKitEngine(userAgent: string | undefined = typeof navigator === 'undefined' ? undefined : navigator.userAgent): boolean {
  if (!userAgent || !/AppleWebKit/i.test(userAgent) || /jsdom/i.test(userAgent)) return false;
  if (/iPhone|iPad|iPod/i.test(userAgent)) return true;
  return !/Chrome|Chromium|Edg|OPR|Android/i.test(userAgent);
}
