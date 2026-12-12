'use client';

import { memo } from 'react';
import { IconTimeline } from '@tabler/icons-react';
import { stepRoleLabel } from '@/lib/utils/agent-roles';
import { RESOLVE_RUN_TIMELINE_STEP_TYPE } from '@/lib/types/workflow';
import { useT } from '@/i18n';
import { StepNodeShell, type BaseStepNodeData } from './StepNodeShell';

/** One read-only card for a step the server converted from a saved compile step. */
export const ResolveRunTimelineNode = memo(({ data }: { data: BaseStepNodeData }) => {
  const tn = useT('workflows.node');
  return (
    <StepNodeShell
      data={data}
      accentHex="#4c6ef5"
      color="indigo"
      icon={<IconTimeline size={13} />}
      kind={tn('resolveRunTimeline.kind')}
      role={stepRoleLabel(RESOLVE_RUN_TIMELINE_STEP_TYPE)}
      labelPlaceholder={tn('resolveRunTimeline.namePlaceholder')}
      warning={tn('resolveRunTimeline.warning')}
    />
  );
});

ResolveRunTimelineNode.displayName = 'ResolveRunTimelineNode';
