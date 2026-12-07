import { CommunityGallery } from '@/components/marketplace/CommunityGallery';
import { openBetaEnabled } from '@/lib/open-beta/config';

export const dynamic = 'force-dynamic';

export default function CommunityPage() {
  return <CommunityGallery openBeta={openBetaEnabled()} />;
}
