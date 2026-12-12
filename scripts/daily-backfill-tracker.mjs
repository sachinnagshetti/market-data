import http from 'node:http';
import fs from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const scriptDirectory = path.dirname(fileURLToPath(import.meta.url));
const completed = new Set(['completed', 'completed_empty', 'completed_short_history']);
const failed = new Set(['fetch_failed', 'persistence_failed', 'verification_failed', 'checkpoint_failed']);
const stopped = new Set(['stopped_for_review', 'awaiting_login', 'paused_by_user', 'failed', 'checkpoint_failed']);
const terminal = new Set(['completed', 'completed_with_review']);
const verificationStages = new Set(['verify-main', 'verify-supplement', 'database-integrity']);
const getItems = state => Array.isArray(state?.Items) ? state.Items : [];
const instrument = member => member?.Instrument ?? member;
const idOf = row => Number(row?.instrument_id ?? row?.InstrumentId ?? 0);
const defaultPaths = { main: 'Data/Backfills/daily-2025-12-05_2026-12-05/status.json', mainManifest: 'Data/Backfills/daily-2025-12-05_2026-12-05/manifest.json',
  supplement: 'Data/Backfills/daily-identity-supplement-2025-12-05_2026-12-05/status.json', supplementManifest: 'Data/Backfills/daily-identity-supplement-2025-12-05_2026-12-05/manifest.json',
  workflow: 'Data/Backfills/completion-20261205/status.json', launch: '.work/daily-backfill-20261205/launch.json', companies: 'Data/Stocks/nse-bse-companies-current.json' };
export function normalizeProfile(input = {}) {
  if (!input || typeof input !== 'object' || Array.isArray(input)) throw new Error('Invalid tracker profile.');
  if (input.singleBatch != null && typeof input.singleBatch !== 'boolean') throw new Error('singleBatch must be boolean.');
  if (input.paths != null && (typeof input.paths !== 'object' || Array.isArray(input.paths))) throw new Error('Invalid snapshot paths.');
  const singleBatch = input.singleBatch === true, paths = { ...defaultPaths, ...input.paths };
  for (const key of Object.keys(paths)) if (!Object.hasOwn(defaultPaths, key)) throw new Error('Unknown snapshot path key.');
  if (singleBatch) { delete paths.supplement; delete paths.supplementManifest; }
  for (const value of Object.values(paths))
    if (typeof value !== 'string' || !value || value.includes('\0') || path.isAbsolute(value) || path.win32.isAbsolute(value)) throw new Error('Snapshot paths must be project-relative files.');
  const from = input.from ?? '2025-12-05', to = input.to ?? '2026-12-05';
  inclusiveCalendarDays(from, to);
  const fallbackMainTarget = input.fallbackMainTarget ?? 5630, fallbackSupplementTarget = singleBatch ? 0 : input.fallbackSupplementTarget ?? 34;
  if (![fallbackMainTarget, fallbackSupplementTarget].every(n => Number.isInteger(n) && n >= 0)) throw new Error('Invalid fallback stock targets.');
  return { singleBatch, from, to, fallbackMainTarget, fallbackSupplementTarget, paths };
}
export function resolveSnapshotPath(root, relative) {
  if (typeof relative !== 'string' || path.isAbsolute(relative) || path.win32.isAbsolute(relative)) throw new Error('Snapshot paths must be project-relative files.');
  const resolved = path.resolve(root, relative), within = path.relative(path.resolve(root), resolved);
  if (!within || within === '..' || within.startsWith('..' + path.sep) || path.isAbsolute(within)) throw new Error('Snapshot path escapes the project root.');
  return resolved;
}
async function containedFile(root, file) {
  const within = path.relative(path.resolve(root), path.resolve(file));
  if (!within || within === '..' || within.startsWith('..' + path.sep) || path.isAbsolute(within)) throw Object.assign(new Error('Snapshot path escapes the project root.'), { code: 'ERR_TRACKER_PATH' });
  const [actualRoot, actualFile] = await Promise.all([fs.realpath(root), fs.realpath(file)]);
  const actualWithin = path.relative(actualRoot, actualFile);
  if (!actualWithin || actualWithin === '..' || actualWithin.startsWith('..' + path.sep) || path.isAbsolute(actualWithin)) throw Object.assign(new Error('Snapshot link escapes the project root.'), { code: 'ERR_TRACKER_PATH' });
  return actualFile;
}
export async function loadProfile(root, configFile) {
  const file = await containedFile(root, path.resolve(root, configFile));
  const profile = normalizeProfile(JSON.parse(decodeText(await fs.readFile(file))));
  for (const relative of Object.values(profile.paths)) resolveSnapshotPath(root, relative);
  return profile;
}
export function inclusiveCalendarDays(from, to) {
  const parse = value => {
    if (!/^\d{4}-\d{2}-\d{2}$/.test(value)) throw new Error('Invalid calendar date.');
    const time = Date.parse(`${value}T00:00:00Z`);
    if (!Number.isFinite(time) || new Date(time).toISOString().slice(0, 10) !== value) throw new Error('Invalid calendar date.');
    return time;
  };
  const first = parse(from), last = parse(to);
  if (last < first) throw new Error('Reversed calendar range.');
  return (last - first) / 86400000 + 1;
}
export function decodeText(bytes) {
  if (bytes[0] === 0xff && bytes[1] === 0xfe) {
    if ((bytes.length - 2) % 2) throw new Error('Incomplete UTF-16 text.');
    return bytes.subarray(2).toString('utf16le');
  }
  if (bytes[0] === 0xfe && bytes[1] === 0xff) {
    if ((bytes.length - 2) % 2) throw new Error('Incomplete UTF-16 text.');
    return Buffer.from(bytes.subarray(2)).swap16().toString('utf16le');
  }
  return bytes.subarray(bytes[0] === 0xef && bytes[1] === 0xbb && bytes[2] === 0xbf ? 3 : 0).toString('utf8');
}
export function safeText(value) {
  return String(value ?? '').replace(/[A-Za-z]:[\\/][^\r\n;]*/g, '[local path]')
    .replace(/((?:access[_ -]?token|api[_ -]?(?:key|secret)|password|authorization|request[_ -]?token)\s*[:=]\s*)[^\s;,]+/gi, '$1[redacted]')
    .replace(/[\r\n]+/g, ' ').slice(0, 260);
}
function summarize(state, manifest, fallbackTarget) {
  const items = getItems(state), members = manifest?.Members ?? [];
  const done = items.filter(item => completed.has(item.Status));
  const target = members.length ? members.filter(member => member.InitiallyEligible).length : fallbackTarget;
  return { status: state?.Status ?? 'queued', target, completed: done.length,
    withData: done.filter(item => Number(item.Candles) > 0).length,
    empty: done.filter(item => !Number(item.Candles)).length,
    short: done.filter(item => item.Status === 'completed_short_history').length,
    failed: items.filter(item => failed.has(item.Status)).length,
    held: items.filter(item => item.Status === 'identity_review').length,
    candles: done.reduce((sum, item) => sum + Number(item.Candles || 0), 0),
    updatedAt: state?.UpdatedAtUtc ?? null };
}
export function activeProcessPid(data = {}) {
  const pid = value => Number.isInteger(Number(value)) && Number(value) > 0 ? Number(value) : null;
  const workflow = data.workflow ?? {}, running = workflow.status === 'running';
  if (running && pid(workflow.child_process_id)) return pid(workflow.child_process_id);
  if (!terminal.has(workflow.status) && !stopped.has(workflow.status) && data.main?.Status === 'running' && pid(data.launch?.process_id)) return pid(data.launch.process_id);
  if ((running || String(workflow.status ?? '').startsWith('waiting')) && pid(workflow.process_id)) return pid(workflow.process_id);
  return null;
}
export function buildStatus(data = {}, now = Date.now()) {
  const profile = normalizeProfile(data.profile), singleBatch = profile.singleBatch;
  const mainMembers = data.mainManifest?.Members ?? [], supMembers = singleBatch ? [] : data.supplementManifest?.Members ?? [];
  const companies = Array.isArray(data.companies) ? data.companies : mainMembers.map(member => ({ ...instrument(member), backfill_eligible: member.SourceEligible, backfill_review_reason: member.SourceReviewReason }));
  const currentById = new Map(companies.map(row => [idOf(row), row]));
  const memberById = new Map([...mainMembers, ...supMembers].map(member => [idOf(instrument(member)), instrument(member)]));
  const mainItems = getItems(data.main), supItems = singleBatch ? [] : getItems(data.supplement);
  const mainEligible = new Set(mainMembers.filter(member => member.InitiallyEligible).map(member => idOf(instrument(member))));
  const eligible = companies.filter(row => row.backfill_eligible === true);
  const eligibleIds = new Set(eligible.map(idOf));
  const resolvedQueued = singleBatch ? 0 : eligible.filter(row => !mainEligible.has(idOf(row))).length;
  const supplementTarget = singleBatch ? 0 : supMembers.length || resolvedQueued || (companies.length ? 0 : profile.fallbackSupplementTarget);
  const main = summarize(data.main, data.mainManifest, profile.fallbackMainTarget), supplement = summarize(singleBatch ? null : data.supplement, singleBatch ? null : data.supplementManifest, supplementTarget);
  const target = eligible.length || (companies.length ? 0 : main.target + supplement.target);
  const itemById = new Map();
  for (const item of [...mainItems, ...supItems]) {
    const previous = itemById.get(item.InstrumentId);
    if (!previous || completed.has(item.Status) || !completed.has(previous.Status)) itemById.set(item.InstrumentId, item);
  }
  const done = [...itemById.values()].filter(item => completed.has(item.Status) && (!companies.length || eligibleIds.has(item.InstrumentId)));
  const errors = [...itemById.values()].filter(item => failed.has(item.Status));
  const active = [...supItems, ...mainItems].find(item => item.Status === 'in_progress');
  const describe = (item, stage) => {
    const row = currentById.get(item.InstrumentId) ?? memberById.get(item.InstrumentId) ?? {};
    const history = item.History ?? [], at = history.at(-1)?.AtUtc ?? item.VerifiedAtUtc ?? null;
    const manifest = stage === 'supplement' ? data.supplementManifest ?? data.mainManifest : data.mainManifest;
    return { id: item.InstrumentId, symbol: safeText(row.symbol || `#${item.InstrumentId}`), name: safeText(row.name), exchange: safeText(row.exchange),
      status: item.Status, candles: Number(item.Candles || 0), first: item.FirstDate ?? null, last: item.LastDate ?? null,
      requestedFrom: manifest?.From ?? profile.from, requestedTo: manifest?.To ?? profile.to, interval: 'day',
      lastVerifiedDate: completed.has(item.Status) || item.VerifiedAtUtc ? item.LastDate ?? null : null,
      windowProgressPercent: completed.has(item.Status) ? 100 : 0,
      windowStage: completed.has(item.Status) ? 'Whole daily request window verified' : 'Whole daily request window pending / awaiting verification',
      attempts: Number(item.Attempts || 0), reason: safeText(item.Error || row.backfill_review_reason), at, stage };
  };
  const stocks = companies.map(row => {
    const item = itemById.get(idOf(row));
    if (!singleBatch && item?.Status === 'identity_review' && row.backfill_eligible === true && !supItems.some(s => s.InstrumentId === idOf(row))) {
      return { ...describe(item, 'supplement'), status: 'queued', reason: 'Reviewed identity resolved; queued in the separate supplement.' };
    }
    return item ? describe(item, supItems.some(s => s.InstrumentId === item.InstrumentId) ? 'supplement' : 'main') :
      { id: idOf(row), symbol: safeText(row.symbol), name: safeText(row.name), exchange: safeText(row.exchange),
        status: row.backfill_eligible ? 'queued' : 'identity_review', candles: 0, attempts: 0, reason: safeText(row.backfill_review_reason), stage: row.backfill_eligible ? singleBatch ? 'main' : 'supplement' : 'review',
        requestedFrom: row.backfill_eligible ? data.mainManifest?.From ?? profile.from : null,
        requestedTo: row.backfill_eligible ? data.mainManifest?.To ?? profile.to : null, interval: 'day', lastVerifiedDate: null, windowProgressPercent: 0 };
  });
  const workflow = { status: data.workflow?.status ?? 'not_reported', stage: data.workflow?.stage ?? 'main', updatedAt: data.workflow?.updated_at_utc ?? null };
  let state = stopped.has(workflow.status) ? workflow.status : terminal.has(workflow.status) ? 'completed' :
    workflow.status === 'running' && verificationStages.has(workflow.stage) ? 'verifying' : stopped.has(main.status) ? main.status :
    stopped.has(supplement.status) ? supplement.status :
      supplement.status === 'running' ? 'fetching_supplement' : main.status === 'running' ? 'fetching_main' : main.status.startsWith('completed') && !singleBatch ? 'awaiting_continuation' : 'checking_saved_data';
  // A waiting workflow heartbeat is not a new collector checkpoint.
  const updatedAt = [main.updatedAt, supplement.updatedAt].filter(Boolean).sort().at(-1) ?? null;
  const from = data.mainManifest?.From ?? profile.from, to = data.mainManifest?.To ?? profile.to;
  const daysPerWindow = inclusiveCalendarDays(from, to);
  const latestConfirmedTradingDate = done.map(item => item.LastDate).filter(value => /^\d{4}-\d{2}-\d{2}$/.test(value ?? '')).sort().at(-1) ?? null;
  const activePid = activeProcessPid(data);
  return { generatedAt: new Date(now).toISOString(), from, to, state, singleBatch,
    dateProgress: { daysPerWindow, verifiedWindows: done.length, totalWindows: target, verifiedStockDays: done.length * daysPerWindow,
      totalStockDays: target * daysPerWindow, percent: target ? 100 * done.length / target : 0,
      basis: 'Verified requested calendar windows, including holidays; not expected candle counts or trading-session completeness. Each whole stock range is 0% until verified, then 100%.' },
    checkpointOnly: true, stale: state !== 'completed' && (!updatedAt || now - Date.parse(updatedAt) > 120000), updatedAt,
    overall: { target, completed: done.length, processed: done.length + errors.length, withData: done.filter(item => Number(item.Candles) > 0).length,
      empty: done.filter(item => !Number(item.Candles)).length, short: done.filter(item => item.Status === 'completed_short_history').length,
      failed: errors.length, candles: done.reduce((sum, item) => sum + Number(item.Candles || 0), 0),
      latestConfirmedTradingDate, unresolvedHolds: companies.length ? companies.filter(row => row.backfill_eligible === false).length : 17,
      resolvedQueued: supplementTarget, marketCaps: companies.filter(row => row.market_cap_inr_crore != null).length },
    main, supplement, workflow, current: active ? describe(active, supItems.includes(active) ? 'supplement' : 'main') : null,
    process: { pid: activePid, detected: data.process?.pid === activePid ? data.process.detected : null, note: 'PID existence only; command not verified by this tracker.' },
    recent: [...mainItems.map(item => describe(item, 'main')), ...supItems.map(item => describe(item, 'supplement'))]
      .filter(item => completed.has(item.status) || failed.has(item.status)).sort((a, b) => String(b.at ?? '').localeCompare(String(a.at ?? ''))).slice(0, 12),
    failures: [...mainItems.map(item => describe(item, 'main')), ...supItems.map(item => describe(item, 'supplement'))].filter(item => failed.has(item.status))
      .map(item => ({ ...item, from, to })),
    reviews: companies.filter(row => row.backfill_eligible === false).map(row => ({ id: idOf(row), symbol: safeText(row.symbol), exchange: safeText(row.exchange), reason: safeText(row.backfill_review_reason) })),
    retries: data.retries ?? [], warnings: data.warnings ?? [], stocks };
}
export function parseRetries(text) {
  return text.split(/\r?\n/).flatMap(line => {
    const match = /^SQL retry: ([A-Za-z ._-]+); number (-?\d+); next attempt (\d+)\/3; backoff (\d+)ms\.$/.exec(line.trim());
    return match ? [{ operation: match[1], number: Number(match[2]), attempt: Number(match[3]), backoffMs: Number(match[4]) }] : [];
  }).slice(-8).reverse();
}
async function tail(file, root) {
  if (!file) return '';
  let handle;
  try { const contained = await containedFile(root, path.resolve(root, file)); handle = await fs.open(contained, 'r'); const size = (await handle.stat()).size; const buffer = Buffer.alloc(Math.min(size, 65536)); await handle.read(buffer, 0, buffer.length, Math.max(0, size - buffer.length)); return buffer.toString('utf8'); }
  catch { return ''; } finally { await handle?.close(); }
}
export async function readSnapshot(root, profileInput = {}) {
  const warnings = [];
  const profile = normalizeProfile(profileInput);
  const files = Object.entries(profile.paths).map(([key, relative]) => [key, resolveSnapshotPath(root, relative)]);
  const data = Object.fromEntries(await Promise.all(files.map(async ([key, file]) => {
    try { return [key, JSON.parse(decodeText(await fs.readFile(await containedFile(root, file))))]; }
    catch (error) { if (error.code === 'ERR_TRACKER_PATH') throw error; if (error.code !== 'ENOENT') warnings.push(`${key} snapshot temporarily unreadable`); return [key, null]; }
  })));
  data.profile = profile;
  const pid = activeProcessPid(data); let detected = null;
  if (Number.isInteger(pid) && pid > 0) { try { process.kill(pid, 0); detected = true; } catch (error) { detected = error.code === 'ESRCH' ? false : null; } }
  data.process = { pid: pid > 0 ? pid : null, detected, note: 'PID existence only; command not verified by this tracker.' };
  data.retries = parseRetries(await tail(data.launch?.stdout, root)); data.warnings = warnings;
  return buildStatus(data);
}
export function requestHandler(snapshot, html) {
  return (request, response) => {
    response.setHeader('X-Content-Type-Options', 'nosniff'); response.setHeader('Cache-Control', 'no-store');
    if (!['GET', 'HEAD'].includes(request.method)) { response.writeHead(405, { Allow: 'GET, HEAD' }); response.end(); return; }
    const url = new URL(request.url, 'http://127.0.0.1');
    if (url.pathname === '/api/status') { response.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' }); response.end(request.method === 'HEAD' ? undefined : JSON.stringify(snapshot())); }
    else if (url.pathname === '/') { response.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' }); response.end(request.method === 'HEAD' ? undefined : html); }
    else { response.writeHead(404); response.end(); }
  };
}
async function main() {
  let port = 8790, root = path.resolve(scriptDirectory, '..'), configFile = null;
  for (let i = 2; i < process.argv.length; i++) { if (process.argv[i] === '--port') port = Number(process.argv[++i]); else if (process.argv[i] === '--root') root = path.resolve(process.argv[++i]); else if (process.argv[i] === '--config') { configFile = process.argv[++i]; if (!configFile) throw new Error('Supply a tracker profile JSON file.'); } else throw new Error('Usage: node scripts/daily-backfill-tracker.mjs [--port 8790] [--root project-directory] [--config project-relative-profile.json]'); }
  if (!Number.isInteger(port) || port < 1 || port > 65535) throw new Error('Invalid local port.');
  const profile = configFile ? await loadProfile(root, configFile) : normalizeProfile();
  const html = await fs.readFile(path.join(scriptDirectory, 'daily-backfill-tracker.html'), 'utf8');
  let cached = await readSnapshot(root, profile), refreshing = false;
  const timer = setInterval(async () => { if (refreshing) return; refreshing = true; try { cached = await readSnapshot(root, profile); } catch { cached = { ...cached, stale: cached.state !== 'completed', warnings: ['Tracker refresh failed; showing the last snapshot.'] }; } finally { refreshing = false; } }, 5000);
  const server = http.createServer(requestHandler(() => cached, html));
  server.listen(port, '127.0.0.1', () => console.log(`Read-only daily tracker: http://127.0.0.1:${port}/`));
  server.on('error', error => { clearInterval(timer); console.error(`Tracker could not listen (${error.code ?? 'error'}).`); process.exitCode = 1; });
}
if (process.argv[1] && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href) await main();
