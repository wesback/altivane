import { type ReactNode } from 'react';
import { cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { HANGAR_TEST_SESSION, renderHangarMode, stubCaseApi } from './hangarAppHarness';

type CanvasProps = { children: ReactNode; onCreated?: (state: unknown) => void };
const fiber = vi.hoisted(() => ({ invalidate: vi.fn() }));
vi.mock('@react-three/fiber', async () => {
  const React = await import('react');
  return {
    useThree: (selector: (state: { invalidate: () => void }) => unknown) => selector({ invalidate: fiber.invalidate }),
    Canvas: (props: CanvasProps) => {
      const element = React.useRef<HTMLDivElement>(null);
      React.useEffect(() => { props.onCreated?.({ gl: { domElement: element.current } }); }, []);
      const children = React.Children.toArray(props.children).filter(child =>
        React.isValidElement(child) && typeof child.type === 'function');
      return React.createElement('div', { ref: element, 'data-testid': 'hangar-canvas' }, children);
    },
  };
});

function annotation(id: string) {
  const element = document.querySelector<HTMLElement>(`[data-hangar-label="${id}"]`);
  expect(element).not.toBeNull();
  return element!;
}

async function openHangar(onOpenCase = vi.fn(), onSelectedCaseChange = vi.fn()) {
  renderHangarMode({
    session: { ...HANGAR_TEST_SESSION, caseScopes: ['cp-case-a', 'cp-case-b', 'cp-case-c'] },
    hangarBrowserSupported: true,
    hangarWebGl2Probe: { webgl2: true },
    onOpenCase,
    onSelectedCaseChange,
  });
  await screen.findByTestId('hangar-canvas', {}, { timeout: 5000 });
  return { onOpenCase, onSelectedCaseChange };
}

beforeEach(() => {
  vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(() =>
    ({ x: 0, y: 0, top: 0, left: 0, right: 1280, bottom: 720, width: 1280, height: 720, toJSON: () => ({}) }));
  vi.stubGlobal('matchMedia', () => ({ matches: true }));
  vi.stubGlobal('ResizeObserver', class implements ResizeObserver {
    observe() {}
    unobserve() {}
    disconnect() {}
  });
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  sessionStorage.clear();
});

describe('Hangar toolbar production composition', () => {
  it('starts in Working with the server-named fleet and visible rack and nearest labels', async () => {
    stubCaseApi();
    const { onOpenCase, onSelectedCaseChange } = await openHangar();
    const modes = screen.getByRole('group', { name: 'Hangar view modes' });
    expect(within(modes).getAllByRole('button').map(button => [button.textContent, button.getAttribute('aria-pressed')])).toEqual([
      ['Working', 'true'], ['Overview', 'false'], ['Walk', 'false'], ['Inspect', 'false'],
    ]);
    const fleet = screen.getByRole('group', { name: 'Aircraft fleet' });
    const entries = within(fleet).getAllByRole('button');
    expect(entries.map(button => [button.getAttribute('aria-label'), button.querySelector('.hangar-fleet__category')?.textContent])).toEqual([
      ['View Air One', 'narrow-body'],
      ['View Air Two', 'regional'],
      ['View Air Three', 'wide-body'],
    ]);
    expect(screen.getByRole('button', { name: 'Open dossiers' })).toBeTruthy();
    await waitFor(() => {
      expect(annotation('data-room').textContent).toBe('Data Room');
      expect(annotation('data-room').style.display).toBe('block');
      expect(annotation('nearest-cp-case-b').textContent).toBe('Air Two');
      expect(annotation('nearest-cp-case-b').style.display).toBe('block');
    });
    const sourceLabels = Array.from(document.querySelectorAll<HTMLElement>('.hangar-scene-label--rack-unit'));
    expect(sourceLabels.map(label => label.textContent)).toEqual(['technical', 'maintenance', 'finance', 'records', 'contracts']);
    expect(sourceLabels.every(label => label.style.display === 'block')).toBe(true);

    const walk = screen.getByLabelText('Hangar 3D scene');
    const start = walk.getAttribute('data-hangar-avatar-position');
    fireEvent.click(within(fleet).getByRole('button', { name: 'View Air Three' }));
    expect(within(fleet).getByRole('button', { name: 'View Air Three' }).getAttribute('aria-pressed')).toBe('true');
    expect(within(modes).getByRole('button', { name: 'Inspect' }).getAttribute('aria-pressed')).toBe('true');
    expect(walk.getAttribute('data-hangar-avatar-position')).toBe(start);
    expect(onSelectedCaseChange).toHaveBeenCalledExactlyOnceWith('cp-case-c');
    expect(onOpenCase).not.toHaveBeenCalled();

    fireEvent.click(within(modes).getByRole('button', { name: 'Overview' }));
    await waitFor(() => expect(annotation('avatar-locator').style.display).toBe('block'));
    expect(annotation('avatar-locator').textContent).toBe('You are here');
    expect(within(modes).getByRole('button', { name: 'Overview' }).getAttribute('aria-pressed')).toBe('true');
    fireEvent.click(within(modes).getByRole('button', { name: 'Walk' }));
    expect(within(modes).getByRole('button', { name: 'Walk' }).getAttribute('aria-pressed')).toBe('true');
    fireEvent.click(within(modes).getByRole('button', { name: 'Working' }));
    expect(within(modes).getByRole('button', { name: 'Working' }).getAttribute('aria-pressed')).toBe('true');
  });

  it('keeps a manufacturer string in the server name verbatim', async () => {
    stubCaseApi();
    const original = vi.mocked(fetch);
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const response = await original(input, init);
      if (String(input) !== '/api/v1/cases') return response;
      const list = await response.json() as { cases: Array<{ name: string }> };
      list.cases[0].name = 'Fictional Aero demonstration case';
      return new Response(JSON.stringify(list), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }));
    await openHangar();
    const fleet = screen.getByRole('group', { name: 'Aircraft fleet' });
    expect(within(fleet).getByRole('button', { name: 'View Fictional Aero demonstration case' }).textContent).toBe('Fictional Aero demonstration casenarrow-body');
    expect(within(fleet).queryByRole('button', { name: 'View Fictional Aero SYN-NB-100' })).toBeNull();
  });

  it('places the production overview annotations without overlap and reports overcrowding', async () => {
    stubCaseApi();
    vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(function (this: HTMLElement) {
      const rect = this.classList.contains('hangar-camera')
        ? { left: 12, top: 12, width: 350, height: 50 }
        : { left: 0, top: 0, width: 1280, height: 720 };
      return { x: rect.left, y: rect.top, ...rect, right: rect.left + rect.width, bottom: rect.top + rect.height, toJSON: () => ({}) };
    });
    const widths = vi.spyOn(HTMLElement.prototype, 'offsetWidth', 'get').mockImplementation(function (this: HTMLElement) {
      return this.classList.contains('hangar-scene-label--rack-units') ? 84 : 96;
    });
    vi.spyOn(HTMLElement.prototype, 'offsetHeight', 'get').mockImplementation(function (this: HTMLElement) {
      return this.classList.contains('hangar-scene-label--rack-units') ? 90 : 32;
    });
    await openHangar();
    fireEvent.click(screen.getByRole('button', { name: 'Overview' }));

    await waitFor(() => {
      const positioned = Array.from(document.querySelectorAll<HTMLElement>('[data-hangar-label]'))
        .filter(element => {
          const owner = element.closest('[data-hangar-positioned]');
          return (!owner || owner === element) && element.style.display === 'block' && element.style.visibility !== 'hidden';
        });
      expect(positioned.length).toBeGreaterThanOrEqual(6);
      const boxes = positioned.map(element => {
        const match = /^translate\(([-.\d]+)px,\s*([-.\d]+)px\)(?: translate\(([-.\d]+)%,\s*([-.\d]+)%\))?$/.exec(element.style.transform);
        expect(match).not.toBeNull();
        return {
          left: Number(match![1]) + Number(match![3] ?? 0) * element.offsetWidth / 100,
          top: Number(match![2]) + Number(match![4] ?? 0) * element.offsetHeight / 100,
          width: element.offsetWidth,
          height: element.offsetHeight,
        };
      });
      for (let i = 0; i < boxes.length; i += 1) {
        expect(boxes[i].left >= 362 || boxes[i].left + boxes[i].width <= 12
          || boxes[i].top >= 62 || boxes[i].top + boxes[i].height <= 12).toBe(true);
        for (let j = 0; j < i; j += 1) {
          expect(boxes[i].left >= boxes[j].left + boxes[j].width
            || boxes[j].left >= boxes[i].left + boxes[i].width
            || boxes[i].top >= boxes[j].top + boxes[j].height
            || boxes[j].top >= boxes[i].top + boxes[i].height).toBe(true);
        }
      }
      expect(document.querySelector<HTMLElement>('[data-hangar-label-overflow]')?.style.display).toBe('none');
    });

    widths.mockReturnValue(2000);
    fireEvent.click(screen.getByRole('button', { name: 'Working' }));
    await waitFor(() => {
      const warning = document.querySelector<HTMLElement>('[data-hangar-label-overflow]');
      expect(warning?.style.display).toBe('block');
      expect(warning?.textContent).toBe('Some scene labels are hidden. Use the fleet and Open dossiers controls.');
    });
  });

  it('uses compact full aircraft labels only in a narrow overview', async () => {
    stubCaseApi();
    await openHangar();
    const host = document.querySelector<HTMLElement>('[data-hangar-label-host]')!;
    Object.defineProperty(host, 'clientWidth', { configurable: true, value: 358 });
    Object.defineProperty(host, 'clientHeight', { configurable: true, value: 474 });
    fireEvent.click(screen.getByRole('button', { name: 'Overview' }));
    const label = annotation('SYN-CP-A-AIR-001');
    await waitFor(() => expect(label.classList.contains('hangar-scene-label--compact')).toBe(true));
    expect(label.textContent).toBe('Air One\nnarrow-body\nRules-based\nRefresh the case before relying on its next action');
    expect(within(screen.getByRole('group', { name: 'Aircraft fleet' }))
      .getByRole('button', { name: 'View Air One' }).textContent).toBe('Air Onenarrow-body');
    Object.defineProperty(host, 'clientWidth', { configurable: true, value: 500 });
    fireEvent(window, new Event('resize'));
    await waitFor(() => expect(label.classList.contains('hangar-scene-label--compact')).toBe(false));
    Object.defineProperty(host, 'clientWidth', { configurable: true, value: 499 });
    fireEvent(window, new Event('resize'));
    await waitFor(() => expect(label.classList.contains('hangar-scene-label--compact')).toBe(true));
    fireEvent.click(screen.getByRole('button', { name: 'Working' }));
    await waitFor(() => expect(label.classList.contains('hangar-scene-label--compact')).toBe(false));
  });

  it('updates the overview locator after an accepted avatar step', async () => {
    stubCaseApi();
    await openHangar();
    fireEvent.click(screen.getByRole('button', { name: 'Overview' }));
    const locator = annotation('avatar-locator');
    await waitFor(() => expect(locator.style.display).toBe('block'));
    const before = locator.style.transform;
    const stage = screen.getByLabelText('Hangar 3D scene');
    const initialPosition = stage.getAttribute('data-hangar-avatar-position');
    fireEvent.keyDown(stage, { key: 'ArrowUp' });
    fireEvent.keyUp(stage, { key: 'ArrowUp' });
    expect(stage.getAttribute('data-hangar-avatar-position')).not.toBe(initialPosition);
    await waitFor(() => expect(locator.style.transform).not.toBe(before));
    const steppedPosition = stage.getAttribute('data-hangar-avatar-position');
    fireEvent.click(screen.getByRole('button', { name: 'Working' }));
    fireEvent.click(screen.getByRole('button', { name: 'Overview' }));
    await waitFor(() => expect(annotation('avatar-locator').style.display).toBe('block'));
    expect(stage.getAttribute('data-hangar-avatar-position')).toBe(steppedPosition);
    expect(annotation('avatar-locator').style.transform).not.toBe(before);
  });
});
