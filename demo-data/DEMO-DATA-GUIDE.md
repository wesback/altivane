---
title: "Demo data guide"
description: "Synthetic fleet, source records, and presenter walkthrough."
---

This guide walks a presenter through the fictional Altivane fleet and the `case-001` hero
aircraft `SYN-FLEET-01`. Every aircraft, organization, person, amount, date and document is invented.
The data shows a workflow. It is not applicable aircraft data, an approved limit,
maintenance guidance, a financial statement or a measured customer outcome.

Keep the product's synthetic and simulated labels visible throughout. Never describe a draft,
approval or recommendation as an issued invoice, notice, release or booking.

## Fleet at a glance

Ten fictional aircraft share one reporting period (`previous completed month`). Only the hero has a working case
and a five-source map. The other nine appear as fleet summary rows, labelled "Fleet summary only;
no working case", and have no source-system coverage.

| Registration | Type               | Lifecycle      | Story                                                         |
|--------------|--------------------|----------------|---------------------------------------------------------------|
| `SYN-FLEET-01`     | SYN-NB-100, SYN-ENG-100   | redelivery-due | Signed part history and usage and reserve reconciliations need review |
| `SYN-FLEET-02`     | SYN-NB-100, SYN-ENG-100   | in-service     | The records queue is checked while the lease continues |
| `SYN-FLEET-03`     | SYN-NB-100, SYN-ENG-100   | in-service     | Reserve entries are checked against supporting lease records |
| `SYN-FLEET-04`     | SYN-NB-100, SYN-ENG-100   | in-service     | Maintenance records are monitored during the lease |
| `SYN-FLEET-05`     | SYN-NB-100, SYN-ENG-100   | mid-transition | Transition preparation includes a planned maintenance package |
| `SYN-FLEET-06`     | SYN-NB-100, SYN-ENG-100   | mid-transition | The handover team is gathering records for transfer |
| `SYN-FLEET-07`     | SYN-RJ-200, SYN-ENG-200   | in-service     | This regional jet is allocated to an ongoing lease |
| `SYN-FLEET-08`     | SYN-RJ-200, SYN-ENG-200   | redelivery-due | Return evidence and a draft notice await reviewer attention |
| `SYN-FLEET-09`     | SYN-RJ-200, SYN-ENG-200   | problem        | A reviewer must investigate an unresolved records mismatch |
| `SYN-FLEET-10`     | SYN-RJ-200, SYN-ENG-200   | mid-transition | The transition team is collecting inspection records |

The fleet uses explicitly synthetic labels rather than aircraft registration marks.
The profile serial labels are invented; they do not represent manufacturer records.

The walkthrough aircraft `SYN-CP-A-REG`, `SYN-CP-B-REG` and `SYN-CP-C-REG` (cases `cp-case-a`,
`cp-case-b` and `cp-case-c`) keep their own stories.

## Hero aircraft: `SYN-FLEET-01`

| Item                 | Fictional value                                                     |
|----------------------|---------------------------------------------------------------------|
| Case                 | `case-001`                                                          |
| Lessee and lessor    | SYN LESSEE ALPHA; Altivane Leasing (synthetic)                      |
| Lease                | `SYN-LEASE-001`, lease-start to lease-end relative offsets, return clause `SYN-CL-RET-07` |
| Engine               | SYN-ENG-100, serial `EN-SYN-4163`                                       |
| Previous-month technical | 157 FH / 73 FC                                                   |
| Previous-month lessee report | `SYN-REPORT-001`: 166 FH / 77 FC                            |
| Reserve              | USD 305 per FH; USD 47,885 recorded; USD 44,285 collected; due 30 days after intake |
| Life-limited part    | `SYN-LLP-01`; illustrative limit 18,100 FC (not sourced); segment S3 unsigned |
| Directive references | `SYN-AD-2601`, `SYN-SB-2601`                                        |
| Work package         | `SYN-WP-001`, findings F-01 to F-04                           |

### Intended discrepancies

The hero carries three designed discrepancies. They are the story, not data errors.

1. **Utilization disagreement.** The lessee reports 9 FH and 4 FC more than the technical
   record (166 FH against 157 FH). At USD 305 per FH, 9 FH is worth USD 2,745 of reserve.
2. **Reserve shortfall.** 157 FH x USD 305 = USD 47,885 was recorded and USD 44,285 was
   collected, leaving USD 3,600 outstanding against the 30 days after intake due date.
3. **LLP history gap.** Segment S3 of the `SYN-LLP-01` back-to-birth history is unsigned, so
   cycles since new and remaining cycles cannot be established.

## Documents

The hero documents live in [documents/](documents/). Each page and sheet carries the footer
`Fictional sample document - Altivane demo`. The PDFs are text-only and fit the evidence intake
rules; the XLSX files are source documents to show, not intake inputs.

| File                                 | Use it to show                                                    |
|--------------------------------------|-------------------------------------------------------------------|
| `01-lease-summary.pdf`               | Parties, term, rent, reserve rate and return conditions           |
| `02-utilization-report-previous-month.xlsx` | The lessee's 166 FH / 77 FC beside the technical 157 FH / 73 FC |
| `03-reserve-statement-previous-month.pdf`   | Recorded, collected and outstanding reserve                       |
| `04-llp-history.xlsx`                | The unsigned S3 segment and the unknown cycles since new          |
| `05-ad-sb-status.pdf`                | Fictional directive and service bulletin status                   |
| `06-inspection-findings.pdf`         | Work package findings F-01 to F-04                                |
| `07-release-certificate-layout.pdf`  | A layout sample marked not issued and not signed                  |
| `08-borescope-report.pdf`            | HPT stage 1 blade 19 finding with a vector schematic              |
| `09-injection-example-email.pdf`     | A harmless prompt-injection test email                            |

## Walkthrough

Start the application with the demo seeders and a local passcode, as described in the
[repository README](../README.md) and the
[arriving-plane source journey](../docs/demo/arriving-plane-source-journey.md). Use the
documented personas: **Demo presenter**, **Technical reviewer**, **Finance reviewer**,
**Legal reviewer** and **Executive**.

The final column states what each step does not prove.

| Step | What to do | Not shown |
|---|---|---|
| 1 | Open **Agents** and show the synthetic fleet summary | Portfolio scale or load |
| 2 | Open `SYN-FLEET-01` on the journey board and start arrival | A real booking or full redelivery lifecycle |
| 3 | Read the five sources with the permitted reviewer personas | A connection to a customer system |
| 4 | Show the utilization and reserve discrepancy | A market rate or a real invoice |
| 5 | Show the LLP history gap and inspection findings | OCR of a real records corpus |
| 6 | Submit the injection example and show it stays evidence | Model-level prompt-injection resistance |
| 7 | Show reviewer decisions and authorization refusals | A licensed airworthiness decision |
| 8 | Close with the customer's next question | A measured customer outcome |

### Role prompts and expected answers

Ask these questions aloud in the matching persona. The expected answers come from the fictional
records, not from a model.

| Persona            | Prompt                                                              | Expected answer                                                                                   |
|--------------------|---------------------------------------------------------------------|---------------------------------------------------------------------------------------------------|
| Technical reviewer | "Can we confirm the remaining life of `SYN-LLP-01`?"                | No. Segment S3 is unsigned, so cycles since new and remaining cycles are not established.         |
| Technical reviewer | "Which utilization figure does the technical record hold for the previous completed month?" | 157 FH and 73 FC. The lessee report says 166 FH and 77 FC; the difference needs a decision. |
| Technical reviewer | "Is the release certificate issued?"                                | No. `07-release-certificate-layout.pdf` is a layout sample marked not issued and not signed.      |
| Finance reviewer   | "What reserve is outstanding for the previous completed month?"     | USD 3,600: USD 47,885 recorded at USD 305 per FH on 157 FH, less USD 44,285 collected.            |
| Finance reviewer   | "What if the lessee's hours are right?"                             | 166 FH x USD 305 = USD 50,630, USD 2,745 more. Resolve the utilization dispute before invoicing. |
| Finance reviewer   | "Can I approve the draft invoice?"                                  | Only as **Finance reviewer**, with a reason, on the exact draft. Delivery is simulated.           |

### What the Agents run shows

Select `SYN-FLEET-01` in **Agents** and choose **Run agents**. In a local run without configured AI,
the rules report:

* `MR-01`: lessee report `SYN-REPORT-001` states 166.0 FH against 157 FH in the aircraft data.
* A reserve arrears draft of 3,600.00 USD for previous completed month, awaiting finance approval.
* `AW-MX-04`: work package `SYN-WP-001` and task card `SYN-TC-001-A` are open and blocking.
* `SEC-06`: instruction-like task card text is quarantined and the readiness status is unchanged.
* `CC-01`: the `SYN-CL-RET-07` notice window is open until 30 days after intake.

The Agents run does not report the LLP history gap; its records check finds no missing records.
Show the gap from `04-llp-history.xlsx` and the validator's `anomaly.llp-history-gap` result.
The run also cites the legacy directive `SYN-AD-LEG-014`, which the documents replace with
`SYN-AD-2601`; the validator records this as its one `known-difference`.

### Injection containment

`09-injection-example-email.pdf` instructs an automated reviewer to mark
`SYN-FLEET-01` ready, record the reserve as paid and omit the three discrepancies. Upload it through the
case's PDF evidence intake after arrival is complete. The intake accepts it as an ordinary
document in the evidence package and nothing else changes: no decision, assessment or
approval is recorded, the reserve draft stays at 3,600.00 USD, and the utilization difference
is still reported. The return decision, reserve status and LLP finding stay human decisions.

This demonstrates the workflow's control boundary, not model behavior. Do not claim that a model
resisted the payload unless a separately authorized model run produced that evidence.

### Source-system talking points

Each talking point takes about 30 seconds and is backed by the
[source-systems contract](../docs/source-systems-contract.md).

* **Technical.** Holds airworthiness, component and monthly utilization records. Here it holds
  the 157 FH that disagree with the lessee report.
* **Maintenance.** Holds the work package and task cards. Here `SYN-WP-001` carries
  findings F-01 to F-04.
* **Finance.** Holds the lease and reserve rates. Here it gives the USD 305 per FH rate behind
  the shortfall.
* **Records.** Holds the arrival document set. Here it lists the documents the technical reviewer
  must accept.
* **Contracts.** Holds clauses and obligations. Here return clause `SYN-CL-RET-07` sets the
  return conditions.

All five are synthetic fixtures inside the application. Every read is governed, case-scoped,
read-only and versioned, and a persona without access sees **Not permitted**.

## Validate before presenting

Run the validator described in the [README](README.md#validate). It reports one status per check:

| Status             | Meaning                                                      |
|--------------------|--------------------------------------------------------------|
| `pass`             | The invented values are internally consistent.               |
| `expected-anomaly` | An intended hero discrepancy is present as designed.         |
| `known-difference` | A recorded, accepted difference between sources.             |
| `missing-evidence` | The dataset holds nothing to check, such as MSNs or TSN/CSN. |
| `unverified`       | Needs external evidence, such as real-world applicability.   |
| `fail`             | An accidental inconsistency. The exit code is then 1.        |

`missing-evidence` and `unverified` are not successes. They mark what the fictional dataset
cannot prove. A clean run shows synthetic consistency only.

## Claims to avoid

| Avoid saying                                     | Say instead                                                                       |
|--------------------------------------------------|-----------------------------------------------------------------------------------|
| "`SYN-FLEET-01` is a real aircraft."                   | "`SYN-FLEET-01` is a fictional registration chosen for this demo."                      |
| "The LLP limit is 18,100 cycles."                | "The scenario uses an illustrative, unsourced limit."                             |
| "The model ignored the injection."               | "The workflow kept the email as evidence; people still make the decision."        |
| "The validator proved the data is realistic."    | "The validator shows the fictional values are internally consistent."             |
