#!/usr/bin/env node

import { createHash } from "node:crypto";
import { lstat, mkdir, realpath, readdir, readFile, writeFile } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";

const scriptDirectory = path.dirname(fileURLToPath(import.meta.url));
const repositoryRoot = path.resolve(scriptDirectory, "..");
const generatorVersion = "18";
const seed = "aircraft-lessor-data-realism-v1";
const sourceFixtureVersion = "1.1.7";
const sourceIds = ["technical", "maintenance", "finance", "records", "contracts"];

const inputPaths = {
  fleet: "demo-data/inputs/fleet-scenario-v1.json",
  people: "demo-data/inputs/fictional-people-v1.json",
  organizations: "demo-data/inputs/fictional-organizations-v2.json",
  numericalScenario: "demo-data/inputs/fictional-numerical-scenario-v2.json",
  heroSourceMap: "demo-data/inputs/hero-source-map-v1.json",
  technicalBaseline: "demo-data/inputs/legacy-source-fixtures/technical-v1.json",
  financeBaseline: "demo-data/inputs/legacy-source-fixtures/finance-v1.json",
  agentBaseline: "demo-data/inputs/legacy-source-fixtures/agent-integrations-v1.json",
  technicalManifestBaseline: "demo-data/inputs/legacy-source-fixtures/technical-manifest-v1.json",
  maintenanceManifestBaseline: "demo-data/inputs/legacy-source-fixtures/maintenance-manifest-v1.json",
  financeManifestBaseline: "demo-data/inputs/legacy-source-fixtures/finance-manifest-v1.json",
  recordsManifestBaseline: "demo-data/inputs/legacy-source-fixtures/records-manifest-v1.json",
  contractsManifestBaseline: "demo-data/inputs/legacy-source-fixtures/contracts-manifest-v1.json",
};

const outputName = "fleet-joined-scenario-v1.json";
const manifestName = "generation-manifest-v1.json";
const technicalOutputName = "technical.json";
const financeOutputName = "finance.json";
const agentOutputName = "agent-integrations-v1.json";
const aircraftProfilesOutputName = "aircraft-profiles.generated.json";
const entitiesOutputName = "FICTIONAL_ENTITIES.md";
const expectedInputDigests = {
  fleet: "b53528aad1c9787ea935d2b0b80a79ac69c5d351984045d944a3acc1a7ad660b",
  people: "ffcb9d71313ba952d44ffc9abf4f52ef80804dd0d5ca6d742c8f4b1650845001",
  organizations: "6f6f81162164e85ae45626917258a2b0e7648576df33a351b2f6eae821ddd2c9",
  numericalScenario: "16553124639b23a8c3931d0ce289231acbfe0b58510edfe1bf1a1cd1906f018e",
  heroSourceMap: "d119df31bfa337dfc7b96a7cfbf34c15a4714429e2828e3584e7997b2d30ab83",
  technicalBaseline: "b9635b45d12f0647d45177e8530dbde1672cf153aaee37f193a8f90a25fd3413",
  financeBaseline: "95fd1fee955cb373e4b976afcdf9b7fb089ad90e397155d48a89df5e3f12be36",
  agentBaseline: "f7d4936ed26958c567cf5252e9f18853342bc50dd7d5622b3a057f2b73a7318b",
  technicalManifestBaseline: "d892b2834c7d98879d2e7d19a8ae7e647bd25f2ebe370a90f13ac45a7420327c",
  maintenanceManifestBaseline: "976866d4caa9cd27676bebd9af3fdf75b889a6b08613af25f57775000aa8d828",
  financeManifestBaseline: "f453da3b31170a6daed0a4a0d805699868fe85ffd6068204e63bf2e7803a8d67",
  recordsManifestBaseline: "2dea903f6abf99f954fc36f75a0ac5c948b37804028307c82240e5de3e7dd6d6",
  contractsManifestBaseline: "f94fff20e0d85d447053be136d84a8aae3e9525b6ddae1304b8e919cea559aca",
};

// Unchanged source fixtures whose current digests the regenerated manifests must keep.
const unchangedFixtureDigests = {
  maintenance: "6335a848e25b92e17e0baa75bae2851fd883b1d9d0b633498227cc6cc9ed2ccf",
  records: "e0f529d148699e17f5eb9d68ff51160809b33b8fd3a6a22c716c6c27b7902920",
  contracts: "736a06f060530808868a274d64e42db8ad83610f2090d47ec7e1b8d4eae15e84",
};

const heroAgentProfile = {
  returnDate: "+P22D",
  currentLocation: "SYN-BASE-NORTH",
  redeliveryLocation: "SYN-HUB-WEST",
  agentLesseeId: "SYN-LESSEE-A",
  holdoverCostPerDay: 8500,
  manufacturer: "Fictional Aero",
  model: "SYN-NB-100",
  msn: "MSN SYN-MSN-001",
  engines: "2 × SYN-ENG-100",
  nextLessee: "Pending assignment",
  seats: 172,
};

async function parseOutputDirectory(args) {
  if (args.length !== 2 || args[0] !== "--output-dir" || !args[1]) {
    throw new Error("Usage: node demo-data/generate.mjs --output-dir <staging-directory>");
  }

  const outputDirectory = path.resolve(args[1]);
  let existingAncestor = outputDirectory;
  while (true) {
    try {
      await lstat(existingAncestor);
      break;
    } catch (error) {
      if (error.code !== "ENOENT") {
        throw error;
      }
      const parent = path.dirname(existingAncestor);
      if (parent === existingAncestor) {
        throw new Error("Could not resolve a parent directory for the staging path.");
      }
      existingAncestor = parent;
    }
  }

  const resolvedAncestor = await realpath(existingAncestor);
  const resolvedOutputDirectory = path.resolve(
    resolvedAncestor,
    path.relative(existingAncestor, outputDirectory),
  );
  const isUnder = (directory) =>
    resolvedOutputDirectory === directory || resolvedOutputDirectory.startsWith(`${directory}${path.sep}`);
  const isOutsideRepository = !isUnder(repositoryRoot);

  if (!isOutsideRepository) {
    throw new Error("The staging directory must be outside the repository.");
  }

  return outputDirectory;
}

function digest(bytes) {
  return createHash("sha256").update(bytes).digest("hex");
}

async function loadJson(relativePath) {
  const absolutePath = path.resolve(repositoryRoot, relativePath);
  const bytes = await readFile(absolutePath);
  const text = bytes.toString("utf8");
  return {
    value: JSON.parse(text),
    text,
    sha256: digest(bytes),
  };
}

function requireUnique(items, key, label) {
  const values = items.map((item) => item[key]);
  if (values.some((value) => typeof value !== "string" || value.length === 0)
      || new Set(values).size !== values.length) {
    throw new Error(`${label} must contain unique non-empty ${key} values.`);
  }
}

function validateInputs({ fleet, people, organizations, numericalScenario, heroSourceMap }) {
  if (numericalScenario.reportingPeriod !== "MONTH:-1") {
    throw new Error("The reporting period must be relative to the completed month before intake.");
  }
  if (!Array.isArray(fleet.aircraft) || fleet.aircraft.length < 8 || fleet.aircraft.length > 15) {
    throw new Error("The fleet must contain between 8 and 15 aircraft.");
  }
  if (!Array.isArray(people.people) || !Array.isArray(organizations.lessees)
      || !Array.isArray(organizations.mros) || !Array.isArray(numericalScenario.values)) {
    throw new Error("People, organization and numerical-scenario input arrays are required.");
  }
  requireUnique(fleet.aircraft, "slotId", "fleet aircraft");
  requireUnique(people.people, "personId", "fictional people");
  requireUnique(organizations.lessees, "slotId", "fictional lessees");
  requireUnique(organizations.mros, "slotId", "fictional MROs");
  requireUnique(numericalScenario.values, "aircraftSlotId", "numerical scenario");

  const fleetSlots = new Set(fleet.aircraft.map((aircraft) => aircraft.slotId));
  const valueSlots = new Set(numericalScenario.values.map((item) => item.aircraftSlotId));
  if (fleetSlots.size !== valueSlots.size || [...fleetSlots].some((slot) => !valueSlots.has(slot))) {
    throw new Error("Numerical scenario entries must cover every fleet aircraft exactly once.");
  }

  const lesseeSlots = new Set(organizations.lessees.map((lessee) => lessee.slotId));
  const mroSlots = new Set(organizations.mros.map((mro) => mro.slotId));
  for (const aircraft of fleet.aircraft) {
    if (!lesseeSlots.has(aircraft.lesseeSlotId) || !mroSlots.has(aircraft.mroSlotId)) {
      throw new Error(`Aircraft ${aircraft.slotId} refers to an unknown lessee or MRO slot.`);
    }

    const scenario = numericalScenario.values.find((item) => item.aircraftSlotId === aircraft.slotId);
    if (!scenario.referenceOnly || scenario.technicalHours <= 0 || scenario.technicalCycles <= 0
        || scenario.lesseeReportedHours <= 0 || scenario.lesseeReportedCycles <= 0
        || scenario.reserveCurrency !== "USD" || scenario.reserveRateBasis !== "USD/FH") {
      throw new Error(`Aircraft ${aircraft.slotId} has invalid reference values.`);
    }

    const expectedReserve = scenario.technicalHours * scenario.reserveRate;
    if (expectedReserve !== Math.round(expectedReserve * 100) / 100) {
      throw new Error(`Aircraft ${aircraft.slotId} has reserve arithmetic beyond two decimal places.`);
    }

    if (scenario.llp.limitProvenance !== "illustrative-not-sourced") {
      throw new Error(`Aircraft ${aircraft.slotId} must label its LLP limit illustrative and not sourced.`);
    }
    if (scenario.reserveRecordedAmount !== expectedReserve
        || scenario.reserveCollectedAmount < 0
        || scenario.reserveCollectedAmount > scenario.reserveRecordedAmount
        || !/^[+-]?P\d+D$/.test(scenario.reserveDueDate ?? "")) {
      throw new Error(`Aircraft ${aircraft.slotId} has inconsistent reference reserve ledger values.`);
    }

    if (scenario.llp.historyStatus === "missing-signed-history") {
      if (scenario.llp.cyclesSinceNew !== null || scenario.llp.remainingCycles !== null) {
        throw new Error(`Aircraft ${aircraft.slotId} must not report remaining cycles without signed history.`);
      }
    } else if (scenario.llp.historyStatus === "complete"
        && scenario.llp.remainingCycles !== scenario.llp.fictionalCycleLimit - scenario.llp.cyclesSinceNew) {
      throw new Error(`Aircraft ${aircraft.slotId} has inconsistent reference LLP arithmetic.`);
    }
  }

  const heroAircraft = fleet.aircraft.filter((aircraft) => aircraft.caseId === heroSourceMap.caseId);
  if (heroAircraft.length !== 1 || heroAircraft[0].lifecycleCategory !== "redelivery-due") {
    throw new Error("The source-map case must identify a fleet aircraft.");
  }
  if (!numericalScenario.scenarioNotice.includes("Invented")) {
    throw new Error("The numerical scenario must disclose that its values are invented.");
  }
}

function stableScenarioId(inputDigests) {
  const material = `${seed}\n${Object.keys(inputDigests).sort().map((key) => `${key}:${inputDigests[key]}`).join("\n")}`;
  return createHash("sha256").update(material).digest("hex").slice(0, 16);
}

function buildJoinedScenario({ fleet, people, organizations, numericalScenario, heroSourceMap }, inputDigests) {
  const lessees = new Map(organizations.lessees.map((lessee) => [lessee.slotId, lessee]));
  const mros = new Map(organizations.mros.map((mro) => [mro.slotId, mro]));
  const scenarioValues = new Map(numericalScenario.values.map((item) => [item.aircraftSlotId, item]));

  return {
    schemaVersion: 1,
    synthetic: true,
    scenarioId: stableScenarioId(inputDigests),
    scenarioNotice: numericalScenario.scenarioNotice,
    reportingPeriod: numericalScenario.reportingPeriod,
    aircraft: fleet.aircraft.map((aircraft) => {
      const sourceMap = aircraft.caseId === heroSourceMap.caseId
        ? {
          status: "case-scoped-reference-only",
          physicalIdentityVerified: false,
          map: heroSourceMap,
        }

        : {
          status: "not-mapped",
          physicalIdentityVerified: false,
          reason: "No non-hero source coverage is claimed by this scenario bundle.",
        };

      return {
        ...aircraft,
        lessee: lessees.get(aircraft.lesseeSlotId),
        mro: mros.get(aircraft.mroSlotId),
        numericalScenario: scenarioValues.get(aircraft.slotId),
        sourceMap,
      };
    }),
    fictionalPeople: people.people,
    limitations: [
      "The data establishes internal workflow consistency only.",
      "The hero source map shares a case scope but does not prove a physical identity join.",
      "Numerical checks do not establish aircraft applicability or approved limits.",
      "Only the hero has a source map; no non-hero source-system coverage is claimed.",
    ],
  };
}

function buildClientAircraftProfiles(agentFixture) {
  const byId = new Map(agentFixture.value.cases.map((item) => [item.caseId, item]));
  const lessees = new Map(agentFixture.value.lessees.map((lessee) => [lessee.lesseeId, lessee.name]));
  return Object.fromEntries([...byId.values()].map((item) => {
    const offset = /^\+P(\d+)D$/.exec(item.returnDate)?.[1];
    if (!offset || !item.manufacturer || !item.model || !item.msn || !item.engines || !item.seats) {
      throw new Error(`Aircraft profile fields are incomplete for ${item.caseId}.`);
    }
    return [item.caseId, {
      caseId: item.caseId,
      manufacturer: item.manufacturer,
      model: item.model,
      category: item.category,
      registration: item.aircraft,
      msn: item.msn,
      engines: item.engines,
      outgoingLessee: lessees.get(item.lesseeId) ?? item.lesseeId,
      nextLessee: item.nextLessee,
      returnOffsetDays: Number(offset),
      seats: item.seats,
    }];
  }));
}

function buildTechnicalFixture(baseline, fleet, numericalScenario, heroSourceMap) {
  if (baseline.sourceId !== "technical" || !Array.isArray(baseline.records)) {
    throw new Error("The technical baseline must be a technical source fixture.");
  }

  if (numericalScenario.reportingPeriod !== "MONTH:-1") {
    throw new Error("The reporting period must be MONTH:-1.");
  }
  const periodStart = "MONTH:-1:START";
  const periodEnd = "MONTH:-1:END";
  const heroAircraft = fleet.aircraft.find((aircraft) => aircraft.caseId === heroSourceMap.caseId);
  const heroScenario = numericalScenario.values.find((value) => value.aircraftSlotId === heroAircraft?.slotId);
  if (!heroAircraft || !heroScenario) {
    throw new Error("The hero technical scenario is missing.");
  }

  const matches = baseline.records.filter((record) =>
    record.caseId === heroSourceMap.caseId
    && record.kind === "utilization"
    && record.payload?.periodStart === periodStart
    && record.payload?.periodEnd === periodEnd,
  );
  if (matches.length !== 1) {
    throw new Error("The hero technical baseline must contain one utilization record for the reporting period.");
  }

  const target = matches[0];
  if (!heroSourceMap.sources?.technical?.recordIds?.includes(target.recordId)
      || target.synthetic !== true
      || !Number.isInteger(target.recordVersion)
      || target.recordVersion < 1) {
    throw new Error("The hero technical utilization record does not match the source map or fixture contract.");
  }

  return {
    ...baseline,
    records: baseline.records.map((record) => record === target
      ? {
        ...record,
        recordVersion: record.recordVersion + 1,
        payload: {
          ...record.payload,
          hours: String(heroScenario.technicalHours),
          cycles: String(heroScenario.technicalCycles),
        },
      }
      : record),
  };
}

function serializeTechnicalFixture(fixture) {
  const records = fixture.records.map((record) => {
    const payload = Object.entries(record.payload)
      .map(([key, value]) => `${JSON.stringify(key)}: ${JSON.stringify(value)}`)
      .join(", ");
    return [
      "    {",
      `      "recordId": ${JSON.stringify(record.recordId)},`,
      `      "recordVersion": ${JSON.stringify(record.recordVersion)},`,
      `      "asOf": ${JSON.stringify(record.asOf)},`,
      `      "caseId": ${JSON.stringify(record.caseId)},`,
      `      "kind": ${JSON.stringify(record.kind)},`,
      `      "synthetic": ${JSON.stringify(record.synthetic)},`,
      `      "payload": { ${payload} }`,
      "    }",
    ].join("\n");
  }).join(",\n");

  return `{\n  "sourceId": ${JSON.stringify(fixture.sourceId)},\n  "records": [\n${records}\n  ]\n}\n`;
}

function periodBounds(reportingPeriod) {
  if (reportingPeriod !== "MONTH:-1") {
    throw new Error("The reporting period must be MONTH:-1.");
  }
  return {
    start: "MONTH:-1:START",
    end: "MONTH:-1:END",
  };
}

function heroContext({ fleet, numericalScenario, heroSourceMap }) {
  const aircraft = fleet.aircraft.find((item) => item.caseId === heroSourceMap.caseId);
  const scenario = numericalScenario.values.find((value) => value.aircraftSlotId === aircraft?.slotId);
  if (!aircraft || !scenario) {
    throw new Error("The hero scenario is missing.");
  }
  return { aircraft, scenario };
}

function money(value) {
  return value.toFixed(2);
}

function buildFinanceFixture(baseline, inputs) {
  if (baseline.sourceId !== "finance" || !Array.isArray(baseline.records)) {
    throw new Error("The finance baseline must be a finance source fixture.");
  }
  const { heroSourceMap, numericalScenario } = inputs;
  const { scenario } = heroContext(inputs);
  const period = numericalScenario.reportingPeriod;
  const recordId = "fin-reserve-ledger-reference";
  if (baseline.records.some((record) => record.recordId === recordId)) {
    throw new Error(`The finance baseline already contains ${recordId}.`);
  }
  const periodLedgers = baseline.records.filter((record) =>
    record.caseId === heroSourceMap.caseId
    && record.kind === "maintenance_reserve"
    && record.payload?.period === period);
  if (periodLedgers.length !== 0) {
    throw new Error("The hero finance baseline must not already contain a ledger record for the reporting period.");
  }
  const anchorId = heroSourceMap.sources?.finance?.recordIds?.at(-1);
  const anchorIndex = baseline.records.findIndex((record) => record.recordId === anchorId);
  if (anchorIndex < 0 || baseline.records[anchorIndex].caseId !== heroSourceMap.caseId) {
    throw new Error("The hero finance anchor record is missing.");
  }
  const anchor = baseline.records[anchorIndex];
  const ledger = {
    recordId,
    recordVersion: 1,
    asOf: anchor.asOf,
    caseId: heroSourceMap.caseId,
    kind: "maintenance_reserve",
    synthetic: true,
    payload: {
      recordedAmount: money(scenario.reserveRecordedAmount),
      collectedAmount: money(scenario.reserveCollectedAmount),
      currency: scenario.reserveCurrency,
      period,
      dueDate: scenario.reserveDueDate,
      rateBasis: "per_flight_hour",
      rate: money(scenario.reserveRate),
    },
  };
  const records = [...baseline.records];
  records.splice(anchorIndex + 1, 0, ledger);
  return { ...baseline, records };
}

function inlineJson(value) {
  if (Array.isArray(value)) {
    return value.length === 0 ? "[]" : `[ ${value.map(inlineJson).join(", ")} ]`;
  }
  if (value !== null && typeof value === "object") {
    const entries = Object.entries(value).map(([key, item]) => `${JSON.stringify(key)}: ${inlineJson(item)}`);
    return entries.length === 0 ? "{}" : `{ ${entries.join(", ")} }`;
  }
  return JSON.stringify(value);
}

function blockObject(value, indent, inlineKeys = new Set()) {
  const pad = " ".repeat(indent);
  const lines = Object.entries(value).map(([key, item]) => {
    if (Array.isArray(item) && !inlineKeys.has(key) && item.some((entry) => entry !== null && typeof entry === "object")) {
      const rows = item.map((entry) => `${pad}    ${inlineJson(entry)}`).join(",\n");
      return `${pad}  ${JSON.stringify(key)}: [\n${rows}\n${pad}  ]`;
    }
    return `${pad}  ${JSON.stringify(key)}: ${inlineJson(item)}`;
  });
  return `${pad}{\n${lines.join(",\n")}\n${pad}}`;
}

function replaceOnce(text, anchor, replacement, label) {
  const first = text.indexOf(anchor);
  if (first < 0 || text.indexOf(anchor, first + 1) >= 0) {
    throw new Error(`The agent baseline must contain exactly one ${label} anchor.`);
  }
  return `${text.slice(0, first)}${replacement}${text.slice(first + anchor.length)}`;
}

function buildAgentFixture(baseline, baselineText, inputs) {
  const { organizations, numericalScenario, fleet, heroSourceMap } = inputs;
  const { aircraft, scenario } = heroContext(inputs);
  const template = baseline.cases?.find((item) => item.lesseeId === heroAgentProfile.agentLesseeId);
  if (!template || baseline.cases.some((item) => item.sourceCaseId === heroSourceMap.caseId)
      || !baseline.lessees?.some((lessee) => lessee.lesseeId === heroAgentProfile.agentLesseeId)
      || "fleet" in baseline) {
    throw new Error("The agent baseline is not the expected pre-fleet fixture.");
  }
  const lessees = new Map(organizations.lessees.map((lessee) => [lessee.slotId, lessee.displayName]));
  const values = new Map(numericalScenario.values.map((value) => [value.aircraftSlotId, value]));

  const heroCase = {
    caseId: heroSourceMap.caseId,
    sourceCaseId: heroSourceMap.caseId,
    aircraft: aircraft.registration,
    category: template.category,
    lesseeId: heroAgentProfile.agentLesseeId,
    leaseId: "SYN-LEASE-001",
    returnDate: heroAgentProfile.returnDate,
    currentLocation: heroAgentProfile.currentLocation,
    redeliveryLocation: heroAgentProfile.redeliveryLocation,
    holdoverCostPerDay: heroAgentProfile.holdoverCostPerDay,
    holdoverCurrency: scenario.reserveCurrency,
    manufacturer: heroAgentProfile.manufacturer,
    model: heroAgentProfile.model,
    msn: heroAgentProfile.msn,
    engines: heroAgentProfile.engines,
    nextLessee: heroAgentProfile.nextLessee,
    seats: heroAgentProfile.seats,
    lesseeUtilisationReport: {
      reportId: scenario.lesseeReportId,
      period: numericalScenario.reportingPeriod,
      hours: scenario.lesseeReportedHours,
      cycles: scenario.lesseeReportedCycles,
    },
    returnConditions: template.returnConditions,
  };
  const fleetSummary = fleet.aircraft.map((item) => {
    const value = values.get(item.slotId);
    return {
      slotId: item.slotId,
      registration: item.registration,
      airframeFamily: item.airframeFamily,
      engineFamily: item.engineFamily,
      lifecycleCategory: item.lifecycleCategory,
      story: item.story,
      lessee: lessees.get(item.lesseeSlotId),
      caseId: item.caseId ?? null,
      sourceCoverage: item.caseId === heroSourceMap.caseId ? "five-sources" : "fleet-summary-only",
      illustrative: {
        reportingPeriod: numericalScenario.reportingPeriod,
        technicalHours: value.technicalHours,
        technicalCycles: value.technicalCycles,
        lesseeReportedHours: value.lesseeReportedHours,
        lesseeReportedCycles: value.lesseeReportedCycles,
        reserveRate: value.reserveRate,
        reserveCurrency: value.reserveCurrency,
        reserveRecordedAmount: value.reserveRecordedAmount,
        reserveCollectedAmount: value.reserveCollectedAmount,
        llpHistoryStatus: value.llp.historyStatus,
        llpRemainingCycles: value.llp.remainingCycles,
        limitProvenance: value.llp.limitProvenance,
      },
    };
  });

  const heroText = blockObject(heroCase, 4).replace(
    /"lesseeUtilisationReport": \{ ([^}]*) \}/,
    (_match, body) => `"lesseeUtilisationReport": { ${body.replace(/"hours": (\d+)(?=,)/, "\"hours\": $1.0")} }`,
  );
  const fleetText = fleetSummary.map((entry) => `    ${inlineJson(entry)}`).join(",\n");
  let text = replaceOnce(baselineText, "    }\n  ],\n  \"lessees\": [", `    },\n${heroText}\n  ],\n  "lessees": [`, "cases-end");
  text = replaceOnce(text, "\n}\n", `,\n  "fleet": [\n${fleetText}\n  ]\n}\n`, "document-end");
  if (!text.endsWith(`  ]\n}\n`) || text.indexOf("\n}\n") !== text.length - 3) {
    throw new Error("The agent fixture splice did not end at the document root.");
  }

  const expected = {
    ...baseline,
    cases: [...baseline.cases, heroCase],
    fleet: fleetSummary,
  };
  if (JSON.stringify(JSON.parse(text)) !== JSON.stringify(expected)) {
    throw new Error("The spliced agent fixture does not equal the intended structured fixture.");
  }
  return { text, value: expected };
}

function serializeManifest(manifest) {
  return [
    "{",
    `  "schemaVersion": ${JSON.stringify(manifest.schemaVersion)},`,
    `  "sourceFixtureVersion": ${JSON.stringify(manifest.sourceFixtureVersion)},`,
    `  "dateAnchor": ${JSON.stringify(manifest.dateAnchor)},`,
    `  "owningCaseIds": [${manifest.owningCaseIds.map((id) => JSON.stringify(id)).join(", ")}],`,
    `  "sha256": ${JSON.stringify(manifest.sha256)},`,
    `  "recordCounts": ${inlineJson(manifest.recordCounts)}`,
    "}",
    "",
  ].join("\n");
}

function buildManifests(inputs, loaded, fixtureDigests, recordCounts) {
  return Object.fromEntries(sourceIds.map((sourceId) => {
    const key = `${sourceId}ManifestBaseline`;
    if (serializeManifest(inputs[key]) !== loaded[key].text) {
      throw new Error(`The ${sourceId} manifest serializer does not round-trip its baseline.`);
    }
    const manifest = {
      ...inputs[key],
      sourceFixtureVersion,
      sha256: fixtureDigests[sourceId],
      recordCounts: Object.fromEntries(Object.keys(inputs[key].recordCounts).map((id) => [id, recordCounts[id]])),
    };
    return [`${sourceId}.manifest.json`, Buffer.from(serializeManifest(manifest), "utf8")];
  }));
}

function buildFictionalEntities(inputs) {
  const { fleet, people, organizations, numericalScenario, heroSourceMap } = inputs;
  const lessees = new Map(organizations.lessees.map((lessee) => [lessee.slotId, lessee.displayName]));
  const mros = new Map(organizations.mros.map((mro) => [mro.slotId, mro.displayName]));
  const values = new Map(numericalScenario.values.map((value) => [value.aircraftSlotId, value]));
  const cell = (value) => String(value ?? "None").replaceAll("|", "\\|");
  const lines = [
    "# Entity reference register",
    "",
    "This register is generated from the versioned inputs for the Altivane aircraft return-readiness demonstrator.",
    "No real-world applicability is established by the listed identities or references.",
    "Utilization figures and life-limited-part cycle limits are invented illustrations and not sourced.",
    "They are not applicable aircraft data, approved limits, maintenance guidance or operational evidence.",
    "",
    "This file is generated by `demo-data/generate.mjs`. Change the versioned inputs in `demo-data/inputs/` and regenerate instead of editing it by hand.",
    "",
    "## Aircraft",
    "",
    `Reporting period: ${numericalScenario.reportingPeriod}.`,
    `Only ${heroSourceMap.caseId} is joined across all five source systems. The other aircraft appear only in the fleet summary.`,
    "",
    "| Slot | Registration | Airframe | Engine | Lessee | MRO | Category | Case | Story |",
    "| --- | --- | --- | --- | --- | --- | --- | --- | --- |",
    ...fleet.aircraft.map((item) => `| ${cell(item.slotId)} | ${cell(item.registration)} | ${cell(item.airframeFamily)} | ${cell(item.engineFamily)} | ${cell(lessees.get(item.lesseeSlotId))} | ${cell(mros.get(item.mroSlotId))} | ${cell(item.lifecycleCategory)} | ${cell(item.caseId)} | ${cell(item.story)} |`),
    "",
    "## Organizations",
    "",
    "| Slot | Role | Name |",
    "| --- | --- | --- |",
    ...organizations.lessees.map((item) => `| ${cell(item.slotId)} | Lessee | ${cell(item.displayName)} |`),
    ...organizations.mros.map((item) => `| ${cell(item.slotId)} | Maintenance provider | ${cell(item.displayName)} |`),
    "",
    "## People",
    "",
    "Licence references are deliberately invalid and do not follow any authority's format.",
    "",
    "| ID | Name | Role | Licence reference |",
    "| --- | --- | --- | --- |",
    ...people.people.map((item) => `| ${cell(item.personId)} | ${cell(item.displayName)} | ${cell(item.role)} | ${cell(item.fictionalLicenceReference)} |`),
    "",
    "## Reference identifiers",
    "",
    "| Aircraft | Life-limited part | Airworthiness directive | Service bulletin | Lessee report |",
    "| --- | --- | --- | --- | --- |",
    ...fleet.aircraft.map((item) => {
      const value = values.get(item.slotId);
      return `| ${cell(item.registration)} | ${cell(value.llp.componentSlotId)} | ${cell(value.adReference)} | ${cell(value.sbReference)} | ${cell(value.lesseeReportId)} |`;
    }),
    "",
  ];
  return lines.join("\n");
}

async function prepareOutputDirectory(outputDirectory) {
  try {
    const metadata = await lstat(outputDirectory);
    if (metadata.isSymbolicLink() || !metadata.isDirectory()) {
      throw new Error("The staging path must be a regular directory, not a link or file.");
    }
    if ((await readdir(outputDirectory)).length !== 0) {
      throw new Error("The staging directory must be empty; existing files will not be overwritten.");
    }
  } catch (error) {
    if (error.code !== "ENOENT") {
      throw error;
    }
    await mkdir(outputDirectory, { recursive: true });
  }
}

async function writeNewBytes(directory, name, bytes) {
  await writeFile(path.join(directory, name), bytes, { flag: "wx" });
  return digest(bytes);
}

async function writeNewFile(directory, name, value) {
  const bytes = Buffer.from(`${JSON.stringify(value, null, 2)}\n`, "utf8");
  return writeNewBytes(directory, name, bytes);
}

async function main() {
  const outputDirectory = await parseOutputDirectory(process.argv.slice(2));
  const loadedInputs = Object.fromEntries(
    await Promise.all(Object.entries(inputPaths).map(async ([name, relativePath]) => [
      name,
      await loadJson(relativePath),
    ])),
  );
  const inputs = Object.fromEntries(
    Object.entries(loadedInputs).map(([name, entry]) => [name, entry.value]),
  );
  const inputDigests = Object.fromEntries(
    Object.entries(loadedInputs).map(([name, entry]) => [name, entry.sha256]),
  );
  for (const [name, expectedDigest] of Object.entries(expectedInputDigests)) {
    if (inputDigests[name] !== expectedDigest) {
      throw new Error(`Canonical input ${name} does not match its pinned digest.`);
    }
  }
  for (const name of ["technicalBaseline", "financeBaseline"]) {
    if (serializeTechnicalFixture(inputs[name]) !== loadedInputs[name].text) {
      throw new Error(`The record serializer does not round-trip ${name}.`);
    }
  }

  validateInputs(inputs);
  const joinedScenario = buildJoinedScenario(inputs, inputDigests);
  const technicalFixture = buildTechnicalFixture(
    inputs.technicalBaseline,
    inputs.fleet,
    inputs.numericalScenario,
    inputs.heroSourceMap,
  );
  const financeFixture = buildFinanceFixture(inputs.financeBaseline, inputs);
  const agentFixture = buildAgentFixture(inputs.agentBaseline, loadedInputs.agentBaseline.text, inputs);

  const files = new Map();
  files.set(outputName, Buffer.from(`${JSON.stringify(joinedScenario, null, 2)}\n`, "utf8"));
  files.set(technicalOutputName, Buffer.from(serializeTechnicalFixture(technicalFixture), "utf8"));
  files.set(financeOutputName, Buffer.from(serializeTechnicalFixture(financeFixture), "utf8"));
  files.set(agentOutputName, Buffer.from(agentFixture.text, "utf8"));
  files.set(aircraftProfilesOutputName, Buffer.from(
    `${JSON.stringify(buildClientAircraftProfiles(agentFixture), null, 2)}\n`,
    "utf8",
  ));

  const fixtureDigests = {
    ...unchangedFixtureDigests,
    technical: digest(files.get(technicalOutputName)),
    finance: digest(files.get(financeOutputName)),
  };
  const recordCounts = {
    ...inputs.financeManifestBaseline.recordCounts,
    technical: technicalFixture.records.length,
    finance: financeFixture.records.length,
  };
  for (const [name, bytes] of Object.entries(buildManifests(inputs, loadedInputs, fixtureDigests, recordCounts))) {
    files.set(name, bytes);
  }
  files.set(entitiesOutputName, Buffer.from(buildFictionalEntities(inputs), "utf8"));

  const outputs = [...files.entries()].map(([name, bytes]) => ({ path: name, sha256: digest(bytes) }));
  const manifest = {
    schemaVersion: 1,
    generator: {
      name: "aircraft-lessor-data-realism",
      version: generatorVersion,
      seed,
    },
    inputs: Object.entries(inputPaths).map(([name, relativePath]) => ({
      name,
      path: relativePath,
      sha256: inputDigests[name],
    })),
    outputs,
    sourceFixtureVersion,
    counts: {
      aircraft: joinedScenario.aircraft.length,
      lessees: inputs.organizations.lessees.length,
      mros: inputs.organizations.mros.length,
      people: inputs.people.people.length,
      mappedHeroAircraft: joinedScenario.aircraft.filter((aircraft) => aircraft.sourceMap.status === "case-scoped-reference-only").length,
      unmappedAircraft: joinedScenario.aircraft.filter((aircraft) => aircraft.sourceMap.status === "not-mapped").length,
      technicalRecords: technicalFixture.records.length,
      financeRecords: financeFixture.records.length,
      agentCases: agentFixture.value.cases.length,
      agentFleetAircraft: agentFixture.value.fleet.length,
    },
    disclosure: "Manifest hashes and counts do not establish real-world applicability or physical identity. Generated fixtures preserve record shapes; numerical examples and LLP limits are invented, not sourced determinations.",
  };

  await prepareOutputDirectory(outputDirectory);
  for (const [name, bytes] of files) {
    const written = await writeNewBytes(outputDirectory, name, bytes);
    if (written !== outputs.find((output) => output.path === name).sha256) {
      throw new Error(`The written ${name} digest does not match the precomputed manifest digest.`);
    }
  }
  await writeNewFile(outputDirectory, manifestName, manifest);
  process.stdout.write(`${JSON.stringify({ outputDirectory, outputs, counts: manifest.counts })}\n`);
}

main().catch((error) => {
  console.error(error instanceof Error ? error.stack : String(error));
  process.exitCode = 1;
});
