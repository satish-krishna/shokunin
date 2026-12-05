import { provideIcons } from '@ng-icons/core';
import {
  lucideActivity,
  lucideBoxes,
  lucideGitBranch,
  lucideLayers,
  lucideMoon,
  lucidePlay,
  lucidePlus,
  lucideSettings,
  lucideSun,
  lucideTrash2,
  lucideWorkflow,
  lucideX,
} from '@ng-icons/lucide';

export const SHOKUNIN_STUDIO_ICONS = {
  lucideActivity,
  lucideBoxes,
  lucideGitBranch,
  lucideLayers,
  lucideMoon,
  lucidePlay,
  lucidePlus,
  lucideSettings,
  lucideSun,
  lucideTrash2,
  lucideWorkflow,
  lucideX,
};

export function provideShokuninStudioIcons() {
  return provideIcons(SHOKUNIN_STUDIO_ICONS);
}
