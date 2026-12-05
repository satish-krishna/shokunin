/**
 * Dojo / Host embedding entry point for Shokunin Studio.
 *
 * Mount in Dojo's route table with:
 * ```ts
 * {
 *   path: 'shokunin',
 *   providers: [
 *     provideShokuninStudio({
 *       mode: 'embedded',
 *       basePath: '/shokunin',
 *       backend: new HttpStudioBackend(client, baseUrl),
 *       scopes: hostScopesSignal,
 *     }),
 *     provideIcons(SHOKUNIN_STUDIO_ICONS),
 *   ],
 *   loadChildren: () => import('./shokunin-studio').then((m) => m.SHOKUNIN_STUDIO_ROUTES),
 * }
 * ```
 */
export { SHOKUNIN_STUDIO_ROUTES } from './app/app.routes';
export { SHOKUNIN_STUDIO_ICONS } from './app/app.config';
export {
  ALL_SHOKUNIN_SCOPES,
  SHOKUNIN_HOST_CONTEXT,
  provideShokuninStudio,
  type ShokuninHostCallbacks,
  type ShokuninHostContext,
  type ShokuninStudioConfig,
  type StudioToast,
} from './app/core/host-context';
export { StudioService } from './app/core/studio.service';
export * from './app/core';
