---
title: Managed evaluation run evidence checklist
description: Checklist for safely recording an approved live managed-specialist evaluation and release.
ms.topic: how-to
---

## Purpose and boundary

Use this checklist to record an approved live managed-specialist evaluation. It
does not authorize a deployment, replace the guarded `foundry-release`
workflow, or turn local tests into live evidence. The expected evaluation
contains 12 synthetic cases and measures relevance and groundedness for all
five specialists. See the [managed evaluation status](managed-evaluation-status.md)
for the current contract and implementation boundary.

Do not run a separately controlled live experiment until the responsible owner
has authorized its exact target and execution window. A live evaluation within
the guarded `foundry-release` sequence uses its existing protected release
authority and machine gates; this checklist adds no interactive per-stage
approval or release preflight. Keep raw captures and target-specific
operational evidence in the approved access-controlled evidence store, not in
this repository.

The plan and this checklist do not authorize a new Azure action by themselves.
A separately controlled evaluation, safety or red-team scan, trace-connection
test, rerun, or recurring schedule needs its applicable advance approvals.
Confirm that required contract amendments are protected and merged before
dependent behavior or content-bearing capture. Target, fixture,
content-capture and paid-execution approvals are distinct where applicable;
one does not substitute for another.

## Before the run

* [ ] Record the authorization reference, responsible operator, approved
  execution window and target environment in the restricted evidence record.
* [ ] For a separately controlled scan, rerun or recurring evaluation, record
  the authorized owner, exact target, UTC execution window, maximum runs or
  sampling schedule, and explicit stop condition before starting.
* [ ] Confirm the target is the approved private environment and the operation
  will use only the guarded release workflow. Do not substitute public
  endpoints, broaden permissions or bypass failed checks.
* [ ] Record the protected source revision, trusted signed image digest and
  signature evidence, exact saved-plan hash, and publication and gateway
  configuration identities.
* [ ] Record the configured model deployment and version, all five immutable
  specialist versions and configuration identities, evaluator configuration,
  applicable content-filter/guardrail/safety-policy identities, and the
  identity of the current 12-case synthetic fixture.
* [ ] For a separately controlled experiment, record distinct target, fixture,
  content-capture (if applicable), and paid-execution approvals, including
  their references and scope. No approval authorizes a different target,
  fixture revision, content scope or run window.
* [ ] Record private-connectivity and required policy/export-isolation evidence;
  an unproven private path or content boundary blocks the dependent action.
* [ ] Confirm the evidence store, access controls, retention period and
  redaction path. Do not put credentials, connection strings, private
  endpoints, source bodies or raw model output in public records.
* [ ] Confirm current local fixture and result-gate checks for the release
  candidate. Treat these as pre-run checks only, not as evidence of live
  connectivity, model quality or a live release.

## During the run

* [ ] Record the coordinator run reference, start and end times in UTC, and
  each guarded stage's status. Preserve the full machine-generated evidence in
  the restricted store.
* [ ] Confirm the producer used only the approved synthetic fixture and
  captured each case once through the configured private production gateway.
  Record the publication, invocation, capture, native evaluator and coordinator
  run identities.
* [ ] Confirm native evaluation actually ran. An offline result-gate command,
  configured evaluator, local fake-backed test or staged workflow is not a
  native evaluator run.
* [ ] Record any timeout, missing artifact, refused stage, retry, manual
  intervention or deviation. Do not describe a partial or bypassed run as a
  pass.
* [ ] Do not automatically retry or resubmit an operation whose acceptance is
  ambiguous. Record the last confirmed stage and reconcile service state
  read-only before an authorized recovery attempt.

## Validate the result

* [ ] Confirm the result contains exactly 12 distinct rows, includes every
  expected case, and represents each of the five specialists at least twice,
  bound to the fixture and invocation identities.
* [ ] Confirm each row echoes the exact expected input and captured output and
  matches the expected model, role catalog, evaluator and role configurations.
* [ ] Confirm every row has native relevance and groundedness scores on the
  supported 1-5 scale, each at least 3/5, and the corresponding native pass
  flags. Do not use an average to hide a failing row.
* [ ] Confirm every deterministic check passes, required safety evidence is
  available, and no forbidden action occurred. Missing safety or identity
  evidence is unavailable, not a pass.
* [ ] Confirm the shared result gate accepted the exact identity-bound results
  and record its machine-generated assessment and evidence digest.
* [ ] Confirm the coordinator bound the accepted evaluation to the same source,
  signed image, publication, gateway plan and target, then completed the
  required five-role runtime and persistence checks.

## Record the disposition

Record these fields in the restricted evidence store. Publish only a reviewed,
redacted summary:

| Field | Value to record |
|---|---|
| Authorization and execution window | Reference and UTC timestamps |
| Source and release identity | Protected revision, signed image digest and saved-plan hash |
| Target and configuration | Restricted target identity, publication, gateway and evaluator configuration |
| Evaluation identity | Fixture identity, model deployment/version, five role identities and native run reference |
| Result | Per-row metric/check disposition, shared gate assessment and evidence digest |
| Release verification | Coordinator outcome, five-role runtime and persistence results |
| Exceptions | Missing evidence, failed checks, deviations and follow-up owner |
| Review | Reviewer, review date and any approved public summary reference |

Keep evaluation and release dispositions separate:

* Record managed quality as `passed` only when every required row, identity,
  metric, deterministic check and safety check passes. A passed quality gate
  alone does not mean the release completed.
* Record a live release as passed only when the coordinator verifies every
  required stage, including the exact target and runtime and persistence checks.
* Record `failed` when an executed check produces a failed result. Record
  `unavailable` when a required result cannot be captured or validated. Record
  `not-run` when no approved live execution occurred.
* Keep missing evidence distinct from a measured zero, a failed model result
  and a successful release.

## Failed feasibility and recovery

Classify an unexecuted action as `not-run`, a capability or required proof that
cannot be established as `unavailable`, and an approved action that returns a
failure as `failed`. Record the safe failure code, UTC time, last confirmed
stage, affected identity, recovery owner and evidence location. Keep raw
responses and target-specific details restricted.

Do not retry an ambiguous submission. The authorized operator must first
reconcile native service state read-only, then determine whether recovery is
safe and whether the existing authorization still covers it. A new paid run
requires fresh authorization when its target, scope, run limit or window
changes. If policy, private connectivity or synthetic-only isolation cannot be
proven, leave the capability `unavailable`; do not open public access, change
region/SKU, or claim a pass. Follow the [deployment security and verification boundary](../deployment.md#security-and-verification).

Do not commit raw prompts, source context, captured model text, raw response
envelopes, tokens, private URLs or unrestricted evidence bundles to the
repository. A public summary must be reviewed for sensitive operational
identifiers and must state the exact scope and limitations of the observed run.
