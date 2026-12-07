/**
 * The one-line note the open beta adds above a post that states a plan, a price or the free trial.
 * Posts are dated records, so their text is never rewritten: the note says what changed and the post
 * stays as it was written.
 */
export const OPEN_BETA_POST_NOTE =
  'Note: ReelBolt is now a free open beta. The plans, prices and free trial mentioned below are from when this post was written.';

/** The posts, besides every `reelbolt-vs-*` comparison, that mention a plan, a price or the free trial. */
export const POSTS_WITH_PLAN_CLAIMS: readonly string[] = [
  'ai-video-editors-for-people-who-do-not-edit-2026',
  'a-story-to-tell',
  'enhance-a-clip',
  'first-video-in-one-sitting',
  'five-clip-shot-list',
  'hello-reelbolt',
  'lessons-into-short-clips',
  'product-promo-video-tools-2026',
  'recipe-marketplace',
  'reelbolt-public-api',
  'reelbolt-avatars',
  'stop-editing-on-weekends',
  'tell-your-cause',
  'video-for-your-small-business',
  'what-a-highlight-edit-removes',
  'whats-new-reelbolt-0-3',
  'edits-that-respect-speech',
  'why-reelbolt-is-open-source',
];

/** The note for a post, or undefined when the build is not the open beta or the post states nothing about plans. */
export function openBetaNoteFor(slug: string, openBeta: boolean): string | undefined {
  if (!openBeta) return undefined;
  return slug.startsWith('reelbolt-vs-') || POSTS_WITH_PLAN_CLAIMS.includes(slug) ? OPEN_BETA_POST_NOTE : undefined;
}
