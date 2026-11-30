import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi, type MockInstance } from 'vitest';
import ShowcaseWorkspace from '../src/showcase/ShowcaseWorkspace';

const presenter = { id: 'presenter', displayName: 'Pat Presenter', role: 'presenter', caseScopes: ['case-001'], csrfToken: 'csrf-p' };

let boundaries: Record<string, MockInstance>;
beforeEach(() => {
  const xhr = vi.fn(), socket = vi.fn(), eventSource = vi.fn();
  boundaries = { fetch: vi.fn(), xhr, socket, eventSource, beacon: vi.fn() };
  vi.stubGlobal('fetch', boundaries.fetch);
  vi.stubGlobal('XMLHttpRequest', vi.fn(function XMLHttpRequest() { xhr(); }));
  vi.stubGlobal('WebSocket', vi.fn(function WebSocket() { socket(); }));
  vi.stubGlobal('EventSource', vi.fn(function EventSource() { eventSource(); }));
  Object.defineProperty(navigator, 'sendBeacon', { configurable: true, value: boundaries.beacon });
  boundaries.pushState = vi.spyOn(window.history, 'pushState');
  boundaries.replaceState = vi.spyOn(window.history, 'replaceState');
  boundaries.open = vi.spyOn(window, 'open').mockImplementation(() => null);
  boundaries.storage = vi.spyOn(Storage.prototype, 'setItem');
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); vi.restoreAllMocks(); });

const expectNoBoundaryCalls = () => {
  for (const [name, spy] of Object.entries(boundaries)) expect(spy, name).not.toHaveBeenCalled();
};
const eventCount = () => screen.queryByRole('list', { name: 'Scenario events' }) ? within(screen.getByRole('list', { name: 'Scenario events' })).getAllByRole('listitem').length : 0;

function clickEverySimulationControl() {
  const panel = () => screen.getByRole('tabpanel');
  for (const radio of within(panel()).queryAllByRole('radio')) fireEvent.click(radio);
  for (let pass = 0; pass < 3; pass += 1) {
    for (const button of within(panel()).queryAllByRole('button')) {
      if (button.textContent?.startsWith('Open native')) continue;
      fireEvent.click(button);
    }
  }
}

describe('showcase isolation', () => {
  it('Simulation actions make no network or native business writes', () => {
    const onOpenNative = vi.fn();
    render(<ShowcaseWorkspace session={presenter} onOpenNative={onOpenNative} />);
    for (const tab of ['Transition and partners', 'Risk and regulatory', 'Finance, legal and value']) {
      fireEvent.click(screen.getByRole('tab', { name: tab }));
      clickEverySimulationControl();
    }
    for (const input of screen.getAllByRole('spinbutton')) fireEvent.change(input, { target: { value: '3' } });
    expect(eventCount()).toBeGreaterThan(10);
    fireEvent.click(screen.getByRole('button', { name: 'Reset scenario' }));
    expect(eventCount()).toBe(0);
    expectNoBoundaryCalls();
    expect(onOpenNative).not.toHaveBeenCalled();
  });

  it('Mock invoices and notices never call native issue or send actions', () => {
    const onOpenNative = vi.fn();
    render(<ShowcaseWorkspace session={presenter} onOpenNative={onOpenNative} />);
    fireEvent.click(screen.getByRole('tab', { name: 'Finance, legal and value' }));

    fireEvent.click(screen.getByRole('button', { name: 'Prepare mock invoice' }));
    expect(screen.getAllByRole('status').some(node => node.textContent === 'Simulation rejected prepare_mock_invoice: invalid_prerequisite')).toBe(true);
    expect(screen.queryByRole('note', { name: 'Mock invoice' })).toBeNull();
    expect(eventCount()).toBe(0);

    fireEvent.click(screen.getByRole('button', { name: 'Accept adjustment (simulated)' }));
    expect(eventCount()).toBe(1);
    fireEvent.click(screen.getByRole('button', { name: 'Prepare mock invoice' }));
    fireEvent.click(screen.getByRole('button', { name: 'Prepare mock notice' }));
    expect(screen.getByRole('note', { name: 'Mock invoice' }).textContent).toContain('not issued');
    expect(screen.getByRole('note', { name: 'Mock notice' }).textContent).toContain('not sent');
    expect(eventCount()).toBe(3);

    fireEvent.click(screen.getByRole('tab', { name: 'Transition and partners' }));
    fireEvent.click(screen.getByRole('button', { name: 'Assemble records pack (simulated)' }));
    fireEvent.click(screen.getByRole('button', { name: 'Record technical sign-off (simulated)' }));
    expect(eventCount()).toBe(5);
    expect(screen.getByRole('list', { name: 'Scenario events' }).lastElementChild!.textContent).toMatch(/Technical director \(simulated\) simulation record_review: Simulated technical sign-off/);
    expectNoBoundaryCalls();
    expect(onOpenNative).not.toHaveBeenCalled();
  });
});
