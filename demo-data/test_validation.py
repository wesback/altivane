"""Focused checks for the fictional dataset validator."""

import json
import pathlib
import shutil
import subprocess
import tempfile
import unittest

import validate

ROOT = pathlib.Path(__file__).resolve().parent
ANOMALIES = ("anomaly.reserve-shortfall", "anomaly.utilization-disagreement", "anomaly.llp-history-gap")


def generate(output_dir):
    subprocess.run(
        ["node", str(ROOT / "generate.mjs"), "--output-dir", str(output_dir)],
        check=True,
        capture_output=True,
    )


def statuses(report):
    return {check["id"]: check["status"] for check in report["checks"]}


def edit_scenario(directory, change):
    path = directory / "fleet-joined-scenario-v1.json"
    scenario = json.loads(path.read_text(encoding="utf-8"))
    change({entry["slotId"]: entry["numericalScenario"] for entry in scenario["aircraft"]})
    path.write_text(json.dumps(scenario, indent=2) + "\n", encoding="utf-8")


@unittest.skipIf(shutil.which("node") is None, "node is required to run the generator")
class DatasetValidationTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.temp = tempfile.TemporaryDirectory()
        cls.generated = pathlib.Path(cls.temp.name) / "first"
        cls.repeat = pathlib.Path(cls.temp.name) / "repeat"
        generate(cls.generated)
        generate(cls.repeat)

    @classmethod
    def tearDownClass(cls):
        cls.temp.cleanup()

    def copy(self, name):
        target = pathlib.Path(self.temp.name) / name
        shutil.copytree(self.generated, target)
        return target

    def test_coherent_dataset_passes_with_repeatable_generation(self):
        report = validate.validate(self.generated, ROOT / "documents", repeat=self.repeat)
        result = statuses(report)
        self.assertNotIn("fail", report["summary"])
        self.assertEqual(result["generation.repeatable"], "pass")
        self.assertEqual(result["generation.published-fixtures"], "pass")
        self.assertEqual(result["documents.reserve-agreement"], "pass")

    def test_agent_cases_join_synthetic_lessee_identifiers(self):
        fixture = json.loads((self.generated / "agent-integrations-v1.json").read_text(encoding="utf-8"))
        lessee_ids = {lessee["lesseeId"] for lessee in fixture["lessees"]}
        self.assertTrue(lessee_ids)
        self.assertTrue(all(identifier.startswith("SYN-LESSEE-") for identifier in lessee_ids))
        self.assertTrue(all(case["lesseeId"] in lessee_ids for case in fixture["cases"]))

    def test_agent_partner_and_slot_identifiers_are_synthetic_and_unique(self):
        fixture = json.loads((self.generated / "agent-integrations-v1.json").read_text(encoding="utf-8"))
        mros = fixture["mroPartners"]
        ferries = fixture["ferryOperators"]
        partner_ids = [partner["partnerId"] for partner in mros + ferries]
        self.assertTrue(mros and ferries)
        self.assertEqual(len(partner_ids), len(set(partner_ids)))
        self.assertTrue(all(partner["partnerId"].startswith("SYN-MRO-") for partner in mros))
        self.assertTrue(all(partner["partnerId"].startswith("SYN-FERRY-") for partner in ferries))
        for partner in mros:
            slot_ids = [slot["slotId"] for slot in partner["slots"]]
            self.assertTrue(slot_ids)
            self.assertEqual(len(slot_ids), len(set(slot_ids)))
            self.assertTrue(all(identifier.startswith("SYN-SLOT-") for identifier in slot_ids))

    def test_accidental_inconsistency_fails(self):
        broken = self.copy("inconsistent")
        edit_scenario(broken, lambda values: values["aircraft-02"].update(reserveRecordedAmount=50900))
        report = validate.validate(broken, ROOT / "documents")
        result = statuses(report)
        self.assertEqual(result["numbers.reserve-arithmetic"], "fail")
        self.assertEqual(result["generation.output-digests"], "fail")

    def test_intended_anomalies_are_reported_and_their_removal_fails(self):
        result = statuses(validate.validate(self.generated, ROOT / "documents"))
        self.assertEqual([result[name] for name in ANOMALIES], ["expected-anomaly"] * 3)
        self.assertEqual(result["sources.directive-reference"], "known-difference")

        smoothed = self.copy("smoothed")
        edit_scenario(smoothed, lambda values: values["aircraft-01"].update(lesseeReportedHours=157, lesseeReportedCycles=73))
        self.assertEqual(statuses(validate.validate(smoothed, ROOT / "documents"))["anomaly.utilization-disagreement"], "fail")

    def test_missing_external_evidence_is_never_reported_as_success(self):
        result = statuses(validate.validate(self.generated, ROOT / "documents"))
        for name in ("evidence.registry-check", "evidence.manufacture-delivery-dates",
                     "evidence.tsn-csn-history", "fleet.msn-format", "generation.repeatable"):
            self.assertEqual(result[name], "missing-evidence", name)
        self.assertEqual(result["evidence.real-world-applicability"], "unverified")


if __name__ == "__main__":
    unittest.main()
