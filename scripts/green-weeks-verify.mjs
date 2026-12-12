import fs from 'node:fs';
import fsp from 'node:fs/promises';
import path from 'node:path';
import readline from 'node:readline';
import { createGunzip } from 'node:zlib';
import { createHash } from 'node:crypto';
import { fileURLToPath } from 'node:url';

const TOLERANCE = 1e-8;
const day = value => value == null ? null : String(value).slice(0, 10);
const utc = value => new Date(`${value}T00:00:00.000Z`);
const iso = value => value.toISOString().slice(0, 10);
const weekday = value => utc(value).getUTCDay();
const addDays = (value, count) => { const d = utc(value); d.setUTCDate(d.getUTCDate() + count); return iso(d); };
const monday = value => addDays(value, -((weekday(value) + 6) % 7));
function addMonths(value, count) {
  const original = utc(value);
  const target = new Date(Date.UTC(original.getUTCFullYear(), original.getUTCMonth() + count, 1));
  const last = new Date(Date.UTC(target.getUTCFullYear(), target.getUTCMonth() + 1, 0)).getUTCDate();
  target.setUTCDate(Math.min(original.getUTCDate(), last));
  return iso(target);
}
const groupForCap = value => !Number.isFinite(value) || value <= 0 ? 'unknown' : value >= 100000 ? 'large' : value >= 20000 ? 'mid' : value >= 2000 ? 'small' : 'micro';
const pct = (end, start) => 100 * (end / start - 1);

// Deliberately enumerate every ordered pair. The production engine uses a
// running peak; the raw verifier must establish the same result independently.
export function bruteForceOrderedDrawdown(rows) {
  const ordered = [...rows].sort((a, b) => day(a.date).localeCompare(day(b.date)));
  const result = { max_drawdown_pct: 0, peak_date: null, trough_date: null, peak_price: null, trough_price: null };
  for (let peak = 0; peak < ordered.length; peak++) {
    for (let trough = peak + 1; trough < ordered.length; trough++) {
      if (day(ordered[peak].date) >= day(ordered[trough].date)) continue;
      const fall = 100 * (ordered[peak].high - ordered[trough].low) / ordered[peak].high;
      // Traversal order retains the earliest peak, then earliest trough, on ties.
      if (fall > result.max_drawdown_pct) {
        Object.assign(result, {
          max_drawdown_pct: fall,
          peak_date: day(ordered[peak].date), trough_date: day(ordered[trough].date),
          peak_price: ordered[peak].high, trough_price: ordered[trough].low
        });
      }
    }
  }
  return result;
}

export function verifyDrawdownNesting(events) {
  const report = { status: 'passed', checked_events: 0, checked_pairs: 0, skipped_events: 0, violations: [] };
  for (const event of events) {
    const complete = [3, 6, 12].filter(months => event.lookbacks?.[months]?.status === 'complete');
    const identity = { event_id: event.event_id, instrument_id: event.instrument_id, signal_date: day(event.signal_date) };
    for (const months of complete) {
      const value = event.lookbacks[months].max_drawdown_pct;
      if (!Number.isFinite(value) || value < 0 || value >= 100) {
        report.violations.push({ ...identity, kind: 'invalid_drawdown', months, max_drawdown_pct: value });
      }
    }
    if (complete.length < 2) { report.skipped_events++; continue; }
    report.checked_events++;
    for (let shorter = 0; shorter < complete.length; shorter++) {
      for (let longer = shorter + 1; longer < complete.length; longer++) {
        const shorterMonths = complete[shorter], longerMonths = complete[longer];
        const shorterFall = event.lookbacks[shorterMonths].max_drawdown_pct;
        const longerFall = event.lookbacks[longerMonths].max_drawdown_pct;
        report.checked_pairs++;
        if (Number.isFinite(shorterFall) && Number.isFinite(longerFall) && shorterFall > longerFall + TOLERANCE) {
          report.violations.push({ ...identity, kind: 'non_nested_drawdown', shorter_months: shorterMonths,
            longer_months: longerMonths, shorter_drawdown_pct: shorterFall, longer_drawdown_pct: longerFall });
        }
      }
    }
  }
  if (report.violations.length) {
    report.status = 'failed';
    const error = new Error(`Ordered drawdown nesting audit failed: ${report.violations.length} violation(s).`);
    error.report = report;
    throw error;
  }
  return report;
}

function chooseInstruments(events, maximum = 20) {
  const ordered = [...events].sort((a, b) => day(a.signal_date).localeCompare(day(b.signal_date)) || a.instrument_id - b.instrument_id);
  const selected = new Map();
  const pick = (predicate, reason) => {
    const event = ordered.find(e => predicate(e) && selected.has(e.instrument_id)) ?? ordered.find(predicate);
    if (!event || (!selected.has(event.instrument_id) && selected.size >= maximum)) return;
    if (!selected.has(event.instrument_id)) selected.set(event.instrument_id, new Set());
    selected.get(event.instrument_id).add(reason);
  };
  const years = [...new Set(events.map(e => day(e.signal_date).slice(0, 4)))].sort();
  for (const cap of ['large', 'mid', 'small', 'micro', 'unknown']) {
    for (const year of years) pick(e => e.cap_group === cap && day(e.signal_date).startsWith(year), `cap:${cap}/year:${year}`);
  }
  const outcomeStatuses = [...new Set(events.flatMap(e => Object.values(e.outcomes).map(o => o.status)))].sort();
  const lookbackStatuses = [...new Set(events.flatMap(e => Object.values(e.lookbacks).map(o => o.status)))].sort();
  for (const status of outcomeStatuses) pick(e => Object.values(e.outcomes).some(o => o.status === status), `outcome:${status}`);
  for (const status of lookbackStatuses) pick(e => Object.values(e.lookbacks).some(o => o.status === status), `lookback:${status}`);
  const ids = [...new Set(events.map(e => e.instrument_id))].sort((a, b) => a - b);
  for (let n = 0; n < maximum; n++) {
    const id = ids[Math.min(ids.length - 1, Math.floor((n + .5) * ids.length / maximum))];
    if (id != null && !selected.has(id) && selected.size < maximum) selected.set(id, new Set(['deterministic_instrument_spread']));
  }
  for (const id of ids) if (!selected.has(id) && selected.size < maximum) selected.set(id, new Set(['deterministic_fill']));
  return selected;
}

function constructWeeks(calendar, stock, config) {
  const grouped = new Map();
  for (const date of calendar) {
    if ([0, 6].includes(weekday(date))) continue;
    const key = monday(date);
    if (!grouped.has(key)) grouped.set(key, []);
    grouped.get(key).push(date);
  }
  return [...grouped].map(([start, sessions]) => {
    const actual = sessions.filter(d => stock.has(d));
    return {
      monday: start,
      sessions,
      complete: start >= config.snapshot_from && addDays(start, 4) <= config.snapshot_to && actual.length === sessions.length,
      first_date: actual[0] ?? null,
      last_date: actual.at(-1) ?? null,
      open: actual.length ? stock.get(actual[0]).open : null,
      close: actual.length ? stock.get(actual.at(-1)).close : null
    };
  });
}

function regenerateSignals(calendar, stock, config) {
  const signals = [];
  let sequence = [], priorMonday = null;
  for (const week of constructWeeks(calendar, stock, config)) {
    if (priorMonday && week.monday !== addDays(priorMonday, 7)) sequence = [];
    priorMonday = week.monday;
    if (!week.complete || week.close <= week.open) { sequence = []; continue; }
    sequence.push(week);
    if (sequence.length !== 4 || week.last_date < config.signal_from || addDays(week.monday, 4) > config.signal_to) continue;
    signals.push({
      signal_date: week.last_date,
      pattern_start: sequence[0].first_date,
      four_week_return_pct: pct(week.close, sequence[0].open),
      weekly_candles: sequence.map(w => ({ first_date: w.first_date, last_date: w.last_date, open: w.open, close: w.close, session_count: w.sessions.length }))
    });
  }
  return signals;
}

function independentLookback(calendar, stock, firstStockDate, signal, months, config) {
  const start = addMonths(signal, -months);
  const expected = { status: 'insufficient_history', window_start: start, window_end: signal, missing_sessions: 0, range_pct: null };
  if (config.past_metric === 'ordered_drawdown') {
    Object.assign(expected, { max_drawdown_pct: null, peak_date: null, trough_date: null, peak_price: null, trough_price: null });
  }
  if (start < config.snapshot_from) return expected;
  const dates = calendar.filter(d => d >= start && d <= signal);
  if (!dates.length) throw new Error('No calendar sessions for signal lookback.');
  if (firstStockDate > dates[0]) return expected;
  expected.missing_sessions = dates.filter(d => !stock.has(d)).length;
  if (expected.missing_sessions) return { ...expected, status: 'missing_sessions' };
  if (config.past_metric === 'ordered_drawdown') {
    return { ...expected, status: 'complete', ...bruteForceOrderedDrawdown(dates.map(d => stock.get(d))) };
  }
  const high = Math.max(...dates.map(d => stock.get(d).high));
  const low = Math.min(...dates.map(d => stock.get(d).low));
  return { ...expected, status: 'complete', range_pct: pct(high, low) };
}

function independentOutcome(calendar, stock, signal, months, config) {
  const expected = { status: 'pending', entry_date: null, entry_price: null, target_date: null, exit_date: null, exit_price: null, return_pct: null, mfe_pct: null, mae_pct: null, max_drawdown_pct: null, missing_sessions: 0 };
  const entryDate = calendar.find(d => d > signal);
  if (!entryDate) return expected;
  expected.entry_date = entryDate;
  expected.target_date = addMonths(entryDate, months);
  const entry = stock.get(entryDate);
  if (!entry) return { ...expected, status: 'missing_entry' };
  expected.entry_price = entry.open;
  const exitDate = calendar.find(d => d >= expected.target_date);
  if (expected.target_date > config.snapshot_to || !exitDate) return expected;
  expected.exit_date = exitDate;
  const exit = stock.get(exitDate);
  if (!exit) return { ...expected, status: 'missing_endpoint' };
  expected.exit_price = exit.close;
  const dates = calendar.filter(d => d >= entryDate && d <= exitDate);
  expected.missing_sessions = dates.filter(d => !stock.has(d)).length;
  if (expected.missing_sessions) return { ...expected, status: 'missing_sessions' };
  const high = Math.max(...dates.map(d => stock.get(d).high));
  const low = Math.min(...dates.map(d => stock.get(d).low));
  let peak = -Infinity, drawdown = 0;
  for (const date of dates) {
    const close = stock.get(date).close;
    peak = Math.max(peak, close);
    drawdown = Math.min(drawdown, pct(close, peak));
  }
  return { ...expected, status: 'mature', return_pct: pct(exit.close, entry.open), mfe_pct: pct(high, entry.open), mae_pct: pct(low, entry.open), max_drawdown_pct: drawdown };
}

// Enumerate the dates and raw rows independently of the production running scan.
// In this study the signal session supplies only the reference close: neither its
// High nor a session after the calendar-month anniversary belongs to the future.
export function independentPeakOutcome(calendar, stock, signal, months, config) {
  const target = addMonths(signal, months);
  const reference = stock.get(signal);
  const expected = {
    status: 'pending', future_metric: 'peak_from_signal_close',
    reference_date: signal, reference_price: reference?.close ?? null,
    peak_date: null, peak_price: null, window_start: null, window_end: null,
    entry_date: null, entry_price: null, target_date: target,
    exit_date: null, exit_price: null, return_pct: null, mfe_pct: null,
    mae_pct: null, max_drawdown_pct: null, missing_sessions: 0
  };
  const future = [...calendar].filter(date => date > signal && date <= target).sort();
  const entryDate = future[0] ?? null;
  if (entryDate) {
    expected.window_start = entryDate;
    expected.entry_date = entryDate;
    expected.entry_price = stock.get(entryDate)?.open ?? null;
  }
  if (target > config.snapshot_to) return expected;
  if (!entryDate || !stock.has(entryDate)) return { ...expected, status: 'missing_entry' };
  const dates = future.filter(date => date <= target);
  const exitDate = dates.at(-1) ?? null;
  if (!exitDate) return { ...expected, status: 'missing_endpoint' };
  expected.window_end = exitDate;
  expected.exit_date = exitDate;
  const exit = stock.get(exitDate);
  if (!exit) return { ...expected, status: 'missing_endpoint' };
  expected.exit_price = exit.close;
  expected.missing_sessions = dates.filter(date => !stock.has(date)).length;
  if (expected.missing_sessions) return { ...expected, status: 'missing_sessions' };
  if (!reference || !(reference.close > 0)) return { ...expected, status: 'missing_reference' };
  const rows = dates.map(date => stock.get(date));
  const high = Math.max(...rows.map(row => row.high));
  const low = Math.min(...rows.map(row => row.low));
  const peakDate = dates.find(date => stock.get(date).high === high);
  // Use every ordered close pair, unlike the engine's running closing peak.
  let drawdown = 0;
  for (let earlier = 0; earlier < rows.length; earlier++) {
    for (let later = earlier + 1; later < rows.length; later++) {
      drawdown = Math.min(drawdown, pct(rows[later].close, rows[earlier].close));
    }
  }
  return { ...expected, status: 'mature', peak_date: peakDate, peak_price: high,
    return_pct: pct(high, reference.close), mfe_pct: pct(high, reference.close),
    mae_pct: pct(low, reference.close), max_drawdown_pct: drawdown };
}

async function checkSamples(directory) {
  const load = async name => JSON.parse(await fsp.readFile(path.join(directory, name), 'utf8'));
  const [config, companies, events, snapshot] = await Promise.all(['query.json', 'companies.json', 'events.json', 'snapshot.json'].map(load));
  for (const key of ['snapshot_from', 'snapshot_to', 'signal_from', 'signal_to']) config[key] = day(config[key]);
  const pastMetric = config.past_metric ?? 'price_range';
  if (!['price_range', 'ordered_drawdown'].includes(pastMetric)) throw new Error(`Unsupported past metric: ${pastMetric}.`);
  const futureMetric = config.future_metric ?? 'ending_return';
  if (!['ending_return', 'peak_from_signal_close'].includes(futureMetric)) throw new Error(`Unsupported future metric: ${futureMetric}.`);
  const drawdownNesting = pastMetric === 'ordered_drawdown' ? verifyDrawdownNesting(events) : null;
  const selected = chooseInstruments(events);
  const companyMap = new Map(companies.map(c => [c.instrument_id, c]));
  const calendars = new Map(), selectedRows = new Map([...selected.keys()].map(id => [id, new Map()]));
  const digest = createHash('sha256');
  const input = fs.createReadStream(path.join(directory, 'candles.csv.gz'));
  input.on('data', chunk => digest.update(chunk));
  const compressed = input.pipe(createGunzip());
  input.on('error', error => compressed.destroy(error));
  const lines = readline.createInterface({ input: compressed, crlfDelay: Infinity });
  let header = true, rowCount = 0;
  for await (const line of lines) {
    if (header) { if (line !== 'instrument_id,date,open,high,low,close') throw new Error('Unexpected frozen candle columns.'); header = false; continue; }
    const [idText, date, openText, highText, lowText, closeText, extra] = line.split(',');
    const id = Number(idText), company = companyMap.get(id);
    if (!company || extra !== undefined || !/^\d{4}-\d{2}-\d{2}$/.test(date) || iso(utc(date)) !== date) throw new Error(`Invalid snapshot identity/date row ${rowCount + 1}.`);
    const row = { date, open: Number(openText), high: Number(highText), low: Number(lowText), close: Number(closeText) };
    if (![row.open, row.high, row.low, row.close].every(n => Number.isFinite(n) && n > 0) || row.low > Math.min(row.open, row.close) || row.high < Math.max(row.open, row.close) || row.high < row.low) throw new Error(`Invalid OHLC in frozen row ${rowCount + 1}.`);
    if (date < config.snapshot_from || date > config.snapshot_to) throw new Error('Frozen candle date outside configured bounds.');
    if (!calendars.has(company.exchange)) calendars.set(company.exchange, new Set());
    calendars.get(company.exchange).add(date);
    if (selectedRows.has(id)) {
      if (selectedRows.get(id).has(date)) throw new Error(`Duplicate selected raw candle ${id}/${date}.`);
      selectedRows.get(id).set(date, row);
    }
    rowCount++;
  }
  if (header) throw new Error('Empty candle snapshot.');
  if (rowCount !== snapshot.row_count) throw new Error('Independent raw snapshot row-count mismatch.');
  const actualHash = digest.digest('hex');
  if (actualHash !== snapshot.gzip_sha256) throw new Error('Independent raw snapshot SHA256 mismatch.');
  const sortedCalendars = new Map([...calendars].map(([exchange, dates]) => [exchange, [...dates].sort()]));
  const counters = { compared_fields: 0, regenerated_events: 0, lookbacks: 0, outcomes: 0 };
  const same = (label, actual, expected) => {
    counters.compared_fields++;
    if (typeof expected === 'number') {
      if (!Number.isFinite(actual) || Math.abs(actual - expected) > TOLERANCE) throw new Error(`${label}: stored ${actual}, independently calculated ${expected}.`);
    } else if (actual !== expected) throw new Error(`${label}: stored ${JSON.stringify(actual)}, independently calculated ${JSON.stringify(expected)}.`);
  };
  const dateFields = new Set(['window_start', 'window_end', 'peak_date', 'trough_date', 'entry_date', 'target_date', 'exit_date', 'reference_date']);
  const compareFields = (context, actual, expected) => {
    if (!actual) throw new Error(`${context}: missing stored result.`);
    for (const [field, value] of Object.entries(expected)) same(`${context}/${field}`, dateFields.has(field) ? day(actual[field]) : actual[field], value);
  };
  const samples = [];
  for (const [id, reasons] of [...selected].sort((a, b) => a[0] - b[0])) {
    const company = companyMap.get(id), stock = selectedRows.get(id);
    if (!stock?.size) throw new Error(`Selected event company has no raw candles: ${id}.`);
    same(`${id}/cap_group`, company.cap_group, groupForCap(company.market_cap_inr_crore));
    const calendar = sortedCalendars.get(company.exchange);
    const regenerated = regenerateSignals(calendar, stock, config);
    const stored = events.filter(e => e.instrument_id === id).sort((a, b) => day(a.signal_date).localeCompare(day(b.signal_date)));
    same(`${id}/event_count`, stored.length, regenerated.length);
    const firstStockDate = [...stock.keys()].sort()[0];
    const checks = [];
    for (let i = 0; i < regenerated.length; i++) {
      const expected = regenerated[i], event = stored[i];
      const context = `${id}/${expected.signal_date}`;
      same(`${context}/signal_date`, day(event.signal_date), expected.signal_date);
      same(`${context}/pattern_start`, day(event.pattern_start), expected.pattern_start);
      same(`${context}/four_week_return_pct`, event.four_week_return_pct, expected.four_week_return_pct);
      if (futureMetric === 'peak_from_signal_close') same(`${context}/signal_close`, event.signal_close, stock.get(expected.signal_date).close);
      same(`${context}/symbol`, event.symbol, company.symbol);
      same(`${context}/exchange`, event.exchange, company.exchange);
      same(`${context}/cap_group`, event.cap_group, groupForCap(company.market_cap_inr_crore));
      same(`${context}/market_cap_inr_crore`, event.market_cap_inr_crore, company.market_cap_inr_crore);
      const expectedLookbacks = {}, expectedOutcomes = {};
      for (const months of [3, 6, 12]) {
        expectedLookbacks[months] = independentLookback(calendar, stock, firstStockDate, expected.signal_date, months, config);
        compareFields(`${context}/lookback_${months}m`, event.lookbacks[months], expectedLookbacks[months]);
        counters.lookbacks++;
        expectedOutcomes[months] = futureMetric === 'peak_from_signal_close'
          ? independentPeakOutcome(calendar, stock, expected.signal_date, months, config)
          : independentOutcome(calendar, stock, expected.signal_date, months, config);
        compareFields(`${context}/outcome_${months}m`, event.outcomes[months], expectedOutcomes[months]);
        counters.outcomes++;
      }
      counters.regenerated_events++;
      checks.push({ event_id: event.event_id, signal_date: expected.signal_date, status: 'passed', weekly_candles: expected.weekly_candles, lookback_statuses: Object.fromEntries(Object.entries(expectedLookbacks).map(([m, v]) => [m, v.status])), ...(pastMetric === 'ordered_drawdown' ? { independently_calculated_lookbacks: expectedLookbacks } : {}), outcome_statuses: Object.fromEntries(Object.entries(expectedOutcomes).map(([m, v]) => [m, v.status])), ...(futureMetric === 'peak_from_signal_close' ? { signal_close: stock.get(expected.signal_date).close, independently_calculated_outcomes: expectedOutcomes } : {}) });
    }
    samples.push({ instrument_id: id, symbol: company.symbol, exchange: company.exchange, cap_group: company.cap_group, selection_reasons: [...reasons], raw_candles: stock.size, checked_events: checks.length, checks });
  }
  return {
    producer: `DreamAlpha.GreenWeeks.IndependentRawSampleCheck/${futureMetric === 'peak_from_signal_close' ? 'v3' : pastMetric === 'ordered_drawdown' ? 'v2' : 'v1'}`,
    status: 'passed',
    checked_at_utc: new Date().toISOString(),
    tolerance: TOLERANCE,
    source: 'Frozen candles.csv.gz only, plus saved identity and query definitions; no SQL or provider requests.',
    scope: `Independent JavaScript reconstruction of all streak signals for up to 20 deterministically selected companies, every trailing ${pastMetric === 'ordered_drawdown' ? 'ordered High-to-later-Low drawdown by exhaustive ordered pairs' : 'range'} and ${futureMetric === 'peak_from_signal_close' ? 'future maximum daily High against the raw signal Close, strictly after the signal through the signal-calendar-month anniversary inclusive; no session after that anniversary' : 'ending-return forward outcome'}, including exact calendar dates and full observed-session coverage. Exchange calendars reconstructed from all frozen candle rows.`,
    past_metric: pastMetric,
    future_metric: futureMetric,
    ...(drawdownNesting ? { drawdown_nesting: drawdownNesting } : {}),
    snapshot_sha256: actualHash,
    snapshot_rows: rowCount,
    calendar_sessions: Object.fromEntries([...sortedCalendars].map(([exchange, dates]) => [exchange, dates.length])),
    selection: 'Cap/year strata, available lookback/outcome statuses, then a deterministic spread of stable instrument IDs; all events for selected instruments checked.',
    selected_companies: selected.size,
    ...counters,
    samples
  };
}

export async function verifyRawSamples(queryDir) {
  const directory = path.resolve(queryDir);
  const target = path.join(directory, 'raw-verification.json');
  try { await fsp.access(target); throw new Error('Raw verification already exists; preserve it and create a new query to rerun.'); }
  catch (error) { if (error.code !== 'ENOENT') throw error; }
  let report;
  try { report = await checkSamples(directory); }
  catch (error) {
    report = { producer: 'DreamAlpha.GreenWeeks.IndependentRawSampleCheck/v1', status: 'failed', checked_at_utc: new Date().toISOString(), error: error.message,
      ...(error.report ? { drawdown_nesting: error.report } : {}) };
    await fsp.writeFile(target, JSON.stringify(report, null, 2) + '\n', { flag: 'wx' });
    throw error;
  }
  await fsp.writeFile(target, JSON.stringify(report, null, 2) + '\n', { flag: 'wx' });
  return report;
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  if (process.argv.length !== 4 || process.argv[2] !== '--query') throw new Error('Usage: node scripts/green-weeks-verify.mjs --query <query-directory>');
  const report = await verifyRawSamples(process.argv[3]);
  console.log(JSON.stringify({ status: report.status, selected_companies: report.selected_companies, regenerated_events: report.regenerated_events, compared_fields: report.compared_fields }));
}
