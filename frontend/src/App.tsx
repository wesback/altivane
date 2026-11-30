import { lazy, Suspense, useCallback, useEffect, useRef, useState } from 'react';
import './styles/tokens.css';
import './styles/app.css';
import { getCurrentSession, type Session } from './journey/api';
import SignInScreen from './journey/SignInScreen';
import TopBar, { type Mode } from './journey/TopBar';
import PoolBoard from './journey/PoolBoard';
import CaseJourney from './journey/CaseJourney';
import DataFlowWalkthrough from './journey/DataFlowWalkthrough';
import { AltivaneLogo } from './journey/Art';
import { useFleet } from './journey/useFleet';
import { PresenterDrawer, PresenterModeProvider, usePresenterMode } from './journey/presenterMode';
import { useThemeControl } from './theme/themeControl';
import type { HangarEntryAppProps } from './hangar/HangarMode';

export type { HangarEntryAppProps } from './hangar/HangarMode';

const HangarMode = lazy(() => import('./hangar/HangarMode'));
const ShowcaseWorkspace = lazy(() => import('./showcase/ShowcaseWorkspace'));
const AgentOperations = lazy(() => import('./agents/AgentOperations'));

type Route = { view: 'board' } | { view: 'case'; caseId: string } | { view: 'hangar' } | { view: 'data-flows' } | { view: 'showcase' } | { view: 'agents'; caseId?: string };

function decodeRouteSegment(value: string): string | null {
  try {
    return decodeURIComponent(value);
  } catch (error) {
    if (!(error instanceof URIError)) throw error;
    return null;
  }
}

export function parseRoute(path: string): Route {
  if (path === '/hangar' || path.startsWith('/hangar/')) return { view: 'hangar' };
  if (path === '/data-flows') return { view: 'data-flows' };
  if (path === '/showcase') return { view: 'showcase' };
  const agentsMatch = /^\/agents(?:\/([^/]+))?\/?$/.exec(path);
  if (agentsMatch) {
    const caseId = agentsMatch[1] ? decodeRouteSegment(agentsMatch[1]) : undefined;
    return caseId === null ? { view: 'board' } : { view: 'agents', caseId };
  }
  const match = /^\/cases\/([^/]+)\/?$/.exec(path);
  if (match) {
    const caseId = decodeRouteSegment(match[1]);
    return caseId === null ? { view: 'board' } : { view: 'case', caseId };
  }
  return { view: 'board' };
}

const pathFor = (route: Route) => route.view === 'hangar' ? '/hangar'
  : route.view === 'case' ? `/cases/${encodeURIComponent(route.caseId)}`
    : route.view === 'data-flows' ? '/data-flows' : route.view === 'showcase' ? '/showcase'
      : route.view === 'agents' ? route.caseId ? `/agents/${encodeURIComponent(route.caseId)}` : '/agents' : '/';

export default function App(hangarProps: HangarEntryAppProps = {}) {
  const [apiState, setApiState] = useState<'checking' | 'ready' | 'unavailable'>('checking');
  const [session, setSession] = useState<Session | null>(null);
  const [sessionState, setSessionState] = useState<'checking' | 'ready' | 'unavailable'>('checking');
  const [sessionAttempt, setSessionAttempt] = useState(0);
  const [route, setRoute] = useState<Route>(() => parseRoute(window.location.pathname));
  const [notice, setNotice] = useState('');
  const [signOutError, setSignOutError] = useState('');
  const signingOut = useRef(false);

  useEffect(() => {
    let active = true;
    fetch('/api/health')
      .then((response) => { if (!response.ok) throw new Error('health'); return response.json(); })
      .then(() => { if (active) setApiState('ready'); })
      .catch(() => { if (active) setApiState('unavailable'); });
    const onPop = () => setRoute(parseRoute(window.location.pathname));
    window.addEventListener('popstate', onPop);
    return () => { active = false; window.removeEventListener('popstate', onPop); };
  }, []);

  useEffect(() => {
    const controller = new AbortController();
    let active = true;
    setSessionState('checking');
    getCurrentSession(controller.signal)
      .then((current) => {
        if (!active) return;
        setSession(current);
        setSessionState('ready');
      })
      .catch(() => {
        if (active) setSessionState('unavailable');
      });
    return () => { active = false; controller.abort(); };
  }, [sessionAttempt]);

  const navigate = useCallback((next: Route) => {
    const path = pathFor(next);
    if (window.location.pathname !== path) window.history.pushState({}, '', path);
    setRoute(next);
    window.scrollTo?.({ top: 0 });
  }, []);

  async function switchPersona(userId: string) {
    if (!session || signingOut.current) return;
    try {
      const response = await fetch('/api/auth/switch-user', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': session.csrfToken },
        body: JSON.stringify({ userId }),
      });
      if (!response.ok) throw new Error('switch');
      const next = (await response.json()) as Session;
      window.localStorage.setItem('altivane.lastUserId', next.id);
      setSession(next);
      setSignOutError('');
      setNotice(`You are now signed in as ${next.displayName}.`);
      if (route.view === 'case' && !next.caseScopes.includes(route.caseId)) navigate({ view: 'board' });
    } catch {
      setNotice('The persona could not be switched. Try again.');
    }
  }

  async function signOut() {
    if (!session || signingOut.current) return;
    signingOut.current = true;
    setSignOutError('');
    try {
      const response = await fetch('/api/auth/sign-out', { method: 'POST', headers: { 'X-CSRF-Token': session.csrfToken } });
      if (!response.ok && response.status !== 401) throw new Error('Sign-out failed');
      setSession(null);
      setNotice('');
      navigate({ view: 'board' });
    } catch {
      setSignOutError('Sign-out could not be completed. Refresh the page to restore the current session, then try again.');
    } finally {
      signingOut.current = false;
    }
  }

  if (sessionState === 'checking') return <main className="av-page"><p role="status">Checking your session…</p></main>;
  if (sessionState === 'unavailable') return (
    <div className="av-app">
      <header className="av-topbar"><span className="av-topbar-brand"><AltivaneLogo inverse /></span><span className="av-topbar-product">Asset transitions</span></header>
      <main className="av-page" id="main">
        <h1>Session unavailable</h1>
        <p className="av-notice av-notice-alert" role="alert">Your session could not be checked. Try again.</p>
        <button className="av-button av-button-primary" type="button" onClick={() => setSessionAttempt((attempt) => attempt + 1)}>Retry session check</button>
      </main>
    </div>
  );
  if (!session) return <SignInScreen apiState={apiState} onSignedIn={(next) => { setSession(next); }} />;

  return (
    <PresenterModeProvider>
      <SignedInShell key={JSON.stringify([session.id, session.role, [...session.caseScopes].sort()])} session={session} route={route} navigate={navigate} notice={notice} signOutError={signOutError} onSwitchPersona={switchPersona} onSignOut={signOut} hangarProps={hangarProps} />
    </PresenterModeProvider>
  );
}

type ShellProps = {
  session: Session;
  route: Route;
  navigate: (route: Route) => void;
  notice: string;
  signOutError: string;
  onSwitchPersona: (userId: string) => void;
  onSignOut: () => void;
  hangarProps: HangarEntryAppProps;
};

function SignedInShell({ session, route, navigate, notice, signOutError, onSwitchPersona, onSignOut, hangarProps }: ShellProps) {
  const { theme, toggle } = useThemeControl();
  const presenterMode = usePresenterMode();
  const fleet = useFleet(session);
  const mode: Mode = route.view === 'hangar' ? 'hangar' : 'board';
  const showShowcase = presenterMode.enabled && route.view === 'showcase';
  const activeCaseId = route.view === 'case' || route.view === 'agents' ? route.caseId : undefined;

  return (
    <div className={`av-app${mode === 'hangar' ? ' av-app-hangar' : ''}`}>
      <a className="av-skip" href="#main">Skip to content</a>
      <TopBar session={session} mode={mode} dataFlowsActive={route.view === 'data-flows'} theme={theme} onToggleTheme={toggle}
        onMode={(next) => navigate(next === 'hangar' ? { view: 'hangar' } : { view: 'board' })}
        onDataFlows={() => navigate({ view: 'data-flows' })}
        showcaseActive={showShowcase} onShowcase={presenterMode.enabled ? () => navigate({ view: 'showcase' }) : undefined}
        agentsActive={route.view === 'agents'} onAgents={() => navigate({ view: 'agents' })}
        onHome={() => navigate({ view: 'board' })} onSwitchPersona={onSwitchPersona} onSignOut={onSignOut} />
      <p className="av-visually-hidden" role="status">{notice}</p>
      {signOutError && <p className="av-notice av-notice-alert" role="alert">{signOutError}</p>}
      {(route.view === 'board' || (route.view === 'showcase' && !presenterMode.enabled)) && (
        <PoolBoard session={session} entries={fleet.entries} state={fleet.state} onRefresh={() => void fleet.reload()}
          onOpen={(caseId) => navigate({ view: 'case', caseId })} />
      )}
      {route.view === 'case' && (
        <CaseJourney session={session} caseId={route.caseId} onBack={() => navigate({ view: 'board' })}
          onOpenCase={(caseId) => navigate({ view: 'case', caseId })} onOpenAgents={() => navigate({ view: 'agents', caseId: route.caseId })}
          onSwitchPersona={onSwitchPersona}
          onChanged={() => void fleet.reload()} />
      )}
      {route.view === 'data-flows' && <DataFlowWalkthrough />}
      {showShowcase && (
        <Suspense fallback={<main className="av-page" id="main"><p className="av-loading" role="status">Opening the showcase…</p></main>}>
          <ShowcaseWorkspace session={session} onOpenNative={navigate} />
        </Suspense>
      )}
      {route.view === 'agents' && (
        <Suspense fallback={<main className="av-page" id="main"><p className="av-loading" role="status">Opening agent operations…</p></main>}>
          <AgentOperations key={route.caseId ?? 'fleet'} session={session} initialCaseId={route.caseId}
            onOpenCase={(caseId) => navigate({ view: 'case', caseId })}
            onSelectCase={(caseId) => navigate({ view: 'agents', caseId })}
            onSwitchPersona={onSwitchPersona}
            onChanged={() => void fleet.reload()} />
        </Suspense>
      )}
      {route.view === 'hangar' && (
        <Suspense fallback={<main className="av-page" id="main"><p className="av-loading" role="status">Opening the hangar…</p></main>}>
          <main className="av-page" id="main">
            <HangarMode {...hangarProps} session={session} onExit={() => navigate({ view: 'board' })}
              onOpenCase={(caseId) => navigate({ view: 'case', caseId })}
              fleetEntries={fleet.entries} onRefreshFleet={fleet.reload} />
          </main>
        </Suspense>
      )}
      <PresenterDrawer activeCaseId={activeCaseId} onOpenShowcase={() => navigate({ view: 'showcase' })} />
    </div>
  );
}
