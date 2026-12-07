import type { MediaClip, EditTimeline } from '@/lib/editing/types';
import { inputProfilesIn, inputStageOf, mediaRefOf, ProxyUrlResolver, stabilizedSourcesIn, type ProxyResolverDeps } from '@/lib/editing/preview';
import { derivativeContentUrl, fetchMediaDerivatives, originalContentUrl, requestConvertedProxy, requestMediaDerivatives } from '@/lib/editing/api/media';
import type { HdrKindLookup } from '@/lib/editing/media/hdr';
import { hasAlpha, isAlphaDecodable } from '@/lib/editing/media/alpha';
import type { MediaProbe } from '@/lib/editing/media/types';

/** The proxy resolver of one project, with the converted-proxy request connected (once per source and profile per session). */
export function createWorkspaceProxyResolver(projectId: string): ProxyUrlResolver {
  const deps: ProxyResolverDeps = {
    fetchDerivatives: (mediaRef) => fetchMediaDerivatives(projectId, mediaRef),
    proxyUrl: (row) => derivativeContentUrl(projectId, row),
    originalUrl: (mediaRef) => originalContentUrl(projectId, mediaRef),
    requestStabilized: (mediaRef) => {
      // Fire and forget: a refused request leaves the unstabilised picture playing; the job mark shows a failure from the stream.
      void requestMediaDerivatives(projectId, { mediaRef, kinds: ['stabilizedProxy'], requestedBy: 'stabilize' }).catch(() => undefined);
    },
    requestConverted: (mediaRef, cameraProfile) => {
      // Fire and forget: a refused request leaves the plain proxy playing with the GL input stage.
      void requestConvertedProxy(projectId, mediaRef, cameraProfile).catch(() => undefined);
    },
  };
  return new ProxyUrlResolver(deps);
}

export interface WorkspaceSessionHooks {
  /** The URL a clip plays: the converted proxy when its profile's conversion is ready, else the plain proxy. */
  proxyUrlFor: (clip: MediaClip) => string | null;
  /** What the PICTURE decodes: the stabilised proxy when the clip is stabilised and it is ready, else `proxyUrlFor`. */
  pictureUrlFor: (clip: MediaClip) => string | null;
  /** The compositor's input stage for a clip (null = none: no profile, or HDR). */
  inputStageFor: (clip: MediaClip) => { profile: string; baked: boolean } | null;
}

/** The media probe of a clip's source, when the workspace knows it. */
export type ProbeLookup = (clip: MediaClip) => MediaProbe | null;

/** The two clip-level hooks the live session needs for the input stage, built from the resolver and the HDR lookup. */
export function buildSessionHooks(resolver: ProxyUrlResolver, hdrKindFor: HdrKindLookup, probeFor: ProbeLookup = () => null): WorkspaceSessionHooks {
  const playsAlphaOriginal = (clip: MediaClip): boolean => {
    const probe = probeFor(clip);
    return !!probe && hasAlpha(probe.pixFmt, probe.alphaModeTag) && isAlphaDecodable(probe.videoCodec);
  };
  const sourceUrl = (clip: MediaClip): string | null => {
    const ref = mediaRefOf(clip.assetRef);
    if (playsAlphaOriginal(clip)) return resolver.originalUrlFor(ref) ?? resolver.urlFor(ref, clip.inputProfile);
    return resolver.urlFor(ref, clip.inputProfile);
  };
  return {
    proxyUrlFor: sourceUrl,
    pictureUrlFor: (clip) => (playsAlphaOriginal(clip) ? sourceUrl(clip) : stabilizedPictureUrl(resolver, clip) ?? sourceUrl(clip)),
    inputStageFor: (clip) => {
      const stage = inputStageOf(clip, resolver, Boolean(hdrKindFor(clip)));
      return stage && (playsAlphaOriginal(clip) || stabilizedPictureUrl(resolver, clip)) ? { ...stage, baked: false } : stage;
    },
  };
}

/** The stabilised proxy's url for a clip with stabilisation on, once it is listed; null otherwise. */
export function stabilizedPictureUrl(resolver: ProxyUrlResolver, clip: MediaClip): string | null {
  return clip.stabilize === true ? resolver.stabilizedUrlFor(mediaRefOf(clip.assetRef)) : null;
}

/** Asks (once per session) for the stabilised proxy of every source a stabilised clip uses. */
export function wantDocumentStabilized(resolver: ProxyUrlResolver, doc: EditTimeline): void {
  resolver.wantStabilized(stabilizedSourcesIn(doc).keys());
}

/** Asks for the converted proxy of every (source, profile) the document uses, skipping HDR sources (the profile is ignored there). */
export function wantDocumentProfiles(resolver: ProxyUrlResolver, doc: EditTimeline, isHdrSource: (mediaRef: string) => boolean): void {
  resolver.wantProfiles(inputProfilesIn(doc).filter((p) => !isHdrSource(p.mediaRef)));
}
