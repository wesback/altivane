import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import TopBar from '../src/journey/TopBar';
import { PERSONAS } from '../src/journey/model';

afterEach(cleanup);

describe('TopBar', () => {
  it('shows Connected systems navigation for every persona', () => {
    for (const persona of PERSONAS) {
      const { unmount } = render(<TopBar
        session={{ id: persona.id, displayName: persona.label, role: persona.role, caseScopes: [], csrfToken: 'csrf' }}
        mode="board" dataFlowsActive={false} onMode={vi.fn()} onHome={vi.fn()} onDataFlows={vi.fn()}
        onSwitchPersona={vi.fn()} onSignOut={vi.fn()} theme="light" onToggleTheme={vi.fn()}
      />);
      expect(screen.getByRole('button', { name: 'Connected systems' })).toBeTruthy();
      unmount();
    }
  });

  it('Showcase entry is rendered only when onShowcase is provided (Presenter Mode) and preserves existing navigation', () => {
    for (const persona of PERSONAS) {
      const onShowcase = vi.fn();
      const onMode = vi.fn();
      const onDataFlows = vi.fn();
      const show = persona.role === 'presenter';
      const { unmount } = render(<TopBar
        session={{ id: persona.id, displayName: persona.label, role: persona.role, caseScopes: [], csrfToken: 'csrf' }}
        mode="board" dataFlowsActive={false} showcaseActive={show} onShowcase={show ? onShowcase : undefined}
        onMode={onMode} onHome={vi.fn()} onDataFlows={onDataFlows}
        onSwitchPersona={vi.fn()} onSignOut={vi.fn()} theme="light" onToggleTheme={vi.fn()}
      />);
      const showcase = screen.queryByRole('button', { name: 'Showcase' });
      if (show) {
        expect(showcase?.getAttribute('aria-pressed')).toBe('true');
        expect(screen.getByRole('button', { name: 'Journey board' }).getAttribute('aria-pressed')).toBe('false');
        fireEvent.click(showcase!);
        expect(onShowcase).toHaveBeenCalledOnce();
      } else {
        expect(showcase).toBeNull();
        expect(screen.getByRole('button', { name: 'Journey board' }).getAttribute('aria-pressed')).toBe('true');
      }
      fireEvent.click(screen.getByRole('button', { name: 'Connected systems' }));
      fireEvent.click(screen.getByRole('button', { name: '3D hangar' }));
      expect(onDataFlows).toHaveBeenCalledOnce();
      expect(onMode).toHaveBeenCalledExactlyOnceWith('hangar');
      unmount();
    }
  });
});
