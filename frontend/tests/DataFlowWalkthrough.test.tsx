import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import DataFlowWalkthrough from '../src/journey/DataFlowWalkthrough';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('DataFlowWalkthrough', () => {
  it('shows five synthetic source domains and ordered retrieval stages', () => {
    render(<DataFlowWalkthrough />);
    const main = screen.getByRole('main');
    expect(within(main).getByRole('heading', { name: 'Connected systems', level: 1 })).toBeTruthy();
    expect(within(main).getByText('Source architecture · governed evidence intake')).toBeTruthy();
    expect(within(main).getByText(/No external source system is connected/)).toBeTruthy();
    expect(within(main).getByRole('button', { name: 'Source-system retrieval' }).getAttribute('aria-pressed')).toBe('true');
    const sourceFlow = within(main).getByRole('region', { name: 'Source-system retrieval' });
    expect(within(sourceFlow).getByText(/authorized synthetic fixture records per role/i)).toBeTruthy();
    expect(within(sourceFlow).getByText(/Coordination layer · owns workflow state and decisions/i)).toBeTruthy();
    expect(within(sourceFlow).getByText('Evidence · Discrepancies · Obligations · Approvals · Transition dependencies')).toBeTruthy();
    expect(within(sourceFlow).getByText('These source types are examples. The demo reads synthetic fixtures, not external platforms.')).toBeTruthy();
    const sourceDomains = within(sourceFlow).getByRole('list', { name: 'Source domains' });
    expect(within(sourceDomains).getAllByRole('article').map((card) =>
      within(card).getByRole('heading', { level: 3 }).textContent))
      .toEqual(['Technical', 'Maintenance', 'Finance', 'Records', 'Contracts']);
    expect(within(sourceDomains).getByText('Airworthiness data')).toBeTruthy();
    expect(within(sourceDomains).getByText('Work packages')).toBeTruthy();
    expect(within(sourceDomains).getByText('Lease and billing')).toBeTruthy();
    expect(within(sourceDomains).getByText('Document stores')).toBeTruthy();
    expect(within(sourceDomains).getByText('Obligations')).toBeTruthy();
    expect(sourceDomains.querySelectorAll('.av-df-sys-badge')).toHaveLength(11);
    for (const badge of sourceDomains.querySelectorAll('.av-df-sys-badge')) {
      expect(badge.getAttribute('aria-hidden')).toBe('true');
    }
    expect(within(sourceDomains).getByText('Technical log repository')).toBeTruthy();
    expect(within(sourceDomains).getByText('Lease obligation register')).toBeTruthy();
    expect(within(sourceDomains).queryAllByRole('link')).toHaveLength(0);
    const stages = within(main).getByRole('list', { name: 'Source retrieval stages' });
    expect([...stages.querySelectorAll('li')].map((item) => item.textContent)).toEqual([
      'Check the signed-in user’s authorization and case scope.',
      'Read permitted synthetic records from the five fixture-backed source adapters.',
      'Pin permitted evidence references to the case evidence basis.',
      'Record an audit receipt and updated case revision.',
    ]);
  });

  it('switches to the PDF intake flow using keyboard controls', async () => {
    const user = userEvent.setup();
    render(<DataFlowWalkthrough />);

    await user.tab();
    await user.tab();
    expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Uploaded PDF intake' }));
    await user.keyboard('{Enter}');

    const main = screen.getByRole('main');
    expect(within(main).getByRole('button', { name: 'Uploaded PDF intake' }).getAttribute('aria-pressed')).toBe('true');
    expect(within(main).getByRole('button', { name: 'Source-system retrieval' }).getAttribute('aria-pressed')).toBe('false');
    expect(within(main).queryByRole('list', { name: 'Source domains' })).toBeNull();
    expect([...within(main).getByRole('list', { name: 'PDF intake stages' }).querySelectorAll('li')].map((item) => item.textContent))
      .toEqual([
        'Upload a PDF records package for the case.',
        'The server validates and parses the documents.',
        'Accepted documents are pinned as evidence.',
        'Package upload does not start a specialist run or send document text to a model.',
        'A technical-review work item opens so a person can review the records.',
      ]);
  });

  it('switching flows makes no content request', () => {
    const fetchSpy = vi.fn();
    vi.stubGlobal('fetch', fetchSpy);
    render(<DataFlowWalkthrough />);

    fireEvent.click(screen.getByRole('button', { name: 'Uploaded PDF intake' }));
    fireEvent.click(screen.getByRole('button', { name: 'Source-system retrieval' }));

    expect(fetchSpy).not.toHaveBeenCalled();
  });

  it('renders no case identifiers or record references', () => {
    render(<DataFlowWalkthrough />);

    expect(screen.getByRole('heading', { name: 'Connected systems', level: 1 })).toBeTruthy();
    expect(document.body.textContent).not.toContain('cp-case-c');
    expect(document.body.textContent).not.toContain('case-c/engine-serial-record.txt');
  });
});
