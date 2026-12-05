import { Routes } from '@angular/router';

/**
 * Leaf routes for the five Shokunin Studio screens without an enclosing shell.
 * Used directly by the standalone app shell and exported for hosts that render their own navigation.
 */
export const SHOKUNIN_STUDIO_CHILD_ROUTES: Routes = [
  { path: '', pathMatch: 'full', redirectTo: 'statecharts' },
  {
    path: 'statecharts',
    loadComponent: () => import('./statecharts/statecharts').then((m) => m.Statecharts),
  },
  {
    path: 'workflows',
    loadComponent: () => import('./workflows/workflows').then((m) => m.Workflows),
  },
  {
    path: 'entities',
    loadComponent: () => import('./entities/entities').then((m) => m.Entities),
  },
  {
    path: 'runs',
    loadComponent: () => import('./runs/runs').then((m) => m.Runs),
  },
  {
    path: 'settings',
    loadComponent: () => import('./settings/settings').then((m) => m.Settings),
  },
];

/**
 * Self-contained route tree for embedding Shokunin Studio inside Dojo or another Angular host.
 * Wraps the five Studio screens in `StudioShell` (relative sub-navigation, backend badge, and toasts).
 */
export const SHOKUNIN_STUDIO_ROUTES: Routes = [
  {
    path: '',
    loadComponent: () => import('./studio-shell/studio-shell').then((m) => m.StudioShell),
    children: SHOKUNIN_STUDIO_CHILD_ROUTES,
  },
];

export const routes: Routes = SHOKUNIN_STUDIO_CHILD_ROUTES;
