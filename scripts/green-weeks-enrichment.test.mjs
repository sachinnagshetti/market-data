import test from 'node:test';
import assert from 'node:assert/strict';
import { capGroup, parseCsv, enrichFromSavedData } from './green-weeks-enrichment.mjs';

const ISIN_A = 'INE144J01027', ISIN_B = 'INE253B01015';
const company = (id, isin, extra = {}) => ({ instrument_id: id, symbol: `STOCK${id}`, name: `Company ${id}`, exchange: 'NSE', isin, market_cap_inr_crore: null, backfill_eligible: true, ...extra });
const source = (slug = 'one', extra = {}) => ({ name: 'Company 1', slug, scripcode: 500001, 'nse symbol': 'STOCK1', market_cap_inr_crore: 20000, ...extra });
function fixture({ companies = [company(1, ISIN_A)], rows = [source()], bse = [], nse = [], upstoxNse = [] } = {}) {
  return {
    universe: companies,
    raw: { data: rows },
    screener: {
      market_cap: { currency: 'INR', unit: 'crore', observation_date: null }, captured_at: '2026-12-05T18:55:56.009Z',
      result_count: rows.length, source_total_results: rows.length, data_quality: { status: 'complete' },
      stocks: rows.map(row => ({ stock_name: row.name, market_cap_inr_crore: row.market_cap_inr_crore, tijori_url: `https://www.tijorifinance.com/company/${row.slug}/` }))
    },
    upstoxBse: bse, nseEquities: nse, upstoxNse
  };
}

test('custom cap groups use exact positive INR crore boundaries', () => {
  assert.deepEqual([null, -1, 0, NaN, 499, 1999.99, 2000, 19999.99, 20000, 99999.99, 100000].map(capGroup),
    ['unknown', 'unknown', 'unknown', 'unknown', 'micro', 'micro', 'small', 'small', 'mid', 'mid', 'large']);
});

test('CSV parser preserves quoted commas, escaped quotes and trimmed headers', () => {
  assert.deepEqual(parseCsv('\uFEFFSYMBOL, NAME, ISIN NUMBER\r\nA,"A, \"\"Limited\"\"",INE144J01027\r\n'), [{ SYMBOL: 'A', NAME: 'A, "Limited"', 'ISIN NUMBER': ISIN_A }]);
});

test('BSE scripcode ISIN wins over a misleading generic NSE symbol', () => {
  const data = fixture({ companies: [company(1, ISIN_A, { symbol: 'CASTTECH', exchange: 'BSE' }), company(2, ISIN_B, { symbol: 'KALYANI-BE' })],
    rows: [source('cast-tech', { 'nse symbol': 'KALYANI' })],
    bse: [{ segment: 'BSE_EQ', exchange_token: '500001', isin: ISIN_A }], nse: [{ SYMBOL: 'KALYANI', 'ISIN NUMBER': ISIN_B }] });
  const result = enrichFromSavedData(data);
  assert.equal(result.companies[0].cap_group, 'mid');
  assert.equal(result.companies[1].market_cap_inr_crore, null);
  assert.equal(result.review.warnings.length, 1);
  assert.equal(result.review.matches[0].isin, ISIN_A);
});

test('NSE exact symbol is independently anchored to a saved ISIN, including BE aliases', () => {
  const result = enrichFromSavedData(fixture({ companies: [company(1, ISIN_A, { symbol: 'STOCK1-BE' })], nse: [{ SYMBOL: 'STOCK1', 'ISIN NUMBER': ISIN_A }] }));
  assert.equal(result.stats.fresh_caps, 1);
  assert.equal(result.review.matches[0].match_method, 'exact_source_nse_symbol_to_saved_reference_isin_to_unique_universe');
  assert.equal(result.companies[0].market_cap_metadata.observation_date, null);
  assert.equal(result.companies[0].market_cap_metadata.captured_at, '2026-12-05T18:55:56.009Z');
});

test('a symbol-only universe coincidence without reference corroboration stays Unknown', () => {
  const result = enrichFromSavedData(fixture());
  assert.equal(result.stats.fresh_caps, 0);
  assert.equal(result.companies[0].cap_group, 'unknown');
  assert.equal(result.review.unmatched[0].reason, 'no_corroborated_saved_security_identifier');
});

test('a known BSE ISIN absent from universe never falls through to a conflicting NSE stock', () => {
  const result = enrichFromSavedData(fixture({ companies: [company(2, ISIN_B, { symbol: 'STOCK1' })], bse: [{ segment: 'BSE_EQ', exchange_token: '500001', isin: ISIN_A }], nse: [{ SYMBOL: 'STOCK1', 'ISIN NUMBER': ISIN_B }] }));
  assert.equal(result.stats.fresh_caps, 0);
  assert.equal(result.review.unmatched[0].reason, 'referenced_isin_absent_from_frozen_universe');
});

test('conflicting saved NSE ISIN anchors are held for review', () => {
  const result = enrichFromSavedData(fixture({ nse: [{ SYMBOL: 'STOCK1', 'ISIN NUMBER': ISIN_A }, { SYMBOL: 'STOCK1', 'ISIN NUMBER': ISIN_B }] }));
  assert.equal(result.stats.fresh_caps, 0);
  assert.equal(result.review.conflicts[0].reason, 'ambiguous_nse_symbol_isin');
});

test('official ordinary-equity ISIN is not confused by an issuer bond label in the broker master', () => {
  const result = enrichFromSavedData(fixture({ nse: [{ SYMBOL: 'STOCK1', 'ISIN NUMBER': ISIN_A }], upstoxNse: [{ segment: 'NSE_EQ', trading_symbol: 'STOCK1', isin: ISIN_B }] }));
  assert.equal(result.stats.fresh_caps, 1);
  assert.equal(result.review.matches[0].isin, ISIN_A);
});

test('multiple screener companies reaching one instrument do not silently overwrite caps', () => {
  const result = enrichFromSavedData(fixture({ rows: [source('one'), source('two', { scripcode: 500002 })], bse: [{ segment: 'BSE_EQ', exchange_token: '500001', isin: ISIN_A }, { segment: 'BSE_EQ', exchange_token: '500002', isin: ISIN_A }] }));
  assert.equal(result.companies[0].cap_group, 'unknown');
  assert.equal(result.review.conflicts[0].reason, 'multiple_screener_rows_match_one_security');
});

test('unit- and identity-attributed older cap remains separately dated', () => {
  const metadata = { unit: 'INR crore', frozen_isin_anchor: ISIN_A, source_file: 'old.json', source_sha256: 'abc', captured_at: '2026-10-01T00:00:00Z', observation_date: null };
  const result = enrichFromSavedData(fixture({ rows: [], companies: [company(1, ISIN_A, { market_cap_inr_crore: 499, market_cap_metadata: metadata })] }));
  assert.equal(result.companies[0].cap_group, 'micro');
  assert.equal(result.companies[0].market_cap_metadata.is_older_saved_value, true);
  assert.equal(result.companies[0].market_cap_metadata.captured_at, metadata.captured_at);
  assert.equal(result.companies[0].market_cap_metadata.observation_date, null);
});

test('older unit or identity ambiguity cannot become a classified cap', () => {
  const result = enrichFromSavedData(fixture({ rows: [], companies: [company(1, ISIN_A, { market_cap_inr_crore: 4000, market_cap_metadata: { unit: 'INR crore', frozen_isin_anchor: ISIN_B, source_file: 'old.json', source_sha256: 'abc' } })] }));
  assert.equal(result.companies[0].market_cap_inr_crore, null);
  assert.equal(result.companies[0].cap_group, 'unknown');
});

test('older exact-symbol BSE attribution can be independently revalidated by scripcode ISIN', () => {
  const metadata = { unit: 'INR crore', frozen_isin_anchor: null, source_symbol: 'IDREAM', source_file: 'old.json', source_sha256: 'abc', observation_date: null };
  const result = enrichFromSavedData(fixture({ rows: [], companies: [company(1, ISIN_A, { exchange: 'BSE', exchange_token: 504375, symbol: 'IDREAM', market_cap_inr_crore: 12644, market_cap_metadata: metadata })], bse: [{ segment: 'BSE_EQ', exchange_token: '504375', isin: ISIN_A }] }));
  assert.equal(result.stats.older_caps, 1);
  assert.equal(result.companies[0].market_cap_metadata.identity_revalidation, 'exact_saved_source_symbol_plus_exchange_cash_reference_isin');
});

test('raw/compact disagreement and uncertified units fail instead of creating results', () => {
  const data = fixture(); data.screener.stocks[0].market_cap_inr_crore = 1234;
  assert.throws(() => enrichFromSavedData(data), /Raw\/compact cap/);
  const unit = fixture(); unit.screener.market_cap.unit = 'million';
  assert.throws(() => enrichFromSavedData(unit), /INR crore/);
});

test('duplicate universe IDs and ambiguous universe ISINs are rejected or held', () => {
  assert.throws(() => enrichFromSavedData(fixture({ companies: [company(1, ISIN_A), company(1, ISIN_B)] })), /duplicate/);
  const result = enrichFromSavedData(fixture({ companies: [company(1, ISIN_A), company(2, ISIN_A)], nse: [{ SYMBOL: 'STOCK1', 'ISIN NUMBER': ISIN_A }] }));
  assert.equal(result.stats.fresh_caps, 0);
  assert.equal(result.review.conflicts[0].reason, 'referenced_isin_ambiguous_in_frozen_universe');
});
