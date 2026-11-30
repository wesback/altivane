---
title: "Private Azure deployment"
description: "Inputs, release boundaries, and limitations for a separately authorized deployment."
---

## Deployment boundary

The application and its fixtures are synthetic. Provisioning, live model calls,
workflow activation, and expenditure require separate authorization from the
target environment owner. The [cost model](aircraft-return-readiness/cost-model.md)
records no cost or execution approval.

> [!WARNING]
> The staged `all` and `app` paths and the redeployment scripts activate an
> image without verifying its signature. The legacy Terraform path also accepts
> an image digest without verifying it. The signing workflows sign and verify
> an image but do not activate it. Do not use these activation paths until a
> source-bound, signature-gated release path has been established and verified.

The staged deployment archives files from the current workspace, including
untracked or ignored files outside its explicit exclusions. Its assurance
stage records the Git `HEAD`, but that alone does not prove which files were
archived. The staged `--repo-url` and `--git-ref` options do not select the
archive contents. A later deployment must independently verify the source
contents and the signed image digest before activation.

The default `all` stage also runs live Foundry evaluation and red teaming.
These operations can incur costs and produce external service data; they are
not part of local tests. No cloud deployment, live model result, private route,
or release is established by this guide.

## Prerequisites

Before any separately authorized provisioning or model call, the owner must
approve the revision, synthetic fixtures, tenant, subscription, region, model,
quota, cost and execution scope, resource names, private connectivity, and
deployment identity. Verify the model manifest against the target environment;
the checked-in manifest is not evidence of approval for another environment.

The staged scripts require Python 3, Terraform 1.17 or later, Git, and an
authenticated Azure CLI with the necessary resource and role-assignment
permissions. The platform and app stages also require the target repository's
immutable GitHub OIDC subject prefix:
`repo:<owner>@<owner-id>/<repository>@<repository-id>`. Obtain the numeric
identities and verify the actual claims before configuring federation.

The platform and app stages also require an operator-supplied X.509 signing
certificate distinguished name via `--signing-certificate-subject`,
`-SigningCertificateSubject`, or `AIRLINEDEMO_SIGNING_CERT_SUBJECT`. Include
country (`C`), state or province (`ST` or `S`), and organization (`O`) for
Notation; include the intended common name (`CN`). Terraform has no default for
`signing_certificate_subject`. Protect the external variable file and, for an
existing deployment, verify the subject against its certificate before
planning changes or destruction.

Keep the deployment files outside Git. By default, the staged scripts use
`%LOCALAPPDATA%\airlinedemo\<prefix>` on Windows and
`~/.local/state/airlinedemo/<prefix>` on Linux and macOS. `DEPLOY_STATE_DIR`
overrides that location. The files include Terraform variables and backend
configuration; protect them and do not commit them, plans, credentials, or
secret values. Supply the demo passcode through a protected environment or
standard input, and keep its deployed value in Key Vault.

Deployment workflows remain unconfigured for a new target. Before a separately
authorized workflow activation, configure
`ISOLATED_GITHUB_OIDC_SUBJECT_PREFIX` in each isolated workflow invocation to
the exact trusted prefix, and verify repository, environment, runner, and
federated-credential protections. The retained workflow files do not set that
variable; the isolated preflight fails closed without it.

Before a separately authorized signing workflow run, set the release
environment variable `AZURE_KV_SIGNING_CERT_SUBJECT` to the complete subject of
the intended Key Vault certificate in RFC2253 format. On a host with authorized
private access, obtain the public certificate and run
`openssl x509 -in <certificate.pem> -noout -subject -nameopt RFC2253`; use the
exact output after `subject=`. The isolated workflow rejects a missing subject
or a subject that does not match the entire downloaded certificate, then
retains Notation's strict, subject-pinned verification. OpenSSL is required on
the signing runner.

## Network inputs

Choose operator-approved, non-overlapping canonical IPv4 CIDRs:

* `--executor-vnet-cidr` or `-ExecutorVnetCidr` for the executor VNet
* `--executor-subnet-cidr` or `-ExecutorSubnetCidr` for a subnet within it
* `--app-vnet-cidr` or `-AppVnetCidr` for the application VNet

The staged script checks IPv4 syntax, executor-subnet containment, and
executor/application overlap. Independently check Azure subnet sizing,
Foundry requirements, and every other network to be peered. The application
Terraform derives subnets from the first application VNet range.

`bootstrap` needs the executor VNet and subnet; `platform` and `app` need the
executor and application VNets; `all` needs all three. Later runs reuse values
from external `bootstrap.tfvars.json` and `demo.tfvars.json`. For older state
files without these fields, supply ranges verified against the existing
resources. Bootstrap destruction also requires its saved variable file and
executor ranges. The legacy `deploy.sh` platform path requires
`--app-vnet-cidr` on each run.

Presenter and reviewer ingress requires an approved allowlist. An empty list
denies ingress. `--allow-my-ip` discovers the current public address using an
external service; use it only when that lookup and address are approved. An
NSP IP rule does not make a disabled public data endpoint reachable.

## Preview inputs

Replace the placeholders with approved values before running a dry run. This
resolves configuration and creates the external state directory, but makes no
Azure calls when `--allow-my-ip` is omitted. It does not validate cloud
permissions, network reachability, image provenance, or deployment readiness.

```powershell
.\scripts\deploy-demo.ps1 -Prefix demo1 -Stage all -DryRun `
  -ExecutorVnetCidr '<executor-vnet-cidr>' `
  -ExecutorSubnetCidr '<executor-subnet-cidr>' `
  -AppVnetCidr '<application-vnet-cidr>' `
  -GitHubOidcSubjectPrefix 'repo:<owner>@<owner-id>/<repository>@<repository-id>' `
  -SigningCertificateSubject '<signing-subject>'
```

```sh
python3 scripts/deploy-demo.py --prefix demo1 --stage all --dry-run \
  --executor-vnet-cidr '<executor-vnet-cidr>' \
  --executor-subnet-cidr '<executor-subnet-cidr>' \
  --app-vnet-cidr '<application-vnet-cidr>' \
  --github-oidc-subject-prefix 'repo:<owner>@<owner-id>/<repository>@<repository-id>' \
  --signing-certificate-subject '<signing-subject>'
```

The prefix must match the scripts' naming rules, and the OIDC subject must
contain the actual repository names and numeric IDs. Do not commit the replaced
values.

## Staged orchestration

The Python entry point supports the following stages, plus `destroy`:

1. `bootstrap` creates the protected state backend and private executor.
2. `platform` copies the workspace archive to the executor, prepares external
   Terraform inputs, and applies the platform configuration.
3. `prepare-app` builds and pushes an image, prepares a Key Vault passcode, and
   initializes SQL users and migrations.
4. `agents` publishes the managed specialists and records their configuration.
5. `assurance` runs live evaluation and red teaming and records a receipt.
6. `app` applies the app configuration, updates the Container App to the
   prepared digest, and attempts a local health check.

The default `all` runs all six. `app` can also run separately and does not
require an assurance receipt. The PowerShell wrapper cannot select `assurance`
as an individual stage; use the Python entry point if an independently
authorized assurance run is needed. The staged Terraform applies use
`-auto-approve`, not a reviewed saved plan. A successful local health request
is not proof of private network boundaries or release readiness.

## Reproducible deployment intent

For a future approved environment:

1. Check out the approved repository revision, record its identity, and verify
   all build inputs, including ignored and untracked workspace files. Do not
   treat the staged archive or `HEAD` alone as source-binding evidence.
2. Have the authorized owner protect the Terraform backend and verify private
   data-plane connectivity, DNS, roles, explicit network ranges, and the model
   manifest. Public data-service access and storage shared keys remain disabled.
3. From an approved private executor, use reviewed external variable and
   backend files. `scripts/prebootstrap-deployment.sh` checks the configured
   identity, files, provider registration, and formatting. Provider
   registration requires its explicit `--register-providers` option.
4. Create and review a saved Terraform plan, apply only the approved plan, and
   compare a repeated plan for unexplained drift. Before applying any plan that
   activates an image, resolve the signature and source-binding warning above.
   `scripts/bootstrap-deployment.sh` displays a saved plan and requires `yes`
   before applying it, but it does not verify image signatures.
5. Produce and retain build provenance, an immutable image digest, and a
   verified signature. Configure an independently verified activation gate before
   any rollout. The existing signing workflow alone does not deploy the image.
6. After an authorized activation, verify role boundaries, health, private
   connectivity, synthetic seeding, and restart behavior. Record observations
   and failures rather than treating a plan or a template as evidence.

The [readiness guide](aircraft-return-readiness/README.md#setup-and-deployment)
contains the lower-level saved-plan commands and rehearsal steps. Actual
deployment and smoke-check evidence remain unverified.

## Seed, reset, and teardown

The configured Container App enables `Demo__SeedCases` and
`Demo__SeedJourney`. These create scripted synthetic examples on startup
without overwriting cases that already contain work. A run-specific reset is
not a database wipe.

The redeployment script's reseed modes clear application tables before
restarting the app; they are destructive and separate from a run reset. They
also belong to the unverified rollout path described above. Preserve required
data and obtain owner approval before any reset or teardown.

For an existing deployment, the staged `destroy` operation removes application
resources; `--include-bootstrap` additionally removes the executor and
protected state backend. It does not ask for confirmation. Verify the target,
state files, retention requirements, and recovery plan first. The
[readiness teardown procedure](aircraft-return-readiness/README.md#removal-and-teardown)
describes the separate saved-plan path.

## Security and verification

The Terraform design keeps Storage, Key Vault, registry, SQL, and Foundry data
services private and uses Entra identities. It restricts Container App ingress
to configured presenter/reviewer CIDRs. These declarations do not prove
deployed behavior.

Before a later release, retain target-specific evidence for the APIM public
access setting, private DNS and HTTPS reachability from the executor, and
failure from a network without private connectivity. Stop if private access,
the approved identity, verified image signature, or source binding is missing;
do not substitute public endpoints or unsigned images.
