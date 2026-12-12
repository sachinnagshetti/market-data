# NSE-preferred stock JSON

Created 29 November 2026: [nse-bse-stocks.json](../Data/Stocks/nse-bse-stocks.json).

The file is a plain JSON array containing **5,684 broker-mapped company-share securities**: **3,231 NSE** and **2,453 BSE-only** entries. The total is based on captured references, rather than a 3,500-row cap. Mainboard, SME and institutional trading platform equity shares are included. Different share classes, such as DVR shares, remain separate securities.

| Field | Meaning |
|---|---|
| `instrument_id` | Stable local `MarketData.dbo.KiteInstruments.Id`. |
| `instrument_token` | Zerodha instrument token used by the Kite historical API. |
| `exchange_token` | Exchange security identifier; BSE scrip code for BSE rows. |
| `symbol` | Exact Kite trading symbol, including its series suffix when present. |
| `name` | Full exchange/reference company name where available. |
| `exchange` | Selected listing: NSE preferred, otherwise BSE. |
| `isin` | Security identity for cross-exchange de-duplication; null for three reviewed legacy exceptions. |
| `lot_size` | Lot size from the verified Kite master. |
| `tick_size` | Tick size from Kite, in the same price units as the existing collector. |

## Selection and identity

The source is the verified 122,895-row Kite instrument snapshot. Its NSE/BSE cash segments were matched against captured [Upstox instrument reference files](https://upstox.com/developer/api-documentation/instruments/) by exchange, exchange token and validated trading symbol. These primary broker references supply ISINs that Kite's CSV omits. The [official NSE mainboard and SME lists](https://www.nseindia.com/market-data/securities-available-for-trading) provide an additional identity/classification check.

An `EQ` label alone is insufficient: both brokers include bonds, funds and other instruments in cash-market data. The exporter selects ordinary company-share ISIN classes and recognised equity series, retains the two officially identified `IN9` DVR classes, and excludes funds/ETFs, indices, debt, rights, preference securities, partly paid instruments and trusts. Operating companies whose names contain words such as Fund or Trust are not excluded by name.

The same nonblank ISIN appears once. NSE is selected whenever that security has a validated NSE listing; **2,518 BSE cross-listings were removed**. The implementation never merges different shares merely because their issuer names match. Every ordinary-equity row in the current official NSE mainboard/SME files is represented: 3,217 records after excluding two rights entitlements. The exporter blocks a BSE fallback if an official NSE equity cannot be mapped.

BDR Buildcon's additional `IT` listing is retained. Its NSE-hosted [issuer filing identifies it as equity](https://nsearchives.nseindia.com/corporate/ixbrl/INTEGRATED_FILING_INDAS_156593_11052026113155_iXBRL_WEB.html). There are also 13 broker-mapped NSE equities outside the current official mainboard/SME CSVs: SKIL, UNIVAFOODS, IMPEXFERRO, CLCIND, CMICABLES, CEREBRAINT, RAJVIR, EDUCOMP, SECL, NAGAFERT, LASA, SELMC and BGLOBAL. Broker-master presence does not certify current tradability or legal listing status. This JSON is a data-fetch universe for the captured Kite master, not a certified register of every Indian issuer.

## Explicit review notes

- `ADSDIAG`, `CHASBRT` and `PUSHPIN` are retained through reviewed, exact BSE security-code identities. No NSE symbol or issuer counterpart was found in the captured references. Current ISINs are left null; historical issuer evidence is not presented as current ISIN or tradability confirmation.
- INTERARCH has an announced ISIN change from `INE00M901018` to `INE00M901026`, effective **30 November 2026**. The broker BOD reference already contains the new value. The explicit alias keeps one NSE record and records the timing difference; [NSE circular](https://nsearchives.nseindia.com/content/circulars/CML77622.pdf).
- Twenty-one official/broker series differences are recorded without changing the exact API symbol or inferring identity from issuer names.
- The official BSE listing web page returned HTTP 403 during research; it was not retried. BSE classification uses the primary broker ISIN reference plus the three visible exceptions.

The [manifest](../Data/Stocks/nse-bse-stocks.json.manifest.json) records policy, hashes and counts. The [review file](../Data/Stocks/nse-bse-stocks.json.review.json) retains exclusions, unmatched reference records, series differences and explicit exceptions. Raw references and HTTP/hash receipts are retained under `Data/Stocks/reference/20261129/`.

## Verification and reproduction

Eight focused exporter regression tests passed, covering NSE preference, distinct same-name share classes, non-stock exclusions, SME/DVR/IT equity, missing NSE mappings, nullable-ISIN exceptions, the scheduled ISIN alias, and index-token collisions. An independent construction produced the same counts. The final JSON has unique broker tokens and local IDs, 5,681 unique nonblank ISINs and no BSE entry sharing an ISIN with a selected NSE record.

Every exported ID, token, symbol, exchange, lot size and tick size was checked against the live SQL master: **zero mismatches**. The [independent verification receipt](verification/stock-universe-2026-11-29.json) records the output hash and unchanged empty candle tables. No SQL rows or price candles were changed by this export.

```powershell
& ./scripts/Invoke-Dotnet.ps1 run --project KiteConnectSample -- --export-stocks `
  'Data/Instruments/20261129T150510Z/instrument-keys.csv' `
  'Data/Stocks/reference/20261129' `
  'Data/Stocks/nse-bse-stocks.json'
```

The command uses captured files only. Generated files are replaced only when the existing producer/hash receipt matches; unrecognised files are protected from accidental overwrite.
