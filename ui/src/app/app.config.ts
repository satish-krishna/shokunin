import { ApplicationConfig, provideBrowserGlobalErrorListeners } from '@angular/core';
import { provideRouter } from '@angular/router';
import { provideSpartanHlm } from '@spartan-ng/helm/utils';
import { DemoStudioBackend } from '../demo/demo-studio-backend';
import { DEMO_STUDIO_TEMPLATES } from '../demo/demo-templates';
import { routes } from './app.routes';
import { provideShokuninStudio, readStudioRuntimeConfig } from './core/host-context';
import { SHOKUNIN_STUDIO_ICONS, provideShokuninStudioIcons } from './core/studio-icons';

export { SHOKUNIN_STUDIO_ICONS };

const runtimeConfig = readStudioRuntimeConfig();
const isStandaloneDemo = !(runtimeConfig && typeof runtimeConfig.apiBaseUrl === 'string');
const standaloneDemoFactory = isStandaloneDemo ? () => new DemoStudioBackend() : null;

export const appConfig: ApplicationConfig = {
  providers: [
    provideBrowserGlobalErrorListeners(),
    provideRouter(routes),
    provideSpartanHlm(),
    provideShokuninStudio({
      mode: 'standalone',
      demoBackendFactory: standaloneDemoFactory,
      ...(isStandaloneDemo ? { templates: DEMO_STUDIO_TEMPLATES } : {}),
    }),
    provideShokuninStudioIcons(),
  ],
};
