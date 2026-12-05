import { Injectable } from '@angular/core';
import type * as Monaco from 'monaco-editor';

type MonacoApi = typeof Monaco;

export interface MonacoSchemaEntry {
  uri: string;
  fileMatch: string[];
  schema: Record<string, unknown>;
}

export interface MonacoMarkerInput {
  severity: 'error' | 'warning';
  code: string;
  message: string;
  startLine: number;
  startColumn: number;
  endLine: number;
  endColumn: number;
}

@Injectable({ providedIn: 'root' })
export class SkMonacoLoader {
  private loadPromise: Promise<MonacoApi> | null = null;
  private api: MonacoApi | null = null;

  async load(): Promise<MonacoApi> {
    if (this.api) return this.api;
    if (!this.loadPromise) {
      this.loadPromise = this.initMonaco();
    }
    this.api = await this.loadPromise;
    return this.api;
  }

  private async initMonaco(): Promise<MonacoApi> {
    const g = globalThis as unknown as {
      MonacoEnvironment?: { getWorker?: (moduleId: string, label: string) => Worker };
    };
    if (!g.MonacoEnvironment && typeof Worker !== 'undefined') {
      g.MonacoEnvironment = {
        getWorker: (_moduleId: string, label: string) => {
          if (label === 'json') {
            return new Worker(new URL('./json.worker.js', import.meta.url), {
              type: 'module',
            });
          }
          return new Worker(new URL('./editor.worker.js', import.meta.url), {
            type: 'module',
          });
        },
      };
    }
    return import('monaco-editor');
  }

  async configureSchemas(schemas: readonly MonacoSchemaEntry[]): Promise<void> {
    if (typeof Worker === 'undefined' || typeof navigator === 'undefined' || navigator.userAgent.includes('jsdom')) {
      return;
    }
    try {
      const monaco = await this.load();
      monaco.json.jsonDefaults.setDiagnosticsOptions({
        validate: true,
        allowComments: false,
        schemaValidation: 'warning',
        schemas: schemas.map((s) => ({
          uri: s.uri,
          fileMatch: s.fileMatch,
          schema: s.schema,
        })),
      });
    } catch {
      // Non-browser environments skip worker init cleanly.
    }
  }
}
