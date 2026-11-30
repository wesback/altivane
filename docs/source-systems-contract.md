# Source Systems Contract

Status: synthetic demonstrator contract.

## Port

Code: `AirlineDemo.Api.SourceSystems.ISourceSystem<TPayload>` (`backend/AirlineDemo.Api/SourceSystems/ISourceSystem.cs`).

| Method | Parameters | Returns |
|---|---|---|
| `ListAsync` | `string caseId`, optional `CancellationToken` | `SourceReadResult<IReadOnlyList<SourceRecord<TPayload>>>` |
| `GetAsync` | `string caseId`, `string recordId`, optional `CancellationToken` | `SourceReadResult<SourceRecord<TPayload>>` |

The port is read-only. It has no write, update or delete members, and it has no properties or events. Every read is scoped by `caseId`. Identity, role and case-scope checks happen on the server before a port is called.

## Record envelope: `SourceRecord<TPayload>`

`TPayload` is a class and is typed per `kind`.

| Property | Type | Rule |
|---|---|---|
| `sourceId` | string | Non-empty. One of `technical`, `maintenance`, `finance`, `records`, `contracts`. |
| `recordId` | string | Non-empty. |
| `recordVersion` | integer (JSON number) | Positive integer, 1 or greater. |
| `asOf` | date | UTC calendar date, serialized as `YYYY-MM-DD`. In C# this is a `DateOnly`. The default value is invalid. |
| `caseId` | string | Non-empty. Must equal the requested case. |
| `kind` | string | Non-empty. |
| `stale` | boolean | `true` when `asOf` is older than the scenario date (DD-007). |
| `payload` | object | Non-null, typed per `kind`. |
| `synthetic` | boolean | Must be `true`. `false` is rejected. |

`SourceRecord<TPayload>.Validate(requestedCaseId)` returns every violation. An empty list means the record is valid. A record whose `caseId` differs from `requestedCaseId` is rejected and must never be returned.

## Technical payloads

| Kind | Field | Type and accepted values |
|---|---|---|
| `utilization` | `periodStart` | String date, `YYYY-MM-DD`; first day of the reserve month. |
| `utilization` | `periodEnd` | String date, `YYYY-MM-DD`; last day of the reserve month. |
| `utilization` | `hours` | Non-negative decimal string; flight-hour utilization. |
| `utilization` | `cycles` | Non-negative decimal string; cycle utilization. |

An `applicability` payload contains exactly `requirementId` (required, non-empty string), optional `regime` (`EASA`, `FAA-91`, `FAA-121`, `Other`, `Cape Town`, `GDPR`, `IFRS 16`, `EU sanctions`, `US sanctions` or `UK sanctions`), and optional `responsibleParty` (`lessee-operator`, `lessor`, `camo` or `unassigned`). An unlisted value or any additional field is rejected. The fixture applicability record for `case-001` uses the synthetic requirement `SYN-AD-LEG-014`.

### Case evidence projection

`GET /api/v1/cases/{caseId}/compliance-evidence` returns a metadata-only, read-only view of one stored evidence basis. `decisionId=<positive integer>` selects a technical-review audit sequence; without it the latest technical review is selected, or the latest basis when no review exists. Unknown query parameters and malformed IDs return `400 / invalid_request`; unsupported versions return `400 / unsupported_contract_version`. Missing sessions return `401 / unauthenticated`; denied roles, out-of-scope cases and absent decisions return `404 / not_found`. Corrupt or inconsistent stored evidence returns `422 / evidence_incomplete`. POST, PUT, PATCH and DELETE return 405 without writing.

The endpoint takes one case snapshot and never refreshes source systems. Regimes and responsible parties come only from validated applicability pins on that basis. A later source version or assessment cannot rewrite an earlier decision's evidence. Each reference contains only `sourceId`, `recordId`, `recordVersion` and `access`; source payloads, document text and decision reasons are excluded. Decision metadata contains the audit sequence, event identity, actor, role, timestamp and accept/reject value.

This endpoint has an explicitly approved, additive presenter exception to SRC DD-023: an in-scope presenter may see pinned identifiers and versions from every source, with `access: not_permitted` still marking the lack of source-payload access. Existing source and dossier APIs are unchanged. Technical, finance and legal reviewers retain their original per-source permissions. References denied to those roles have null record identity and version. Legal reviewers cannot see technical applicability tags, so receive no regime groups. Executives and unknown roles have no access to this endpoint.

`met_by_evidence` means a supported, basis-pinned baseline assessment and an accepting technical review, not a regulatory determination. `not_assessed` reflects a matching, unassessed specialist flag with complete applicability and evidence. Missing, stale, duplicate or unassigned tags, absent evidence, denied evidence metadata, unresolved witnesses and rejected findings produce `needs_review`. Matching uses the exact requirement ID and regime; EU, US and UK sanctions are separate. A basis-wide review is shown separately from requirements linked to assessed findings. Untagged flags and assessment requirements remain visible as needing review where their metadata is permitted. No regime is inferred from a flag or added by the client.

## Finance payloads

`FinancePayload` is shared by exactly four finance kinds. Every value is a string; a payload must contain exactly the fields listed for its kind.

| Kind | Required payload fields |
|---|---|
| `rent` | `recordedAmount` (non-negative decimal string), `collectedAmount` (non-negative decimal string), `currency` (three uppercase letters), `period` (string, `YYYY-MM`), `dueDate` (string, `YYYY-MM-DD`) |
| `maintenance_reserve` | `recordedAmount` (non-negative decimal string), `collectedAmount` (non-negative decimal string), `currency` (three uppercase letters), `period` (string, `YYYY-MM`), `dueDate` (string, `YYYY-MM-DD`), `rateBasis` (`per_flight_hour` or `per_cycle`), `rate` (non-negative decimal string) |
| `security_deposit` | `recordedAmount` (non-negative decimal string), `collectedAmount` (non-negative decimal string), `currency` (three uppercase letters), `period` (string, `YYYY-MM`), `dueDate` (string, `YYYY-MM-DD`) |
| `reserve_reimbursement` | `recordedAmount` (non-negative decimal string), `collectedAmount` (non-negative decimal string), `currency` (three uppercase letters), `period` (string, `YYYY-MM`), `dueDate` (string, `YYYY-MM-DD`), `claimId` (string), `status` (`claimed`, `approved` or `paid`) |

`FinanceRecordValidator` rejects unknown kinds, missing fields and fields not listed for that kind. Reserve drafts consume only `maintenance_reserve` and `reserve_reimbursement`: billed is `recordedAmount`, collected is `collectedAmount`, underbilled is the non-negative difference, and overdue is underbilled when `dueDate` is before the draft period's last calendar day. Reimbursable is `recordedAmount` only for an approved or paid reimbursement. The draft total is the sum of underbilled amounts; it makes no profit, revenue or cash-recognition claim.

The source-fed reserve calculation reads `rateBasis` (`per_flight_hour` or `per_cycle`) and `rate` (a non-negative decimal string) from pinned `maintenance_reserve` records. It multiplies the matching pinned technical `hours` or `cycles` by that rate, rounds each calculation line to cents with midpoints away from zero, and then sums the rounded lines. `reserve_reimbursement` records remain separate finance lines with their own `claimId` (non-empty string) and `status` (`claimed`, `approved` or `paid`); billed, collected, underbilled, overdue and reimbursable remain separate values. Each calculated reserve line cites both the technical utilization record and the finance rate record by `(sourceId, recordId, recordVersion)`. A missing or non-available required source blocks the draft rather than treating its value as zero.

Calculated lines also expose `unitsExact` and `unitRateExact` as invariant decimal strings, along with the source currency and the rate unit when available. A calculation combining explicitly different rate currencies is blocked; missing currency is not inferred.

## Contracts payloads

The obligation evaluator consumes `obligation_clause` records from the latest committed source-basis pins. The `payload` contains these string fields:

| Field | Type and meaning |
|---|---|
| `clauseId` | String identifier of the contract clause. |
| `obligation` | String obligation name. |
| `noticeWindowStart` | String date in `YYYY-MM-DD` format; inclusive first day of the notice window. |
| `noticeWindowEnd` | String date in `YYYY-MM-DD` format; inclusive last day of the notice window. |
| `noticeWindowDays` | String number of days in the notice window. |

The evaluator uses the pinned record envelope's `asOf` date for the scenario date and cites the clause by its exact `(sourceId, recordId, recordVersion)` tuple. It does not read live contracts records or send notices.

### Specialist review flags

The `specialist_flag` kind contains exactly the following string fields:

| Field | Accepted values |
|---|---|
| `relatedRequirementId` | Non-empty requirement identifier, matched ordinally and case-sensitively. |
| `topic` | `sanctions`, `cape_town`, `ifrs16`, `gdpr` or `other`. |
| `result` | `specialist_review_required` or `not_assessed`. |
| `regime` | Required only for `sanctions`; exactly `EU`, `US` or `UK`. It is absent for all other topics. |

Unknown or missing fields, empty base values, unsupported topic/result values and regime fields on non-sanctions flags invalidate the contracts source during fixture initialization. An assessment is related to a flag only through an explicit, exact `relatedRequirementId`. A matching `specialist_review_required` or `not_assessed` result routes to internal review without creating a mock request or acceptance event. Sanctions results apply only to the named regime; a different regime remains `not_assessed`. These outcomes are not clearance, compliance, recoverability, legal, financial or accounting conclusions. In particular, an `ifrs16` flag does not classify a lease, assess impairment or recognize an accounting amount.

The `cape_town_interest` kind is a separate typed evidence payload with exactly these fields:

| Field | Type and accepted values |
|---|---|
| `internationalInterestRef` | Non-empty string reference. |
| `registrationRef` | Non-empty string reference. |
| `idera` | `present`, `absent` or `not_recorded`. |
| `stateDeclarationNoted` | JSON boolean. |

The payload has no `relatedRequirementId` field. A finding that relies on this evidence must have a `relatedRequirementId` matching exactly and case-sensitively a `specialist_flag` whose topic is `cape_town`; otherwise assessment refuses the finding. A matching finding is routed to internal review and includes a source-record witness and the typed evidence. The evidence does not determine priority, remedy, outcome, recoverability or any legal result.

## Fixture cases

Each of the five sources (`technical`, `maintenance`, `finance`, `records`, `contracts`) ships one fixture file under `backend/AirlineDemo.Api/Fixtures/sources/` with a manifest (`<source>.manifest.json`). The manifest lists `owningCaseIds`, the SHA-256 digest of the fixture file and the record count of every source. Every record's `caseId` must be one of the owning IDs, and each source holds at least one record for `case-001`, `case-a`, `case-b` and `case-c`.

| Case | Scenario the case exists to show | Where |
|---|---|---|
| `case-001` | The core return-readiness case. | all five sources |
| `case-a` | Engine maintenance history supports the records-gap scenario. | `maintenance`: kind `maintenance_history` (`SYN-MH-A-0003`) |
| `case-b` | A technical engine identity and a component-release index. A source-mode test supplies a conflicting document serial to exercise review. | `technical`: `tech-b-component-001`; `records`: component-release document `SYN-DOCB002` |
| `case-c` | Each of the five sources contains baseline case data; records also indexes one document as blocked. | `records`: `SYN-DOCC003`, `parseStatus` `blocked` |
| `cp-case-a` | A synthetic case-pack review with previous-month utilization, two USD reserve rates and a return-condition notice clause. | `technical`, `finance`, `contracts`; the existing `maintenance` task card is separate. |

The records source uses ARR's document identifiers and versions for the `case-001` evidence index: `release-to-service` is `DOC-01`, `shop-visit-record` is `DOC-02`, and `component-release` is `DOC-03`; each is version `1`.

The new finance records use the typed kind `maintenance_reserve` with the common fields (`recordedAmount`, `collectedAmount`, `currency`, `period`, `dueDate`, `rateBasis`, `rate`). The `case-001` finance records keep their earlier kinds.

The contracts fixture contains seven synthetic `specialist_flag` records: one each for `cape_town`, `ifrs16`, `gdpr` and `other`, and three for `sanctions` (regimes `EU`, `US` and `UK`). Each record has a distinct related requirement identifier and one of the accepted result values. It also contains one synthetic `cape_town_interest` record with reference-only values and no legal conclusion.

Six technical applicability records on `case-001` cover the Cape Town, GDPR, IFRS 16 and EU/US/UK sanctions requirement IDs. Their responsible party is `unassigned`: the fixture does not invent a customer's ownership decision, so these rows need review. IATA is absent because no applicability record establishes it.

The current source-fixture set is version `1.1.7`. Earlier supported versions remain valid, but publication refuses changed content under an already-published version. Every manifest declares the complete count table: technical 23, maintenance 7, finance 13, records 10 and contracts 29.

### Fixture validation

The loader computes SHA-256 from each fixture and checks it against its manifest, along with schema, version, date, counts and case ownership. It requires no signing key or detached signature in any environment; legacy signature files are ignored and do not authenticate the current pack. A hash detects a mismatch but does not establish authorship if both the fixture and manifest change. Repository review is the trust boundary for these synthetic files.

The digests and record counts that each `*Source.cs` carries in `CoreManifest` must match the manifest and the fixture file; the tests refuse a mismatch.

## Read outcomes: `SourceReadResult<TSuccess>`

Each outcome is a distinct type.

| Type | Meaning | Error code |
|---|---|---|
| `SourceReadSucceeded<TSuccess>` | Successful list or get. A list may be empty. | none |
| `SourceUnavailable<TSuccess>` | The source is in `unavailable` mode (DD-007). | `source_unavailable` |
| `UnknownSource<TSuccess>` | The source identifier is not registered. | unknown source |
| `SourceRecordNotFound<TSuccess>` | The source is available, but no record in this case has the requested `recordId`. | not found |

`source_unavailable` is never represented as an empty successful list. Callers must handle each outcome separately.

## Source-mode reads and dependent findings

Reads apply each case mode without changing fixture data: `available` returns the fixture result, `unavailable` returns
`SourceUnavailable<T>` without calling the port, `stale` sets `asOf: 2026-09-30` and `stale: true`, and `conflicting`
returns each record plus a simulated alternate version whose `recordVersion` is one greater; the list preserves both, and get returns the alternate.

Assessments compare technical serials cited by document witnesses with source serials for the claimed component
(for example, `Engine` matches `engine_1`, not `apu_1`). Unavailable or stale dependent
findings route to `Review` with reason `source_unavailable` or `source_stale`; mismatch or conflicting mode routes to
`Review` with reason `source_conflict`. Claims retain document witnesses and source witnesses named
`source:<sourceId>:<recordId>:v<recordVersion>`. Non-available modes create no mock requests or accepted events. Only available
mode refreshes pinned basis content; stale/conflicting reads are assessment-only. Basis history uses the append-only
`ICaseStateStore.Commit(scope, expectedRevision, ...)` operation.

## Records envelopes

`GET /api/v1/cases/{caseId}/sources` returns a read-only summary with exactly
`contractVersion`, `fixtureVersion`, `caseId`, `caseRevision` and `sources`.
`contractVersion` is `1`; `fixtureVersion` is the verified source-fixture version.
The `sources` array contains exactly `technical`, `maintenance`, `finance`,
`records` and `contracts`, in that order. Every status contains exactly
`sourceId`, `mode`, `capabilityLabel` (`Simulated`) and `coverage`.
Coverage is true only when the mode is `available` and at least one source record
belongs to the requested case.

Only a role allowed to read a source's records receives that status's integer
`recordCount`, boolean `pinnedInBasis` and `recordsInUse`. The detail matrix is
the same as the direct source-read matrix below. Each `recordsInUse` entry
contains only `sourceId`, `recordId` and `recordVersion` from the current
source-basis pins; source payloads and free-form text are never included.
Presenters and executives receive summaries without those detail fields. An
unknown role receives 403, while a missing or out-of-scope case is a bodyless
404. A serialized summary larger than 65,536 bytes returns 422 with
`error.code = source_payload_limit` and no partial summary. Unauthenticated
requests return a coded 401; unsupported integer route versions return a coded
400 with `error.code = unsupported_contract_version`.

`GET /api/v1/cases/{caseId}/sources/{sourceId}/records` returns exactly
`contractVersion`, `caseId`, `sourceId` and `records`. Each record contains exactly
`sourceId`, `recordId`, `recordVersion`, `asOf`, `caseId`, `kind`, `stale`,
`payload` and `synthetic`.

`GET /api/v1/cases/{caseId}/sources/{sourceId}/records/{recordId}` returns exactly
`contractVersion`, `caseId`, `sourceId` and `record`, whose value has the same
record shape. Both successful envelopes use the integer `contractVersion: 1`.
For the `records` source, each fixture payload must contain
`containsPersonalData` as a JSON boolean. A returned records payload contains
exactly `documentId`, `documentVersion` and `containsPersonalData`; fixture-only
fields, including synthetic personal-data fields, are not serialized in either
the list or get response.
The endpoint uses the case-scoped read-only `ISourceSystem<TPayload>` port and
bounded source-read admission service. Identity, role and requested-case scope
are checked before admission or source access; a returned record for another
case is rejected before serialization.

## Role access and specialist evidence packets

Direct record reads follow this matrix; all unlisted pairs, including unknown roles, are denied before port access.

| Role | Sources readable through the record endpoints |
|---|---|
| `technical-reviewer` | `technical`, `maintenance`, `records` |
| `finance-reviewer` | `technical`, `finance` |
| `legal-reviewer` | `contracts`, `records` |
| `presenter` | none |
| `executive` | none |

Presenters and executives may see source summaries, not records; no source write, mode-change, network-fetch, approval or request endpoint is exposed.

Managed specialists have no tools and never call these endpoints. The API reads
each specialist's sources through the same governed read-only port and builds
one role-scoped evidence packet, delimiting returned JSON as untrusted. Reads
count against the existing source-read and specialist token limits.

| Specialist role | Sources in its evidence packet |
|---|---|
| `records-digitisation` | `records` |
| `utilisation-reserves` | `technical`, `finance` |
| `transition-planning` | `maintenance`, `records` |
| `credit-sanctions-monitoring` | `contracts` |
| `contract-compliance` | `contracts` |

Every coded error response contains exactly `contractVersion` and `error`, and
the error contains exactly `code`. An unavailable source returns HTTP 503 with
`error.code = source_unavailable` and no `records` or `record` property.
Unsupported integer path versions, including `/api/v2/...`, return HTTP 400
with `error.code = unsupported_contract_version`. These errors never include
source error details, record payloads or case data. An unauthenticated request
returns a coded 401; an out-of-scope or missing case returns the same bodyless
404. POST to either records path returns a bodyless 405 without accessing a
source.

## Source pins in a case basis

Gathered source basis content is JSON with `format: "source-record-pins-v1"` and a non-empty `pins` array. Each pin has the exact `sourceId`, `recordId`, `recordVersion` tuple, a complete source-record envelope in `content`, and `contentDigest` (lowercase SHA-256 of the UTF-8 content). Envelope JSON is compact; object properties are recursively sorted ordinally and array order is preserved. Pins are sorted by source ID, record ID, then numeric version. The store rejects empty, malformed or duplicate pins and verifies the envelope tuple and digest.

Legacy evidence gathering is unchanged: identical gathered inputs do not append a version; changed record content or version appends a later `BasisVersion`. For an enrolled arrival, each successful non-empty source retrieval appends one new basis version that merges the retrieved source pins with pins from the preceding version. An exact replay of that retrieval command returns its original receipt without another source read, audit event or basis append. Empty, stale, conflicting or unavailable reads do not add pins.

Every append uses `ICaseStateStore.Commit(scope, expectedRevision, ...)`, which validates pins and the append-only digest chain under the store lock. Earlier content and digests are never rewritten. A stale revision rejects the whole commit without adding a basis or audit event.

## Decision dossier export

`GET /api/v1/cases/{caseId}/decisions/{decisionId}/dossier` exports one recorded technical-review decision, where `decisionId` is the audit sequence. Only an in-scope `technical-reviewer` whose role matches the stored decision role may read it. The success envelope contains exactly `contractVersion`, `caseId`, `decisionId`, `exportedAt`, `basis`, `policyVersion`, `traceId`, `decision`, `auditEventIds`, `contentHash`, `synthetic` and `limitations`. `basis` contains exactly `basisId`, `basisVersion`, `documents`, `sourcePins` and `requirements`. A document contains `documentId` and string `documentVersion`; a source pin contains `sourceId`, `recordId` and integer `recordVersion`; a requirement contains `id`, integer `version`, `regime` and `responsibleParty`. `decision` contains `actorId`, `role`, `time`, `reason` and `outcome` (`approved` or `rejected`). `auditEventIds` copies the opaque identifier persisted in the decision audit detail, not its sequence. `sourcePins` contain only the pinned identifier/version tuples; no source payload or document text is serialized.

`contentHash` is lowercase SHA-256 over every success field except `exportedAt` and `contentHash`; repeated exports therefore have identical bytes after removing `exportedAt`. `synthetic` is `true`. `limitations` contains exactly `Not a certification.`, `Not an approval.`, `Not a legal conclusion.`, and `The SHA-256 contentHash is a checksum only and does not prove publisher identity or origin.` A missing or inconsistent decision, basis, audit identifier, document or requirement returns 422 with `{"contractVersion":1,"error":{"code":"dossier_incomplete","message":"Dossier is incomplete."}}` and no dossier. Unsupported versions return 400 `unsupported_contract_version`; missing and inaccessible decisions return the same 404 body `{"contractVersion":1,"error":{"code":"not_found","message":"Not found."}}`.

## Source-mode command

`POST /api/v1/cases/{caseId}/sources/{sourceId}/mode` changes the simulated mode of one of the five sources. The command requires an authenticated `presenter` session, a case scope, a valid anti-forgery token, and a JSON body with `commandId`, `expectedRevision` and `mode`. The server derives the actor, timestamp and audit reason; client-supplied attribution is ignored.

Validation order is authentication, presenter role, case scope, anti-forgery token, required command fields and command ID length, source and mode values, then replay lookup. The command ID is bound to its original actor, case, source, mode and expected revision. An exact authorized replay returns the original receipt; a different actor or payload conflicts. Accepted changes use `ICaseStateStore.Commit(scope, expectedRevision, ...)` so a concurrent revision change is rejected atomically. Only an accepted change appends a source-mode audit event.

Every response body uses `contractVersion: 1`. A successful change or exact replay returns exactly this receipt shape:

```json
{
  "contractVersion": 1,
  "commandId": "cmd-1",
  "caseId": "case-001",
  "sourceId": "technical",
  "priorMode": "available",
  "newMode": "unavailable",
  "priorRevision": 1,
  "newRevision": 2,
  "auditEventId": "audit-4"
}
```

Every error response contains exactly `contractVersion` and `error`; the error contains exactly `code` and `message`. Error responses do not include case data or a receipt.

| Status | Code | Message |
|---|---|---|
| 401 | `unauthenticated` | `Not signed in.` |
| 403 | `forbidden` | `Only a presenter can change source modes.` |
| 404 | `not_found` | `Case not found.` |
| 403 | `anti_forgery_failed` | `Anti-forgery validation failed.` |
| 400 | `invalid_request` | `commandId, expectedRevision and mode are required.` |
| 400 | `invalid_request` | `commandId must be at most 64 characters.` |
| 400 | `invalid_request` | `Request body must be a valid source-mode command.` |
| 422 | `unknown_source` | `Source is not one of the five case sources.` |
| 422 | `invalid_mode` | `Mode must be available, unavailable, stale or conflicting.` |
| 409 | `command_id_conflict` | `This command ID was already used for a different command.` |
| 409 | `stale_revision` | `The case revision has changed; reload and retry.` |
| 422 | `mode_unchanged` | `The source already has this mode.` |

`backend/AirlineDemo.Api.Tests/SourceModeCommandTests.cs` verifies complete response envelopes and the authorization, validation-order, replay, audit and expected-revision protections.

## Tests

`backend/AirlineDemo.Api.Tests/SourcePortContractTests.cs` covers AC-001 (`PortExposesCaseScopedReadOperationsOnly`) and AC-002 (`RecordRequiresCompleteProvenanceAndSyntheticFlag`). `UnavailableAndUnknownSourcesHaveDistinctTypedResults` covers the port's typed results (FR-001) and is not the AC-003 test: AC-003 is proved at the endpoint, by the unsupported-version, unauthenticated and direct-read 503 `source_unavailable` cases.

## Limitations

All data is synthetic. This contract is not an integration with any real maintenance, ERP, records or lease-management product.
