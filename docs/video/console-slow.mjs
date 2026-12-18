// Video: find and fix slow code in a console app, step by step (v0 -> v1 -> v2).
//   dotnet build -c Release && node docs/video/console-slow.mjs
// Output: docs/videos/console-slow.mp4
import fs from 'node:fs';
import path from 'node:path';
import { root, sh, card, captionBar, codeBlock, findBlock, listTimes, terminal, webUI, point, assemble, chromium } from './lib.mjs';

sh('dotnet build DotNetPprof.slnx -c Release --nologo -v q', { stdio: 'ignore' });
const work = fs.mkdtempSync('/tmp/video-console-slow-');
const out = path.join(root, 'docs/videos/console-slow.mp4');
const src = 'samples/TuningConsole/Program.cs';
const app = path.join(root, 'samples/TuningConsole');
const prof = v => path.join(app, `out/slow-${v}.cpu.pb.gz`);
const ms = (text, v) => +(text.match(new RegExp(`slow-${v}: (\\d+) ms`)) ?? [])[1];
const fmt = n => n.toLocaleString('en-US');

// 1. Terminal: run each version and look at its profile, like a developer would.
const runStep = (v, cls, extra = []) => terminal(`term-${v}`, work, `cd samples/TuningConsole${v === 'v0' ? ' && rm -rf out' : ''}`, [
  `Type "dotnet run -c Release -- slow ${v}"`, 'Enter', 'Sleep 7s',
  `Type "go tool pprof -top -nodecount=6 out/slow-${v}.cpu.pb.gz"`, 'Enter', 'Sleep 5s',
  'Type "clear"', 'Enter',
  ...extra,
  `Type "go tool pprof -list ${cls} out/slow-${v}.cpu.pb.gz"`, 'Enter', 'Sleep 7s',
]);
const t = { v0: runStep('v0', 'LogAnalyzerV0'), v1: runStep('v1', 'LogAnalyzerV1'), v2: runStep('v2', 'LogAnalyzerV2') };
const time = { v0: ms(t.v0, 'v0'), v1: ms(t.v1, 'v1'), v2: ms(t.v2, 'v2') };
const lines = {
  v0: listTimes(prof('v0'), 'LogAnalyzerV0.UniqueErrorCodes'),
  v1: listTimes(prof('v1'), 'LogAnalyzerV1.UniqueErrorCodes'),
  v2: listTimes(prof('v2'), 'LogAnalyzerV2.UniqueErrorCodes'),
};
console.log(time, lines);

const [a0, b0] = findBlock(src, '// v0: the first, careless version.');
const [a1, b1] = findBlock(src, '// v1: pprof showed');
const [a2, b2] = findBlock(src, '// v2 (final)');
const lineOf = (from, to, text) => {
  const s = fs.readFileSync(path.join(root, src), 'utf8').split('\n');
  for (let n = from; n <= to; n++) if (s[n - 1].includes(text)) return n;
  throw new Error(text);
};
// Lines of a version that are not in the previous one.
const changed = (from, to, pfrom, pto) => {
  const s = fs.readFileSync(path.join(root, src), 'utf8').split('\n');
  const prev = new Set(s.slice(pfrom - 1, pto).map(l => l.trim()));
  const marks = {};
  for (let n = from; n <= to; n++) if (s[n - 1].trim() && !prev.has(s[n - 1].trim()) && !s[n - 1].trim().startsWith('//')) marks[n] = { cls: 'new', note: 'changed' };
  return marks;
};

const contains0 = lineOf(a0, b0, 'codes.Contains'), regex0 = lineOf(a0, b0, 'new Regex');
const regex1 = lineOf(a1, b1, 'new Regex');

const browser = await chromium.launch();
const png = name => path.join(work, `${name}.png`);
const bar = async (name, text) => { await captionBar(browser, png(name), text); return png(name); };

// 2. Cards.
await card(browser, png('title'), `
  <span class="tag">dotnet-pprof tuning example</span>
  <h1>Find and fix slow code with pprof<br>Console app</h1>
  <h2>careless first version (v0) → fix 1 (v1) → fix 2 (v2, final)</h2>
  <ol>
    <li>Run it and get a profile (one line of code: <code>Pprof.Start</code>)</li>
    <li>Find the line that costs the most with <code>go tool pprof</code>: top, list, flame graph</li>
    <li>Fix that line</li>
    <li>Profile again to check. Still slow? Back to 2</li>
  </ol>`);
await card(browser, png('code-v0'), `
  <span class="tag">v0: careless first version</span>
  <h2>Collect the distinct error codes of 200,000 log lines</h2>
  ${codeBlock(src, a0 + 1, b0)}
  <div class="text">The whole program is just wrapped in <b>using (Pprof.Start(new() { Cpu = "out/slow-v0.cpu.pb.gz", ... }))</b></div>`,
  'v0: the code as first written');
await card(browser, png('why-v0'), `
  <span class="tag">Analysis (v0)</span>
  <h2>Line ${contains0}: ${lines.v0[contains0]}, line ${regex0}: ${lines.v0[regex0]}</h2>
  ${codeBlock(src, a0 + 1, b0, { [contains0]: { cls: 'hot', note: lines.v0[contains0] }, [regex0]: { cls: 'warm', note: lines.v0[regex0] } })}
  <div class="text"><b>codes.Contains</b> on a List is a linear search: up to 5,000 comparisons per line.<br>→ fix 1: use a <b>HashSet</b> for a set (one lookup)</div>`,
  `Fix the heaviest line, ${contains0}, first`);
await card(browser, png('code-v1'), `
  <span class="tag">v1: fix 1</span>
  <h2>List → HashSet</h2>
  ${codeBlock(src, a1 + 1, b1, changed(a1 + 1, b1, a0 + 1, b0))}`,
  'v1: two lines changed. Run it again to check');
await card(browser, png('why-v1'), `
  <span class="tag">Analysis (v1)</span>
  <h2>${fmt(time.v0)} ms → ${fmt(time.v1)} ms. Now the heaviest is line ${regex1} (${lines.v1[regex1]})</h2>
  ${codeBlock(src, a1 + 1, b1, { [regex1]: { cls: 'hot', note: lines.v1[regex1] } })}
  <div class="text"><b>new Regex(...)</b> parses and builds the pattern each time, here 200,000 times.<br>→ fix 2: build the Regex once (<b>[GeneratedRegex]</b> builds it at compile time)</div>`,
  `pprof showed the next cause: line ${regex1}`);
await card(browser, png('code-v2'), `
  <span class="tag">v2: fix 2 (final)</span>
  <h2>Build the Regex once</h2>
  ${codeBlock(src, a2 + 1, b2, changed(a2 + 1, b2, a1 + 1, b1))}`,
  'v2: the Regex is generated at build time. Run it again to check');
await card(browser, png('summary'), `
  <span class="tag">Result</span>
  <h1>${fmt(time.v0)} ms → ${fmt(time.v2)} ms (${(time.v0 / time.v2).toFixed(1)}x faster)</h1>
  <table>
    <tr><th>Version</th><th>Change</th><th>What pprof showed</th><th>Time</th></tr>
    <tr><td>v0</td><td>careless first version</td><td>line ${contains0}, List.Contains: ${lines.v0[contains0]}</td><td class="num">${fmt(time.v0)} ms</td></tr>
    <tr><td>v1</td><td>HashSet</td><td>line ${regex1}, new Regex: ${lines.v1[regex1]}</td><td class="num">${fmt(time.v1)} ms</td></tr>
    <tr><td>v2</td><td>build the Regex once</td><td>what is left is test data generation; the analysis is cheap</td><td class="num">${fmt(time.v2)} ms</td></tr>
  </table>
  <div class="text">Check which line is heavy with pprof before fixing. After fixing, profile again to check.<br>The same <b>go tool pprof</b> steps as in Go run this loop for .NET too.</div>`);

// 3. Browser: the same profiles in go tool pprof's web UI.
const big = page => page.evaluate(() => { document.body.style.zoom = '1.35'; });
await webUI(browser, prof('v0'), path.join(work, 'web-v0.webm'), async (page, base) => {
  await page.goto(`${base}/ui/flamegraph`); await big(page); await page.waitForTimeout(2000);
  await point(page, page.getByText('LogAnalyzerV0.UniqueErrorCodes', { exact: true }).first(), true);
  await page.waitForTimeout(1500);
  await page.goto(`${base}/ui/source?f=LogAnalyzerV0`); await big(page); await page.waitForTimeout(1000);
  await point(page, page.getByText('codes.Contains').first());
  await page.waitForTimeout(3000);
});
await webUI(browser, prof('v1'), path.join(work, 'web-v1.webm'), async (page, base) => {
  await page.goto(`${base}/ui/flamegraph`); await big(page); await page.waitForTimeout(2000);
  await point(page, page.getByText('LogAnalyzerV1.UniqueErrorCodes', { exact: true }).first(), true);
  await page.waitForTimeout(1000);
  await page.goto(`${base}/ui/source?f=LogAnalyzerV1`); await big(page); await page.waitForTimeout(1000);
  await point(page, page.getByText('new Regex').first());
  await page.waitForTimeout(3000);
});
await webUI(browser, prof('v2'), path.join(work, 'web-v2.webm'), async (page, base) => {
  await page.goto(`${base}/ui/flamegraph`); await big(page); await page.waitForTimeout(2500);
  await point(page, page.getByText('LogAnalyzerV2.UniqueErrorCodes', { exact: true }).first());
  await page.waitForTimeout(1500);
  await point(page, page.getByText('LogFile.Generate(int32)', { exact: true }).first());
  await page.waitForTimeout(2500);
});

// 4. One mp4.
const seg = [
  { png: png('title'), seconds: 7 },
  { png: png('code-v0'), seconds: 7 },
  { video: path.join(work, 'term-v0.mp4'), caption: await bar('c-term-v0', `Run v0: ${fmt(time.v0)} ms. top for the heavy function, list for the heavy line`) },
  { video: path.join(work, 'web-v0.webm'), caption: await bar('c-web-v0', 'Same in the web UI (go tool pprof -http=:): flame graph → source view with time per line') },
  { png: png('why-v0'), seconds: 9 },
  { png: png('code-v1'), seconds: 6 },
  { video: path.join(work, 'term-v1.mp4'), caption: await bar('c-term-v1', `Run v1: ${fmt(time.v0)} → ${fmt(time.v1)} ms. list for the next heavy line`) },
  { video: path.join(work, 'web-v1.webm'), caption: await bar('c-web-v1', `In the flame graph too, building the Regex (Regex..ctor) stands out`) },
  { png: png('why-v1'), seconds: 9 },
  { png: png('code-v2'), seconds: 6 },
  { video: path.join(work, 'term-v2.mp4'), caption: await bar('c-term-v2', `Run v2: ${fmt(time.v2)} ms. The heaviest part is now the test data generation (LogFile.Generate)`) },
  { video: path.join(work, 'web-v2.webm'), caption: await bar('c-web-v2', 'The analysis (UniqueErrorCodes) is small now. Done') },
  { png: png('summary'), seconds: 9 },
];
await browser.close();
fs.mkdirSync(path.dirname(out), { recursive: true });
assemble(seg, out, work);
console.log(`wrote ${out}`);
