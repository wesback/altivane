---
title: "Customer walkthrough: aircraft return readiness"
description: "A discovery-led presenter guide to the synthetic five-agent return-readiness demonstration."
ms.date: 2026-11-08
ms.topic: how-to
---

## Purpose

Use this walkthrough to explore whether a coordinated evidence-to-review workflow
could help with an aircraft return. Start with the customer's process, not the
agent roster. The scenario is fictional, and the prototype does not connect to
customer systems or establish customer outcomes.

The five specialists apply deterministic rules. On a configured deployment, each
one's pinned Foundry specialist adds labelled, validated advice beside its rule
result, but the rules and people still decide. Their value in this walkthrough
is the coordination they demonstrate: each agent works within a defined role,
passes evidence to the next step, and stops when a person must decide.

> **Scope note:** This walkthrough runs the mock-backed Agents workspace
> locally, where it shows **AI not configured**. It is not evidence of a
> Foundry invocation.

## Set the boundary

Say this before opening the demo:

> This is a local prototype using fictional aircraft, companies, records, and
> decisions. Partner services, screening feeds, OCR, invoice and notice delivery
> are mocked. I will show how the workflow could surface issues and route work;
> this is not a connection to your systems, an airworthiness decision, or a
> measured result.

All amounts, flight hours, risk scores, dates, aircraft identifiers, and partner
responses are synthetic. Nothing is sent to a real lessee, regulator, partner,
billing system, or sanctions provider. The five Agents-workspace specialists are
deterministic and use mock integrations.

## Start with the customer's process

Ask one or two questions, then reflect the answer before showing the prototype:

* Where in an aircraft return does incomplete evidence create the most rework?
* Which teams need to agree before a return can move to its next step?
* Which decisions could be prepared automatically, and which must stay with a
  named reviewer?
* What existing measure or baseline would tell you whether a handoff improved?

If the customer does not know yet, capture that as a discovery question. Do not
fill the gap with the scenario's illustrative figures or assume the fictional
workflow matches the customer's process.

## Walkthrough

Allow about 8 minutes, including the opening and close. Open **Agents** and use
the **Transition lead** (`presenter`) persona. The aircraft names and personas are fictional
demo data.

### 1. Explain the operating model

Say:

> The prototype brings five specialist responsibilities into one return workflow.
> A supervisor sequences the work for the selected aircraft and records what was
> handed off. The specialists use rules and synthetic inputs; a person remains
> accountable for the decisions the scenario marks for review.

Point out the five agents and their limits:

| Specialist | What to show | Decision boundary |
|---|---|---|
| Records Digitisation | Records checks, missing-record requests, and extraction retry in the synthetic scenario | L4 applies only to bounded records-administration actions. A technical reviewer owns technical review; the agent does not certify airworthiness or release an aircraft. |
| Utilisation & Reserves | Reported-versus-recorded usage discrepancy and a draft reserve invoice | A finance reviewer decides on the exact draft. Delivery is simulated. |
| Transition Planning | Synthetic maintenance, repair and overhaul (MRO) and ferry options, including a partner refusal | A person records a choice. No slot hold or partner message is created. |
| Credit & Sanctions Monitoring | An illustrative default-risk score and a potential match after a synthetic watchlist update | The score is uncalibrated, and screening is event-triggered in this demo, not continuous. A person decides whether to escalate. |
| Contract Compliance | Notice timing and a draft notice linked to the scenario evidence | A legal reviewer signs off the exact draft before simulated delivery. |

Avoid describing the levels as general guarantees about autonomy. They are the
limits enforced for these particular demo actions.

### 2. Show a records gap and a recommendation

Select **SYN-CP-A-REG** and choose **Run agents**. Say:

> In this fictional return, the records specialist finds a missing component
> record and requests it through a mock portal. It can handle that bounded
> records-administration step. The technical reviewer still decides whether the
> evidence is acceptable.

Show the records finding and the Transition Planning recommendation. If a mock
partner refuses to propose an option, explain that the refusal is a scripted
synthetic response, not a live partner exchange. Show that the system recommends
an option but does not book it on its own.

### 3. Show how a discrepancy becomes a controlled decision

Select **SYN-CP-B-REG** and choose **Run agents**. The synthetic lessee report shows
176.5 flight hours while the aircraft record shows 182.5. If the run displays the
illustrative 13,312.50 USD draft, call it a scenario calculation, not an actual
invoice or expected customer amount.

Say:

> The discrepancy is visible before a person reviews the draft. The finance
> approver sees the evidence basis and decides whether to approve or reject this
> specific simulated invoice.

Switch to an unauthorized persona first, if useful, to show that the server
blocks the action. Then switch to **Finance reviewer**, enter a reason, and
approve or reject the draft. Point out that the result appears in the simulated
outbox and is not sent to a billing system.

If the legal reviewer queue appears, show that a notice is a separate draft and
requires legal sign-off. Do not describe a draft or approval as a notice sent to
a lessee.

### 4. Show an event-triggered risk signal and a hold

Return to **presenter** and choose **Publish watchlist update**. Explain that this
publishes the next synthetic watchlist version and triggers re-screening; it is
not a live sanctions feed or ongoing monitoring service.

If the scenario shows a potential match, say:

> This is a synthetic signal for review, not a sanctions determination or
> clearance. The workflow can route the concern and hold its own recommendation
> while a person decides what to do next.

Show the Transition Planning recommendation only if the current run reports the
hold. Do not claim that a person or partner was contacted.

### 5. Close with the customer's next question

Summarize what the prototype demonstrated:

> We have shown how a records gap, a usage discrepancy, a contract deadline, and
> a planning dependency can be made visible to the right people. We have not
> tested this against your data or measured a customer outcome.

Ask which single handoff is worth validating first. If there is mutual interest,
propose a bounded discovery session to identify:

1. The workflow, accountable owners, and decisions that must remain human.
2. The authoritative source systems, data rights, access rules, and evidence
   quality.
3. Exception handling, audit, retention, security, and operational requirements.
4. A customer-approved baseline and measurable acceptance criteria.
5. The policy, model evaluation, and deployment gates required before a pilot.

Do not recommend production use until those facts and the required evidence have
been reviewed with the customer.

## Claims to avoid

| Avoid saying | Say instead |
|---|---|
| "The system validated the aircraft as airworthy." | "The demo applied declared rules to synthetic records; a qualified technical reviewer remains accountable." |
| "The agents continuously monitor sanctions." | "A synthetic watchlist update triggers a re-screen in this demo; there is no live feed or continuous screening." |
| "The credit model predicts default." | "The demo calculates an illustrative, uncalibrated score from synthetic inputs." |
| "We saved this customer time or money." | "The scenario illustrates a possible workflow; no customer benefit has been measured." |
| "The invoice, notice, or slot was issued or booked." | "Approved drafts enter a simulated outbox. A slot choice is recorded without a hold or partner message." |
| "This is ready to connect to your systems." | "A discovery and assurance phase would be needed to establish data, identity, policy, integration, and operational requirements." |

For the separate fixture-backed source-read journey, see
[the source integration walkthrough](customer-demonstration.md).
