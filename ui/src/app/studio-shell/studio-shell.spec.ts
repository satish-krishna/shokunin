import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideIcons } from '@ng-icons/core';
import { SHOKUNIN_STUDIO_ICONS } from '../app.config';
import { provideShokuninStudio } from '../core/host-context';
import { StudioService } from '../core/studio.service';
import { StudioShell } from './studio-shell';

describe('StudioShell (Dojo embedded shell)', () => {
  it('renders relative module links in default Runtime-first order', async () => {
    await TestBed.configureTestingModule({
      imports: [StudioShell],
      providers: [
        provideRouter([]),
        provideIcons(SHOKUNIN_STUDIO_ICONS),
        provideShokuninStudio({ mode: 'embedded', basePath: '/shokunin' }),
      ],
    }).compileComponents();

    const fixture = TestBed.createComponent(StudioShell);
    await fixture.whenStable();

    const links = Array.from(
      fixture.nativeElement.querySelectorAll('a') as NodeListOf<HTMLAnchorElement>,
    ).map((a) => a.getAttribute('href'));
    expect(links).toEqual(['/entities', '/runs', '/statecharts', '/workflows', '/settings']);
  });

  it('honors custom navigation order supplied by Dojo host', async () => {
    await TestBed.configureTestingModule({
      imports: [StudioShell],
      providers: [
        provideRouter([]),
        provideIcons(SHOKUNIN_STUDIO_ICONS),
        provideShokuninStudio({
          mode: 'embedded',
          basePath: '/shokunin',
          navigation: [
            { id: 'design', label: 'Design', items: ['workflows', 'statecharts'] },
            { id: 'ops', label: 'Ops', items: ['entities', 'runs'] },
          ],
        }),
      ],
    }).compileComponents();

    const fixture = TestBed.createComponent(StudioShell);
    await fixture.whenStable();

    const links = Array.from(
      fixture.nativeElement.querySelectorAll('a') as NodeListOf<HTMLAnchorElement>,
    ).map((a) => a.getAttribute('href'));
    expect(links).toEqual(['/workflows', '/statecharts', '/entities', '/runs']);
  });

  it('delegates toast display to host when host.notify is provided', async () => {
    const received: string[] = [];
    await TestBed.configureTestingModule({
      imports: [StudioShell],
      providers: [
        provideRouter([]),
        provideIcons(SHOKUNIN_STUDIO_ICONS),
        provideShokuninStudio({
          mode: 'embedded',
          basePath: '/shokunin',
          host: { notify: (toast) => received.push(toast.title) },
        }),
      ],
    }).compileComponents();

    const fixture = TestBed.createComponent(StudioShell);
    const studio = TestBed.inject(StudioService);
    studio.notify('success', 'Published v2');
    await fixture.whenStable();

    expect(received).toContain('Published v2');
    expect(fixture.nativeElement.querySelector('.studio-shell__toasts')).toBeNull();
  });
});
