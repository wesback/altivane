#!/usr/bin/env python3
"""Live checks using only committed synthetic cases. Never print credentials or session material."""
from __future__ import annotations

import argparse
import hashlib
import http.cookiejar
import json
from pathlib import Path
import re
import subprocess
import time
import urllib.error
import urllib.request

WORKLOADS = (
    "records-digitisation",
    "utilisation-reserves",
    "transition-planning",
    "credit-sanctions-monitoring",
    "contract-compliance",
)
SEEDED_JOURNEYS = {
    "cp-case-a": ("package-received", "evidence-reviewed", "findings-raised",
                  "technical-review-decided", "reserve-decided"),
    "cp-case-b": ("package-received", "evidence-reviewed", "findings-raised",
                  "technical-review-decided"),
    "cp-case-c": ("package-received", "evidence-reviewed", "processing-blocked"),
}


def managed_agent_versions(path: Path) -> dict[str, str]:
    """Read and validate the five exact role versions from the protected release manifest."""
    manifest = json.loads(path.read_text(encoding="utf-8"))
    if (not isinstance(manifest, dict) or type(manifest.get("schemaVersion")) is not int or
            manifest["schemaVersion"] not in (1, 2)):
        raise RuntimeError("Invalid managed-agent release manifest.")
    agents = manifest.get("agents")
    if not isinstance(agents, list) or len(agents) != len(WORKLOADS):
        raise RuntimeError("Invalid managed-agent release manifest.")

    versions = {}
    for agent in agents:
        if not isinstance(agent, dict):
            raise RuntimeError("Invalid managed-agent release manifest.")
        workload = agent.get("workload")
        version = agent.get("version")
        if (workload not in WORKLOADS or agent.get("role") != workload or
                not isinstance(version, str) or not re.fullmatch(r"[1-9][0-9]{0,9}", version) or
                not isinstance(agent.get("configurationId"), str) or
                not re.fullmatch(r"[a-f0-9]{64}", agent["configurationId"]) or
                not isinstance(agent.get("definitionSha256"), str) or
                not re.fullmatch(r"[a-f0-9]{64}", agent["definitionSha256"]) or
                workload in versions):
            raise RuntimeError("Invalid managed-agent release manifest.")
        versions[workload] = version

    if set(versions) != set(WORKLOADS):
        raise RuntimeError("Invalid managed-agent release manifest.")
    return versions


def require_managed_workflow(result: dict, expected_versions: dict[str, str]) -> None:
    """Require completed, exact-version evidence for every managed specialist role."""
    if (not isinstance(result, dict) or result.get("contractVersion") != 1 or
            result.get("caseId") != "cp-case-a" or result.get("status") != "completed" or
            not re.fullmatch(r"[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}",
                             str(result.get("runId", "")))):
        raise RuntimeError("The live managed-specialist workflow did not complete.")

    roles = result.get("roles")
    outputs = result.get("results")
    if (not isinstance(roles, list) or not isinstance(outputs, list) or
            len(roles) != len(WORKLOADS) or len(outputs) != len(WORKLOADS)):
        raise RuntimeError("The live managed-specialist workflow must return exactly five roles and outputs.")

    role_by_name = {role.get("workload"): role for role in roles if isinstance(role, dict)}
    output_by_name = {output.get("workload"): output for output in outputs if isinstance(output, dict)}
    if set(role_by_name) != set(WORKLOADS) or set(output_by_name) != set(WORKLOADS):
        raise RuntimeError("The live managed-specialist workflow did not return all five roles.")

    input_tokens = []
    output_tokens = []
    for workload in WORKLOADS:
        role = role_by_name[workload]
        output = output_by_name[workload]
        if (role.get("status") != "completed" or role.get("errorCode") is not None or
                role.get("agentVersion") != expected_versions[workload] or
                output.get("agentVersion") != expected_versions[workload] or
                output.get("evidenceDisposition") not in
                ("available", "partially-filtered", "filtered", "empty") or
                not isinstance(output.get("output"), dict)):
            raise RuntimeError("A live managed-specialist role failed or mismatched its published version.")
        inputs = role.get("inputTokenEstimate")
        outputs_used = role.get("outputTokens")
        if (type(inputs) is not int or not 0 <= inputs <= 8_000 or
                type(outputs_used) is not int or not 0 <= outputs_used <= 1_000):
            raise RuntimeError("Live managed-specialist token evidence is invalid.")
        input_tokens.append(inputs)
        output_tokens.append(outputs_used)

    if sum(input_tokens) > 32_000 or sum(output_tokens) > 5_000:
        raise RuntimeError("Live managed-specialist workflow exceeded its token limits.")


def require_seeded_walkthrough(cases: dict, readiness: dict) -> None:
    """Require the untouched scripted lanes without mistaking them for human decisions."""
    for case_id, expected_events in SEEDED_JOURNEYS.items():
        case = cases.get(case_id)
        gate = readiness.get(case_id)
        if not isinstance(case, dict) or not isinstance(gate, dict):
            raise RuntimeError(f"{case_id}: seeded case or release readiness is missing.")
        events = case.get("journeyEvents")
        audit = case.get("audit")
        if (not isinstance(case.get("basis"), list) or not case["basis"] or
                not isinstance(events, list) or
                any(not isinstance(event, dict) for event in events) or
                tuple(event.get("eventType") for event in events) != expected_events or
                any(event.get("runId") != "demo-run-1" or event.get("capabilityLabel") != "Simulated"
                    for event in events)):
            raise RuntimeError(f"{case_id}: seeded journey is missing, changed, or not simulated.")
        if not isinstance(audit, list) or any(not isinstance(event, dict) for event in audit):
            raise RuntimeError(f"{case_id}: seeded decision audit is missing.")
        expected_decisions = {
            "technical-review.decided": "accept" if case_id != "cp-case-c" else None,
            "reserve.decided": "approve" if case_id == "cp-case-a" else None,
            "obligation.legal-decided": None,
            "aircraft.released": None,
        }
        for action, expected in expected_decisions.items():
            matches = [event for event in audit if event.get("action") == action]
            if expected is None:
                if matches:
                    raise RuntimeError(f"{case_id}: unexpected {action} in a fresh walkthrough.")
                continue
            if len(matches) != 1 or matches[0].get("actor") != "demo-seeder":
                raise RuntimeError(f"{case_id}: expected simulated {action} is missing or changed.")
            try:
                detail = json.loads(matches[0]["detail"])
            except (KeyError, TypeError, json.JSONDecodeError) as error:
                raise RuntimeError(f"{case_id}: invalid simulated {action} detail.") from error
            if not isinstance(detail, dict) or detail.get("decision", detail.get("Decision")) != expected:
                raise RuntimeError(f"{case_id}: invalid simulated {action} decision.")
        if (gate.get("caseId") != case_id or gate.get("caseRevision") != case.get("revision") or
                gate.get("decisions") != {"technical": None, "finance": None, "legal": None} or
                gate.get("blockers") != ["technical_review_not_accepted", "reserve_not_approved",
                                         "obligations_not_signed_off"] or gate.get("released") is not False):
            raise RuntimeError(f"{case_id}: live release gates do not match the fresh scripted walkthrough.")


def require_assurance(result: dict, expected: dict) -> None:
    """Require the live presenter projection to match the verified release evidence."""
    fields = ("sourceRevision", "imageDigest", "publicationSha256", "modelConfigurationSha256",
              "agentCatalogSha256", "evaluatorConfigurationSha256", "filterPolicy")
    if (not isinstance(result, dict) or not isinstance(expected, dict) or
            result.get("contractVersion") != 1 or result.get("status") != "passed" or
            any(not isinstance(expected.get(field), str) or not expected[field] or
                result.get(field) != expected[field] for field in fields)):
        raise RuntimeError("The live AI assurance evidence does not match the verified release.")
    assessment = result.get("assessment")
    if (not isinstance(assessment, dict) or assessment.get("status") != "passed" or
            not isinstance(assessment.get("qualityRows"), list) or len(assessment["qualityRows"]) != 12 or
            not isinstance(assessment.get("safetyRows"), list) or len(assessment["safetyRows"]) != 12 or
            not isinstance(assessment.get("telemetry"), dict) or
            assessment["telemetry"].get("available") is not True):
        raise RuntimeError("The live AI assurance assessment is unavailable or incomplete.")


def verify(origin, passcode, model, expected_versions=None, expect_seeded=False, *, expected_assurance=None):
    def request(client, path, body=None, headers=None, expected=200):
        data = None if body is None else json.dumps(body).encode()
        request = urllib.request.Request(origin + path, data=data,
                                         headers={"Content-Type": "application/json", **(headers or {})})
        try:
            response = client.open(request, timeout=90)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            if response.status != expected:
                # Do not echo response bodies: they may contain session/model content.
                raise RuntimeError(f"{path}: expected HTTP {expected}, received {response.status}")
            raw = response.read()
            return json.loads(raw) if raw and "json" in response.headers.get("Content-Type", "") else raw

    if model and (not isinstance(expected_versions, dict) or set(expected_versions) != set(WORKLOADS)):
        raise RuntimeError("Exact five-role release manifest is required for live workflow verification.")

    anonymous = urllib.request.build_opener()
    if request(anonymous, "/api/health") != {"status": "ok"}:
        raise RuntimeError("Unexpected health contract.")
    for path in ("/api/auth/users", "/api/cases/cp-case-a"):
        if request(anonymous, path, expected=401) != {"error": "Not signed in."}:
            raise RuntimeError("Unexpected unauthenticated response.")
    if request(anonymous, "/api/v1/cases", expected=401)["error"]["code"] != "unauthenticated":
        raise RuntimeError("Unexpected unauthenticated case-list response.")
    if expected_assurance is not None:
        request(anonymous, "/api/v1/workspace/ai-assurance", expected=401)
    root = request(anonymous, "/")
    if not isinstance(root, bytes) or b"<html" not in root.lower():
        raise RuntimeError("Client document is not served.")

    snapshots = {}
    users = [("presenter", "presenter"), ("reviewer", "technical-reviewer"),
             ("fin-1", "finance-reviewer"), ("legal-1", "legal-reviewer"), ("exec-1", "executive")]
    for user, role in users:
        client = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
        session = request(client, "/api/auth/sign-in", {"userId": user, "passcode": passcode})
        if session["id"] != user or session["role"] != role:
            raise RuntimeError("Unexpected authenticated persona.")
        visible = request(client, "/api/v1/cases")
        if sorted(case["caseId"] for case in visible["cases"]) != ["cp-case-a", "cp-case-b", "cp-case-c"]:
            raise RuntimeError("The persona cannot see the three synthetic case-pack aircraft.")
        cases = {}
        for case in ("cp-case-a", "cp-case-b", "cp-case-c"):
            state = request(client, "/api/cases/" + case)
            if state["caseId"] != case or not isinstance(state["revision"], int):
                raise RuntimeError("Case identity/revision contract failed.")
            cases[case] = state
        snapshots[role] = hashlib.sha256(json.dumps(cases, sort_keys=True).encode()).hexdigest()
        if user == "exec-1":
            request(client, "/api/cases/case-001", expected=404)
        print(f"Verified {role}: sign-in and three scoped synthetic cases.")

        if expected_assurance is not None:
            path = "/api/v1/workspace/ai-assurance"
            if user == "presenter":
                require_assurance(request(client, path), expected_assurance)
            else:
                request(client, path, expected=403)

        if user == "presenter":
            if expect_seeded:
                gates = {case: request(client, "/api/cases/" + case + "/release-readiness") for case in cases}
                require_seeded_walkthrough(cases, gates)
                print("Verified the three untouched scripted journey lanes and their live release gates.")
            roles_path = "/api/v1/cases/cp-case-a/specialists/roles"
            available = request(client, roles_path)
            available_roles = available.get("roles") if isinstance(available, dict) else None
            if (not isinstance(available_roles, list) or
                    len(available_roles) != len(WORKLOADS) or
                    any(not isinstance(item, dict) for item in available_roles) or
                    {item.get("workload") for item in available_roles if isinstance(item, dict)} != set(WORKLOADS) or
                    any(item.get("status") != "available" for item in available_roles if isinstance(item, dict))):
                raise RuntimeError("One or more published specialist roles are unavailable.")

            if model:
                before = request(client, "/api/cases/cp-case-a/release-readiness")
                started = time.monotonic()
                workflow = request(
                    client,
                    "/api/v1/cases/cp-case-a/specialists/runs",
                    {"roles": list(WORKLOADS)},
                    {"Origin": origin, "X-CSRF-Token": session["csrfToken"]},
                )
                if time.monotonic() - started > 90:
                    raise RuntimeError("The managed-specialist workflow exceeded its 90-second limit.")
                require_managed_workflow(workflow, expected_versions)
                after = request(client, "/api/cases/cp-case-a/release-readiness")
                for state in (before, after):
                    if not isinstance(state, dict):
                        raise RuntimeError("Release-readiness state is unavailable.")
                    state.pop("caseRevision", None)
                if before != after:
                    raise RuntimeError("The managed-specialist workflow changed deterministic release readiness.")
                cases = {case: request(client, "/api/cases/" + case) for case in cases}
                snapshots[role] = hashlib.sha256(json.dumps(cases, sort_keys=True).encode()).hexdigest()
                print("Verified all five published specialist roles and unchanged deterministic readiness.")
    return snapshots


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--origin", required=True)
    parser.add_argument("--vault", required=True)
    parser.add_argument("--snapshot", type=Path, required=True)
    parser.add_argument("--compare", action="store_true")
    parser.add_argument("--agent-release", type=Path, required=True,
                        help="Protected published five-agent manifest for exact version verification.")
    parser.add_argument("--assurance-release", type=Path,
                        help="Bound release evidence for presenter and authorization verification.")
    parser.add_argument("--expect-seeded", action="store_true",
                        help="Require the three untouched scripted journey lanes and initial live gates.")
    args = parser.parse_args()
    expected_versions = managed_agent_versions(args.agent_release)
    expected_assurance = json.loads(args.assurance_release.read_text()) if args.assurance_release else None
    if args.assurance_release and not isinstance(expected_assurance, dict):
        raise RuntimeError("Invalid bound AI assurance release evidence.")
    passcode = subprocess.check_output(
        ["az", "keyvault", "secret", "show", "--vault-name", args.vault,
         "--name", "demo-passcode", "--query", "value", "-o", "tsv"], text=True).strip()
    snapshots = verify(args.origin, passcode, model=not args.compare,
                       expected_versions=expected_versions, expect_seeded=args.expect_seeded,
                       expected_assurance=expected_assurance)
    if args.compare:
        if snapshots != json.loads(args.snapshot.read_text()):
            raise RuntimeError("Synthetic case state changed across the application restart.")
        print("Verified exact per-role case-state digests survive restart.")
    else:
        args.snapshot.write_text(json.dumps(snapshots, sort_keys=True))


if __name__ == "__main__":
    main()
