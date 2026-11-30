import { createHash } from 'node:crypto';
import { mkdir, readFile, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const caseRoot = path.join(root, 'backend', 'AirlineDemo.Api', 'Fixtures', 'aircraft-case-pack');
const materialRoot = path.join(root, 'docs', 'demo', 'materials');

const hash = data => createHash('sha256').update(data).digest('hex');
const htmlEscape = text => text.replaceAll('&', '&amp;').replaceAll('<', '&lt;')
  .replaceAll('>', '&gt;').replaceAll('"', '&quot;');
const pdfEscape = text => text.replaceAll('\\', '\\\\').replaceAll('(', '\\(').replaceAll(')', '\\)');

function documentTitle(filename) {
  return filename.split('-').map(part => part.charAt(0).toUpperCase() + part.slice(1)).join(' ');
}

function relativeDates(text) {
  return text.replace(/\{\{DATE:([^}]+)\}\}/g, (token, value) => {
    if (value === 'P0D') return 'intake date';
    const match = /^([+-])P(?:(\d+)Y)?(?:(\d+)M)?(?:(\d+)D)?$/.exec(value);
    if (!match) return token;
    const units = ['year', 'month', 'day'];
    const parts = units.flatMap((unit, index) => {
      const count = Number(match[index + 2] ?? 0);
      return count ? [`${count} ${unit}${count === 1 ? '' : 's'}`] : [];
    });
    return `${parts.join(', ')} ${match[1] === '-' ? 'before' : 'after'} intake`;
  });
}

function textLines(value, width) {
  const result = [];
  let current = '';
  for (const word of value.split(/\s+/).filter(Boolean)) {
    if (word.length > width) throw new Error('Unbreakable text exceeds the PDF width.');
    const combined = current ? `${current} ${word}` : word;
    if (combined.length > width) {
      result.push(current);
      current = word;
    } else {
      current = combined;
    }
  }
  if (current) result.push(current);
  return result;
}

export function renderPdf({ title, subtitle, paragraphs, header = 'ALTIVANE  |  SYNTHETIC DEMO', footer, vectorSegments = [] }) {
  for (const value of [title, subtitle, header, ...paragraphs, ...(footer === undefined ? [] : [footer])]) {
    if (/[^\x09\x0a\x0d\x20-\x7e]/.test(value)) throw new Error('Demo PDFs require printable ASCII text.');
  }
  if (!Array.isArray(vectorSegments) || vectorSegments.some(segment =>
    !Array.isArray(segment) || segment.length !== 4 || segment.some((value, index) =>
      !Number.isFinite(value) || value < 0 || value > (index % 2 === 0 ? 595 : 842)))) {
    throw new Error('PDF vector segments must contain finite coordinates within the page.');
  }
  const titleLines = textLines(title, 40);
  const subtitleLines = textLines(subtitle, 82);
  if (/[^\x20-\x7e]/.test(header) || textLines(header, 70).length !== 1) throw new Error('PDF header must fit one printable line.');
  if (footer !== undefined && (/[^\x20-\x7e]/.test(footer) || textLines(footer, 60).length !== 1)) {
    throw new Error('PDF footer must fit one printable line.');
  }
  if (titleLines.length > 2) throw new Error('PDF title must fit two lines.');
  if (subtitleLines.length > 2) throw new Error('PDF subtitle must fit two lines.');

  const bodyLines = paragraphs.flatMap(paragraph => [...textLines(paragraph, 82), '']);
  const pages = [];
  const linesPerPage = 34;
  for (let first = 0; first < Math.max(bodyLines.length, 1); first += linesPerPage) {
    pages.push(bodyLines.slice(first, first + linesPerPage));
  }

  const putText = (value, x, y, font, size, colour, pad = true) =>
    `${colour} rg BT /${font} ${size} Tf 1 0 0 1 ${x} ${y} Tm (${pdfEscape(value)}${pad ? ' ' : ''}) Tj ET\n`;
  const objects = [
    '<< /Type /Catalog /Pages 2 0 R >>',
    `<< /Type /Pages /Count ${pages.length} /Kids [${pages.map((_, i) => `${5 + i * 2} 0 R`).join(' ')}] >>`,
    '<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold >>',
    '<< /Type /Font /Subtype /Type1 /BaseFont /Courier >>',
  ];

  pages.forEach((lines, index) => {
    let content = '0.13 0.34 0.30 rg 0 812 595 30 re f\n';
    content += putText(header, 42, 822, 'F1', 10, '1 1 1');
    titleLines.forEach((line, i) => {
      content += putText(line, 42, 780 - i * 24, 'F1', 19, '0.11 0.20 0.22');
    });
    subtitleLines.forEach((line, i) => {
      content += putText(line, 42, 720 - i * 14, 'F2', 10, '0.23 0.30 0.31');
    });
    content += '0.73 0.82 0.78 RG 42 691 m 553 691 l S\n';
    lines.forEach((line, i) => {
      content += putText(line, 42, 670 - i * 14, 'F2', 10, '0.11 0.20 0.22');
    });
    if (index === 0 && vectorSegments.length) {
      content += '0.13 0.34 0.30 RG 1.2 w\n';
      for (const [x1, y1, x2, y2] of vectorSegments) content += `${x1} ${y1} m ${x2} ${y2} l S\n`;
    }
    content += '0.73 0.82 0.78 RG 42 69 m 553 69 l S\n';
    content += putText(footer ?? 'SYNTHETIC DEMO / NOT AN OPERATIONAL RECORD', 42, 48, 'F1', 9, '0.13 0.34 0.30', footer === undefined);
    content += putText(`Page ${index + 1} of ${pages.length}`, 450, 48, 'F2', 9, '0.23 0.30 0.31');
    const streamLength = Buffer.byteLength(content, 'ascii');
    objects.push('<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] ' +
      `/Resources << /Font << /F1 3 0 R /F2 4 0 R >> >> /Contents ${6 + index * 2} 0 R >>`);
    objects.push(`<< /Length ${streamLength} >>\nstream\n${content}endstream`);
  });

  let result = '%PDF-1.4\n';
  const offsets = [0];
  for (const [index, object] of objects.entries()) {
    offsets.push(Buffer.byteLength(result, 'ascii'));
    result += `${index + 1} 0 obj\n${object}\nendobj\n`;
  }
  const crossReference = Buffer.byteLength(result, 'ascii');
  result += `xref\n0 ${offsets.length}\n0000000000 65535 f \n`;
  for (const offset of offsets.slice(1)) result += `${String(offset).padStart(10, '0')} 00000 n \n`;
  result += `trailer\n<< /Size ${offsets.length} /Root 1 0 R >>\nstartxref\n${crossReference}\n%%EOF\n`;
  return Buffer.from(result, 'ascii');
}

const pageStyle = `
:root{font:17px/1.6 system-ui,sans-serif;color:#1c3531;background:#edf2ef}
body{max-width:1000px;margin:2rem auto;padding:0 1rem}
header,main,article{background:#fff;border:1px solid #cadbd3;padding:2rem;margin-bottom:1.5rem}
header{border-top:7px solid #24664e}
h1,h2,h3{line-height:1.2}
a{color:#145c44}
.badge{font-size:.8rem;font-weight:700;letter-spacing:.08em;color:#24664e}
.meta{border-left:4px solid #24664e;padding-left:1rem}
.grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(280px,1fr));gap:1rem}
.grid article{margin:0}
li{margin:.5rem 0}code{overflow-wrap:anywhere}
[contenteditable]{outline:2px dashed #699280;outline-offset:8px}
a:focus-visible,[contenteditable]:focus-visible{outline:3px solid #145c44;outline-offset:4px}
@page{size:A4;margin:18mm}
@media print{body{margin:0;background:#fff;font-size:11pt}header,main,article{padding:0;border:0;color:#1c3531;background:#fff}
.no-print{display:none}[contenteditable]{outline:none}article{break-inside:avoid}a{color:inherit}}
`;

function page(title, body) {
  return `<!doctype html>\n<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>${htmlEscape(title)}</title><style>${pageStyle}</style></head><body>${body}<footer><p>Review synthetic rehearsal material before presenting. It is not a certificate, invoice or legal opinion.</p></footer></body></html>\n`;
}

function editableDocument(document) {
  const paragraphs = document.paragraphs.map(text => `<p>${htmlEscape(text)}</p>`).join('\n');
  return page(document.title, `<header><p class="badge">ALTIVANE / SYNTHETIC DOCUMENT MOCKUP</p><h1>${htmlEscape(document.title)}</h1><p>${htmlEscape(document.subtitle)}</p></header>
<p class="no-print">Edit this rehearsal copy, then use Print / Save as PDF. Edits remain in this tab, are not sent to the application, and do not change the generated PDF.</p>
<main contenteditable="true" aria-label="Editable mock document">${paragraphs}</main>`);
}

export function renderMarkdownPdf(title, subtitle, markdown) {
  const readingCopy = markdown.replace(/\r\n?/g, '\n')
    .replace(/^---\n[\s\S]*?\n---\n/, '')
    .replace(/```[\s\S]*?```/g, '[See the source guide for executable commands.]')
    .replace(/\[([^\]]+)\]\([^)]+\)/g, '$1')
    .replace(/^#+ /gm, '')
    .replaceAll('`', '');
  const paragraphs = readingCopy.split(/\n\s*\n|\n(?=\|)/)
    .map(part => part.replace(/\n/g, ' ').trim())
    .filter(part => part && !/^\|[\s|:-]+\|$/.test(part));
  return renderPdf({ title, subtitle, paragraphs });
}

function catalogue(definitions, provenance) {
  const cards = definitions.scenarios.map(scenario => {
    const documents = provenance.filter(item => item.caseId === scenario.caseId);
    const links = documents.map(item => {
      const name = path.basename(item.pdf, '.pdf');
      const editable = `editable/${scenario.folder}/${name}.html`;
      return `<li><a href="${htmlEscape(item.pdf)}">${htmlEscape(documentTitle(name))} PDF</a> / <a href="${htmlEscape(editable)}">editable mockup</a></li>`;
    }).join('');
    return `<article><p class="badge">${htmlEscape(scenario.caseId)} / ${htmlEscape(scenario.model)}</p><h2>${htmlEscape(scenario.title)}</h2><p>${htmlEscape(scenario.question)}</p><p>${htmlEscape(scenario.story)}</p><p class="meta">Seeded gate: ${htmlEscape(scenario.seededGate)}</p><p>${htmlEscape(scenario.recommendation)}</p><a href="briefings/${htmlEscape(scenario.folder)}-dossier.pdf">Read scenario dossier</a><h3>Upload PDFs and editable copies</h3><ul>${links}</ul></article>`;
  }).join('\n');
  const mockups = definitions.mockups.map(item =>
    `<li><a href="mockups/${htmlEscape(item.file)}.pdf">${htmlEscape(item.title)} PDF</a> / <a href="mockups/${htmlEscape(item.file)}.html">editable mockup</a></li>`).join('');
  return page('Altivane demo materials', `<header><p class="badge">ALTIVANE / SYNTHETIC DEMO KIT</p><h1>Review the evidence</h1><p>Three fictional aircraft, three distinct review situations.</p><a href="presenter-runbook.pdf">Open printable presenter runbook</a></header>
<main><h2>Start here</h2><p>Use a fresh rehearsal store with Demo:SeedCases and Demo:SeedJourney enabled for the hangar walkthrough. Seeded history is simulated. The hangar reads the published text fixtures; these PDFs are handouts and manual-upload copies, not hangar replacements.</p>
<p>For a separate manual-intake rehearsal, sign in as Demo presenter and upload only the eight PDFs belonging to one case. Do not upload dossiers, mockups or this catalogue. A parsed package does not prove a live investigation or approval. Keep manual-intake and seeded-hangar histories in separate fresh stores.</p>
<p><a href="../demo-materials.md">Setup, recovery and walkthrough</a> | <a href="provenance.json">Source and PDF hashes</a></p></main>
<section class="grid" aria-label="Aircraft scenarios">${cards}</section>
<main><h2>Supporting workshop documents</h2><p>These examples are not imported records or completed application actions.</p><ul>${mockups}</ul><h2>Boundaries</h2><p>The demo does not issue invoices or notices, perform sanctions screening, certify airworthiness or record actual savings. Case C PDFs are readable; the seeded package processing block is simulated and can be reset by the presenter.</p></main>`);
}

export async function generateDemoMaterials(check = false) {
  const definitions = JSON.parse(await readFile(path.join(root, 'docs', 'demo', 'scenarios.json'), 'utf8'));
  const manifest = JSON.parse(await readFile(path.join(caseRoot, 'manifest.json'), 'utf8'));
  const generated = new Map();
  const provenance = [];
  const emit = (name, data) => {
    if (generated.has(name)) throw new Error(`Duplicate generated material: ${name}`);
    generated.set(name, Buffer.isBuffer(data) ? data : Buffer.from(data, 'utf8'));
  };

  for (const scenario of definitions.scenarios) {
    const record = manifest.cases.find(item => item.caseId === scenario.caseId);
    if (!record) throw new Error(`Missing manifest case: ${scenario.caseId}`);
    if (record.documents.length > 12) throw new Error(`Too many upload documents: ${scenario.caseId}`);
    const dossier = [];
    for (const entry of record.documents) {
      const bytes = await readFile(path.join(caseRoot, entry.path));
      const name = path.basename(entry.path, '.txt');
      const text = relativeDates(bytes.toString('utf8').trim());
      const document = {
        title: documentTitle(name),
        subtitle: `${scenario.caseId} | ${record.aircraftRegistration.value} | Synthetic records desk`,
        paragraphs: [
          'SYNTHETIC EVIDENCE COPY - NOT AN OPERATIONAL RECORD.',
          `Control: SYN-${scenario.folder.toUpperCase()}-${name.toUpperCase()}. Revision: fixture copy 1.`,
          `Source reference: ${entry.path}`,
          ...text.split('\n').filter(Boolean),
          `Source: ${entry.generatorReference}. This sample does not supply a signature or create missing evidence.`,
        ],
      };
      const pdf = `uploads/${scenario.folder}/${name}.pdf`;
      const pdfBytes = renderPdf(document);
      emit(pdf, pdfBytes);
      emit(`editable/${scenario.folder}/${name}.html`, editableDocument(document));
      provenance.push({ caseId: scenario.caseId, source: entry.path, sourceSha256: hash(bytes), pdf, pdfSha256: hash(pdfBytes) });
      dossier.push(`${document.title}: ${text}`);
    }
    emit(`briefings/${scenario.folder}-dossier.pdf`, renderPdf({
      title: scenario.title,
      subtitle: `${scenario.caseId} | Presenter reference only - upload the separate PDFs instead`,
      paragraphs: [scenario.question, scenario.story, `Scenario focus: ${scenario.focus}`, `Seeded gate: ${scenario.seededGate}`,
        `Recommendation: ${scenario.recommendation}`, ...dossier],
    }));
  }

  for (const document of definitions.mockups) {
    emit(`mockups/${document.file}.pdf`, renderPdf(document));
    emit(`mockups/${document.file}.html`, editableDocument(document));
  }
  const guide = await readFile(path.join(root, 'docs', 'demo', 'demo-materials.md'), 'utf8');
  emit('presenter-runbook.pdf', renderMarkdownPdf('Return-readiness demo runbook', 'Public-safe rehearsal guide | Synthetic demonstration only', guide));
  emit('provenance.json', `${JSON.stringify({ schemaVersion: 1, packVersion: manifest.packVersion, documents: provenance }, null, 2)}\n`);
  emit('index.html', catalogue(definitions, provenance));

  for (const [name, bytes] of generated) {
    const target = path.join(materialRoot, name);
    if (check) {
      if (!(await readFile(target)).equals(bytes)) throw new Error(`Generated material is stale: ${name}`);
    } else {
      await mkdir(path.dirname(target), { recursive: true });
      await writeFile(target, bytes);
    }
  }
  console.log(`${check ? 'Verified' : 'Generated'} ${generated.size} files: 24 upload PDFs, 28 editable mockups, 3 dossiers, 4 supporting PDFs and a runbook.`);
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const args = process.argv.slice(2);
  if (args.some(arg => arg !== '--check')) throw new Error('Usage: node scripts/generate-demo-materials.mjs [--check]');
  await generateDemoMaterials(args.includes('--check'));
}
