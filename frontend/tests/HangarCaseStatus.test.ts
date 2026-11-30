import { describe, expect, it } from 'vitest';
import { describeHangarCaseStatus } from '../src/hangar/HangarMode';
import { deriveProgress } from '../src/journey/model';
import type { CaseRecord } from '../src/journey/api';

const envelope = (revision = 7, caseId = 'cp-case-a', status: Record<string, string | null> = { acceptance: null, finance: null, legal: null }) => ({
  case: { caseId, caseRevision: revision, status },
});
const record = (decisions: NonNullable<CaseRecord['releaseReadiness']>['decisions']): CaseRecord => ({
  caseId: 'cp-case-a', revision: 7, basis: [{ version: 1 }], audit: [],
  releaseReadiness: { caseId: 'cp-case-a', caseRevision: 7, decisions, blockers: [], released: false },
});
const entry = (value: CaseRecord) => ({ record: value, progress: deriveProgress(value) });

describe('describeHangarCaseStatus', () => {
  it('uses the live board gate when both projections agree', () => {
    const value = record({ technical: null, finance: null, legal: null });
    expect(describeHangarCaseStatus(envelope(), entry(value))).toEqual({ tone: 'human', text: 'Waiting for technical reviewer' });
  });

  it('shows release readiness and a recorded release only from the board projection', () => {
    const value = record({ technical: 'accept', finance: 'approve', legal: 'signed-off' });
    const scene = envelope(7, 'cp-case-a', { acceptance: 'accept', finance: 'approve', legal: 'signed-off' });
    expect(describeHangarCaseStatus(scene, entry(value))).toEqual({ tone: 'done', text: 'Ready for release' });
    const released = { ...value, audit: [{ sequence: 1, revision: 7, actor: 'presenter', action: 'aircraft.released', detail: '{}', at: '2026-10-14T12:00:00Z' }] };
    expect(describeHangarCaseStatus(scene, entry(released))).toEqual({ tone: 'done', text: 'Release recorded' });
  });

  it('does not compare missing, stale, cross-case or different-revision projections', () => {
    const value = entry(record({ technical: null, finance: null, legal: null }));
    const unavailable = { tone: 'unknown', text: 'Current case status unavailable; refresh the case' };
    expect(describeHangarCaseStatus(envelope(), undefined)).toEqual(unavailable);
    expect(describeHangarCaseStatus(envelope(8), value)).toEqual(unavailable);
    expect(describeHangarCaseStatus(envelope(7, 'cp-case-b'), value)).toEqual(unavailable);
    expect(describeHangarCaseStatus(envelope(7, 'cp-case-a', { acceptance: 'accept', finance: 'approve', legal: 'signed-off' }), value)).toEqual(unavailable);
    expect(describeHangarCaseStatus(envelope(), value, true)).toEqual(unavailable);
    expect(describeHangarCaseStatus(envelope(), { ...value, historyUnavailable: true })).toEqual(unavailable);
  });
});
