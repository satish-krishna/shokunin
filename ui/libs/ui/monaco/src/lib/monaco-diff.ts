import {
  Component,
  type ElementRef,
  OnDestroy,
  afterNextRender,
  effect,
  inject,
  input,
  viewChild,
} from '@angular/core';
import type * as Monaco from 'monaco-editor';
import { SkMonacoLoader } from './monaco-loader';

@Component({
  selector: 'sk-monaco-diff',
  template: `<div class="sk-diff-host" #host></div>`,
  styles: `
    :host {
      display: flex;
      flex: 1;
      height: 100%;
      min-height: 0;
      min-width: 0;
      position: relative;
      border-radius: var(--radius);
      border: 1px solid var(--border);
      overflow: hidden;
      background: var(--background);
    }
    .sk-diff-host {
      position: absolute;
      inset: 0;
    }
  `,
})
export class SkMonacoDiff implements OnDestroy {
  readonly original = input<string>('{}');
  readonly modified = input<string>('{}');
  readonly isDark = input<boolean>(true);

  private readonly hostEl = viewChild.required<ElementRef<HTMLDivElement>>('host');
  private readonly monacoLoader = inject(SkMonacoLoader);

  private monacoApi: typeof Monaco | null = null;
  private diffEditor: Monaco.editor.IStandaloneDiffEditor | null = null;
  private origModel: Monaco.editor.ITextModel | null = null;
  private modModel: Monaco.editor.ITextModel | null = null;
  private destroyed = false;

  constructor() {
    afterNextRender(() => {
      void this.mountDiff();
    });

    effect(() => {
      const o = this.original();
      const m = this.modified();
      if (this.origModel && this.origModel.getValue() !== o) this.origModel.setValue(o);
      if (this.modModel && this.modModel.getValue() !== m) this.modModel.setValue(m);
    });

    effect(() => {
      const theme = this.isDark() ? 'vs-dark' : 'vs';
      this.monacoApi?.editor.setTheme(theme);
    });
  }

  private async mountDiff(): Promise<void> {
    try {
      const monaco = await this.monacoLoader.load();
      if (this.destroyed) return;
      this.monacoApi = monaco;
      this.origModel = monaco.editor.createModel(this.original(), 'json');
      this.modModel = monaco.editor.createModel(this.modified(), 'json');
      this.diffEditor = monaco.editor.createDiffEditor(this.hostEl().nativeElement, {
        theme: this.isDark() ? 'vs-dark' : 'vs',
        readOnly: true,
        automaticLayout: true,
        renderSideBySide: true,
        minimap: { enabled: false },
        fontSize: 12,
        scrollBeyondLastLine: false,
      });
      this.diffEditor.setModel({ original: this.origModel, modified: this.modModel });
    } catch {
      // Non-browser test environments skip diff mount cleanly.
    }
  }

  ngOnDestroy(): void {
    this.destroyed = true;
    this.diffEditor?.dispose();
    this.origModel?.dispose();
    this.modModel?.dispose();
  }
}
