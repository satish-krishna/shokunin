import { ChangeDetectionStrategy, Component, forwardRef, input } from '@angular/core';
import { BrnAvatar } from '@spartan-ng/brain/avatar';
import { classes } from '@spartan-ng/helm/utils';

const avatarBase =
  'size-8 data-[size=lg]:size-10 data-[size=sm]:size-6 group/avatar after:border-border relative flex shrink-0 select-none after:absolute after:inset-0 after:border after:mix-blend-darken dark:after:mix-blend-lighten';

const avatarVariants = {
  default: 'rounded-full after:rounded-full',
  'filled-square': 'rounded-lg bg-primary after:hidden',
} as const;

@Component({
  selector: 'hlm-avatar',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [{ provide: BrnAvatar, useExisting: forwardRef(() => HlmAvatar) }],
  host: {
    'data-slot': 'avatar',
    '[attr.data-size]': 'size()',
  },
  template: `
    <ng-content select="[hlmAvatarImage],[brnAvatarImage]" />
    <ng-content select="[hlmAvatarFallback],[brnAvatarFallback]" />
    <ng-content />
  `,
})
export class HlmAvatar extends BrnAvatar {
  public readonly size = input<'default' | 'sm' | 'lg'>('default');

  /** 'filled-square' is the whole look: a rounded square filled with the primary color, with the border overlay hidden. 'default' is the round avatar with a border. */
  public readonly variant = input<'default' | 'filled-square'>('default');

  constructor() {
    super();
    classes(() => [avatarBase, avatarVariants[this.variant()]]);
  }
}
