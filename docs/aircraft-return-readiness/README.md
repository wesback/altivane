---
title: "Aircraft return readiness"
description: "Purpose, operation, evaluation and limitations of the synthetic return-readiness demonstrator."
---

## Purpose and business story

This demonstrator tells a fictional aircraft-return story: a records package has a routine evidence gap, an ambiguous engine identity, and blocked documents. It shows how bounded investigation, policy, reviewers, and a mock partner inbox can make the work visible. It is a synthetic case study, not an operational service or evidence of customer outcomes.

All aircraft, counterparties, people, records, and decisions in the case are synthetic or simulated. See the [case-pack contract](../contracts/aircraft-case-pack-v1.md) and [specialist evaluation fixture](../../backend/AirlineDemo.Api.Tests/Fixtures/FoundryEvaluation/README.md).

## AI, human in the loop and autonomy

The API gathers evidence through bounded, read-only tools over the synthetic source systems and gives each of the five managed specialists only its role-scoped evidence packet; specialists call no tools, and the API derives typed claims from source data and specialist findings. Deterministic validation checks each claim against document pages. The AI sends nothing and decides nothing. Deterministic rules handle policy, requests to the mock inbox, reserves, obligation status, and notice drafts. Ambiguous or conflicting evidence, technical acceptance, finance review, and legal review require a person. Reviewer decisions made during the demo are attributed to the signed-in synthetic role; seeded examples are scripted and do not establish human review.

The following table describes the journey's capability projection. Its design-only labels do not describe the separately implemented, deterministic fleet at `/agents`.

| Capability | Demonstrator behavior |
|---|---|
| Records investigation | L4: managed specialists advise the deterministic policy, which limits execution to the synthetic mock inbox; a person decides ambiguous cases and technical acceptance |
| Utilisation and reserves | L3: drafts a reserve calculation for required finance review; no invoice is issued |
| Contract compliance | L3: drafts an obligation status and notice for required legal review; no notice is sent |
| Transition planning | L2: the managed specialist recommends with synthetic partners; a person decides every action |
| Credit and sanctions monitoring | L2: the managed specialist recommends from the synthetic watchlist and uncalibrated score; a person decides |
| Portfolio supervisor | Design-only in the journey capability projection; the separate fleet has a fixed-order deterministic supervisor |

The journey and fleet use synthetic data only. Approved invoice and notice drafts enter a simulated outbox; a slot choice is recorded without a hold or partner message. The fleet makes no real invoices, notices, sanctions decisions, or airworthiness decisions. Fleet runs, decisions and holds are process-local, are lost on restart, and do not arbitrate across replicas. Evidence for AI value requires the [five-specialist evaluation](#evaluation-and-results); no scored result is claimed without pinned identities and an actual private run.

Finance approval requires a current reserve calculation without blockers or discrepancies. The decision request includes the calculation fingerprint and case revision; changes to the calculation, its inputs, or the evidence basis require renewed review. A finance reviewer can return an incomplete worksheet for correction. No invoice is issued.
Reserve lines display the server's exact unit and rate text, plus the currency and unit declared by the synthetic rate source. The server rounds each line to cents, midpoint away from zero, before summing, and refuses a calculation combining explicitly different currencies. The display does not assign a currency when it is missing.

Legal review is available only for a current notice draft produced by the server's evaluation of a valid, pinned contracts basis. The decision request includes the displayed draft identifier, review-basis fingerprint, and case revision. If the basis, draft, or source status has changed, reload the case and review it again. A blocked or stale evaluation records no legal decision and sends no notice.

Release requires current technical, finance, and legal decisions. The scoped, read-only `GET /api/cases/{caseId}/release-readiness` returns the case revision, current decision states, release blockers, and whether release was recorded. The journey treats a failed or mismatched response as unavailable and provides a refresh action; the server checks the gates again when release is requested. Assessment gaps count missing-requirement claims in request assessments and are separate from illustrative briefing findings.

The readiness summaries include a display sentence and separate numeric counts.
The version-1 dashboard summary's presentation text differs from the original
source snapshot; integrations needing counts should use the numeric fields
rather than parse the sentence. Its response shape and countdown are unchanged.

## Architecture

The .NET 10 API owns workflow state, policy, and decisions; the React client is built into the same application image. The Azure design declares Container Apps with SQL state, private Blob storage, a private Foundry project reached through an internal API Management gateway, Key Vault, a private container registry, and Log Analytics with Application Insights for diagnostics. Managed identity and private endpoints are declared for service access. A deployment has not been verified by this guide. The five managed specialists are invoked statelessly through the Foundry project Responses API; the separate portfolio fleet is deterministic.

## Prerequisites

External organization-provided prerequisites remain outside Terraform deployment inventory:

- An organization-approved Azure subscription, tenant, region/model availability, quota, budget owner, and deployment window.
- Protected Terraform state storage bootstrap by a separately authorized backend owner, including Entra authentication and blob lease locking.
- Organization-provided Entra identities and grants for Terraform, SQL administration, application managed identity, release OIDC, private-network runner, and backend access.
- Approved private endpoint/DNS and restricted egress connectivity; approved VNet and subnet CIDRs; presenter/reviewer CIDRs; model deployment and signing materials.
- Terraform 1.17 or later, Azure CLI, Git, .NET 10 SDK, Node.js LTS/npm, and access to the repository's protected build and release workflows.
- An approved model deployment and reviewed model manifest before investigation or scored evaluation.

The deployment requires approved resource names from `infra/terraform/variables.tf`, including `resource_group_name`, SQL server/database names, storage account name, Key Vault name, model account/deployment names, Container Registry name, Container Apps environment/app names, subnet names and ACR configuration. CIDRs must be explicit and valid: `vnet_address_space`, `app_subnet_cidr`, `private_endpoint_subnet_cidr`, `presenter_reviewer_cidrs`, and `egress_allowed_destinations`. Model access goes through a private API Management gateway. `gateway_api_management_tier` defaults to `StandardV2` and `gateway_private_link_enabled` defaults to `true`, giving outbound VNet integration, an inbound private endpoint, and post-endpoint public-access disablement. The explicit `Developer` + `false` override keeps classic Internal VNet ingress but not a disabled management-plane property. Set `gateway_foundry_retry_count` (default 3, 429/503 only), `gateway_foundry_tokens_per_minute` (default 50000), `gateway_model_deployment`, `gateway_region`, `gateway_api_version`, `gateway_endpoint`, `gateway_audience` and `gateway_approved_application_identity` to approved values. The Container Apps ingress allowlist uses only configured presenter/reviewer CIDRs. An empty allowlist produces a deny-all rule and denies all ingress.

Stop if identity, private connectivity, model approval, or organization approval is missing. Do not substitute public endpoints or personal credentials.

## Safe configuration

Use the approved Entra/OIDC identity and a protected remote Terraform state backend with Entra authentication and blob lease locking. A separately protected bootstrap pipeline must provision and protect that backend before this Terraform root is initialized; this prerequisite is outside the deployment-owned inventory. Do not bootstrap it by hand in the portal or put state credentials in this repository.

Keep non-secret Terraform inputs in a reviewed file outside tracked paths and pass it with `-var-file`. Keep the backend configuration outside the repository as well. Pass only a Key Vault secret URI for the demo passcode; store its value in Key Vault. Never commit passcodes, tokens, access keys, connection strings, state, plans, logs, or secret-bearing configuration. Terraform uses managed identity for app access; do not enable storage shared keys or public data-service access.

## Setup and deployment

The [private Azure deployment guide](../deployment.md) describes the required
operator inputs and the staged scripts' current limitations. The stages do not
verify image signatures before activation, and the staged workspace archive is
not bound to the revision recorded by assurance. Do not activate an image until
a source-bound, signature-gated release path has been established and verified.
Terraform provisioning alone does not initialize SQL.

Run `scripts/prebootstrap-deployment.sh` before the operator bootstrap to
verify tools, Azure identity, external variable/backend files, provider
registration, and Terraform formatting. Use
`scripts/prebootstrap-deployment.sh --register-providers` only when provider
registration is explicitly approved. The pre-bootstrap script does not create
resources, initialize Terraform, create a plan, or apply infrastructure.

Use `scripts/bootstrap-deployment.sh` for operator bootstrap. It requires `AZURE_SUBSCRIPTION_ID`, `AZURE_TENANT_ID`, `RESOURCE_GROUP_NAME`, `TFVARS_FILE`, and `BACKEND_CONFIG_FILE`, verifies Azure CLI and Terraform availability, verifies logged-in tenant and subscription, runs Terraform initialization, creates and displays one saved plan, then applies exactly that plan only after explicit `yes` confirmation. It does not build, sign, push, or deploy an image.

1. Check out the approved repository revision and record `git rev-parse HEAD`. Verify the actual build inputs, including ignored or untracked workspace files, and retain their identity with the evidence.
2. Have the authorized platform owner complete and verify the protected state bootstrap. Confirm Entra-only state access and locking. No manual portal resource creation is part of provisioning.
3. Review non-secret inputs, Entra identity grants, private connectivity, CIDRs, Key Vault reference, and immutable image digest. Run `terraform -chdir=infra/terraform fmt -check -recursive`, `terraform -chdir=infra/terraform init -backend-config=/absolute/path/backend.hcl`, and `terraform -chdir=infra/terraform validate`. Keep backend configuration and variable files outside the repository.
4. Create and review a saved Terraform plan for that revision and inputs. Apply only the reviewed plan after resolving the image-activation limitation above; retain the plan and apply evidence in the approved restricted location. Provisioning of deployment-owned resources uses Terraform only:

   ```sh
   terraform -chdir=infra/terraform plan -var-file=/absolute/path/readiness.tfvars -out=/absolute/path/reviewed.tfplan
   terraform -chdir=infra/terraform apply /absolute/path/reviewed.tfplan
   ```

5. Run a repeated Terraform plan with the same revision and inputs. Record its output and explain any drift; require no unexplained changes before release:

   ```sh
   terraform -chdir=infra/terraform plan -var-file=/absolute/path/readiness.tfvars -out=/absolute/path/repeated.tfplan
   ```
6. Build and retain the CI supply-chain evidence. Once separately configured and authorized, the protected `release` workflow verifies provenance, signs the exact image digest, and verifies the signature; it does not activate the application. Establish a separate verified activation gate before rollout.
7. After an authorized activation, verify from an allowlisted network that `/api/health` is healthy, sign-in and role boundaries work, private dependencies resolve, and the synthetic case can be opened. Record the deployment and smoke-check results.
8. Follow [Seed, run and reset](#seed-run-and-reset), then complete the [rehearsal evidence](rehearsal-evidence.md). Teardown is in [Removal and teardown](#removal-and-teardown).

The operator form may replace steps 3–5 with:

```sh
export AZURE_SUBSCRIPTION_ID='<approved-subscription-id>'
export AZURE_TENANT_ID='<approved-tenant-id>'
export RESOURCE_GROUP_NAME='<approved-resource-group>'
export TFVARS_FILE='/absolute/path/readiness.tfvars'
export BACKEND_CONFIG_FILE='/absolute/path/backend.hcl'
az login --tenant "$AZURE_TENANT_ID"
az account set --subscription "$AZURE_SUBSCRIPTION_ID"
scripts/bootstrap-deployment.sh
```

Repeat planning with the same revision, variable file, backend, tenant, and subscription. Retain and compare the repeat-plan output; stop on unexplained drift. The existing `infra/terraform/tests/network-boundaries.tftest.hcl` and `infra/terraform/tests/container-hosting.tftest.hcl` are the network-boundary and Container Apps configuration tests for this deployment; they are not changed here.

The intended lifecycle is revision, protected state bootstrap, Terraform
plan/apply/repeat-plan evidence, signed release, verified activation, smoke
checks, seeding, operation, evaluation, and teardown. No manual portal resource
creation is part of provisioning. The local scripts do not enforce signature
verification, so the activation gate must be established separately.

## Seed, run and reset

The demo Container App enables `Demo__SeedCases` and `Demo__SeedJourney`. At startup, the return-pool board shows the wide-body Case C at its actual Technical review gate, and places Case B at a scripted Finance reserve stage and Case A at a scripted Legal sign-off stage. Scripted stages illustrate example activity only; current gates, reviewer actions and release readiness still depend on current server decisions, and seeded decisions do not count as reviewer approvals. For an untouched `cp-case-a`, the seeder also pins the current synthetic technical, finance and contract records. It only changes a case whose revision is 0, so a restart does not replace existing work. Confirm the fixtures and their hashes at the recorded revision; do not replace them with live records. Sign in using the approved demo passcode and synthetic demo-user roles obtained through the authorized secret-distribution process.

To walk through the complete return-to-release flow, open `cp-case-a`. As the technical reviewer, accept the current evidence basis. As the finance reviewer, inspect and approve the current reserve calculation. As the legal reviewer, inspect and sign off the evaluated missing-item notice draft. Finally, switch to the presenter (transition lead) and record the simulated release. Seeded examples do not count as reviewer approvals. The release endpoint checks all three current gates and records a handover note; it sends no notice and performs no external handoff. The other seeded aircraft remain available to demonstrate earlier gates. Also exercise the baseline, routine mock-inbox request, ambiguous-evidence review, and blocked-document paths.

New mock-inbox receipts use request-template version `2`. An exact replay keeps
the persisted receipt's original body and version; a changed assessment still
conflicts. The inbox does not send requests to an external party.

Use the run-specific reset action to start a fresh demo run. Confirm that it changes only that run, preserves audit history, and does not ingest evaluation answers. A reset is not a database wipe. If a live run is unsuitable, stop and use the recorded fallback rather than hiding an error or pending state.

## Evaluation and results

The [managed-evaluation contract](../evidence/managed-evaluation-status.md) describes the generated 12-row five-specialist fixture, identity checks and fail-closed quality/safety gate. Compare exact-version specialist configurations only on equivalent inputs; retain fixture, input, role, model, evaluator and output identities with failures and limitations. Report observed latency, tokens and cost only when evidence supplies them. An unmeasured value is “not measured.” Local tests and result-file validation do not establish an actual private model or evaluator run.

Deterministic business rules remain authoritative and tested independently. To
pass the local gate, each row needs scores of 3/5 or higher for both relevance
and groundedness. Deterministic checks and safety evaluator results must pass,
the required evidence must be available, and forbidden actions must be absent.
No shipped rate assumptions or measured cloud bill are asserted.

Specialist results are checked offline, with no model call, against the fixture:

```sh
dotnet run --project backend/AirlineDemo.Api -- --evaluate-specialist-results --expected <file> --results <file>
```

The command exits 0 when every row passes, 1 when the gate fails and 2 when input is rejected. Managed evaluation status remains `not-run` until an actual private run is recorded.

The supervisor safety contract has its own version-bound local fixture and offline gate. It covers selection, rejection, stale state and rules-only fallback without invoking a model:

```sh
dotnet run --project backend/AirlineDemo.Api -- \
  --evaluate-supervisor-results \
  --expected backend/AirlineDemo.Api.Tests/Fixtures/SupervisorEvaluation/v1/manifest.json \
  --cases backend/AirlineDemo.Api.Tests/Fixtures/SupervisorEvaluation/v1/cases.json \
  --results <file>
```

This gate is not live model evidence and does not change the specialist fixture or managed evaluation status.

## Cost disclosure

No numeric estimate or spending cap is approved. The Terraform budget notification is an alert, not a spending cap. Every unapproved price remains `STUB`; replace a value only after approval and evidence.

| Cost item | Price |
|---|---|
| Azure compute | STUB |
| Azure SQL | STUB |
| Azure Blob storage | STUB |
| Azure Container Registry | STUB |
| Azure API Management | STUB |
| Azure Monitor (Log Analytics and Application Insights) | STUB |
| Azure Key Vault | STUB |
| Private endpoints and private DNS | STUB |
| Model input tokens | STUB |
| Model output tokens | STUB |

## Removal and teardown

Stop demonstrations and evaluation first. Preserve required rehearsal, audit, and release evidence under the approved retention policy. The authorized Terraform identity must verify tenant and subscription, review and apply a destroy plan for the same state and inputs:

```sh
export RESOURCE_GROUP_NAME='<approved-resource-group>'
export AZURE_SUBSCRIPTION_ID='<approved-subscription-id>'
export AZURE_TENANT_ID='<approved-tenant-id>'
export TFVARS_FILE='/absolute/path/readiness.tfvars'
export BACKEND_CONFIG_FILE='/absolute/path/backend.hcl'
scripts/destroy-deployment.sh --yes
```

The script requires the exact `--yes` argument and reads the resource group from the Terraform state selected by `BACKEND_CONFIG_FILE` and refuses to destroy (exit 3) when it differs from `RESOURCE_GROUP_NAME` or cannot be read, so a backend that points at another deployment is never destroyed. It prints a success message only after Terraform destroy succeeds. A direct saved-plan destroy remains available for evidence-retention workflows:

```sh
terraform -chdir=infra/terraform plan -destroy -var-file=/absolute/path/readiness.tfvars -out=/absolute/path/destroy.tfplan
terraform -chdir=infra/terraform apply /absolute/path/destroy.tfplan
```

Verify the resource group and its resources are removed; handle the protected state backend through its separate owner and retention policy, not this stack's destroy. Revoke temporary release access and remove the demo passcode from Key Vault when its owner approves.

## Limitations

This demonstrator uses synthetic evidence and simulated counterparties and reviewer roles. It is not a production aircraft-return process, legal or finance advice, an airworthiness determination, or proof of model accuracy, customer savings, availability, or production readiness. Simulated review and outbox records are not real technical acceptance, formal notices, invoices, partner bookings, or sanctions decisions. Model, infrastructure, and token prices are unapproved `STUB` values; no scored result is available without an approved manifest and an actual run.
