import { useEffect, useRef, useState } from 'react';
import type { Session } from './api';
import { PERSONAS, personaForRole } from './model';
import { AltivaneLogo } from './Art';

export type Mode = 'board' | 'hangar';

type Props = {
  session: Session;
  mode: Mode;
  dataFlowsActive: boolean;
  onMode: (mode: Mode) => void;
  onDataFlows: () => void;
  onHome: () => void;
  onSwitchPersona: (userId: string) => void;
  onSignOut: () => void;
  theme: 'light' | 'dark';
  onToggleTheme: () => void;
  showcaseActive?: boolean;
  onShowcase?: () => void;
  agentsActive?: boolean;
  onAgents?: () => void;
};

/** Renders view navigation, appearance controls, and persona switching for the signed-in user. */
export default function TopBar({ session, mode, dataFlowsActive, onMode, onDataFlows, onHome, onSwitchPersona, onSignOut, theme, onToggleTheme, showcaseActive = false, onShowcase, agentsActive = false, onAgents }: Props) {
  const [open, setOpen] = useState(false);
  const menuRef = useRef<HTMLDivElement>(null);
  const persona = personaForRole(session.role);

  useEffect(() => {
    if (!open) return;
    const close = (event: MouseEvent | KeyboardEvent) => {
      if (event instanceof KeyboardEvent ? event.key === 'Escape' : !menuRef.current?.contains(event.target as Node)) setOpen(false);
    };
    document.addEventListener('mousedown', close);
    document.addEventListener('keydown', close);
    return () => { document.removeEventListener('mousedown', close); document.removeEventListener('keydown', close); };
  }, [open]);

  return (
    <header className="av-topbar">
      <a className="av-topbar-brand" href="/" onClick={(event) => { event.preventDefault(); onHome(); }} aria-label="Altivane home">
        <AltivaneLogo inverse />
      </a>
      <span className="av-topbar-product">Asset transitions</span>

      <nav className="av-modes" aria-label="View">
        <button type="button" className={mode === 'board' && !dataFlowsActive && !showcaseActive && !agentsActive ? 'is-active' : ''}
          aria-pressed={mode === 'board' && !dataFlowsActive && !showcaseActive && !agentsActive} onClick={() => onMode('board')}>
          <svg viewBox="0 0 16 16" width="16" height="16" aria-hidden="true"><rect x="2" y="2" width="5" height="5" rx="1" /><rect x="9" y="2" width="5" height="5" rx="1" /><rect x="2" y="9" width="5" height="5" rx="1" /><rect x="9" y="9" width="5" height="5" rx="1" /></svg>
          Journey board
        </button>
        <button type="button" className={mode === 'hangar' ? 'is-active' : ''} aria-pressed={mode === 'hangar'} onClick={() => onMode('hangar')}>
          <svg viewBox="0 0 16 16" width="16" height="16" aria-hidden="true"><path d="M1 6l7-4 7 4v8h-3V9H4v5H1z" /></svg>
          3D hangar
        </button>
        <button type="button" className={dataFlowsActive ? 'is-active' : ''} aria-pressed={dataFlowsActive} onClick={onDataFlows}>
          Connected systems
        </button>
        {onAgents && (
          <button type="button" className={agentsActive ? 'is-active' : ''} aria-pressed={agentsActive} onClick={onAgents}>
            Agents
          </button>
        )}
        {onShowcase && (
          <button type="button" className={showcaseActive ? 'is-active' : ''} aria-pressed={showcaseActive} onClick={onShowcase}>
            Showcase
          </button>
        )}
      </nav>

      <div className="av-topbar-actions">
        <button type="button" className="av-icon-button" onClick={onToggleTheme} aria-label={theme === 'dark' ? 'Use light theme' : 'Use dark theme'}>
          {theme === 'dark'
            ? <svg viewBox="0 0 20 20" width="18" height="18" aria-hidden="true"><circle cx="10" cy="10" r="4" /><path d="M10 1v2M10 17v2M1 10h2M17 10h2M3.5 3.5L5 5M15 15l1.5 1.5M3.5 16.5L5 15M15 5l1.5-1.5" strokeWidth="1.6" strokeLinecap="round" /></svg>
            : <svg viewBox="0 0 20 20" width="18" height="18" aria-hidden="true"><path d="M10 2a7.5 7.5 0 1 0 8 11A6 6 0 0 1 10 2z" /></svg>}
        </button>
        <div className="av-persona-menu" ref={menuRef}>
          <button type="button" className="av-persona-trigger" aria-label={`Switch role: ${session.displayName}`} aria-haspopup="true" aria-expanded={open} onClick={() => setOpen((value) => !value)}>
            <span className={`av-persona-avatar av-role-${session.role}`} aria-hidden="true">{initials(session.displayName)}</span>
            <span className="av-persona-trigger-text">
              <strong>{session.displayName}</strong>
              <span>{persona?.label ?? session.role}</span>
            </span>
            <svg viewBox="0 0 12 12" width="12" height="12" aria-hidden="true"><path d="M2.5 4l3.5 4 3.5-4" fill="none" strokeWidth="1.6" strokeLinecap="round" /></svg>
          </button>
          {open && (
            <div className="av-menu" role="menu" aria-label="Switch persona">
              <p className="av-menu-heading">Switch persona</p>
              {PERSONAS.map((item) => (
                <button key={item.id} type="button" role="menuitemradio" aria-checked={item.id === session.id}
                  className={item.id === session.id ? 'is-current' : ''}
                  onClick={() => { setOpen(false); if (item.id !== session.id) onSwitchPersona(item.id); }}>
                  <span className={`av-persona-avatar av-role-${item.role}`} aria-hidden="true">{initials(item.label)}</span>
                  <span><strong>{item.label}</strong><span>{item.description}</span></span>
                </button>
              ))}
              <hr />
              <button type="button" role="menuitem" className="av-menu-signout" onClick={() => { setOpen(false); onSignOut(); }}>Sign out</button>
            </div>
          )}
        </div>
      </div>
    </header>
  );
}

export function initials(name: string) {
  return name.split(/\s+/).map((part) => part[0]).join('').slice(0, 2).toUpperCase();
}
