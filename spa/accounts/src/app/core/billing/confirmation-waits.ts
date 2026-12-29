/**
 * After a payment, a page asks again until Stripe has confirmed it: usually within seconds, sometimes only after
 * minutes, so it looks less and less often, for five minutes.
 */
export const CONFIRMATION_WAITS_MS = [2, 2, 2, 2, 2, 5, 5, 10, 10, 20, 30, 30, 60, 60, 60].map(
  (seconds) => seconds * 1000
);
