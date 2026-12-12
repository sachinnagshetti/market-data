import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { createHash } from 'node:crypto';
import { gzipSync } from 'node:zlib';
import { independentPeakOutcome, verifyRawSamples } from './green-weeks-verify.mjs';

const candle = (date, values = {}) => ({ date, open: 100, high: 100, low: 100, close: 100, ...values });
const stock = rows => new Map(rows.map(row => [row.date, row]));
const calculate = (rows, calendar = rows.map(row => row.date), config = { snapshot_to: '2025-12-31' }, signal = '2024-01-05', months = 3) =>
  independentPeakOutcome(calendar, stock(rows), signal, months, config);
const closeTo = (actual, expected) => assert.ok(Math.abs(actual - expected) < 1e-8, `${actual} != ${expected}`);

test('peak gain divides by signal Close, not the next-session Open', () => {
  const result = calculate([candle('2024-01-05'), candle('2024-01-08', { open: 120, high: 150, low: 110, close: 130 }), candle('2024-04-05')]);
  assert.equal(result.status, 'mature');
  assert.equal(result.return_pct, 50);
  assert.equal(result.mfe_pct, 50);
  assert.equal(result.reference_price, 100);
  assert.equal(result.entry_price, 120);
  assert.equal(result.peak_date, '2024-01-08');
  assert.equal(result.exit_price, 100);
  closeTo(result.max_drawdown_pct, 100 * (100 / 130 - 1));
});

test('signal-day High never enters the future peak', () => {
  const result = calculate([candle('2024-01-05', { high: 1000 }), candle('2024-01-08', { high: 110 }), candle('2024-04-05')]);
  closeTo(result.return_pct, 10);
  assert.equal(result.peak_price, 110);
  assert.equal(result.window_start, '2024-01-08');
});

test('a High after the signal-month anniversary is excluded', () => {
  const result = calculate([candle('2024-01-05'), candle('2024-01-08', { high: 110 }), candle('2024-04-05'), candle('2024-04-08', { high: 1000 })]);
  assert.equal(result.target_date, '2024-04-05');
  assert.equal(result.window_end, '2024-04-05');
  assert.equal(result.exit_date, '2024-04-05');
  closeTo(result.return_pct, 10);
});

test('weekend anniversary uses the last earlier exchange session and includes a session exactly on target', () => {
  const result = calculate([candle('2024-05-31'), candle('2024-06-03'), candle('2024-08-30', { high: 125 }), candle('2024-09-02', { high: 300 })], undefined, undefined, '2024-05-31');
  assert.equal(result.target_date, '2024-08-31');
  assert.equal(result.window_end, '2024-08-30');
  assert.equal(result.return_pct, 25);
  const exact = calculate([candle('2024-01-05'), candle('2024-01-08'), candle('2024-04-05', { high: 125 })]);
  assert.equal(exact.peak_date, exact.target_date);
});

test('calendar-month arithmetic clamps month ends and retains the earliest tied peak', () => {
  const result = calculate([candle('2023-11-30'), candle('2023-12-01', { high: 125 }), candle('2024-02-28', { high: 125 }), candle('2024-02-29')], undefined, undefined, '2023-11-30');
  assert.equal(result.target_date, '2024-02-29');
  assert.equal(result.peak_date, '2023-12-01');
});

test('a future peak below signal Close remains negative and zero remains zero', () => {
  const negative = calculate([candle('2024-01-05'), candle('2024-01-08', { open: 85, high: 90, low: 80, close: 85 }), candle('2024-04-05', { open: 85, high: 88, low: 80, close: 85 })]);
  closeTo(negative.return_pct, -10);
  assert.equal(negative.peak_price, 90);
  const zero = calculate([candle('2024-01-05'), candle('2024-01-08'), candle('2024-04-05')]);
  assert.equal(zero.return_pct, 0);
});

test('pending takes precedence over missing entry and never reports a partial peak', () => {
  const result = calculate([candle('2024-01-05')], ['2024-01-05', '2024-01-08'], { snapshot_to: '2024-02-01' });
  assert.equal(result.status, 'pending');
  assert.equal(result.entry_date, '2024-01-08');
  assert.equal(result.entry_price, null);
  for (const field of ['return_pct', 'mfe_pct', 'mae_pct', 'max_drawdown_pct', 'peak_date', 'peak_price', 'window_end', 'exit_date']) assert.equal(result[field], null);
});

test('missing entry, endpoint and intervening sessions remain separate', () => {
  const calendar = ['2024-01-05', '2024-01-08', '2024-02-01', '2024-04-05'];
  assert.equal(calculate([candle('2024-01-05'), candle('2024-04-05')], calendar).status, 'missing_entry');
  const endpoint = calculate([candle('2024-01-05'), candle('2024-01-08'), candle('2024-02-01')], calendar);
  assert.equal(endpoint.status, 'missing_endpoint');
  assert.equal(endpoint.window_end, '2024-04-05');
  const missing = calculate([candle('2024-01-05'), candle('2024-01-08'), candle('2024-04-05')], calendar);
  assert.equal(missing.status, 'missing_sessions');
  assert.equal(missing.missing_sessions, 1);
  assert.equal(missing.return_pct, null);
});

test('no session inside a mature horizon is missing entry, not a session after target', () => {
  const result = calculate([candle('2024-01-05'), candle('2024-04-08')]);
  assert.equal(result.status, 'missing_entry');
  assert.equal(result.entry_date, null);
  assert.equal(result.window_start, null);
});

async function makeFixture(directory) {
  const config = { snapshot_from: '2023-01-02', snapshot_to: '2024-04-10', signal_from: '2024-01-05', signal_to: '2024-01-05', future_metric: 'peak_from_signal_close' };
  const rows = [];
  for (let date = new Date('2023-01-02T00:00:00Z'); date <= new Date('2024-04-10T00:00:00Z'); date.setUTCDate(date.getUTCDate() + 1)) {
    if ([0, 6].includes(date.getUTCDay())) continue;
    const day = date.toISOString().slice(0, 10);
    const pattern = day >= '2023-12-11' && day <= '2024-01-05';
    rows.push(candle(day, pattern ? { open: 99, low: 99, high: day === '2024-01-05' ? 1000 : 100 } :
      day === '2024-01-08' ? { open: 120, high: 150, low: 90, close: 110 } : day === '2024-04-08' ? { high: 9999 } : {}));
  }
  const lookbacks = {};
  for (const [months, start] of [[3, '2023-10-05'], [6, '2023-07-05'], [12, '2023-01-05']]) {
    lookbacks[months] = { status: 'complete', window_start: start, window_end: '2024-01-05', missing_sessions: 0, range_pct: 100 * (1000 / 99 - 1) };
  }
  const pending = target => ({ status: 'pending', future_metric: 'peak_from_signal_close', reference_date: '2024-01-05', reference_price: 100,
    peak_date: null, peak_price: null, window_start: '2024-01-08', window_end: null,
    entry_date: '2024-01-08', entry_price: 120, target_date: target, exit_date: null, exit_price: null,
    return_pct: null, mfe_pct: null, mae_pct: null, max_drawdown_pct: null, missing_sessions: 0 });
  const events = [{ event_id: '1-20240105', instrument_id: 1, symbol: 'TEST', exchange: 'NSE', cap_group: 'small', market_cap_inr_crore: 5000,
    signal_date: '2024-01-05', signal_close: 100, pattern_start: '2023-12-11', four_week_return_pct: 100 * (100 / 99 - 1), lookbacks,
    outcomes: { 3: { ...pending('2024-04-05'), status: 'mature', window_end: '2024-04-05', exit_date: '2024-04-05', exit_price: 100,
      peak_date: '2024-01-08', peak_price: 150, return_pct: 50, mfe_pct: 50, mae_pct: -10, max_drawdown_pct: 100 * (100 / 110 - 1) },
    6: pending('2024-07-05'), 12: pending('2025-01-05') } }];
  const csv = 'instrument_id,date,open,high,low,close\n' + rows.map(row => `1,${row.date},${row.open},${row.high},${row.low},${row.close}`).join('\n') + '\n';
  const gzip = gzipSync(csv);
  await fs.writeFile(path.join(directory, 'candles.csv.gz'), gzip);
  for (const [name, value] of Object.entries({ query: config, companies: [{ instrument_id: 1, symbol: 'TEST', exchange: 'NSE', cap_group: 'small', market_cap_inr_crore: 5000 }], events,
    snapshot: { row_count: rows.length, gzip_sha256: createHash('sha256').update(gzip).digest('hex') } })) await fs.writeFile(path.join(directory, `${name}.json`), JSON.stringify(value));
  return events;
}

test('raw peak audit independently verifies the reference close, bounded peak and receipt', async () => {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'green-weeks-peak-'));
  try {
    await makeFixture(directory);
    const report = await verifyRawSamples(directory);
    assert.equal(report.status, 'passed');
    assert.equal(report.future_metric, 'peak_from_signal_close');
    assert.equal(report.outcomes, 3);
    assert.equal(report.samples[0].checks[0].independently_calculated_outcomes[3].return_pct, 50);
    await assert.rejects(verifyRawSamples(directory), /already exists/);
  } finally { await fs.rm(directory, { recursive: true, force: true }); }
});

for (const field of ['peak_date', 'reference_price']) test(`raw peak audit detects a tampered ${field}`, async () => {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'green-weeks-peak-tamper-'));
  try {
    const events = await makeFixture(directory);
    events[0].outcomes[3][field] = field === 'peak_date' ? '2024-01-09' : 120;
    await fs.writeFile(path.join(directory, 'events.json'), JSON.stringify(events));
    await assert.rejects(verifyRawSamples(directory), new RegExp(field));
    assert.equal(JSON.parse(await fs.readFile(path.join(directory, 'raw-verification.json'), 'utf8')).status, 'failed');
  } finally { await fs.rm(directory, { recursive: true, force: true }); }
});

test('raw peak audit detects a tampered signal close', async () => {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'green-weeks-peak-close-'));
  try {
    const events = await makeFixture(directory);
    events[0].signal_close = 120;
    await fs.writeFile(path.join(directory, 'events.json'), JSON.stringify(events));
    await assert.rejects(verifyRawSamples(directory), /signal_close/);
  } finally { await fs.rm(directory, { recursive: true, force: true }); }
});

test('raw audit rejects an unknown future-metric definition', async () => {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'green-weeks-peak-definition-'));
  try {
    await makeFixture(directory);
    const config = JSON.parse(await fs.readFile(path.join(directory, 'query.json'), 'utf8'));
    config.future_metric = 'unrecognised';
    await fs.writeFile(path.join(directory, 'query.json'), JSON.stringify(config));
    await assert.rejects(verifyRawSamples(directory), /Unsupported future metric/);
  } finally { await fs.rm(directory, { recursive: true, force: true }); }
});
