import { HttpErrorResponse } from '@angular/common/http';
import { Confirmation } from './confirmation';

describe('Confirmation', () => {
  it('closes once the action is done, and does nothing without a question', async () => {
    const removal = new Confirmation<string>();
    const removed: string[] = [];
    const remove = async (name: string) => void removed.push(name);
    await removal.confirm(remove);
    removal.ask('Ada');
    await removal.confirm(remove);
    expect(removed).toEqual(['Ada']);
    expect(removal.target()).toBeNull();
  });

  it('stays open with the reason when the action fails, and forgets it for the next question', async () => {
    const removal = new Confirmation<string>();
    removal.ask('Ada');
    await removal.confirm(() =>
      Promise.reject(
        new HttpErrorResponse({ status: 409, error: { detail: 'The last Owner stays.' } })
      )
    );
    expect(removal.target()).toBe('Ada');
    expect(removal.error()).toBe('The last Owner stays.');
    removal.cancel();
    removal.ask('Bob');
    expect(removal.error()).toBe('');
  });

  it('can’t be cancelled or changed while the action runs', async () => {
    const removal = new Confirmation<string>();
    let finish = () => {};
    removal.ask('Ada');
    const running = removal.confirm(() => new Promise<void>((resolve) => (finish = resolve)));
    removal.cancel();
    removal.ask('Bob');
    expect(removal.target()).toBe('Ada');
    finish();
    await running;
    expect(removal.target()).toBeNull();
  });
});
