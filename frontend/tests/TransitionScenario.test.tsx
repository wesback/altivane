import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import ShowcaseWorkspace from '../src/showcase/ShowcaseWorkspace';

const presenter = { id: 'presenter', displayName: 'Pat Presenter', role: 'presenter', caseScopes: ['case-001'], csrfToken: 'csrf-p' };

beforeEach(() => { vi.stubGlobal('fetch', vi.fn(async () => { throw new Error('unexpected request'); })); });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const recommendation = () => within(screen.getByRole('region', { name: 'Simulated recommendation' }));
const dependency = (label: string) => within(screen.getByRole('list', { name: 'Transition dependencies' })).getByText(label).parentElement!.querySelector('strong')!.textContent;
const status = () => screen.getAllByRole('status').find(node => node.classList.contains('av-showcase-outcome'))!.textContent;

describe('transition scenario', () => {
  it('Mro choice and partner response change the simulated transition recommendation', () => {
    render(<ShowcaseWorkspace session={presenter} onOpenNative={vi.fn()} />);
    fireEvent.click(screen.getByRole('tab', { name: 'Transition and partners' }));
    expect(recommendation().getByText('Select an MRO slot to compute a recommendation.')).toBeTruthy();

    fireEvent.click(screen.getByRole('radio', { name: /MRO slot North/ }));
    expect(recommendation().getByText(/Recommend MRO slot North \(synthetic\) with handover on scenario day 33 once 4 dependencies are met/)).toBeTruthy();
    expect(recommendation().getByText('Ferry and redelivery handover: scenario day 33')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'Message MRO M1 (synthetic)' }));
    expect(dependency('MRO slot confirmed')).toBe('Met');
    expect(screen.getByRole('list', { name: 'Partner messages' }).textContent).toContain('MRO slot North (synthetic) held for Scenario aircraft Alpha (simulated response).');
    expect(recommendation().getByText(/once 3 dependencies are met/)).toBeTruthy();

    fireEvent.click(screen.getByRole('radio', { name: /MRO slot South/ }));
    expect(dependency('MRO slot confirmed')).toBe('Pending');
    expect(recommendation().getByText(/Recommend MRO slot South \(synthetic\) with handover on scenario day 35 once 4 dependencies are met/)).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'Message Lessee L1 (synthetic)' }));
    expect(dependency('Return conditions agreed with lessee')).toBe('Met');
    expect(recommendation().getByText(/once 3 dependencies are met/)).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'Accept handover recommendation (simulated)' }));
    expect(status()).toBe('Simulation rejected approve_transition: technical_review_required');
    expect(recommendation().queryByText(/Handover recommended/)).toBeNull();
    expect(screen.getByRole('list', { name: 'Scenario events' }).textContent).not.toMatch(/dispatched|filed/);

    for (const label of ['Assemble records pack (simulated)', 'Message MRO M1 (synthetic)', 'Confirm ferry prerequisites (simulated)',
      'Record technical sign-off (simulated)', 'Record legal sign-off (simulated)', 'Accept handover recommendation (simulated)']) {
      fireEvent.click(screen.getByRole('button', { name: label }));
    }
    expect(recommendation().getByText('Handover recommended for scenario day 35 via MRO slot South (synthetic). Human handover only; nothing dispatched.')).toBeTruthy();
    const queue = screen.getByRole('table', { name: 'Synthetic portfolio priority queue' });
    expect(within(queue).getAllByRole('row')).toHaveLength(4);
    expect(screen.getByText(/Synthetic scenario total, projected idle cost/).textContent).toContain('EUR');
  });
});
