import {
  Component,
  effect,
  ElementRef,
  input,
  OnDestroy,
  output,
  signal,
  viewChild,
  inject,
} from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { MarketplaceApi } from '@/core/services/marketplace-api';
import { LoadingComponent } from '@/shared/loading';

interface StripeAppearance {
  variables: Record<string, string>;
}
interface StripePart extends HTMLElement {
  /** Only the setup form can be left. */
  setOnExit?(left: () => void): void;
  /** Only the banner says how much it has to say. */
  setOnNotificationsChange?(changed: (notifications: { total: number }) => void): void;
}
interface StripeSession {
  create(name: string): StripePart;
  update(options: { appearance: StripeAppearance }): void;
  logout(): Promise<void>;
}
interface StripeConnect {
  init(options: {
    publishableKey: string;
    appearance: StripeAppearance;
    fetchClientSecret(): Promise<string>;
  }): StripeSession;
}

/** The parts of a creator's Stripe account that this page can show. */
export type StripePartName =
  'notification-banner' | 'account-onboarding' | 'account-management' | 'payouts' | 'documents';

async function loadConnect(): Promise<StripeConnect> {
  const win = window as Window & { StripeConnect?: StripeConnect };
  if (!win.StripeConnect) {
    await new Promise<void>((resolve, reject) => {
      const script = document.createElement('script');
      script.src = 'https://connect-js.stripe.com/v1.0/connect.js';
      script.onload = () => resolve();
      script.onerror = () => reject(new Error('Unable to load Stripe Connect.'));
      document.head.append(script);
    });
  }
  if (!win.StripeConnect) throw new Error('Stripe Connect unavailable.');
  return win.StripeConnect;
}

/** Stripe's views are frames that don't see this page's styles, so they are told the colors of the theme in use. */
function stripeAppearance(host: HTMLElement): StripeAppearance {
  const probe = host.ownerDocument.createElement('span');
  host.after(probe);
  const style = (classes: string) => {
    probe.className = classes;
    const { color, backgroundColor } = getComputedStyle(probe);
    return { color, backgroundColor };
  };
  const primary = style('btn btn-primary');
  const text = style('text-fg').color;
  const accent = style('text-accent-fg').color;
  const line = style('text-line-strong').color;
  const raised = style('bg-surface-2').backgroundColor;
  const neutral = style('bg-surface-3').backgroundColor;
  const appearance = {
    variables: {
      fontFamily: 'system-ui, sans-serif',
      borderRadius: '8px',
      colorBackground: style('bg-surface').backgroundColor,
      colorText: text,
      colorSecondaryText: style('text-fg-2').color,
      colorBorder: line,
      colorDanger: style('text-danger-fg').color,
      colorPrimary: accent,
      actionPrimaryColorText: accent,
      actionSecondaryColorText: text,
      buttonPrimaryColorBackground: primary.backgroundColor,
      buttonPrimaryColorBorder: primary.backgroundColor,
      buttonPrimaryColorText: primary.color,
      buttonSecondaryColorBackground: raised,
      buttonSecondaryColorBorder: line,
      buttonSecondaryColorText: text,
      offsetBackgroundColor: raised,
      formBackgroundColor: raised,
      formHighlightColorBorder: accent,
      formAccentColor: accent,
      formPlaceholderTextColor: style('text-fg-3').color,
      badgeNeutralColorBackground: neutral,
      badgeNeutralColorBorder: line,
      badgeNeutralColorText: text,
    },
  };
  probe.remove();
  return appearance;
}

/**
 * Stripe's own views of a creator's account. They stay signed in to Stripe while the page shows one after the other,
 * and are signed out when it goes.
 */
@Component({
  selector: 'app-stripe-view',
  imports: [LoadingComponent],
  // On a phone the card has the whole width: Stripe's views are never narrower than 320 px.
  host: {
    class:
      'card mt-4 block max-sm:-mx-4 max-sm:rounded-none max-sm:border-x-0 max-sm:overflow-x-clip max-sm:px-[clamp(0px,calc((100vw-320px)/2),1.25rem)]',
    '[hidden]': '!parts().length',
  },
  template: `
    @if (loading()) {
      <app-loading />
    }
    <div #views class="flex flex-col gap-6"></div>
  `,
})
export class StripeView implements OnDestroy {
  private readonly api = inject(MarketplaceApi);
  private readonly views = viewChild.required<ElementRef<HTMLElement>>('views');
  readonly publishableKey = input.required<string>();
  readonly parts = input.required<readonly StripePartName[]>();
  /** The person closed the setup form, finished or not. */
  readonly left = output<void>();
  readonly failed = output<unknown>();
  protected readonly loading = signal(false);
  private session?: StripeSession;
  private theme?: MutationObserver;
  private destroyed = false;

  constructor() {
    effect(() => void this.show(this.parts()));
  }

  private async show(names: readonly StripePartName[]): Promise<void> {
    const views = this.views().nativeElement;
    views.replaceChildren();
    this.loading.set(!!names.length);
    if (!names.length) return;
    try {
      const stripe = await loadConnect();
      if (this.destroyed || names !== this.parts()) return;
      this.session ??= this.open(stripe, views);
      const session = this.session;
      const parts = names.map((name) => session.create(name));
      for (const part of parts) {
        part.setOnExit?.(() => this.left.emit());
        part.setOnNotificationsChange?.(({ total }) => (part.hidden = !total));
      }
      views.replaceChildren(...parts);
      this.loading.set(false);
    } catch (error) {
      this.fail(error);
    }
  }

  private open(stripe: StripeConnect, views: HTMLElement): StripeSession {
    const session = stripe.init({
      publishableKey: this.publishableKey(),
      appearance: stripeAppearance(views),
      fetchClientSecret: async () => {
        try {
          return (await firstValueFrom(this.api.accountSession())).clientSecret;
        } catch (error) {
          this.fail(error);
          throw error;
        }
      },
    });
    this.theme = new MutationObserver(() =>
      session.update({ appearance: stripeAppearance(views) })
    );
    this.theme.observe(views.ownerDocument.documentElement, { attributeFilter: ['data-theme'] });
    return session;
  }

  private fail(error: unknown): void {
    if (this.destroyed) return;
    this.close();
    this.failed.emit(error);
  }

  private close(): void {
    this.theme?.disconnect();
    if (!this.destroyed) {
      this.loading.set(false);
      this.views().nativeElement.replaceChildren();
    }
    void this.session?.logout().catch(() => {});
    this.session = undefined;
  }

  ngOnDestroy(): void {
    this.destroyed = true;
    this.close();
  }
}
