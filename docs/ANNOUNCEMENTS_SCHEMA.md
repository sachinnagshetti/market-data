# Announcement storage in MarketData

**Deployed on 5 December 2026 at 22:50:32 IST; final verification passed.** Migration `20261205171441_AnnouncementSchema` was applied and reapplied successfully to the existing database; migration history contains seven entries. All **258 .NET tests passed**, including live SQL tests, with no skips. The guarded idempotent script also executed successfully against the already migrated database. Read the [final verification report](verification/announcement-schema-20261205/REPORT.json).

The four tables belong to the existing `MarketData` database on `RINAI\SQLEXPRESS`, whose data/log files are on D:. This phase defines storage and EF models. It does not import saved announcements, start a provider collector, generate AI analyses, place orders or create a schedule.

## Tables and relationships

All SQL table/column names below use the requested snake_case names. Identity keys are SQL `bigint` and C# `long`. Free-text columns are `nvarchar(max)` unless a bound is shown. Timestamps use SQL `datetimeoffset(7)` and C# `DateTimeOffset` / `DateTimeOffset?`.

| Table | EF entity / DbSet | Purpose |
|---|---|---|
| `announcement_providers` | `AnnouncementProvider` / `AnnouncementProviders` | Provider-code lookup. |
| `company_symbols` | `CompanySymbol` / `CompanySymbols` | Optional symbol associations for announcements. |
| `announcements` | `Announcement` / `Announcements` | Source announcement, raw payload, publication time and audit times. |
| `announcement_ai_summaries` | `AnnouncementAiSummary` / `AnnouncementAiSummaries` | Multiple analysis records/attempts for an announcement. |

`announcement_providers` has one required `provider_code nvarchar(32)` primary key. Its three seed values are **`DIRECT`**, **`TRUEDATA`** and **`DRISHTI/MANASIJA`**. The last value is one code containing a slash, not two providers. `provider_code` identifies the ingestion provider; it is separate from the announcement's publisher.

`company_symbols` has `id bigint IDENTITY` as its primary key and required `symbol nvarchar(max)`. Symbols are deliberately **not unique**. Resolve an intended symbol-row ID explicitly; do not assume a symbol string identifies one row. This table does not reassign or replace existing Kite instrument identities.

### announcements

| Column | SQL type | Required / behavior |
|---|---|---|
| `announcement_id` | `bigint IDENTITY` | Primary key. |
| `company_name` | `nvarchar(max)` | Required. |
| `stock_symbol_id` | `bigint` | Nullable FK to `company_symbols.id`. |
| `publisher` | `nvarchar(max)` | Nullable, free-form; examples include `NSE`, `BSE`, `COMPANY_IR`. No publisher-value CHECK is imposed. |
| `provider_code` | `nvarchar(32)` | Required FK to `announcement_providers.provider_code`. |
| `error_message` | `nvarchar(max)` | Nullable. |
| `headline` | `nvarchar(max)` | Nullable. |
| `announcement_category` | `nvarchar(max)` | Nullable. |
| `announcement_body_text` | `nvarchar(max)` | Nullable. |
| `raw_payload` | `nvarchar(max)` | Nullable; valid JSON when supplied. |
| `published_at` | `datetimeoffset(7)` | Nullable source publication instant, with explicit offset. |
| `created_at` | `datetimeoffset(7)` | Required; database UTC default. |
| `updated_at` | `datetimeoffset(7)` | Required; UTC default and database-trigger refresh. |
| `announcement_link` | `nvarchar(max)` | Nullable. |

The audit column is **`updated_at`**, not `update_at`. The migration supplies `TR_announcements_updated_at`: a set-based `AFTER UPDATE` trigger guarded by `TRIGGER_NESTLEVEL`, so timestamp refresh applies to affected rows written through EF or direct SQL. It assigns one UTC instant to the affected rows in each update statement. Application-only timestamp assignment is not the audit mechanism. Reload an entity before displaying a database-generated audit value when necessary.

Only the `announcements` EF table mapping disables SQL Server's `OUTPUT` clause for trigger compatibility. This setting is not applied globally.

### announcement_ai_summaries

| Column | SQL type | Required / behavior |
|---|---|---|
| `analysis_id` | `bigint IDENTITY` | Primary key. |
| `announcement_id` | `bigint` | Required FK to `announcements.announcement_id`. |
| `ai_summary` | `nvarchar(max)` | Nullable. |
| `impact_direction` | `nvarchar(16)` | Nullable; `positive`, `negative`, `mixed`, `neutral`, `unknown`. |
| `impact_level` | `nvarchar(16)` | Nullable; `limited`, `material`, `major`, `unknown`. |
| `analysis_json` | `nvarchar(max)` | Nullable; valid JSON when supplied. |
| `created_at` | `datetimeoffset(7)` | Required; database UTC default. |
| `completed_at` | `datetimeoffset(7)` | Nullable completion instant. |
| `error_message` | `nvarchar(max)` | Nullable. |
| `status` | `nvarchar(16)` | Required, default `pending`; `pending`, `running`, `succeeded`, `unavailable`, `failed`. |

The enum fields use binary comparison and CHECK constraints with the listed canonical spellings, without trailing spaces. `status` cannot be SQL NULL; omitting it uses `pending`. `impact_direction` and `impact_level` may be NULL when no assessment is available. These checks do not fabricate a summary or require one analysis per announcement.

One announcement may have **many** AI-summary rows. There is no unique constraint on `announcement_id`, so separate attempts or revisions can remain separate records. The schema does not automatically overwrite an earlier analysis or deduplicate announcements by symbol, headline or date.

All three relationships use EF `ClientNoAction` and database non-cascading foreign keys. Deleting a referenced provider, symbol row or announcement is restricted while dependent rows remain; EF does not silently delete or detach their history.

## UTC and JSON semantics

Database-generated `created_at` and `updated_at` use UTC (`+00:00`). Source `published_at` and supplied `completed_at` values retain explicit offsets; callers should provide `DateTimeOffset`, rather than relying on the host's local timezone. Display conversion to IST is separate from the stored instant.

The JSON columns remain text, not a native SQL JSON type. Their checks use:

```sql
raw_payload IS NULL OR ISJSON(raw_payload, VALUE) = 1
analysis_json IS NULL OR ISJSON(analysis_json, VALUE) = 1
```

`VALUE` accepts an object, array, JSON string, number, boolean or JSON `null`. SQL NULL means no payload was supplied. The text value `null` means a supplied JSON-null payload; these are different states. An empty string, unquoted ordinary text or malformed JSON is rejected. Serialize values with `System.Text.Json` instead of building JSON with string concatenation.

## Requested indexes

These three requested indexes are **nonunique**, with key order shown exactly:

| Index name | Ordered keys | Intended access |
|---|---|---|
| `announcements_published_at_idx` | `(published_at)` | Publication-time scans/ranges across announcements. |
| `announcements_symbol_date_idx` | `(stock_symbol_id, published_at)` | Announcement history for a resolved symbol-row ID and date range. |
| `announcement_ai_summaries_announcement_idx` | `(announcement_id, created_at)` | Analysis history for an announcement. |

Primary keys and any EF convention-generated FK indexes are separate from this requested list. No symbol uniqueness or single-analysis constraint is introduced.

## C# usage

The mapped entities live in `KiteConnectSample.Models` and use the existing `AppDbContext`. This example is illustrative; it is not an import or collector command:

```csharp
using System.Text.Json;
using KiteConnectSample;
using KiteConnectSample.Models;

using var db = new AppDbContext();
var announcement = new Announcement
{
    CompanyName = "Example Industries Limited",
    ProviderCode = "DIRECT",
    Publisher = "NSE",
    StockSymbolId = null, // Set only after resolving the intended company_symbols row.
    Headline = "Example announcement",
    RawPayload = JsonSerializer.Serialize(new { source_id = "example-1" }),
    PublishedAt = DateTimeOffset.Parse("2026-12-05T10:00:00+05:30")
};
db.Announcements.Add(announcement);
await db.SaveChangesAsync();

db.AnnouncementAiSummaries.Add(new AnnouncementAiSummary
{
    AnnouncementId = announcement.AnnouncementId,
    Status = "pending",
    AnalysisJson = "null" // JSON null; use C# null for SQL NULL instead.
});
await db.SaveChangesAsync();
await db.Entry(announcement).ReloadAsync();
```

Leave generated audit timestamps to the database. Additional AI-summary rows can be appended for the same `AnnouncementId`; update their `status`, `completed_at` and error fields according to the actual processing result.

## Deployment and verification evidence

The appended [EF migration](../KiteConnectSample/Migrations/20261205171441_AnnouncementSchema.cs) was applied and reapplied without changing the existing migration history beyond its one new entry. The [deployment receipt](../.work/announcement-schema-deployment-20261205/deployment.json) records the successful application, repeat application and before/after legacy-state fingerprints. Retained metadata snapshots are [before](../.work/announcement-schema-deployment-20261205/before.json), [after](../.work/announcement-schema-deployment-20261205/after.json) and [after reapply](../.work/announcement-schema-deployment-20261205/after-reapply.json).

- All 258 solution tests passed with no skips: 226 MarketData tests and 32 Kite tests. The additions include 33 offline and 29 live SQL regressions for JSON values, statuses, defaults/offsets, relationships, indexes, trigger behavior and EF writes. Test artifacts are retained under `docs/verification/announcement-schema-20261205/tests/`.
- A native `COPY_ONLY` backup with `CHECKSUM` was completed on D: before deployment: `Data/SqlServer/Backups/MarketData-pre-announcements-20261205T172022Z.bak`, 710,139,904 bytes. `RESTORE VERIFYONLY` was not repeated because the current login lacks the required server permission; the backup receipt preserves that limitation.
- The recorded legacy-state fingerprints before and after deployment are identical: `7171fe81210eb031cd1fef16da0428c2e8edbceabe49087e62a82606b59a7e9b`. Recorded legacy counts remain **2,194,496 daily candles, 128,927 instrument rows and zero intraday rows**.
- The guarded `scripts/MarketData-Migrations.sql` executed successfully under the shared acquisition lease against the already applied database, without adding duplicate migrations or seed rows. EF reported no pending model changes.
- [Native post-test inspection](verification/announcement-schema-20261205/post-tests.json) matched the retained legacy row counts/checksums, schema and indexes. All final evidence hashes are recorded in the [verification report](verification/announcement-schema-20261205/REPORT.json).

The four tables are ready for application use. Their verified post-test row counts are:

| Table | Rows |
|---|---:|
| `announcement_providers` | 3 |
| `company_symbols` | 0 |
| `announcements` | 0 |
| `announcement_ai_summaries` | 0 |

Only the three provider seeds are present. No company symbols, source announcements or AI analyses were imported by this phase.

To regenerate the guarded migration SQL from the matching prebuilt configuration, run from the Market Data project root:

```powershell
& ./scripts/Export-MarketDataMigration.ps1 -Configuration AnnouncementSchema -NoBuild
```

`-Configuration` selects the compiled EF model; `-NoBuild` reuses that configuration's existing build. The command exports `scripts/MarketData-Migrations.sql` with per-batch guards for `MarketData` on `RINAI\SQLEXPRESS`; applying the script is a separate operation.

Existing daily/intraday tables, collected prices and their verification reports retain their own history. Read [DAILY_BACKFILL.md](DAILY_BACKFILL.md) for the completed daily ranges and coverage limitations.
