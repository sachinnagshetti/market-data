# MarketData setup and index review

Updated 29 November 2026. Source project: `D:\Dream Alpha\Market Data`.

## Current state

The .NET 10 implementation is complete. **102 tests passed**, including three live SQL Server checks and new encrypted-authentication, login-input and instrument-import tests. Consolidated results are in [test-summary.json](verification/test-summary.json). A successful login and one full Zerodha instrument-master GET have completed. No historical candle download, tick capture or scheduler has run.

The full instrument master now contains **122,895 verified active records across 9 exchanges**. Every parsed source record matched all 12 committed metadata fields, with no duplicate identities or active tokens. Daily and intraday tables still contain zero candles. Read the [import verification](verification/instrument-master-2026-11-29.json) and [source receipt](verification/instrument-source-2026-11-29.json).

`MarketData` is **created and migrated** on `RINAI\SQLEXPRESS`. The user ran the bootstrap through an existing administrator Windows account. Both physical files were verified on D:, and `RINAI\sachin` has database-scoped `db_owner` permission. No server administrator role or SQL authentication change was made.

The selected physical paths are on **D:**:

- `D:\Dream Alpha\Market Data\Data\SqlServer\MarketData.mdf`
- `D:\Dream Alpha\Market Data\Data\SqlServer\MarketData_log.ldf`

The directory exists and its SQL Server service identity, `NT SERVICE\MSSQL$SQLEXPRESS`, has Modify access. SQL Server defaults remain unchanged, and no existing databases have been moved or modified.

## Finish database setup

1. Connect SSMS to `RINAI\SQLEXPRESS`, database `master`, with Windows Authentication using an existing SQL administrator account. Encryption may be Optional for this local connection, or Mandatory with Trust server certificate checked.
2. Open and execute [Bootstrap-MarketData.sql](../scripts/Bootstrap-MarketData.sql). It creates only `MarketData`, selects the D: files, and grants `RINAI\sachin` `db_owner` within that database. It does not grant server roles.
3. From PowerShell in this project, apply the migrations and verify them:

```powershell
& ./scripts/Invoke-Dotnet.ps1 run --project KiteConnectSample -- --migrate
$env:MARKETDATA_SQL_TESTS = '1'
& ./scripts/Invoke-Dotnet.ps1 test KiteConnect.sln --logger trx --results-directory TestResults
Remove-Item Env:MARKETDATA_SQL_TESTS
& ./scripts/Invoke-MarketDataSql.ps1 -SqlPath ./scripts/Inspect-MarketData.sql -ReportPrefix ./docs/verification/live-schema
```

The SDK is installed at `%LOCALAPPDATA%\DreamAlpha\dotnet`, version 10.0.404/runtime 10.0.15. The wrapper sets SDK discovery for its process without changing your user or machine PATH. EF tooling is pinned to 10.0.15 in `dotnet-tools.json`.

The default connection is local `MarketData` with Windows authentication. `MARKETDATA_CONNECTION_STRING` can supply connection settings, but the application rejects a different database name. `--migrate` opens the existing database first so EF cannot create one in the instance's C: defaults.

Existing migrations are retained. The appended migration accepts only empty legacy tables in `MarketData`; it refuses to reinterpret existing rows or roll back populated new tables. Reapplying completed migrations uses EF's migration history. The generated [migration SQL](../scripts/MarketData-Migrations.sql) guards every batch against an incorrect database/server; regenerate it with `Export-MarketDataMigration.ps1`.

## Schema and indexes

| Table | Identity and data contract | Additional indexes |
|---|---|---|
| `KiteInstruments` | Stable internal integer ID; current provider token; exchange/symbol; instrument metadata; active flag. Missing expiry is null. | Unique `(Exchange, TradingSymbol)`; unique `(InstrumentToken)` filtered to active rows. |
| `StocksHistoricalData` | Integer ID; instrument FK; IST trading date; interval fixed to `day`; OHLCV/OI; UTC creation time. | Unique `(InstrumentId, TimeStamp)` including OHLCV/OI; `(TimeStamp, InstrumentId)` including OHLC. |
| `StocksIntradayData` | Bigint ID; instrument FK; interval; whole-second `datetimeoffset` candle start; OHLCV/OI; UTC creation time. | Unique `(InstrumentId, Interval, TimeStamp)` including OHLCV/OI. |

Both foreign keys use NO ACTION. Price/strike/tick precision is `decimal(19,6)`; unsigned volume and nullable OI use `decimal(20,0)`. Missing OI remains distinct from zero. Intraday storage normalizes instants to UTC with an explicit offset; daily dates are taken only after conversion to IST. Exchange/symbol strings have bounded lengths suitable for indexing.

Symbols are resolved in the instrument table before candle access. Exchange ambiguity is rejected; support analysis never combines partial symbol matches. Provider token changes do not reassign historical foreign keys. Instrument CSV import validates the whole file using CsvHelper and upserts metadata without deletions. Missing instruments become inactive only when the caller explicitly declares a complete snapshot.

## Intervals and ingestion

| Interval | Historical acquisition | Maximum calendar-day window configured |
|---|---|---:|
| `1second` | Reserved for future live-derived bars; historical requests rejected | — |
| `minute` | Supported | 60 |
| `3minute`, `5minute`, `10minute` | Supported | 100 |
| `15minute`, `30minute` | Supported | 200 |
| `60minute` | Supported | 400 |
| `day` | Supported in the daily table | 2000 |

These are candles, not individual trades. Zerodha's native historical intervals are documented in the [historical API](https://kite.trade/docs/connect/v3/historical/); its [published historical rate limit](https://kite.trade/docs/connect/v3/exceptions/) is three requests per second. Window sizes are configurable downwards; actual availability depends on the instrument and provider response.

The collector accepts explicit inclusive bounds with offsets. Intraday has no implicit five-year download. Requests and retries are sequential and at least 500 ms apart; transient errors have at most three attempts. Each successful window is committed atomically using natural-key upserts. Replaying overlapping ranges corrects existing rows and preserves creation metadata. A failed window stops later windows for that instrument; authentication failure aborts the run. Reports retain the failed range and failures produce a nonzero exit code.

The old daily menu and cutoff overload remain; the latter now honors its cutoff. The default daily update ends yesterday in IST, resumes after the last daily date and uses a five-year initial range. Use explicit range replay when repairing an earlier gap. Daily strategies query only the daily table and group by stable instrument ID. Workbook outputs retain symbol/token labels and add the stable ID; ambiguous legacy references are rejected.

The `1i` menu accepts an interval, explicit offset-bearing timestamps and stable instrument IDs. This phase has not exercised candle retrieval against Zerodha. Authentication can use environment variables or the encrypted Windows-user session described below. Raw SDK authentication logging is disabled. No ticker is started by historical collection.

## Verification and performance evidence

- Builds and offline tests cover request windows, pacing/retries/authentication failures, exact cutoffs, offsets, nullable OI, price/unsigned quantity round trips, duplicate correction, rollback after 500 rows, foreign-key protection, CSV validation, token reuse, symbol ambiguity and daily/intraday strategy isolation.
- SQL Server design metadata verifies index keys, included columns, filters and column types. EF reports no pending model changes.
- [SQL syntax checks](verification/sql-syntax-check.json) used the installed SQL Server parser with PARSEONLY. `USE` statements were stripped during the pre-bootstrap check. Live migration execution subsequently passed.
- Three live opt-in tests verify migration reapplication, actual SQL indexes, concurrent writer uniqueness and intraday precision/offset/interval behavior. All passed against the actual database; test fixtures were uniquely marked and cleaned without dropping the database.
- Full `DBCC CHECKDB` with data-purity validation and `MAXDOP=1` passed again after the instrument import; [integrity evidence](verification/database-integrity.json). All indexes are enabled, foreign keys are trusted and constraint checks passed. Current business rows are 122,895 instruments and zero daily/intraday candles; [live schema](verification/live-schema.json).
- [Benchmark-MarketDataIndexes.sql](../scripts/Benchmark-MarketDataIndexes.sql) compares identity-PK-only fixtures with the planned indexes using 200,000 daily rows, 100,000 intraday rows and 2,000 instruments. It reports logical reads, query plans, insertion time, index build cost and storage. Only temporary tables are used. Run without a production database using:

```powershell
& ./scripts/Invoke-MarketDataSql.ps1 -SqlPath ./scripts/Benchmark-MarketDataIndexes.sql -TemporaryBenchmark -BenchmarkInMarketData -IncludeQueryPlans -ReportPrefix ./docs/verification/index-benchmark
```

Synthetic benchmarks describe these query shapes, not total download duration or future production latency. SQL Server 2025 Express has a [50 GB relational database limit](https://learn.microsoft.com/en-us/sql/sql-server/what-s-new-in-sql-server-2025?view=sql-server-ver17). Recheck D: free space, log growth and index size before any later backfill; no automatic retention or deletion is installed.

## Measured index results

The completed synthetic benchmark used 200,000 daily candles, 100,000 intraday candles and 2,000 instruments on the verified SQL Server instance. Both insert variants used the same 5,000-row batches. Six indexed query plans used Index Seek.

| Warm query | Logical reads: primary key only | Logical reads: composite indexes |
|---|---:|---:|
| Daily instrument/date range | 2,449 | 4 |
| Cross-stock daily date slice | 2,449 | 5 |
| Latest daily date for one instrument | 2,449 | 3 |
| Intraday instrument/interval/time range | 1,396 | 9 |
| Exchange/symbol lookup | 41 | 2 |
| Active provider token lookup | 41 | 2 |

Maintaining indexes increased fixture insertion time: daily 1.367 → 3.156 seconds for 200,000 rows; intraday 0.575 → 0.963 seconds for 100,000 rows. Additional used index storage was about 27.54 MiB daily and 12.29 MiB intraday. These measurements support retaining the planned indexes for history retrieval; they are not a prediction of provider download speed.

Read the [compact benchmark summary](verification/index-summary.json), [raw results and XML query plans](verification/index-benchmark.json), or [SQL statistics messages](verification/index-benchmark.messages.txt). The original single large INSERT benchmark timed out; bounded fixture inserts completed. No server configuration was changed.

At the pre-backfill storage check, D: had 41.62 GiB free before the new 96 MiB database allocation. Recheck current space before collection. No historical price candles were downloaded during verification or the instrument-master acquisition.

## Authentication and current instrument keys

The login request token was exchanged successfully once. The resulting access token and matching API credentials are stored with Windows DPAPI CurrentUser encryption at `%LOCALAPPDATA%\DreamAlpha\MarketData\kite-auth.dat`. They are not stored in source, the market database or the exported keys CSV. The saved session is expected to expire **30 November 2026 at 06:00 IST**; logout or invalidation can end it earlier. Expired stored access tokens are ignored while the API credentials remain available for the next login.

Environment values take precedence. A different explicit `KITE_API_KEY` cannot silently inherit the stored secret/access token for another app. Use these commands from the project directory:

```powershell
# Local status only: does not call Zerodha or print credentials.
& ./scripts/Invoke-Dotnet.ps1 run --project KiteConnectSample -- --auth-status
# Print this app's login URL without making a network request.
& ./scripts/Invoke-Dotnet.ps1 run --project KiteConnectSample -- --login-url
# Exchange a fresh request token or full redirect URL; input is hidden.
& ./scripts/Invoke-Dotnet.ps1 run --project KiteConnectSample -- --login
```

The standalone login command never starts an instrument or candle download. Request tokens are one-time values and must be exchanged promptly. The [Zerodha login documentation](https://kite.trade/docs/connect/v3/user/) describes this flow.

The captured all-exchanges master and generated keys are under `Data/Instruments/20261129T150510Z/` on D:. [instrument-keys.csv](../Data/Instruments/20261129T150510Z/instrument-keys.csv) includes the stable SQL ID, broker `InstrumentToken`, `ExchangeToken`, exchange, symbol and complete instrument metadata. Its 122,895 rows are provider instruments, including equities, derivatives and indices; they are not 122,895 companies. These are the instruments returned by the current master, not an archive of expired contracts.

| Exchange | Current instrument records |
|---|---:|
| BFO | 6,510 |
| BSE | 13,175 |
| CDS | 9,170 |
| GLOBAL | 12 |
| MCX | 17,445 |
| NCO | 30,014 |
| NFO | 36,057 |
| NSE | 10,511 |
| NSEIX | 1 |

The capture used one authenticated `GET /instruments`; no retry or candle endpoint was called. The raw CSV and SHA-256 receipt remain intact. Its `last_price` field is master metadata, not a live quote. Importing an already captured CSV is a separate offline command:

```powershell
& ./scripts/Invoke-Dotnet.ps1 run --project KiteConnectSample -- --import-instruments 'Data/Instruments/20261129T150510Z/instruments.csv' --complete-snapshot
```

The helper validates before writing, uses the existing transactional synchronizer, verifies committed values and candle counts, then exports keys with SHA-256 receipts. An exclusive artifact lock prevents duplicate imports of the same capture. Use `--complete-snapshot` only for a verified full master; partial CSV imports keep missing instruments active by default. This first import inserted all 122,895 identities with no metadata mismatch or duplicate token group.
