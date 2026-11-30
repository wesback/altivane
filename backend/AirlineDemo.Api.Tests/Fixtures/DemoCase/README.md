---
description: Synthetic demo-case fixtures for the aircraft return-readiness journeys.
---

# Demo case ALT-CASE-01

Synthetic demo case for the aircraft return-readiness journeys.

Every name, serial number, registration, approval number, work order and date here is fictional. No document is a real record.

## Case subjects

| Item | Identifier | Notes |
|------|------------|-------|
| Aircraft | Displayed as SYN-AIR-001; stored as SYN-AC-001 (registration SYN-REG-DEMO-001) | Fictional narrowbody |
| Engine | EN-SYN-4163 (model SYN-ENG-DEMO-A) | Installed on SYN-AIR-001, position 1 |
| Engine LLP | Engine disk, S/N SYN-LLP-0472 | Installed in EN-SYN-4163; back-to-birth history missing; later contradictory record |
| Component A | Fuel pump, S/N SYN-COMP-001 | Complete history |

## Scenario

- Scenario clock: intake `P0D`, with return due at `+P247D`.
- Story: approximately eight months before return, one engine LLP history gap (DOC-04 has no back-to-birth history for SYN-LLP-0472), one routine request (DOC-09 partner acknowledgement links back to DOC-03), and one ambiguous engine serial (DOC-05 reads EN-SYN-4164 for the engine EN-SYN-4163).
- The stored aircraft and engine identifiers use synthetic labels SYN-AC-001 and EN-SYN-4163; the aircraft display label is SYN-AIR-001.
- All case data and documents are synthetic.

## Documents

| Id | File | Type | Situation | What it shows |
|----|------|------|-----------|---------------|
| DOC-01 | DOC-01-release-aircraft-baseline.pdf | Certificate of release to service (aircraft) | baseline-complete | Aircraft release with fictional work and sign-off fields |
| DOC-02 | DOC-02-shop-visit-engine-baseline.pdf | Engine shop-visit report | baseline-complete | Engine identity and usage totals from a sample visit |
| DOC-03 | DOC-03-release-component-a-baseline.pdf | Component release certificate | baseline-complete | Serviceable pump with a complete example history |
| DOC-04 | DOC-04-release-llp-missing-history.pdf | Engine life-limited part release certificate | missing-required-history | Engine disk release with its life-history document absent |
| DOC-05 | DOC-05-shop-visit-engine-ambiguous-id.pdf | Engine shop-visit report | ambiguous-identity | One engine digit differs despite identical usage totals |
| DOC-06 | DOC-06-corrupt-release-aircraft.pdf | Certificate of release to service (aircraft) | corrupt-file | Damaged copy of the first aircraft record |
| DOC-07 | DOC-07-truncated-release-aircraft.pdf | Certificate of release to service (aircraft) | truncated-file | Incomplete copy of the first aircraft record |
| DOC-08 | DOC-08-contradictory-llp-disk-overhaul.pdf | Life-limited part overhaul record | contradictory-later-document | Later disk record has a lower cumulative cycle total |
| DOC-09 | DOC-09-partner-ack-component-a.pdf | Partner acknowledgement | partner-linked-response | Partner response identifies the pump from DOC-03 |

## Expected outcomes

`expected.json` holds, for each document, whether it is accepted, the rejection reason, the finding and the policy action. The generator writes it together with the PDFs.

## Regenerating

```sh
dotnet run -c Release --project backend/DemoCaseGenerator -- backend/AirlineDemo.Api.Tests/Fixtures/DemoCase
```

The generator uses fixed values and a fixed seed only, with no clock or randomness. `DemoCaseTests` regenerates the case into a temporary folder and fails unless every file is byte-identical to the committed one. Any change to the case therefore needs a new commit that the product owner reviews.
