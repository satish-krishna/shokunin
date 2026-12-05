import { Routes } from '@angular/router';

/**
 * Lazy-loaded routes for Shokunin Studio.
 * Mountable directly as the standalone root routes or as a child route tree inside Dojo:
 * `{ path: 'shokunin', loadChildren: () => import('@shokunin/studio').then((m) => m.SHOKUNIN_STUDIO_ROUTES) }`
 */
export const SHOKUNIN_STUDIO_ROUTES: Routes = [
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

export const routes: Routes = SHOKUNIN_STUDIO_ROUTES;
