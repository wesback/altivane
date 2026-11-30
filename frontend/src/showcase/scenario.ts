import {
  AIRCRAFT, DEPENDENCIES, MONITORING_TICKS, MONTHLY_IDLE_COST_EUR, MRO_SLOTS, PARTNERS, REGIMES, RESERVE_DISCREPANCY,
  SCENARIO_ID, SCENARIO_START,
  type CreditSignal, type DependencyId, type PartnerId, type Regime, type ScreeningResult, type SlotId,
} from './scenarios';

// One local reducer for every simulated capability. It holds no native case IDs, performs no I/O and is
// discarded with the component that owns it. Results are local scenario codes, not native API errors.

export const SCENARIO_MODE = 'simulation' as const;
export type RejectionCode = 'unknown_action' | 'invalid_prerequisite' | 'duplicate_completed' | 'technical_review_required';
export type DependencyStatus = 'pending' | 'met';
export type ReviewStatus = 'pending' | 'signed_simulated';

export type TransitionState = {
  slotId: SlotId | null;
  dependencies: Record<DependencyId, DependencyStatus>;
  technicalReview: ReviewStatus;
  legalReview: ReviewStatus;
  approval: 'not_requested' | 'approved_simulated';
};

export type PartnerMessage = { sequence: number; aircraftId: string; from: string; to: string; text: string };
export type RegimeStatus = 'no_match' | 'hold_recommendation' | 'review_required';
export type RiskRecommendation = 'no_alert' | 'hold_recommendation' | 'review_required';
export type TickRecord = {
  tick: number; inputTime: string; credit: CreditSignal; creditReason: string; basis: string;
  regimes: Record<Regime, { result: ScreeningResult; status: RegimeStatus }>;
  recommendation: RiskRecommendation;
};
export type RiskAlert = {
  alertId: string; tick: number; inputTime: string; signal: 'credit' | Regime; reason: string; basis: string;
  status: Exclude<RegimeStatus, 'no_match'>; disposition: 'awaiting_human_review' | 'routed_to_specialist_simulated';
};

export type ScenarioEvent = {
  sequence: number; scenarioId: string; scenarioTime: string; actor: string; mode: typeof SCENARIO_MODE; action: string; result: string;
};

export type ScenarioState = {
  scenarioId: string;
  startTime: string;
  clockMinutes: number;
  mode: typeof SCENARIO_MODE;
  selectedAircraftId: string;
  transitions: Record<string, TransitionState>;
  messages: PartnerMessage[];
  risk: { ticksProcessed: number; history: TickRecord[]; alerts: RiskAlert[] };
  reserve: { review: 'pending' | 'query_lessee' | 'accept_adjustment' };
  mockInvoice: 'not_prepared' | 'prepared_not_issued';
  mockNotice: 'not_prepared' | 'prepared_not_sent';
  events: ScenarioEvent[];
};

export type ScenarioAction =
  | { type: 'select_aircraft'; aircraftId: string }
  | { type: 'select_slot'; slotId: SlotId }
  | { type: 'complete_prerequisite'; dependencyId: DependencyId }
  | { type: 'partner_message'; partnerId: PartnerId }
  | { type: 'record_review'; reviewer: 'technical' | 'legal' }
  | { type: 'approve_transition' }
  | { type: 'monitoring_tick' }
  | { type: 'route_alert'; alertId: string }
  | { type: 'review_reserve'; outcome: 'query_lessee' | 'accept_adjustment' }
  | { type: 'prepare_mock_invoice' }
  | { type: 'prepare_mock_notice' }
  | { type: 'reset' };

export type ScenarioOutcome = { ok: true; action: string; result: string } | { ok: false; action: string; code: RejectionCode };
export type ScenarioStep = { state: ScenarioState; outcome: ScenarioOutcome };

const ACTION_MINUTES = 15;
const TICK_MINUTES = 24 * 60;
const PRESENTER = 'Presenter (simulated operator)';

function initialTransition(): TransitionState {
  return {
    slotId: null,
    dependencies: Object.fromEntries(DEPENDENCIES.map(item => [item.id, 'pending'])) as Record<DependencyId, DependencyStatus>,
    technicalReview: 'pending', legalReview: 'pending', approval: 'not_requested',
  };
}

export function createScenario(startTime: string = SCENARIO_START): ScenarioState {
  return {
    scenarioId: SCENARIO_ID, startTime, clockMinutes: 0, mode: SCENARIO_MODE,
    selectedAircraftId: AIRCRAFT[0].id,
    transitions: Object.fromEntries(AIRCRAFT.map(aircraft => [aircraft.id, initialTransition()])),
    messages: [], risk: { ticksProcessed: 0, history: [], alerts: [] },
    reserve: { review: 'pending' }, mockInvoice: 'not_prepared', mockNotice: 'not_prepared', events: [],
  };
}

export function scenarioTime(state: Pick<ScenarioState, 'startTime' | 'clockMinutes'>, extraMinutes = 0) {
  return new Date(Date.parse(state.startTime) + (state.clockMinutes + extraMinutes) * 60_000).toISOString().replace('.000Z', 'Z');
}

const reject = (state: ScenarioState, action: string, code: RejectionCode): ScenarioStep => ({ state, outcome: { ok: false, action, code } });

function commit(state: ScenarioState, action: string, entries: { actor: string; result: string }[], next: Partial<ScenarioState>, minutes = ACTION_MINUTES): ScenarioStep {
  const clockMinutes = state.clockMinutes + minutes;
  const time = scenarioTime({ startTime: state.startTime, clockMinutes });
  const events = [...state.events, ...entries.map((entry, index) => ({
    sequence: state.events.length + index + 1, scenarioId: state.scenarioId, scenarioTime: time,
    actor: entry.actor, mode: SCENARIO_MODE, action, result: entry.result,
  }))];
  return { state: { ...state, ...next, clockMinutes, events }, outcome: { ok: true, action, result: entries[entries.length - 1].result } };
}

function withTransition(state: ScenarioState, change: Partial<TransitionState>): Pick<ScenarioState, 'transitions'> {
  const current = state.transitions[state.selectedAircraftId];
  return { transitions: { ...state.transitions, [state.selectedAircraftId]: { ...current, ...change } } };
}

const regimeStatus = (result: ScreeningResult): RegimeStatus =>
  result === 'potential_match' ? 'hold_recommendation' : result === 'unavailable' ? 'review_required' : 'no_match';

export function applyScenarioAction(state: ScenarioState, action: ScenarioAction): ScenarioStep {
  const type = (action as { type?: unknown })?.type;
  const name = typeof type === 'string' ? type : 'unknown';
  const transition = state.transitions[state.selectedAircraftId];
  const aircraft = AIRCRAFT.find(item => item.id === state.selectedAircraftId)!;
  switch (action?.type) {
    case 'select_aircraft': {
      if (!AIRCRAFT.some(item => item.id === action.aircraftId)) return reject(state, name, 'invalid_prerequisite');
      if (action.aircraftId === state.selectedAircraftId) return reject(state, name, 'duplicate_completed');
      const label = AIRCRAFT.find(item => item.id === action.aircraftId)!.label;
      return commit(state, name, [{ actor: PRESENTER, result: `Focused ${label}.` }], { selectedAircraftId: action.aircraftId });
    }
    case 'select_slot': {
      const slot = MRO_SLOTS.find(item => item.id === action.slotId);
      if (!slot || transition.approval === 'approved_simulated') return reject(state, name, 'invalid_prerequisite');
      if (transition.slotId === slot.id) return reject(state, name, 'duplicate_completed');
      return commit(state, name, [{ actor: PRESENTER, result: `Selected ${slot.label} for ${aircraft.label}; MRO confirmation reset to pending.` }],
        withTransition(state, { slotId: slot.id, dependencies: { ...transition.dependencies, 'mro-slot': 'pending', 'ferry-permit': 'pending' } }));
    }
    case 'complete_prerequisite': {
      const id = action.dependencyId;
      if (id !== 'records-pack' && id !== 'ferry-permit') return reject(state, name, 'invalid_prerequisite');
      if (transition.dependencies[id] === 'met') return reject(state, name, 'duplicate_completed');
      if (id === 'ferry-permit' && transition.dependencies['mro-slot'] !== 'met') return reject(state, name, 'invalid_prerequisite');
      const label = DEPENDENCIES.find(item => item.id === id)!.label;
      return commit(state, name, [{ actor: PRESENTER, result: `${label}: met (simulated).` }],
        withTransition(state, { dependencies: { ...transition.dependencies, [id]: 'met' } }));
    }
    case 'partner_message': {
      const partner = PARTNERS.find(item => item.id === action.partnerId);
      if (!partner) return reject(state, name, 'invalid_prerequisite');
      const dependency: DependencyId = partner.id === 'lessee' ? 'return-conditions' : 'mro-slot';
      if (transition.dependencies[dependency] === 'met') return reject(state, name, 'duplicate_completed');
      if (partner.id === 'mro' && !transition.slotId) return reject(state, name, 'invalid_prerequisite');
      const slot = MRO_SLOTS.find(item => item.id === transition.slotId);
      const request = partner.id === 'lessee'
        ? `Please confirm the return conditions for ${aircraft.label}.`
        : `Please confirm ${slot!.label} for ${aircraft.label}.`;
      const response = partner.id === 'lessee'
        ? `Return conditions for ${aircraft.label} accepted (simulated response).`
        : `${slot!.label} held for ${aircraft.label} (simulated response).`;
      const base = state.messages.length;
      const messages = [...state.messages,
        { sequence: base + 1, aircraftId: aircraft.id, from: 'Transition team (simulated)', to: partner.label, text: request },
        { sequence: base + 2, aircraftId: aircraft.id, from: partner.label, to: 'Transition team (simulated)', text: response }];
      return commit(state, name, [{ actor: PRESENTER, result: `Sent simulated message to ${partner.label}.` }, { actor: partner.label, result: response }],
        { messages, ...withTransition(state, { dependencies: { ...transition.dependencies, [dependency]: 'met' } }) });
    }
    case 'record_review': {
      const key = action.reviewer === 'technical' ? 'technicalReview' : action.reviewer === 'legal' ? 'legalReview' : null;
      if (!key) return reject(state, name, 'invalid_prerequisite');
      if (transition[key] === 'signed_simulated') return reject(state, name, 'duplicate_completed');
      const prerequisite: DependencyId = key === 'technicalReview' ? 'records-pack' : 'return-conditions';
      if (transition.dependencies[prerequisite] !== 'met') return reject(state, name, 'invalid_prerequisite');
      const actor = key === 'technicalReview' ? 'Technical director (simulated)' : 'Legal reviewer (simulated)';
      return commit(state, name, [{ actor, result: `Simulated ${action.reviewer} sign-off recorded for ${aircraft.label}; not an airworthiness or legal certification.` }],
        withTransition(state, { [key]: 'signed_simulated' }));
    }
    case 'approve_transition': {
      if (transition.approval === 'approved_simulated') return reject(state, name, 'duplicate_completed');
      if (transition.technicalReview !== 'signed_simulated') return reject(state, name, 'technical_review_required');
      if (transition.legalReview !== 'signed_simulated' || Object.values(transition.dependencies).some(value => value !== 'met')) {
        return reject(state, name, 'invalid_prerequisite');
      }
      return commit(state, name, [{ actor: PRESENTER, result: `Simulated handover recommendation accepted for ${aircraft.label}. No ferry dispatched and nothing filed.` }],
        withTransition(state, { approval: 'approved_simulated' }));
    }
    case 'monitoring_tick': {
      const index = state.risk.ticksProcessed;
      const fixture = MONITORING_TICKS[index];
      if (!fixture) return reject(state, name, 'invalid_prerequisite');
      const inputTime = scenarioTime(state, TICK_MINUTES);
      const regimes = Object.fromEntries(REGIMES.map(regime => [regime, { result: fixture.sanctions[regime], status: regimeStatus(fixture.sanctions[regime]) }])) as TickRecord['regimes'];
      const statuses = REGIMES.map(regime => regimes[regime].status);
      const recommendation: RiskRecommendation = statuses.includes('hold_recommendation') ? 'hold_recommendation'
        : statuses.includes('review_required') || fixture.credit !== 'stable' ? 'review_required' : 'no_alert';
      const tick = index + 1;
      const alerts: RiskAlert[] = REGIMES.filter(regime => regimes[regime].status !== 'no_match').map(regime => ({
        alertId: `tick-${tick}-${regime}`, tick, inputTime, signal: regime, basis: fixture.basis,
        reason: regimes[regime].result === 'unavailable' ? `${regime} screening unavailable at this tick.` : `${regime} potential match on synthetic basis.`,
        status: regimes[regime].status as RiskAlert['status'], disposition: 'awaiting_human_review',
      }));
      if (fixture.credit !== 'stable') {
        alerts.unshift({ alertId: `tick-${tick}-credit`, tick, inputTime, signal: 'credit', basis: 'Synthetic payment and covenant events.',
          reason: fixture.creditReason, status: 'review_required', disposition: 'awaiting_human_review' });
      }
      const record: TickRecord = { tick, inputTime, credit: fixture.credit, creditReason: fixture.creditReason, basis: fixture.basis, regimes, recommendation };
      return commit(state, name, [{ actor: 'Monitoring simulation', result: `Tick ${tick}: ${recommendation}.` }],
        { risk: { ticksProcessed: tick, history: [...state.risk.history, record], alerts: [...state.risk.alerts, ...alerts] } }, TICK_MINUTES);
    }
    case 'route_alert': {
      const alert = state.risk.alerts.find(item => item.alertId === action.alertId);
      if (!alert) return reject(state, name, 'invalid_prerequisite');
      if (alert.disposition === 'routed_to_specialist_simulated') return reject(state, name, 'duplicate_completed');
      const alerts = state.risk.alerts.map(item => item === alert ? { ...item, disposition: 'routed_to_specialist_simulated' as const } : item);
      return commit(state, name, [{ actor: PRESENTER, result: `Alert ${alert.alertId} routed to a human specialist (simulated); status stays ${alert.status}.` }],
        { risk: { ...state.risk, alerts } });
    }
    case 'review_reserve': {
      if (action.outcome !== 'query_lessee' && action.outcome !== 'accept_adjustment') return reject(state, name, 'invalid_prerequisite');
      if (state.reserve.review !== 'pending') return reject(state, name, 'duplicate_completed');
      return commit(state, name, [{ actor: 'Finance reviewer (simulated)', result: `Simulated reserve review: ${action.outcome}. Native reserve approval unchanged.` }],
        { reserve: { review: action.outcome } });
    }
    case 'prepare_mock_invoice': {
      if (state.mockInvoice !== 'not_prepared') return reject(state, name, 'duplicate_completed');
      if (state.reserve.review !== 'accept_adjustment') return reject(state, name, 'invalid_prerequisite');
      return commit(state, name, [{ actor: PRESENTER, result: 'Mock invoice prepared locally; not issued.' }], { mockInvoice: 'prepared_not_issued' });
    }
    case 'prepare_mock_notice': {
      if (state.mockNotice !== 'not_prepared') return reject(state, name, 'duplicate_completed');
      return commit(state, name, [{ actor: PRESENTER, result: 'Mock notice prepared locally; not sent.' }], { mockNotice: 'prepared_not_sent' });
    }
    case 'reset':
      return { state: createScenario(state.startTime), outcome: { ok: true, action: name, result: 'Scenario reset; native cases untouched.' } };
    default:
      return reject(state, name, 'unknown_action');
  }
}

export type ScenarioView = { state: ScenarioState; last: ScenarioOutcome | null };
export const scenarioReducer = (view: ScenarioView, action: ScenarioAction): ScenarioView => {
  const step = applyScenarioAction(view.state, action);
  return { state: step.state, last: step.outcome };
};

export type ScheduleItem = { label: string; day: number };
export type TransitionRecommendation = {
  status: 'needs_slot' | 'blocked' | 'ready_for_sign_off' | 'handover_recommended_simulated';
  text: string; blockers: string[]; schedule: ScheduleItem[]; handoverDay: number | null;
};

export function transitionRecommendation(state: ScenarioState, aircraftId = state.selectedAircraftId): TransitionRecommendation {
  const transition = state.transitions[aircraftId];
  const slot = MRO_SLOTS.find(item => item.id === transition.slotId);
  const blockers = DEPENDENCIES.filter(item => transition.dependencies[item.id] !== 'met').map(item => item.label);
  if (transition.technicalReview !== 'signed_simulated') blockers.push('Technical sign-off (simulated)');
  if (transition.legalReview !== 'signed_simulated') blockers.push('Legal sign-off (simulated)');
  if (!slot) return { status: 'needs_slot', text: 'Select an MRO slot to compute a recommendation.', blockers, schedule: [], handoverDay: null };
  const checkDay = slot.inductionDay + slot.durationDays;
  const handoverDay = checkDay + slot.ferryDays;
  const schedule = [
    { label: `Induction at ${slot.label}`, day: slot.inductionDay },
    { label: 'Return check complete', day: checkDay },
    { label: 'Ferry and redelivery handover', day: handoverDay },
  ];
  if (transition.approval === 'approved_simulated') {
    return { status: 'handover_recommended_simulated', text: `Handover recommended for scenario day ${handoverDay} via ${slot.label}. Human handover only; nothing dispatched.`, blockers, schedule, handoverDay };
  }
  const outstanding = blockers.filter(item => !item.includes('sign-off'));
  if (outstanding.length > 0) {
    return { status: 'blocked', text: `Recommend ${slot.label} with handover on scenario day ${handoverDay} once ${outstanding.length} dependenc${outstanding.length === 1 ? 'y is' : 'ies are'} met.`, blockers, schedule, handoverDay };
  }
  return { status: 'ready_for_sign_off', text: `Dependencies met for ${slot.label}; handover on scenario day ${handoverDay} awaits simulated human sign-off.`, blockers, schedule, handoverDay };
}

export type QueueEntry = { aircraftId: string; label: string; openBlockers: number; projectedIdleDays: number; idleCostEur: number };

export function portfolioQueue(state: ScenarioState): { queue: QueueEntry[]; totalIdleCostEur: number } {
  const queue = AIRCRAFT.map(aircraft => {
    const recommendation = transitionRecommendation(state, aircraft.id);
    const projectedIdleDays = recommendation.handoverDay ?? aircraft.baselineIdleDays;
    return { aircraftId: aircraft.id, label: aircraft.label, openBlockers: recommendation.blockers.length, projectedIdleDays,
      idleCostEur: Math.round(projectedIdleDays * MONTHLY_IDLE_COST_EUR / 30) };
  }).sort((a, b) => b.openBlockers - a.openBlockers || b.projectedIdleDays - a.projectedIdleDays || a.aircraftId.localeCompare(b.aircraftId));
  return { queue, totalIdleCostEur: queue.reduce((sum, entry) => sum + entry.idleCostEur, 0) };
}

export function reserveDiscrepancy() {
  const { reportedFlightHours, derivedFlightHours, ratePerFlightHourEur } = RESERVE_DISCREPANCY;
  const reportedEur = reportedFlightHours * ratePerFlightHourEur;
  const derivedEur = derivedFlightHours * ratePerFlightHourEur;
  return { ...RESERVE_DISCREPANCY, reportedEur, derivedEur, differenceEur: derivedEur - reportedEur };
}

export const formatEur = (value: number) => `EUR ${Math.round(value).toLocaleString('en-US')}`;
