---
title: "Aircraft return-readiness threat model"
description: "STRIDE and agentic-AI threat analysis for the synthetic return-readiness demonstrator, its trust boundaries, controls and production residual risks."
ms.date: 2026-11-27
ms.topic: concept
---

## Scope and claims

This threat model covers the synthetic ASP.NET Core API, React reviewer client,
governed source readers, evidence intake, managed model route, persistence and
the declared Azure platform in this repository. It assesses demonstrator
controls and explicit production gaps. It is not a penetration test, deployment
attestation, legal analysis or aviation safety certification.

The system has two separate authority planes:

* The API owns authentication, case scope, policy, deterministic findings,
  decisions, audit records and permitted actions.
* Foundry specialists and the stateless supervisor provide validated advisory
  text. They have no model tools, write authority or independent approval rights.

```mermaid
flowchart LR
  browser[Reviewer browser] -->|HTTPS, session and anti-forgery| api[ASP.NET Core API]
  api -->|authorized state mutations| sql[Private Azure SQL]
  api -->|versioned evidence blobs| blob[Private Blob Storage]
  pdf[Untrusted PDF] --> worker[Isolated PDF worker]
  worker --> api
  api -->|fixed evidence packets| gateway[Private API Management]
  gateway --> foundry[Foundry specialists and supervisor]
  api --> telemetry[Private telemetry path]
  publisher[Release publisher] -->|signed image and exact identities| registry[Private container registry]
```

## Protected assets

| Asset | Required properties |
| --- | --- |
| Case state, evidence basis and append-only audit | Confidentiality, integrity, exact replay and restart recovery |
| Reviewer identity, role, case scope and CSRF state | Authenticity, least privilege and session integrity |
| Synthetic evidence and source records | Provenance, version binding, stale-evidence detection and safe parsing |
| Model inputs, outputs and citations | Minimization, grounded citations and no unauthorized action |
| Model and agent identities | Exact configuration, version and deployment binding |
| Secrets, certificates and managed identities | No tracked secrets, no shared keys and least-privilege access |
| Release artifacts and infrastructure definitions | Reproducible provenance and tamper detection |
| Telemetry and assurance receipts | Redaction, freshness and operational availability |

## Trust boundaries and assumptions

1. The browser is untrusted for authorization decisions. The server derives
   identity, role and case scope from its session and fixture roster.
2. Uploaded records and provider responses are untrusted input. Their text
   cannot select tools, authorize action or alter server policy.
3. Model endpoints are outside the application's authority boundary. The
   gateway validates configuration identity, and the API validates every
   response.
4. The deployment assumes managed identities and private data-plane paths. A
   Terraform declaration is evidence of intent, not proof that a live resource
   matches the declaration.
5. All repository data is synthetic. Production adoption requires a separate
   privacy, identity, retention and regulatory assessment.

## STRIDE and agentic threat analysis

| Threat | Affected boundary | Implemented controls | Residual risk and production target |
| --- | --- | --- | --- |
| Spoofing of a reviewer or session | Browser to API | Shared demo passcode, bounded per-source throttle, HttpOnly/Secure/SameSite cookie, CSRF token, server-side role and case-scope checks, presenter-only reset | Demo personas do not prove independent human identity; replace with Entra ID SSO, MFA, conditional access and accountable audit identities |
| Spoofing of a model gateway or credential | API to model | HTTPS-only gateway URI validation rejects localhost, IP literals, direct Foundry/Azure OpenAI service hosts and user info; managed identity token requests are lazy and limited to the approved APIM route | DNS ownership and private network reachability require live verification; use Entra application identity and exact APIM audience checks |
| Tampering with a case basis, receipt or decision | API to SQL | Current revision checks, evidence hashes, exact replay fingerprints, scoped reads, persisted request receipts and append-only audit grants | In-memory fleet state is not durable; adopt durable coordination and consider SQL Ledger or an independent audit store for tamper evidence |
| Repudiation of a review or release | Review and release paths | Decisions record actor, reason and evidence identity; agent identity and configuration digests are pinned; signed-image release controls are declared | Demo actors are selectable personas; production requires Entra IDs, approval separation and live evidence-retention verification |
| Information disclosure through prompts or telemetry | Evidence to model and telemetry | Role-scoped packets, evidence identifiers and bounds, no raw document forwarding beyond selected evidence, telemetry attribute allowlist/redaction, secret-free tracked configuration | Free text and unanticipated data categories remain hard to classify; production requires privacy review, data loss prevention and field-level minimization |
| Denial of service through model, parse or authentication load | API, source, PDF and model paths | Workload admission limits, request budgets, token caps, call and elapsed-time limits, bounded auth stores, PDF page/size limits and no retry policy on arbitrary provider failures | Synthetic fixtures do not prove capacity; add rate limiting/WAF, autoscale controls, load testing and operator runbooks |
| Elevation through prompt injection or unauthorized model action | PDF/source to model | Specialists have no tools; the API constructs packets; Foundry Prompt Shields and harm/PII filters apply; response validation rejects unknown citations and affirmative authority claims while permitting explicit abstentions | Pattern matching and provider filters are not complete; retain human gates, adversarial evaluations and explicit fail-closed modes |
| Fabricated citations or overclaimed readiness | Model to reviewer | Every cited evidence ID must be admitted to the packet; schema, usage, target and version checks run before projection; consequential conclusions such as airworthiness or release approval are blocked | Reviewers can still rubber-stamp valid-looking evidence; production needs qualified-role procedures and decision-quality monitoring |
| Unauthorized action triggered by generated text | Model to API | The model returns JSON text only; deterministic executors choose permitted actions from server policy; no tool calls or model-authored command execution are registered | Future tool adoption is a new trust-boundary change and requires a separate design and evaluation gate |
| Direct-endpoint bypass or SSRF | API configuration to network | Gateway policy accepts only HTTPS APIM-style hosts and rejects direct Foundry, Azure OpenAI, Cognitive Services, localhost and IP-literal hosts; no caller-controlled URL selects the backend | Host allowlists do not resolve DNS or prove network isolation; add a fixed deployment inventory and live negative-path checks |
| Stale or replayed evidence | Source and response paths | Source pins include record identity, version and digest; requests, responses and decisions bind to the current basis; exact replays are idempotent and changed envelopes conflict | Recovery across multiple replicas needs durable coordination and tested retry behavior |
| Malicious PDF or parser escape | Upload to worker | The isolated PDF worker imposes size/page/memory/time limits; PdfPig extracts text only; scripts, forms, embedded files and OCR are not executed; malformed PDFs fail as retryable processing errors | The worker depends on parser correctness and OS isolation; production should retain sandboxing, patching and fuzz/corpus tests |
| CI or supply-chain compromise | Source to release | Pinned package sources and dependencies, source guards, gitleaks, signed image expectations, digest-based deployment and tracked-file leak checks are declared in CI | A public pull request must not execute on a private runner; the runner switch and history purge are mandatory pre-publication operator gates |

## Storage control trade-off

The Blob account deliberately keeps `public_network_access_enabled = false`
while its network rules use `default_action = "Allow"` and ignore
`network_rules[0].private_link_access`. This is a Microsoft Defender for Storage
contract: its security-managed scanner can attach a private-link access entry to
the disabled public data-plane surface. A normal request still cannot use the
public endpoint. This is not permission to expose Blob publicly and must not be
changed to a shared-key, IP-rule or public-endpoint design. The
[deployability test](../../infra/terraform/tests/deployability.tftest.hcl)
preserves this contract.

## Detection and recovery

* Application and gateway telemetry flows to private Application Insights and
  Log Analytics resources. Platform diagnostics now cover SQL, Key Vault, Blob,
  ACR and APIM.
* Telemetry records bounded metadata, counts, durations and error categories.
  Raw prompts, document text, passcodes and cookies are not approved attributes.
* SQL retains 35-day point-in-time restore; Blob versioning and soft delete retain
  14 days; these settings do not prove a successful restore.
* Security alerts cover repeated scope failures, integrity failures and exhausted
  budgets. They notify operators but do not cap spend.

## Production residual risks

The following risks are intentionally not closed by the demonstrator:

* Replace the shared passcode and selectable personas with Entra ID SSO, MFA and
  conditional access.
* Introduce managed non-human workload identity, such as Entra Agent ID, where
  provider and deployment contracts support it.
* Add WAF and Azure Front Door or equivalent edge controls before exposing a
  production endpoint.
* Persist fleet runs, approval checkpoints and simulated outbox state in a
  multi-replica-safe store; define leases, idempotency and recovery.
* Evaluate SQL Ledger or an independent append-only audit service for tamper
  evidence beyond SQL permissions.
* Exercise backup restore, regional failure, parser incident response, model
  outage and key/credential rotation.
* Complete live privacy, regulatory, data-retention and processor reviews before
  admitting non-synthetic records.

## Security validation

Local evidence should include real-host endpoint tests, negative gateway and
role cases, response-validator adversarial fixtures, PDF fault cases, Terraform
contract tests, source and secret scanning, and dependency audit gates. Live
private-route, identity, quota, restoration and WAF behavior remain
`not-run` until an approved environment test records them.
