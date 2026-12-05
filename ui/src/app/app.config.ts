import { ApplicationConfig, provideBrowserGlobalErrorListeners } from '@angular/core';
import { provideRouter } from '@angular/router';
import { provideSpartanHlm } from '@spartan-ng/helm/utils';
import { DemoStudioBackend } from '../demo/demo-studio-backend';
import { routes } from './app.routes';
import { provideShokuninStudio, readStudioRuntimeConfig } from './core/host-context';
import { SHOKUNIN_STUDIO_ICONS, provideShokuninStudioIcons } from './core/studio-icons';

export { SHOKUNIN_STUDIO_ICONS };

const runtimeConfig = readStudioRuntimeConfig();
const standaloneDemoFactory =
  runtimeConfig && typeof runtimeConfig.apiBaseUrl === 'string'
    ? null
    : () => new DemoStudioBackend();

export const appConfig: ApplicationConfig = {
  providers: [
    provideBrowserGlobalErrorListeners(),
    provideRouter(routes),
    provideSpartanHlm(),
    provideShokuninStudio({
      mode: 'standalone',
      demoBackendFactory: standaloneDemoFactory,
    }),
    provideShokuninStudioIcons(),
  ],
};
