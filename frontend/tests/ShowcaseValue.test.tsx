import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import ShowcaseWorkspace from '../src/showcase/ShowcaseWorkspace';
import { computeAvoidedDelayCost } from '../src/showcase/ValueAndControls';

const presenter = { id: 'presenter', displayName: 'Pat Presenter', role: 'presenter', caseScopes: ['case-001'], csrfToken: 'csrf-p' };

beforeEach(() => { vi.stubGlobal('fetch', vi.fn(async () => { throw new Error('unexpected request'); })); });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('showcase value story', () => {
  it('Value story distinguishes scenario assumptions from measured outcomes', () => {
    const base = { monthlyIdleCost: '180000', baselineMonths: '1', reductionFraction: '0.2', annualTransitions: '36' };
    expect(computeAvoidedDelayCost(base)).toEqual({ ok: true, annualAvoidedDelayCostEur: 1_296_000 });
    expect(computeAvoidedDelayCost({ ...base, baselineMonths: '2.5' })).toEqual({ ok: true, annualAvoidedDelayCostEur: 3_240_000 });
    for (const invalid of [{ baselineMonths: '-1' }, { reductionFraction: '1.5' }, { annualTransitions: '' }, { monthlyIdleCost: 'abc' }]) {
      expect(computeAvoidedDelayCost({ ...base, ...invalid }).ok).toBe(false);
    }

    render(<ShowcaseWorkspace session={presenter} onOpenNative={vi.fn()} />);
    fireEvent.click(screen.getByRole('tab', { name: 'Finance, legal and value' }));
    expect(screen.getByText(/annual avoided delay cost = monthly idle cost × baseline transition months × reduction fraction × annual transitions/)).toBeTruthy();
    expect(screen.getByLabelText('Monthly idle cost in EUR (scenario assumption)')).toBeTruthy();
    expect(screen.getByTestId('value-result').textContent).toBe('EUR 3,240,000');
    expect(within(screen.getByRole('region', { name: 'Reserve discrepancy simulation' })).getByText('EUR 8,820')).toBeTruthy();
    expect(screen.getByText(/default inputs are invented scenario assumptions/)).toBeTruthy();
    expect(screen.getByTestId('value-result').parentElement!.textContent).toContain('synthetic scenario value, not a measured saving');

    const months = screen.getByLabelText('Baseline transition months (scenario assumption)');
    fireEvent.change(months, { target: { value: '4' } });
    expect(screen.getByTestId('value-result').textContent).toBe('EUR 5,184,000');

    fireEvent.change(months, { target: { value: '-2' } });
    expect(screen.getByRole('alert').textContent).toBe('Enter a non-negative number for every assumption.');
    expect(screen.queryByTestId('value-result')).toBeNull();
    expect(months.getAttribute('aria-invalid')).toBe('true');

    const indicators = screen.getByRole('table', { name: 'Outcome indicators and evidence kind' }).textContent!;
    expect(indicators).toContain('No measurement collected');
    expect(indicators).toContain('Synthetic scenario outcome');
    expect(indicators).not.toMatch(/measured saving|achieved/i);
  });
});
