'use client';

import { memo } from 'react';
import { IconArchive } from '@tabler/icons-react';
import { stepRoleLabel } from '@/lib/utils/agent-roles';
import { RETIRED_COMPILE_STEP_TYPE } from '@/lib/types/workflow';
import { useT } from '@/i18n';
import { StepNodeShell, type BaseStepNodeData } from './StepNodeShell';

/** One read-only card for a stored step whose type is retired. */
export const RetiredStepNode = memo(({ data }: { data: BaseStepNodeData }) => {
  const tn = useT('workflows.node');
  return (
    <StepNodeShell
      data={data}
      accentHex="#868e96"
      color="gray"
      icon={<IconArchive size={13} />}
      kind={tn('retired.kind')}
      role={stepRoleLabel(RETIRED_COMPILE_STEP_TYPE)}
      labelPlaceholder={tn('retired.namePlaceholder')}
      warning={tn('retired.warning')}
    />
  );
});

RetiredStepNode.displayName = 'RetiredStepNode';
