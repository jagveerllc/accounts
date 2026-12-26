import { Component, input } from '@angular/core';
import { injectWayBack } from '@/core/navigation/way-back';
import { IconComponent } from '@/shared/icon';

/** "Back to <Product>" for someone whom an app sent here. The page frame has it on every page. */
@Component({
  selector: 'app-back-to-product',
  imports: [IconComponent],
  host: { class: 'contents' },
  template: `
    @if (target(); as t) {
      <a
        [href]="t.url"
        referrerpolicy="no-referrer"
        class="btn"
        [class]="primary() ? 'btn-primary' : 'btn-ghost btn-sm'"
        [attr.data-testid]="primary() ? 'return-to-product' : 'back-to-product'"
      >
        <svg appIcon="back" />
        Back to {{ t.productName }}
      </a>
    }
  `,
})
export class BackToProductComponent {
  /** The main action of a page that has done what the person came for. */
  readonly primary = input(false);
  readonly target = injectWayBack();
}
