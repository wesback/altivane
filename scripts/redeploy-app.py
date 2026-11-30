#!/usr/bin/env python3
"""Redeploy a new application version and/or reseed demo data on existing Azure infrastructure.

Runs private data-plane operations (private ACR push, optional EF Core migrations, optional Azure SQL
demo-data reset) on the existing private executor VM (`vm-<prefix>-deploy`) via `az vm run-command invoke`,
then rolls out the Container App image (or restarts the active revision for `--reseed-only`) and verifies
`/api/health`.
"""

from __future__ import annotations

import argparse
import base64
import hashlib
import json
import os
import re
import shlex
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[1]
PREFIX_RE = re.compile(r"^[a-z][a-z0-9]{2,9}$")
DIGEST_RE = re.compile(r"^sha256:[0-9a-f]{64}$")
GIT_REF_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._/-]{0,199}$")
GUID_RE = re.compile(r"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")


def fail(message: str, code: int = 2) -> None:
    print(f"redeploy-app: {message}", file=sys.stderr)
    raise SystemExit(code)


def run_cmd(
    args: list[str],
    *,
    cwd: Path | None = None,
    capture: bool = True,
    check: bool = True,
    env: dict[str, str] | None = None,
) -> subprocess.CompletedProcess[str]:
    resolved = shutil.which(args[0]) if args else None
    cmd = [resolved or args[0], *args[1:]] if args else args
    result = subprocess.run(
        cmd,
        cwd=str(cwd) if cwd else None,
        text=True,
        capture_output=capture,
        env=env,
    )
    if check and result.returncode != 0:
        detail = (result.stderr or result.stdout or "").strip()
        fail(f"command failed ({result.returncode}): {' '.join(args)}\n{detail}", code=result.returncode)
    return result


def az_json(*args: str) -> Any:
    proc = run_cmd(["az", *args, "-o", "json"])
    text = proc.stdout.strip()
    return json.loads(text) if text else {}


def az_tsv(*args: str) -> str:
    return run_cmd(["az", *args, "-o", "tsv"]).stdout.strip()


def validate_prefix(prefix: str) -> str:
    if not PREFIX_RE.fullmatch(prefix):
        fail("--prefix must be 3-10 lowercase letters or digits starting with a letter.")
    return prefix


def validate_git_ref(git_ref: str) -> str:
    if not GIT_REF_RE.fullmatch(git_ref):
        fail("--git-ref must be a branch, tag, or commit name without revision expressions or shell metacharacters.")
    return git_ref


def validate_guid(value: str, label: str) -> str:
    if not GUID_RE.fullmatch(value):
        fail(f"{label} must be a UUID.")
    return value


def state_dir_for(prefix: str) -> Path:
    override = os.environ.get("DEPLOY_STATE_DIR")
    if override:
        base = Path(override)
    elif os.name == "nt":
        local_app_data = os.environ.get("LOCALAPPDATA") or str(Path.home() / "AppData" / "Local")
        base = Path(local_app_data) / "airlinedemo" / prefix
    else:
        base = Path.home() / ".local" / "state" / "airlinedemo" / prefix
    base.mkdir(parents=True, exist_ok=True)
    return base


def derived_names(subscription_id: str, prefix: str) -> dict[str, str]:
    suffix = hashlib.sha1(f"{subscription_id}/{prefix}".encode("utf-8")).hexdigest()[:6]
    return {
        "suffix": suffix,
        "bootstrap_rg": f"rg-{prefix}-tfstate",
        "state_account": f"st{prefix}tf{suffix}",
        "executor_vm": f"vm-{prefix}-deploy",
        "resource_group": f"rg-{prefix}",
        "sql_server": f"sql-{prefix}-{suffix}",
        "sql_database": "airlinedemo",
        "storage_account": f"st{prefix}{suffix}",
        "key_vault": f"kv-{prefix}-{suffix}",
        "acr_name": f"acr{prefix}{suffix}",
        "container_app": f"ca-{prefix}",
    }


def detect_repo_url() -> str:
    proc = run_cmd(["git", "remote", "get-url", "origin"], cwd=REPO_ROOT, check=False)
    url = proc.stdout.strip()
    if not url:
        fail("could not determine git origin URL; pass --repo-url explicitly.")
    if url.startswith("git@github.com:"):
        url = "https://github.com/" + url.removeprefix("git@github.com:")
    if not url.endswith(".git"):
        url += ".git"
    return url


def detect_git_ref() -> str:
    proc = run_cmd(["git", "rev-parse", "HEAD"], cwd=REPO_ROOT, check=False)
    return proc.stdout.strip() or "main"


def discover_azure_context() -> dict[str, str]:
    account = az_json("account", "show")
    return {
        "subscription_id": validate_guid(account["id"], "Azure subscription ID"),
        "tenant_id": validate_guid(account["tenantId"], "Azure tenant ID"),
    }


def load_json_file(path: Path) -> dict[str, Any]:
    if not path.is_file():
        return {}
    return json.loads(path.read_text(encoding="utf-8"))


def save_json_file(path: Path, data: dict[str, Any]) -> None:
    path.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")


def run_on_vm(rg: str, vm_name: str, script: str) -> str:
    with tempfile.NamedTemporaryFile("w", suffix=".sh", encoding="utf-8", newline="\n", delete=False) as tmp:
        tmp.write(script)
        script_path = Path(tmp.name)
    try:
        result = az_json(
            "vm", "run-command", "invoke",
            "--resource-group", rg,
            "--name", vm_name,
            "--command-id", "RunShellScript",
            "--scripts", f"@{script_path}",
        )
    finally:
        script_path.unlink(missing_ok=True)
    values = result.get("value") or []
    message = "\n".join(item.get("message", "") for item in values)
    if "[stderr]" in message:
        stdout_part, _, stderr_part = message.partition("[stderr]")
    else:
        stdout_part, stderr_part = message, ""
    if "EXIT_CODE=0" not in stdout_part and "Enable succeeded" not in message and stderr_part.strip():
        print(stderr_part.strip(), file=sys.stderr)
    return message


def run_checked_on_vm(rg: str, vm_name: str, script: str) -> str:
    wrapped = "#!/usr/bin/env bash\nset -euo pipefail\n" + script + "\necho '__REDEPLOY_APP_OK__'\n"
    output = run_on_vm(rg, vm_name, wrapped)
    if "__REDEPLOY_APP_OK__" not in output:
        fail(f"remote command on VM '{vm_name}' failed:\n{output}", code=1)
    return output


def extract_line_marker(output: str, marker: str) -> str:
    matches = [line.split(marker, 1)[1].strip() for line in output.splitlines() if marker in line]
    if not matches:
        fail(f"expected marker '{marker}' in remote output:\n{output}", code=1)
    return matches[-1]


def extract_json_marker(output: str, marker: str) -> dict[str, Any]:
    return json.loads(extract_line_marker(output, marker))


ARCHIVE_ROOTS = ("Dockerfile", "AirlineDemo.sln", "config", "backend", "frontend", "infra/terraform")


def resolve_short_sha(git_ref: str) -> str:
    proc = run_cmd(["git", "rev-parse", "--short", git_ref], cwd=REPO_ROOT, check=False)
    sha = proc.stdout.strip()
    return sha if re.fullmatch(r"[0-9a-f]{7,12}", sha) else "local"


def build_git_archive(git_ref: str) -> bytes:
    validate_git_ref(git_ref)
    resolved = shutil.which("git") or "git"
    result = subprocess.run(
        [resolved, "archive", "--format=tar.gz", git_ref, "--", *ARCHIVE_ROOTS],
        cwd=str(REPO_ROOT),
        capture_output=True,
    )
    if result.returncode != 0:
        detail = result.stderr.decode("utf-8", errors="replace").strip()
        fail(f"git archive failed for '{git_ref}':\n{detail}", code=result.returncode)
    return result.stdout


def sync_git_ref_to_vm(rg: str, vm_name: str, prefix: str, git_ref: str) -> None:
    archive_bytes = build_git_archive(git_ref)
    encoded = base64.b64encode(archive_bytes).decode("ascii")
    chunk_size = 160_000
    chunks = [encoded[i : i + chunk_size] for i in range(0, len(encoded), chunk_size)]
    print(f"    Syncing '{git_ref}' archive to VM ({len(archive_bytes) / 1024:.0f} KB in {len(chunks)} chunks)...")
    run_checked_on_vm(
        rg,
        vm_name,
        f'WORK=/var/lib/airlinedemo/{prefix}\nsudo mkdir -p "$WORK" && sudo chown "$(id -u):$(id -g)" "$WORK"\n: > "$WORK/repo.tar.gz.b64"\n',
    )
    for chunk in chunks:
        run_checked_on_vm(
            rg,
            vm_name,
            f"cat >> /var/lib/airlinedemo/{prefix}/repo.tar.gz.b64 <<'__CHUNK__'\n{chunk}\n__CHUNK__\n",
        )
    run_checked_on_vm(
        rg,
        vm_name,
        f"""WORK=/var/lib/airlinedemo/{prefix}
sudo rm -rf "$WORK/repo" && mkdir -p "$WORK/repo"
base64 -d "$WORK/repo.tar.gz.b64" | tar -xzf - -C "$WORK/repo"
rm -f "$WORK/repo.tar.gz.b64"
""",
    )


def step_build_and_push(
    *,
    prefix: str,
    azure_ctx: dict[str, str],
    bootstrap_rg: str,
    executor_vm: str,
    names: dict[str, str],
    repo_url: str,
    git_ref: str,
    state_dir: Path,
) -> str:
    del repo_url
    print(f"\n==> [Build] Syncing '{git_ref}' and pushing new image to private ACR '{names['acr_name']}'")
    sync_git_ref_to_vm(bootstrap_rg, executor_vm, prefix, git_ref)
    short_sha = resolve_short_sha(git_ref)
    acr = names["acr_name"]
    subscription_id = shlex.quote(azure_ctx["subscription_id"])
    script = f"""
WORK=/var/lib/airlinedemo/{prefix}
cd "$WORK/repo"
az login --identity --allow-no-subscriptions >/dev/null
az account set --subscription {subscription_id}

az acr login --name "{acr}"
IMAGE_TAG="demo-{short_sha}-$(date -u +%Y%m%d%H%M%S)"
IMAGE_REF="{acr}.azurecr.io/airline-api:$IMAGE_TAG"
sudo docker build -t "$IMAGE_REF" .
sudo docker push "$IMAGE_REF"
DIGEST=$(az acr repository show --name "{acr}" --image "airline-api:$IMAGE_TAG" --query digest -o tsv)
echo "IMAGE_DIGEST:$DIGEST"
"""
    output = run_checked_on_vm(bootstrap_rg, executor_vm, script)
    digest = extract_line_marker(output, "IMAGE_DIGEST:")
    if not DIGEST_RE.fullmatch(digest):
        fail(f"invalid image digest returned: {digest!r}")
    print(f"    Pushed digest: {digest}")

    prepared_path = state_dir / "prepared-app.json"
    prepared = load_json_file(prepared_path)
    prepared["image_digest"] = digest
    save_json_file(prepared_path, prepared)
    return digest


def step_run_migrations(
    *,
    prefix: str,
    azure_ctx: dict[str, str],
    bootstrap_rg: str,
    executor_vm: str,
    names: dict[str, str],
    state_dir: Path,
) -> None:
    print(f"\n==> [Migrations] Running EF Core migrations and SQL grants against '{names['sql_server']}'")
    rg = names["resource_group"]
    sql_server = names["sql_server"]
    sql_db = names["sql_database"]
    subscription_id = shlex.quote(azure_ctx["subscription_id"])
    tenant_id = shlex.quote(azure_ctx["tenant_id"])

    tf_outputs = load_json_file(state_dir / "terraform-outputs.json")
    grants_b64 = ""
    if "app_sql_grant_statements" in tf_outputs and "migration_sql_grant_statements" in tf_outputs:
        grants_b64 = base64.b64encode(
            json.dumps({
                "appGrants": tf_outputs["app_sql_grant_statements"]["value"],
                "migrationGrants": tf_outputs["migration_sql_grant_statements"]["value"],
            }).encode("utf-8")
        ).decode("ascii")

    if grants_b64:
        grants_snippet = f"echo '{grants_b64}' | base64 -d > \"$WORK/sql-grants.json\""
    else:
        grants_snippet = f"""
export ARM_USE_AZUREAD=true
export ARM_USE_MSI=true
export ARM_SUBSCRIPTION_ID={subscription_id}
export ARM_TENANT_ID={tenant_id}
terraform -chdir=infra/terraform init -reconfigure -input=false -backend-config="$WORK/backend.hcl" >/dev/null
terraform -chdir=infra/terraform output -json | jq '{{appGrants: .app_sql_grant_statements.value, migrationGrants: .migration_sql_grant_statements.value}}' > "$WORK/sql-grants.json"
"""

    script = f"""
WORK=/var/lib/airlinedemo/{prefix}
cd "$WORK/repo"
az login --identity --allow-no-subscriptions >/dev/null
az account set --subscription "{azure_ctx['subscription_id']}"

{grants_snippet}

APP_CLIENT_ID=$(az identity show -g "{rg}" -n "id-airline-app" --query clientId -o tsv)
MIG_CLIENT_ID=$(az identity show -g "{rg}" -n "id-airline-migration" --query clientId -o tsv)

jq \
  --arg server "{sql_server}.database.windows.net" \
  --arg database "{sql_db}" \
  --arg appClientId "$APP_CLIENT_ID" \
  --arg migrationClientId "$MIG_CLIENT_ID" \
  '. + {{server: $server, database: $database, appClientId: $appClientId, migrationClientId: $migrationClientId}}' \
  "$WORK/sql-grants.json" > "$WORK/sql-config.json"

dotnet run --project backend/AirlineDemo.Deployment -- "$WORK/sql-config.json"
rm -f "$WORK/sql-config.json" "$WORK/sql-grants.json"
"""
    mig_id = az_tsv("identity", "show", "-g", rg, "-n", "id-airline-migration", "--query", "id")
    run_cmd(["az", "vm", "identity", "assign", "-g", bootstrap_rg, "-n", executor_vm, "--identities", mig_id, "-o", "none"])
    try:
        run_checked_on_vm(bootstrap_rg, executor_vm, script)
    finally:
        run_cmd(
            ["az", "vm", "identity", "remove", "-g", bootstrap_rg, "-n", executor_vm, "--identities", mig_id, "-o", "none"],
            check=False,
        )


def step_reseed_sql(
    *,
    prefix: str,
    azure_ctx: dict[str, str],
    bootstrap_rg: str,
    executor_vm: str,
    names: dict[str, str],
    repo_url: str,
    git_ref: str,
    sync_repo: bool,
) -> int:
    print(f"\n==> [Reseed] Clearing SQL demo data in '{names['sql_server']}/{names['sql_database']}'")
    sql_server = names["sql_server"]
    sql_db = names["sql_database"]
    subscription_id = shlex.quote(azure_ctx["subscription_id"])
    reseed_cfg = base64.b64encode(
        json.dumps({"server": f"{sql_server}.database.windows.net", "database": sql_db}).encode("utf-8")
    ).decode("ascii")

    del repo_url
    if sync_repo:
        sync_git_ref_to_vm(bootstrap_rg, executor_vm, prefix, git_ref)

    script = f"""
WORK=/var/lib/airlinedemo/{prefix}
cd "$WORK/repo"
az login --identity --allow-no-subscriptions >/dev/null
az account set --subscription {subscription_id}

echo '{reseed_cfg}' | base64 -d > "$WORK/reseed-config.json"
trap 'rm -f "$WORK/reseed-config.json"' EXIT
dotnet run --project backend/AirlineDemo.Deployment -- reset-demo-data "$WORK/reseed-config.json"
"""
    output = run_checked_on_vm(bootstrap_rg, executor_vm, script)
    cleared = int(extract_line_marker(output, "RESEED_TABLES_CLEARED:"))
    print(f"    Cleared {cleared} SQL table(s); startup seeders will reseed demo cases and journeys.")
    return cleared


def step_rollout_container_app(
    *,
    prefix: str,
    azure_ctx: dict[str, str],
    bootstrap_rg: str,
    executor_vm: str,
    names: dict[str, str],
    digest: str | None,
    reseed_only: bool,
    sync_terraform: bool,
    state_dir: Path,
) -> str:
    rg = names["resource_group"]
    ca = names["container_app"]
    acr = names["acr_name"]
    subscription_id = shlex.quote(azure_ctx["subscription_id"])
    tenant_id = shlex.quote(azure_ctx["tenant_id"])

    if reseed_only:
        print(f"\n==> [Restart] Restarting active revision of Container App '{ca}' to trigger startup seeding")
        script = f"""
az login --identity --allow-no-subscriptions >/dev/null
az account set --subscription {subscription_id}

REV=$(az containerapp revision list --name "{ca}" --resource-group "{rg}" --query "[?properties.active].name | [0]" -o tsv)
if [ -z "$REV" ]; then
  echo "No active revision found for Container App '{ca}'." >&2
  exit 1
fi
az containerapp revision restart --name "{ca}" --resource-group "{rg}" --revision "$REV" -o none
FQDN=$(az containerapp show --name "{ca}" --resource-group "{rg}" --query properties.configuration.ingress.fqdn -o tsv)
echo "RESTARTED_REVISION:$REV"
echo "APP_URL:https://$FQDN"
"""
        output = run_checked_on_vm(bootstrap_rg, executor_vm, script)
        rev = extract_line_marker(output, "RESTARTED_REVISION:")
        app_url = extract_line_marker(output, "APP_URL:")
        print(f"    Restarted revision: {rev}")
        print(f"    Live demo URL: {app_url}")
        return app_url

    assert digest is not None
    image_ref = f"{acr}.azurecr.io/airline-api@{digest}"
    tf_snippet = ""
    if sync_terraform:
        print(f"\n==> [Rollout] Syncing Terraform state and updating Container App '{ca}'")
        local_tfvars_path = state_dir / "demo.tfvars.json"
        if local_tfvars_path.is_file():
            tfvars = load_json_file(local_tfvars_path)
            tfvars["image_digest"] = digest
            save_json_file(local_tfvars_path, tfvars)
        tf_snippet = f"""
WORK=/var/lib/airlinedemo/{prefix}
cd "$WORK/repo"
if [ ! -f "$WORK/demo.tfvars.json" ] || [ ! -f "$WORK/backend.hcl" ]; then
  echo "Missing $WORK/demo.tfvars.json or $WORK/backend.hcl on executor VM for --sync-terraform." >&2
  exit 1
fi
jq --arg digest "{digest}" '.image_digest = $digest' "$WORK/demo.tfvars.json" > "$WORK/demo.tfvars.json.tmp"
mv "$WORK/demo.tfvars.json.tmp" "$WORK/demo.tfvars.json"

export ARM_USE_AZUREAD=true
export ARM_USE_MSI=true
export ARM_SUBSCRIPTION_ID={subscription_id}
export ARM_TENANT_ID={tenant_id}
terraform -chdir=infra/terraform init -reconfigure -input=false -backend-config="$WORK/backend.hcl"
terraform -chdir=infra/terraform apply -auto-approve -input=false -var-file="$WORK/demo.tfvars.json"
"""
    else:
        print(f"\n==> [Rollout] Updating Container App '{ca}' to {image_ref}")

    script = f"""
az login --identity --allow-no-subscriptions >/dev/null
az account set --subscription {subscription_id}
{tf_snippet}
az containerapp update --name "{ca}" --resource-group "{rg}" --image "{image_ref}" -o none
FQDN=$(az containerapp show --name "{ca}" --resource-group "{rg}" --query properties.configuration.ingress.fqdn -o tsv)
echo "APP_URL:https://$FQDN"
"""
    output = run_checked_on_vm(bootstrap_rg, executor_vm, script)
    app_url = extract_line_marker(output, "APP_URL:")
    print(f"    Live demo URL: {app_url}")
    return app_url


def poll_health(app_url: str, *, timeout_seconds: int = 120, interval_seconds: int = 5) -> bool:
    deadline = time.monotonic() + max(timeout_seconds, 1)
    health_url = f"{app_url.rstrip('/')}/api/health"
    last_error = ""
    while True:
        try:
            with urllib.request.urlopen(health_url, timeout=15) as resp:
                body = resp.read().decode("utf-8", errors="replace").strip()
                if resp.status == 200:
                    print(f"    Health check HTTP {resp.status}: {body}")
                    return True
                last_error = f"HTTP {resp.status}: {body}"
        except Exception as exc:
            last_error = str(exc)
        if time.monotonic() >= deadline:
            print(
                f"    Warning: health check to {health_url} did not return HTTP 200 within {timeout_seconds}s "
                f"({last_error}). Check that your current IP is in the Container App ingress allowlist."
            )
            return False
        time.sleep(interval_seconds)


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Redeploy a new application version and/or reseed demo data on existing Azure infrastructure."
    )
    parser.add_argument("--prefix", default="demo1", help="3-10 lowercase letters/digits (default: demo1)")
    parser.add_argument("--repo-url", default="", help="Git repository HTTPS URL for the executor VM to pull")
    parser.add_argument("--git-ref", default="", help="Pushed Git branch/tag/SHA to deploy (default: local HEAD)")
    parser.add_argument(
        "--reseed",
        action="store_true",
        help="Clear Azure SQL demo data before activating the new revision so startup seeders reseed cleanly",
    )
    parser.add_argument(
        "--reseed-only",
        action="store_true",
        help="Skip image rebuild; clear Azure SQL demo data and restart the active Container App revision",
    )
    parser.add_argument(
        "--run-migrations",
        action="store_true",
        help="Run EF Core migrations and SQL grants before activating the new image",
    )
    parser.add_argument(
        "--sync-terraform",
        action="store_true",
        help="Also run terraform apply with the new image_digest to keep Terraform state in sync",
    )
    parser.add_argument(
        "--health-timeout",
        type=int,
        default=120,
        help="Seconds to poll /api/health after rollout/restart (default: 120)",
    )
    parser.add_argument("--dry-run", action="store_true", help="Print resolved plan and exit without Azure calls")
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    prefix = validate_prefix(args.prefix)

    if args.reseed_only and args.sync_terraform:
        fail("--reseed-only cannot be combined with --sync-terraform.")
    if args.reseed_only and args.run_migrations:
        fail("--reseed-only cannot be combined with --run-migrations.")

    reseed = args.reseed or args.reseed_only
    state_dir = state_dir_for(prefix)
    repo_url = args.repo_url or detect_repo_url()
    git_ref = validate_git_ref(args.git_ref or detect_git_ref())

    if args.dry_run:
        plan = {
            "prefix": prefix,
            "repo_url": repo_url,
            "git_ref": git_ref,
            "reseed": reseed,
            "reseed_only": args.reseed_only,
            "run_migrations": args.run_migrations,
            "sync_terraform": args.sync_terraform,
            "health_timeout": args.health_timeout,
            "state_dir": str(state_dir),
            "steps": (
                ["reseed-sql", "restart-container-app", "health-check"]
                if args.reseed_only
                else [
                    "build-and-push",
                    *(["run-migrations"] if args.run_migrations else []),
                    *(["reseed-sql"] if reseed else []),
                    "sync-terraform-and-update-container-app" if args.sync_terraform else "update-container-app",
                    "health-check",
                ]
            ),
        }
        print(json.dumps(plan, indent=2))
        return 0

    for tool in ("az", "git"):
        if not shutil.which(tool):
            fail(f"required tool '{tool}' is not on PATH.")

    azure_ctx = discover_azure_context()
    names = derived_names(azure_ctx["subscription_id"], prefix)
    bootstrap_outputs = load_json_file(state_dir / "bootstrap-outputs.json")
    bootstrap_rg = bootstrap_outputs.get("bootstrap_resource_group") or names["bootstrap_rg"]
    executor_vm = bootstrap_outputs.get("executor_vm_name") or names["executor_vm"]

    digest: str | None = None
    if not args.reseed_only:
        digest = step_build_and_push(
            prefix=prefix,
            azure_ctx=azure_ctx,
            bootstrap_rg=bootstrap_rg,
            executor_vm=executor_vm,
            names=names,
            repo_url=repo_url,
            git_ref=git_ref,
            state_dir=state_dir,
        )
        if args.run_migrations:
            step_run_migrations(
                prefix=prefix,
                azure_ctx=azure_ctx,
                bootstrap_rg=bootstrap_rg,
                executor_vm=executor_vm,
                names=names,
                state_dir=state_dir,
            )

    if reseed:
        step_reseed_sql(
            prefix=prefix,
            azure_ctx=azure_ctx,
            bootstrap_rg=bootstrap_rg,
            executor_vm=executor_vm,
            names=names,
            repo_url=repo_url,
            git_ref=git_ref,
            sync_repo=args.reseed_only,
        )

    app_url = step_rollout_container_app(
        prefix=prefix,
        azure_ctx=azure_ctx,
        bootstrap_rg=bootstrap_rg,
        executor_vm=executor_vm,
        names=names,
        digest=digest,
        reseed_only=args.reseed_only,
        sync_terraform=args.sync_terraform,
        state_dir=state_dir,
    )
    poll_health(app_url, timeout_seconds=args.health_timeout)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
