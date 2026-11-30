import assert from 'node:assert/strict';
import { readFile, readdir } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import { generateDemoMaterials, renderPdf } from '../generate-demo-materials.mjs';

const root = fileURLToPath(new URL('../../', import.meta.url));

test('all generated deliverables match their declared source bytes', async () => {
  await generateDemoMaterials(true);
});

test('each upload folder contains exactly the eight declared PDFs within intake limits', async () => {
  for (const folder of ['case-a', 'case-b', 'case-c']) {
    const location = path.join(root, 'docs/demo/materials/uploads', folder);
    const names = await readdir(location);
    assert.equal(names.length, 8);
    let total = 0;
    for (const name of names) {
      assert.ok(name.endsWith('.pdf'));
      const bytes = await readFile(path.join(location, name));
      assert.ok(bytes.length < 10 * 1024 * 1024);
      total += bytes.length;
      assert.ok(bytes.toString().startsWith('%PDF-1.4'));
      assert.doesNotMatch(bytes.toString(), /\/(?:JavaScript|JS|OpenAction|AcroForm|EmbeddedFiles|Annots)\b/);
    }
    assert.ok(total < 50 * 1024 * 1024);
  }
});

test('scenario definitions stay aligned with generated briefing index and presenter notes', async () => {
  const definitions = JSON.parse(await readFile(path.join(root, 'docs/demo/scenarios.json'), 'utf8'));
  const indexHtml = await readFile(path.join(root, 'docs/demo/materials/index.html'), 'utf8');
  const guide = await readFile(path.join(root, 'docs/demo/demo-materials.md'), 'utf8');
  const presenterSource = await readFile(path.join(root, 'frontend/src/journey/presenterMode.tsx'), 'utf8');
  for (const scenario of definitions.scenarios) {
    assert.ok(indexHtml.includes(scenario.title));
    assert.ok(indexHtml.includes(scenario.question));
    assert.ok(presenterSource.includes(`'${scenario.caseId}'`));
  }
  const numbers = paragraph => Array.from(paragraph.matchAll(/\b\d[\d,]*/g), match => Number(match[0].replaceAll(',', '')));
  const reserve = definitions.mockups.find(item => item.file === 'reserve-reconciliation');
  const [hours, rate, repeatedHours, repeatedRate, amount] = numbers(reserve.paragraphs[2]);
  const [payment, repeatedAmount, repeatedPayment, difference] = numbers(reserve.paragraphs[3]);
  const [additionalHours, sensitivity] = numbers(reserve.paragraphs[4]);
  assert.equal(hours, repeatedHours);
  assert.equal(rate, repeatedRate);
  assert.equal(hours * rate, amount);
  assert.equal(amount, repeatedAmount);
  assert.equal(payment, repeatedPayment);
  assert.equal(amount - payment, difference);
  assert.equal(additionalHours * rate, sensitivity);
  const briefing = definitions.mockups.find(item => item.file === 'transition-decision');
  const [dailyCost, days, exposure] = numbers(briefing.paragraphs[7]);
  assert.equal(dailyCost * days, exposure);
  const format = value => value.toLocaleString('en-US');
  assert.ok(guide.includes(`EUR ${format(difference)} discrepancy`));
  assert.ok(guide.includes(`${hours} hours x EUR ${format(rate)} = EUR ${format(amount)}`));
  assert.ok(guide.includes(`EUR ${format(exposure)} exposure`));
  assert.ok(guide.includes(`${days} days x EUR ${format(dailyCost)} per day`));
});

test('PDF writer paginates without dropping text and keeps exact cross-reference offsets', () => {
  const pdf = renderPdf({ title: 'Synthetic (test)', subtitle: 'Control \\ example', paragraphs: Array.from({ length: 60 }, (_, i) => `Entry ${i}`) });
  const text = pdf.toString();
  assert.match(text, /\/Count 4\b/);
  assert.ok(text.includes('(Entry 59 )'));
  assert.ok(text.includes('Synthetic \\(test\\)'));
  const start = Number(/startxref\n(\d+)/.exec(text)[1]);
  assert.equal(text.slice(start, start + 4), 'xref');
  const table = text.slice(start).split('\n');
  const count = Number(table[1].split(' ')[1]);
  for (let i = 1; i < count; i++) {
    const offset = Number(table[i + 2].slice(0, 10));
    assert.ok(text.slice(offset).startsWith(`${i} 0 obj\n`));
  }
});

test('PDF writer refuses unsupported characters and overflowing tokens rather than silently losing text', () => {
  assert.throws(() => renderPdf({ title: 'Test', subtitle: '', paragraphs: ['\u20ac'] }), /ASCII/);
  assert.throws(() => renderPdf({ title: 'Test', subtitle: '', paragraphs: ['x'.repeat(83)] }), /width/);
});

test('PDF writer supports a validated vector annotation and document-specific footer', () => {
  const pdf = renderPdf({
    title: 'Synthetic inspection',
    subtitle: '',
    paragraphs: ['Illustrative only'],
    header: 'ALTIVANE / SAMPLE DOC-INSPECTION',
    footer: 'Fictional sample document - Altivane demo',
    vectorSegments: [[100, 200, 150, 300]],
  }).toString();
  assert.ok(pdf.includes('(ALTIVANE / SAMPLE DOC-INSPECTION ) Tj'));
  assert.ok(pdf.includes('(Fictional sample document - Altivane demo) Tj'));
  assert.ok(pdf.includes('100 200 m 150 300 l S'));
  assert.throws(() => renderPdf({ title: 'Test', subtitle: '', paragraphs: [], vectorSegments: [[0, 0, 596, 1]] }), /coordinates/);
  assert.throws(() => renderPdf({ title: 'Test', subtitle: '', paragraphs: [], footer: 'x'.repeat(61) }), /width/);
});
