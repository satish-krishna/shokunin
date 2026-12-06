import { provideIcons } from '@ng-icons/core';
import {
  lucideActivity,
  lucideArrowDown,
  lucideArrowUp,
  lucideBoxes,
  lucideCornerUpLeft,
  lucideGitBranch,
  lucideLayers,
  lucideMoon,
  lucidePlay,
  lucidePlus,
  lucideRedo2,
  lucideSettings,
  lucideSun,
  lucideTrash2,
  lucideUndo2,
  lucideWorkflow,
  lucideX,
} from '@ng-icons/lucide';

export const SHOKUNIN_STUDIO_ICONS = {
  lucideActivity,
  lucideArrowDown,
  lucideArrowUp,
  lucideBoxes,
  lucideCornerUpLeft,
  lucideGitBranch,
  lucideLayers,
  lucideMoon,
  lucidePlay,
  lucidePlus,
  lucideRedo2,
  lucideSettings,
  lucideSun,
  lucideTrash2,
  lucideUndo2,
  lucideWorkflow,
  lucideX,
};

export function provideShokuninStudioIcons() {
  return provideIcons(SHOKUNIN_STUDIO_ICONS);
}
