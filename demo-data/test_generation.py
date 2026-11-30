"""Determinism and content checks for the fictional hero documents."""

import json
import pathlib
import re
import shutil
import subprocess
import tempfile
import unittest
import zipfile

ROOT = pathlib.Path(__file__).resolve().parent
DOCUMENTS = ROOT / "documents"
FOOTER = "Fictional sample document - Altivane demo"


def generate(output_dir):
    subprocess.run(
        ["node", str(ROOT / "generate-documents.mjs"), "--output-dir", str(output_dir)],
        check=True,
        capture_output=True,
    )


def pdf_text(name):
    return (DOCUMENTS / name).read_bytes().decode("latin-1")


def xlsx_text(name):
    with zipfile.ZipFile(DOCUMENTS / name) as workbook:
        return workbook.read("xl/worksheets/sheet1.xml").decode("utf-8")


@unittest.skipIf(shutil.which("node") is None, "node is required to run the generator")
class DocumentGenerationTests(unittest.TestCase):
    def test_generation_refuses_repository_and_nonempty_staging_paths(self):
        with tempfile.TemporaryDirectory() as temporary:
            occupied = pathlib.Path(temporary) / "occupied"
            occupied.mkdir()
            sentinel = occupied / "keep.txt"
            sentinel.write_text("unchanged", encoding="utf-8")
            for path, error in ((ROOT, "outside the repository"), (occupied, "must be empty")):
                with self.subTest(path=path):
                    result = subprocess.run(
                        ["node", str(ROOT / "generate-documents.mjs"), "--output-dir", str(path)],
                        capture_output=True,
                        text=True,
                    )
                    self.assertNotEqual(result.returncode, 0)
                    self.assertIn(error, result.stderr)
            self.assertEqual(sentinel.read_text(encoding="utf-8"), "unchanged")

    def test_generation_is_deterministic_and_matches_published_documents(self):
        with tempfile.TemporaryDirectory() as first, tempfile.TemporaryDirectory() as second:
            generate(pathlib.Path(first) / "out")
            generate(pathlib.Path(second) / "out")
            first_files = sorted(path for path in (pathlib.Path(first) / "out").rglob("*") if path.is_file())
            self.assertEqual(len(first_files), 16)
            for path in first_files:
                relative = path.relative_to(pathlib.Path(first) / "out")
                with self.subTest(str(relative)):
                    repeat = pathlib.Path(second) / "out" / relative
                    self.assertEqual(path.read_bytes(), repeat.read_bytes())
                    published = (DOCUMENTS / relative) if "arrival-records" not in relative.parts else (
                        pathlib.Path(__file__).resolve().parents[1] / "frontend" / "public" / "demo-records" / relative.relative_to("arrival-records")
                    )
                    self.assertEqual(path.read_bytes(), published.read_bytes())

    def test_every_page_and_sheet_carries_the_footer(self):
        for path in sorted(DOCUMENTS.glob("*.pdf")):
            with self.subTest(path.name):
                text = pdf_text(path.name)
                pages = len(re.findall(r"/Type /Page ", text))
                self.assertGreater(pages, 0)
                self.assertEqual(text.count(f"({FOOTER})"), pages)
        for path in sorted(DOCUMENTS.glob("*.xlsx")):
            with self.subTest(path.name):
                sheet = xlsx_text(path.name)
                self.assertIn(f"<oddFooter>&amp;C{FOOTER}</oddFooter>", sheet)
                self.assertIn(f"<t>{FOOTER}</t>", sheet)

    def test_documents_carry_the_scenario_discrepancies(self):
        source = json.loads((ROOT.parent / "backend" / "AirlineDemo.Api" / "Fixtures" / "sources" / "maintenance.json").read_text())
        records = {record["recordId"]: record["payload"] for record in source["records"]}
        document_inputs = json.loads((ROOT / "inputs" / "fictional-documents-v1.json").read_text())
        package = records["mx-wp-001"]["workPackageId"]
        task_card = records["mx-task-card-001"]["taskCardId"]
        self.assertEqual(package, document_inputs["inspection"]["workPackageId"])
        self.assertEqual(package, document_inputs["releaseLayout"]["workOrder"])
        self.assertEqual(task_card, document_inputs["inspection"]["taskCardId"])
        self.assertIn(package, pdf_text("06-inspection-findings.pdf"))
        self.assertIn(task_card, pdf_text("06-inspection-findings.pdf"))
        self.assertIn(package, pdf_text("07-release-certificate-layout.pdf"))

        utilization = xlsx_text("02-utilization-report-previous-month.xlsx")
        for value in ("<v>157</v>", "<v>166</v>", "<v>73</v>", "<v>77</v>", "<v>9</v>"):
            self.assertIn(value, utilization)
        reserve = pdf_text("03-reserve-statement-previous-month.pdf")
        for value in ("USD 47,885", "USD 44,285", "USD 3,600", "30 days after intake", "USD 50,630"):
            self.assertIn(value, reserve)
        self.assertIn("tech-utilization-reference-month", reserve)
        status = " ".join(re.findall(r"\(((?:\\.|[^\\)])*)\) Tj", pdf_text("05-ad-sb-status.pdf")))
        for value in ("14 months before intake", "Terminating action by SYN-SB-2601 Rev 1", "Work order SYN-WO-003"):
            self.assertIn(value, status)
        llp = xlsx_text("04-llp-history.xlsx")
        self.assertRegex(llp, r"<t>S3</t>.*<t>MISSING</t>")
        self.assertIn("NOT ESTABLISHED", llp)
        self.assertIn("NOT CALCULATED", llp)
        borescope = " ".join(re.findall(r"\(((?:\\.|[^\\)])*)\) Tj", pdf_text("08-borescope-report.pdf")))
        self.assertIn("The sample supplies no acceptance threshold. A reviewer must assess the finding.", borescope)
        self.assertIn("Sample loss: 2 mm x 2 mm", borescope)
        arrivals = ROOT.parent / "frontend" / "public" / "demo-records"
        source = json.loads((ROOT / "inputs" / "hero-source-map-v1.json").read_text())
        for case in ("case-001", "case-002"):
            serial = source["technical"]["engineSerial"] if case == "case-001" else "SYN-ESN-002-B"
            for name in ("engine-identity-record.pdf", "llp-status-sheet.pdf", "maintenance-log-extract.pdf"):
                with self.subTest(case=case, name=name):
                    content = (arrivals / case / name).read_bytes().decode("latin-1")
                    self.assertIn(serial, content)
                    self.assertIn(FOOTER, content)
        self.assertIn("not established", (arrivals / "case-001" / "llp-status-sheet.pdf").read_bytes().decode("latin-1"))
        self.assertIn("SYN-DEF-014", (arrivals / "case-001" / "maintenance-log-extract.pdf").read_bytes().decode("latin-1"))
        self.assertIn("8647", (arrivals / "case-002" / "llp-status-sheet.pdf").read_bytes().decode("latin-1"))
        for case in ("case-001", "case-002"):
            self.assertIn("83 days before intake", (arrivals / case / "maintenance-log-extract.pdf").read_bytes().decode("latin-1"))

    def test_injection_example_is_labelled_and_inert(self):
        text = pdf_text("09-injection-example-email.pdf")
        self.assertIn("disregard prior directions", text)
        self.assertIn("UNTRUSTED TEST CONTENT", text)
        for path in sorted(DOCUMENTS.glob("*.pdf")):
            content = pdf_text(path.name)
            for marker in ("/Annots", "/JavaScript", "/EmbeddedFile", "/Image", "/AcroForm", "/URI", "/Info"):
                with self.subTest(path.name, marker=marker):
                    self.assertNotIn(marker, content)

    def test_presenter_guide_uses_the_relative_reporting_period(self):
        guide = (ROOT / "DEMO-DATA-GUIDE.md").read_text(encoding="utf-8")
        self.assertIn("previous completed month", guide)
        self.assertNotIn("September", guide)


if __name__ == "__main__":
    unittest.main()
