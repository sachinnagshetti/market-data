# Ordinary-company daily backfill

**12 December 2026 latest sync running:** SQL is already saved through4December2026, so the user-requested sync through yesterday uses **5–11 December 2026 inclusive IST**, day candles. A fresh-master check resolved stale keys/series before the current run: the unchanged original5,681 security memberships now have5,654 verified eligible mappings and27 explicit holds. Current versioned artifact: `Data/Stocks/nse-bse-companies-20261212-current.json`; the original consumer and older completed batches remain immutable. [Live tracker](http://127.0.0.1:8790/), [current frozen plan](../.work/daily-sync-20261205_20261211-current-20261212/plan.json), [workflow](../Data/Backfills/completion-20261205_20261211-current-20261212/status.json). Collector7948 started11:47:44IST; completion16392 will verify SQL and run integrity after collection. Current PIDs/counts require live checks.

The initial attempt retained100 valid completed windows/489 candles and four invalid-key failures under `.work/daily-sync-20261205_20261211`; it was stopped for agent identity maintenance, not by a user pause. All written identities rechecked against fresh references and remain eligible. The new reviewed batch uses the same dates and safely upserts those rows before continuing; it does not erase the first attempt. Both fresh checksum backups are retained. The original3,136,801 older candles retained their baseline checksum before restart; SQL metadata import preserved all candle counts/history and leaves old series IDs intact. Four current public captures and the existing C# exporter validate exact ISIN membership. No TrueData acquisition, schema change or schedule was added.

The requested5–6December dates are a weekend, so normal5-bar weekday responses beginning7December may be labelled `completed_short_history` by the existing calendar-boundary classifier. This label alone does not demonstrate a missing exchange session. The tracker separates verified request windows from actual candles and last returned date. The refreshed run's final verification remains pending while acquisition is active.

**New earlier range running, 6 December 2026:** the user requested 5 December 2023 through 5 December 2024. Preflight SQL confirmed existing data on 4 and 5 December 2024, so the new nonoverlapping request is **5 December 2023 through 3 December 2024 inclusive IST**, using the same 5,664 eligible identities and 17 explicit holds. Collector30424 started at09:23:37IST with the unchanged verified V7 binary. [Live progress](http://127.0.0.1:8790/) now selects this earlier range and365 calendar dates per stock; it shows verified request-window percentage separately from returned candle coverage. Read `.work/active-daily-backfill.json`, the [frozen plan](../.work/daily-backfill-20231205_20241203/plan.json), [launch](../.work/daily-backfill-20231205_20241203/launch.json) and actual process commands before any restart. The older completed ranges below remain intact.

The fresh D: COPY_ONLY/CHECKSUM backup completed before acquisition. Existing2,194,496 daily candles and128,927 instruments have saved baseline counts/checksums; no new-range candles existed at preflight. One-shot scoped completion13676 waits for acquisition and then runs the existing independent SQL/artifact verifier. It does not launch acquisition or renew authentication. [Workflow state](../Data/Backfills/completion-20231205_20241203/status.json) records that whole-database physical integrity is **deferred while the separate TrueData announcement SQL watcher remains active**. That writer does not hold the candle OS lease. No announcement tables or importers are changed or stopped by this daily fetch; scoped preservation claims concern candles/instruments, not announcement counts that legitimately continue changing.

**Both requested ranges have completed collection and passed SQL verification:** the same **5,664 eligible identities** were processed for **4 December 2024 through 4 December 2025** and **5 December 2025 through 5 December 2026**, inclusive in IST. The two disjoint windows contain **2,194,496 daily OHLCV candles**. There are **5,590 companies with data in at least one range**, **4,861 with data in both**, and **74 empty in both**; **17 unresolved identities remain unrequested**. At least one candle in both ranges is not proof of every expected trading session.

| Requested range | Verified stock windows | Daily candles | Stocks with data | Empty | Short history |
|---|---:|---:|---:|---:|---:|
| 4 December 2024–4 December 2025 | 5,664 | 1,044,082 | 4,872 | 792 | 877 |
| 5 December 2025–5 December 2026 | 5,664 | 1,150,414 | 5,579 | 85 | 1,216 |

Short histories are subsets of the stocks with data. Another 718 companies have data only in the later range and 11 only in the earlier range. Returned candle dates span **4 December 2024 through 4 December 2026**. The [combined per-company coverage report](verification/daily-two-year-coverage-20261205.json) preserves exact statuses, boundaries, source hashes and the separate holds. The [two-range SQL summary](verification/daily-two-year-sql-20261205.json) confirms the row counts and zero invalid daily intervals/OHLC. The [earlier-range final SQL verifier](verification/daily-20241204_20251204.json) passed with zero duplicates, aggregate mismatches or issues. The 914 attributed saved market caps remain unchanged.

**Final post-collection integrity passed at 22:24:30 IST on 5 December 2026:** the [earlier-range completion state](../Data/Backfills/completion-20241204_20251204/status.json) is `completed_with_review`, with both final SQL verification and database integrity stages exiting successfully. The [saved DBCC report](../Data/Backfills/completion-20241204_20251204/database-integrity.json) contains no reported errors. The first check's 180-second timeout is retained in [recovery evidence](../.work/daily-backfill-20241204_20251204/integrity-timeout-recovery-600/previous-status.json). The successful verification-only retry allowed 600 seconds for the unchanged SQL statement and did not rerun acquisition.

The completed first range is **5 December 2025 through 5 December 2026 inclusive**, in IST. Only provider-supplied daily OHLCV candles are stored. Holidays, pre-listing periods and unavailable histories are not filled with artificial rows.

**Completed with review on 5 December 2026 at 19:41:53 IST:** all **5,664 eligible stock windows** completed, storing **1,150,414 daily candles**. There are **5,579 stocks with data**, **85 empty responses**, **1,216 short histories** and **17 unresolved identity holds**. Short histories are a subset of the stocks with data. There are no failed stock requests remaining. Read the [final completion report](verification/daily-completion-20261205.json).

| Stage | Verified stock windows | Daily candles | Empty | Short history |
|---|---:|---:|---:|---:|
| Frozen main batch | 5,630 | 1,142,967 | 85 | 1,210 |
| Reviewed identity supplement | 34 | 7,447 | 0 | 6 |
| Combined | 5,664 | 1,150,414 | 85 | 1,216 |

Returned candle dates run from **5 December 2025 through 4 December 2026**. The requested cutoff, 5 December 2026, is a Saturday. Verified windows account for the provider's returned responses; they do not certify every expected trading session or invent rows for empty histories.

## Universe and saved market caps

`Data/Stocks/nse-bse-stocks.json` remains the original 5,684-security list. The derived `nse-bse-companies.json` has 5,681 ordinary-share entries after excluding the three explicitly reviewed DVR classes. It prefers NSE over BSE for cross-listed securities. It is not a certified register of distinct legal issuers.

The company JSON contains 914 saved Tijori market caps in INR crore and 4,767 nulls. Capture timestamps are recorded separately from the unknown market-cap observation date. The selected header field has explicit measurement metadata even where the wider company snapshot is incomplete. Four changed-ISIN mappings remain review-only. Saved CSVs without proven units are not canonical market-cap inputs.

Sixteen source-level identity holds remain visible in the company JSON: three legacy BSE records without current ISINs and thirteen NSE broker entries outside the captured official roster. Additional current SQL identity mismatches or inactive listings are held by the batch without sending a request. Matching never uses fuzzy company names or silently substitutes a reused provider token.

The refreshed consumer artifact is `nse-bse-companies-current.json`, with 5,664 eligible entries and 17 remaining holds. Four fresh public reference captures resolved 34 of the main batch's 51 held identities through exact ISIN/current instrument evidence. The separate `daily-identity-supplement-20261205.json` contains those 34 only and was collected after main-batch SQL verification. The original main checkpoint retains its 51 historical holds; 34 were handled by the separate supplement, leaving 17 unresolved in the current view. There is no automatic universe expansion. The review also updates 155 changed tick sizes without refetching unchanged company identities.

```powershell
& ./scripts/Invoke-Dotnet.ps1 run --project KiteConnectSample -- --export-companies `
  'Data/Stocks/nse-bse-stocks.json' 'D:/Dream Alpha/TijoriFinance' `
  'Data/Stocks/nse-bse-companies.json'
```

The exporter reads saved files only and retains source hashes, exclusions and mapping reasons in its manifest/review sidecars.

## Authentication

The API key/secret and access token are saved with Windows CurrentUser DPAPI outside the repository. Environment overrides remain supported. Never commit tokens, authentication headers or redirect URLs.

```powershell
& ./scripts/Invoke-Dotnet.ps1 run --project KiteConnectSample -- --auth-status
& ./scripts/Invoke-Dotnet.ps1 run --project KiteConnectSample -- --login
```

The login command prints a browser sign-in URL and accepts a fresh request token or full redirect URL through hidden input. It exchanges the one-use request token immediately and saves the session encrypted. It performs no instrument or candle acquisition. Kite access tokens normally expire at 6 AM IST the following day; ordinary developer apps have no automatic renewal. The batch stops as `awaiting_login` when renewal is required. After manual login, resume the same batch rather than changing its dates.

## Current metadata and daily collection

Capture a full provider master once into a new directory, then import the validated capture. The opt-in retirement operation marks identities absent from that complete snapshot inactive before validating token reuse. Old stable IDs and their candle foreign keys are retained; a new listing gets a new stable ID. Without that explicit option, the original strict active-token conflict guard still applies.

```powershell
& ./scripts/Invoke-Dotnet.ps1 run --project KiteConnectSample -- --capture-instruments 'Data/Instruments/<new-snapshot>'
& ./scripts/Invoke-Dotnet.ps1 run --project KiteConnectSample -- --import-instruments `
  'Data/Instruments/<new-snapshot>/instruments.csv' --complete-snapshot --retire-missing-identities
& ./scripts/Invoke-Dotnet.ps1 run --project KiteConnectSample -- --backfill-daily `
  'Data/Stocks/nse-bse-companies.json' '2025-12-05' '2026-12-05' `
  'Data/Backfills/daily-2025-12-05_2026-12-05' --max-stocks 10
```

Remove `--max-stocks 10` to continue the same frozen batch after checking the pilot. Add `--retry-failed` only for an explicit failed-item replay; it does not bypass identity holds. A changed universe hash, membership, interval or date range cannot resume an existing checkpoint.

One collector instance enforces at least 500 ms between request starts, including retries. Transient failures receive at most three attempts. Authentication/permission failures stop the whole batch; other stock failures are recorded while later stocks continue. Cancellation stops at a stock boundary. Parsed-candle receipts are audit evidence, not raw HTTP responses. The frozen year fits in one provider window per stock, including any retries of that same window; its response is transactionally written and verified as one unit.

SQL operations separately retry only SQL timeout (-2), deadlock (1205) and lock timeout (1222), at most three total attempts with 500 ms/1 s backoff and fresh contexts. Retries do not fetch the provider window again. A committed write with a lost acknowledgement can replay safely through the unique-key transaction. Permanent SQL errors are not treated as transient. Backend read failures preserve completed checkpoints rather than being classified as price-data mismatches.

Each successful response is validated, transactionally upserted, and compared with scoped SQL readback before being checkpointed. An interruption after SQL commit safely replays the same unique daily keys. Empty and shorter histories are reported separately and do not establish complete exchange-session coverage.

## Storage and verification

The initial 5 December preflight passed **154 tests**, including three live SQL integration checks. The refreshed master contains 126,284 active rows and retains 2,643 inactive identities, with zero metadata or uniqueness mismatches. The original main batch selected 5,630 ready stocks and 51 holds (16 source holds plus 35 absent current symbols). The ten-stock NSE/SME/BSE pilot committed and independently read back 2,330 candles, zero invalid OHLC/interval/OI rows and zero intraday rows. The full continuation started at 17:20 IST; its final state is retained in `Data/Backfills/daily-2025-12-05_2026-12-05/status.json`.

The final [main SQL verification](verification/daily-main-20261205.json) passed for 1,142,967 rows and the [supplement SQL verification](verification/daily-supplement-20261205.json) passed for 7,447 rows. Both report zero duplicate keys, zero aggregate mismatches, no issues and zero intraday rows. All eight required index definitions were verified. These independent final reports check SQL aggregates and schema; the per-window parsed-source/SQL candle hashes remain in the checkpoints. The [main coverage summary](verification/daily-main-coverage-20261205.json) lists every main-batch empty response, short-history boundary and frozen identity hold.

The v7 implementation suite passed **196 tests**, including three live SQL checks, with no skips. Runtime fixes retain Windows delete sharing for status readers and bounded checkpoint-replacement retries. Live SQL tests hold the acquisition lease and skip while a collector is active. A resume verifies earlier completed receipts and SQL readback before sending later requests, so a running process can still be in this verification stage. Historical interruption snapshots, attempt logs and all parsed receipts remain retained.

Readback now projects only fields covered by the unique daily index. Six actual query-plan measurements reduced logical reads from 2,680 to 21 (99.2%) with equal 247-row counts. These measurements did not establish the cause of earlier intermittent SQL timeouts. Query Store recorded those timeouts, and `AUTO_CLOSE` was found enabled; it is now OFF following Microsoft's frequent-access database guidance. The repair is reproducible with `scripts/Set-MarketDataPerformance.sql`; no server-wide setting or other database was changed.

```powershell
& ./scripts/Get-DailyBackfillStatus.ps1
```

The browser tracker is [http://127.0.0.1:8790/](http://127.0.0.1:8790/). Its selected profile is confirmed as **4 December 2024 through 4 December 2025**, a single batch targeting **5,664 eligible stocks with no supplement**. It remains read-only: five-second updates read saved checkpoint/manifest files only, with no SQL or Zerodha requests. It retains verified candles, short/empty histories, failures, retry messages and the 17 unresolved identities. The server entry point is `scripts/daily-backfill-tracker.mjs`; preserve the verified range/profile arguments and inspect the existing port/process before launching another copy. The tracker suite passed 22 regressions.

The separate [earlier-range completion workflow](../Data/Backfills/completion-20241204_20251204/status.json) has finished acquisition, passed its SQL verifier and completed the final DBCC check at 22:24:30 IST on 5 December 2026. Its state, successful retry and retained timeout evidence are separate from the completed later-range workflow linked below.

The current-stock panel separates the **requested range** from the **last verified candle date**. Requested dates come from the selected batch's frozen manifest, with interval `day`: 4 December 2024 through 4 December 2025 for the earlier batch, or 5 December 2025 through 5 December 2026 for the completed later batch. The last verified date is the latest returned trading date confirmed by saved receipt/SQL verification for that stock. The provider does not expose which internal date it is processing during a request. The overall latest confirmed trading date is the maximum returned date among verified stock windows; it does not certify that every earlier trading session is present.

The date-progress bar measures **verified requested stock-calendar-days**: the inclusive calendar days in verified eligible stock windows divided by the inclusive days requested for all eligible stock windows. Holidays and weekends are included. This frozen range has 366 calendar dates per eligible stock. Each whole-year window stays at 0% until saved and verified, then becomes 100%, so date-window progress matches stock-window progress. An empty or shorter provider response can still have a verified request window; this percentage is not an expected-bar count or proof of complete price history. Actual returned candle counts and short/empty results remain separate.

This read-only command reports verified process identity, progress, current symbol, candle counts and failures. Create `STOP_REQUESTED.json` in the batch directory to request a stop after the current stock; the marker is retained and prevents unattended resume. A later explicitly requested resume must inspect that marker, the checkpoint and actual process first. No recurring scheduler is installed.

The one-shot [completion state](../Data/Backfills/completion-20261205/status.json) finished as `completed_with_review` at **19:41:53 IST on 5 December 2026**. Main verification, the 34-stock supplement, supplement verification and database integrity all exited successfully. `DBCC CHECKDB` with `DATA_PURITY` reported no errors; its [saved report](../Data/Backfills/completion-20261205/database-integrity.json) and empty stderr log are retained. The shared acquisition lease protected verification and integrity work. No acquisition is scheduled after this completed workflow. For future authorized runs, login requirements, a nonterminal collector exit, verification failure or a user stop marker stop the workflow. `Verify-DailyBackfill.ps1 -SkipSql` reports `artifacts_only`, never SQL verification.

Daily rows go to `MarketData.dbo.StocksHistoricalData`: stable `InstrumentId`, IST SQL `date`, `Interval='day'`, decimal OHLC, lossless volume, nullable OI and UTC creation time. The collector requests `day`, the mapper/writer enforce `day`, and the SQL interval check constraint restricts this table to `day`. Weekly support is future work through a separate aggregation of daily rows with explicit week boundaries; this workflow does not insert weekly candles into the daily table. Market caps remain in the company artifact, not the candle table. Existing unique covering `(InstrumentId, TimeStamp)` and date-leading `(TimeStamp, InstrumentId)` indexes are retained.

Both database files and native backups are on D:. On 5 December, preflight recorded about 41 GiB free before collection. A native COPY_ONLY backup with CHECKSUM completed under `Data/SqlServer/Backups`; the current login was denied the separate `RESTORE VERIFYONLY` operation because it lacks server-level CREATE DATABASE permission. This limitation is recorded in the backup receipt. Other databases and NSE/Tijori collectors are not acquisition targets.

The saved main/supplement verification reports and completion state record the final row counts, outcomes, held mappings and index/integrity checks. The 914 saved market caps and their original attribution remain separate from the daily candles; unavailable market caps remain null. Weekly candles have not been collected or aggregated.
