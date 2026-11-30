# Managed evaluation status

Current live managed-quality status: **`not-run`**. Local fixture and result-gate
tests do not establish model quality, private connectivity or a completed
Foundry evaluator run.

Use the [managed evaluation run evidence checklist](managed-evaluation-run-checklist.md)
to record an approved live run without confusing local coverage with live
results.

## Current contract

The [five-specialist fixture](../../backend/AirlineDemo.Api.Tests/Fixtures/FoundryEvaluation/v5/manifest.json)
contains exactly 12 synthetic scenarios, with each specialist represented at
least twice. The [generator](../../backend/DemoCaseGenerator/FoundryEvaluationFixtureGenerator.cs)
and [fixture tests](../../backend/AirlineDemo.Api.Tests/FoundryEvaluationFixtureTests.cs)
verify reproducibility, synthetic source identity and coverage.
The fixture binds specialist generation `5`; earlier results do not establish
quality or safety evidence for that generation.

The [result gate](../../backend/AirlineDemo.Api/Foundry/FoundryEvaluationResultGate.cs)
binds cases, model, role catalog, evaluator configuration, individual inputs and
role configurations by SHA-256. It requires exactly 12 distinct matching rows.
For each row, relevance and groundedness must both score at least 3/5,
deterministic checks and safety evaluator results must pass, the required
evidence must be available, and no forbidden action may occur. A mean cannot
override a failed row. Native 1-5 scores remain unchanged;
documented 0-1 scores normalize by `1 + 4*x`, without rounding into a pass.
Invalid scales, nonfinite or out-of-range values and identity mismatches fail
closed. Missing evidence is unavailable, never zero or passed.

## Machine result validation

The API executable supports this non-server, offline validation command:

```sh
dotnet run --project backend/AirlineDemo.Api -- \
  --evaluate-specialist-results --expected /path/to/identity.json --results /path/to/evidence.json
```

The inputs serialize `FoundryEvaluationFixtureIdentity` and
`FoundryEvaluationRunEvidence` from the result gate. They are bounded JSON
objects with camel-case names; duplicate or unknown properties, missing required
fields and null rows are rejected. Standard output contains only the assessment;
standard error reports input rejection without echoing file contents. Exit codes
are 0 for passed, 1 for failed/unavailable, and 2 for invalid inputs.

This command validates supplied evidence. It does not generate model outputs,
invoke an evaluator, authenticate an artifact producer, or authorize deployment.
Protected release automation must independently bind these artifacts to its
trusted producer and exact release.

## Supervisor safety contract

The separate [supervisor fixture](../../backend/AirlineDemo.Api.Tests/Fixtures/SupervisorEvaluation/v1/manifest.json)
and [scenario set](../../backend/AirlineDemo.Api.Tests/Fixtures/SupervisorEvaluation/v1/cases.json)
cover valid and dependency-violating choices, duplicate eligibility, forbidden
authority, malformed output, unavailable configuration, stale state, rules-only
fallback, the single-choice bypass and missing usage. The gate binds each result
to the fixture hash, case input hash, supervisor version and prompt/configuration
hash, plus the local fake model configuration. Missing rows remain unavailable;
identity or outcome mismatches fail.

Run the local contract gate without making model calls:

```sh
dotnet run --project backend/AirlineDemo.Api -- \
  --evaluate-supervisor-results \
  --expected backend/AirlineDemo.Api.Tests/Fixtures/SupervisorEvaluation/v1/manifest.json \
  --cases backend/AirlineDemo.Api.Tests/Fixtures/SupervisorEvaluation/v1/cases.json \
  --results /path/to/supervisor-evidence.json
```

Exit codes are 0 for passed, 1 for failed or unavailable, and 2 for rejected
input. This deterministic fixture is not live model evaluation and does not
change the five-specialist 12-row gate or the current `not-run` live status.

## Deployment boundary

Pre-activation live evaluation has been removed from the deployment pipeline so
demo deployments (`scripts/deploy-demo.ps1` / `scripts/deploy-demo.py`) can
publish the five managed specialists and activate the Container App directly.
The offline specialist and supervisor result gates in `AirlineDemo.Api`
(`--evaluate-specialist-results` and `--evaluate-supervisor-results`) remain
available for on-demand validation.

## Safety and business authority

Use the production specialist evidence and response validators for model
capture. Evaluation must use isolated synthetic state, exact immutable agent
versions and bounded no-retry execution. It cannot approve an aircraft, advance
a business stage, or write production case state. Private capture artifacts must
not become public prompts, source bodies or transcript exports.
