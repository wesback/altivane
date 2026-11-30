---
title: "Aircraft return-readiness prototype demonstration"
description: "Customer-facing discovery-led walkthrough of a synthetic, fixture-backed aircraft return workflow."
ms.date: 2026-11-08
ms.topic: how-to
---

## Purpose

Use this guide to explore whether a governed evidence-to-review workflow could help
with a customer's aircraft returns. It is a prototype conversation, not a production
offer, customer case study, or claim of measured outcomes. All people, aircraft,
records and decisions shown in the application are synthetic.

The customer should leave understanding what the prototype does today, what remains
a design or future integration, and what discovery would be needed before proposing
work in their environment.

> **Scope note:** This guide demonstrates the synthetic journey. It is not an
> AI-runtime or release-evidence procedure.

## Start with the customer's process

Do not assume the fictional scenario describes the customer's operation. Open with
one or two questions, then reflect their answer before showing the prototype:

* Where in a return does incomplete or hard-to-verify evidence create the most rework?
* Which teams decide that a records package is usable, and who can stop the next step?
* Which source systems would have to contribute evidence?
* What existing measure or baseline would tell you whether the handoff improved?

If the customer does not yet know, record the point as a discovery question. Do not
replace an unknown baseline with the scenario's illustrative value assumptions.

## What this demonstration shows

| What you can show             | What it establishes                          | What it does not establish          |
|-------------------------------|----------------------------------------------|-------------------------------------|
| Five governed source reads    | Role and case scope are enforced             | No connection to customer systems   |
| Versioned source evidence     | Reads are pinned and retrieval is audited    | No proof of record accuracy         |
| Reviewer demo personas        | Distinct source permissions are represented  | No production identity or role map  |
| Arrival becomes ready         | Required sources are pinned                  | No airworthiness or lease decision |
| Optional technical-hold case  | A dependent synthetic step can wait          | Not the arrival case or live AI     |

## Suggested walkthrough

Adapt the length to the meeting. Keep the customer discovery question and the
capability boundaries even if time is short.

### 1. Set the boundary

Say:

> This is a local prototype using synthetic records. I will show one governed source
> collection flow. The source adapters are fixtures, not connections to your systems,
> and this session does not call a live model or Azure deployment.

### 2. Show the source boundary

Open **Data flows** only if a conceptual picture helps. It is explicitly illustrative.
For an observable source read, use the **Arrival** step in the opt-in arrival scenario
described in the [local source-journey runbook](arriving-plane-source-journey.md).

Use synthetic `case-001` (`SYN-FLEET-01`) only. Start arrival as **Demo presenter** and show
the five sources: `technical`, `maintenance`, `finance`, `records` and `contracts`.
Point out the `Simulated` label and server-reported mode and coverage before requesting
any read.

### 3. Show governed reads and evidence capture

Switch to **Technical reviewer** and retrieve `technical`, `maintenance` and `records`.
Switch to **Finance reviewer** for `finance`, then **Legal reviewer** for `contracts`.
Show **View records** only while signed in as a persona permitted to read that source.

Explain that each read is case-scoped, read-only and versioned. If showing the browser
Network panel, point only to the synthetic source ID, returned record/version
references, prior/new case revision, outcome and audit event ID. Never expose cookies,
CSRF tokens or other credentials. Return to **Demo presenter** and complete arrival
only after the server reports that the required sources are present.

Say:

> The system has recorded a governed read of synthetic fixture data and pinned its
> versioned evidence. The arrival step is ready for records intake; it is not an
> airworthiness or lease-acceptance decision.

Stop at **Records package intake**. Do not send the demo records package during this
source-integration walkthrough; it begins a separate investigation workflow.

### 4. Optional: explain a review hold

If the customer asks what a reviewer can do when evidence is unusable, you may show
the separate synthetic technical-hold example. State before showing it:

> This is a separate, previously captured synthetic case, not the arrival case we just
> read. It illustrates a technical reviewer returning findings and a dependent finance
> step waiting; it is not a live model execution.

Do not show the seeded legal sign-off example as recommended behavior: that screen
allows sign-off despite a blocked evidence basis, and the inconsistency is unresolved.

## Distinguish rules, model and people

* Rules and the API enforce authorization, case scope, source-read budgets, evidence
  validity, workflow state and deterministic calculations.
* Five managed specialists receive API-built, role-scoped evidence packets, have
  no tools and return findings that reviewers assess. This walkthrough does not
  establish any live model execution.
* Accountable reviewers make technical, finance and legal decisions. Simulated
  reviewer actions in this demo do not represent customer approval.

The [source and evidence flow](customer-demo-flow.svg) shows the fixture
boundary described by this route.

## Before the meeting

Follow the [arrival source-journey setup](arriving-plane-source-journey.md), including
`Demo__ArrivalJourney=true`, the disposable local case store, and the opt-in synthetic
`case-001` scenario. Rehearse the role switches and source reads in that runbook.
Do not use a customer tenant, customer records, real credentials or an existing case
store for this walkthrough.

If the arrival step is unavailable, do not imply that opening **Data flows** performs
the reads. Use the labeled illustrative diagram, explain the limitation, and continue
with discovery instead of presenting a seeded event as a live result.

## Close with a discovery-led next step

Ask the customer which single handoff is worth validating first. If there is mutual
interest, propose a bounded discovery session to document:

1. The selected workflow and accountable decision owners.
2. Source-system owners, integration options, data classification and access rules.
3. Evidence quality, exception paths, retention and audit expectations.
4. A customer-approved baseline and measurable acceptance criteria.
5. Security, operational, model-evaluation and deployment gates.

Do not recommend production rollout until those facts and the required evidence have
been reviewed with the customer.
