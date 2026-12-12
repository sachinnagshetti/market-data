# Stock AI reviews

The stock detail page under **This week's top movers** now provides **Get AI review**. The two price tiles retain their widths and use about 70% of their earlier height. The review section appears between those tiles and the saved daily table; its prompt is read-only and its larger response viewer supports selectable text, scrolling and safe source links.

## Use

1. Run `scripts/Start-MarketDataDashboard.ps1` (or the existing `Open-MarketData.cmd`). After an update, pass `-Restart -NoBrowser` to replace only a verified instance of this dashboard.
2. Open a stock at <http://127.0.0.1:8791/weekly-movers/>. Each stock page defaults to **ChatGPT weekly allowance**.
3. Choose **Connect ChatGPT** and complete OpenAI sign-in and consent yourself. Return to the stock page and choose **Refresh models**. This discovers your account's real catalogue; migrations do not seed hypothetical models.
4. For allowance-only operation, disable extra-credit spending for apps in ChatGPT settings, then confirm that setting on the stock page. The app cannot read this setting, a remaining weekly balance, reset time or an allowance-only request flag. Do not confirm unless the account setting is actually disabled.
5. Choose an eligible model and an **Effort**. Model choice is remembered by credential profile and billing route; effort is remembered separately for each provider/model/profile/route. The initial effort is **High** where supported, otherwise the declared/default supported choice. Click **Get AI review** to start. **Cancel investigation** remains available if you navigate to another stock in this tab. Changing the selection affects future requests; the effort of an ongoing request stays fixed.

The API route is an explicit alternative and requires a separate OpenAI API key, entered only in the local password field. It uses API credits and billing. Quota, authentication, model or connection failures never select this route automatically. The app never claims an API response was billed to a ChatGPT allowance.

### Reading the response

The response viewer renders provider Markdown as headings, paragraphs, emphasis, lists, tables and safe source links. Wide tables scroll horizontally; **Expand report** opens the full report in the page. **Original Markdown** shows the unchanged response text. Formatting also applies while streaming and to partial responses; it does not change completion status or rewrite the stored report.

**Open saved response** reads a local `.md` or `.txt` file of up to 5 MB into this viewer. File content stays in the page: it is not uploaded, sent to an AI provider or promoted into the completed-review cache. The file's original prompt/model/billing metadata are not inferred. This supports reopening the preserved ASMTEC response without consuming allowance again.

## Context and research

The Node gateway reconstructs the selected company, exchange, symbol, earlier low and later high from a completed, verified, hash-sealed weekly query. Browser-supplied prompts or price fields are rejected. Only company identity, those two values, literal **this week** and fixed research instructions reach the provider. The prompt contains no snapshot dates, daily histories, announcements, portfolio information or other database content.

New investigations require the current IST calendar week. The result describes an ordered daily low-to-later-high move, not necessarily the closing return. It asks for live primary-source research, a sourced catalyst timeline, corporate actions, sector and market effects, conflicting evidence and explicit uncertainty. Without exact pair dates it must not assert precise causality for that pair.

The OpenAI adapter uses the official Responses endpoint with `web_search`, `stream:true`, `store:false` and the selected, validated `reasoning.effort`. It does not set arbitrary small output-token or tool-call limits or unsupported SIWC fields. A review has a 30-minute wall-clock limit. The provider decides the sources actually available; the UI does not promise access to private ChatGPT history, every source or hidden reasoning.

One review runs at a time. There are no automatic inference retries after a failed/uncertain submission or interrupted stream. Cancellation stops the local stream and propagates upstream; it cannot undo usage already incurred. Partial results remain visible but are not cached.

### Streaming progress

Each click sends one HTTP Responses request and consumes server-sent events (SSE), rather than using WebSockets or issuing repeated paid requests. OpenAI events arrive when available; there is no guaranteed interval for public text while the model is processing or searching. The maximum supported reasoning effort may have a substantial silent phase before readable output.

The progress update adds a serialized local SSE heartbeat every 15 seconds, an elapsed timer, the most recent actual provider event and the last local stream update. A heartbeat proves only that the local response connection is alive; it is not an OpenAI progress event or a percentage. Public response-created/in-progress/search lifecycle events are shown without revealing hidden reasoning. Detailed progress survives focus changes. Parsing/render failures cancel the browser transport before another review can begin.

The heartbeat also avoids the Node fetch transport's default five-minute body-idle limit when OpenAI emits no mapped public event for an extended period. This was a diagnosed risk in the original implementation, not a proven cause of the first HCLTECH delay. The overall 30-minute review deadline and manual-retry policy remain. Restart refuses to interrupt a review once the updated host reports it active. New builds use separate cache output directories so a running host's DLLs remain untouched.

Some completed streams provide the final answer in public delta/part/item events while the terminal response projection omits its readable output. The adapter retains that public assistant content and its citations for reconstruction only after `response.completed`. EOF, refusal, failed and incomplete outcomes still do not become completed reports. The original ASMTEC diagnostic receipt remains unchanged; its response was recovered separately from the visible page, with its 14,506-character length matched to the receipt after Windows clipboard line-ending normalization.

## Models and billing

`dbo.ai_models` is an EF Code First catalogue scoped by credential profile, billing route, provider and exact case-sensitive model ID. It stores provider, model name/version, display name, original metadata JSON, current status and last-seen UTC time. It contains no keys or tokens. Unknown fields and model aliases/snapshot IDs remain in the catalogue. Hidden or incompatible entries cannot be selected for research.

Catalogue refresh uses official `GET https://api.openai.com/v1/models` with the selected account's credentials. API-key discovery reads `data[].id`; ChatGPT discovery reads `models[].slug`, `display_name` and `visibility`, preserving server ordering. A complete valid response is required before replacing the current scope. Failed discovery retains the last successful catalogue. Entries absent from a successful refresh become inactive; other accounts/routes are untouched. A successful catalogue is valid for new reviews for 24 hours, after which **Refresh models** is required.

Capability metadata takes precedence over the versioned compatibility registry, including explicit denial. An ID must still be returned for the actual account/route. The initial registry covered only four models and unnecessarily disabled Luna entries already present in the user's catalogue. The verified registry now covers all nine current account models:

| Exact models | Supported reasoning efforts |
|---|---|
| `gpt-6.3-astra`, `gpt-6.2-astra`, `gpt-6.2-sol`, `gpt-6.1-sol`, `gpt-6-astra` | `low`, `medium`, `high`, `xhigh`, `max` |
| `gpt-6.1-terra`, `gpt-6-sol`, `gpt-6-luna`, `gpt-5.6-luna` | `none`, `low`, `medium`, `high`, `xhigh`, `max` |

These exact models have documented native web-search support. Other IDs require explicit compatible provider metadata or a reviewed adapter update. No Claude model is fabricated; a future provider implements `IAiProvider` and its own authentication/discovery adapter.

### Code First effort catalogue

`dbo.ai_model_effort_levels` contains `id`, `ai_model_id`, `effort_code`, `display_name`, `sort_order`, `is_default` and `is_current`. Each row links to the existing account-scoped `ai_models` row, whose provider, name, version and exact ID identify the model. Effort codes are case-sensitive and have no global five-value CHECK; future providers can use different names. A unique model/code index prevents duplicates, and a filtered unique index permits one current default per model. The foreign key uses NoAction.

Populate or refresh derived effort choices from already saved model metadata and verified compatibility evidence, without a provider request:

```powershell
# The launcher builds the host into its versioned application cache.
# Replace these example paths with the installed runtime and built host.
# Run from the D:\Dream Alpha\Market Data working directory:
$dotnet = 'C:\path\to\dotnet.exe'
$hostDll = 'C:\path\to\AiReviewHost.dll'
& $dotnet $hostDll --reconcile-efforts
```

This command exits after local reconciliation and does not start a server or inference. Replay inserts and updates nothing when the catalogue is unchanged. Normal successful model discovery reconciles the affected account/route in the same SQL transaction. Removed choices stay stored as inactive. Default swaps clear the old default before assigning its replacement. The backend validates the selected effort again before dispatch and includes it in preview/cache fingerprints.

```sql
SELECT m.provider, m.model_name, m.model_version, m.model_id,
       e.effort_code, e.display_name, e.is_default
FROM dbo.ai_models AS m
JOIN dbo.ai_model_effort_levels AS e ON e.ai_model_id = m.id
WHERE m.is_current = 1 AND e.is_current = 1
ORDER BY m.provider, m.model_id, e.sort_order;
```

### Request diagnostics

The live review exposes **Request diagnostics** with a read-only metadata snapshot. It includes a generated client request ID, OpenAI request/response IDs, actual/requested model, selected effort and route, HTTP status/version/content type, elapsed time and time to first event/text, event-type counts, last sequence number, duplicate/out-of-order sequences, distinct web-call count, answer-character count, terminal event, incomplete reason, provider error code and `[DONE]` observation.

Distinct web calls count `web_search_call` item IDs, including searches/open-page actions; they do not count query strings. Receiving events proves activity rather than completion or useful progress. `[DONE]` alone never marks a review complete. Structured `response.incomplete` with `error:null` retains `incomplete_details.reason`.

Final metadata receipts are saved atomically under `.work/ai-request-diagnostics/*.json` for successful, failed and cancelled requests, including clean EOF. Receipt write failure is recorded without converting a successfully generated report into a failed result. Cancellation receipts use a separate bounded save attempt. No authorization headers, tokens, cookies, prompts, search queries, provider payloads, answer text or private reasoning are persisted in these receipts. Operational request/callback logging remains suppressed. Use the client/provider request IDs for support correlation; the closed historical HCLTECH request's missing IDs cannot be reconstructed retroactively.

## Local architecture and storage

- Node dashboard: `127.0.0.1:8791`; private .NET 10 `AiReviewHost`: `127.0.0.1:8792`.
- The launcher builds outside D: under `%LOCALAPPDATA%/DreamAlpha/ai-review/<project-hash>/`, then starts a parent-bound host. Source code and MarketData remain in the D: project. No automatic startup or recurring acquisition is installed.
- Only the Node gateway possesses a per-launch secret for `/api/ai/*`. Mutating dashboard calls require same-origin requests and a signed CSRF session. Host/path/junction checks and the read-only behavior of existing query routes remain.
- Credentials, registration IDs, scopes and real token-expiry facts are protected with Windows DPAPI CurrentUser under `.local/ai-auth/`, excluded from Git. Atomic credential updates preserve token rotation, policy confirmation and catalogue metadata. API keys have no invented expiry. No cookie/profile files or existing ChatGPT browser tokens are read.
- OAuth uses the documented dynamic local-client flow, PKCE/state/nonce and validated signed ID-token issuer/audience/expiry/identity. Callback: `http://127.0.0.1:8792/auth/callback`. Issued client IDs bind registrations/workspaces and are retained after a failed exchange for a manual retry. Sign-in creates no inference request.
- Completed reports are stored only in this browser's IndexedDB. The key includes exact prompt, provider, model, credential profile, billing route, IST week, effort, prompt version and tool version. Cache hits say **Served from browser cache** and retain the original actual model, route and completion time. **Refresh review** explicitly requests new research. Clearing browser site data removes these reports; there is no SQL review-results table.
- Request and callback query logging is suppressed. Secrets and full provider bodies are not operational log fields. The Node launcher does not kill an unrelated process occupying the AI port.

## Schema deployment and verification

Migration `20261212102810_AddAiModels` adds only `ai_models`, its constraints and scoped unique index. `scripts/Deploy-AiModels.ps1` first takes a native COPY_ONLY/CHECKSUM backup, applies the reviewed EF-generated SQL in `docs/sql/add-ai-models.sql`, then checks schema/history readback. It never takes the database offline. A pre-existing untracked table or unexpected starting migration history stops deployment.

Migration `20261212131230_AddAiModelEffortLevels` adds only the effort table, NoAction foreign key and two indexes. `scripts/Deploy-AiModelEfforts.ps1` applies its reviewed SQL after a new native checksum backup on E:. The database remains online on D:, and existing schema comparison passes. Effort rows are populated separately from existing model rows; migrations do not invent model access. Deployment receipts live in `.work/ai-effort-deployment-20261212/`.

The first D: backup failed with SQL error 112 (full disk), before migration. The successful pre-migration backup is on **E:/Dream Alpha/MarketData-AiReview-Backups/**; database files remain on D:. The initial comparison used a NULL-sensitive metadata filter that omitted legacy child objects before `ai_models` existed, causing a false post-check failure. All eight captured table definitions/indexes matched exactly; the fixed full comparison passes. Both original and corrected receipts are retained in `.work/ai-review-deployment-20261212/`. This check is a schema comparison, not an independent row-by-row audit of existing historical records.

Tests cover scoped model identity/JSON/Unicode, additive migration SQL, OAuth tampering and registration recovery, real DPAPI round-trip, atomic credential updates, catalogue failure retention, request shape, usage errors, current-week eligibility, scope/fingerprint validation, single active review, SSE/cancellation, CSRF/context injection and completed-only cache. No live allowance/API inference is part of the automated tests.

## Official references

- [Sign-in and local registration](https://developers.openai.com/siwc/token-sharing-open-source/sign-in)
- [Profiles and sessions](https://developers.openai.com/siwc/token-sharing-open-source/profiles-and-sessions)
- [Models and inference](https://developers.openai.com/siwc/token-sharing-open-source/models-and-inference)
- [Errors and recovery](https://developers.openai.com/siwc/token-sharing-open-source/errors-and-recovery)
- [Preview limitations](https://developers.openai.com/siwc/token-sharing-open-source/preview-limitations)
- [API model discovery](https://developers.openai.com/api/reference/resources/models/methods/list)
- [Reasoning guide](https://developers.openai.com/api/docs/guides/reasoning)
- [Model deployment checklist](https://developers.openai.com/api/docs/guides/deployment-checklist)
- [GPT-6 Luna capabilities](https://developers.openai.com/api/docs/models/gpt-6-luna)
- [GPT-5.6 Luna capabilities](https://developers.openai.com/api/docs/models/gpt-5.6-luna)

Live model availability and plan eligibility remain account-specific. The catalogue is populated after the user completes the first connection; an empty table before connection is intentional.
