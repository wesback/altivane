import { describe, expect, it, vi } from 'vitest';
// @ts-ignore -- Vitest loads node:fs at runtime; this package intentionally has no Node declaration dependency.
import { readFileSync } from 'node:fs';
import { activityFrom, actorKind, aircraftFor, deriveProgress, formatAmount, formatDate, formatWhen, waitingOn } from '../src/journey/model';
import { getCurrentReleaseReadiness, type ArrivalProjection, type AuditEvent, type CaseHistory, type CaseRecord, type ReleaseReadiness } from '../src/journey/api';
import { aiBriefFor, aiChipFor, aiEventsFor, aiProvenanceFor } from '../src/journey/aiBriefs';

const at = '2026-10-30T10:00:00Z';
const event = (sequence: number, actor: string, action: string, detail = ''): AuditEvent => ({ sequence, revision: sequence, actor, action, detail, at });
const record = (audit: AuditEvent[], basis = true, decisions: ReleaseReadiness['decisions'] = { technical: null, finance: null, legal: null }): CaseRecord => ({
  caseId: 'cp-case-a', revision: audit.length, basis: basis ? [{ version: 1 }] : [], audit,
  releaseReadiness: {
    caseId: 'cp-case-a', caseRevision: audit.length, decisions,
    blockers: [
      ...(decisions.technical === 'accept' ? [] : ['technical_review_not_accepted']),
      ...(decisions.finance === 'approve' ? [] : ['reserve_not_approved']),
      ...(decisions.legal === 'signed-off' ? [] : ['obligations_not_signed_off']),
    ],
    released: audit.some((item) => item.action === 'aircraft.released'),
  },
});

const investigated = [
  event(1, 'presenter', 'journey', 'Package received.'),
  event(2, 'records-agent', 'journey', 'Cross-checked records.'),
  event(3, 'assessment-service', 'create-work-item', 'review-cp-case-a'),
];

describe('shared display formats', () => {
  it('keeps calendar dates independent of the viewer time zone and rejects invalid dates', () => {
    expect(formatDate('2026-01-01')).toBe('1 Jan 2026');
    expect(formatDate('2026-02-31')).toBe('Date unavailable');
    expect(formatDate('not a date')).toBe('Date unavailable');
  });

  it('formats instants in 24-hour time with time zone across a date boundary', () => {
    expect(formatWhen('2026-01-01T00:30:00Z', 'America/Los_Angeles')).toMatch(/^31 Dec 2025, 16:30 .+/);
    expect(formatWhen('2026-01-01T00:30:00Z', 'Asia/Tokyo')).toMatch(/^1 Jan 2026, 09:30 .+/);
    expect(formatWhen('2026-01-01T00:30:00', 'UTC')).toBe('Date and time unavailable');
    expect(formatWhen('2026-02-31T00:30:00Z', 'UTC')).toBe('Date and time unavailable');
    expect(formatWhen(null)).toBe('No activity yet');
  });

  it('never substitutes currency or a numeric amount for missing and invalid source data', () => {
    expect(formatAmount(203000, 'USD')).toBe('203,000.00 USD');
    expect(formatAmount(203000, 'EUR')).toBe('203,000.00 EUR');
    expect(formatAmount(203000, 'XAF')).toBe('203,000.00 XAF');
    expect(formatAmount(203000, null)).toBe('203,000.00 (currency unavailable)');
    expect(formatAmount(203000, 'BAD')).toBe('203,000.00 (currency unavailable)');
    expect(formatAmount(203000, 'usd')).toBe('203,000.00 (currency unavailable)');
    expect(formatAmount(Number.NaN, 'USD')).toBe('Amount unavailable');
  });
});

describe('synthetic fleet identity', () => {
  it('keeps case identities and distinct dates aligned with the agent fixture', () => {
    const fixture: {
      asOfDate: string;
      cases: { caseId: string; aircraft: string; lesseeId: string; returnDate: string }[];
      lessees: { lesseeId: string; name: string }[];
    } = JSON.parse(readFileSync('../backend/AirlineDemo.Api/Agents/Fixtures/agent-integrations-v1.json', 'utf8'));
    const dates: Record<string, { deadlineOffset: string; nextLessee: string }> = {
      'cp-case-a': { deadlineOffset: '+P48D', nextLessee: 'SYN-NEXT-LESSEE-A' },
      'cp-case-b': { deadlineOffset: '+P31D', nextLessee: 'SYN-NEXT-LESSEE-B' },
      'cp-case-c': { deadlineOffset: '+P64D', nextLessee: 'SYN-NEXT-LESSEE-C' },
    };
    expect(fixture.asOfDate).toBe('P0D');
    expect(fixture.cases.map(item => item.caseId)).toContain('case-001');
    const casePack = fixture.cases.filter(item => item.caseId in dates);
    expect(casePack).toHaveLength(3);
    for (const item of casePack) {
      const lessee = fixture.lessees.find(entry => entry.lesseeId === item.lesseeId);
      const aircraft = aircraftFor(item.caseId);
      expect(lessee, `lessee for ${item.caseId}`).toBeDefined();
      expect(aircraft.outgoingLessee).toBe(lessee?.name);
      expect(aircraft.nextLessee).toBe(dates[item.caseId].nextLessee);
      const pinned = aircraftFor(item.caseId, new Date('2028-01-10T12:00:00Z'));
      expect(pinned.returnDate).toContain('2028');
      expect(aircraft.returnDate).toBeTruthy();
      expect(item.returnDate).toBe(dates[item.caseId].deadlineOffset);
    }
  });
});

describe('deriveProgress', () => {
  it('places a freshly arrived aircraft at records intake', () => {
    const progress = deriveProgress({ ...record([], false), caseId: 'case-002' });
    expect(progress.stepIndex).toBe(1);
    expect(progress.states.arrival).toBe('done');
    expect(progress.states.intake).toBe('current');
    expect(waitingOn(progress)).toEqual({ actor: 'rules', label: 'Waiting for the records package' });
  });

  it('keeps enrolled core case Arrived until server completion', () => {
    const arrival: ArrivalProjection = {
      contractVersion: 1, caseId: 'case-001', caseRevision: 2, state: 'collecting',
      missingSources: ['technical', 'maintenance', 'finance', 'records', 'contracts'], canComplete: false,
    };
    const progress = deriveProgress({ ...record([], false), caseId: 'case-001', arrival });

    expect(progress.stepIndex).toBe(0);
    expect(progress.states.arrival).toBe('current');
    expect(waitingOn(progress)).toEqual({ actor: 'rules', label: 'Arrived' });
    expect(progress.missingSources).toEqual(['technical', 'maintenance', 'finance', 'records', 'contracts']);
  });

  it('completed arrival with source pins waits at intake without an agent gate', () => {
    const arrival: ArrivalProjection = {
      contractVersion: 1, caseId: 'case-001', caseRevision: 5, state: 'ready', missingSources: [], canComplete: false,
    };
    const pinnedCase = { ...record([
      event(1, 'arrival-journey-seeder', 'arrival.enrolled'),
      event(2, 'presenter', 'arrival.started'),
      event(3, 'reviewer', 'arrival.source_read', '{"contractVersion":1,"sourceId":"technical","role":"technical-reviewer","outcome":"success","recordRefs":[{"sourceId":"technical","recordId":"technical-1","recordVersion":3}]}'),
      event(4, 'presenter', 'arrival.completed'),
    ]), caseId: 'case-001', arrival };
    const noPackage = deriveProgress(pinnedCase, { events: [] });

    expect(noPackage.states.arrival).toBe('done');
    expect(noPackage.states.intake).toBe('current');
    expect(noPackage.stepIndex).toBe(1);

    const auditOnly = deriveProgress({
      ...pinnedCase,
      audit: [
        ...pinnedCase.audit,
        event(5, 'intake', 'journey', 'Records package received.'),
        event(6, 'records-agent', 'journey', 'Investigation completed.'),
      ],
    }, null);
    expect(auditOnly.states.intake).toBe('current');

    const packageReceived: CaseHistory = { events: [{
      eventId: 'package-1-received', sequence: 1, eventType: 'package-received', actorRole: 'intake',
      summary: 'Package received.', capabilityLabel: 'Rules-based', witnesses: [],
    }] };
    const waitingForTechnical = deriveProgress(pinnedCase, packageReceived);
    expect(waitingForTechnical.states.intake).toBe('done');
    expect(waitingForTechnical.states.technical).toBe('current');
    expect(waitingOn(waitingForTechnical)).toEqual({ actor: 'rules', label: 'Decision status unavailable; refresh the case' });

    const legacyAgentHistory = deriveProgress(pinnedCase, { events: [...packageReceived.events, {
      eventId: 'package-1-agent', sequence: 2, eventType: 'evidence-reviewed', actorRole: 'records-agent',
      summary: 'Records agent reviewed the package.', capabilityLabel: 'AI agent', witnesses: [],
    }] });
    expect(legacyAgentHistory.states.technical).toBe('current');
  });

  it('waits for the technical reviewer after intake without requiring legacy agent events', () => {
    const progress = deriveProgress(record(investigated));
    expect(progress.stepIndex).toBe(2);
    expect(progress.states.technical).toBe('current');
    expect(waitingOn(progress)).toEqual({ actor: 'human', label: 'Waiting for technical reviewer' });
  });

  it('moves through finance to legal when both decisions are positive', () => {
    const progress = deriveProgress(record([
      ...investigated,
      event(4, 'reviewer', 'technical-review.decided', '{"Decision":"accept","Reason":"ok"}'),
      event(5, 'fin-1', 'reserve.decided', '{"decision":"approve","reason":"ok"}'),
    ], true, { technical: 'accept', finance: 'approve', legal: null }));
    expect(progress.stepIndex).toBe(4);
    expect(progress.states.finance).toBe('done');
    expect(progress.states.legal).toBe('current');
  });

  it('is ready for release after legal sign-off and released once the transition lead releases it', () => {
    const signedOff = [
      ...investigated,
      event(4, 'reviewer', 'technical-review.decided', '{"Decision":"accept","Reason":"ok"}'),
      event(5, 'fin-1', 'reserve.decided', '{"decision":"approve","reason":"ok"}'),
      event(6, 'legal-1', 'obligation.legal-decided', '{"Decision":"signed-off","Reason":"ok"}'),
    ];
    const decisions = { technical: 'accept', finance: 'approve', legal: 'signed-off' } as const;
    const ready = deriveProgress(record(signedOff, true, decisions));
    expect(ready.stepIndex).toBe(5);
    expect(ready.states.release).toBe('current');
    expect(ready.released).toBe(false);
    expect(waitingOn(ready)).toEqual({ actor: 'human', label: 'Ready for release' });

    const released = deriveProgress(record([...signedOff, event(7, 'presenter', 'aircraft.released', '{"decision":"released","note":"Handed over."}')], true, decisions));
    expect(released.states.release).toBe('done');
    expect(released.released).toBe(true);
    expect(waitingOn(released)).toEqual({ actor: 'human', label: 'Release recorded' });
    const releasedWithUnavailableDecisions = deriveProgress({ ...record([...signedOff, event(7, 'presenter', 'aircraft.released', '{}')]), releaseReadiness: null });
    expect(releasedWithUnavailableDecisions.stepIndex).toBe(5);
    expect(waitingOn(releasedWithUnavailableDecisions).label).toBe('Release recorded');
    expect(activityFrom(record([event(7, 'presenter', 'aircraft.released', '{"decision":"released","note":"Handed over."}')]).audit)[0])
      .toMatchObject({ actor: 'human', who: 'Transition lead', what: 'Release recorded', reason: 'Handed over.' });
  });

  it('marks a rejected technical review as returned and blocked', () => {
    const progress = deriveProgress(record([...investigated, event(4, 'reviewer', 'technical-review.decided', '{"Decision":"reject","Reason":"gap"}')],
      true, { technical: 'reject', finance: null, legal: null }));
    expect(progress.states.technical).toBe('returned');
    expect(progress.blocked).toBe(true);
    expect(waitingOn(progress).label).toBe('Returned at technical review');
  });

  it('fails closed for missing, stale, malformed, or inconsistent readiness snapshots', async () => {
    const oldApproval = event(4, 'reviewer', 'technical-review.decided', '{"Decision":"accept"}');
    const snapshot = record([...investigated, oldApproval]);
    expect(deriveProgress({ ...snapshot, releaseReadiness: null }).technical).toBeNull();
    expect(waitingOn(deriveProgress({ ...snapshot, releaseReadiness: null })).label).toMatch(/unavailable/);
    expect(deriveProgress({ ...snapshot, releaseReadiness: { ...snapshot.releaseReadiness!, caseRevision: 3 } }).technical).toBeNull();
    const valid = snapshot.releaseReadiness!;
    const payloads = [valid, { ...valid, caseRevision: 3 }, { ...valid, caseId: 'cp-case-b' },
      { ...valid, blockers: [] }, { ...valid, released: true }, { ...valid, decisions: {} }];
    try {
      for (const [index, payload] of payloads.entries()) {
        vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify(payload), { status: 200 })));
        const result = await getCurrentReleaseReadiness(snapshot);
        if (index === 0) expect(result).toEqual(valid);
        else expect(result).toBeNull();
      }
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it('derives distinct scripted demo placements without changing the live gate', () => {
    const seededTechnical = event(4, 'demo-seeder', 'technical-review.decided', '{"decision":"accept","reason":"simulated"}');
    const seededFinance = event(5, 'demo-seeder', 'reserve.decided', '{"decision":"approve","reason":"simulated"}');
    const caseB = record([...investigated, seededTechnical]);
    const caseA = record([...investigated, seededTechnical, seededFinance]);
    const caseC = record(investigated);

    const financeStage = deriveProgress({
      ...caseB, caseId: 'cp-case-b',
      releaseReadiness: { ...caseB.releaseReadiness!, caseId: 'cp-case-b' },
    });
    const legalStage = deriveProgress({
      ...caseA, caseId: 'cp-case-a',
      releaseReadiness: { ...caseA.releaseReadiness!, caseId: 'cp-case-a' },
    });
    const technicalStage = deriveProgress({
      ...caseC, caseId: 'cp-case-c',
      releaseReadiness: { ...caseC.releaseReadiness!, caseId: 'cp-case-c' },
    });

    expect([technicalStage.stepIndex, financeStage.demoStageIndex, legalStage.demoStageIndex]).toEqual([2, 3, 4]);
    expect(financeStage.stepIndex).toBe(2);
    expect(legalStage.stepIndex).toBe(2);
    expect(waitingOn(legalStage)).toEqual({ actor: 'human', label: 'Waiting for technical reviewer' });
  });

  it('does not use a scripted placement when readiness is missing, stale, or has live decisions', () => {
    const caseA = record([
      ...investigated,
      event(4, 'demo-seeder', 'technical-review.decided', '{"decision":"accept"}'),
      event(5, 'demo-seeder', 'reserve.decided', '{"decision":"approve"}'),
    ]);
    const snapshot = caseA.releaseReadiness!;
    const stale = deriveProgress({ ...caseA, releaseReadiness: { ...snapshot, caseRevision: caseA.revision - 1 } });
    const missing = deriveProgress({ ...caseA, releaseReadiness: null });
    const liveDecision = deriveProgress({
      ...caseA,
      releaseReadiness: {
        ...snapshot,
        decisions: { technical: 'accept', finance: null, legal: null },
        blockers: ['reserve_not_approved', 'obligations_not_signed_off'],
      },
    });

    expect(stale.demoStageIndex).toBeNull();
    expect(missing.demoStageIndex).toBeNull();
    expect(liveDecision.demoStageIndex).toBeNull();
    expect(liveDecision.stepIndex).toBe(3);
  });
});

describe('activity', () => {
  it('labels AI, rules and human actors and keeps decision reasons', () => {
    expect(actorKind('records-agent', 'journey')).toBe('ai');
    expect(actorKind('assessment-service', 'create-work-item')).toBe('rules');
    expect(actorKind('presenter', 'journey')).toBe('rules');
    expect(actorKind('fin-1', 'reserve.decided')).toBe('human');

    const items = activityFrom([
      ...investigated,
      event(4, 'reviewer', 'technical-review.decided', '{"Decision":"accept","Reason":"Verified."}'),
      event(5, 'technical-reviewer', 'journey', 'Technical reviewer accepted the AI findings.'),
    ]);
    expect(items).toHaveLength(3);
    expect(items[0]).toMatchObject({ actor: 'human', who: 'Technical reviewer', what: 'Technical review accepted the findings', reason: 'Verified.' });
    expect(items[2]).toMatchObject({ actor: 'rules', who: 'Intake service' });
  });

  it('formats source activity without inventing denied record identities', () => {
    const items = activityFrom([
      event(1, 'reviewer', 'arrival.source_read',
        '{"contractVersion":1,"sourceId":"technical","role":"technical-reviewer","outcome":"success","recordRefs":[{"sourceId":"technical","recordId":"eng-001","recordVersion":3}]}'),
      event(2, 'presenter', 'arrival.source_read',
        '{"contractVersion":1,"sourceId":"contracts","role":"presenter","outcome":"denied","errorCode":"forbidden"}'),
    ]);

    expect(items[0]).toMatchObject({
      what: 'contracts source read: denied',
      sourceRead: { sourceId: 'contracts', role: 'presenter', outcome: 'denied', errorCode: 'forbidden', recordRefs: [] },
    });
    expect(JSON.stringify(items[0])).not.toContain('eng-001');
    expect(items[1]).toMatchObject({
      what: 'technical source read: success',
      sourceRead: { sourceId: 'technical', role: 'technical-reviewer', outcome: 'success',
        recordRefs: [{ sourceId: 'technical', recordId: 'eng-001', recordVersion: 3 }] },
    });
  });
});

describe('AI briefing', () => {
  const aiHistory = (summary: string): CaseHistory => ({ events: [{ eventId: 'e1', sequence: 1, eventType: 'findings-raised', actorRole: 'records-agent', summary, capabilityLabel: 'AI agent',
    witnesses: [{ witnessId: 'w1', documentId: 'x/a.txt', documentVersion: 1, page: 1 }, { witnessId: 'w2', documentId: 'x/b.txt', documentVersion: 1, page: 1 }] }] });

  it('stays hidden until the records agent has reported', () => {
    expect(aiBriefFor('cp-case-a', null)).toBeNull();
    expect(aiBriefFor('cp-case-a', { events: [{ ...aiHistory('x').events[0], capabilityLabel: 'Rules-based' }] })).toBeNull();
  });

  it('uses the case-pack briefing for known aircraft and summarises its findings for the board', () => {
    expect(aiBriefFor('cp-case-b', aiHistory('raised'))?.findings.map((finding) => finding.severity)).toEqual(['blocker']);
    expect(aiChipFor('cp-case-b')).toEqual({ label: 'Illustrative brief: 1 finding, 1 blocking', severity: 'blocker' });
    expect(aiChipFor('cp-case-c')).toEqual({ label: 'Illustrative brief: 1 finding', severity: 'attention' });
    expect(aiChipFor('case-001')).toBeNull();
    const fixed = aiBriefFor('cp-case-b', aiHistory('raised'))!;
    expect(fixed.illustrative).toBe(true);
    expect(fixed.documentsRead).toBe(8);
    expect(fixed.findings[0].sources.map((source) => source.document)).toEqual([
      'case-b/engine-serial-record.txt', 'case-b/engine-shop-visit.txt', 'case-b/identity-conflict.txt',
    ]);
    expect(fixed.provenance).toMatchObject({ kind: 'untraced', successful: false, traceUrl: null });
    const manifest: { cases: { caseId: string; documents: { path: string }[] }[] } = JSON.parse(readFileSync(
      '../backend/AirlineDemo.Api/Fixtures/aircraft-case-pack/manifest.json', 'utf8',
    ));
    for (const entry of manifest.cases) {
      const brief = aiBriefFor(entry.caseId, aiHistory('raised'))!;
      const paths = new Set(entry.documents.map((document) => document.path));
      expect(brief.documentsRead).toBe(paths.size);
      for (const source of brief.findings.flatMap((finding) => finding.sources)) expect(paths.has(source.document)).toBe(true);
    }
  });

  it('falls back to the recorded agent summary for other cases', () => {
    const brief = aiBriefFor('case-001', aiHistory('Agent found a gap.'))!;
    expect(brief.headline).toBe('Agent found a gap.');
    expect(brief.documentsRead).toBe(2);
    expect(brief.findings).toEqual([]);
  });

  it('turns live finding-raised events into cited findings', () => {
    const witness = (documentId: string, page: number) => ({ witnessId: `w-${documentId}`, documentId, documentVersion: 1, page });
    const brief = aiBriefFor('case-001', { events: [
      { eventId: 'p-agent', sequence: 2, eventType: 'evidence-reviewed', actorRole: 'records-agent', summary: 'Read 3 documents.', capabilityLabel: 'AI agent',
        witnesses: [witness('a.pdf', 1), witness('b.pdf', 1), witness('c.pdf', 1)] },
      { eventId: 'p-finding-1', sequence: 3, eventType: 'finding-raised', actorRole: 'records-agent', summary: 'No installation record for ESN-DEMO1-212 is included.', capabilityLabel: 'AI agent',
        witnesses: [witness('b.pdf', 1)] },
    ] })!;
    expect(brief.headline).toBe('The agent raised 1 finding from 3 documents, each quoted from its source page.');
    expect(brief.findings).toEqual([{ id: 'p-finding-1', severity: 'attention', title: 'No installation record for ESN-DEMO1-212 is included.',
      detail: 'Quoted word for word from the cited page. The citation check found the quote on that page before the finding was kept.',
      sources: [{ document: 'b.pdf', note: 'page 1' }] }]);
    expect(brief.checks.map((check) => check.result)).toEqual(['pass']);
  });

  it('explains an escalated live run instead of claiming findings', () => {
    const brief = aiBriefFor('case-002', { events: [
      { eventId: 'p-agent', sequence: 2, eventType: 'investigation-escalated', actorRole: 'records-agent', summary: 'The AI agent could not reach the model service.', capabilityLabel: 'AI agent',
        witnesses: [{ witnessId: 'w1', documentId: 'a.pdf', documentVersion: 1, page: 1 }] },
    ] })!;
    expect(brief.headline).toBe('The AI agent could not reach the model service.');
    expect(brief.findings).toEqual([]);
    expect(brief.whyHuman).toBe('The agent produced no usable findings, so a technical reviewer checks the records package directly before the case can move on.');
  });
});

describe('AI provenance', () => {
  type Extra = Record<string, unknown>;
  const aiEvent = (eventType: string, extra: Extra = {}, capabilityLabel = 'AI agent') => ({
    eventId: `e-${eventType}`, sequence: 2, eventType, actorRole: 'records-agent', summary: `${eventType} summary`, capabilityLabel,
    witnesses: [{ witnessId: 'w1', documentId: 'b.pdf', documentVersion: 1, page: 2 }], ...extra,
  });
  const of = (...events: ReturnType<typeof aiEvent>[]) => aiProvenanceFor({ events } as CaseHistory);
  const trace = '/api/cases/case-001/dashboard/traces/run-1/inv-1';

  it('distinguishes seeded decisions and ignores non-investigation seeded events', () => {
    const seededDecision = event(4, 'demo-seeder', 'technical-review.decided', '{"Decision":"accept","Reason":"Seeded illustration."}');
    expect(activityFrom([seededDecision])[0]).toMatchObject({
      actor: 'rules', who: 'Asset system', what: 'Baseline record: technical review decision',
    });
    const seededIntake = aiEvent('package-received', { provenance: 'seeded' }, 'Simulated');
    expect(aiEventsFor({ events: [seededIntake] })).toEqual([]);
    expect(aiBriefFor('cp-case-a', { events: [seededIntake] })).toBeNull();
  });

  it('certifies a run only with a same-origin server trace and no seeded, simulated or escalated marker', () => {
    expect(of(aiEvent('evidence-reviewed', { traceUrl: trace }), aiEvent('finding-raised'))).toMatchObject({ kind: 'executed', successful: true, traceUrl: trace });
    expect(of(aiEvent('evidence-reviewed', { provenance: 'recorded', traceUrl: trace }))).toMatchObject({ kind: 'recorded', successful: true });
    expect(of(aiEvent('evidence-reviewed', { provenance: { kind: 'executed', traceUrl: trace } }))).toMatchObject({ kind: 'executed', successful: true });
  });

  it.each([
    ['no trace', [aiEvent('evidence-reviewed')], 'untraced'],
    ['an executed label without a trace', [aiEvent('evidence-reviewed', { provenance: 'executed' })], 'untraced'],
    ['an absolute trace URL', [aiEvent('evidence-reviewed', { traceUrl: 'https://example.invalid/api/trace' })], 'untraced'],
    ['a protocol-relative trace URL', [aiEvent('evidence-reviewed', { traceUrl: '//example.invalid/api/trace' })], 'untraced'],
    ['a seeded marker even with a trace', [aiEvent('evidence-reviewed', { provenance: 'seeded', traceUrl: trace })], 'seeded'],
    ['an illustrative flag', [aiEvent('findings-raised', { illustrative: true })], 'seeded'],
    ['a server-seeded event labelled Simulated', [aiEvent('evidence-reviewed', { provenance: 'seeded', illustrative: true, actorRole: 'demo-seeder' }, 'Simulated')], 'seeded'],
    ['a simulated marker', [aiEvent('evidence-reviewed', { provenance: { mode: 'simulated' }, traceUrl: trace })], 'simulated'],
    ['a gated or escalated run with a trace', [aiEvent('investigation-escalated', { traceUrl: trace })], 'escalated'],
    ['an unknown marker', [aiEvent('evidence-reviewed', { provenance: 'mystery', traceUrl: trace })], 'unknown'],
    ['a non-string marker', [aiEvent('evidence-reviewed', { provenance: 7, traceUrl: trace })], 'unknown'],
    ['only an unknown capability label', [aiEvent('evidence-reviewed', { traceUrl: trace }, 'Unknown')], 'pending'],
  ])('never certifies %s as a successful run', (_name, events, kind) => {
    const result = of(...events);
    expect(result).toMatchObject({ kind, successful: false, traceUrl: null });
  });

  it('keeps a seeded explanation from the server and separates unavailable history from a queued stage', () => {
    expect(of(aiEvent('findings-raised', { provenance: { kind: 'Seeded', explanation: 'Scripted walkthrough event.' } })).detail).toBe('Scripted walkthrough event.');
    expect(aiProvenanceFor(null).kind).toBe('unavailable');
    expect(aiProvenanceFor({ events: [] }).kind).toBe('pending');
    expect(aiProvenanceFor({ events: [] }, true)).toMatchObject({ kind: 'unknown', successful: false });
  });

  it('describes a traced run from its own events instead of the fixed case-pack prose', () => {
    const brief = aiBriefFor('cp-case-a', { events: [aiEvent('evidence-reviewed', { traceUrl: trace }), aiEvent('finding-raised')] } as CaseHistory)!;
    expect(brief.illustrative).toBe(false);
    expect(brief.headline).toBe('The agent raised 1 finding from 1 document, each quoted from its source page.');
    const escalated = aiBriefFor('cp-case-a', { events: [aiEvent('investigation-escalated')] } as CaseHistory)!;
    expect(escalated).toMatchObject({ illustrative: false, findings: [], provenance: { kind: 'escalated', successful: false } });
  });
});
