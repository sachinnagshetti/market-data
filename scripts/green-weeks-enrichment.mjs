import fs from 'node:fs';
import path from 'node:path';
import { createHash } from 'node:crypto';
import { fileURLToPath } from 'node:url';

const PROJECT = 'D:/Dream Alpha/Market Data';
const TIJORI = 'D:/Dream Alpha/TijoriFinance';
const clean = value => String(value ?? '').trim();
const symbol = value => clean(value).toUpperCase();
const validIsin = value => /^[A-Z]{2}[A-Z0-9]{10}$/.test(symbol(value));
const positive = value => typeof value === 'number' && Number.isFinite(value) && value > 0;
const distinct = values => [...new Set(values)];

export function capGroup(value) {
  if (!positive(value)) return 'unknown';
  if (value >= 100000) return 'large';
  if (value >= 20000) return 'mid';
  if (value >= 2000) return 'small';
  return 'micro';
}

/** RFC4180-style parser; reference company names can contain quoted commas. */
export function parseCsv(text) {
  const records = [];
  let row = [], field = '', quoted = false;
  for (let i = 0; i < text.length; i++) {
    const ch = text[i];
    if (ch === '"') {
      if (quoted && text[i + 1] === '"') { field += '"'; i++; }
      else quoted = !quoted;
    } else if (ch === ',' && !quoted) { row.push(field.trim()); field = ''; }
    else if ((ch === '\n' || ch === '\r') && !quoted) {
      if (ch === '\r' && text[i + 1] === '\n') i++;
      row.push(field.trim());
      if (row.some(Boolean)) records.push(row);
      row = []; field = '';
    } else field += ch;
  }
  if (quoted) throw new Error('Unclosed quoted CSV field.');
  if (field || row.length) { row.push(field.trim()); if (row.some(Boolean)) records.push(row); }
  const headers = (records.shift() ?? []).map(x => x.replace(/^\uFEFF/, '').trim());
  return records.map(values => Object.fromEntries(headers.filter(Boolean).map((h, i) => [h, values[i] ?? ''])));
}

function indexAdd(index, key, value) {
  if (!key || !validIsin(value)) return;
  if (!index.has(key)) index.set(key, new Set());
  index.get(key).add(symbol(value));
}

function compactSlug(stock) {
  const url = new URL(stock.tijori_url);
  if (!['www.tijorifinance.com', 'tijorifinance.com'].includes(url.hostname)) throw new Error('Unexpected Tijori company URL.');
  const match = url.pathname.match(/^\/company\/([^/]+)\/?$/);
  if (!match) throw new Error('Invalid Tijori company URL.');
  return decodeURIComponent(match[1]);
}

function rawCap(row) {
  if (Object.hasOwn(row, 'market_cap_inr_crore')) return row.market_cap_inr_crore;
  const keys = Object.keys(row).filter(key => key.replace(/<[^>]*>/g, '').replace(/\s+/g, ' ').trim().toLowerCase() === 'market capitalizationcr'
    || key.replace(/<[^>]*>/g, '').replace(/\s+/g, ' ').trim().toLowerCase() === 'market capitalization cr');
  if (keys.length !== 1) throw new Error(`Cannot identify market-cap field for ${row.slug}.`);
  return row[keys[0]];
}

function olderCap(company, referenceIsins = []) {
  const metadata = company.market_cap_metadata ?? {};
  const explicitUnit = metadata.unit === 'INR crore'
    || (metadata.source_measurement?.unit === 'INR' && metadata.source_measurement?.scale === 10000000);
  const anchor = symbol(metadata.frozen_isin_anchor);
  const referenceAnchor = distinct(referenceIsins).length === 1 && referenceIsins[0] === symbol(company.isin)
    && symbol(metadata.source_symbol) === symbol(company.symbol);
  const identityOkay = validIsin(company.isin) && (anchor === symbol(company.isin) || (!anchor && referenceAnchor)) && !metadata.identity_review_reason;
  if (!positive(company.market_cap_inr_crore) || !explicitUnit || !identityOkay || !metadata.source_sha256 || !metadata.source_file) return null;
  return {
    value: company.market_cap_inr_crore,
    metadata: {
      ...metadata,
      status: 'older_saved_value_available',
      is_older_saved_value: true,
      observation_date: metadata.observation_date ?? null,
      revalidated_isin_anchor: symbol(company.isin),
      identity_revalidation: anchor ? 'existing_frozen_isin_anchor' : 'exact_saved_source_symbol_plus_exchange_cash_reference_isin',
      provenance_basis: 'Attributed saved value retained from the hashed company universe; original snapshot is not re-read by this enrichment.',
      cohort_basis: 'saved_cap_snapshot_not_historical_signal_date'
    }
  };
}

/** Pure transformation exported separately so identity decisions have fixture tests. */
export function enrichFromSavedData({ universe, screener, raw, nseEquities = [], nseSme = [], upstoxBse = [], upstoxNse = [], sources = [] }) {
  if (!Array.isArray(universe) || !Array.isArray(screener?.stocks) || !Array.isArray(raw?.data)) throw new Error('Invalid saved source shapes.');
  if (screener.market_cap?.currency !== 'INR' || screener.market_cap?.unit !== 'crore') throw new Error('Screener market-cap unit must explicitly be INR crore.');
  if (screener.result_count !== screener.stocks.length || screener.source_total_results !== screener.stocks.length || screener.data_quality?.status !== 'complete') throw new Error('Screener pagination/completeness is not certified.');
  if (raw.data.length !== screener.stocks.length) throw new Error('Raw and compact screener row counts differ.');

  const byIsin = new Map(), bseIsins = new Map(), nseIsins = new Map(), nseFallbackIsins = new Map();
  const instrumentIds = new Set();
  for (const company of universe) {
    if (!Number.isInteger(company.instrument_id) || company.instrument_id <= 0 || instrumentIds.has(company.instrument_id)) throw new Error('Universe has invalid or duplicate stable instrument IDs.');
    instrumentIds.add(company.instrument_id);
    if (validIsin(company.isin)) {
      const key = symbol(company.isin);
      if (!byIsin.has(key)) byIsin.set(key, []);
      byIsin.get(key).push(company);
    }
  }
  for (const row of upstoxBse) if (row.segment === 'BSE_EQ') indexAdd(bseIsins, clean(row.exchange_token), row.isin);
  for (const row of [...nseEquities, ...nseSme]) indexAdd(nseIsins, symbol(row.SYMBOL), row['ISIN NUMBER'] ?? row.ISIN_NUMBER);
  for (const row of upstoxNse) if (row.segment === 'NSE_EQ') indexAdd(nseFallbackIsins, symbol(row.trading_symbol), row.isin);
  // Official equity/SME lists distinguish ordinary equity from bonds that may reuse
  // an issuer label in the wider broker master. Use that list first when present.
  for (const [key, values] of nseFallbackIsins) if (!nseIsins.has(key)) nseIsins.set(key, values);

  const compactBySlug = new Map();
  for (const row of screener.stocks) {
    const slug = compactSlug(row);
    if (compactBySlug.has(slug) || !positive(row.market_cap_inr_crore)) throw new Error('Duplicate company slug or invalid screener cap.');
    compactBySlug.set(slug, row);
  }
  const matches = [], unmatched = [], conflicts = [], warnings = [], candidates = new Map(), rawSlugs = new Set();
  const sourceReceipt = suffix => sources.find(x => x.path.replaceAll('\\', '/').endsWith(suffix));

  for (const row of raw.data) {
    const slug = clean(row.slug), compact = compactBySlug.get(slug);
    if (!compact || rawSlugs.has(slug) || rawCap(row) !== compact.market_cap_inr_crore) throw new Error(`Raw/compact cap or identity mismatch for ${slug}.`);
    rawSlugs.add(slug);
    const sourceRow = { slug, name: row.name, source_symbol: clean(row['nse symbol']), bse_scripcode: clean(row.scripcode), market_cap_inr_crore: compact.market_cap_inr_crore };
    const bse = [...(bseIsins.get(clean(row.scripcode)) ?? [])];
    const nse = [...(nseIsins.get(symbol(row['nse symbol'])) ?? [])];
    let chosen, method;
    if (bse.length > 1) {
      conflicts.push({ ...sourceRow, reason: 'ambiguous_bse_code_isin', bse_reference_isins: bse });
      continue;
    }
    if (bse.length === 1) {
      chosen = bse[0]; method = 'bse_scripcode_to_saved_isin_to_unique_universe';
      if (nse.some(isin => isin !== chosen)) warnings.push({ ...sourceRow, reason: 'raw_nse_label_points_to_different_isin_bse_anchor_retained', chosen_isin: chosen, nse_reference_isins: nse });
    } else if (nse.length === 1) {
      chosen = nse[0]; method = 'exact_source_nse_symbol_to_saved_reference_isin_to_unique_universe';
    } else if (nse.length > 1) {
      conflicts.push({ ...sourceRow, reason: 'ambiguous_nse_symbol_isin', nse_reference_isins: nse });
      continue;
    } else {
      unmatched.push({ ...sourceRow, reason: 'no_corroborated_saved_security_identifier' });
      continue;
    }
    const selected = byIsin.get(chosen) ?? [];
    if (selected.length !== 1) {
      const target = { ...sourceRow, chosen_isin: chosen, reason: selected.length === 0 ? 'referenced_isin_absent_from_frozen_universe' : 'referenced_isin_ambiguous_in_frozen_universe' };
      (selected.length > 1 ? conflicts : unmatched).push(target);
      continue;
    }
    const company = selected[0];
    const match = {
      ...sourceRow,
      instrument_id: company.instrument_id,
      symbol: company.symbol,
      exchange: company.exchange,
      isin: chosen,
      match_method: method,
      bse_reference_isin: bse[0] ?? null,
      nse_reference_isins: nse,
      tijori_url: compact.tijori_url,
      segment: compact.segment ?? null
    };
    if (!candidates.has(company.instrument_id)) candidates.set(company.instrument_id, []);
    candidates.get(company.instrument_id).push(match);
  }

  const companies = universe.map(company => {
    const proposed = candidates.get(company.instrument_id) ?? [];
    if (proposed.length === 1) {
      const match = proposed[0]; matches.push(match);
      return {
        ...company,
        market_cap_inr_crore: match.market_cap_inr_crore,
        cap_group: capGroup(match.market_cap_inr_crore),
        market_cap_metadata: {
          status: 'fresh_saved_screener_value_available',
          source: 'Tijori Finance saved screener',
          source_url: screener.source_url,
          source_file: sourceReceipt('/latest.json')?.path ?? null,
          source_sha256: sourceReceipt('/latest.json')?.sha256 ?? null,
          raw_source_file: sourceReceipt('/source.json')?.path ?? null,
          raw_source_sha256: sourceReceipt('/source.json')?.sha256 ?? null,
          source_field: 'stocks[].market_cap_inr_crore',
          raw_source_field: 'Market Capitalization Cr',
          source_symbol: match.source_symbol,
          source_bse_scripcode: match.bse_scripcode,
          source_company_slug: match.slug,
          tijori_url: match.tijori_url,
          source_segment: match.segment,
          captured_at: screener.captured_at ?? null,
          observation_date: screener.market_cap.observation_date ?? null,
          unit: 'INR crore',
          source_measurement: { unit: 'INR', scale: 10000000, currency: 'INR' },
          identity_match: match.match_method,
          frozen_isin_anchor: match.isin,
          bse_reference_isin: match.bse_reference_isin,
          nse_reference_isins: match.nse_reference_isins,
          is_older_saved_value: false,
          cohort_basis: 'saved_cap_snapshot_not_historical_signal_date'
        }
      };
    }
    if (proposed.length > 1) {
      conflicts.push({ instrument_id: company.instrument_id, symbol: company.symbol, reason: 'multiple_screener_rows_match_one_security', candidates: proposed });
      return { ...company, market_cap_inr_crore: null, cap_group: 'unknown', market_cap_metadata: { status: 'needs_identity_review', unit: 'INR crore', observation_date: null, reason: 'multiple_screener_rows_match_one_security', prior_saved_metadata: company.market_cap_metadata ?? null } };
    }
    const referenceIsins = company.exchange === 'BSE'
      ? [...(bseIsins.get(clean(company.exchange_token)) ?? [])]
      : [...(nseIsins.get(symbol(company.symbol)) ?? [])];
    const prior = olderCap(company, referenceIsins);
    if (prior) return { ...company, market_cap_inr_crore: prior.value, cap_group: capGroup(prior.value), market_cap_metadata: prior.metadata };
    return {
      ...company,
      market_cap_inr_crore: null,
      cap_group: 'unknown',
      market_cap_metadata: {
        status: company.market_cap_inr_crore != null ? 'older_saved_value_needs_unit_or_identity_review' : 'not_available_in_saved_sources',
        observation_date: null,
        unit: 'INR crore',
        prior_saved_metadata: company.market_cap_metadata ?? null
      }
    };
  });
  const stats = {
    total: companies.length,
    screener_rows: screener.stocks.length,
    fresh_caps: matches.length,
    older_caps: companies.filter(x => x.market_cap_metadata.is_older_saved_value).length,
    unknown_caps: companies.filter(x => x.cap_group === 'unknown').length,
    eligible_companies: companies.filter(x => x.backfill_eligible === true).length,
    identity_holds: companies.filter(x => x.backfill_eligible !== true).length,
    cap_groups: Object.fromEntries(['large', 'mid', 'small', 'micro', 'unknown'].map(group => [group, companies.filter(x => x.cap_group === group).length])),
    match_methods: Object.fromEntries(distinct(matches.map(x => x.match_method)).map(method => [method, matches.filter(x => x.match_method === method).length])),
    unmatched_screener_rows: unmatched.length,
    conflicting_screener_rows: conflicts.length,
    warning_count: warnings.length,
    screener_captured_at: screener.captured_at ?? null,
    market_cap_observation_date: screener.market_cap.observation_date ?? null
  };
  return { companies, sources, review: { matches, unmatched, conflicts, warnings }, stats };
}

export function enrichCompanies({
  universePath = `${PROJECT}/Data/Stocks/nse-bse-companies-current.json`,
  screenerPath = `${TIJORI}/Data/Tijori screener queries/market-capitalization-greater-than-500/latest.json`,
  rawPath = `${TIJORI}/.work/screeners/2026-12-05T18-55-55-027Z/source.json`,
  referenceDir = `${PROJECT}/Data/Stocks/reference/20261205`
} = {}) {
  const sources = [];
  const read = sourcePath => {
    const bytes = fs.readFileSync(sourcePath);
    sources.push({ path: path.resolve(sourcePath), sha256: createHash('sha256').update(bytes).digest('hex'), bytes: bytes.length });
    return bytes.toString('utf8').replace(/^\uFEFF/, '');
  };
  return enrichFromSavedData({
    universe: JSON.parse(read(universePath)),
    screener: JSON.parse(read(screenerPath)),
    raw: JSON.parse(read(rawPath)),
    nseEquities: parseCsv(read(path.join(referenceDir, 'nse-equities.csv'))),
    nseSme: parseCsv(read(path.join(referenceDir, 'nse-sme.csv'))),
    upstoxBse: JSON.parse(read(path.join(referenceDir, 'upstox-BSE.json'))),
    upstoxNse: JSON.parse(read(path.join(referenceDir, 'upstox-NSE.json'))),
    sources
  });
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const options = {};
  const names = { '--output': 'output', '--universe': 'universePath', '--screener': 'screenerPath', '--raw': 'rawPath', '--references': 'referenceDir' };
  for (let i = 2; i < process.argv.length; i += 2) {
    const name = names[process.argv[i]];
    if (!name || !process.argv[i + 1]) throw new Error('Usage: node green-weeks-enrichment.mjs --output <query-folder> [--universe file] [--screener file] [--raw file] [--references folder]');
    options[name] = process.argv[i + 1];
  }
  const result = enrichCompanies(options);
  if (options.output) {
    fs.mkdirSync(options.output, { recursive: true });
    for (const [name, value] of Object.entries({ 'companies.json': result.companies, 'enrichment-review.json': { stats: result.stats, ...result.review }, 'enrichment-sources.json': result.sources })) {
      fs.writeFileSync(path.join(options.output, name), JSON.stringify(value, null, 2) + '\n', { flag: 'wx' });
    }
  }
  console.log(JSON.stringify(result.stats, null, 2));
}
