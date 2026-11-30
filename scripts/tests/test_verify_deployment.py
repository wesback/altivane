import contextlib
import importlib.util
import io
import json
from pathlib import Path
import unittest
from unittest.mock import patch
from urllib.parse import urlparse

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("verify_deployment", ROOT / "scripts/verify-deployment.py")
verification = importlib.util.module_from_spec(spec)
spec.loader.exec_module(verification)


def published_versions():
    return {workload: str(index + 1) for index, workload in enumerate(verification.WORKLOADS)}


def release_manifest():
    return {
        "schemaVersion": 1,
        "agents": [
            {
                "workload": workload,
                "role": workload,
                "version": version,
                "configurationId": "a" * 64,
                "definitionSha256": "b" * 64,
            }
            for workload, version in published_versions().items()
        ],
    }


def seeded_case(case_id, fault=None):
    events = [
        {"eventType": event, "runId": "demo-run-1", "capabilityLabel": "Simulated"}
        for event in verification.SEEDED_JOURNEYS[case_id]
    ]
    audit = []
    if case_id != "cp-case-c":
        audit.append({"actor": "demo-seeder", "action": "technical-review.decided",
                      "detail": json.dumps({"Decision": "accept"})})
    if case_id == "cp-case-a":
        audit.append({"actor": "demo-seeder", "action": "reserve.decided",
                      "detail": json.dumps({"decision": "approve"})})
    if fault == "wrong-journey" and case_id == "cp-case-c":
        events[-1]["eventType"] = "findings-raised"
    if fault == "missing-decision" and case_id == "cp-case-b":
        audit.clear()
    if fault == "human-decision" and case_id == "cp-case-a":
        audit[-1]["actor"] = "fin-1"
    return {"caseId": case_id, "revision": 1, "basis": [{"version": 1}],
            "audit": audit, "journeyEvents": events}


class Response(io.BytesIO):
    def __init__(self, value, status=200):
        super().__init__(value if isinstance(value, bytes) else json.dumps(value).encode())
        self.status = status
        self.headers = {"Content-Type": "text/html" if isinstance(value, bytes) else "application/json"}


class HttpEdge:
    def __init__(self, fault=None, seeded=False):
        self.user = None
        self.workflow_calls = 0
        self.fault = fault
        self.seeded = seeded
        self.versions = published_versions()

    def open(self, request, timeout):
        path = urlparse(request.full_url).path
        if path == "/api/health":
            return Response({"status": "ok"})
        if path == "/":
            return Response(b"<html>synthetic client</html>")
        if path == "/api/auth/sign-in":
            self.user = json.loads(request.data)["userId"]
            role = {"presenter": "presenter", "reviewer": "technical-reviewer", "fin-1": "finance-reviewer",
                    "legal-1": "legal-reviewer", "exec-1": "executive"}[self.user]
            return Response({"id": self.user, "role": role, "csrfToken": "synthetic-csrf"})
        if not self.user:
            return Response({"error": {"code": "unauthenticated"}} if path == "/api/v1/cases"
                            else {"error": "Not signed in."}, 401)
        if path == "/api/v1/cases":
            return Response({"cases": [{"caseId": "cp-case-" + name} for name in "abc"]})
        if path.startswith("/api/cases/") and path.endswith("/release-readiness"):
            revision = 2 if self.workflow_calls else 1
            case_id = path.split("/")[3]
            return Response({
                "caseId": case_id,
                "caseRevision": revision,
                "decisions": {"technical": "accept" if self.fault == "wrong-gate" else None,
                              "finance": None, "legal": None},
                "blockers": ["technical_review_not_accepted", "reserve_not_approved",
                             "obligations_not_signed_off"],
                "released": False,
            })
        if path.startswith("/api/cases/"):
            revision = 2 if self.workflow_calls else 1
            if self.seeded and not path.endswith("case-001"):
                return Response({**seeded_case(path.rsplit("/", 1)[-1], self.fault), "revision": revision})
            return Response({} if path.endswith("case-001") else
                            {"caseId": path.rsplit("/", 1)[-1], "revision": revision},
                            404 if path.endswith("case-001") else 200)
        if path == "/api/v1/cases/cp-case-a/specialists/roles":
            if request.get_method() != "GET":
                return Response({}, 405)
            return Response({"contractVersion": 1, "caseId": "cp-case-a", "roles": [
                {"workload": workload, "status": "available"} for workload in verification.WORKLOADS
            ]})
        if path == "/api/v1/cases/cp-case-a/specialists/runs":
            if request.get_method() != "POST" or not request.get_header("X-csrf-token"):
                return Response({"error": "anti_forgery_failed"}, 403)
            body = json.loads(request.data)
            if body != {"roles": list(verification.WORKLOADS)}:
                return Response({"error": "invalid_roles"}, 400)
            self.workflow_calls += 1
            roles = [
                {
                    "workload": workload,
                    "status": "completed",
                    "agentVersion": self.versions[workload],
                    "inputTokenEstimate": 100,
                    "outputTokens": 20,
                    "errorCode": None,
                }
                for workload in verification.WORKLOADS
            ]
            outputs = [
                {
                    "workload": workload,
                    "agentVersion": self.versions[workload],
                    "evidenceDisposition": "available",
                    "output": {"summary": "Synthetic evidence review."},
                }
                for workload in verification.WORKLOADS
            ]
            if self.fault == "missing-role":
                roles.pop()
                outputs.pop()
            elif self.fault == "wrong-version":
                roles[0]["agentVersion"] = "99"
            elif self.fault == "failed-role":
                roles[0]["status"] = "failed"
                roles[0]["errorCode"] = "synthetic_failure"
            elif self.fault == "token-limit":
                roles[0]["outputTokens"] = 1_001
            elif self.fault == "duplicate-role":
                roles.append(roles[0])
                outputs.append(outputs[0])
            result = {
                "contractVersion": 1,
                "caseId": "cp-case-a",
                "runId": "00000000-0000-0000-0000-000000000001",
                "status": "completed",
                "roles": roles,
                "results": outputs,
            }
            return Response(result)
        return Response({})


class LiveVerificationTests(unittest.TestCase):
    def test_given_bound_assurance_when_projected_then_foreign_or_unavailable_evidence_fails(self):
        bound = {
            "sourceRevision": "a" * 40, "imageDigest": "sha256:" + "b" * 64,
            "publicationSha256": "c" * 64, "modelConfigurationSha256": "d" * 64,
            "agentCatalogSha256": "e" * 64, "evaluatorConfigurationSha256": "f" * 64,
            "filterPolicy": "demo-policy",
        }
        projection = {
            **bound, "contractVersion": 1, "status": "passed",
            "assessment": {"status": "passed", "qualityRows": [{}] * 12,
                           "safetyRows": [{}] * 12, "telemetry": {"available": True}},
        }
        verification.require_assurance(projection, bound)
        for invalid in ({"status": "unavailable"}, {"imageDigest": "sha256:" + "0" * 64},
                        {"assessment": {**projection["assessment"], "safetyRows": []}}):
            with self.subTest(invalid=invalid), self.assertRaisesRegex(RuntimeError, "AI assurance"):
                verification.require_assurance({**projection, **invalid}, bound)
    def test_given_published_five_role_release_when_verifying_then_runs_all_roles(self):
        edges = []

        def opener(*handlers):
            edge = HttpEdge()
            edges.append(edge)
            return edge

        with patch.object(verification.urllib.request, "build_opener", side_effect=opener), \
                contextlib.redirect_stdout(io.StringIO()):
            snapshots = verification.verify(
                "https://demo.invalid", "synthetic-value", model=True,
                expected_versions=published_versions())

        self.assertEqual(["executive", "finance-reviewer", "legal-reviewer", "presenter", "technical-reviewer"],
                         sorted(snapshots))
        self.assertEqual(1, sum(edge.workflow_calls for edge in edges))

    def test_given_invalid_live_role_evidence_when_verifying_then_fails_closed(self):
        for fault in ("missing-role", "wrong-version", "failed-role", "token-limit", "duplicate-role"):
            with self.subTest(fault=fault), patch.object(
                    verification.urllib.request, "build_opener", side_effect=lambda *args: HttpEdge(fault=fault)):
                with self.assertRaises(RuntimeError):
                    verification.verify(
                        "https://demo.invalid", "synthetic-value", model=True,
                        expected_versions=published_versions())

    def test_given_fresh_walkthrough_when_requested_then_checks_scripted_and_live_gates(self):
        with patch.object(verification.urllib.request, "build_opener",
                          side_effect=lambda *args: HttpEdge(seeded=True)), \
                contextlib.redirect_stdout(io.StringIO()):
            verification.verify("https://demo.invalid", "synthetic-value", model=False, expect_seeded=True)

    def test_given_incomplete_or_advanced_walkthrough_when_requested_then_fails(self):
        for fault in ("wrong-journey", "missing-decision", "human-decision", "wrong-gate"):
            with self.subTest(fault=fault), patch.object(
                    verification.urllib.request, "build_opener",
                    side_effect=lambda *args: HttpEdge(fault=fault, seeded=True)), \
                    contextlib.redirect_stdout(io.StringIO()):
                with self.assertRaises(RuntimeError):
                    verification.verify("https://demo.invalid", "synthetic-value", model=False, expect_seeded=True)

    def test_given_missing_manifest_when_invoking_then_refuses_before_network_access(self):
        with self.assertRaisesRegex(RuntimeError, "Exact five-role release manifest is required"):
            verification.verify("https://demo.invalid", "synthetic-value", model=True)

    def test_given_exact_manifest_when_reading_versions_then_returns_all_five(self):
        for version in (1, 2):
            manifest = {**release_manifest(), "schemaVersion": version}
            with self.subTest(version=version), patch.object(Path, "read_text", return_value=json.dumps(manifest)):
                self.assertEqual(published_versions(),
                                 verification.managed_agent_versions(Path("synthetic-release.json")))

    def test_given_incomplete_or_duplicate_manifest_when_reading_versions_then_rejects(self):
        manifest = release_manifest()
        invalid_manifests = [
            {},
            {"schemaVersion": 1, "agents": [None] * 5},
            {"schemaVersion": 1, "agents": manifest["agents"][:-1]},
            {"schemaVersion": 1, "agents": [*manifest["agents"][:-1], manifest["agents"][0]]},
            {"schemaVersion": 1, "agents": [
                {**agent, "configurationId": "invalid"} for agent in manifest["agents"]
            ]},
        ]
        for invalid in invalid_manifests:
            with self.subTest(manifest=invalid), patch.object(Path, "read_text", return_value=json.dumps(invalid)):
                with self.assertRaisesRegex(RuntimeError, "Invalid managed-agent release manifest"):
                    verification.managed_agent_versions(Path("synthetic-release.json"))

    def test_given_restart_comparison_when_verifying_then_does_not_invoke_workflow(self):
        edges = []

        def opener(*handlers):
            edge = HttpEdge()
            edges.append(edge)
            return edge

        with patch.object(verification.urllib.request, "build_opener", side_effect=opener), \
                contextlib.redirect_stdout(io.StringIO()):
            verification.verify(
                "https://demo.invalid", "synthetic-value", model=False,
                expected_versions=published_versions())

        self.assertEqual(0, sum(edge.workflow_calls for edge in edges))

    def test_given_unavailable_workflow_when_verifying_then_reports_http_failure(self):
        class UnavailableEdge(HttpEdge):
            def open(self, request, timeout):
                if urlparse(request.full_url).path.endswith("/specialists/runs"):
                    return Response({"error": "unavailable"}, 503)
                return super().open(request, timeout)

        with patch.object(verification.urllib.request, "build_opener", side_effect=lambda *args: UnavailableEdge()):
            with self.assertRaisesRegex(RuntimeError, "specialists/runs: expected HTTP 200, received 503"):
                verification.verify(
                    "https://demo.invalid", "synthetic-value", model=True,
                    expected_versions=published_versions())


if __name__ == "__main__":
    unittest.main()
