import { mkdtempSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { spawnSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { join, relative } from 'node:path';
import { describe, expect, it } from 'vitest';

describe('Hangar build budget wiring', () => {
  it('resolves a relative artifact path and attributes nested Windows paths', () => {
    const root = mkdtempSync(join(process.cwd(), '.hangar-budget-'));
    try {
      mkdirSync(join(root, '.vite'));
      mkdirSync(join(root, 'assets'));
      writeFileSync(join(root, '.vite', 'manifest.json'), JSON.stringify({
        'src/hangar/HangarMode.tsx': { file: 'assets/hangar.js', isEntry: true },
      }));
      writeFileSync(join(root, 'assets', 'hangar.js'), randomBytes(1_600_000));

      const result = spawnSync(process.execPath, [
        'scripts/check-hangar-budgets.mjs',
        relative(process.cwd(), root),
      ], { cwd: process.cwd(), encoding: 'utf8', timeout: 30_000 });

      expect(result.status).toBe(1);
      expect(result.stderr).toContain('Hangar build budget exceeded');
    } finally {
      rmSync(root, { recursive: true, force: true });
    }
  });

  it('Hangar build script wires supplied-artifact budget check', () => {
    const manifest = JSON.parse(readFileSync('package.json', 'utf8'));
    const build = manifest.scripts.build;
    const viteIndex = build.indexOf('vite build');
    const budgetIndex = build.indexOf('check-hangar-budgets.mjs dist');
    expect(viteIndex).toBeGreaterThanOrEqual(0);
    expect(budgetIndex).toBeGreaterThan(viteIndex);

    const app = readFileSync('src/hangar/HangarMode.tsx', 'utf8');
    expect(app).toContain("await import('./entryController')");
    expect(app).toContain('selectHangarEntry');
    expect(app).toContain('hangarLazyLoader ??');
    expect(app).not.toMatch(/@react-three\/fiber.*(?:import|from)/s);
    expect(app).not.toContain('assets/hangar/');
    expect(app).not.toMatch(/(?:fetch\(|new URL\(|import)[^\n]*(?:\.glb|\.gltf|\.ktx2|\.basis)/);

    const entry = readFileSync('src/hangar/entryController.ts', 'utf8');
    expect(entry).toContain("await import('@react-three/fiber')");
    expect(entry).toContain('selectHangarEntry');

    const canvas = readFileSync('src/hangar/HangarCanvasAdapter.tsx', 'utf8');
    expect(canvas).not.toContain('setInterval(update,16)');
    expect(canvas).toContain('new ResizeObserver(()=>{previousFrame=\'\';update();})');
    expect(canvas).toContain("window.addEventListener('resize',onResize)");
    expect(canvas).toContain('revision:labelRevision');

    const checker = readFileSync('scripts/check-hangar-budgets.mjs', 'utf8');
    expect(checker).toContain('gzipSync');
    expect(checker).toContain('hangar-build-budget.json');
    expect(checker).toContain('value.imports ?? []');
    expect(checker).toContain('value.file ? [value.file] : []');
    expect(checker).toContain('hangarFiles.has(rel)');

  });
});
