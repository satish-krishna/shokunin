import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideIcons } from '@ng-icons/core';
import { App } from './app';
import { SHOKUNIN_STUDIO_ICONS } from './app.config';
import { provideShokuninStudio } from './core/host-context';

describe('App', () => {
  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [App],
      providers: [provideRouter([]), provideIcons(SHOKUNIN_STUDIO_ICONS)],
    }).compileComponents();
  });

  it('should create Shokunin Studio standalone shell', () => {
    const fixture = TestBed.createComponent(App);
    expect(fixture.componentInstance).toBeTruthy();
  });

  it('should render the standalone shell navigation', async () => {
    const fixture = TestBed.createComponent(App);
    await fixture.whenStable();
    const compiled = fixture.nativeElement as HTMLElement;
    expect(compiled.querySelector('nav')).toBeTruthy();
    expect(compiled.textContent).toContain('Shokunin');
    expect(compiled.textContent).toContain('Statecharts');
    expect(compiled.textContent).toContain('Workflows');
    expect(compiled.textContent).toContain('Entities');
    expect(compiled.textContent).toContain('Runs');
  });

  it('should render the compact module strip when embedded inside Dojo', async () => {
    TestBed.resetTestingModule();
    await TestBed.configureTestingModule({
      imports: [App],
      providers: [
        provideRouter([]),
        provideIcons(SHOKUNIN_STUDIO_ICONS),
        provideShokuninStudio({ mode: 'embedded', basePath: '/dojo/shokunin' }),
      ],
    }).compileComponents();

    const fixture = TestBed.createComponent(App);
    await fixture.whenStable();
    const compiled = fixture.nativeElement as HTMLElement;
    expect(compiled.querySelector('.app__embedded')).toBeTruthy();
    expect(compiled.querySelector('hlm-sidebar')).toBeNull();
  });
});
