# Market Data query dashboard

Stock details also offer **Get AI review**, with account-scoped model selection, weekly allowance as the default, protected local sign-in and browser-only report caching. See [AI reviews](AI_REVIEWS.md) for the one-time connection, billing controls and validation.

Choose the model and its supported **Effort** before submitting a review. Effort defaults to High where available, and supported Luna models are selectable. The progress panel includes event/search-call counts and **Request diagnostics** for interrupted responses.

Open [the local dashboard](http://127.0.0.1:8791/) or double-click `Open-MarketData.cmd` in the project. The existing `Open-Green-Weeks.cmd` also opens this home page. To start/reuse the server without opening a browser:

```powershell
& ./scripts/Start-MarketDataDashboard.ps1 -NoBrowser
```

The parent page contains query tiles only. Drag a tile by its handle to change its priority, or use its up/down buttons. Order is saved in that browser's local storage and restored after reload and back navigation. The home page does not impose a results layout on its children.

Each query has its own HTML and CSS entry point:

| Page | Location | Purpose |
|---|---|---|
| Query tiles | `/` | Saved priorities and navigation only |
| Four green weeks | `/green-weeks/` | Links all three existing studies, their native charts, definitions, coverage and evidence |
| This week's top movers | `/weekly-movers/` | Cap tabs, thresholds, search, sorting, CSV and dated price details |

The original numbered green-week pages and their sealed styles/data remain untouched. Their existing All saved queries link returns to the tile page; browser Back can return to the study list. New query types are discovered from numbered saved-query metadata and can keep their own HTML/CSS. The loopback server retains GET/HEAD-only access, an explicit file allowlist and path/junction containment.

## Weekly movers

The saved screen for **7–11 December 2026** reads only existing `StocksHistoricalData` rows with `Interval='day'`. The previous sync through 11 December had completed SQL verification and physical integrity before this read-only snapshot. No authentication, provider fetch, migration or source-data write is part of browsing or calculating this query.

For every selected company, calculate the largest:

`100 × (High on a later date / Low on an earlier date − 1)`

Both dates must be inside the Monday–Friday window and the Low date must be **strictly earlier** than the High date. Same-day High/Low ordering cannot be established from daily OHLC and is excluded. This is an ordered maximum rise, not an unordered global range or the week's closing return. A higher high before the lowest low cannot create a backwards-in-time gain. Ties retain the earliest high date and the earliest equal prior low. Exact extrema and all saved daily OHLC values appear in the stock details.

| Tab | Default filter | Saved market-cap group, INR crore |
|---|---|---|
| Large | Strictly above 5% | At least 100,000 |
| Mid | Strictly above 10% | At least 20,000 and below 100,000 |
| Small | Strictly above 10% | At least 2,000 and below 20,000 |
| Micro | Strictly above 15% | Above zero and below 2,000 |
| Unknown | Strictly above 10% | Missing or unusable attributed saved cap |

These reuse the project's custom saved-value cohorts, not official AMFI rankings. Caps come from attributed frozen saved sources; their capture dates and unknown actual valuation dates are preserved. Unknown caps are never treated as micro caps. Threshold dropdown selections are independent for each tab and survive navigating away. Strict comparisons use decimal cross-multiplication, so a move of exactly 10% is excluded from Above 10% even if floating point would otherwise perturb it.

Partial histories remain visible with a badge and exact missing observed dates. Empty histories, identity holds and fewer than two observations cannot become winning pairs. The exchange calendar is inferred from saved rows; it is not certification of every official exchange session. The snapshot uses current security membership and saved caps, and provider prices receive no extra corporate-action adjustment.

## Generate a new saved weekly screen

The dashboard reads completed, verified snapshots. Changing a threshold filters the saved result immediately and does not run a database query. After a later separately requested daily sync, create a new dated weekly result with:

```powershell
& ./scripts/Invoke-Dotnet.ps1 build KiteConnectSample/KiteConnectSample.csproj `
  -c Release --artifacts-path .work/query-dashboard-build -p:UseAppHost=false
node scripts/weekly-movers-query.mjs --as-of 2026-12-11 `
  --dll .work/query-dashboard-build/bin/KiteConnectSample/release/KiteConnectSample.dll
```

Replace the as-of date with the desired saved-data cutoff. Week bounds derive from that IST calendar date, with weekend cutoffs capped at Friday. Omitting the date uses yesterday in IST. The CLI uses the active plan's verified versioned company universe, saved current exchange references and verified frozen cap inputs from earlier studies. Original external Tijori paths need not remain accessible.

Each run gets a new numbered query directory under the existing allocator lease. Existing studies and failed attempts are retained. The .NET `--analyse-weekly-movers <prepared-directory>` command takes the shared candle lease for SELECT-only extraction, validates active SQL IDs/tokens/exchange codes/symbols, compares weekly source counts/checksums before and after, then releases SQL and calculates offline. Hashed OHLC/companies receipts support frozen replay. The CLI independently checks every stock against exhaustive earlier/later pairs before sealing results. A completed status, passed verification and matching query/summary/verification hashes are required before the server exposes a weekly result.

No automatic provider refresh, recurring scheduler or public deployment is installed. The browser shows its exact saved week and data cutoff. Later saved weekly results are discovered by the running dashboard without a restart; the latest covered week wins over an older-week replay.

## Verification delivered 12 December 2026

Saved result: `Data/Queries/query-005-2026-12-12_12-55-32-IST`. All **24,799 candles**, **5,681 company outcomes** and **47,604 strictly ordered pairs** passed independent verification. There are 5,341 companies with bars, 5,654 eligible identities, 27 identity holds and 4,980 positive ordered moves before threshold filtering. Default matches are 35 large, 23 mid, 143 small and 59 micro; Unknown is separate. Prices are dated through 11 December.

Offline solution tests passed **324 cases**, with 33 intentional opt-in SQL skips. Node regressions passed **102 cases**, with one Windows file-symlink privilege skip; existing junction checks passed. Chrome browser tests covered actual drag/drop and reload persistence, keyboard ordering, all three native study pages and return links, all cap defaults/counts, threshold updates, stock OHLC/price chart, CSV, filter persistence and mobile overflow. Screenshots and receipts are under `docs/verification/query-dashboard-20261212`.

The initial new-query attempt encountered an SQL `int`/`bigint` reader mismatch and is retained as failed Query 4. The corrected reader uses the model's integer exchange-code type; the successful Query 5 readback, source fingerprints and exhaustive calculations passed. It caused no database writes or changes to older studies.

Central overview: `D:/Dream Alpha/Analysers/MARKET_DATA_DASHBOARD.md`.
