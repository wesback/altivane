import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';

const root = fileURLToPath(new URL('../../', import.meta.url));
const script = join(root, 'scripts', 'generate-third-party-notices.mjs');

test('generated icon notice retains the verified copyright and MIT permission', () => {
  execFileSync(process.execPath, [script, '--check']);
  const notices = readFileSync(join(root, 'THIRD_PARTY_NOTICES.md'), 'utf8').replace(/\r\n/g, '\n');
  const iconNotice = notices.split('### @fluentui/react-icons 2.0.344\n')[1]?.split('\n### ')[0];
  assert.ok(iconNotice);
  assert.match(iconNotice, /Copyright \(c\) 2020 Microsoft Corporation/);
  assert.match(iconNotice, /fluentui-system-icons\/f1260014e8a4fcfa6777182fd6cf082fc5e952d8\/LICENSE/);
  assert.match(iconNotice, /Licensed under MIT.*see the standard text below/);
  const mitText = notices.split('## Standard license texts\n')[1]?.split('### MIT\n')[1]?.split('\n### ')[0];
  assert.ok(mitText);
  assert.match(mitText, /Permission is hereby granted, free of charge/);
  assert.match(mitText, /The above copyright notice and this permission notice shall be included/);
});

test('a different icon version requires a fresh upstream license review', () => {
  const fixture = mkdtempSync(join(tmpdir(), 'altivane-notice-test-'));
  try {
    const scripts = join(fixture, 'scripts');
    const packageDir = join(fixture, 'frontend', 'node_modules', '@fluentui', 'react-icons');
    mkdirSync(scripts, { recursive: true });
    mkdirSync(packageDir, { recursive: true });
    copyFileSync(script, join(scripts, 'generate-third-party-notices.mjs'));
    writeFileSync(join(fixture, 'frontend', 'package-lock.json'), JSON.stringify({
      packages: { 'node_modules/@fluentui/react-icons': { version: '2.0.345', license: 'MIT' } },
    }));
    writeFileSync(join(packageDir, 'package.json'), JSON.stringify({
      name: '@fluentui/react-icons', version: '2.0.345', license: 'MIT',
    }));
    assert.throws(
      () => execFileSync(process.execPath, [join(scripts, 'generate-third-party-notices.mjs'), '--check'], { stdio: 'pipe' }),
      /Review the upstream license for @fluentui\/react-icons 2\.0\.345/,
    );
  } finally {
    rmSync(fixture, { recursive: true, force: true });
  }
});
