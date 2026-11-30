// Public-safe, fictional scenario fixtures. Nothing here maps to a native case, a real aircraft,
// a real company or a live data feed. Bounded to three aircraft and two partner actors.

export const SCENARIO_ID = 'synthetic-showcase-scenario-v1';
export const SCENARIO_START = new Date().toISOString();
export const SCENARIO_CURRENCY = 'EUR';
export const MONTHLY_IDLE_COST_EUR = 180_000;

export type PartnerId = 'lessee' | 'mro';
export type ScenarioPartner = { id: PartnerId; label: string; role: string };

export const PARTNERS: readonly ScenarioPartner[] = [
  { id: 'lessee', label: 'Lessee L1 (synthetic)', role: 'Simulated lessee portal actor' },
  { id: 'mro', label: 'MRO M1 (synthetic)', role: 'Simulated MRO portal actor' },
];

export type ScenarioAircraft = { id: string; label: string; type: string; baselineIdleDays: number; returnConditions: readonly string[] };

export const AIRCRAFT: readonly ScenarioAircraft[] = [
  { id: 'sim-ac-alpha', label: 'Scenario aircraft Alpha', type: 'Narrowbody (synthetic)', baselineIdleDays: 88,
    returnConditions: ['Engine performance margin within return band', 'Landing gear overhaul records complete', 'Cabin reconfigured to redelivery spec'] },
  { id: 'sim-ac-bravo', label: 'Scenario aircraft Bravo', type: 'Narrowbody (synthetic)', baselineIdleDays: 69,
    returnConditions: ['APU borescope report available', 'Paint and livery removal accepted'] },
  { id: 'sim-ac-charlie', label: 'Scenario aircraft Charlie', type: 'Widebody (synthetic)', baselineIdleDays: 114,
    returnConditions: ['Airworthiness directives status reconciled', 'Back-to-birth records for life-limited parts'] },
];

export type SlotId = 'slot-north' | 'slot-south';
export type MroSlot = { id: SlotId; label: string; inductionDay: number; durationDays: number; ferryDays: number };

export const MRO_SLOTS: readonly MroSlot[] = [
  { id: 'slot-north', label: 'MRO slot North (synthetic)', inductionDay: 7, durationDays: 24, ferryDays: 2 },
  { id: 'slot-south', label: 'MRO slot South (synthetic)', inductionDay: 14, durationDays: 18, ferryDays: 3 },
];

export type DependencyId = 'return-conditions' | 'records-pack' | 'mro-slot' | 'ferry-permit';
export const DEPENDENCIES: readonly { id: DependencyId; label: string; owner: string }[] = [
  { id: 'return-conditions', label: 'Return conditions agreed with lessee', owner: 'Lessee L1 (synthetic)' },
  { id: 'records-pack', label: 'Technical records pack assembled', owner: 'Technical team (simulated)' },
  { id: 'mro-slot', label: 'MRO slot confirmed', owner: 'MRO M1 (synthetic)' },
  { id: 'ferry-permit', label: 'Ferry flight prerequisites (permit, insurance)', owner: 'Operations (simulated)' },
];

export type ScreeningResult = 'no_match' | 'potential_match' | 'unavailable';
export type Regime = 'EU' | 'US' | 'UK';
export const REGIMES: readonly Regime[] = ['EU', 'US', 'UK'];
export type CreditSignal = 'stable' | 'watch' | 'deteriorating';
export type MonitoringTick = {
  credit: CreditSignal;
  creditReason: string;
  sanctions: Record<Regime, ScreeningResult>;
  basis: string;
};

export const MONITORING_TICKS: readonly MonitoringTick[] = [
  { credit: 'stable', creditReason: 'Synthetic payment history on time.',
    sanctions: { EU: 'no_match', US: 'no_match', UK: 'no_match' },
    basis: 'Synthetic name and jurisdiction compared with a bundled fictional list.' },
  { credit: 'watch', creditReason: 'Synthetic reserve payment 17 days late.',
    sanctions: { EU: 'no_match', US: 'potential_match', UK: 'no_match' },
    basis: 'Fictional shareholder name partially matches a fictional US list entry.' },
  { credit: 'watch', creditReason: 'Synthetic reserve payment still outstanding.',
    sanctions: { EU: 'unavailable', US: 'potential_match', UK: 'no_match' },
    basis: 'Fictional EU list copy unavailable at this scenario tick; other regimes compared as before.' },
  { credit: 'deteriorating', creditReason: 'Synthetic covenant breach notified by lessee.',
    sanctions: { EU: 'no_match', US: 'no_match', UK: 'no_match' },
    basis: 'Synthetic name and jurisdiction compared with a bundled fictional list.' },
];

export const RESERVE_DISCREPANCY = {
  aircraftId: 'sim-ac-alpha',
  reportedFlightHours: 421,
  derivedFlightHours: 449,
  ratePerFlightHourEur: 315,
} as const;

export const GOVERNANCE_STEPS: readonly { id: string; framework: string; evidence: string; accountable: string; boundary: string }[] = [
  { id: 'easa-faa', framework: 'EASA / FAA airworthiness records', evidence: 'Synthetic airworthiness directive status and back-to-birth trace.',
    accountable: 'Licensed technical staff (simulated)', boundary: 'Evidence routing only; not an airworthiness certification.' },
  { id: 'cape-town', framework: 'Cape Town Convention', evidence: 'Synthetic international interest summary for the airframe and engines.',
    accountable: 'Legal team handover (simulated)', boundary: 'Filing handover illustration; nothing is filed.' },
  { id: 'gdpr', framework: 'GDPR', evidence: 'Synthetic records marked as containing personal data are withheld from summaries.',
    accountable: 'Privacy reviewer (simulated)', boundary: 'Marked-data handling demonstration; not a compliance determination.' },
  { id: 'ifrs', framework: 'IFRS 16 reporting inputs', evidence: 'Synthetic reserve and lease-term inputs prepared for finance.',
    accountable: 'Finance reporting team (simulated)', boundary: 'Reporting inputs only; not a financial statement.' },
];
