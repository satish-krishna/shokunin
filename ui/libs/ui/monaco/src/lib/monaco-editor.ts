import {
  Component,
  type ElementRef,
  OnDestroy,
  afterNextRender,
  effect,
  inject,
  input,
  output,
  signal,
  viewChild,
} from '@angular/core';
import type * as Monaco from 'monaco-editor';
import { SkMonacoLoader, type MonacoMarkerInput } from './monaco-loader';

@Component({
  selector: 'sk-monaco-editor',
  template: `
    <div class="sk-monaco-wrap">
      <div class="sk-monaco-host" #host></div>
      @if (fallbackMode()) {
        <textarea
          class="sk-monaco-fallback"
          aria-label="Raw JSON editor"
          [value]="value()"
          [readOnly]="readOnly()"
          (input)="onFallbackInput($event)"
        ></textarea>
      }
    </div>
  `,
  styles: `
    :host {
      display: flex;
      flex-direction: column;
      flex: 1;
      height: 100%;
      min-height: 0;
      min-width: 0;
    }
    .sk-monaco-wrap {
      position: relative;
      flex: 1;
      height: 100%;
      min-height: 0;
      width: 100%;
      overflow: hidden;
      border-radius: var(--radius);
      border: 1px solid var(--border);
      background: var(--background);
    }
    .sk-monaco-host {
      position: absolute;
      inset: 0;
    }
    .sk-monaco-fallback {
      position: absolute;
      inset: 0;
      width: 100%;
      height: 100%;
      padding: calc(var(--spacing) * 3);
      border: 0;
      resize: none;
      background: var(--background);
      color: var(--foreground);
      font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace;
      font-size: 0.75rem;
      line-height: 1.5;
    }
  `,
})
export class SkMonacoEditor implements OnDestroy {
  readonly value = input<string>('{}');
  readonly modelUri = input<string>('inmemory://shokunin/definition.json');
  readonly diagnostics = input<readonly MonacoMarkerInput[]>([]);
  readonly isDark = input<boolean>(true);
  readonly readOnly = input<boolean>(false);

  readonly valueChange = output<string>();
  readonly cursorChange = output<{ line: number; col: number }>();

  protected readonly fallbackMode = signal(false);

  private readonly hostEl = viewChild.required<ElementRef<HTMLDivElement>>('host');
  private readonly monacoLoader = inject(SkMonacoLoader);

  private monacoApi: typeof Monaco | null = null;
  private editor: Monaco.editor.IStandaloneCodeEditor | null = null;
  private model: Monaco.editor.ITextModel | null = null;
  private suppressChange = false;
  private destroyed = false;

  constructor() {
    afterNextRender(() => {
      void this.mountEditor();
    });

    effect(() => {
      const nextVal = this.value();
      if (!this.model) return;
      if (this.model.getValue() !== nextVal) {
        this.suppressChange = true;
        const pos = this.editor?.getPosition();
        this.model.setValue(nextVal);
        if (pos) this.editor?.setPosition(pos);
        this.suppressChange = false;
      }
    });

    effect(() => {
      const theme = this.isDark() ? 'vs-dark' : 'vs';
      this.monacoApi?.editor.setTheme(theme);
    });

    effect(() => {
      this.applyMarkers(this.diagnostics());
    });
  }

  private async mountEditor(): Promise<void> {
    try {
      const monaco = await this.monacoLoader.load();
      if (this.destroyed) return;
      this.monacoApi = monaco;

      const uri = monaco.Uri.parse(`${this.modelUri()}?t=${Date.now()}`);
      this.model = monaco.editor.createModel(this.value(), 'json', uri);
      this.editor = monaco.editor.create(this.hostEl().nativeElement, {
        model: this.model,
        theme: this.isDark() ? 'vs-dark' : 'vs',
        readOnly: this.readOnly(),
        automaticLayout: true,
        minimap: { enabled: false },
        fontSize: 12,
        lineHeight: 20,
        tabSize: 2,
        scrollBeyondLastLine: false,
        wordWrap: 'off',
        formatOnPaste: true,
      });

      this.editor.onDidChangeModelContent(() => {
        if (this.suppressChange || !this.model) return;
        this.valueChange.emit(this.model.getValue());
      });

      this.editor.onDidChangeCursorPosition((ev) => {
        this.cursorChange.emit({ line: ev.position.lineNumber, col: ev.position.column });
      });

      this.applyMarkers(this.diagnostics());
    } catch {
      this.fallbackMode.set(true);
    }
  }

  private applyMarkers(diags: readonly MonacoMarkerInput[]): void {
    if (!this.monacoApi || !this.model) return;
    const markers: Monaco.editor.IMarkerData[] = diags.map((d) => ({
      severity:
        d.severity === 'error'
          ? this.monacoApi!.MarkerSeverity.Error
          : this.monacoApi!.MarkerSeverity.Warning,
      code: d.code,
      source: 'Shokunin',
      message: `[${d.code}] ${d.message}`,
      startLineNumber: d.startLine,
      startColumn: d.startColumn,
      endLineNumber: d.endLine,
      endColumn: d.endColumn,
    }));
    this.monacoApi.editor.setModelMarkers(this.model, 'shokunin-validator', markers);
  }

  formatDocument(): void {
    const raw = this.model ? this.model.getValue() : this.value();
    try {
      const formatted = JSON.stringify(JSON.parse(raw), null, 2);
      this.model?.setValue(formatted);
      this.valueChange.emit(formatted);
    } catch {
      // Preserve invalid JSON while editing
    }
  }

  protected onFallbackInput(ev: Event): void {
    const val = (ev.target as HTMLTextAreaElement).value;
    this.valueChange.emit(val);
  }

  ngOnDestroy(): void {
    this.destroyed = true;
    this.editor?.dispose();
    this.model?.dispose();
  }
}
