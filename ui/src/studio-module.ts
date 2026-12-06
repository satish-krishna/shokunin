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
export { SHOKUNIN_STUDIO_ICONS, provideShokuninStudioIcons } from './app/core/studio-icons';
export {
  ALL_SHOKUNIN_SCOPES,
  DEFAULT_STUDIO_NAVIGATION,
  SHOKUNIN_HOST_CONTEXT,
  STUDIO_NAV_CATALOG,
  provideShokuninStudio,
  readStudioRuntimeConfig,
  resolveStudioNavGroups,
  type ResolvedStudioNavGroup,
  type ShokuninHostCallbacks,
  type ShokuninHostContext,
  type ShokuninStudioConfig,
  type ShokuninStudioRuntimeConfig,
  type StudioNavGroup,
  type StudioNavItem,
  type StudioNavItemId,
  type StudioToast,
} from './app/core/host-context';
export { StudioService } from './app/core/studio.service';
export { PreferencesService, type Preferences, type ThemeChoice } from './app/preferences/preferences.service';
export {
  SkStatechartFlow,
  SkWorkflowFlow,
  type StatechartEdgeReassignEvent,
  type StatechartEdgeRef,
  type WorkflowAddChildEvent,
  type WorkflowEdgeReassignEvent,
  type WorkflowEdgeRef,
} from '@shokunin/ui/flow';
export {
  SkMonacoDiff,
  SkMonacoEditor,
  SkMonacoLoader,
  type MonacoMarkerInput,
  type MonacoSchemaEntry,
} from '@shokunin/ui/monaco';
export * from './app/core';
