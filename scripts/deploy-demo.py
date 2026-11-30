#!/usr/bin/env python3
"""Simplified, Windows-friendly Azure deployment script for the Aircraft Return Readiness demo.

Runs 6 transparent stages (or `destroy`) using standard Terraform (`infra/bootstrap` + `infra/terraform`)
and `az vm run-command invoke` on the private bootstrap executor VM so all data-plane operations
(private ACR, Key Vault, SQL, Foundry, Evaluations, Red Teaming) stay inside the VNet while you drive
everything from Windows.
"""

from __future__ import annotations

import argparse
import base64
import datetime
import hashlib
import io
import ipaddress
import json
import os
import re
import secrets
import shlex
import shutil
import subprocess
import sys
import tarfile
import tempfile
import urllib.request
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[1]
MODEL_MANIFEST_PATH = REPO_ROOT / "config" / "model-manifest.json"
DEMO_PLATFORM_PATH = REPO_ROOT / "config" / "demo-platform.json"
PREFIX_RE = re.compile(r"^[a-z][a-z0-9]{2,9}$")
DIGEST_RE = re.compile(r"^sha256:[0-9a-f]{64}$")
GIT_REF_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._/-]{0,199}$")
GUID_RE = re.compile(r"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")
COMMIT_SHA_RE = re.compile(r"^[0-9a-f]{40}$")
GITHUB_SUBJECT_RE = re.compile(r"^repo:[A-Za-z0-9-]+@[0-9]+/[A-Za-z0-9._-]+@[0-9]+$")
VNET_ID_RE = re.compile(
    r"^/subscriptions/(?P<subscription>[0-9a-fA-F-]{36})/resourceGroups/(?P<resource_group>[-\w.()]{1,90})"
    r"/providers/Microsoft\.Network/virtualNetworks/(?P<name>[-\w.]{2,64})$",
    re.IGNORECASE,
)
DEMO_VNET_NAME = "vnet-demo"
OPERATOR_DNS_LINK_NAME = "link-operator-access"
ALL_STAGES = ("bootstrap", "platform", "prepare-app", "agents", "assurance", "app")

VM_SETUP_SCRIPT = r"""set -euo pipefail
export DEBIAN_FRONTEND=noninteractive
KEYS=$(mktemp -d)
trap 'rm -rf "$KEYS"' EXIT
ARCH=$(dpkg --print-architecture)
CODENAME=$(lsb_release -cs)
RELEASE=$(lsb_release -rs)
sudo apt-get update -qq
sudo apt-get install -y -qq ca-certificates curl gnupg jq git unzip apt-transport-https lsb-release

curl -fsSL https://packages.microsoft.com/keys/microsoft.asc -o "$KEYS/microsoft.asc"
sudo gpg --batch --dearmor --yes -o /usr/share/keyrings/microsoft-prod.gpg "$KEYS/microsoft.asc"
echo "deb [arch=$ARCH signed-by=/usr/share/keyrings/microsoft-prod.gpg] https://packages.microsoft.com/repos/azure-cli/ $CODENAME main" \
  | sudo tee /etc/apt/sources.list.d/azure-cli.list >/dev/null
echo "deb [arch=$ARCH signed-by=/usr/share/keyrings/microsoft-prod.gpg] https://packages.microsoft.com/ubuntu/$RELEASE/prod $CODENAME main" \
  | sudo tee /etc/apt/sources.list.d/microsoft-prod.list >/dev/null

if ! command -v terraform >/dev/null 2>&1; then
  curl -fsSL https://apt.releases.hashicorp.com/gpg -o "$KEYS/hashicorp.asc"
  sudo gpg --batch --dearmor --yes -o /usr/share/keyrings/hashicorp-archive-keyring.gpg "$KEYS/hashicorp.asc"
  echo "deb [signed-by=/usr/share/keyrings/hashicorp-archive-keyring.gpg] https://apt.releases.hashicorp.com $CODENAME main" \
    | sudo tee /etc/apt/sources.list.d/hashicorp.list >/dev/null
fi

if ! command -v node >/dev/null 2>&1 || ! node -v | grep -q '^v22\.'; then
  curl -fsSL https://deb.nodesource.com/gpgkey/nodesource-repo.gpg.key -o "$KEYS/nodesource.asc"
  sudo gpg --batch --dearmor --yes -o /usr/share/keyrings/nodesource.gpg "$KEYS/nodesource.asc"
  echo "deb [signed-by=/usr/share/keyrings/nodesource.gpg] https://deb.nodesource.com/node_22.x nodistro main" \
    | sudo tee /etc/apt/sources.list.d/nodesource.list >/dev/null
fi

sudo apt-get update -qq
sudo apt-get install -y -qq azure-cli terraform docker.io nodejs dotnet-sdk-10.0
sudo systemctl enable --now docker

az version >/dev/null
terraform version >/dev/null
dotnet --list-sdks | grep -q '^10\.'
node -v | grep -q '^v22\.'

echo "VM_TOOLS_READY terraform=$(terraform version -json | jq -r .terraform_version) dotnet=$(dotnet --version) node=$(node -v)"
"""


def fail(message: str, code: int = 2) -> None:
    print(f"deploy-demo: {message}", file=sys.stderr)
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


def load_model_manifest(path: Path = MODEL_MANIFEST_PATH) -> dict[str, str]:
    try:
        manifest = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as exc:
        fail(f"could not read model manifest '{path}': {exc}")
    if manifest.get("approved") is not True:
        fail(f"model manifest '{path}' is not approved.")
    required = ("deploymentName", "model", "modelVersion", "region")
    missing = [key for key in required if not isinstance(manifest.get(key), str) or not manifest[key].strip()]
    if missing:
        fail(f"model manifest '{path}' is missing: {', '.join(missing)}")
    return {key: manifest[key].strip() for key in required}


def detect_git_short_sha() -> str:
    proc = run_cmd(["git", "rev-parse", "--short", "HEAD"], cwd=REPO_ROOT, check=False)
    sha = proc.stdout.strip()
    return sha if re.fullmatch(r"[0-9a-f]{7,12}", sha) else "local"


def detect_git_full_sha() -> str:
    proc = run_cmd(["git", "rev-parse", "HEAD"], cwd=REPO_ROOT, check=False)
    sha = proc.stdout.strip().lower()
    if not COMMIT_SHA_RE.fullmatch(sha):
        fail(f"could not determine 40-character git commit SHA from HEAD (got {sha!r}).")
    return sha


def build_repo_archive() -> bytes:
    """Create a compact tar.gz of the workspace files needed for Terraform, Docker build, SQL/Agent setup, and Foundry assurance."""
    excludes = {"bin", "obj", "node_modules", "dist", ".terraform", "__pycache__", ".git", "TestResults"}
    roots = (
        "Dockerfile",
        "AirlineDemo.sln",
        "config",
        "backend",
        "frontend",
        "infra/terraform",
        "scripts/run-foundry-assurance.py",
    )
    buf = io.BytesIO()
    with tarfile.open(fileobj=buf, mode="w:gz") as archive:
        for rel in roots:
            path = REPO_ROOT / rel
            if path.is_file():
                archive.add(path, arcname=rel)
            elif path.is_dir():
                for file_path in sorted(path.rglob("*")):
                    if file_path.is_file() and not any(part in excludes for part in file_path.parts):
                        archive.add(file_path, arcname=file_path.relative_to(REPO_ROOT).as_posix())
    return buf.getvalue()


def sync_repo_to_vm(rg: str, vm_name: str, prefix: str) -> None:
    archive_bytes = build_repo_archive()
    encoded = base64.b64encode(archive_bytes).decode("ascii")
    chunk_size = 160_000
    chunks = [encoded[i : i + chunk_size] for i in range(0, len(encoded), chunk_size)]
    print(f"    Syncing workspace to VM ({len(archive_bytes) / 1024:.0f} KB in {len(chunks)} chunks)...")
    run_checked_on_vm(
        rg,
        vm_name,
        f'WORK=/var/lib/airlinedemo/{prefix}\nsudo mkdir -p "$WORK" && sudo chown "$(id -u):$(id -g)" "$WORK"\n: > "$WORK/repo.tar.gz.b64"\n',
    )
    for idx, chunk in enumerate(chunks, start=1):
        run_checked_on_vm(
            rg,
            vm_name,
            f"cat >> /var/lib/airlinedemo/{prefix}/repo.tar.gz.b64 <<'__CHUNK__'\n{chunk}\n__CHUNK__\n",
        )
    run_checked_on_vm(
        rg,
        vm_name,
        f"""WORK=/var/lib/airlinedemo/{prefix}
rm -rf "$WORK/repo" && mkdir -p "$WORK/repo"
base64 -d "$WORK/repo.tar.gz.b64" | tar -xzf - -C "$WORK/repo"
rm -f "$WORK/repo.tar.gz.b64"
""",
    )


def detect_public_ip_cidr() -> str:
    with urllib.request.urlopen("https://api.ipify.org", timeout=10) as response:
        ip = response.read().decode("utf-8").strip()
    if not re.fullmatch(r"\d{1,3}(?:\.\d{1,3}){3}", ip):
        fail(f"unexpected public IP response from api.ipify.org: {ip!r}")
    return f"{ip}/32"


def ensure_ssh_public_key(state_dir: Path, explicit_path: str | None) -> str:
    if explicit_path:
        path = Path(explicit_path).expanduser()
        if not path.is_file():
            fail(f"SSH public key file not found: {path}")
        return path.read_text(encoding="utf-8").strip()

    default_pub = Path.home() / ".ssh" / "id_ed25519.pub"
    if default_pub.is_file():
        return default_pub.read_text(encoding="utf-8").strip()

    generated = state_dir / "executor_id_ed25519"
    pub = Path(f"{generated}.pub")
    if not pub.is_file():
        if not shutil.which("ssh-keygen"):
            fail("no SSH public key found at ~/.ssh/id_ed25519.pub and ssh-keygen is not installed; pass --ssh-key.")
        run_cmd(["ssh-keygen", "-t", "ed25519", "-N", "", "-f", str(generated)])
    return pub.read_text(encoding="utf-8").strip()


def discover_azure_context() -> dict[str, str]:
    account = az_json("account", "show")
    user = az_json("ad", "signed-in-user", "show")
    email = user.get("mail") or user.get("userPrincipalName") or ""
    if "@" not in email:
        fail("could not determine signed-in user email from Azure CLI.")
    return {
        "subscription_id": validate_guid(account["id"], "Azure subscription ID"),
        "tenant_id": validate_guid(account["tenantId"], "Azure tenant ID"),
        "operator_id": validate_guid(user["id"], "signed-in user object ID"),
        "operator_name": user.get("displayName") or email,
        "operator_email": email,
    }


def ensure_gateway_entra_app(names: dict[str, str]) -> dict[str, str]:
    """Create or reuse the APIM gateway Entra app registration locally (VM MSI has no Graph write rights)."""
    display_name = f"apim-{names['resource_group'].removeprefix('rg-')}-{names['suffix']} model gateway"
    role_id = "9b7eb471-01f8-471e-81a5-b8547e222692"
    apps = az_json("ad", "app", "list", "--display-name", display_name)
    if apps:
        app = apps[0]
    else:
        app = az_json("ad", "app", "create", "--display-name", display_name, "--sign-in-audience", "AzureADMyOrg")
    app_id = app["appId"]
    app_obj_id = app["id"]

    patch_body = {
        "api": {"requestedAccessTokenVersion": 2},
        "identifierUris": [f"api://{app_id}"],
        "appRoles": [
            {
                "id": role_id,
                "allowedMemberTypes": ["Application"],
                "value": "Gateway.Invoke",
                "displayName": "Invoke the private model gateway",
                "description": "Call the chat completions operation of the private model gateway.",
                "isEnabled": True,
            }
        ],
    }
    az_graph_rest("PATCH", f"https://graph.microsoft.com/v1.0/applications/{app_obj_id}", patch_body)

    sps = az_json("ad", "sp", "list", "--filter", f"appId eq '{app_id}'")
    sp = sps[0] if sps else az_json("ad", "sp", "create", "--id", app_id)
    sp_id = sp["id"]
    az_graph_rest("PATCH", f"https://graph.microsoft.com/v1.0/servicePrincipals/{sp_id}", {"appRoleAssignmentRequired": True})
    return {"app_id": app_id, "sp_id": sp_id, "role_id": role_id}


def az_graph_rest(method: str, uri: str, body: dict[str, Any], *, check: bool = True) -> None:
    with tempfile.NamedTemporaryFile("w", suffix=".json", encoding="utf-8", delete=False) as tmp:
        json.dump(body, tmp)
        body_path = Path(tmp.name)
    try:
        run_cmd(
            ["az", "rest", "--method", method, "--uri", uri, "--headers", "Content-Type=application/json",
             "--body", f"@{body_path}", "-o", "none"],
            check=check,
        )
    finally:
        body_path.unlink(missing_ok=True)


def assign_gateway_invoke_role(gateway_app: dict[str, str], principal_id: str) -> None:
    az_graph_rest(
        "POST",
        f"https://graph.microsoft.com/v1.0/servicePrincipals/{gateway_app['sp_id']}/appRoleAssignedTo",
        {
            "principalId": principal_id,
            "resourceId": gateway_app["sp_id"],
            "appRoleId": gateway_app["role_id"],
        },
        check=False,
    )


def parse_vnet_id(vnet_id: str) -> dict[str, str]:
    match = VNET_ID_RE.fullmatch(vnet_id)
    if not match:
        fail(
            "--operator-vnet-id must be a virtual network resource ID: "
            "/subscriptions/<id>/resourceGroups/<rg>/providers/Microsoft.Network/virtualNetworks/<name>."
        )
    return match.groupdict()


def demo_vnet_id(azure_ctx: dict[str, str], names: dict[str, str]) -> str:
    return (
        f"/subscriptions/{azure_ctx['subscription_id']}/resourceGroups/{names['resource_group']}"
        f"/providers/Microsoft.Network/virtualNetworks/{DEMO_VNET_NAME}"
    )


def _same_id(left: str | None, right: str) -> bool:
    return bool(left) and left.lower() == right.lower()


def _peering_to(rg: str, vnet: str, subscription: str, remote_id: str) -> list[str]:
    peerings = az_json(
        "network", "vnet", "peering", "list", "-g", rg, "--vnet-name", vnet, "--subscription", subscription
    ) or []
    return [p["name"] for p in peerings if _same_id((p.get("remoteVirtualNetwork") or {}).get("id"), remote_id)]


def _ensure_peering(rg: str, vnet: str, subscription: str, name: str, remote_id: str) -> None:
    if _peering_to(rg, vnet, subscription, remote_id):
        return
    run_cmd([
        "az", "network", "vnet", "peering", "create", "-g", rg, "--vnet-name", vnet, "-n", name,
        "--subscription", subscription, "--remote-vnet", remote_id,
        "--allow-vnet-access", "true", "--allow-forwarded-traffic", "false", "-o", "none",
    ])


def connect_operator_vnet(
    *, prefix: str, azure_ctx: dict[str, str], operator_vnet_id: str, state_dir: Path
) -> None:
    """Peer an operator VNet (for example a dev VM) with the demo VNet and link the private DNS zones.

    Runs as the signed-in operator, who needs network rights on both VNets. Data services stay private.
    """
    print(f"\n==> Connecting operator VNet {operator_vnet_id} to the private demo network")
    operator = parse_vnet_id(operator_vnet_id)
    names = derived_names(azure_ctx["subscription_id"], prefix)
    demo_id = demo_vnet_id(azure_ctx, names)
    demo_sub = azure_ctx["subscription_id"]
    save_json_file(state_dir / "operator-vnet.json", {"operator_vnet_id": operator_vnet_id})

    _ensure_peering(names["resource_group"], DEMO_VNET_NAME, demo_sub, f"operator-{operator['name']}", operator_vnet_id)
    _ensure_peering(operator["resource_group"], operator["name"], operator["subscription"], f"airline-{prefix}", demo_id)

    zones = az_json(
        "network", "private-dns", "zone", "list", "-g", names["resource_group"], "--query", "[].name"
    ) or []
    skipped: list[str] = []
    for zone in zones:
        links = az_json("network", "private-dns", "link", "vnet", "list", "-g", names["resource_group"], "-z", zone) or []
        if any(_same_id((link.get("virtualNetwork") or {}).get("id"), operator_vnet_id) for link in links):
            continue
        result = run_cmd([
            "az", "network", "private-dns", "link", "vnet", "create", "-g", names["resource_group"], "-z", zone,
            "-n", OPERATOR_DNS_LINK_NAME, "--virtual-network", operator_vnet_id,
            "--registration-enabled", "false", "--resolution-policy", "NxDomainRedirect", "-o", "none",
        ], check=False)
        if result.returncode != 0:
            skipped.append(zone)
    if skipped:
        print(
            "deploy-demo: warning: the operator VNet is already linked to another zone with the same name for: "
            + ", ".join(skipped)
            + ". Add the demo records to that zone if the operator needs those endpoints.",
            file=sys.stderr,
        )


def disconnect_operator_vnet(*, prefix: str, azure_ctx: dict[str, str], operator_vnet_id: str) -> None:
    """Remove operator peerings and DNS links so Terraform can delete the private DNS zones."""
    print(f"\n==> Disconnecting operator VNet {operator_vnet_id} from the demo network")
    operator = parse_vnet_id(operator_vnet_id)
    names = derived_names(azure_ctx["subscription_id"], prefix)
    demo_id = demo_vnet_id(azure_ctx, names)
    rg = names["resource_group"]
    demo_sub = azure_ctx["subscription_id"]

    zones = az_json("network", "private-dns", "zone", "list", "-g", rg, "--query", "[].name") or []
    for zone in zones:
        links = az_json("network", "private-dns", "link", "vnet", "list", "-g", rg, "-z", zone) or []
        for link in links:
            if _same_id((link.get("virtualNetwork") or {}).get("id"), operator_vnet_id):
                run_cmd([
                    "az", "network", "private-dns", "link", "vnet", "delete", "-g", rg, "-z", zone,
                    "-n", link["name"], "--yes", "-o", "none",
                ])
    for name in _peering_to(rg, DEMO_VNET_NAME, demo_sub, operator_vnet_id):
        run_cmd([
            "az", "network", "vnet", "peering", "delete", "-g", rg, "--vnet-name", DEMO_VNET_NAME, "-n", name,
            "--subscription", demo_sub, "-o", "none",
        ])
    for name in _peering_to(operator["resource_group"], operator["name"], operator["subscription"], demo_id):
        run_cmd([
            "az", "network", "vnet", "peering", "delete", "-g", operator["resource_group"],
            "--vnet-name", operator["name"], "-n", name, "--subscription", operator["subscription"], "-o", "none",
        ])


def build_backend_hcl(bootstrap_rg: str, state_account: str, prefix: str) -> str:
    return (
        f'resource_group_name  = "{bootstrap_rg}"\n'
        f'storage_account_name = "{state_account}"\n'
        f'container_name       = "tfstate"\n'
        f'key                  = "{prefix}.tfstate"\n'
        f"use_azuread_auth     = true\n"
    )


def load_demo_platform(path: Path = DEMO_PLATFORM_PATH) -> dict[str, Any]:
    if not path.is_file():
        return {"foundry_enabled": True}
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as exc:
        fail(f"could not read demo platform config '{path}': {exc}")


def build_tfvars(
    *,
    prefix: str,
    location: str,
    azure_ctx: dict[str, str],
    manifest: dict[str, str],
    bootstrap_outputs: dict[str, str],
    presenter_cidrs: list[str],
    budget_amount: int,
    github_oidc_subject_prefix: str,
    signing_certificate_subject: str,
    app_vnet_cidrs: list[str],
    platform_config: dict[str, Any] | None = None,
    gateway_app_client_id: str | None = None,
    image_digest: str | None = None,
    passcode_secret_uri: str | None = None,
    foundry_runtime_profile: dict[str, dict[str, str]] | None = None,
    assurance_release_config: dict[str, Any] | None = None,
) -> dict[str, Any]:
    today = datetime.date.today().replace(day=1).isoformat() + "T00:00:00Z"
    platform = platform_config if platform_config is not None else load_demo_platform()
    tfvars: dict[str, Any] = {
        "name_prefix": prefix,
        "subscription_id": azure_ctx["subscription_id"],
        "tenant_id": azure_ctx["tenant_id"],
        "location": location,
        "github_oidc_subject_prefix": github_oidc_subject_prefix,
        "presenter_reviewer_cidrs": presenter_cidrs,
        "sql_admin_group_name": bootstrap_outputs.get("executor_vm_name", azure_ctx["operator_name"]),
        "sql_admin_group_object_id": bootstrap_outputs["executor_principal_id"],
        "terraform_principal_object_id": bootstrap_outputs["executor_principal_id"],
        "model_deployment_name": manifest["deploymentName"],
        "model_name": manifest["model"],
        "model_version": manifest["modelVersion"],
        "budget_amount": budget_amount,
        "budget_start_date": today,
        "budget_contact_emails": [azure_ctx["operator_email"]],
        "telemetry_reader_group_id": azure_ctx["operator_id"],
        "telemetry_reader_principal_type": "User",
        "foundry_human_operator": {"principal_id": azure_ctx["operator_id"], "principal_type": "User"},
        "security_response_owner": {
            "name": azure_ctx["operator_name"],
            "email": azure_ctx["operator_email"],
        },
        "terraform_state_backend": {
            "storage_account_name": bootstrap_outputs["state_account"],
            "container_name": "tfstate",
            "key": f"{prefix}.tfstate",
            "use_azuread_auth": True,
            "locking_enabled": True,
        },
        "deployment_executor": {
            "vnet_id": bootstrap_outputs["executor_vnet_id"],
            "blob_dns_zone_id": bootstrap_outputs["blob_dns_zone_id"],
            "principal_id": bootstrap_outputs["executor_principal_id"],
        },
        "foundry_enabled": True,
        "enable_build_runner": False,
        **platform,
        "vnet_address_space": app_vnet_cidrs,
        "signing_certificate_subject": signing_certificate_subject,
    }
    if gateway_app_client_id:
        tfvars["gateway_existing_app_client_id"] = gateway_app_client_id
    if image_digest and passcode_secret_uri:
        tfvars["image_digest"] = image_digest
        tfvars["demo_passcode_secret_uri"] = passcode_secret_uri
    if foundry_runtime_profile:
        tfvars["foundry_runtime_profile"] = foundry_runtime_profile
    if assurance_release_config:
        tfvars["assurance_release_config"] = assurance_release_config
    return tfvars


def parse_agent_manifest_to_profile(manifest_json: dict[str, Any]) -> dict[str, dict[str, str]]:
    agents = manifest_json.get("agents")
    if not isinstance(agents, list) or len(agents) != 5:
        fail("expected 5 agents in MANAGED_AGENT_MANIFEST output.")
    profile: dict[str, dict[str, str]] = {}
    for entry in agents:
        workload = entry["workload"]
        profile[workload] = {
            "name": entry["name"],
            "version": str(entry["version"]),
            "configuration_id": entry["configurationId"],
        }
    return profile


def run_on_vm(rg: str, vm_name: str, script: str, *, parameters_file: Path | None = None) -> str:
    with tempfile.NamedTemporaryFile("w", suffix=".sh", encoding="utf-8", newline="\n", delete=False) as tmp:
        tmp.write(script)
        script_path = Path(tmp.name)
    try:
        args = [
            "vm", "run-command", "invoke",
            "--resource-group", rg,
            "--name", vm_name,
            "--command-id", "RunShellScript",
            "--scripts", f"@{script_path}",
        ]
        if parameters_file is not None:
            args.extend(["--parameters", f"@{parameters_file}"])
        result = az_json(*args)
    finally:
        script_path.unlink(missing_ok=True)
    values = result.get("value") or []
    message = "\n".join(item.get("message", "") for item in values)
    return message


def run_checked_on_vm(
    rg: str,
    vm_name: str,
    script: str,
    *,
    parameters_file: Path | None = None,
) -> str:
    wrapped = "#!/usr/bin/env bash\nset -euo pipefail\n" + script + "\necho '__DEPLOY_DEMO_OK__'\n"
    output = run_on_vm(rg, vm_name, wrapped, parameters_file=parameters_file)
    if "__DEPLOY_DEMO_OK__" not in output:
        fail(f"remote command on VM '{vm_name}' failed:\n{output}", code=1)
    return output


def load_json_file(path: Path) -> dict[str, Any]:
    if not path.is_file():
        return {}
    return json.loads(path.read_text(encoding="utf-8"))


def save_json_file(path: Path, data: dict[str, Any]) -> None:
    path.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")


def resolve_network_inputs(
    args: argparse.Namespace, state_dir: Path
) -> tuple[str | None, str | None, list[str] | None]:
    stage = args.stage
    needs_bootstrap = stage in ("all", "bootstrap") or (stage == "destroy" and args.include_bootstrap)
    needs_application = stage in ("all", "platform", "app")
    if not (needs_bootstrap or needs_application):
        return None, None, None

    bootstrap_vars = load_json_file(state_dir / "bootstrap.tfvars.json")
    app_vars = load_json_file(state_dir / "demo.tfvars.json") if stage != "destroy" else {}
    saved_app = app_vars.get("vnet_address_space")
    if saved_app is not None and (
        not isinstance(saved_app, list) or not saved_app or any(not isinstance(value, str) for value in saved_app)
    ):
        fail("the saved vnet_address_space must contain IPv4 CIDR blocks.")

    def network(value: Any, option: str, required: bool) -> ipaddress.IPv4Network | None:
        if not value:
            if required:
                fail(f"{option} is required when the corresponding network is not already saved.")
            return None
        if not isinstance(value, str):
            fail(f"{option} must be an IPv4 CIDR block.")
        try:
            result = ipaddress.ip_network(value, strict=True)
        except ValueError:
            fail(f"{option} must be a valid IPv4 CIDR network address.")
        if not isinstance(result, ipaddress.IPv4Network):
            fail(f"{option} must be an IPv4 CIDR block.")
        return result

    executor = network(
        args.executor_vnet_cidr or bootstrap_vars.get("executor_vnet_cidr"),
        "--executor-vnet-cidr",
        needs_bootstrap or needs_application,
    )
    subnet = network(
        args.executor_subnet_cidr or bootstrap_vars.get("executor_subnet_cidr"),
        "--executor-subnet-cidr",
        needs_bootstrap,
    )
    app_values = [args.app_vnet_cidr] if args.app_vnet_cidr else saved_app
    if not app_values and needs_application:
        fail("--app-vnet-cidr is required when the application network is not already saved.")
    application: list[ipaddress.IPv4Network] = []
    for value in app_values or []:
        parsed = network(value, "--app-vnet-cidr", True)
        assert parsed is not None
        application.append(parsed)

    if args.executor_vnet_cidr and stage in ("platform", "app"):
        saved_executor = network(bootstrap_vars.get("executor_vnet_cidr"), "--executor-vnet-cidr", False)
        if saved_executor and executor != saved_executor:
            fail("--executor-vnet-cidr must match the saved bootstrap network; run bootstrap to change it.")
    if args.executor_subnet_cidr and stage in ("platform", "app"):
        saved_subnet = network(bootstrap_vars.get("executor_subnet_cidr"), "--executor-subnet-cidr", False)
        if saved_subnet and subnet != saved_subnet:
            fail("--executor-subnet-cidr must match the saved bootstrap subnet; run bootstrap to change it.")
    if args.app_vnet_cidr and stage == "app" and saved_app:
        saved_application = [network(value, "--app-vnet-cidr", True) for value in saved_app]
        if application != saved_application:
            fail("--app-vnet-cidr must match the saved platform network; run platform to change it.")
    if subnet and executor and not subnet.subnet_of(executor):
        fail("--executor-subnet-cidr must be contained in --executor-vnet-cidr.")
    if executor and any(value.overlaps(executor) for value in application):
        fail("--app-vnet-cidr must not overlap --executor-vnet-cidr.")
    return (
        str(executor) if executor else None,
        str(subnet) if subnet else None,
        [str(value) for value in application] if application else None,
    )


def stage_bootstrap(
    *,
    prefix: str,
    location: str,
    azure_ctx: dict[str, str],
    state_dir: Path,
    ssh_key_path: str | None,
    executor_vnet_cidr: str,
    executor_subnet_cidr: str,
) -> dict[str, str]:
    print(f"\n==> [1/6] Bootstrap: creating private tfstate + executor VM (prefix={prefix}, location={location})")
    ssh_pub = ensure_ssh_public_key(state_dir, ssh_key_path)
    bootstrap_vars = state_dir / "bootstrap.tfvars.json"
    save_json_file(
        bootstrap_vars,
        {
            "subscription_id": azure_ctx["subscription_id"],
            "tenant_id": azure_ctx["tenant_id"],
            "prefix": prefix,
            "location": location,
            "operator_id": azure_ctx["operator_id"],
            "ssh_public_key": ssh_pub,
            "executor_vnet_cidr": executor_vnet_cidr,
            "executor_subnet_cidr": executor_subnet_cidr,
        },
    )
    bootstrap_state = state_dir / "bootstrap.tfstate"
    run_cmd(["terraform", "-chdir=infra/bootstrap", "init", "-input=false"], cwd=REPO_ROOT, capture=False)
    run_cmd(
        [
            "terraform", "-chdir=infra/bootstrap", "apply",
            "-auto-approve", "-input=false",
            f"-state={bootstrap_state}",
            f"-var-file={bootstrap_vars}",
        ],
        cwd=REPO_ROOT,
        capture=False,
    )
    raw_outputs = json.loads(
        run_cmd(
            ["terraform", "-chdir=infra/bootstrap", "output", "-json", f"-state={bootstrap_state}"],
            cwd=REPO_ROOT,
        ).stdout
    )
    outputs = {key: value["value"] for key, value in raw_outputs.items()}
    save_json_file(state_dir / "bootstrap-outputs.json", outputs)

    principal_id = outputs["executor_principal_id"]
    names = derived_names(azure_ctx["subscription_id"], prefix)
    application_rg = names["resource_group"]
    run_cmd(
        [
            "az",
            "group",
            "create",
            "--name",
            application_rg,
            "--location",
            location,
            "--subscription",
            azure_ctx["subscription_id"],
            "-o",
            "none",
        ]
    )
    sub_scope = f"/subscriptions/{azure_ctx['subscription_id']}"
    rg_scope = f"{sub_scope}/resourceGroups/{application_rg}"
    tfstate_scope = (
        f"{sub_scope}/resourceGroups/{outputs['bootstrap_resource_group']}"
        f"/providers/Microsoft.Storage/storageAccounts/{outputs['state_account']}"
        "/blobServices/default/containers/tfstate"
    )
    forbidden_role_ids = (
        "8e3af657-a8ff-443c-a75c-2fe8c4bcb635",
        "18d7d88d-d35e-4fb5-a5c0-8f4fdbb8c9b5",
        "b24988ac-6180-42a0-ab88-20f7382dd024",
    )
    role_condition = (
        "((!(ActionMatches{'Microsoft.Authorization/roleAssignments/write'})) OR "
        "(@Request[Microsoft.Authorization/roleAssignments:RoleDefinitionId] "
        f"ForAnyOfAllValues:GuidNotEquals {{{', '.join(forbidden_role_ids)}}}))"
    )
    for role, scope in (
        ("Contributor", rg_scope),
        ("Storage Blob Data Owner", tfstate_scope),
        ("Network Contributor", outputs["executor_vnet_id"]),
        ("Private DNS Zone Contributor", outputs["blob_dns_zone_id"]),
    ):
        run_cmd(
            [
                "az", "role", "assignment", "create",
                "--assignee-object-id", principal_id,
                "--assignee-principal-type", "ServicePrincipal",
                "--role", role,
                "--scope", scope,
                "-o", "none",
            ],
        )
    run_cmd(
        [
            "az",
            "role",
            "assignment",
            "create",
            "--assignee-object-id",
            principal_id,
            "--assignee-principal-type",
            "ServicePrincipal",
            "--role",
            "User Access Administrator",
            "--scope",
            rg_scope,
            "--condition",
            role_condition,
            "--condition-version",
            "2.0",
            "-o",
            "none",
        ]
    )

    print("==> Installing/verifying build & deploy tools on executor VM...")
    run_checked_on_vm(outputs["bootstrap_resource_group"], outputs["executor_vm_name"], VM_SETUP_SCRIPT)
    return outputs


def stage_platform(
    *,
    prefix: str,
    location: str,
    azure_ctx: dict[str, str],
    manifest: dict[str, str],
    bootstrap_outputs: dict[str, str],
    state_dir: Path,
    presenter_cidrs: list[str],
    budget_amount: int,
    github_oidc_subject_prefix: str,
    signing_certificate_subject: str,
    app_vnet_cidrs: list[str],
) -> dict[str, Any]:
    print("\n==> [2/6] Platform: syncing workspace & running Terraform Phase 1 on executor VM")
    names = derived_names(azure_ctx["subscription_id"], prefix)
    subscription_id = shlex.quote(azure_ctx["subscription_id"])
    tenant_id = shlex.quote(azure_ctx["tenant_id"])
    application_rg_id = shlex.quote(
        f"/subscriptions/{azure_ctx['subscription_id']}/resourceGroups/{names['resource_group']}"
    )
    gateway_app = ensure_gateway_entra_app(names)
    save_json_file(state_dir / "gateway-app.json", gateway_app)
    sync_repo_to_vm(bootstrap_outputs["bootstrap_resource_group"], bootstrap_outputs["executor_vm_name"], prefix)
    backend_hcl = build_backend_hcl(
        bootstrap_outputs["bootstrap_resource_group"],
        bootstrap_outputs["state_account"],
        prefix,
    )
    tfvars = build_tfvars(
        prefix=prefix,
        location=location,
        azure_ctx=azure_ctx,
        manifest=manifest,
        bootstrap_outputs=bootstrap_outputs,
        presenter_cidrs=presenter_cidrs,
        budget_amount=budget_amount,
        github_oidc_subject_prefix=github_oidc_subject_prefix,
        signing_certificate_subject=signing_certificate_subject,
        app_vnet_cidrs=app_vnet_cidrs,
        gateway_app_client_id=gateway_app["app_id"],
    )
    save_json_file(state_dir / "demo.tfvars.json", tfvars)
    (state_dir / "backend.hcl").write_text(backend_hcl, encoding="utf-8")

    backend_b64 = base64.b64encode(backend_hcl.encode("utf-8")).decode("ascii")
    tfvars_b64 = base64.b64encode(json.dumps(tfvars, indent=2).encode("utf-8")).decode("ascii")

    kv_name = names["key_vault"]
    deleted_kv = run_cmd(
        ["az", "keyvault", "show-deleted", "--name", kv_name, "--query", "name", "-o", "tsv"],
        check=False,
    )
    if deleted_kv.returncode == 0 and deleted_kv.stdout.strip() == kv_name:
        print(f"    Recovering soft-deleted Key Vault '{kv_name}' (purge protection enabled)...")
        run_cmd(["az", "keyvault", "recover", "--name", kv_name, "-o", "none"])
        run_cmd(
            ["az", "keyvault", "update", "--name", kv_name, "--public-network-access", "Disabled", "-o", "none"]
        )

    kv_id = shlex.quote(
        f"/subscriptions/{azure_ctx['subscription_id']}/resourceGroups/{names['resource_group']}"
        f"/providers/Microsoft.KeyVault/vaults/{kv_name}"
    )
    rg_name_q = shlex.quote(names["resource_group"])
    kv_name_q = shlex.quote(kv_name)
    executor_principal_q = shlex.quote(bootstrap_outputs["executor_principal_id"])

    script = f"""
WORK=/var/lib/airlinedemo/{prefix}
cd "$WORK/repo"

echo '{backend_b64}' | base64 -d > "$WORK/backend.hcl"
echo '{tfvars_b64}' | base64 -d > "$WORK/demo.tfvars.json"

az login --identity --allow-no-subscriptions >/dev/null
az account set --subscription {subscription_id}
export ARM_USE_AZUREAD=true
export ARM_USE_MSI=true
export ARM_SUBSCRIPTION_ID={subscription_id}
export ARM_TENANT_ID={tenant_id}

terraform -chdir=infra/terraform init -reconfigure -input=false -backend-config="$WORK/backend.hcl"
if ! terraform -chdir=infra/terraform state show azurerm_resource_group.demo >/dev/null 2>&1; then
  terraform -chdir=infra/terraform import -input=false -var-file="$WORK/demo.tfvars.json" \
    azurerm_resource_group.demo {application_rg_id}
fi
if ! terraform -chdir=infra/terraform state show azurerm_key_vault.kv >/dev/null 2>&1; then
  if az keyvault show -g {rg_name_q} -n {kv_name_q} --query id -o tsv >/dev/null 2>&1; then
    terraform -chdir=infra/terraform import -input=false -var-file="$WORK/demo.tfvars.json" \
      azurerm_key_vault.kv {kv_id}
  fi
fi
if ! terraform -chdir=infra/terraform state show azurerm_role_assignment.terraform_contributor >/dev/null 2>&1; then
  CONTRIB_ID=$(az role assignment list --assignee {executor_principal_q} --role Contributor --scope {application_rg_id} --query "[0].id" -o tsv 2>/dev/null || true)
  if [ -n "$CONTRIB_ID" ]; then
    terraform -chdir=infra/terraform import -input=false -var-file="$WORK/demo.tfvars.json" \
      azurerm_role_assignment.terraform_contributor "$CONTRIB_ID"
  fi
fi
terraform -chdir=infra/terraform apply -auto-approve -input=false -var-file="$WORK/demo.tfvars.json"
terraform -chdir=infra/terraform output -json > "$WORK/tf-outputs.json"
echo "TF_OUTPUTS_JSON:$(jq -c '{{foundry_agent_setup: .foundry_agent_setup, gateway_audience: .gateway_audience, model_endpoint: .model_endpoint}}' "$WORK/tf-outputs.json")"
"""
    output = run_checked_on_vm(
        bootstrap_outputs["bootstrap_resource_group"],
        bootstrap_outputs["executor_vm_name"],
        script,
    )
    tf_outputs = extract_json_marker(output, "TF_OUTPUTS_JSON:")
    save_json_file(state_dir / "terraform-outputs.json", tf_outputs)
    app_principal_id = az_tsv("identity", "show", "-g", names["resource_group"], "-n", "id-airline-app", "--query", "principalId")
    assign_gateway_invoke_role(gateway_app, app_principal_id)

    setup = (tf_outputs.get("foundry_agent_setup") or {}).get("value") or {}
    project_principal_id = setup.get("project_principal_id") if isinstance(setup, dict) else None
    platform_cfg = load_demo_platform()
    connected_models = bool(
        (isinstance(setup, dict) and setup.get("foundry_connected_models_enabled"))
        or platform_cfg.get("foundry_connected_models_enabled")
    )
    if project_principal_id and connected_models:
        assign_gateway_invoke_role(gateway_app, project_principal_id)
    return tf_outputs


def stage_prepare_app(
    *,
    prefix: str,
    azure_ctx: dict[str, str],
    bootstrap_outputs: dict[str, str],
    tf_outputs: dict[str, Any],
    state_dir: Path,
    passcode: str | None,
) -> dict[str, str]:
    print("\n==> [3/6] Prepare App: building/pushing image to private ACR, setting Key Vault passcode, migrating SQL")
    names = derived_names(azure_ctx["subscription_id"], prefix)
    generated_passcode = False
    if not passcode:
        passcode = secrets.token_urlsafe(18)
        generated_passcode = True

    rg = names["resource_group"]
    acr = names["acr_name"]
    kv = names["key_vault"]
    sql_server = names["sql_server"]
    sql_db = names["sql_database"]
    image_tag = f"demo-{detect_git_short_sha()}"
    subscription_id = shlex.quote(azure_ctx["subscription_id"])

    script = f"""
WORK=/var/lib/airlinedemo/{prefix}
cd "$WORK/repo"
az login --identity --allow-no-subscriptions >/dev/null
az account set --subscription {subscription_id}

# 1. Build and push container image to private ACR
az acr login --name "{acr}"
IMAGE_TAG="{image_tag}"
IMAGE_REF="{acr}.azurecr.io/airline-api:$IMAGE_TAG"
sudo docker build -t "$IMAGE_REF" .
sudo docker push "$IMAGE_REF"
DIGEST=$(az acr repository show --name "{acr}" --image "airline-api:$IMAGE_TAG" --query digest -o tsv)

# 2. Ensure demo passcode secret exists in private Key Vault
EXISTING_URI=$(az keyvault secret show --vault-name "{kv}" --name demo-passcode --query id -o tsv 2>/dev/null || true)
if [ -n "$EXISTING_URI" ] && [ "{str(not generated_passcode).lower()}" = "false" ]; then
  PASSCODE_URI="$EXISTING_URI"
else
  PASSCODE_FILE=$(mktemp)
  trap 'rm -f "$PASSCODE_FILE" "$WORK/sql-config.json"' EXIT
  chmod 600 "$PASSCODE_FILE"
  printf '%s' "$1" > "$PASSCODE_FILE"
  PASSCODE_URI=$(az keyvault secret set --vault-name "{kv}" --name demo-passcode --file "$PASSCODE_FILE" --query id -o tsv)
fi

# 3. Ensure executor VM is SQL Entra admin, then run SQL contained-user creation & EF Core migrations
az sql server ad-admin create -g "{rg}" -s "{sql_server}" --display-name "{bootstrap_outputs['executor_vm_name']}" --object-id "{bootstrap_outputs['executor_principal_id']}" -o none
APP_CLIENT_ID=$(az identity show -g "{rg}" -n "id-airline-app" --query clientId -o tsv)
MIG_CLIENT_ID=$(az identity show -g "{rg}" -n "id-airline-migration" --query clientId -o tsv)

jq -n \
  --slurpfile tf "$WORK/tf-outputs.json" \
  --arg server "{sql_server}.database.windows.net" \
  --arg database "{sql_db}" \
  --arg appClientId "$APP_CLIENT_ID" \
  --arg migrationClientId "$MIG_CLIENT_ID" \
  '{{server: $server, database: $database, appClientId: $appClientId, migrationClientId: $migrationClientId, appGrants: $tf[0].app_sql_grant_statements.value, migrationGrants: $tf[0].migration_sql_grant_statements.value}}' \
  > "$WORK/sql-config.json"

dotnet run --project backend/AirlineDemo.Deployment -- "$WORK/sql-config.json"
rm -f "$WORK/sql-config.json"

echo "PREPARE_APP_JSON:$(jq -nc --arg digest "$DIGEST" --arg passcodeUri "$PASSCODE_URI" '{{image_digest: $digest, demo_passcode_secret_uri: $passcodeUri}}')"
"""
    # Temporarily attach migration identity to executor VM for EF Core MigrateAsync
    mig_id = az_tsv("identity", "show", "-g", rg, "-n", "id-airline-migration", "--query", "id")
    run_cmd(["az", "vm", "identity", "assign", "-g", bootstrap_outputs["bootstrap_resource_group"],
             "-n", bootstrap_outputs["executor_vm_name"], "--identities", mig_id, "-o", "none"])
    try:
        with tempfile.NamedTemporaryFile("w", encoding="utf-8", delete=False) as secret:
            secret.write(passcode)
            passcode_path = Path(secret.name)
        os.chmod(passcode_path, 0o600)
        try:
            output = run_checked_on_vm(
                bootstrap_outputs["bootstrap_resource_group"],
                bootstrap_outputs["executor_vm_name"],
                script,
                parameters_file=passcode_path,
            )
        finally:
            passcode_path.unlink(missing_ok=True)
    finally:
        run_cmd(["az", "vm", "identity", "remove", "-g", bootstrap_outputs["bootstrap_resource_group"],
                 "-n", bootstrap_outputs["executor_vm_name"], "--identities", mig_id, "-o", "none"], check=False)

    prepared = extract_json_marker(output, "PREPARE_APP_JSON:")
    if not DIGEST_RE.fullmatch(prepared["image_digest"]):
        fail(f"invalid image digest returned: {prepared['image_digest']!r}")
    save_json_file(state_dir / "prepared-app.json", prepared)
    if generated_passcode:
        print(f"    A generated demo passcode was stored in Key Vault '{kv}' without printing the value.")
    return prepared


def stage_agents(
    *,
    prefix: str,
    azure_ctx: dict[str, str],
    bootstrap_outputs: dict[str, str],
    tf_outputs: dict[str, Any],
    state_dir: Path,
) -> dict[str, dict[str, str]]:
    print("\n==> [4/6] Agents: publishing the 5 Foundry managed specialists")
    setup = tf_outputs["foundry_agent_setup"]["value"]
    if not setup:
        fail("foundry_agent_setup output is empty; ensure foundry_enabled = true.")
    publisher_id = setup["publisher_identity_resource_id"]
    publisher_client_id = az_tsv("identity", "show", "--ids", publisher_id, "--query", "clientId")

    agent_config = {
        "projectEndpoint": setup["project_endpoint"],
        "projectName": setup["project_name"],
        "publisherClientId": publisher_client_id,
        "runtimeApplicationIdentity": setup["runtime_application_identity"],
        "modelDeployment": setup["runtime_deployment"],
        "modelName": setup["runtime_model_name"],
        "modelVersion": setup["runtime_model_version"],
        "filterPolicy": setup["filter_policy"],
        "manifestPath": f"/var/lib/airlinedemo/{prefix}/managed-agent-release.json",
        "stateDirectory": f"/var/lib/airlinedemo/{prefix}/agent-publisher-state",
    }
    config_b64 = base64.b64encode(json.dumps(agent_config).encode("utf-8")).decode("ascii")

    script = f"""
WORK=/var/lib/airlinedemo/{prefix}
cd "$WORK/repo"
echo '{config_b64}' | base64 -d > "$WORK/agent-setup-config.json"
dotnet build backend/AirlineDemo.Deployment --nologo -v q >/dev/null
if [ -f "$WORK/managed-agent-release.json" ]; then
  EXPECTED_SIG=$(dotnet run --no-build --project backend/AirlineDemo.Deployment -- managed-agents plan "$WORK/agent-setup-config.json" | sed -n 's/^MANAGED_AGENT_PREVIEW://p' | jq -c '[.agents[] | {{name, configurationId}}] | sort_by(.name)')
  EXISTING_SIG=$(jq -c '[.agents[] | {{name, configurationId}}] | sort_by(.name)' "$WORK/managed-agent-release.json" 2>/dev/null || echo '[]')
  if [ "$EXPECTED_SIG" != "$EXISTING_SIG" ]; then
    mv "$WORK/managed-agent-release.json" "$WORK/managed-agent-release.prev.json"
  fi
fi
dotnet run --no-build --project backend/AirlineDemo.Deployment -- managed-agents publish "$WORK/agent-setup-config.json" >/dev/null
rm -f "$WORK/agent-setup-config.json"
echo "MANAGED_AGENT_MANIFEST:$(jq -c '{{agents: [.agents[] | {{workload, name, version, configurationId}}]}}' "$WORK/managed-agent-release.json")"
"""
    run_cmd(["az", "vm", "identity", "assign", "-g", bootstrap_outputs["bootstrap_resource_group"],
             "-n", bootstrap_outputs["executor_vm_name"], "--identities", publisher_id, "-o", "none"])
    try:
        output = run_checked_on_vm(
            bootstrap_outputs["bootstrap_resource_group"],
            bootstrap_outputs["executor_vm_name"],
            script,
        )
    finally:
        run_cmd(["az", "vm", "identity", "remove", "-g", bootstrap_outputs["bootstrap_resource_group"],
                 "-n", bootstrap_outputs["executor_vm_name"], "--identities", publisher_id, "-o", "none"], check=False)

    manifest_json = extract_json_marker(output, "MANAGED_AGENT_MANIFEST:")
    profile = parse_agent_manifest_to_profile(manifest_json)
    save_json_file(state_dir / "foundry-runtime-profile.json", profile)
    return profile


def stage_assurance(
    *,
    prefix: str,
    azure_ctx: dict[str, str],
    bootstrap_outputs: dict[str, str],
    tf_outputs: dict[str, Any],
    prepared: dict[str, str],
    state_dir: Path,
    skip_red_team: bool = False,
) -> dict[str, Any]:
    print("\n==> [5/6] Assurance: running live 12-row Foundry evaluations, red teaming, and receipt upload")
    setup = (tf_outputs.get("foundry_agent_setup") or {}).get("value")
    if not setup:
        fail("foundry_agent_setup output is empty; ensure foundry_enabled = true.")

    names = derived_names(azure_ctx["subscription_id"], prefix)
    evaluator_id = setup["evaluator_identity_resource_id"]
    runtime_id = setup["runtime_identity_resource_id"]
    evaluator_client_id = az_tsv("identity", "show", "--ids", evaluator_id, "--query", "clientId")
    app_client_id = az_tsv("identity", "show", "--ids", runtime_id, "--query", "clientId")
    source_revision = detect_git_full_sha()
    subscription_id = shlex.quote(azure_ctx["subscription_id"])

    assurance_container_uri = (
        setup.get("assurance_container_uri")
        or f"https://{names['storage_account']}.blob.core.windows.net/assurance"
    )
    gateway_endpoint = setup.get("gateway_endpoint") or (tf_outputs.get("model_endpoint") or {}).get("value", "")
    gateway_audience = setup.get("gateway_audience") or (tf_outputs.get("gateway_audience") or {}).get("value", "")

    assurance_config = {
        "projectEndpoint": setup["project_endpoint"],
        "projectName": setup["project_name"],
        "accountResourceId": setup["account_resource_id"],
        "projectResourceId": setup["project_resource_id"],
        "appInsightsResourceId": setup.get("app_insights_resource_id", ""),
        "assuranceContainerUri": assurance_container_uri,
        "gatewayEndpoint": gateway_endpoint,
        "gatewayAudience": gateway_audience,
        "agentManifestPath": f"/var/lib/airlinedemo/{prefix}/managed-agent-release.json",
        "fixtureDir": f"/var/lib/airlinedemo/{prefix}/repo/backend/AirlineDemo.Api.Tests/Fixtures/FoundryEvaluation/v5",
        "repoRoot": f"/var/lib/airlinedemo/{prefix}/repo",
        "sourceRevision": source_revision,
        "imageDigest": prepared["image_digest"],
        "filterPolicy": setup["filter_policy"],
        "producerPrincipalId": bootstrap_outputs["executor_principal_id"],
        "judgeDeployment": setup["judge_deployment"],
        "evaluatorClientId": evaluator_client_id,
        "appClientId": app_client_id,
        "outputPath": f"/var/lib/airlinedemo/{prefix}/assurance-release.json",
    }
    config_b64 = base64.b64encode(json.dumps(assurance_config).encode("utf-8")).decode("ascii")
    runner_b64 = base64.b64encode(
        (REPO_ROOT / "scripts" / "run-foundry-assurance.py").read_bytes()
    ).decode("ascii")
    extra_flags = " --skip-red-team" if skip_red_team else ""

    script = f"""
WORK=/var/lib/airlinedemo/{prefix}
cd "$WORK/repo"
mkdir -p scripts
echo '{runner_b64}' | base64 -d > scripts/run-foundry-assurance.py
az login --identity --allow-no-subscriptions >/dev/null
az account set --subscription {subscription_id}
echo '{config_b64}' | base64 -d > "$WORK/assurance-config.json"
trap 'rm -f "$WORK/assurance-config.json"' EXIT
python3 scripts/run-foundry-assurance.py --config "$WORK/assurance-config.json"{extra_flags}
echo "ASSURANCE_RELEASE_JSON:$(jq -c . "$WORK/assurance-release.json")"
"""
    run_cmd([
        "az", "vm", "identity", "assign",
        "-g", bootstrap_outputs["bootstrap_resource_group"],
        "-n", bootstrap_outputs["executor_vm_name"],
        "--identities", evaluator_id, runtime_id,
        "-o", "none",
    ])
    try:
        output = run_checked_on_vm(
            bootstrap_outputs["bootstrap_resource_group"],
            bootstrap_outputs["executor_vm_name"],
            script,
        )
    finally:
        run_cmd(
            [
                "az", "vm", "identity", "remove",
                "-g", bootstrap_outputs["bootstrap_resource_group"],
                "-n", bootstrap_outputs["executor_vm_name"],
                "--identities", evaluator_id, runtime_id,
                "-o", "none",
            ],
            check=False,
        )

    assurance_release = extract_json_marker(output, "ASSURANCE_RELEASE_JSON:")
    save_json_file(state_dir / "assurance-release.json", assurance_release)
    return assurance_release


def stage_app(
    *,
    prefix: str,
    location: str,
    azure_ctx: dict[str, str],
    manifest: dict[str, str],
    bootstrap_outputs: dict[str, str],
    prepared: dict[str, str],
    foundry_profile: dict[str, dict[str, str]],
    state_dir: Path,
    presenter_cidrs: list[str],
    budget_amount: int,
    github_oidc_subject_prefix: str,
    signing_certificate_subject: str,
    app_vnet_cidrs: list[str],
) -> str:
    print("\n==> [6/6] App: activating Container App with live Foundry agents and running smoke test")
    names = derived_names(azure_ctx["subscription_id"], prefix)
    gateway_app = load_json_file(state_dir / "gateway-app.json")
    assurance_data = load_json_file(state_dir / "assurance-release.json")
    assurance_release_config: dict[str, Any] | None = None
    if isinstance(assurance_data.get("assurance_release_config"), dict):
        assurance_release_config = assurance_data["assurance_release_config"]
    elif "source_revision" in assurance_data:
        assurance_release_config = assurance_data

    tfvars = build_tfvars(
        prefix=prefix,
        location=location,
        azure_ctx=azure_ctx,
        manifest=manifest,
        bootstrap_outputs=bootstrap_outputs,
        presenter_cidrs=presenter_cidrs,
        budget_amount=budget_amount,
        github_oidc_subject_prefix=github_oidc_subject_prefix,
        signing_certificate_subject=signing_certificate_subject,
        app_vnet_cidrs=app_vnet_cidrs,
        gateway_app_client_id=gateway_app.get("app_id"),
        image_digest=prepared["image_digest"],
        passcode_secret_uri=prepared["demo_passcode_secret_uri"],
        foundry_runtime_profile=foundry_profile,
        assurance_release_config=assurance_release_config,
    )
    save_json_file(state_dir / "demo.tfvars.json", tfvars)
    tfvars_b64 = base64.b64encode(json.dumps(tfvars, indent=2).encode("utf-8")).decode("ascii")

    rg = names["resource_group"]
    ca = names["container_app"]
    acr = names["acr_name"]
    image_ref = f"{acr}.azurecr.io/airline-api@{prepared['image_digest']}"
    subscription_id = shlex.quote(azure_ctx["subscription_id"])
    tenant_id = shlex.quote(azure_ctx["tenant_id"])

    script = f"""
WORK=/var/lib/airlinedemo/{prefix}
cd "$WORK/repo"
echo '{tfvars_b64}' | base64 -d > "$WORK/demo.tfvars.json"

az login --identity --allow-no-subscriptions >/dev/null
az account set --subscription {subscription_id}
export ARM_USE_AZUREAD=true
export ARM_USE_MSI=true
export ARM_SUBSCRIPTION_ID={subscription_id}
export ARM_TENANT_ID={tenant_id}

terraform -chdir=infra/terraform apply -auto-approve -input=false -var-file="$WORK/demo.tfvars.json"
az containerapp update --name "{ca}" --resource-group "{rg}" --image "{image_ref}" -o none
FQDN=$(az containerapp show --name "{ca}" --resource-group "{rg}" --query properties.configuration.ingress.fqdn -o tsv)
echo "APP_URL:https://$FQDN"
"""
    output = run_checked_on_vm(
        bootstrap_outputs["bootstrap_resource_group"],
        bootstrap_outputs["executor_vm_name"],
        script,
    )
    app_url = extract_line_marker(output, "APP_URL:")
    print(f"    Live demo URL: {app_url}")

    try:
        with urllib.request.urlopen(f"{app_url}/api/health", timeout=20) as resp:
            print(f"    Health check HTTP {resp.status}: {resp.read().decode('utf-8', errors='replace').strip()}")
    except Exception as exc:
        print(f"    Warning: local health check to {app_url}/api/health failed ({exc}). "
              "Check that your current IP is in --presenter-cidrs / --allow-my-ip.")
    return app_url


def _cleanup_foundry_for_destroy(*, prefix: str, azure_ctx: dict[str, str], location: str) -> None:
    """Remove ARM-template-created Foundry capability hosts, project, and account so snet-foundry-agent can be deleted."""
    names = derived_names(azure_ctx["subscription_id"], prefix)
    rg = names["resource_group"]
    account = f"ai-{prefix}-{names['suffix']}"
    sub = azure_ctx["subscription_id"]
    base = (
        f"https://management.azure.com/subscriptions/{sub}/resourceGroups/{rg}"
        f"/providers/Microsoft.CognitiveServices/accounts/{account}"
    )
    exists = run_cmd(
        ["az", "cognitiveservices", "account", "show", "-g", rg, "-n", account, "--query", "name", "-o", "tsv"],
        check=False,
    )
    if exists.returncode != 0 or not exists.stdout.strip():
        return
    print(f"    Removing Foundry capability hosts, project, and account '{account}' to release snet-foundry-agent...")
    proj_hosts = az_json("rest", "--method", "get", "--url", f"{base}/projects/airline-demo/capabilityHosts?api-version=2025-06-01") or {}
    for item in (proj_hosts.get("value") or []) if isinstance(proj_hosts, dict) else []:
        name = item.get("name")
        if name:
            run_cmd(["az", "rest", "--method", "delete", "--url", f"{base}/projects/airline-demo/capabilityHosts/{name}?api-version=2025-06-01"], check=False)
    acct_hosts = az_json("rest", "--method", "get", "--url", f"{base}/capabilityHosts?api-version=2025-06-01") or {}
    for item in (acct_hosts.get("value") or []) if isinstance(acct_hosts, dict) else []:
        name = item.get("name")
        if name:
            run_cmd(["az", "rest", "--method", "delete", "--url", f"{base}/capabilityHosts/{name}?api-version=2025-06-01"], check=False)
    for _ in range(40):
        rem = az_json("rest", "--method", "get", "--url", f"{base}/capabilityHosts?api-version=2025-06-01") or {}
        if not (isinstance(rem, dict) and rem.get("value")):
            break
        time.sleep(10)
    run_cmd(["az", "rest", "--method", "delete", "--url", f"{base}/projects/airline-demo?api-version=2025-06-01"], check=False)
    for _ in range(30):
        rem = az_json("rest", "--method", "get", "--url", f"{base}/projects?api-version=2025-06-01") or {}
        if not (isinstance(rem, dict) and rem.get("value")):
            break
        time.sleep(10)
    run_cmd(["az", "cognitiveservices", "account", "delete", "-g", rg, "-n", account, "-o", "none"], check=False)
    if location:
        run_cmd(["az", "cognitiveservices", "account", "purge", "-g", rg, "-n", account, "-l", location, "-o", "none"], check=False)


def stage_destroy(
    *,
    prefix: str,
    azure_ctx: dict[str, str],
    bootstrap_outputs: dict[str, str],
    state_dir: Path,
    include_bootstrap: bool,
    location: str = "",
) -> None:
    print(f"\n==> Destroying demo deployment (prefix={prefix})")
    subscription_id = shlex.quote(azure_ctx["subscription_id"])
    tenant_id = shlex.quote(azure_ctx["tenant_id"])
    _cleanup_foundry_for_destroy(prefix=prefix, azure_ctx=azure_ctx, location=location)
    if bootstrap_outputs:
        run_cmd(
            [
                "az", "vm", "start",
                "-g", bootstrap_outputs["bootstrap_resource_group"],
                "-n", bootstrap_outputs["executor_vm_name"],
                "-o", "none",
            ],
            check=False,
        )
        script = f"""
WORK=/var/lib/airlinedemo/{prefix}
cd "$WORK/repo"
az login --identity --allow-no-subscriptions >/dev/null
az account set --subscription {subscription_id}
export ARM_USE_AZUREAD=true
export ARM_USE_MSI=true
export ARM_SUBSCRIPTION_ID={subscription_id}
export ARM_TENANT_ID={tenant_id}

override=infra/terraform/zz_teardown_override.tf
trap 'rm -f "$override"' EXIT
cat > "$override" <<'EOF'
resource "azurerm_cosmosdb_account" "foundry" {{
  lifecycle {{
    prevent_destroy = false
  }}
}}
resource "azurerm_storage_account" "foundry" {{
  lifecycle {{
    prevent_destroy = false
  }}
}}
resource "azurerm_search_service" "foundry" {{
  lifecycle {{
    prevent_destroy = false
  }}
}}
resource "azurerm_resource_group_template_deployment" "foundry" {{
  lifecycle {{
    prevent_destroy = false
  }}
}}
resource "azurerm_cognitive_deployment" "foundry" {{
  lifecycle {{
    prevent_destroy = false
  }}
}}
EOF
terraform -chdir=infra/terraform init -reconfigure -input=false -backend-config="$WORK/backend.hcl"
terraform -chdir=infra/terraform destroy -auto-approve -input=false -var-file="$WORK/demo.tfvars.json"
"""
        run_checked_on_vm(
            bootstrap_outputs["bootstrap_resource_group"],
            bootstrap_outputs["executor_vm_name"],
            script,
        )

    if include_bootstrap:
        bootstrap_vars = state_dir / "bootstrap.tfvars.json"
        bootstrap_state = state_dir / "bootstrap.tfstate"
        override = REPO_ROOT / "infra" / "bootstrap" / "zz_teardown_override.tf"
        override.write_text(
            'resource "azapi_resource" "state" {\n'
            '  lifecycle {\n'
            '    prevent_destroy = false\n'
            '  }\n'
            '}\n'
            'resource "azapi_resource" "container" {\n'
            '  lifecycle {\n'
            '    prevent_destroy = false\n'
            '  }\n'
            '}\n',
            encoding="utf-8",
        )
        try:
            run_cmd(
                [
                    "terraform", "-chdir=infra/bootstrap", "destroy",
                    "-auto-approve", "-input=false",
                    f"-state={bootstrap_state}",
                    f"-var-file={bootstrap_vars}",
                ],
                cwd=REPO_ROOT,
                capture=False,
            )
        finally:
            override.unlink(missing_ok=True)


def extract_line_marker(output: str, marker: str) -> str:
    matches = [line.split(marker, 1)[1].strip() for line in output.splitlines() if marker in line]
    if not matches:
        fail(f"expected marker '{marker}' in remote output:\n{output}", code=1)
    return matches[-1]


def extract_json_marker(output: str, marker: str) -> dict[str, Any]:
    raw = extract_line_marker(output, marker)
    return json.loads(raw)


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Simplified fresh Azure demo deployment.")
    parser.add_argument("--prefix", default="demo1", help="3-10 lowercase letters/digits (default: demo1)")
    parser.add_argument("--location", default="", help="Azure region (defaults to config/model-manifest.json region)")
    parser.add_argument(
        "--stage",
        default="all",
        choices=("all", *ALL_STAGES, "destroy"),
        help="Stage to run (default: all)",
    )
    parser.add_argument("--allow-my-ip", action="store_true", help="Add current public IP (/32) to presenter allowlist")
    parser.add_argument("--presenter-cidrs", default="", help="Comma-separated CIDR allowlist for Container App ingress")
    parser.add_argument(
        "--passcode-stdin",
        action="store_true",
        help="Read the demo passcode from standard input instead of AIRLINEDEMO_PASSCODE",
    )
    parser.add_argument("--budget-amount", type=int, default=250, help="Monthly budget alert amount (default: 250)")
    parser.add_argument("--ssh-key", default="", help="Path to SSH public key for executor VM")
    parser.add_argument("--executor-vnet-cidr", default="", help="Operator-approved executor VNet IPv4 CIDR")
    parser.add_argument("--executor-subnet-cidr", default="", help="Operator-approved subnet within the executor VNet")
    parser.add_argument("--app-vnet-cidr", default="", help="Operator-approved application VNet IPv4 CIDR")
    parser.add_argument("--repo-url", default="", help="Git repository HTTPS URL for the executor VM to clone")
    parser.add_argument("--git-ref", default="", help="Git branch/tag/SHA to deploy (default: local HEAD)")
    parser.add_argument(
        "--github-oidc-subject-prefix",
        default=os.environ.get("AIRLINEDEMO_GITHUB_OIDC_SUBJECT_PREFIX", ""),
        help="Immutable GitHub repository subject prefix for workflow federation",
    )
    parser.add_argument(
        "--signing-certificate-subject",
        default=os.environ.get("AIRLINEDEMO_SIGNING_CERT_SUBJECT", ""),
        help="Operator-supplied X.509 signing-certificate distinguished name",
    )
    parser.add_argument("--include-bootstrap", action="store_true", help="With --stage destroy, also destroy tfstate + VM")
    parser.add_argument("--skip-red-team", action="store_true", help="Skip Foundry Cloud AI Red Teaming during assurance stage")
    parser.add_argument(
        "--operator-vnet-id",
        default="",
        help="Optional VNet resource ID (for example a dev VM's VNet) to peer and link to the private DNS zones "
        "after the platform stage; destroy removes the peering and links first",
    )
    parser.add_argument("--dry-run", action="store_true", help="Print resolved configuration and exit without Azure calls")
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    prefix = validate_prefix(args.prefix)
    if args.stage in ("all", "platform", "app") and not GITHUB_SUBJECT_RE.fullmatch(args.github_oidc_subject_prefix):
        fail("--github-oidc-subject-prefix must include the GitHub owner and repository names and immutable numeric IDs.")
    if args.stage in ("all", "platform", "app") and not args.signing_certificate_subject.strip():
        fail("--signing-certificate-subject is required.")
    if args.git_ref:
        validate_git_ref(args.git_ref)
    if args.operator_vnet_id:
        parse_vnet_id(args.operator_vnet_id)
    manifest = load_model_manifest()
    location = args.location or manifest["region"]
    if location != manifest["region"]:
        fail(f"--location ({location}) must match approved model manifest region ({manifest['region']}).")

    state_dir = state_dir_for(prefix)
    executor_vnet_cidr, executor_subnet_cidr, app_vnet_cidrs = resolve_network_inputs(args, state_dir)
    if args.stage == "destroy" and args.include_bootstrap and not load_json_file(state_dir / "bootstrap.tfvars.json"):
        fail("bootstrap variable file not found; restore bootstrap.tfvars.json before destroying bootstrap.")

    presenter_cidrs = [c.strip() for c in args.presenter_cidrs.split(",") if c.strip()]
    if args.allow_my_ip:
        presenter_cidrs.append(detect_public_ip_cidr())
    presenter_cidrs = list(dict.fromkeys(presenter_cidrs))

    if args.dry_run:
        print(json.dumps({
            "prefix": prefix,
            "location": location,
            "stage": args.stage,
            "model": manifest,
            "presenter_cidrs": presenter_cidrs,
            "state_dir": str(state_dir),
        }, indent=2))
        return 0

    if args.stage in ("platform", "app") and (args.executor_vnet_cidr or args.executor_subnet_cidr):
        bootstrap_vars_path = state_dir / "bootstrap.tfvars.json"
        bootstrap_vars = load_json_file(bootstrap_vars_path)
        if bootstrap_vars:
            if not bootstrap_vars.get("executor_vnet_cidr"):
                bootstrap_vars["executor_vnet_cidr"] = executor_vnet_cidr
            if executor_subnet_cidr and not bootstrap_vars.get("executor_subnet_cidr"):
                bootstrap_vars["executor_subnet_cidr"] = executor_subnet_cidr
            save_json_file(bootstrap_vars_path, bootstrap_vars)

    for tool in ("az", "terraform", "git"):
        if not shutil.which(tool):
            fail(f"required tool '{tool}' is not on PATH.")

    azure_ctx = discover_azure_context()

    if args.stage == "destroy":
        if args.include_bootstrap:
            bootstrap_vars_path = state_dir / "bootstrap.tfvars.json"
            bootstrap_vars = load_json_file(bootstrap_vars_path)
            bootstrap_vars["executor_vnet_cidr"] = executor_vnet_cidr
            bootstrap_vars["executor_subnet_cidr"] = executor_subnet_cidr
            save_json_file(bootstrap_vars_path, bootstrap_vars)
        bootstrap_outputs = load_json_file(state_dir / "bootstrap-outputs.json")
        operator_vnet_id = (
            args.operator_vnet_id or load_json_file(state_dir / "operator-vnet.json").get("operator_vnet_id", "")
        )
        if operator_vnet_id:
            disconnect_operator_vnet(prefix=prefix, azure_ctx=azure_ctx, operator_vnet_id=operator_vnet_id)
        stage_destroy(
            prefix=prefix,
            azure_ctx=azure_ctx,
            bootstrap_outputs=bootstrap_outputs,
            state_dir=state_dir,
            include_bootstrap=args.include_bootstrap,
            location=location,
        )
        return 0

    stages = ALL_STAGES if args.stage == "all" else (args.stage,)
    bootstrap_outputs = load_json_file(state_dir / "bootstrap-outputs.json")
    tf_outputs = load_json_file(state_dir / "terraform-outputs.json")
    prepared = load_json_file(state_dir / "prepared-app.json")
    foundry_profile = load_json_file(state_dir / "foundry-runtime-profile.json")

    if "bootstrap" in stages:
        assert executor_vnet_cidr is not None and executor_subnet_cidr is not None
        bootstrap_outputs = stage_bootstrap(
            prefix=prefix,
            location=location,
            azure_ctx=azure_ctx,
            state_dir=state_dir,
            ssh_key_path=args.ssh_key or None,
            executor_vnet_cidr=executor_vnet_cidr,
            executor_subnet_cidr=executor_subnet_cidr,
        )
    if "platform" in stages:
        assert app_vnet_cidrs is not None
        if not bootstrap_outputs:
            fail("bootstrap outputs not found; run --stage bootstrap first.")
        tf_outputs = stage_platform(
            prefix=prefix,
            location=location,
            azure_ctx=azure_ctx,
            manifest=manifest,
            bootstrap_outputs=bootstrap_outputs,
            state_dir=state_dir,
            presenter_cidrs=presenter_cidrs,
            budget_amount=args.budget_amount,
            github_oidc_subject_prefix=args.github_oidc_subject_prefix,
            signing_certificate_subject=args.signing_certificate_subject,
            app_vnet_cidrs=app_vnet_cidrs,
        )
        if args.operator_vnet_id:
            connect_operator_vnet(
                prefix=prefix, azure_ctx=azure_ctx, operator_vnet_id=args.operator_vnet_id, state_dir=state_dir
            )
    if "prepare-app" in stages:
        if not bootstrap_outputs or not tf_outputs:
            fail("bootstrap/platform outputs not found; run earlier stages first.")
        prepared = stage_prepare_app(
            prefix=prefix,
            azure_ctx=azure_ctx,
            bootstrap_outputs=bootstrap_outputs,
            tf_outputs=tf_outputs,
            state_dir=state_dir,
            passcode=(
                (sys.stdin.read().rstrip("\r\n") if args.passcode_stdin else os.environ.get("AIRLINEDEMO_PASSCODE"))
                or None
            ),
        )
    if "agents" in stages:
        if not bootstrap_outputs or not tf_outputs:
            fail("bootstrap/platform outputs not found; run earlier stages first.")
        foundry_profile = stage_agents(
            prefix=prefix,
            azure_ctx=azure_ctx,
            bootstrap_outputs=bootstrap_outputs,
            tf_outputs=tf_outputs,
            state_dir=state_dir,
        )
    if "assurance" in stages:
        if not bootstrap_outputs or not tf_outputs or not prepared:
            fail("missing earlier stage outputs; run bootstrap, platform, prepare-app, and agents first.")
        stage_assurance(
            prefix=prefix,
            azure_ctx=azure_ctx,
            bootstrap_outputs=bootstrap_outputs,
            tf_outputs=tf_outputs,
            prepared=prepared,
            state_dir=state_dir,
            skip_red_team=args.skip_red_team,
        )
    if "app" in stages:
        assert app_vnet_cidrs is not None
        if not bootstrap_outputs or not prepared or not foundry_profile:
            fail("missing earlier stage outputs; run bootstrap, platform, prepare-app, and agents first.")
        stage_app(
            prefix=prefix,
            location=location,
            azure_ctx=azure_ctx,
            manifest=manifest,
            bootstrap_outputs=bootstrap_outputs,
            prepared=prepared,
            foundry_profile=foundry_profile,
            state_dir=state_dir,
            presenter_cidrs=presenter_cidrs,
            budget_amount=args.budget_amount,
            github_oidc_subject_prefix=args.github_oidc_subject_prefix,
            signing_certificate_subject=args.signing_certificate_subject,
            app_vnet_cidrs=app_vnet_cidrs,
        )

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
