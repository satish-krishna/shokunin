import { Injectable, computed, inject } from '@angular/core';
import { StudioService } from '../core/studio.service';

@Injectable()
export class StudioShellViewModel {
  private readonly studio = inject(StudioService);

  readonly backendLabel = computed(() => this.studio.backend().label);
  readonly backendMode = computed(() => this.studio.backend().mode);
  readonly showLocalToasts = computed(() => !this.studio.hostCallbacks?.notify);
  readonly toasts = computed(() => this.studio.toasts());

  dismissToast(id: string): void {
    this.studio.dismissToast(id);
  }
}
