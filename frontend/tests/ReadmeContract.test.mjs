import { existsSync, readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { describe, expect, it } from 'vitest';

const readmePath = '../README.md';
const readme = readFileSync(readmePath, 'utf8').replace(/\r\n/g, '\n');

describe('public-safe readiness README', () => {
  it('README_has_the_required_sections_in_order', async () => {
    const required = [
      'Purpose', 'Fictional scenario', 'Architecture', 'Run locally',
      'Configuration', 'Deployment and release', 'Evidence and evaluation', 'Limitations', 'License',
    ];
    let previous = -1;
    for (const section of required) {
      const index = readme.indexOf(`## ${section}`);
      expect(index, `missing or reordered section: ${section}`).toBeGreaterThan(previous);
      previous = index;
    }

    const deploy = readme.match(/## Deployment and release\n([\s\S]*?)(?=\n## |$)/)?.[1] ?? '';
    expect(deploy).toContain('docs/deployment.md');
    expect(deploy.replace(/^>\s?/gm, '')).toMatch(/do not verify image\s+signatures before activation/);
    expect(deploy).toContain('source-bound, signature-gated activation path');

    const commands = [
      'ASPNETCORE_URLS=http://localhost:5080 dotnet run --project backend/AirlineDemo.Api',
      'npm ci --prefix frontend',
      'npm --prefix frontend run dev',
      'npm --prefix frontend run build',
      'npm --prefix frontend test -- --run',
      'dotnet restore AirlineDemo.sln',
      'dotnet test AirlineDemo.sln --no-restore -m:1',
      'python3 scripts/tests/test_deployment_scripts.py',
      'python3 scripts/tests/test_deploy_script.py',
    ];
    for (const command of commands) expect(readme, `missing local command: ${command}`).toContain(command);
    expect(readme).toContain('Demo__Passcode');
    expect(readme).toContain('Demo__SeedCases');
    expect(readme).toContain('Demo__SeedJourney');

    const { default: viteConfig } = await import('../vite.config.ts');
    expect(viteConfig.server.proxy['/api']).toMatchObject({
      target: 'http://localhost:5080',
      changeOrigin: false,
    });
  });

  it('README_links_resolve_and_name_the_evidence', () => {
    expect(readme).toMatch(/!\[[^\]]*synthetic aircraft[^\]]*\]\(docs\/demo\/journey-board\.png\)/);
    const requiredLinks = [
      'docs/aircraft-return-readiness/README.md',
      'docs/aircraft-return-readiness/rehearsal-evidence.md',
      'docs/aircraft-return-readiness/cost-model.md',
      'docs/evidence/aircraft-return-readiness-rehearsal-checklist.md',
      'docs/deployment.md',
      'LICENSE',
    ];
    for (const link of requiredLinks) {
      expect(readme, `missing evidence link: ${link}`).toContain(link);
    }

    const evidence = readme.match(/## Evidence and evaluation\n([\s\S]*?)(?=\n## |$)/)?.[1] ?? '';
    expect(evidence).toContain('not results');
    expect(evidence).toContain('actual run');
    expect(evidence).toContain('cost model');
    expect(evidence).toContain('unapproved assumptions');

    for (const documentPath of [
      readmePath,
      '../docs/deployment.md',
      '../docs/evidence/managed-evaluation-run-checklist.md',
    ]) {
      const document = readFileSync(documentPath, 'utf8');
      const links = [...document.matchAll(/\[[^\]]*\]\(([^)]+)\)/g)].map(match => match[1]);
      for (const link of links) {
        if (/^(?:https?:|mailto:)/.test(link)) continue;
        const [target, fragment] = link.split('#');
        const path = target.split('?')[0];
        const absolute = path ? resolve(dirname(documentPath), path) : resolve(documentPath);
        expect(existsSync(absolute), `broken link in ${documentPath}: ${link}`).toBe(true);
        if (fragment && absolute.endsWith('.md')) {
          const headings = [...readFileSync(absolute, 'utf8').matchAll(/^#{1,6}\s+(.+)$/gm)]
            .map(match => match[1].trim().toLowerCase().replace(/[^\p{L}\p{N}\s-]/gu, '').replace(/\s+/g, '-'));
          expect(headings, `broken heading in ${documentPath}: ${link}`).toContain(fragment);
        }
      }
    }
  });

  it('README_contains_no_secret_shaped_values', () => {
    const patterns = [
      [/\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b/, 'GUID'],
      [/AccountKey\s*=|SharedAccessSignature\s*=/, 'account key or shared access signature'],
      [/InstrumentationKey\s*=\s*[^<\s]/i, 'InstrumentationKey value'],
      [/\b(?:password|passcode|secret)\s*=\s*(?!<[^>]+>)/i, 'password, passcode, or secret value'],
      [/\b(?:10\.\d{1,3}\.\d{1,3}\.\d{1,3}|192\.168\.\d{1,3}\.\d{1,3}|172\.(?:1[6-9]|2\d|3[01])\.\d{1,3}\.\d{1,3})\b/, 'RFC 1918 address'],
    ];
    for (const [pattern, label] of patterns) {
      expect(pattern.test(readme), `forbidden secret shape found: ${label}`).toBe(false);
    }

    const config = readme.match(/## Configuration\n([\s\S]*?)(?=\n## |$)/)?.[1] ?? '';
    expect(config).toContain('operator supplies');
    expect(config).toContain('Key Vault');

    const requiredSettings = [
      'Demo__Passcode',
      'Demo__SeedCases',
      'Demo__SeedJourney',
      'CaseState__Path',
    ];
    for (const setting of requiredSettings) {
      expect(config, `missing local configuration: ${setting}`).toContain(setting);
    }
  });
});
