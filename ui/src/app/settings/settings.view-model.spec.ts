import { TestBed } from '@angular/core/testing';
import { PreferencesService } from '../preferences/preferences.service';
import { StudioService } from '../core/studio.service';
import { SettingsViewModel } from './settings.view-model';

describe('SettingsViewModel', () => {
  let vm: SettingsViewModel;

  beforeEach(() => {
    localStorage.clear();
    TestBed.configureTestingModule({ providers: [SettingsViewModel] });
    vm = TestBed.inject(SettingsViewModel);
  });

  it('reads the current preferences, host mode, and bare-bones live backend default', () => {
    expect(vm.theme()).toBe('system');
    expect(vm.compactTables()).toBe(false);
    expect(vm.hostMode()).toBe('standalone');
    expect(vm.backendKind()).toBe('live');
    expect(vm.hasDemoBackend()).toBe(false);
  });

  it('writes the theme through to PreferencesService', () => {
    vm.setTheme('dark');
    expect(TestBed.inject(PreferencesService).theme()).toBe('dark');
    expect(vm.theme()).toBe('dark');
  });

  it('writes compact tables through to PreferencesService', () => {
    vm.setCompactTables(true);
    expect(TestBed.inject(PreferencesService).compactTables()).toBe(true);
  });

  it('switches host mode preview through StudioService', () => {
    vm.setHostMode('embedded');
    expect(TestBed.inject(StudioService).hostMode()).toBe('embedded');
    expect(vm.hostMode()).toBe('embedded');
  });
});
