---
prd_id: "full-demo-reset"
title: "Repeatable full demo reset"
description: "Requirements for safely rebuilding the application and its deployment infrastructure."
status: "draft"
version: "0.1.0"
owners: ["Demo operator"]
reviewers: ["Azure subscription owner"]
created_date: "2026-11-18"
last_updated: "2026-11-18"
product_goal_ids: ["GOAL-001"]
product_goal_smart_status: "deferred"
fr_to_ac_coverage_threshold_pct: 100.0
fr_to_goal_coverage_threshold_pct: 100.0
source_brd_id: null
---

## Executive Summary

The demo operator needs to remove both the application and the bootstrap
infrastructure, then recreate the demo from reviewed `main` without restoring
prior cases or assuming an old executor, registry, or backend still exists.
The deployment is ready only when the expected image and the live walkthrough
are verified. A new generation provisions its own vault, signing material,
and runner setup. It does not recover the old vault.

The proposed revised lifecycle runs on an existing, non-demo-owned VM with its
preauthorized managed identity. It does not provision or delete that VM, and
it checks identity, scope, tooling and private connectivity before affected
operations. The application, demo-owned bootstrap, state and external bindings
are removed only after independent ownership and exact-target checks; shared
resources remain untouched and provider retention is reported. Once separately
authorized, lifecycle stages run without interactive per-stage approvals and
reconcile interrupted operations. Safe cleanup does not depend on a successful
gateway trial. This draft does not authorize a live reset or grant permissions.

## Research Readiness

Research status: `Required`

The [deployment runbook](../deployment.md) describes the existing application
teardown and recovery sequence. It retains the bootstrap backend and executor.
Before live reset, demonstrate a private build and signing flow with a fresh
registry and vault, prove runner and identity bootstrap, and classify the
exact resources and external bindings teardown covers. Do not treat Terraform
state or group membership alone as proof of ownership.

## Scope and Design Decisions

- In scope: disposable application infrastructure and data, bootstrap,
  new signing and runner setup, and removal of demo-owned Azure and GitHub bindings.
- Out of scope: tenant-wide cleanup, production data, restoration of old
  demo histories, and changes to unrelated services.
- Use a single designated operator context for exclusion and a secret-free
  journal. Do not retain a demo-owned control plane. Reconcile accepted Azure
  and GitHub operations before resuming an interrupted operation.
- Report provider-retained records separately from active resources. A new
  generation uses fresh names; it does not recover the old vault or wait for
  retention expiry.

## Product Goal

`GOAL-001`: Two executions, starting from a clean setup and from an interrupted
reset respectively, converge to a newly seeded demo with the same verified
release and walkthrough checks. Prove the interruption paths in an isolated
test environment before the first live reset.

## Requirements and Acceptance Criteria

| Requirement | Priority | Acceptance criterion |
|---|---|---|
| `FR-001` Freeze the release and exact target before changes. | Must | `AC-001`: Given missing required policy, identity, configured capacity request or fresh-release evidence, unknown ownership, or a stale plan, the reset stops before the affected mutation. Azure rejection of the configured capacity also blocks release without substitution; detailed quota API evidence is not a preflight gate. |
| `FR-002` Destroy all active demo-owned resources. | Must | `AC-002`: Given confirmed, scoped plans, the app is gone before bootstrap removal. No active demo-owned resources or external bindings remain. Azure retention is reported separately and unrelated resources stay untouched. |
| `FR-003` Resume a reset using a record that survives both deletions. | Must | `AC-003`: Given an interruption or competing invocation, only the journal owner can advance; an uncertain prior operation is reconciled, not replayed. |
| `FR-004` Recreate the demo from the pinned source. | Must | `AC-004`: Given empty groups, deploy provisions bootstrap, workload and credentials, builds and signs a new image from reviewed source, and seeds only the approved synthetic walkthrough without old state or credentials. |
| `FR-005` Verify real demo operation after recreation. | Must | `AC-005`: Given a new deployment, the verified digest matches the ready revision; sign-in, role boundaries, persistence after restart, live assurance and five specialist outcomes all pass before success. |
| `NFR-001` Preserve private service and credential boundaries. | Must | `AC-006`: Given either a fresh or resumed reset, no public data-plane exception, copied user token, storage account key, or unsigned fallback is required. |

`FR-001` through `FR-005` support `GOAL-001`. Authorization to run a scoped live
destruction is separate from review of these requirements.
