import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideIcons } from '@ng-icons/core';
import { App } from './app';
import { provideShokuninStudio } from './core/host-context';
import { SHOKUNIN_STUDIO_ICONS } from './core/studio-icons';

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

  it('should render grouped Runtime and Authoring navigation by default', async () => {
    const fixture = TestBed.createComponent(App);
    await fixture.whenStable();
    const compiled = fixture.nativeElement as HTMLElement;

    const groupLabels = Array.from(
      compiled.querySelectorAll('[data-slot="sidebar-group-label"]'),
    ).map((el) => el.textContent?.trim());
    expect(groupLabels).toEqual(['Runtime', 'Authoring']);

    const navLinks = Array.from(compiled.querySelectorAll('nav a')).map((a) =>
      a.textContent?.trim(),
    );
    expect(navLinks).toEqual(['Entities', 'Runs', 'Statecharts', 'Workflows', 'Settings']);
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
