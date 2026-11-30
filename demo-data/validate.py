#!/usr/bin/env python3
"""Validate the fictional aircraft-lessor demo dataset.

Reads a generator output directory (``node demo-data/generate.mjs --output-dir <dir>``),
the published runtime fixtures and the published hero documents, then prints a JSON
report. The checks establish internal consistency of invented data only. A passing
check is synthetic plausibility, not operational validation, and real-world
applicability is always reported as unverified.

Statuses:
    pass               internally consistent
    expected-anomaly   an intended scenario discrepancy is present as designed
    known-difference   a recorded, accepted difference between sources
    missing-evidence   the dataset holds no evidence for this check
    unverified         needs external evidence the dataset cannot supply
    fail               an accidental inconsistency

Exit codes: 0 without failures, 1 with at least one failure, 2 for unusable input.
"""

import argparse
import hashlib
import json
import pathlib
import re
import sys
import zipfile
from calendar import monthrange
from datetime import date, timedelta

ROOT = pathlib.Path(__file__).resolve().parent
REPO = ROOT.parent
GENERATOR_VERSION = "18"
HERO_CASE = "case-001"
PERIOD = "MONTH:-1"
FOOTER = "Fictional sample document - Altivane demo"

PUBLISHED_PATHS = {
    "technical.json": "backend/AirlineDemo.Api/Fixtures/sources/technical.json",
    "finance.json": "backend/AirlineDemo.Api/Fixtures/sources/finance.json",
    "technical.manifest.json": "backend/AirlineDemo.Api/Fixtures/sources/technical.manifest.json",
    "maintenance.manifest.json": "backend/AirlineDemo.Api/Fixtures/sources/maintenance.manifest.json",
    "finance.manifest.json": "backend/AirlineDemo.Api/Fixtures/sources/finance.manifest.json",
    "records.manifest.json": "backend/AirlineDemo.Api/Fixtures/sources/records.manifest.json",
    "contracts.manifest.json": "backend/AirlineDemo.Api/Fixtures/sources/contracts.manifest.json",
    "agent-integrations-v1.json": "backend/AirlineDemo.Api/Agents/Fixtures/agent-integrations-v1.json",
    "aircraft-profiles.generated.json": "frontend/src/journey/aircraft-profiles.generated.json",
    "FICTIONAL_ENTITIES.md": "demo-data/FICTIONAL_ENTITIES.md",
}

# Engine families offered on each airframe family. Plausibility of the fictional
# pairing only; it does not establish applicability to any real aircraft.
ENGINE_OPTIONS = {
    "SYN-NB-100": {"SYN-ENG-100", "SYN-ENG-110"},
    "SYN-RJ-200": {"SYN-ENG-200"},
}

# Fictional mission assumption for the demo fleet: average flight length per cycle.
HOURS_PER_CYCLE_RANGE = (0.8, 3.5)

REGISTRATION_PATTERN = re.compile(r"^SYN-FLEET-\d{2}$")
SYNTHETIC_SERIAL_PATTERN = re.compile(r"^[A-Z]{2,4}-SYN-\d{3,6}$")


class InputError(Exception):
    pass


class Report:
    def __init__(self):
        self.checks = []

    def add(self, check_id, status, detail):
        self.checks.append({"id": check_id, "status": status, "detail": detail})

    def expect(self, check_id, condition, detail, failure_detail=None):
        self.add(check_id, "pass" if condition else "fail", detail if condition else failure_detail or detail)
        return condition

    def as_dict(self):
        summary = {}
        for check in self.checks:
            summary[check["status"]] = summary.get(check["status"], 0) + 1
        return {
            "schemaVersion": 1,
            "disclosure": (
                "Fictional demo data. Passing checks show internal consistency of invented values only; "
                "they are not operational, airworthiness or financial validation."
            ),
            "summary": dict(sorted(summary.items())),
            "checks": self.checks,
        }


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def load_json(path):
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as error:
        raise InputError(f"Cannot read {path.name}: {error}") from error


def resolve_date(value, anchor=None):
    anchor = anchor or date.today()
    if match := re.fullmatch(r"MONTH:(-?\d+)(?::(START|END))?", value):
        month_index = anchor.year * 12 + anchor.month - 1 + int(match.group(1))
        year, zero_month = divmod(month_index, 12)
        month = zero_month + 1
        return date(year, month, monthrange(year, month)[1] if match.group(2) == "END" else 1)
    if match := re.fullmatch(r"([+-])?P(?:(\d+)Y)?(?:(\d+)M)?(?:(\d+)D)?", value):
        direction = -1 if match.group(1) == "-" else 1
        years, months, days = (int(part or 0) for part in match.groups()[1:])
        month_index = anchor.year * 12 + anchor.month - 1 + direction * (years * 12 + months)
        year, zero_month = divmod(month_index, 12)
        month = zero_month + 1
        shifted = date(year, month, min(anchor.day, monthrange(year, month)[1]))
        return shifted + timedelta(days=direction * days)
    return date.fromisoformat(value)


def pdf_lines(path):
    text = path.read_bytes().decode("latin-1")
    return [
        re.sub(r"\\(.)", r"\1", raw)
        for raw in re.findall(r"\(((?:\\.|[^\\)])*)\) Tj", text)
    ]


def xlsx_cells(path):
    with zipfile.ZipFile(path) as workbook:
        sheet = workbook.read("xl/worksheets/sheet1.xml").decode("utf-8")
    rows = []
    for row in re.findall(r"<row[^>]*>(.*?)</row>", sheet, flags=re.S):
        cells = re.findall(r'<c r="([A-Z]+)\d+"[^>]*>.*?<(?:t|v)>([^<]*)</(?:t|v)>', row)
        if cells:
            rows.append(dict(cells))
    return rows


def money(value):
    return f"USD {value:,}"


def check_generation(report, generated, repeat):
    manifest = load_json(generated / "generation-manifest-v1.json")
    report.expect(
        "generation.version",
        manifest.get("generator", {}).get("version") == GENERATOR_VERSION,
        f"Generator version {GENERATOR_VERSION}.",
        f"Expected generator version {GENERATOR_VERSION}, found {manifest.get('generator', {}).get('version')}.",
    )
    mismatched = [
        output["path"]
        for output in manifest.get("outputs", [])
        if not (generated / output["path"]).is_file() or sha256(generated / output["path"]) != output["sha256"]
    ]
    report.expect(
        "generation.output-digests",
        not mismatched and manifest.get("outputs"),
        f"{len(manifest.get('outputs', []))} outputs match the generation manifest.",
        f"Outputs missing or not matching the manifest: {mismatched}.",
    )
    differing = [
        name for name, relative in PUBLISHED_PATHS.items()
        if not (generated / name).is_file() or (generated / name).read_bytes() != (REPO / relative).read_bytes()
    ]
    report.expect(
        "generation.published-fixtures",
        not differing,
        f"{len(PUBLISHED_PATHS)} published fixtures equal the generated outputs.",
        f"Published fixtures differ from generated outputs: {differing}.",
    )
    if repeat is None:
        report.add("generation.repeatable", "missing-evidence", "No repeat output directory was supplied.")
    else:
        names = sorted(path.name for path in generated.iterdir())
        repeat_names = sorted(path.name for path in repeat.iterdir())
        identical = names == repeat_names and all(
            (generated / name).read_bytes() == (repeat / name).read_bytes() for name in names
        )
        report.expect(
            "generation.repeatable",
            identical,
            f"A second generation produced {len(names)} byte-identical files.",
            "The repeat generation differs from the first.",
        )


def check_fleet(report, scenario, organizations, agent):
    aircraft = scenario["aircraft"]
    registrations = [entry["registration"] for entry in aircraft]
    report.expect(
        "fleet.registration-format",
        len(set(registrations)) == len(registrations) and all(REGISTRATION_PATTERN.match(r) for r in registrations),
        f"{len(registrations)} unique synthetic fleet labels.",
        f"Duplicate or malformed registrations: {registrations}.",
    )
    bad_pairs = [
        entry["registration"] for entry in aircraft
        if entry["engineFamily"] not in ENGINE_OPTIONS.get(entry["airframeFamily"], set())
    ]
    report.expect(
        "fleet.airframe-engine-pairing",
        not bad_pairs,
        "Each airframe family carries an engine family offered for it (family-level plausibility only).",
        f"Implausible airframe and engine pairings: {bad_pairs}.",
    )
    lessees = {entry["slotId"]: entry["displayName"] for entry in organizations["lessees"]}
    mros = {entry["slotId"] for entry in organizations["mros"]}
    broken = [
        entry["slotId"] for entry in aircraft
        if entry["lesseeSlotId"] not in lessees
        or entry["lessee"]["displayName"] != lessees[entry["lesseeSlotId"]]
        or entry["mroSlotId"] not in mros
        or entry["numericalScenario"]["aircraftSlotId"] != entry["slotId"]
    ]
    report.expect(
        "fleet.slot-joins",
        not broken,
        "Lessee, MRO and numerical scenario slots join for every aircraft.",
        f"Broken slot joins: {broken}.",
    )
    mapped = [entry for entry in aircraft if entry["sourceMap"]["status"] != "not-mapped"]
    report.expect(
        "fleet.case-scope",
        [entry["caseId"] for entry in mapped] == [HERO_CASE]
        and all(entry["caseId"] is None for entry in aircraft if entry not in mapped)
        and not any(entry["sourceMap"].get("physicalIdentityVerified") for entry in aircraft),
        f"Only the hero maps to {HERO_CASE}; no physical identity join is claimed.",
        "Case mapping or physical identity claims are inconsistent.",
    )
    published = {entry["registration"]: entry.get("caseId") for entry in agent.get("fleet", [])}
    expected = {entry["registration"]: entry["caseId"] for entry in aircraft}
    report.expect(
        "fleet.api-agreement",
        published == expected,
        "The agent fleet lists the same registrations and case links as the scenario.",
        f"Agent fleet {published} differs from scenario {expected}.",
    )
    serials = [entry["sourceMap"]["map"]["technical"]["engineSerial"] for entry in mapped]
    report.expect(
        "fleet.esn-format",
        bool(serials) and all(SYNTHETIC_SERIAL_PATTERN.match(serial) for serial in serials),
        f"Mapped engine serials {serials} carry the SYN marker.",
        f"Mapped engine serials lack the SYN marker: {serials}.",
    )
    report.add(
        "fleet.msn-format",
        "missing-evidence",
        "The scenario holds no manufacturer serial numbers and no engine serials for non-hero aircraft.",
    )


def check_numbers(report, scenario):
    inconsistent, outside, llp_errors, mismatched = [], [], [], []
    hero = None
    for entry in scenario["aircraft"]:
        values = entry["numericalScenario"]
        slot = entry["slotId"]
        if values["reserveRate"] * values["technicalHours"] != values["reserveRecordedAmount"]:
            inconsistent.append(slot)
        if values["reserveCollectedAmount"] > values["reserveRecordedAmount"]:
            inconsistent.append(slot)
        ratio = values["technicalHours"] / values["technicalCycles"]
        if not HOURS_PER_CYCLE_RANGE[0] <= ratio <= HOURS_PER_CYCLE_RANGE[1]:
            outside.append(f"{slot} {ratio:.2f}")
        llp = values["llp"]
        if llp["historyStatus"] == "complete":
            if llp["cyclesSinceNew"] + llp["remainingCycles"] != llp["fictionalCycleLimit"]:
                llp_errors.append(slot)
        elif llp["cyclesSinceNew"] is not None or llp["remainingCycles"] is not None:
            llp_errors.append(slot)
        if llp["limitProvenance"] != "illustrative-not-sourced":
            llp_errors.append(slot)
        if entry["caseId"] == HERO_CASE:
            hero = values
        elif (values["lesseeReportedHours"], values["lesseeReportedCycles"]) != (
            values["technicalHours"], values["technicalCycles"]
        ) or values["reserveCollectedAmount"] != values["reserveRecordedAmount"] or llp["historyStatus"] != "complete":
            mismatched.append(slot)
    report.expect(
        "numbers.reserve-arithmetic",
        not inconsistent,
        "Recorded reserve equals rate times technical hours and collected never exceeds recorded.",
        f"Reserve arithmetic is inconsistent for {sorted(set(inconsistent))}.",
    )
    report.expect(
        "numbers.hours-per-cycle",
        not outside,
        f"Hours per cycle stay within the fictional mission assumption {HOURS_PER_CYCLE_RANGE}.",
        f"Hours per cycle outside the fictional mission assumption: {outside}.",
    )
    report.expect(
        "numbers.llp-arithmetic",
        not llp_errors,
        "Remaining cycles equal the illustrative limit minus cycles since new (scenario arithmetic only); "
        "unknown history leaves both null.",
        f"LLP arithmetic or provenance is inconsistent for {sorted(set(llp_errors))}.",
    )
    report.expect(
        "numbers.non-hero-coherent",
        not mismatched,
        "Non-hero aircraft carry no unintended discrepancies.",
        f"Unintended discrepancies on non-hero aircraft: {mismatched}.",
    )
    if hero is None:
        raise InputError(f"The scenario has no {HERO_CASE} aircraft.")
    return hero


def single(records, predicate):
    matches = [record for record in records if predicate(record)]
    return matches[0] if len(matches) == 1 else None, len(matches)


def check_sources(report, hero, technical, finance):
    tech = [r for r in technical["records"] if r["caseId"] == HERO_CASE]
    fin = [r for r in finance["records"] if r["caseId"] == HERO_CASE]
    utilization, count = single(
        tech,
        lambda r: r["kind"] == "utilization"
        and r["payload"]["periodStart"] == f"{PERIOD}:START",
    )
    report.expect(
        "sources.single-utilization",
        utilization is not None,
        f"Exactly one {PERIOD} utilization record (mirrors MR-05).",
        f"Found {count} {PERIOD} utilization records.",
    )
    ledger, count = single(fin, lambda r: r["kind"] == "maintenance_reserve" and r["payload"].get("period") == PERIOD)
    report.expect(
        "sources.single-ledger",
        ledger is not None,
        f"Exactly one {PERIOD} reserve ledger (mirrors MR-00).",
        f"Found {count} {PERIOD} reserve ledgers.",
    )
    period_start = resolve_date(f"{PERIOD}:START")
    in_force = [
        r for r in fin
        if r["kind"] == "maintenance_reserve" and r["payload"].get("rateBasis") == "per_flight_hour"
        and "effectiveFrom" in r["payload"] and resolve_date(r["payload"]["effectiveFrom"]) <= period_start
    ]
    latest = max((resolve_date(r["payload"]["effectiveFrom"]) for r in in_force), default=None)
    rates = [r for r in in_force if resolve_date(r["payload"]["effectiveFrom"]) == latest]
    report.expect(
        "sources.single-rate",
        len(rates) == 1 and ledger is not None and rates[0]["payload"]["rate"] == ledger["payload"]["rate"],
        "Exactly one hourly rate is in force for the period and it agrees with the ledger (mirrors MR-04).",
        "The hourly rate in force is missing, ambiguous or disagrees with the ledger.",
    )
    if utilization is None or ledger is None or len(rates) != 1:
        return
    hours = float(utilization["payload"]["hours"])
    cycles = int(utilization["payload"]["cycles"])
    rate = float(rates[0]["payload"]["rate"])
    recorded = float(ledger["payload"]["recordedAmount"])
    collected = float(ledger["payload"]["collectedAmount"])
    report.expect(
        "sources.match-scenario",
        (hours, cycles, rate, recorded, collected, ledger["payload"]["dueDate"])
        == (hero["technicalHours"], hero["technicalCycles"], hero["reserveRate"],
            hero["reserveRecordedAmount"], hero["reserveCollectedAmount"], hero["reserveDueDate"]),
        "Technical and finance fixtures carry the scenario hours, cycles, rate, amounts and due date.",
        "Technical or finance fixture values differ from the scenario.",
    )
    report.expect(
        "sources.accrual",
        hours * rate == recorded,
        f"Accrual {hours:g} FH x USD {rate:g} = {money(int(recorded))}.",
        f"Accrual {hours:g} x {rate:g} does not equal recorded {recorded:g}.",
    )
    end = resolve_date(utilization["payload"]["periodEnd"])
    report.expect(
        "sources.chronology",
        period_start <= end < resolve_date(ledger["asOf"]) <= resolve_date(ledger["payload"]["dueDate"]),
        "Utilization period, ledger date and due date run in order.",
        "Utilization period, ledger date and due date are out of order.",
    )
    if collected < recorded:
        report.add(
            "anomaly.reserve-shortfall",
            "expected-anomaly",
            f"Collected {money(int(collected))} against recorded {money(int(recorded))}: "
            f"{money(int(recorded - collected))} outstanding by {ledger['payload']['dueDate']}.",
        )
    else:
        report.add("anomaly.reserve-shortfall", "fail", "The intended reserve shortfall is missing.")
    reported = (hero["lesseeReportedHours"], hero["lesseeReportedCycles"])
    if reported != (hours, cycles):
        report.add(
            "anomaly.utilization-disagreement",
            "expected-anomaly",
            f"Lessee reports {reported[0]} FH / {reported[1]} FC against technical {hours:g} FH / {cycles} FC.",
        )
    else:
        report.add("anomaly.utilization-disagreement", "fail", "The intended utilization disagreement is missing.")
    directives = sorted({r["payload"]["directive"] for r in tech if r["kind"] == "airworthiness_status"})
    if directives == [hero["adReference"]]:
        report.add("sources.directive-reference", "pass", "Technical fixture and scenario cite the same directive.")
    else:
        report.add(
            "sources.directive-reference",
            "known-difference",
            f"Technical fixture cites {directives}; the scenario and documents cite {hero['adReference']}. "
            "Recorded difference: the legacy reference is not in the fictional register.",
        )


def check_documents(report, documents, hero):
    manifest_path = documents / "documents-manifest-v1.json"
    manifest = load_json(manifest_path)
    outputs = manifest.get("outputs", [])
    def output_path(name):
        prefix = "arrival-records/"
        if name.startswith(prefix):
            return REPO / "frontend" / "public" / "demo-records" / name[len(prefix):]
        return documents / name

    mismatched = [
        o["path"] for o in outputs
        if not output_path(o["path"]).is_file() or sha256(output_path(o["path"])) != o["sha256"]
    ]
    report.expect(
        "documents.digests",
        len(outputs) == 15 and not mismatched,
        "Fifteen reference and intake documents match the documents manifest.",
        f"Documents missing or not matching the manifest: {mismatched or len(outputs)}.",
    )
    if mismatched:
        return
    reserve = "\n".join(pdf_lines(documents / "03-reserve-statement-previous-month.pdf"))
    outstanding = hero["reserveRecordedAmount"] - hero["reserveCollectedAmount"]
    expected_reserve = [
        f"{hero['technicalHours']} FH x USD {hero['reserveRate']} = {money(hero['reserveRecordedAmount'])}",
        f"After {money(hero['reserveCollectedAmount'])} collected,",
        f"{money(outstanding)} remains due",
        f"{hero['reserveDueDate'][2:-1]} days after intake",
    ]
    missing = [text for text in expected_reserve if text not in reserve]
    report.expect(
        "documents.reserve-agreement",
        not missing,
        "The reserve statement agrees with the finance ledger and the scenario.",
        f"The reserve statement lacks: {missing}.",
    )
    utilization = {row.get("A"): row for row in xlsx_cells(documents / "02-utilization-report-previous-month.xlsx")}
    lessee_row = utilization.get("Lessee monthly report", {})
    technical_row = utilization.get("Lessor technical record", {})
    report.expect(
        "documents.utilization-agreement",
        (lessee_row.get("C"), lessee_row.get("D")) == (str(hero["lesseeReportedHours"]), str(hero["lesseeReportedCycles"]))
        and (technical_row.get("C"), technical_row.get("D")) == (str(hero["technicalHours"]), str(hero["technicalCycles"])),
        "The utilization workbook carries the lessee and technical figures.",
        f"The utilization workbook rows differ: {lessee_row}, {technical_row}.",
    )
    ad_sb = "\n".join(pdf_lines(documents / "05-ad-sb-status.pdf"))
    report.expect(
        "documents.ad-sb-references",
        hero["adReference"] in ad_sb and hero["sbReference"] in ad_sb,
        f"The AD/SB status cites {hero['adReference']} and {hero['sbReference']}.",
        "The AD/SB status lacks the scenario references.",
    )
    llp_rows = xlsx_cells(documents / "04-llp-history.xlsx")
    segments = [row for row in llp_rows if re.fullmatch(r"S\d+", row.get("A", ""))]
    contiguous = bool(segments) and all(a["B"] != a["C"] for a in segments)
    signed = [int(row["F"]) for row in segments if row.get("G") == "SIGNED"]
    running = [sum(signed[: index + 1]) for index in range(len(signed))]
    totals = {row.get("A"): row.get("F") for row in llp_rows}
    report.expect(
        "documents.llp-chronology",
        bool(segments) and contiguous and all(count >= 0 for count in signed)
        and running == sorted(running)
        and totals.get("Signed cycles on record") == str(sum(signed)),
        f"{len(segments)} LLP segments are contiguous; signed cycles accumulate monotonically to {sum(signed)}.",
        "LLP segments overlap or leave gaps, or the signed total disagrees.",
    )
    unsigned = [row["A"] for row in segments if row.get("G") != "SIGNED"]
    if (
        hero["llp"]["historyStatus"] == "missing-signed-history" and unsigned
        and totals.get("Cycles since new") == "NOT ESTABLISHED"
        and totals.get("Remaining cycles") == "NOT CALCULATED"
    ):
        report.add(
            "anomaly.llp-history-gap",
            "expected-anomaly",
            f"Segment {', '.join(unsigned)} has no signed trace; cycles since new and remaining cycles are withheld.",
        )
    else:
        report.add("anomaly.llp-history-gap", "fail", "The intended LLP history gap is missing or computed.")
    lease = "\n".join(pdf_lines(documents / "01-lease-summary.pdf"))
    term = re.search(r"Term\s+(.+?) to (.+?) \(\d+ months\)", lease)
    if term and segments:
        report.expect(
            "documents.lease-chronology",
            "before intake" in term.group(1) and "after intake" in term.group(2)
            and "before intake" in segments[0]["B"],
            "Engine build precedes the lease start; the reporting period and due date fall inside the lease term.",
            "Engine build, lease term, reporting period and due date are out of order.",
        )
    else:
        report.add("documents.lease-chronology", "fail", "The lease term or LLP segments could not be read.")
    unlabelled = [
        path.name for path in sorted(documents.glob("*.pdf")) if FOOTER not in pdf_lines(path)
    ]
    report.expect(
        "documents.fictional-label",
        not unlabelled,
        "Every PDF carries the fictional footer.",
        f"PDFs without the fictional footer: {unlabelled}.",
    )


def check_external(report, registry_evidence, registrations):
    report.add(
        "evidence.manufacture-delivery-dates",
        "missing-evidence",
        "The dataset holds no manufacture or delivery dates; airframe age is not established.",
    )
    report.add(
        "evidence.tsn-csn-history",
        "missing-evidence",
        "No airframe or engine TSN/CSN series exists; only the hero LLP signed segments can be checked.",
    )
    if registry_evidence is None:
        report.add("evidence.registry-check", "missing-evidence", "No registry-check evidence file was supplied.")
    else:
        evidence = load_json(registry_evidence)
        results = evidence.get("results", [])
        clear = len(results) >= len(registrations) and all(
            r.get("queryIncluded") and r.get("httpStatus") == 200 and r.get("recordCount") == 0 for r in results
        )
        report.add(
            "evidence.registry-check",
            "unverified" if clear else "fail",
            (
                f"{evidence.get('registry')} returned no records for {len(results)} candidates on "
                f"{evidence.get('checkedDateUtc')}. A point-in-time no-match does not guarantee the marks stay unused."
            ) if clear else "Registry-check evidence is incomplete or reports a match.",
        )
    report.add(
        "evidence.real-world-applicability",
        "unverified",
        "Figures, limits and directive references are fictional; applicability to real aircraft is not established.",
    )


def validate(generated, documents, registry_evidence=None, repeat=None):
    report = Report()
    check_generation(report, generated, repeat)
    scenario = load_json(generated / "fleet-joined-scenario-v1.json")
    organizations = load_json(ROOT / "inputs" / "fictional-organizations-v2.json")
    agent = load_json(generated / "agent-integrations-v1.json")
    check_fleet(report, scenario, organizations, agent)
    hero = check_numbers(report, scenario)
    check_sources(report, hero, load_json(generated / "technical.json"), load_json(generated / "finance.json"))
    check_documents(report, documents, hero)
    check_external(report, registry_evidence, [entry["registration"] for entry in scenario["aircraft"]])
    return report.as_dict()


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--generated", required=True, type=pathlib.Path, help="generate.mjs output directory")
    parser.add_argument("--documents", type=pathlib.Path, default=ROOT / "documents")
    parser.add_argument("--repeat", type=pathlib.Path, help="second generate.mjs output directory")
    parser.add_argument("--registry-evidence", type=pathlib.Path, help="registration-check evidence JSON")
    args = parser.parse_args(argv)
    try:
        result = validate(args.generated, args.documents, args.registry_evidence, args.repeat)
    except (InputError, KeyError, TypeError, ValueError, OSError, zipfile.BadZipFile) as error:
        print(json.dumps({"error": str(error)}), file=sys.stderr)
        return 2
    print(json.dumps(result, indent=2))
    return 1 if result["summary"].get("fail") else 0


if __name__ == "__main__":
    sys.exit(main())
