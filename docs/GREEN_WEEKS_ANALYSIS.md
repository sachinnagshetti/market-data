# Four-green-week local research

This is a separate, read-only analysis of saved Zerodha daily candles. It does not use the legacy Excel strategy's best-future-price output. It changes no SQL schema, candles, cap source artifacts, acquisition settings or announcement imports.

The saved studies distinguish **Query 1's unordered price range**, **Query 2's ordered historical maximum fall with ending returns**, and **Query 3's maximum future daily High versus week-four close**. Earlier studies are preserved rather than silently relabelled.

The latest requested future measure is `100*(maximum future daily High / fourth-green-week Close - 1)`. Its window excludes the signal date and includes observed sessions only through the signal date plus 3/6/12 calendar months; a non-trading anniversary uses the last session before it, never a later session. The entire anniversary must be within the frozen cutoff before the outcome is mature. Full observed-session coverage is required. The reference close, highest future price/date and exact future window are saved. A best future price below the reference remains a negative percentage; it is not clamped to zero. This is a price reached within the period, not an assumed trade executed at that peak.

Future gains now default to separate `(0,10]`, `(10,20]`, `(20,30]`, `(30,40]`, `(40,50]`, `>50` bands, with exactly zero separate. The visible labels use **above 10–20%**, rather than 11–20%, so fractional changes such as 10.5% remain covered. Older target-mode URLs cannot restore cumulative target columns in the updated UI templates. Negative price changes have corresponding magnitude bands.

Create the peak study from a prior verified frozen query:

```powershell
& .\scripts\Invoke-Dotnet.ps1 build KiteConnectSample/KiteConnectSample.csproj -c Release --artifacts-path .work/green-weeks-peak-build
node scripts/green-weeks-query.mjs --from-query "Data/Queries/<source-query>" --future-metric peak_from_signal_close --dll ".work/green-weeks-peak-build/bin/KiteConnectSample/release/KiteConnectSample.dll"
```

`future_metric=ending_return` retains the older next-session-open to horizon-ending-close calculation. Its calendar endpoint is based on entry plus months and rolls to the next observed session. That measure and its maximum-upside path statistic must not be relabelled as the new signal-close-referenced, anniversary-bounded future peak.

For the ordered-fall study, the high must be on a strictly earlier trading date than the low. Maximum fall is `100*(earlier high-later low)/earlier high`, maximized over all ordered daily pairs in the trailing 3/6/12-month window. Same-day high/low order is unknown from daily OHLC and is excluded. A later low of 60 after a peak of 100 is a 40% fall. Zero means no positive fall between strictly ordered daily observations.

Past maximum falls are grouped into **0–10%, 10–20%, 20–30%, 30–40%, 40–50%, >50%**. The first interval includes zero and 10; later intervals exclude their lower bound and include their upper bound; the final interval is greater than 50 and no greater than 100. These groups do not overlap. Every complete historical observation belongs to one band.

For complete windows sharing an ending date, `maximum fall over 3 months ≤ maximum fall over 6 months ≤ maximum fall over 12 months`. The longer period can introduce an earlier, larger decline. A stock in the 30–40% six-month band may therefore be in the >50% one-year band. Equal band membership across lookbacks is not guaranteed, and historical conditional return percentages need not be monotonic.

Create the ordered-fall study from a prior frozen input without SQL or provider access:

```powershell
& .\scripts\Invoke-Dotnet.ps1 build KiteConnectSample/KiteConnectSample.csproj -c Release --artifacts-path .work/green-weeks-drawdown-build
node scripts/green-weeks-query.mjs --from-query "Data/Queries/<source-query>" --past-metric ordered_drawdown --dll ".work/green-weeks-drawdown-build/bin/KiteConnectSample/release/KiteConnectSample.dll"
```

The ordered-fall engine produces 324 comparison cells (six cap views × three lookbacks × six fall bands × three holding periods). New outputs include dated peak/trough attribution, an all-event nesting audit and a comparison proving unchanged signal and forward-outcome records against the source study. Legacy mode retains its 270 cumulative-range cells. The definitions below describe that original range mode wherever they refer to a range threshold; drawdown mode uses the disjoint bands above instead.

Open `Open-Green-Weeks.cmd` from the project root, or run `scripts/Start-GreenWeeksDashboard.ps1`. The local GET/HEAD-only server binds `127.0.0.1:8791` and lists saved queries. It has no public deployment, broker connection or query-execution API. Assets are bundled; no chart CDN is needed. Use `-NoBrowser` to start/reuse the server without opening a window, or `-Port` if another service owns the default port. A query's dashboard lives in its `ui/` directory and uses the parent JSON/CSV results.

## Create and reproduce queries

Build into an isolated output directory so running collectors/importers retain their binaries:

```powershell
& .\scripts\Invoke-Dotnet.ps1 build KiteConnectSample/KiteConnectSample.csproj -c Release --artifacts-path .work/green-weeks-build
node scripts/green-weeks-query.mjs
```

The default study uses signal dates 2024-03-01–2026-09-30 and frozen price bounds 2023-12-05–2026-12-04. An optional `--config <json>` can change the title, original request, date bounds and bootstrap seed/draw count. The strategy definitions, cap boundaries, 3/6/12-month periods and 10/20/30/40/50% range thresholds are fixed by this engine. Different strategies require another implementation and version; editing the description does not change the mathematics.

Every invocation reserves a fresh `Data/Queries/query-NNN-YYYY-MM-DD_HH-mm-ss-IST` folder under a short-lived exclusive allocator file. It retains failed runs rather than overwriting or recycling them. If a crash leaves the numbering lock, inspect its recorded PID and actual process before archiving only a verified dead owner's lock. Never remove live locks.

Reproduce from an existing completed query without reading live SQL or original external paths:

```powershell
node scripts/green-weeks-query.mjs --from-query "D:\Dream Alpha\Market Data\Data\Queries\<prior-query>"
```

The replay verifies the prior recursive manifest, copies immutable input prices/companies/source receipts into a new numbered folder and calculates with the currently built engine. Compare implementation hashes before claiming the same engine version. With unchanged semantic inputs and implementation, events, cells and coverage are deterministic; run metadata and timestamps differ. Original files and previous results remain intact.

The noninteractive .NET interface is `--analyse-green-weeks <prepared-query-directory>`. It reads `query.json` and `companies.json`; on first use it acquires the existing exclusive candle acquisition OS lease, verifies stable SQL IDs/exchanges/symbols/tokens, extracts SELECT-only OHLC rows and checks scoped source counts/checksums before and after. It then releases that lease and calculates entirely offline. No whole-database idle claim, SQL fixture or DBCC is needed; the independent announcement writer can continue. A verified snapshot is reusable only with its original company bytes and declared price bounds.

## Definitions

- Week: Monday–Friday, using each exchange's observed saved sessions. Each week must be complete relative to that observed calendar. Holidays shift the first/last trading day. Special weekend sessions do not form weekly signal candles, but remain actual sessions for price ranges, entry and forward returns.
- Signal: close above open for four adjacent completed weeks. Emit at week four only; a non-green, incomplete or missing week resets the streak. A longer streak does not generate rolling additional signals. The combined first-open/fourth-close return is reported separately.
- Past range: trailing calendar months through signal date, inclusive, `100*(max daily high-min daily low)/min daily low`. Require full observed-session coverage. The ≤10/20/30/40/50% filters overlap.
- Entry: first observed exchange session after the signal, at its open. A missing stock candle on that session is a missing entry, not permission to delay entry until a convenient later date.
- Exit: first observed exchange session on/after entry plus 3/6/12 calendar months (month-end clipping as calendar arithmetic requires), at its close. Missing endpoints or intermediate observed sessions remain explicit. An anniversary beyond the snapshot is pending.
- Ending return: `100*(exit close/entry open-1)`. Maximum favourable/adverse excursions use highest high/lowest low from entry through exit; drawdown is the maximum close-to-later-close decline. No additional corporate-action adjustment, ordinary-dividend reinvestment, brokerage, taxes or slippage is applied.
- Saved histogram resolution: positive/negative magnitudes use `(0,5]`, `(5,10]`, …, `(195,200]`, `>200`. The dashboard's simple view combines these into `(0,10]`, `(10,20]`, `(20,30]`, `(30,40]`, `(40,50]`, `>50`, with paired gain/loss counts and percentages for each forward holding period. A detail toggle retains the original five-point buckets through 200% and above. Exactly zero is separate. Counts and percentages use mature outcomes only. A positive-price unlevered loss cannot exceed 100%.
- Primary overview: separate 3-, 6- and 12-month matrices show disjoint gain bands for the query's explicitly selected future measure. Counts and historical percentages always use that cell's completed-outcome denominator. Earlier UI revisions included overlapping ≥10/20/30/40/50 and >50 targets; those remain in historical receipts and statistical fields, but are not the updated primary display.
- Baseline: all complete weekly endpoints on the same dates as each cell's mature pattern signals, in the same cap group, satisfying the same range and maturity rules, without requiring green weeks. Pattern observations may also appear in controls. Controls are pooled, not reweighted to equal per-date counts.

The calendar is inferred from the saved exchange-wide rows. It is not independent certification of every official exchange session. Strict observed-session coverage excludes some illiquid/suspended or incomplete histories; missing days are never forward-filled. Current universe membership and saved cap cohorts introduce retrospective selection and survivorship bias.

## Market-cap provenance

All 5,681 saved identities stay in the enriched list; candle-empty companies and 17 identity holds remain separate from included histories. Fresh saved Tijori screen caps have explicit INR crore units and capture time but unknown actual observation date. BSE scripcode-to-saved-ISIN and corroborated exact NSE reference-symbol-to-ISIN mappings take precedence over generic string matching. A conflicting NSE label cannot displace an anchored BSE company. Unsupported symbols remain Unknown; original attributable caps are fallback values only.

Custom groups in INR crore: large ≥100,000; mid ≥20,000 and <100,000; small ≥2,000 and <20,000; micro >0 and <2,000; Unknown otherwise. They are saved snapshot groups, not official AMFI classification or historical cap eligibility. Every attributed cap retains file/hash, capture time, unknown observation date and identity method. Exclusions/conflicts and the original screener rows are preserved.

## Results and verification

Each query preserves query/implementation/source provenance, the hashed compressed OHLC snapshot, enriched companies, events, per-horizon outcomes, 270 aggregate comparison cells, coverage and findings. CSVs contain events, outcomes, cells, histograms, companies and company coverage. The recursive manifest seals results, UI, source copies and implementation copies; mutable run status is deliberately excluded.

The saved any-positive-return frequencies have 95% percentile intervals from 2,000 fixed-seed whole-stock bootstrap draws. They preserve within-stock overlap but do not model common market dependence. These intervals do not apply to the specific target or gain-band percentages in the primary overview; separate intervals for those percentages have not been estimated. Cells with fewer than 30 mature occurrences or 10 companies are marked limited and excluded from strongest-comparison findings. Those findings additionally require a baseline with 30 observations and 10 companies. Year-by-year tables remain descriptive; no calibrated investment forecast or causal advantage is claimed.

Meaningful synthetic engine tests cover holidays, boundaries, streak resets, missing sessions, entry/exit dates, pending horizons, bins, caps and deterministic bootstrap. Saved results receive independent Node event-to-cell recomputation across all 270 cells and a separate streaming raw-price audit over selected stocks and all their streaks. Verification reports state their coverage; successful checks do not make unavailable histories complete.

Central navigation: `D:/Dream Alpha/Analysers/GREEN_WEEKS_ANALYSER.md`.
