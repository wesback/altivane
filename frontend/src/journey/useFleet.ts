import { useCallback, useEffect, useRef, useState } from 'react';
import { caseUrl, getCurrentReleaseReadiness, getJson, type CaseHistory, type CaseRecord, type Session } from './api';
import type { Fleet, FleetCaseLatestRun } from '../agents/agentsApi';
import { deriveProgress, type CaseProgress } from './model';

export type FleetEntry = {
  record: CaseRecord;
  progress: CaseProgress;
  historyUnavailable?: boolean;
  agentSummary?: FleetCaseLatestRun | null;
};

export function useFleet(session: Session) {
  const [entries, setEntries] = useState<FleetEntry[]>([]);
  const [state, setState] = useState<'loading' | 'ready' | 'error'>('loading');
  const [loadedForSession, setLoadedForSession] = useState<string | null>(null);
  const generation = useRef(0);

  const load = useCallback(async () => {
    const activeGeneration = ++generation.current;
    try {
      const [agentFleet, records] = await Promise.all([
        getJson<Fleet>('/api/agents').catch(() => null),
        Promise.all(session.caseScopes.map(async (caseId) => {
          try {
            const record = await getJson<CaseRecord>(caseUrl(caseId));
            const [releaseReadiness, history] = await Promise.all([
              getCurrentReleaseReadiness(record).catch(() => null),
              record.arrival?.state === 'ready'
                ? getJson<CaseHistory>(caseUrl(caseId, '/history')).catch(() => null)
                : Promise.resolve(null),
            ]);
            const historyUnavailable = record.arrival?.state === 'ready' && !Array.isArray(history?.events);
            const current = { ...record, releaseReadiness };
            return { record: current, progress: deriveProgress(current, historyUnavailable ? null : history), historyUnavailable };
          } catch { return null; }
        })),
      ]);
      if (activeGeneration !== generation.current) return false;
      const summaryByCase = new Map((agentFleet?.cases ?? []).map(item => [item.caseId, item.latestRun]));
      setEntries(records
        .filter((record): record is NonNullable<typeof record> => record !== null)
        .map(item => ({ ...item, agentSummary: summaryByCase.get(item.record.caseId) ?? null })));
      setLoadedForSession(session.id);
      setState(records.some(record => record === null) ? 'error' : 'ready');
      return records.every(entry => entry !== null && entry.record.releaseReadiness !== null && !entry.historyUnavailable);
    } catch {
      if (activeGeneration !== generation.current) return false;
      setLoadedForSession(session.id);
      setState('error');
      return false;
    }
  }, [session.caseScopes, session.id]);

  useEffect(() => {
    void load();
    return () => { generation.current += 1; };
  }, [load]);

  const currentSession = loadedForSession === session.id;
  return { entries: currentSession ? entries : [], state: currentSession ? state : 'loading', reload: load };
}
