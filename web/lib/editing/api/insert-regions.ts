'use client';

import useSWR from 'swr';
import { ApiError, fetcher } from '@/lib/api/client';

export type InsertRegionCorner = { x: number; y: number };

export type InsertRegionQuadKeyframe = { frame: number; corners: InsertRegionCorner[] };

export type InsertRegion = {
  id: string;
  sourceInSec: number;
  sourceOutSec: number;
  fps: number;
  quadKeyframes: InsertRegionQuadKeyframe[];
  plateColor: string | null;
};

export type InsertRegionsResponse = {
  regions: InsertRegion[];
  analysed: boolean;
  reason: string | null;
};

export const insertRegionsKey = (projectId: string, mediaRef: string): string =>
  `/api/v1/projects/${encodeURIComponent(projectId)}/media/${encodeURIComponent(mediaRef)}/insert-regions`;

export const fetchInsertRegions = (key: string): Promise<InsertRegionsResponse> => fetcher<InsertRegionsResponse>(key);

export function useInsertRegions(projectId: string | null, mediaRef: string | null) {
  return useSWR<InsertRegionsResponse>(
    projectId && mediaRef ? insertRegionsKey(projectId, mediaRef) : null,
    fetchInsertRegions,
    { revalidateOnFocus: false },
  );
}

export function isMissingMedia(error: unknown): boolean {
  return error instanceof ApiError && error.status === 404;
}

export function quadAtPlayhead(region: InsertRegion, sourceFrame: number): InsertRegionQuadKeyframe | null {
  const keys = region.quadKeyframes;
  if (keys.length === 0) return null;
  let best = keys[0];
  let bestDistance = Math.abs(best.frame - sourceFrame);
  for (const key of keys.slice(1)) {
    const distance = Math.abs(key.frame - sourceFrame);
    if (distance < bestDistance) {
      best = key;
      bestDistance = distance;
    }
  }
  return best;
}
