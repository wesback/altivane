---
title: "Altivane aircraft return-readiness demonstrator"
description: "A synthetic aircraft return-readiness investigation and reviewer workflow."
---

## Purpose

Altivane demonstrates how reviewers can investigate an aircraft-return records
package, inspect the evidence, and record simulated decisions. The ASP.NET Core
API owns workflow state, policy, and deterministic decisions. A React and
TypeScript interface presents the journey.

![Journey board showing synthetic aircraft and return-review stages](docs/demo/journey-board.png)

## Fictional scenario

The aircraft, companies, people, records, notices, invoices, and decisions are
synthetic or simulated. The scenarios include missing records, conflicting
identities, and unavailable documents. The demonstrator does not certify an
aircraft, issue an invoice or notice, contact a real partner, or establish a
financial, legal, safety, compliance, or customer outcome.

## Architecture

The .NET 10 API serves both `/api` endpoints and the built React client from one
container. Synthetic source-system adapters supply the committed fixtures.
Deterministic rules control the workflow; reviewers decide the actions assigned
to their roles.

An optional Azure configuration uses private data services and a model gateway
to obtain labelled advice from five managed specialists. The local rules-only
experience does not require Azure; when no model is configured, the interface
shows that AI is unavailable. Declarations and local tests do not establish a
successful cloud deployment or model evaluation.

See the [readiness guide](docs/aircraft-return-readiness/README.md), the
[demonstration walkthrough](docs/demo/agent-fleet-customer-demo.md), and the
[threat model](docs/security/threat-model.md) for the workflow and its boundaries.

## Run locally

Install the .NET 10 SDK, Node.js and npm. From the repository root, choose a
local demo passcode and start the API. These optional seed flags add scripted
case and journey examples; they do not represent human approvals.

```sh
export Demo__Passcode='<choose-a-local-passcode>'
export Demo__SeedCases=true
export Demo__SeedJourney=true
ASPNETCORE_URLS=http://localhost:5080 dotnet run --project backend/AirlineDemo.Api
```

In Windows PowerShell, use the equivalent environment variables:

```powershell
$env:Demo__Passcode = '<choose-a-local-passcode>'
$env:Demo__SeedCases = 'true'
$env:Demo__SeedJourney = 'true'
$env:ASPNETCORE_URLS = 'http://localhost:5080'
dotnet run --project backend/AirlineDemo.Api
```

In a second terminal, install the locked frontend dependencies and start Vite:

```sh
npm ci --prefix frontend
npm --prefix frontend run dev
```

Open the local address printed by Vite, unlock it with your passcode, and select
a synthetic role. The development server proxies `/api` to the API on port
5080. Use only synthetic records and do not connect this demonstration to a
production service.

To run the local checks from the repository root:

```sh
npm --prefix frontend run build
npm --prefix frontend test -- --run
dotnet restore AirlineDemo.sln
dotnet test AirlineDemo.sln --no-restore -m:1
python3 scripts/tests/test_deployment_scripts.py
python3 scripts/tests/test_deploy_script.py
```

The deployment-script tests use fake Azure and Terraform commands. On Windows,
use an available Python 3 command and Git for Windows for the shell tests.

## Configuration

The local passcode is supplied through `Demo__Passcode`; keep it out of tracked
files and screenshots. `Demo__SeedCases` and `Demo__SeedJourney` opt in to the
scripted examples. By default, case state uses a local file; set
`CaseState__Path` to a separate, untracked location when you need an isolated
rehearsal. Seeders do not overwrite existing case work.

For an authorized Azure environment, the operator supplies the tenant,
subscription, private networks, identity bindings, ingress allowlist, and model
configuration. Keep deployment state and configuration outside the repository,
and keep secret values in Key Vault rather than tracked files. See the
[deployment guide](docs/deployment.md) for the required inputs and limits.

## Deployment and release

Azure deployment and workflow activation require separate authorization,
approved costs, private connectivity, and target-specific identities.
Public access to data services must remain disabled.

> [!WARNING]
> The staged deployment and redeployment scripts do not verify image
> signatures before activation. The staged workspace archive is also not bound
> to the Git revision recorded for assurance. Do not use the default `all`
> stage or an app rollout until a source-bound, signature-gated activation path
> has been established and verified. The retained signing workflow does not
> activate the application.

The [deployment guide](docs/deployment.md) describes the available stages,
operator-supplied network inputs, safe dry run, and prerequisites for a future
release. Deployment is not established by this repository or its local tests.

## Evidence and evaluation

The [rehearsal evidence template](docs/aircraft-return-readiness/rehearsal-evidence.md)
and [rehearsal checklist](docs/evidence/aircraft-return-readiness-rehearsal-checklist.md)
are not results. Record an actual run, its fixture and revision identities,
observations, failures, and any fallback in an approved evidence location.
The [cost model](docs/aircraft-return-readiness/cost-model.md) contains
unapproved assumptions rather than a cloud bill or validated customer savings.

## Limitations

This is a demonstrator, not a production aircraft-return, legal, financial, or
technical-acceptance system. Demo sign-in uses a shared passcode and selectable
personas. Some fleet runs, decisions, and approval pauses are process-local and
are lost on restart. The simulated outbox does not send real messages or make
bookings. Model quality, private connectivity, recovery, availability, and
production readiness require separate evidence.

## Disclaimer

All data is synthetic. The project is not affiliated with or endorsed by any
airline, lessor, manufacturer, or aviation authority, and it must not be used
for airworthiness, maintenance, legal, or financial decisions. Parts of the
content were created with AI assistance. See [DISCLAIMER.md](DISCLAIMER.md)
for the full statement.

## License

Project-owned content is available under the [MIT License](LICENSE).
Third-party dependencies have separate license terms and notice requirements,
listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). Review those
requirements before distributing the application or its container.
