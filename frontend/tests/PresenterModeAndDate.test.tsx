import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { formatAuditTimestamp, formatRelativeOrAudit } from '../src/journey/formatDate';
import { formatWhen } from '../src/journey/model';
import { PresenterDrawer, PresenterModeProvider } from '../src/journey/presenterMode';

beforeEach(() => {
  window.history.replaceState({}, '', '/');
  window.sessionStorage.clear();
});

afterEach(cleanup);

describe('PresenterMode', () => {
  it('is off by default and renders zero presenter chrome in the DOM', () => {
    render(
      <PresenterModeProvider>
        <PresenterDrawer activeCaseId="cp-case-a" />
      </PresenterModeProvider>,
    );
    expect(screen.queryByRole('button', { name: /Presenter notes/i })).toBeNull();
    expect(screen.queryByRole('complementary', { name: 'Presenter notes' })).toBeNull();
  });

  it('activates via ?presenter=1 query parameter and opens the side drawer on click', () => {
    window.history.replaceState({}, '', '/?presenter=1');
    render(
      <PresenterModeProvider>
        <PresenterDrawer activeCaseId="cp-case-a" />
      </PresenterModeProvider>,
    );
    const toggle = screen.getByRole('button', { name: 'Presenter notes' });
    fireEvent.click(toggle);
    const drawer = screen.getByRole('complementary', { name: 'Presenter notes' });
    expect(drawer.textContent).toContain('Missing life-limited-part history');
    expect(drawer.textContent).toContain('Environment boundary');
  });

  it('toggles on and off via Alt+Shift+P keyboard shortcut', () => {
    render(
      <PresenterModeProvider>
        <PresenterDrawer activeCaseId="cp-case-b" />
      </PresenterModeProvider>,
    );
    expect(screen.queryByRole('complementary', { name: 'Presenter notes' })).toBeNull();

    fireEvent.keyDown(window, { key: 'P', altKey: true, shiftKey: true });
    expect(screen.getByRole('complementary', { name: 'Presenter notes' }).textContent).toContain('Engine serial conflict');

    fireEvent.keyDown(window, { key: 'P', altKey: true, shiftKey: true });
    expect(screen.queryByRole('complementary', { name: 'Presenter notes' })).toBeNull();
  });
});

describe('formatDate (Europe/Brussels default)', () => {
  it('formats recent timestamps relatively and audit timestamps with Europe/Brussels timezone', () => {
    const now = new Date('2026-11-18T11:42:00Z');
    expect(formatRelativeOrAudit('2026-11-18T09:42:00Z', now)).toBe('2 h ago');
    expect(formatRelativeOrAudit('2026-11-18T11:30:00Z', now)).toBe('12 m ago');

    // 08:42 UTC in November is 09:42 CET (UTC+1) in Europe/Brussels regardless of host timezone.
    const audit = formatAuditTimestamp('2026-11-18T08:42:00Z');
    expect(audit).toMatch(/18 Nov 2026.*09:42/);
    expect(formatWhen('2026-11-18T08:42:00Z', 'Europe/Brussels', new Date('2026-11-25T08:42:00Z'))).toMatch(/18 Nov 2026.*09:42/);
  });
});
