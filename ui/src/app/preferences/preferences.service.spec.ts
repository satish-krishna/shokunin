import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideShokuninStudio } from '../core/host-context';
import { PreferencesService } from './preferences.service';

describe('PreferencesService', () => {
  beforeEach(() => {
    localStorage.clear();
    document.documentElement.classList.remove('dark');
    TestBed.configureTestingModule({});
  });

  it('constructs in an environment with no matchMedia', () => {
    expect(() => TestBed.inject(PreferencesService)).not.toThrow();
  });

  it('defaults to following the system theme', () => {
    const service = TestBed.inject(PreferencesService);
    expect(service.theme()).toBe('system');
    expect(service.compactTables()).toBe(false);
  });

  it('resolves isDark from an explicit choice', () => {
    const service = TestBed.inject(PreferencesService);
    service.setTheme('dark');
    expect(service.isDark()).toBe(true);
    service.setTheme('light');
    expect(service.isDark()).toBe(false);
  });

  it('persists a choice across instances', () => {
    TestBed.inject(PreferencesService).setTheme('dark');
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({});
    expect(TestBed.inject(PreferencesService).theme()).toBe('dark');
  });

  it('falls back to defaults when stored data is corrupt', () => {
    localStorage.setItem('shokunin-studio.preferences', 'not json');
    expect(TestBed.inject(PreferencesService).theme()).toBe('system');
  });

  it('records compact tables preference', () => {
    const service = TestBed.inject(PreferencesService);
    service.setCompactTables(true);
    expect(service.compactTables()).toBe(true);
  });

  it('follows host-supplied isDark signal when provided', () => {
    const hostDark = signal(true);
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({
      providers: [provideShokuninStudio({ mode: 'embedded', isDark: hostDark })],
    });
    const service = TestBed.inject(PreferencesService);
    expect(service.isDark()).toBe(true);
    hostDark.set(false);
    expect(service.isDark()).toBe(false);
  });

  it('syncs with documentElement .dark class in embedded mode when isDark is omitted', () => {
    document.documentElement.classList.add('dark');
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({
      providers: [provideShokuninStudio({ mode: 'embedded' })],
    });
    const service = TestBed.inject(PreferencesService);
    expect(service.isDark()).toBe(true);
    document.documentElement.classList.remove('dark');
  });
});
