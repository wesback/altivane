import { describe, expect, it } from 'vitest';
import { applyScenarioAction, createScenario, type ScenarioAction, type ScenarioState } from '../src/showcase/scenario';
import { AIRCRAFT, PARTNERS, SCENARIO_ID, SCENARIO_START } from '../src/showcase/scenarios';

function run(state: ScenarioState, actions: ScenarioAction[]) {
  return actions.reduce((current, action) => {
    const step = applyScenarioAction(current, action);
    expect(step.outcome.ok, `${action.type} should apply`).toBe(true);
    return step.state;
  }, state);
}

const script: ScenarioAction[] = [
  { type: 'select_slot', slotId: 'slot-south' },
  { type: 'partner_message', partnerId: 'lessee' },
  { type: 'monitoring_tick' },
  { type: 'review_reserve', outcome: 'accept_adjustment' },
  { type: 'prepare_mock_invoice' },
];

describe('showcase scenario', () => {
  it('Simulation transitions are deterministic isolated and resettable', () => {
    const initial = createScenario();
    const snapshot = JSON.stringify(initial);
    expect(AIRCRAFT).toHaveLength(3);
    expect(PARTNERS).toHaveLength(2);

    const first = run(initial, script);
    const second = run(createScenario(), script);
    expect(JSON.stringify(first)).toBe(JSON.stringify(second));
    expect(JSON.stringify(initial)).toBe(snapshot);

    for (const event of first.events) {
      expect(event).toEqual(expect.objectContaining({ scenarioId: SCENARIO_ID, mode: 'simulation' }));
      expect(event.actor).toMatch(/simulat|synthetic|Monitoring/);
      expect(Date.parse(event.scenarioTime)).toBeGreaterThan(Date.parse(SCENARIO_START));
    }
    expect(first.events.map(event => event.action)).toEqual(['select_slot', 'partner_message', 'partner_message', 'monitoring_tick', 'review_reserve', 'prepare_mock_invoice']);
    expect(Date.parse(first.events[0].scenarioTime) - Date.parse(SCENARIO_START)).toBe(15 * 60_000);

    const rejections: [ScenarioAction, string][] = [
      [{ type: 'issue_invoice' } as unknown as ScenarioAction, 'unknown_action'],
      [{ type: 'complete_prerequisite', dependencyId: 'ferry-permit' }, 'invalid_prerequisite'],
      [{ type: 'partner_message', partnerId: 'lessee' }, 'duplicate_completed'],
      [{ type: 'prepare_mock_invoice' }, 'duplicate_completed'],
      [{ type: 'approve_transition' }, 'technical_review_required'],
    ];
    for (const [action, code] of rejections) {
      const before = JSON.stringify(first);
      const step = applyScenarioAction(first, action);
      expect(step.outcome).toEqual({ ok: false, action: action.type, code });
      expect(step.state).toBe(first);
      expect(JSON.stringify(step.state)).toBe(before);
    }

    const reset = applyScenarioAction(first, { type: 'reset' });
    expect(reset.outcome.ok).toBe(true);
    expect(JSON.stringify(reset.state)).toBe(snapshot);
  });
});
