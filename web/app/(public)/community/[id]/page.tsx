import { RecipeDetailView } from '@/components/marketplace/RecipeDetailView';
import { openBetaEnabled } from '@/lib/open-beta/config';

export const dynamic = 'force-dynamic';

export default async function CommunityRecipePage({ params }: { params: Promise<{ id: string }> }) {
  const { id } = await params;
  return <RecipeDetailView id={id} openBeta={openBetaEnabled()} />;
}
