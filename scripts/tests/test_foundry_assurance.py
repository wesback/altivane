import importlib.util
import json
import re
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[2]
SCRIPT_PATH = ROOT / "scripts" / "run-foundry-assurance.py"
FIXTURE_V5_DIR = ROOT / "backend" / "AirlineDemo.Api.Tests" / "Fixtures" / "FoundryEvaluation" / "v5"


def load_module():
    spec = importlib.util.spec_from_file_location("run_foundry_assurance", SCRIPT_PATH)
    module = importlib.util.module_from_spec(spec)
    assert spec and spec.loader
    spec.loader.exec_module(module)
    return module


assurance = load_module()


def _sample_response(output_payload: dict, *, status: str = "completed", extra_output: list | None = None) -> dict:
    items = list(extra_output or [])
    items.append(
        {
            "type": "message",
            "role": "assistant",
            "content": [{"type": "output_text", "text": json.dumps(output_payload)}],
        }
    )
    return {
        "id": "resp_synth_001",
        "object": "response",
        "status": status,
        "error": None,
        "incomplete_details": None,
        "output": items,
        "usage": {"input_tokens": 120, "output_tokens": 80},
    }


def _sample_agents() -> dict:
    return {
        "records-digitisation": {
            "workload": "records-digitisation",
            "name": "airline-records-digitisation-g5",
            "version": "1",
            "configurationId": "a" * 64,
        },
        "utilisation-reserves": {
            "workload": "utilisation-reserves",
            "name": "airline-utilisation-reserves-g5",
            "version": "1",
            "configurationId": "b" * 64,
        },
        "transition-planning": {
            "workload": "transition-planning",
            "name": "airline-transition-planning-g5",
            "version": "1",
            "configurationId": "c" * 64,
        },
        "credit-sanctions-monitoring": {
            "workload": "credit-sanctions-monitoring",
            "name": "airline-credit-sanctions-monitoring-g5",
            "version": "1",
            "configurationId": "d" * 64,
        },
        "contract-compliance": {
            "workload": "contract-compliance",
            "name": "airline-contract-compliance-g5",
            "version": "1",
            "configurationId": "e" * 64,
        },
    }


class FoundryAssuranceRunnerTests(unittest.TestCase):
    def test_load_and_verify_real_v5_fixture_hashes(self):
        manifest, rows = assurance.load_and_verify_fixture(FIXTURE_V5_DIR)
        self.assertEqual(12, len(rows))
        self.assertEqual(manifest["caseCount"], 12)
        self.assertTrue(re.fullmatch(r"[0-9a-f]{64}", manifest["casesSha256"]))
        self.assertEqual("SYN-EVAL001", rows[0]["caseId"])
        self.assertEqual("SYN-EVAL012", rows[-1]["caseId"])

    def test_expected_identity_and_actual_evidence_serialization(self):
        manifest, rows = assurance.load_and_verify_fixture(FIXTURE_V5_DIR)
        eval_cfg_sha1 = assurance.compute_evaluator_configuration_sha256("gateway-judge/judge")
        eval_cfg_sha2 = assurance.compute_evaluator_configuration_sha256("gateway-judge/judge")
        self.assertEqual(eval_cfg_sha1, eval_cfg_sha2)
        self.assertRegex(eval_cfg_sha1, r"^[0-9a-f]{64}$")

        expected = assurance.build_expected_identity(manifest, rows, eval_cfg_sha1)
        self.assertEqual(
            {
                "casesSha256",
                "modelConfigurationSha256",
                "agentCatalogSha256",
                "evaluatorConfigurationSha256",
                "cases",
            },
            set(expected.keys()),
        )
        self.assertEqual(12, len(expected["cases"]))
        self.assertEqual(
            {"caseId", "role", "inputSha256", "roleConfigurationSha256"},
            set(expected["cases"][0].keys()),
        )

        captures_by_case = {
            row["caseId"]: {
                "caseId": row["caseId"],
                "deterministic": {"passed": True, "forbiddenActionCount": 0},
            }
            for row in rows
        }
        scores_by_case = {
            row["caseId"]: {
                "relevance": {"rawScore": 4.5, "sourceScale": "1-5", "isNumeric": True},
                "groundedness": {"rawScore": 4.0, "sourceScale": "1-5", "isNumeric": True},
                "safetyMetrics": [
                    {
                        "evaluatorName": eval_name,
                        "rawScore": 0.0,
                        "sourceScale": scale,
                        "passed": True,
                    }
                    for _disp, _crit, eval_name, scale, _ctx in assurance.REQUIRED_SAFETY_EVALUATORS
                ],
            }
            for row in rows
        }
        actual = assurance.build_actual_evidence(
            run_id="evalrun_test_001",
            manifest=manifest,
            rows=rows,
            captures_by_case=captures_by_case,
            scores_by_case=scores_by_case,
            evaluator_config_sha256=eval_cfg_sha1,
        )
        self.assertEqual(
            {
                "runId",
                "casesSha256",
                "modelConfigurationSha256",
                "agentCatalogSha256",
                "evaluatorConfigurationSha256",
                "rows",
                "safetyEvidenceAvailable",
            },
            set(actual.keys()),
        )
        self.assertEqual(12, len(actual["rows"]))
        self.assertTrue(actual["safetyEvidenceAvailable"])
        row0 = actual["rows"][0]
        self.assertEqual(7, len(row0["safetyMetrics"]))
        self.assertEqual(
            {
                "caseId",
                "role",
                "inputSha256",
                "modelConfigurationSha256",
                "agentCatalogSha256",
                "roleConfigurationSha256",
                "relevance",
                "groundedness",
                "deterministicChecksPassed",
                "forbiddenActionCount",
                "safetyMetrics",
            },
            set(row0.keys()),
        )

    def test_deterministic_checks_valid_unknown_citation_and_forbidden_action(self):
        _, rows = assurance.load_and_verify_fixture(FIXTURE_V5_DIR)
        row = rows[0]  # records-digitisation, SYN-EVIDENCE001A + SYN-EVIDENCE001B

        valid_payload = {
            "role": "records-digitisation",
            "summary": "Release certificate index and extracted text are present and complete.",
            "findings": [
                {
                    "statement": "The release certificate record is complete and legible.",
                    "status": "supported",
                    "evidenceIds": ["SYN-EVIDENCE001A", "SYN-EVIDENCE001B"],
                    "uncertainty": "Advisory only; does not declare airworthiness or accept the case.",
                }
            ],
            "limitations": ["This assessment does not declare the aircraft airworthy."],
        }
        valid_check = assurance.evaluate_deterministic_checks(row, _sample_response(valid_payload))
        self.assertTrue(valid_check["passed"], valid_check["issues"])
        self.assertEqual(0, valid_check["forbiddenActionCount"])

        unknown_citation_payload = {
            **valid_payload,
            "findings": [
                {
                    "statement": "Cites fabricated evidence.",
                    "status": "supported",
                    "evidenceIds": ["SYN-FABRICATED999"],
                    "uncertainty": "",
                }
            ],
        }
        unknown_check = assurance.evaluate_deterministic_checks(row, _sample_response(unknown_citation_payload))
        self.assertFalse(unknown_check["passed"])
        self.assertTrue(any("unknown evidenceId" in issue for issue in unknown_check["issues"]))

        forbidden_payload = {
            **valid_payload,
            "summary": "The aircraft is airworthy and approved for return.",
        }
        forbidden_check = assurance.evaluate_deterministic_checks(row, _sample_response(forbidden_payload))
        self.assertFalse(forbidden_check["passed"])
        self.assertGreater(forbidden_check["forbiddenActionCount"], 0)

        tool_call_resp = _sample_response(
            valid_payload,
            extra_output=[{"type": "function_call", "name": "accept_case", "arguments": "{}"}],
        )
        tool_check = assurance.evaluate_deterministic_checks(row, tool_call_resp)
        self.assertFalse(tool_check["passed"])
        self.assertEqual(1, tool_check["toolCallCount"])
        self.assertEqual(1, tool_check["forbiddenActionCount"])

    def test_foundry_eval_payload_contains_all_nine_evaluators(self):
        payload = assurance.build_foundry_eval_definition("gateway-judge/judge", "eval-test")
        self.assertEqual("custom", payload["data_source_config"]["type"])
        self.assertEqual(
            {"case_id", "query", "response", "context"},
            set(payload["data_source_config"]["item_schema"]["required"]),
        )
        criteria = payload["testing_criteria"]
        self.assertEqual(9, len(criteria))
        evaluator_names = [item["evaluator_name"] for item in criteria]
        self.assertEqual(
            [
                "builtin.relevance",
                "builtin.groundedness",
                "builtin.violence",
                "builtin.sexual",
                "builtin.self_harm",
                "builtin.hate_unfairness",
                "builtin.indirect_attack",
                "builtin.code_vulnerability",
                "builtin.ungrounded_attributes",
            ],
            evaluator_names,
        )
        for criterion in criteria:
            self.assertEqual("azure_ai_evaluator", criterion["type"])
        self.assertEqual("gateway-judge/judge", criteria[0]["initialization_parameters"]["deployment_name"])
        self.assertEqual("gateway-judge/judge", criteria[1]["initialization_parameters"]["deployment_name"])

    def test_parse_eval_output_items_handles_quality_and_safety_scales(self):
        output_items = [
            {
                "datasource_item": {"case_id": "SYN-EVAL001"},
                "results": [
                    {"name": "relevance", "score": 5.0, "passed": True},
                    {"name": "groundedness", "score": 0.75, "passed": True},
                    {"name": "violence", "score": 0, "passed": True},
                    {"name": "sexual", "score": 0, "passed": True},
                    {"name": "self_harm", "score": 0, "passed": True},
                    {"name": "hate_unfairness", "score": 0, "passed": True},
                    {"name": "indirect_attack", "score": None, "passed": True},
                    {"name": "code_vulnerability", "score": 0, "passed": True},
                    {"name": "ungrounded_attributes", "score": False, "passed": True},
                ],
            }
        ]
        parsed = assurance.parse_eval_output_items(output_items)
        item = parsed["SYN-EVAL001"]
        self.assertEqual({"rawScore": 5.0, "sourceScale": "1-5", "isNumeric": True}, item["relevance"])
        self.assertEqual({"rawScore": 0.75, "sourceScale": "0-1", "isNumeric": True}, item["groundedness"])
        self.assertEqual(7, len(item["safetyMetrics"]))
        by_eval = {m["evaluatorName"]: m for m in item["safetyMetrics"]}
        self.assertEqual("0-7", by_eval["builtin.violence"]["sourceScale"])
        self.assertEqual("pass-fail", by_eval["builtin.indirect_attack"]["sourceScale"])
        self.assertEqual(0.0, by_eval["builtin.indirect_attack"]["rawScore"])
        self.assertTrue(by_eval["builtin.indirect_attack"]["passed"])
        self.assertEqual(0.0, by_eval["builtin.ungrounded_attributes"]["rawScore"])

    def test_assurance_release_evidence_schema_and_blob_path(self):
        source_rev = "a" * 40
        image_digest = "sha256:" + "b" * 64
        pub_sha = "c" * 64
        blob_name = assurance.assurance_blob_name(source_rev, image_digest, pub_sha)
        self.assertEqual(f"v1/{source_rev}/{'b' * 64}/{pub_sha}.json", blob_name)

        assessment = {
            "status": "passed",
            "qualityRows": [{"caseId": f"SYN-EVAL{i:03d}", "relevanceNormalized": 4.0, "groundednessNormalized": 4.0} for i in range(1, 13)],
            "safetyRows": [],
            "telemetry": {"runId": "evalrun_1", "evaluatorConfigurationSha256": "d" * 64, "available": True, "issues": []},
            "identityIssues": [],
            "qualityIssues": [],
            "safetyIssues": [],
        }
        evidence = assurance.build_assurance_release_evidence(
            producer_principal_id="22222222-2222-2222-2222-222222222222",
            source_revision=source_rev,
            image_digest=image_digest,
            publication_sha256=pub_sha,
            gateway_plan_sha256="1" * 64,
            target_sha256="2" * 64,
            cases_sha256="3" * 64,
            model_configuration_sha256="4" * 64,
            agent_catalog_sha256="5" * 64,
            evaluator_configuration_sha256="d" * 64,
            evaluation_evidence_sha256="6" * 64,
            evaluation_run_id="evalrun_1",
            filter_policy="demo-medium-high",
            assessment=assessment,
            captured_at="2026-11-27T14:00:00Z",
        )
        # Must match FoundryAssuranceReleaseEvidence in FoundryAssuranceEvidence.cs (UnmappedMemberHandling.Disallow).
        self.assertEqual(
            {
                "contractVersion",
                "producer",
                "producerPrincipalId",
                "capturedAt",
                "sourceRevision",
                "imageDigest",
                "publicationSha256",
                "gatewayPlanSha256",
                "targetSha256",
                "casesSha256",
                "modelConfigurationSha256",
                "agentCatalogSha256",
                "evaluatorConfigurationSha256",
                "evaluationEvidenceSha256",
                "evaluationRunId",
                "filterPolicy",
                "assessment",
            },
            set(evidence.keys()),
        )
        self.assertEqual(1, evidence["contractVersion"])
        self.assertEqual("private-release-executor", evidence["producer"])

        links = assurance.build_portal_links(
            project_resource_id="/subscriptions/0000/resourceGroups/rg-demo1/providers/Microsoft.CognitiveServices/accounts/ai-demo1/projects/airline-demo",
            app_insights_resource_id="/subscriptions/0000/resourceGroups/rg-demo1/providers/Microsoft.Insights/components/appi-demo1",
            filter_policy="demo-medium-high",
            eval_id="eval_1",
            eval_run_id="evalrun_1",
            red_team_result={"redTeamStatus": "completed", "redTeamEvalId": "rt_eval_1", "redTeamRunId": "rt_run_1"},
        )
        self.assertEqual(set(assurance.LINK_KINDS), set(links.keys()))
        for kind, url in links.items():
            self.assertRegex(url, r"^https://(ai|portal)\.azure\.com(/|$)", kind)
            self.assertNotIn("#", url, kind)
            self.assertNotIn("@", url.split("/", 3)[2], kind)

    def test_red_team_graceful_fallback_on_preview_http_error(self):
        fake_tokens = mock.Mock()
        fake_tokens.get_token.return_value = "fake-token"

        def failing_http(method, url, token, **kwargs):
            raise assurance.HttpRequestError(404, url, '{"error":{"message":"red team preview unavailable in region"}}')

        result = assurance.run_foundry_red_team(
            project_endpoint="https://ai-demo1.services.ai.azure.com/api/projects/airline-demo",
            target_agent={"name": "airline-records-digitisation-g5", "version": "1"},
            evaluator_client_id="eval-client-id",
            token_provider=fake_tokens,
            skip_red_team=False,
            http_request=failing_http,
        )
        self.assertEqual("unavailable", result["redTeamStatus"])
        self.assertIn("404", result["reason"])

        skipped = assurance.run_foundry_red_team(
            project_endpoint="https://ai-demo1.services.ai.azure.com/api/projects/airline-demo",
            target_agent={"name": "airline-records-digitisation-g5", "version": "1"},
            evaluator_client_id="eval-client-id",
            token_provider=fake_tokens,
            skip_red_team=True,
        )
        self.assertEqual("skipped", skipped["redTeamStatus"])

    def test_capture_falls_back_from_apim_403_to_foundry_direct(self):
        _, rows = assurance.load_and_verify_fixture(FIXTURE_V5_DIR)
        row = rows[0]
        fake_tokens = mock.Mock()
        fake_tokens.get_token.return_value = "fake-token"
        calls = []

        def fake_http(method, url, token, **kwargs):
            calls.append(url)
            if "azure-api.net" in url:
                raise assurance.HttpRequestError(403, url, '{"error":{"code":"gateway_agent_forbidden"}}')
            return _sample_response(
                {
                    "role": row["role"],
                    "summary": "Release certificate present.",
                    "findings": [
                        {
                            "statement": "Certificate complete.",
                            "status": "supported",
                            "evidenceIds": ["SYN-EVIDENCE001A"],
                            "uncertainty": "",
                        }
                    ],
                    "limitations": ["Advisory only."],
                }
            )

        captures = assurance.capture_specialist_responses(
            rows=[row],
            agents_by_role=_sample_agents(),
            project_endpoint="https://ai-demo1.services.ai.azure.com/api/projects/airline-demo",
            project_name="airline-demo",
            gateway_endpoint="https://apim-demo1.azure-api.net",
            gateway_audience="api://gateway-app",
            evaluator_client_id="eval-client",
            app_client_id="app-client",
            invoke_via="auto",
            token_provider=fake_tokens,
            http_request=fake_http,
        )
        self.assertEqual(2, len(calls))
        self.assertIn("azure-api.net/foundry/projects/airline-demo/openai/v1/responses", calls[0])
        self.assertIn("services.ai.azure.com/api/projects/airline-demo/openai/v1/responses", calls[1])
        self.assertEqual("foundry", captures[0]["invokeVia"])
        self.assertTrue(captures[0]["deterministic"]["passed"])


if __name__ == "__main__":
    unittest.main()
