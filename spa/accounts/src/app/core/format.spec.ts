import {
  formatChartUsd,
  formatLimit,
  formatPeriod,
  formatUsd,
  keyLabel,
  tierLabel,
  utcDays,
} from './format';

describe('format', () => {
  it('formats USD strings from the API', () => {
    expect(formatUsd('1.000000')).toBe('$1.00');
    expect(formatUsd('0.001600')).toBe('$0.0016');
    expect(formatUsd('0')).toBe('$0.00');
  });

  it("writes a chart's axis with as many decimals as its step needs", () => {
    expect(formatChartUsd(1.25)).toBe('$1.25');
    expect(formatChartUsd(40, 20)).toBe('$40');
    expect(formatChartUsd(0.75, 0.25)).toBe('$0.75');
    expect(formatChartUsd(1.5, 0.5)).toBe('$1.50');
    expect(formatChartUsd(0.015, 0.005)).toBe('$0.015');
  });

  it('lists every UTC day of a period', () => {
    expect(utcDays('2026-10-01T00:00:00Z', '2027-10-01T00:00:00Z')).toHaveLength(365);
    expect(utcDays('2026-10-03T14:00:00Z', '2026-10-05T14:00:00Z')).toEqual([
      '2026-10-03',
      '2026-10-04',
      '2026-10-05',
    ]);
  });

  it('shows usage periods as inclusive UTC dates', () => {
    expect(formatPeriod('2026-10-01T00:00:00Z', '2026-11-01T00:00:00Z')).toMatch(
      /Oct 1 – Oct 31, 2026 \(UTC\)/
    );
  });

  it('labels tiers and limits', () => {
    expect(tierLabel('team')).toBe('Team');
    expect(tierLabel(null)).toBe('Not included');
    expect(keyLabel('agent_runs_per_day')).toBe('Agent runs per day');
  });
});

describe('formatLimit', () => {
  it('names the limit and gives its amount in the unit its key ends with', () => {
    expect(formatLimit('simulations', 100)).toBe('Simulations: 100');
    expect(formatLimit('published_games', 2)).toBe('Published games: 2');
    expect(formatLimit('retained_bytes_mb', 300)).toBe('Storage: 300 MiB');
    expect(formatLimit('monthly_delivery_mb', 102400)).toBe('Monthly delivery: 100 GiB');
    expect(formatLimit('max_run_minutes', 10)).toBe('Longest run: 10 minutes');
    expect(formatLimit('run_retention_days', 1)).toBe('Run retention: 1 day');
  });
});
