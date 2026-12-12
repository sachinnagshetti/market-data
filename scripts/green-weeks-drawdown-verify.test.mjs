import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { createHash } from 'node:crypto';
import { gzipSync } from 'node:zlib';
import { bruteForceOrderedDrawdown, verifyDrawdownNesting, verifyRawSamples } from './green-weeks-verify.mjs';

const candle = (date, high, low) => ({ date, high, low });
const complete = value => ({ status: 'complete', max_drawdown_pct: value });

test('ordered fall uses the earlier High as its denominator and records the pair', () => {
  assert.deepEqual(bruteForceOrderedDrawdown([candle('2024-01-01', 100, 90), candle('2024-01-02', 80, 60)]), {
    max_drawdown_pct: 40, peak_date: '2024-01-01', trough_date: '2024-01-02', peak_price: 100, trough_price: 60
  });
});

test('a low before the high and same-day High/Low do not establish a fall', () => {
  assert.deepEqual(bruteForceOrderedDrawdown([candle('2024-01-02', 100, 60), candle('2024-01-01', 50, 40)]), {
    max_drawdown_pct: 0, peak_date: null, trough_date: null, peak_price: null, trough_price: null
  });
  assert.equal(bruteForceOrderedDrawdown([candle('2024-01-01', 100, 40)]).max_drawdown_pct, 0);
});

test('equal maximum falls retain earliest peak, then earliest trough', () => {
  const result = bruteForceOrderedDrawdown([
    candle('2024-01-04', 100, 60), candle('2024-01-02', 100, 90),
    candle('2024-01-03', 100, 60), candle('2024-01-01', 100, 90)
  ]);
  assert.equal(result.max_drawdown_pct, 40);
  assert.equal(result.peak_date, '2024-01-01');
  assert.equal(result.trough_date, '2024-01-03');
});

test('exact ten-point boundaries and the above-fifty tail remain exact', () => {
  for (const fall of [0, 10, 20, 30, 40, 50, 60]) {
    const result = bruteForceOrderedDrawdown([candle('2024-01-01', 100, 100), candle('2024-01-02', 100, 100 - fall)]);
    assert.equal(result.max_drawdown_pct, fall);
  }
});

test('the longer history can have a larger fall than the recent history', () => {
  const rows = [candle('2023-01-01', 200, 180), candle('2023-03-01', 160, 100),
    candle('2023-08-01', 100, 95), candle('2023-12-01', 90, 70)];
  const recent = bruteForceOrderedDrawdown(rows.filter(row => row.date >= '2023-07-01')).max_drawdown_pct;
  const year = bruteForceOrderedDrawdown(rows).max_drawdown_pct;
  assert.equal(recent, 30);
  assert.equal(year, 65);
  assert.ok(recent <= 40 && year > 40);
});

test('nesting audit checks every complete pair and skips unavailable histories', () => {
  const result = verifyDrawdownNesting([
    { event_id: 'a', lookbacks: { 3: complete(10), 6: complete(30), 12: complete(50) } },
    { event_id: 'b', lookbacks: { 3: complete(0), 6: { status: 'missing_sessions' }, 12: complete(40) } },
    { event_id: 'c', lookbacks: { 3: complete(5), 6: { status: 'insufficient_history' } } }
  ]);
  assert.deepEqual(result, { status: 'passed', checked_events: 2, checked_pairs: 4, skipped_events: 1, violations: [] });
});

test('nesting audit fails on reversed containment or invalid complete metrics', () => {
  assert.throws(() => verifyDrawdownNesting([{ event_id: 'bad', lookbacks: { 3: complete(40), 6: complete(30), 12: complete(50) } }]), error => {
    assert.equal(error.report.status, 'failed');
    assert.equal(error.report.violations[0].kind, 'non_nested_drawdown');
    return true;
  });
  for (const value of [null, NaN, -1, 100]) {
    assert.throws(() => verifyDrawdownNesting([{ lookbacks: { 3: complete(value) } }]), /nesting audit failed/);
  }
});

async function makeFixture(directory, metric) {
  const config = { snapshot_from: '2023-01-02', snapshot_to: '2024-07-05', signal_from: '2024-01-05', signal_to: '2024-01-05', ...(metric ? { past_metric: metric } : {}) };
  const rows = [];
  for (let date = new Date('2023-01-02T00:00:00Z'); date <= new Date('2024-07-05T00:00:00Z'); date.setUTCDate(date.getUTCDate() + 1)) {
    if ([0, 6].includes(date.getUTCDay())) continue;
    const day = date.toISOString().slice(0, 10);
    const inPattern = day >= '2023-12-11' && day <= '2024-01-05';
    rows.push({ date: day, open: 100, high: inPattern ? 105 : 100, low: inPattern ? 95 : 100,
      close: inPattern && date.getUTCDay() === 5 ? 101 : 100 });
  }
  const signal = '2024-01-05';
  const lookbacks = {};
  const starts = { 3: '2023-10-05', 6: '2023-07-05', 12: '2023-01-05' };
  for (const months of [3, 6, 12]) {
    lookbacks[months] = { status: 'complete', window_start: starts[months], window_end: signal, missing_sessions: 0,
      range_pct: metric === 'ordered_drawdown' ? null : 100 * (105 / 95 - 1),
      ...(metric === 'ordered_drawdown' ? { max_drawdown_pct: 1000 / 105, peak_date: '2023-12-11', trough_date: '2023-12-12', peak_price: 105, trough_price: 95 } : {}) };
  }
  const pending = target => ({ status: 'pending', entry_date: '2024-01-08', entry_price: 100, target_date: target,
    exit_date: null, exit_price: null, return_pct: null, mfe_pct: null, mae_pct: null, max_drawdown_pct: null, missing_sessions: 0 });
  const events = [{ event_id: '1-20240105', instrument_id: 1, symbol: 'TEST', exchange: 'NSE', cap_group: 'small', market_cap_inr_crore: 5000,
    signal_date: signal, pattern_start: '2023-12-11', four_week_return_pct: 100 * (101 / 100 - 1), lookbacks,
    outcomes: { 3: { ...pending('2024-04-08'), status: 'mature', exit_date: '2024-04-08', exit_price: 100, return_pct: 0, mfe_pct: 0, mae_pct: 0, max_drawdown_pct: 0 },
      6: pending('2024-07-08'), 12: pending('2025-01-08') } }];
  const csv = 'instrument_id,date,open,high,low,close\n' + rows.map(row => `1,${row.date},${row.open},${row.high},${row.low},${row.close}`).join('\n') + '\n';
  const gzip = gzipSync(csv);
  await fs.writeFile(path.join(directory, 'candles.csv.gz'), gzip);
  for (const [name, value] of Object.entries({ query: config, companies: [{ instrument_id: 1, symbol: 'TEST', exchange: 'NSE', cap_group: 'small', market_cap_inr_crore: 5000 }], events,
    snapshot: { row_count: rows.length, gzip_sha256: createHash('sha256').update(gzip).digest('hex') } })) {
    await fs.writeFile(path.join(directory, `${name}.json`), JSON.stringify(value));
  }
  return events;
}

test('raw audit independently checks drawdown witnesses and preserves its receipt', async () => {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'green-weeks-drawdown-'));
  try {
    await makeFixture(directory, 'ordered_drawdown');
    const report = await verifyRawSamples(directory);
    assert.equal(report.status, 'passed');
    assert.equal(report.lookbacks, 3);
    assert.equal(report.drawdown_nesting.checked_pairs, 3);
    assert.equal(report.samples[0].checks[0].independently_calculated_lookbacks[3].peak_date, '2023-12-11');
    await assert.rejects(verifyRawSamples(directory), /already exists/);
  } finally { await fs.rm(directory, { recursive: true, force: true }); }
});

test('raw audit detects an incorrect saved peak date', async () => {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'green-weeks-drawdown-tamper-'));
  try {
    const events = await makeFixture(directory, 'ordered_drawdown');
    events[0].lookbacks[3].peak_date = '2023-12-12';
    await fs.writeFile(path.join(directory, 'events.json'), JSON.stringify(events));
    await assert.rejects(verifyRawSamples(directory), /peak_date/);
    assert.equal(JSON.parse(await fs.readFile(path.join(directory, 'raw-verification.json'), 'utf8')).status, 'failed');
  } finally { await fs.rm(directory, { recursive: true, force: true }); }
});

test('raw audit keeps default legacy unordered price-range behavior', async () => {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'green-weeks-range-'));
  try {
    await makeFixture(directory);
    const report = await verifyRawSamples(directory);
    assert.equal(report.status, 'passed');
    assert.equal(report.past_metric, 'price_range');
    assert.equal(report.drawdown_nesting, undefined);
  } finally { await fs.rm(directory, { recursive: true, force: true }); }
});
