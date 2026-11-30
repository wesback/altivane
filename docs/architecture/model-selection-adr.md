---
title: "Model selection for the return-readiness demonstrator"
description: "Architecture decision for the pinned GPT-5 runtime, the GPT-6 Luna scale target, and the GPT-6.1 Terra benchmark."
ms.date: 2026-11-27
ms.topic: concept
status: accepted
---

## Status

Accepted for the current synthetic demonstrator. Live quality, latency, safety
and cost evidence remains `not-run`; this decision does not activate a
production model solely from catalog or configuration evidence.

## Context

The application enforces per-role input and output budgets before specialist
calls. It uses `Microsoft.ML.Tokenizers` 2.0.1 and
`TiktokenTokenizer.CreateForModel(modelName)`. An unsupported tokenizer mapping
is a hard `tokenizer_unavailable` failure. Guessing an encoding would make
budget enforcement unauditable.

The checked-in runtime and judge both use `gpt-5`, version `2025-08-07`, with
`DataZoneStandard` capacity 10 in
[the demo platform profile](../../config/demo-platform.json). The
[approved model manifest](../../config/model-manifest.json) binds the same
model and version. The application still restricts specialists to text-only
advisory responses with no model tools.

The [specialist evaluation fixture](../../backend/AirlineDemo.Api.Tests/Fixtures/FoundryEvaluation/README.md)
pins its inputs and expected contracts. It exercises deterministic validation,
not adaptation to newly issued requirements or live model quality. Results from
an actual run require the approved assurance procedure and separate evidence.

## Decision

Use `gpt-5` (`2025-08-07`) as the current pinned runtime and judge model. Treat
GPT-6 Luna as a scale cost/latency target that remains blocked until an exact
tokenizer mapping or an equally exact preflight counting contract is verified.
Treat GPT-6.1 Terra as a quality and long-context benchmark, not as the
production selection.

The decision is based on the highest-priority control: exact preflight request
accounting. GPT-5 is the only candidate in the comparison set that the
repository's pinned tokenizer accepts and that has a documented Azure Responses
identity and EU Data Zone Standard profile.

## Comparison

| Candidate | Cost evidence | Latency evidence | Quality evidence | EU Data Zone evidence | Exact tokenizer/budget evidence | Decision |
| --- | --- | --- | --- | --- | --- | --- |
| GPT-5 `2025-08-07` | No live bill; model-token cost is not inferred from another model's price | No live p50/p95 result | Local fixture and policy tests can validate the bounded API contract, not live model quality | Selected in the checked-in Sweden Central `DataZoneStandard` profile | Accepted by the pinned `Microsoft.ML.Tokenizers` 2.0.1 mapping | Current runtime and judge |
| GPT-4.1 prior baseline | Historical list prices and prior estimates are insufficient for the current release | No current comparative p50/p95 result | Historical deterministic and evaluation scaffolding does not prove current quality | Previous profile evidence exists, but it is not the approved current identity | Known mapping, but the model is not the chosen current contract | Retained only as a historical baseline |
| GPT-6 Luna | No measured cost | Expected small-packet parallelism is a design hypothesis | No live evaluation gate passed | Azure catalog research supports a Data Zone route candidate, not deployed capacity | The pinned tokenizer rejects the tested Luna identity; the checked-in APIM route has no verified provider input-count operation | Scale target, currently blocked |
| GPT-6.1 Terra | No measured cost | Higher long-context and timeout risk is a benchmark concern, not a measurement | Candidate quality benchmark only; no measured pass against the specialist fixture | Data Zone availability and subscription capacity must be proved at evaluation time | No exact current tokenizer claim is made | Benchmark, not selected |

## Alternatives considered

### Keep GPT-4.1

Rejected for the current pin. It is the historical baseline, not the model
bound by the approved manifest. A prior fixture or a familiar baseline does not
override the explicit version, tokenizer and deployment contract.

### Select GPT-6 Luna now

Rejected until its tokenizer and budget path are exact. The pinned tokenizer
rejects the tested Luna identity. OpenAI documents a preflight input-token
operation, but the inspected Azure route and current APIM definition do not
establish that operation as available. The post-response APIM token limiter is
not a preflight exact counter.

An `o200k_base` substitution was rejected because no authoritative mapping
assigns that encoding to Luna. It could make token accounting look available
while counting the wrong units.

### Select GPT-6.1 Terra now

Rejected for production selection. It remains useful for controlled quality and
long-context comparisons, but no repository evidence demonstrates that it
outperforms the pinned runtime on the synthetic specialist contract, or that a
single long-context call is operationally preferable to bounded specialist
packets.

### Choose on price alone

Rejected. Any future price comparison needs current published rates and
explicit workload assumptions. It is not an Azure invoice or a measured
latency or quality result. Hosting, OCR, retries, caching behavior, reviewer
time and platform operations remain outside model-token arithmetic.

## Consequences

### Positive

* Runtime requests fail closed unless exact tokenizer support is available.
* The manifest, platform profile and model configuration share one current
  model/version identity.
* The model has a documented Responses route and Data Zone Standard deployment
  profile for the target region.
* The design preserves the existing no-tools, bounded-advisory and human-gate
  architecture.

### Negative

* No live quality, latency, safety, quota or cost measurement is claimed.
* A future Luna change is not achieved by renaming an alias. It requires a
  verified tokenizer/count path, manifest change, evaluation and deployment gate.
* A fixed fixture cannot establish coverage of new regulatory requirements or
  newly introduced scenarios.

## Release gates

Before any model change is represented as production-ready, the release
evidence must record:

1. Exact manifest, deployment, model and version identity.
2. Exact preflight tokenizer success under the pinned package.
3. Every required specialist evaluation row and result, with the documented fixture identity.
4. Relevance, groundedness, citation, safety and no-write gates.
5. Private APIM route, content-filter compatibility, capacity and identity
   readback.
6. Observed p50/p95 latency, token usage and cost under equivalent workloads.
7. A recorded `--stage assurance` run; the current status remains
   `not-run` without it.

## Cost interpretation

Token cost must be modeled with one clearly labelled model, currency, rate date,
input/output/cached-token assumptions and workload. Unmeasured values remain
unavailable; a planning scenario is not an Azure charge or an achieved cost.

The scale comparison is therefore:

* GPT-5 is the governed current runtime.
* GPT-6 Luna is a future cost/latency target after exact budget support.
* GPT-6.1 Terra is a benchmark for quality and long-context trade-offs.

## Validation status

Local tests establish configuration binding, tokenizer failure behavior,
response validation and deterministic no-write authority. They do not establish
provider quality. Live model and assurance evidence remains unavailable until
the approved Azure execution produces fresh receipts.
