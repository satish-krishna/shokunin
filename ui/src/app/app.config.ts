import { ApplicationConfig, provideBrowserGlobalErrorListeners } from '@angular/core';
import { provideRouter } from '@angular/router';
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
import { provideSpartanHlm } from '@spartan-ng/helm/utils';
import { routes } from './app.routes';
import { provideShokuninStudio } from './core/host-context';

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

export const appConfig: ApplicationConfig = {
  providers: [
    provideBrowserGlobalErrorListeners(),
    provideRouter(routes),
    provideSpartanHlm(),
    provideShokuninStudio({ mode: 'standalone' }),
    provideIcons(SHOKUNIN_STUDIO_ICONS),
  ],
};
