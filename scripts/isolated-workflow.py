#!/usr/bin/env python3
"""Verify and derive the bindings for a deployment-specific GitHub Actions job."""

import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys

GUID = re.compile(r"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")
PREFIX = re.compile(r"^[a-z][a-z0-9]{2,9}$")
SHA = re.compile(r"^[0-9a-f]{40}$")
REPOSITORY = re.compile(r"^([A-Za-z0-9-]+)/([A-Za-z0-9._-]+)$")


def github(repository, path):
    result = subprocess.run(
        ["gh", "api", f"repos/{repository}/{path}"],
        check=True, capture_output=True, text=True,
    )
    return json.loads(result.stdout)


def bindings(prefix, subscription, tenant, repository, owner_id, repository_id, trusted_subject, ref, sha):
    if not PREFIX.fullmatch(prefix) or not GUID.fullmatch(subscription) or not GUID.fullmatch(tenant):
        raise ValueError("An isolated workflow requires a valid prefix, subscription and tenant.")
    match = REPOSITORY.fullmatch(repository)
    if (not match or not re.fullmatch(r"[0-9]+", owner_id) or not re.fullmatch(r"[0-9]+", repository_id)
            or trusted_subject != f"repo:{match.group(1)}@{owner_id}/{match.group(2)}@{repository_id}"
            or ref != "refs/heads/main" or not SHA.fullmatch(sha)):
        raise ValueError("An isolated workflow requires the trusted repository and main revision.")
    material = f"{subscription}/{prefix}".encode()
    identity = hashlib.sha256(material).hexdigest()[:16]
    return {
        "runner_label": f"private-acr-{prefix}-{identity}",
        "build_environment": f"airlinedemo-{prefix}-{identity}-build",
        "release_environment": f"airlinedemo-{prefix}-{identity}-release",
        "subscription_id": subscription,
        "tenant_id": tenant,
        "registry": f"acr{prefix}{hashlib.sha1(material).hexdigest()[:6]}",
        "vault": f"kv-{prefix}-{hashlib.sha1(material).hexdigest()[:6]}",
        "commit": sha,
    }


def require_main_environment(repository, environment):
    result = github(repository, f"environments/{environment}")
    policy = result.get("deployment_branch_policy") if isinstance(result, dict) else None
    if (not isinstance(policy, dict) or policy.get("custom_branch_policies") is not True
            or policy.get("protected_branches") is not False):
        raise ValueError("The isolated environment must restrict deployments to main.")
    rules = github(repository, f"environments/{environment}/deployment-branch-policies?per_page=100")
    if (not isinstance(rules, dict) or rules.get("total_count") != 1
            or not isinstance(rules.get("branch_policies"), list) or len(rules["branch_policies"]) != 1
            or not isinstance(rules["branch_policies"][0], dict)
            or rules["branch_policies"][0].get("name") != "main"
            or rules["branch_policies"][0].get("type") != "branch"):
        raise ValueError("The isolated environment must allow only the main branch.")


def require_build_evidence(run, target, recorded_digest, values, requested_digest):
    if not re.fullmatch(r"sha256:[0-9a-f]{64}", requested_digest):
        raise ValueError("The isolated release requires an exact image digest.")
    if (not isinstance(run, dict) or run.get("path") != ".github/workflows/build.yml"
            or run.get("event") != "workflow_dispatch" or run.get("head_branch") != "main"
            or run.get("head_sha") != values["commit"] or run.get("status") != "completed"
            or run.get("conclusion") != "success"):
        raise ValueError("The isolated image must come from a successful main CI run of this revision.")
    expected = {
        "digest": requested_digest, "commit": values["commit"], "subscription": values["subscription_id"],
        "tenant": values["tenant_id"], "registry": values["registry"], "runner": values["runner_label"],
        "environment": values["build_environment"],
    }
    if target != expected or recorded_digest != requested_digest:
        raise ValueError("The isolated image artifact does not match the selected deployment and digest.")


def main():
    repository = os.environ.get("GITHUB_REPOSITORY", "")
    values = bindings(
        os.environ.get("ISOLATED_PREFIX", ""), os.environ.get("ISOLATED_SUBSCRIPTION_ID", ""),
        os.environ.get("ISOLATED_TENANT_ID", ""), repository,
        os.environ.get("GITHUB_REPOSITORY_OWNER_ID", ""), os.environ.get("GITHUB_REPOSITORY_ID", ""),
        os.environ.get("ISOLATED_GITHUB_OIDC_SUBJECT_PREFIX", ""),
        os.environ.get("GITHUB_REF", ""), os.environ.get("GITHUB_SHA", ""),
    )
    current = github(repository, "git/ref/heads/main")
    reference = current.get("object") if isinstance(current, dict) else None
    if not isinstance(reference, dict) or reference.get("sha") != values["commit"]:
        raise ValueError("The isolated workflow revision is not the current main commit.")
    require_main_environment(repository, values["build_environment"])
    if os.environ.get("ISOLATED_CHECK_RELEASE") == "true":
        require_main_environment(repository, values["release_environment"])
    image_directory = os.environ.get("ISOLATED_IMAGE_DIRECTORY")
    if image_directory:
        run_id = os.environ.get("ISOLATED_BUILD_RUN_ID", "")
        if not re.fullmatch(r"[0-9]+", run_id):
            raise ValueError("The isolated release build run ID must be numeric.")
        image = Path(image_directory)
        require_build_evidence(
            github(repository, f"actions/runs/{run_id}"), json.loads((image / "target.json").read_text(encoding="utf-8")),
            (image / "digest.txt").read_text(encoding="utf-8").strip(), values,
            os.environ.get("ISOLATED_IMAGE_DIGEST", ""),
        )
    with Path(os.environ["GITHUB_OUTPUT"]).open("a", encoding="utf-8") as output:
        for key, value in values.items():
            output.write(f"{key}={value}\n")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, OSError, subprocess.CalledProcessError) as error:
        print(f"isolated workflow preflight failed: {error}", file=sys.stderr)
        sys.exit(1)
