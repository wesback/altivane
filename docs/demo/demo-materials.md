---
title: Return-readiness demo materials
description: Reproducible synthetic PDFs, editable mock documents and a three-aircraft rehearsal.
---

## Purpose and contents

Open [the demo catalogue](materials/index.html) in a browser. It links to 24
upload-ready PDFs (eight per aircraft), 28 editable HTML mockups, three scenario
dossiers, four supporting workshop PDFs and a printable presenter runbook.
Everything is synthetic. Review these AI-assisted materials before presenting.

The generator copies only the documents declared by the published case-pack
manifest. It does not import the extra adversarial text fixtures, internal
assessment guidance or presentation files. Source wording is retained rather
than manufacturing missing history or resolving conflicting identifiers.
[Provenance](materials/provenance.json) records source and generated PDF hashes.
The original fixture identifiers can differ from the scene's synthetic display
identifiers; these are demo labels, not authoritative aircraft identities.

## Prepare two separate rehearsals

Use the seeded hangar for a reliable, model-independent walkthrough. Use a
separate fresh store for manual PDF intake; do not mix the two evidence histories.
No existing case store needs to be erased.

From the repository root, start the seeded walkthrough:

```sh
DEMO_STATE_DIR="$(mktemp -d "${TMPDIR:-/tmp}/airlinedemo-hangar.XXXXXX")"
export Demo__SeedCases=true
export Demo__SeedJourney=true
export Demo__ArrivalJourney=false
export Demo__Passcode='choose-a-local-demo-passcode'
export Persistence__CaseStateProvider=File
export CaseState__Path="$DEMO_STATE_DIR/cases.json"
ASPNETCORE_URLS=http://localhost:5080 dotnet run --project backend/AirlineDemo.Api
```

In another terminal, run `npm --prefix frontend run dev`. Open the local address
it prints. Unlock with your local passcode and choose Demo presenter.
Keep local passcodes and session cookies out of screenshots and handouts.
Use Technical reviewer for review actions. Only Demo presenter can reset a blocked run.

For manual intake, stop that backend and start it again with a new temporary
directory, `Demo__SeedJourney=false`, and `Demo__SeedCases=true`. Keep
`Demo__ArrivalJourney=false`. This leaves the three cases at intake. To rehearse
the preceding source-collection phase instead, follow the separate
[arriving-plane source journey](arriving-plane-source-journey.md), then complete
arrival before uploading records.

## Land the business point in 110 seconds

1. At 0-20 seconds, say: "A return delay ties up an aircraft. The decision is not
   whether an AI can summarise a file, but whether a reviewer can trust the next
   action. These three aircraft show missing evidence, contradictory evidence
   and temporarily unavailable evidence."
2. At 20-50 seconds, select the SYN-NB-100, open the disk and show the missing signed
   history witness. Say: "An installation record is not a continuous life history."
3. At 50-80 seconds, select the SYN-RJ-200 and compare the installation record with
   shop paperwork. Say: "The records disagree. We escalate rather than choose
   the serial that makes the dashboard green."
4. At 80-100 seconds, select the SYN-WB-300. Show its blocked evidence state and
   the completed work card in the scenario handout. Say: "Unreadable does not mean undone."
5. At 100-110 seconds, conclude: "The recommendation is evidence-linked human
   review, not autonomous release." Leave the deeper walkthrough for questions.

This is a rehearsal target, not a measured delivery result. Time an actual run.
Seeded findings and prior reviewer decisions are simulated, not evidence that a
model ran live.

## Three hangar stories

| Aircraft | Select and inspect | Discussion and seeded handoff |
| --- | --- | --- |
| SYN-NB-100, Case A | Engine, then disk LLP-DISK-CP-A-017; installation, history-gap and index records | Missing signed history; request it rather than invent life remaining. Simulated technical and finance decisions leave legal next. |
| SYN-RJ-200, Case B | Engine; serial record, shop visit and identity-conflict record | ENG-CP-B-001 conflicts with ENG-CP-B-009. Neither wins by default. Simulated technical review leaves finance next. |
| SYN-WB-300, Case C | Landing gear's blocked evidence state; inspect completed work in the separate handout | The fixture describes completed work; a simulated package-level processing block still requires technical review. Presenter reset starts another blocked run. |

Use the data-rack dossiers and "Guide me to" controls to navigate between aircraft,
or select an aircraft from Case status. Open journey for the same case to show
the next role's work. Inspect document, page and basis-version witnesses rather
than relying on aircraft colour. The scenario descriptions are fixed fixture
context; current server status and evidence remain authoritative after changes.

Accepting a technical finding means accepting the review outcome, not certifying
airworthiness or resolving the underlying records gap. Finance approval does not
resolve an identity conflict. A legal decision is not a regulator's release.
No mock signatures or external delivery receipts are supplied.

## Manual PDF intake

1. In the fresh intake rehearsal, sign in as Demo presenter and open Case A's
   journey. At Records package intake, select the eight PDFs in
   [uploads/case-a](materials/uploads/case-a/). Use the file picker, not the
   built-in "Send demo records package" shortcut, when demonstrating these files.
2. Submit once and inspect the package receipt. All eight PDFs should be accepted
   by parsing. This means the files can be read, not that the aircraft is ready.
   The intake limit is 12 documents, 10 MiB per document and 50 MiB per package.
3. Inspect the investigation separately. A configured, approved model gateway is
   required for a live AI run. If it is unavailable or refused, disclose that
   result; do not describe the seeded walkthrough as a live model fallback.
4. Switch to Technical reviewer for permitted review actions. Read the actual
   result and decide with a reason; do not promise a particular model wording.
5. Repeat with the eight PDFs in the Case B or Case C folder, only on that case.
   Do not select all 24 at once. Do not upload dossiers, the runbook or workshop
   mockups. The dossier is a reading aid, not a replacement for eight citations.

PDF intake does not republish the immutable case-pack text evidence displayed in
the hangar. The PDF filenames and evidence basis belong to the separate intake
flow. Uploading these copies is not expected to replace hangar witnesses or to
heal a blocked-variant reset. Repeating identical bytes within a running host
reuses the package receipt rather than proving a new investigation occurred.

## Failure and recovery rehearsal

As Demo presenter, select Case C and use Reset blocked variant if the server
permits it. Confirm the prompt. Inspect the selected run, processing state,
missing usable witnesses and the older-history indicator. A reset begins a new
blocked run; it is not a "repair PDF" command and does not erase the old run.
Do not claim the readable Case C handout itself causes a parser failure.
The seeded block suppresses usable witnesses for the whole package. Inspect the
readable work card in the separate dossier or manual-intake rehearsal, not as
accepted evidence in the blocked hangar run. Technical reviewers cannot reset.
The indicator confirms history is retained; the hangar archive reader is not
wired in this demo. Use the case journey's activity trail for prior events rather
than promising an archive drill-through from the hangar button.

If you see a stale-revision refusal, refresh and re-read server state before
making another decision. If the result is uncertain, reconcile state before
claiming success. To return to the original seeded presentation, restart with
another fresh store rather than modifying or deleting existing work.

For a graphics failure, use the built-in non-3D data room. Show the same case
status and evidence links. Do not spend the executive segment debugging WebGL.
For a model outage, keep the parsed receipt and refusal visible, then explicitly
switch to the separate simulated hangar walkthrough.

## Supporting mock documents

The editable HTML versions work offline. Edit in the browser, then Print / Save
as PDF to retain your changes. Browser edits are not persisted to the original
HTML, not imported by the application, and not reflected in the generated PDF.
The generated PDFs are static, text-only documents without form fields,
annotations, attachments, JavaScript or remote assets.

- Use the records request to explain why the missing signed LLP history needs a
  follow-up. It is a draft, not proof of a sent notice.
- Use the reserve worksheet to discuss a EUR 1,370 discrepancy from illustrative
  inputs: 212 hours x EUR 130 = EUR 27,560, less EUR 26,190 reported. Show actual
  pinned source values on the live finance screen; these are not those values.
- Use the transition decision briefing to compare release-without-evidence,
  blanket delay and targeted review. Its illustrative EUR 28,800 exposure is
  4 days x EUR 7,200 per day, not measured savings or a production forecast.
- Fill in the handover checklist during rehearsal. An unchecked or prewritten
  checklist is not execution evidence.

## Evidence to bring to the deeper discussion

Show documented contracts, failure boundaries and rejected design alternatives.
Use the actual server audit for role handoffs and idempotent commands. Bring
dated evaluation results with quality, latency, cost, failure cases and model
configuration; a test harness's existence alone is not a measured result.
Distinguish bounded investigation from scripted seeding and human approval.

State the scope limits proactively: this kit does not prove live sanctions or
credit monitoring, partner-agent negotiation, regulatory filings, realised
transition savings or operational airworthiness release. The material supports
a walkthrough, not a compliance opinion or a claim that the full business case
has been implemented. Agree the next pilot, success measures, owners and stop
conditions with the audience.

## Regenerate and validate

```sh
node scripts/generate-demo-materials.mjs
node scripts/generate-demo-materials.mjs --check
node --test scripts/tests/demo-materials.test.mjs
dotnet test AirlineDemo.sln --no-restore -m:1 --filter "FullyQualifiedName~DemoMaterialsTests|FullyQualifiedName~DemoCaseSeederTests"
npm --prefix frontend test -- --run tests/HangarCaseStatus.test.ts tests/HangarPlayMode.test.tsx
npm --prefix frontend run build
```

The generator requires only Node's standard library. Run it after editing the
source fixtures, scenario definitions or this guide, then run `--check`.
The generated kit is versioned for reuse; changing fixture content still
requires the existing case-pack version and hash validation process.
