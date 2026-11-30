import { cleanup, fireEvent, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';

vi.mock('../src/hangar/sceneManifest.json', async (importOriginal) => {
  const original = await importOriginal<{ default: typeof import('../src/hangar/sceneManifest.json') }>();
  return { default: { ...original.default, layout: { ...original.default.layout, avatarStart: null } } };
});

import { renderHangarMode, stubCaseApi } from './hangarAppHarness';

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

it('shows the non-3D fallback without loading a scene when the entry layout is malformed', async () => {
  stubCaseApi();
  const loader = vi.fn();
  renderHangarMode({
    hangarBrowserSupported: true,
    hangarWebGl2Probe: { webgl2: true },
    hangarLazyLoader: loader,
  });

  expect(await screen.findByRole('heading', { name: '3D hangar layout is invalid' })).toBeTruthy();
  expect(screen.getByText('The scene manifest could not be validated. Use the non-3D list.')).toBeTruthy();
  expect(screen.getByRole('heading', { name: 'Data Room aircraft' })).toBeTruthy();
  expect(loader).not.toHaveBeenCalled();
});

it('retains the invalid-layout fallback through successful, failed, and recovered scene refreshes', async () => {
  stubCaseApi();
  const originalFetch = vi.mocked(fetch).getMockImplementation()!;
  let revision = 7;
  let failRefresh = false;
  vi.mocked(fetch).mockImplementation(async (input, init) => {
    const isScene = /\/api\/v1\/cases\/[^/]+\/scene$/.test(String(input));
    if (isScene && failRefresh) return new Response(null, { status: 503 });
    const response = await originalFetch(input, init);
    if (!isScene || revision === 7) return response;
    const envelope = await response.json();
    envelope.case.caseRevision = revision;
    return new Response(JSON.stringify(envelope), { status: 200, headers: { 'Content-Type': 'application/json' } });
  });

  const loader = vi.fn();
  renderHangarMode({
    hangarBrowserSupported: true,
    hangarWebGl2Probe: { webgl2: true },
    hangarLazyLoader: loader,
  });
  await screen.findByRole('heading', { name: '3D hangar layout is invalid' });
  fireEvent.click(screen.getByRole('button', { name: 'Air Two, regional' }));
  expect(screen.getByRole('dialog', { name: 'Aircraft dossiers' })).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Close dossiers' }));

  revision = 8;
  fireEvent.click(screen.getByRole('button', { name: 'Refresh Hangar scene' }));
  await waitFor(() => expect(screen.getByLabelText('Hangar retained snapshot').textContent).toContain('Revision: 8'));
  expect(screen.getByRole('heading', { name: '3D hangar layout is invalid' })).toBeTruthy();
  expect(screen.getByRole('region', { name: 'Data Room aircraft' })).toBeTruthy();
  expect(screen.queryByLabelText('Hangar 3D scene')).toBeNull();
  expect(document.querySelector('canvas')).toBeNull();
  failRefresh = true;
  failRefresh = true;
  fireEvent.click(screen.getByRole('button', { name: 'Refresh Hangar scene' }));
  expect(await screen.findByRole('heading', { name: 'Hangar data could not be loaded' })).toBeTruthy();
  expect(screen.getByRole('region', { name: 'Data Room aircraft' })).toBeTruthy();
  expect(screen.queryByLabelText('Hangar 3D scene')).toBeNull();

  failRefresh = false;
  revision = 9;
  fireEvent.click(screen.getByRole('button', { name: 'Refresh Hangar scene' }));
  await waitFor(() => expect(screen.getByLabelText('Hangar retained snapshot').textContent).toContain('Revision: 9'));
  expect(screen.getByRole('heading', { name: '3D hangar layout is invalid' })).toBeTruthy();
  expect(screen.getByRole('region', { name: 'Data Room aircraft' })).toBeTruthy();
  expect(screen.queryByLabelText('Hangar 3D scene')).toBeNull();
  expect(loader).not.toHaveBeenCalled();
});
