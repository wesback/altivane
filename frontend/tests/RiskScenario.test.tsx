import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import ShowcaseWorkspace from '../src/showcase/ShowcaseWorkspace';
import { formatWhen } from '../src/journey/model';

const presenter = { id: 'presenter', displayName: 'Pat Presenter', role: 'presenter', caseScopes: [], csrfToken: 'csrf-p' };

beforeEach(() => { vi.stubGlobal('fetch', vi.fn(async () => { throw new Error('unexpected request'); })); });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const regimeStatus = (regime: string) => {
  const row = within(screen.getByRole('region', { name: 'Latest monitoring tick' })).getByRole('rowheader', { name: `${regime} sanctions` }).closest('tr')!;
  return row.querySelector('code')!.textContent;
};
const recommendation = () => screen.getByTestId('risk-recommendation').nextElementSibling!.textContent;

describe('risk scenario', () => {
  it('Risk ticks preserve separate regime alerts and unavailable screening', () => {
    render(<ShowcaseWorkspace session={presenter} onOpenNative={vi.fn()} />);
    fireEvent.click(screen.getByRole('tab', { name: 'Risk and regulatory' }));
    expect(screen.getByText(/no continuous live feed, no external screening service and no calibrated default probability/)).toBeTruthy();
    const next = screen.getByRole('button', { name: 'Next monitoring tick' });

    fireEvent.click(next);
    expect(['EU', 'US', 'UK'].map(regimeStatus)).toEqual(['no_match', 'no_match', 'no_match']);
    expect(recommendation()).toBe('no_alert');
    expect(screen.getByText(/Tick 1 · input time /)).toBeTruthy();

    fireEvent.click(next);
    expect(['EU', 'US', 'UK'].map(regimeStatus)).toEqual(['no_match', 'hold_recommendation', 'no_match']);
    expect(recommendation()).toBe('hold_recommendation');

    fireEvent.click(next);
    expect(['EU', 'US', 'UK'].map(regimeStatus)).toEqual(['review_required', 'hold_recommendation', 'no_match']);
    expect(screen.getByText('Synthetic matching basis: Fictional EU list copy unavailable at this scenario tick; other regimes compared as before.')).toBeTruthy();

    const alerts = within(screen.getByRole('list', { name: 'Risk alerts' })).getAllByRole('listitem');
    const signals = alerts.map(item => item.querySelector('strong')!.textContent);
    expect(signals).toEqual(['Credit', 'US sanctions', 'Credit', 'EU sanctions', 'US sanctions']);
    const unavailable = alerts[3];
    expect(unavailable.textContent).toContain('EU screening unavailable at this tick.');
    expect(within(unavailable).getByText('review_required')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'Route to specialist (simulated): tick-3-EU' }));
    const routed = within(screen.getByRole('list', { name: 'Risk alerts' })).getAllByRole('listitem')[3];
    expect(routed.textContent).toContain('Routed to specialist (simulated)');
    expect(within(routed).getByText('review_required')).toBeTruthy();
    for (const code of screen.getAllByText((_, node) => node?.tagName === 'CODE')) expect(code.textContent).not.toBe('cleared');

    fireEvent.click(next);
    expect(recommendation()).toBe('review_required');
    fireEvent.click(next);
    expect(screen.getAllByRole('status').some(node => node.textContent === 'Simulation rejected monitoring_tick: invalid_prerequisite')).toBe(true);

    fireEvent.click(screen.getByRole('button', { name: 'Cape Town Convention' }));
    const walkthrough = screen.getByRole('region', { name: 'Regulatory evidence walkthrough' });
    expect(walkthrough.textContent).toContain('Filing handover illustration; nothing is filed.');
    expect(walkthrough.textContent).toContain('Legal team handover (simulated)');
  });
});
