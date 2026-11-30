import { createContext, useCallback, useContext, useEffect, useState, type ReactNode } from 'react';

const STORAGE_KEY = 'altivane.presenterMode';

export type PresenterModeState = {
  enabled: boolean;
  drawerOpen: boolean;
  setDrawerOpen: (open: boolean) => void;
  toggle: () => void;
  showScriptedStages: boolean;
  setShowScriptedStages: (show: boolean) => void;
};

const defaultState: PresenterModeState = {
  enabled: false,
  drawerOpen: false,
  setDrawerOpen: () => {},
  toggle: () => {},
  showScriptedStages: false,
  setShowScriptedStages: () => {},
};

const PresenterModeContext = createContext<PresenterModeState>(defaultState);

export function readInitialPresenterMode(): boolean {
  if (typeof window !== 'undefined') {
    const params = new URLSearchParams(window.location.search);
    if (params.get('presenter') === '1') {
      try { window.sessionStorage.setItem(STORAGE_KEY, '1'); } catch { /* ignore */ }
      return true;
    }
    if (params.get('presenter') === '0') {
      try { window.sessionStorage.removeItem(STORAGE_KEY); } catch { /* ignore */ }
      return false;
    }
    try {
      if (window.sessionStorage.getItem(STORAGE_KEY) === '1') return true;
    } catch { /* ignore */ }
  }
  const env = (import.meta as { env?: Record<string, string> }).env;
  return env?.VITE_PRESENTER_MODE === 'true';
}

export function PresenterModeProvider({ children, initialEnabled }: { children: ReactNode; initialEnabled?: boolean }) {
  const [enabled, setEnabled] = useState<boolean>(() => initialEnabled ?? readInitialPresenterMode());
  const [drawerOpen, setDrawerOpen] = useState(false);
  const [showScriptedStages, setShowScriptedStages] = useState(false);

  const toggle = useCallback(() => {
    const next = !enabled;
    setEnabled(next);
    try {
      if (next) window.sessionStorage.setItem(STORAGE_KEY, '1');
      else window.sessionStorage.removeItem(STORAGE_KEY);
    } catch { /* ignore */ }
    setDrawerOpen(next);
    if (!next) setShowScriptedStages(false);
  }, [enabled]);

  useEffect(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.altKey && event.shiftKey && event.key.toLowerCase() === 'p') {
        event.preventDefault();
        toggle();
      }
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [toggle]);

  return (
    <PresenterModeContext.Provider value={{ enabled, drawerOpen, setDrawerOpen, toggle, showScriptedStages, setShowScriptedStages }}>
      {children}
    </PresenterModeContext.Provider>
  );
}

export function usePresenterMode(): PresenterModeState {
  return useContext(PresenterModeContext);
}

export const PRESENTER_CASE_NOTES: Record<string, { title: string; detail: string }> = {
  'cp-case-a': {
    title: 'Missing life-limited-part history',
    detail: 'LLP-DISK-CP-A-017 is installed, but its signed back-to-birth history is missing. Illustrative walkthrough briefing is separate from live model runs.',
  },
  'cp-case-b': {
    title: 'Engine serial conflict',
    detail: 'ENG-CP-B-001 and ENG-CP-B-009 conflict across installation and shop records; neither serial is preferred automatically.',
  },
  'cp-case-c': {
    title: 'Unreadable landing-gear record',
    detail: 'The landing-gear report has a retryable processing hold; its contents are never inferred.',
  },
};

export function PresenterDrawer({
  activeCaseId,
  onOpenShowcase,
}: {
  activeCaseId?: string;
  onOpenShowcase?: () => void;
}) {
  const { enabled, drawerOpen, setDrawerOpen, toggle, showScriptedStages, setShowScriptedStages } = usePresenterMode();
  if (!enabled) return null;

  const caseNote = activeCaseId ? PRESENTER_CASE_NOTES[activeCaseId] : undefined;

  return (
    <>
      <button
        type="button"
        className="av-presenter-fab"
        aria-expanded={drawerOpen}
        onClick={() => setDrawerOpen(!drawerOpen)}
      >
        {drawerOpen ? 'Hide presenter notes' : 'Presenter notes'}
      </button>
      {drawerOpen && (
        <aside className="av-presenter-drawer" aria-label="Presenter notes">
          <div className="av-presenter-drawer-head">
            <strong>Presenter mode</strong>
            <button type="button" className="av-button av-button-ghost" onClick={toggle}>Exit presenter mode</button>
          </div>
          <p className="av-muted">
            Shortcut: <kbd>Alt</kbd>+<kbd>Shift</kbd>+<kbd>P</kbd> or <code>?presenter=1</code>. Off by default for standard users.
          </p>
          <section className="av-presenter-section">
            <h3>Environment boundary</h3>
            <p>All aircraft, lessees, source adapters, and outbound dispatches in this environment run against local reference fixtures; no external airline system is called.</p>
          </section>
          <section className="av-presenter-section">
            <h3>Walkthrough controls</h3>
            <label className="av-presenter-check">
              <input
                type="checkbox"
                checked={showScriptedStages}
                onChange={(event) => setShowScriptedStages(event.target.checked)}
              />
              <span>Show staged board markers</span>
            </label>
            {onOpenShowcase && (
              <button type="button" className="av-button av-button-secondary" onClick={onOpenShowcase}>
                Open interactive showcase
              </button>
            )}
          </section>
          {caseNote && (
            <section className="av-presenter-section">
              <h3>Case talking point</h3>
              <p><strong>{caseNote.title}</strong></p>
              <p>{caseNote.detail}</p>
            </section>
          )}
        </aside>
      )}
    </>
  );
}
