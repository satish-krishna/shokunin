/**
 * Public API surface for `@satish-krishna/shokunin-studio`.
 *
 * Mount in Dojo's route table with:
 * ```ts
 * {
 *   path: 'shokunin',
 *   providers: [
 *     provideShokuninStudio({
 *       mode: 'embedded',
 *       basePath: '/shokunin',
 *       backend: new HttpStudioBackend(client, 'Dojo Shokunin'),
 *       scopes: hostScopesSignal,
 *     }),
 *     provideIcons(SHOKUNIN_STUDIO_ICONS),
 *   ],
 *   loadChildren: () =>
 *     import('@satish-krishna/shokunin-studio').then((m) => m.SHOKUNIN_STUDIO_ROUTES),
 * }
 * ```
 */
export { SHOKUNIN_STUDIO_CHILD_ROUTES, SHOKUNIN_STUDIO_ROUTES } from './app/app.routes';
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
export { PreferencesService, type Preferences, type ThemeChoice } from './app/preferences/preferences.service';
export { SkStatechartFlow, SkWorkflowFlow } from '@shokunin/ui/flow';
export {
  SkMonacoDiff,
  SkMonacoEditor,
  SkMonacoLoader,
  type MonacoMarkerInput,
  type MonacoSchemaEntry,
} from '@shokunin/ui/monaco';
export * from './app/core';
