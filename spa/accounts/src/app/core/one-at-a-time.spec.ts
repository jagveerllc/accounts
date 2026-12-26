import { OneAtATime } from './one-at-a-time';

it('ignores a second run while the first is in flight', async () => {
  const requests = new OneAtATime();
  let finish!: () => void;
  const first = requests.run(() => new Promise<void>((resolve) => (finish = resolve)));
  const second = vi.fn(() => Promise.resolve());
  expect(await requests.run(second)).toBe(false);
  expect(second).not.toHaveBeenCalled();
  expect(requests.busy()).toBe(true);
  finish();
  expect(await first).toBe(true);
  expect(requests.busy()).toBe(false);
});

it('turns a failure into the message and clears it for the next run', async () => {
  const requests = new OneAtATime((error) => `Not saved: ${(error as Error).message}`);
  expect(await requests.run(() => Promise.reject(new Error('offline')))).toBe(false);
  expect(requests.message()).toBe('Not saved: offline');
  expect(requests.busy()).toBe(false);
  await requests.run(async () => expect(requests.message()).toBe(''));
  expect(requests.message()).toBe('');
});
