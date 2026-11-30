#!/usr/bin/env node
// Builds THIRD_PARTY_NOTICES.md from the packages that ship in the web client and API.
// Inputs: frontend/package-lock.json with installed node_modules, and the restored
// backend/AirlineDemo.Api/obj/project.assets.json with its NuGet package folder.
// Usage: node scripts/generate-third-party-notices.mjs [--check]
import { existsSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const outputPath = join(root, 'THIRD_PARTY_NOTICES.md');
const noticeFile = /^(licen[cs]e|copying|notice)(\.(md|txt|markdown))?$/i;
const fluentIconsNotice = {
  version: '2.0.344',
  copyright: 'Copyright (c) 2020 Microsoft Corporation',
  source: 'https://raw.githubusercontent.com/microsoft/fluentui-system-icons/f1260014e8a4fcfa6777182fd6cf082fc5e952d8/LICENSE',
};

const STANDARD_TEXTS = {
  MIT: `Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.`,
  'BSD-3-Clause': `Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.
2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.
3. Neither the name of the copyright holder nor the names of its contributors
   may be used to endorse or promote products derived from this software
   without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.`,
};

const normalize = text => text.replace(/^\uFEFF/, '').replace(/\r\n?/g, '\n').trimEnd();

function noticeFiles(directory) {
  return readdirSync(directory)
    .filter(name => noticeFile.test(name))
    .sort()
    .map(name => ({ name, text: normalize(readFileSync(join(directory, name), 'utf8')) }));
}

function npmPackages() {
  const lock = JSON.parse(readFileSync(join(root, 'frontend', 'package-lock.json'), 'utf8'));
  return Object.entries(lock.packages)
    .filter(([key, value]) => key.startsWith('node_modules/') && !value.dev && !value.devOptional)
    .map(([key, value]) => {
      const directory = join(root, 'frontend', key);
      if (!existsSync(directory)) throw new Error(`Run npm ci --prefix frontend first; missing ${key}`);
      const manifest = JSON.parse(readFileSync(join(directory, 'package.json'), 'utf8'));
      const verifiedNotice = manifest.name === '@fluentui/react-icons' ? fluentIconsNotice : undefined;
      if (verifiedNotice && value.version !== verifiedNotice.version) {
        throw new Error(`Review the upstream license for ${manifest.name} ${value.version} before generating notices`);
      }
      const author = typeof manifest.author === 'string' ? manifest.author : manifest.author?.name;
      return {
        name: key.slice('node_modules/'.length).replace(/\/node_modules\//g, ' > '),
        version: value.version,
        license: value.license ?? manifest.license ?? 'UNKNOWN',
        source: `https://www.npmjs.com/package/${manifest.name}/v/${value.version}`,
        copyright: author ? `Copyright (c) ${author}` : '',
        verifiedNotice,
        files: noticeFiles(directory),
      };
    });
}

function nugetPackages() {
  const assetsPath = join(root, 'backend', 'AirlineDemo.Api', 'obj', 'project.assets.json');
  if (!existsSync(assetsPath)) throw new Error('Run dotnet restore AirlineDemo.sln first');
  const assets = JSON.parse(readFileSync(assetsPath, 'utf8'));
  const packageRoot = assets.project?.restore?.packagesPath ?? join(homedir(), '.nuget', 'packages');
  const target = Object.values(assets.targets)[0];
  return Object.entries(target)
    .filter(([, value]) => value.type === 'package')
    .map(([key]) => {
      const [id, version] = key.split('/');
      const directory = join(packageRoot, id.toLowerCase(), version.toLowerCase());
      const nuspec = readFileSync(join(directory, `${id.toLowerCase()}.nuspec`), 'utf8');
      const expression = nuspec.match(/<license type="expression">([^<]+)<\/license>/)?.[1];
      const copyright = nuspec.match(/<copyright>([^<]+)<\/copyright>/)?.[1]?.replace(/&#169;|&copy;/g, '(c)') ?? '';
      const files = noticeFiles(directory);
      const licenseFile = nuspec.match(/<license type="file">([^<]+)<\/license>/)?.[1];
      if (licenseFile && !files.some(file => file.name === licenseFile)) {
        files.push({ name: licenseFile, text: normalize(readFileSync(join(directory, licenseFile), 'utf8')) });
      }
      return {
        name: id,
        version,
        license: expression ?? (licenseFile ? `See ${licenseFile}` : 'UNKNOWN'),
        source: `https://www.nuget.org/packages/${id}/${version}`,
        copyright,
        files,
      };
    });
}

function apacheText(packages) {
  for (const entry of packages) {
    const file = entry.files.find(candidate => /TERMS AND CONDITIONS FOR USE, REPRODUCTION, AND DISTRIBUTION/.test(candidate.text));
    if (file) return file.text.slice(file.text.indexOf('Apache License')).split(/\n\s*APPENDIX: How to apply/)[0].trimEnd();
  }
  throw new Error('No installed package supplies the Apache License 2.0 text');
}

function render() {
  const groups = [
    ['Web client (npm packages bundled into the browser application)', npmPackages()],
    ['API (NuGet runtime packages)', nugetPackages()],
  ];
  for (const [, list] of groups) list.sort((a, b) => a.name.localeCompare(b.name, 'en') || a.version.localeCompare(b.version, 'en'));
  const all = groups.flatMap(([, list]) => list);
  const unknown = all.filter(entry => /UNKNOWN/.test(entry.license));
  if (unknown.length) throw new Error(`Unknown license for: ${unknown.map(entry => entry.name).join(', ')}`);

  const standards = { ...STANDARD_TEXTS, 'Apache-2.0': apacheText(all) };
  const lines = [
    '# Third-party notices',
    '',
    'This file is generated by `node scripts/generate-third-party-notices.mjs`. Do not edit it by hand.',
    '',
    'The Altivane demonstrator includes or depends on the third-party packages listed below.',
    'Each package is licensed by its own authors under the terms shown. The project MIT',
    'License covers project-owned content only and does not relicense these packages.',
    'The container base image and the .NET and Node.js runtimes carry their own notices,',
    'which are not repeated here.',
    '',
  ];

  for (const [title, list] of groups) {
    lines.push(`## ${title}`, '', '| Package | Version | License |', '|---|---|---|');
    for (const entry of list) lines.push(`| [${entry.name}](${entry.source}) | ${entry.version} | ${entry.license} |`);
    lines.push('');
  }

  lines.push('## Package license and notice texts', '');
  for (const entry of all) {
    lines.push(`### ${entry.name} ${entry.version}`, '');
    if (entry.verifiedNotice) {
      lines.push(entry.verifiedNotice.copyright, '', `Source: ${entry.verifiedNotice.source}`, '');
    }
    if (entry.files.length) {
      for (const file of entry.files) lines.push(`From \`${file.name}\`:`, '', '```text', file.text, '```', '');
    } else {
      if (entry.copyright && !entry.verifiedNotice) lines.push(entry.copyright, '');
      lines.push(`Licensed under ${entry.license}. The package does not include a license file; see the standard text below.`, '');
    }
  }

  lines.push('## Standard license texts', '');
  for (const [name, text] of Object.entries(standards).sort(([a], [b]) => a.localeCompare(b, 'en'))) {
    lines.push(`### ${name}`, '', '```text', text, '```', '');
  }
  return `${lines.join('\n').trimEnd()}\n`;
}

const output = render();
if (process.argv.includes('--check')) {
  const current = existsSync(outputPath) ? readFileSync(outputPath, 'utf8').replace(/\r\n/g, '\n') : '';
  if (current !== output) {
    console.error('THIRD_PARTY_NOTICES.md is out of date; run node scripts/generate-third-party-notices.mjs');
    process.exit(1);
  }
  console.log('THIRD_PARTY_NOTICES.md is current');
} else {
  writeFileSync(outputPath, output);
  console.log(`Wrote ${outputPath}`);
}
