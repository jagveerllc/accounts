import { formatBytes, formatDate, formatNumber, region } from '@jagveerllc/platform/i18n';
import type { Workspace } from './services/api.types';

/** Consequential actions must identify the team even if the account sees only one matching name. */
export function workspaceLabel(workspace: Pick<Workspace, 'name' | 'kind' | 'slug'>): string {
  return workspace.kind === 'team' ? `${workspace.name} (${workspace.slug})` : workspace.name;
}

/** Formats a USD decimal string from the API ("0.050025") for display ("$0.05"). Small amounts keep more places. */
export function formatUsd(value: string | null | undefined): string {
  const amount = Number(value ?? 0);
  if (!Number.isFinite(amount)) {
    return '$0.00';
  }
  return dollars(amount, amount !== 0 && Math.abs(amount) < 0.01 ? 4 : 2);
}

/** What a usage pool has left: "$4.20", or "No limit" where nothing is sold. */
export function formatAvailable(pool: { unlimited: boolean; availableUsd: string }): string {
  return pool.unlimited ? 'No limit' : formatUsd(pool.availableUsd);
}

/** An amount in a chart. On the axis, `step` is between two lines: "$20" when it is whole, "$0.005" when it is small. */
export function formatChartUsd(value: number, step?: number): string {
  if (!step) return formatUsd(String(value));
  return dollars(value, Number.isInteger(step) ? 0 : Math.max(2, String(step).length - 2));
}

function dollars(amount: number, digits: number): string {
  return amount.toLocaleString(region().locale ?? 'en-US', {
    style: 'currency',
    currency: 'USD',
    minimumFractionDigits: digits,
    maximumFractionDigits: digits,
  });
}

/** "free" -> "Free". */
export function tierLabel(tier: string | null | undefined): string {
  return tier ? tier.charAt(0).toUpperCase() + tier.slice(1) : 'Not included';
}

/** "agent_runs_per_day" -> "Agent runs per day". */
export function keyLabel(key: string): string {
  const words = key.replace(/[_-]+/g, ' ').trim();
  return words.charAt(0).toUpperCase() + words.slice(1);
}

const LIMIT_NAMES: Record<string, string> = {
  concurrent_cloud_runs: 'Runs at once',
  max_run_minutes: 'Longest run',
  monthly_delivery: 'Downloads per month',
  retained_bytes_mb: 'Storage',
  source_interval_hours: 'Sources checked every',
  upload_bytes_mb: 'Largest upload',
};

/** A plan limit as "Storage: 300 MiB" or "Longest run: 10 minutes". A key's last word is its unit, if it has one. */
export function formatLimit(key: string, value: number): string {
  const [, name, unit] = /^(.+?)(?:_(mb|minutes|hours|days))?$/.exec(key)!;
  const label = LIMIT_NAMES[key] ?? keyLabel(name);
  if (unit === 'mb') return `${label}: ${formatBytes(value * 1024 * 1024)}`;
  const units = unit && value === 1 ? unit.slice(0, -1) : unit;
  return `${label}: ${formatNumber(value)}${units ? ` ${units}` : ''}`;
}

/** A usage period `[start, end)`, whose days are UTC, as an inclusive range: "Oct 1 – Oct 31, 2026 (UTC)". */
export function formatPeriod(start: string, end: string): string {
  const day: Intl.DateTimeFormatOptions = { timeZone: 'UTC', month: 'short', day: 'numeric' };
  const last = new Date(new Date(end).getTime() - 1);
  return `${formatDate(start, day)} – ${formatDate(last, { ...day, year: 'numeric' })} (UTC)`;
}

/** Every UTC day of a period as `yyyy-mm-dd`. */
export function utcDays(start: string, end: string): string[] {
  const days: string[] = [];
  const length = 24 * 60 * 60 * 1000;
  for (let day = Date.parse(start.slice(0, 10)); day < Date.parse(end); day += length) {
    days.push(new Date(day).toISOString().slice(0, 10));
  }
  return days;
}
