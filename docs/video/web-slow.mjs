// Video: find and fix a slow endpoint of an ASP.NET Core API, step by step (v0 -> v1 -> v2).
//   node docs/video/web-slow.mjs     (builds the solution first)
// Output: docs/videos/web-slow.mp4
import fs from 'node:fs';
import path from 'node:path';
import { root, sh, card, captionBar, codeBlock, listTimes, terminal, webUI, point, assemble, chromium, cumPercent, startWeb, background, p50 } from './lib.mjs';

sh('dotnet build DotNetPprof.slnx -c Release --nologo -v q', { stdio: 'ignore' });
const work = fs.mkdtempSync('/tmp/video-web-slow-');
const out = path.join(root, 'docs/videos/web-slow.mp4');
const src = 'samples/TuningWeb/Program.cs';
const url = 'http://127.0.0.1:5300/search?q=ultra%20chair%20model%204999';
const text = fs.readFileSync(path.join(root, src), 'utf8').split('\n');
const lineOf = (s, from = 1) => { const i = text.findIndex((l, k) => k >= from - 1 && l.includes(s)); if (i < 0) throw new Error(s); return i + 1; };
const method = v => [lineOf(v === 'v2' ? '// v2 (final)' : `// ${v}:`), lineOf('.ToArray();', lineOf(`public Product[] Search${v.toUpperCase()}`))];
const range = { v0: method('v0'), v1: method('v1'), v2: method('v2') };
const changed = (v, prev) => {
  const before = new Set(text.slice(range[prev][0] - 1, range[prev][1]).map(l => l.trim()));
  const marks = {};
  for (let n = range[v][0]; n <= range[v][1]; n++) {
    const l = text[n - 1].trim();
    if (l && !l.startsWith('//') && !before.has(l)) marks[n] = { cls: 'new', note: 'changed' };
  }
  return marks;
};

// 1. For each version: start the API, measure the latency, put it under load and profile it.
const steps = {};
for (const v of ['v0', 'v1', 'v2']) {
  const stop = await startWeb(['--search', v]);
  try {
    const latency = p50(url);
    const load = background(`end=$((SECONDS + 40)); for k in 1 2 3 4; do (while [ $SECONDS -lt $end ]; do curl -s '${url}' >/dev/null; done) & done; wait`);
    const tmp = path.join(work, `pprof-${v}`);
    fs.mkdirSync(tmp);
    try {
      terminal(`term-${v}`, work, `export PPROF_TMPDIR=${tmp}`, [
        `Type "go tool pprof 'http://127.0.0.1:5300/debug/pprof/profile?seconds=5'"`, 'Enter', 'Sleep 10s',
        'Type "top 5"', 'Enter', 'Sleep 4s',
        ...(v === 'v1' ? ['Type "list SearchV1"', 'Enter', 'Sleep 6s'] : []),
        'Type "quit"', 'Enter', 'Sleep 500ms',
      ]);
    } finally { load(); }
    const profile = path.join(tmp, fs.readdirSync(tmp)[0]);
    steps[v] = { latency, profile };
  } finally { stop(); }
  await new Promise(r => setTimeout(r, 1500));
}
const sortPct = cumPercent(steps.v0.profile, 'ArraySortHelper');
const lowerPct = cumPercent(steps.v1.profile, 'ChangeCaseCommon');
const whereLine = lineOf('p.Name.ToLower().Contains', range.v1[0]);
const v1Lines = listTimes(steps.v1.profile, 'SearchV1');
const v0Lines = listTimes(steps.v0.profile, 'SearchV0');
console.log(Object.fromEntries(Object.entries(steps).map(([k, s]) => [k, s.latency])), { sortPct, lowerPct, v1Lines });

const browser = await chromium.launch();
const png = name => path.join(work, `${name}.png`);
const bar = async (name, t) => { await captionBar(browser, png(name), t); return png(name); };
const ms = v => `${steps[v].latency} ms`;

// 2. Cards.
const mapLine = lineOf('app.MapGet("/search"');
await card(browser, png('title'), `
  <span class="tag">dotnet-pprof tuning example</span>
  <h1>Find and fix a slow API with pprof<br>ASP.NET Core</h1>
  <h2>careless first version (v0) → fix 1 (v1) → fix 2 (v2, final)</h2>
  <ol>
    <li>Add one line to the API: <code>app.MapPprof()</code></li>
    <li>While it is under load: <code>go tool pprof http://…/debug/pprof/profile</code></li>
    <li>Find the cause with top, the flame graph and list, and fix it</li>
    <li>Deploy again, take another profile and check</li>
  </ol>`);
await card(browser, png('code-v0'), `
  <span class="tag">v0: careless first version</span>
  <h2>GET /search?q=… : search 50,000 products by name, return the first 20 in name order</h2>
  ${codeBlock(src, mapLine, mapLine)}
  ${codeBlock(src, range.v0[0] + 1, range.v0[1])}`,
  `v0: ${ms('v0')} per request (median, no load)`);
await card(browser, png('why-v0'), `
  <span class="tag">Analysis (v0)</span>
  <h2>${sortPct}% of the CPU is sorting (ArraySortHelper.Sort → IntroSort), on the foreach line</h2>
  ${codeBlock(src, range.v0[0] + 1, range.v0[1], { [lineOf('.OrderBy(p => p.Name)', range.v0[0])]: { cls: 'hot', note: v0Lines[lineOf('.OrderBy(p => p.Name)', range.v0[0])] ?? `${sortPct}%` } })}
  <div class="text">Every request <b>sorts all 50,000 products by name</b> before searching.<br>The products do not change → fix 1: sort <b>once</b> and reuse it</div>`,
  'Fix the biggest cause first');
await card(browser, png('code-v1'), `
  <span class="tag">v1: fix 1</span>
  <h2>Sort once</h2>
  ${codeBlock(src, range.v1[0] + 2, range.v1[1], changed('v1', 'v0'))}`,
  'Deploy v1 and take another profile');
await card(browser, png('why-v1'), `
  <span class="tag">Analysis (v1)</span>
  <h2>${ms('v0')} → ${ms('v1')}. Next: line ${whereLine}, ToLower (ChangeCaseCommon) is ${lowerPct}% of the CPU</h2>
  ${codeBlock(src, range.v1[0] + 2, range.v1[1], { [whereLine]: { cls: 'hot', note: v1Lines[whereLine] ?? `${lowerPct}%` } })}
  <div class="text"><b>p.Name.ToLower()</b> and <b>q.ToLower()</b> make two new strings per product (50,000 × 2) per request.<br>→ fix 2: compare ignoring case, without making strings (<b>StringComparison.OrdinalIgnoreCase</b>)</div>`,
  `list SearchV1 pointed at line ${whereLine}`);
await card(browser, png('code-v2'), `
  <span class="tag">v2: fix 2 (final)</span>
  <h2>Compare without copying</h2>
  ${codeBlock(src, range.v2[0] + 2, range.v2[1], changed('v2', 'v1'))}`,
  'Deploy v2 and take another profile');
await card(browser, png('summary'), `
  <span class="tag">Result</span>
  <h1>${ms('v0')} → ${ms('v2')} per request (median)</h1>
  <table>
    <tr><th>Version</th><th>Change</th><th>What pprof showed</th><th>Median</th></tr>
    <tr><td>v0</td><td>careless first version</td><td>sorting is ${sortPct}% of the CPU</td><td class="num">${ms('v0')}</td></tr>
    <tr><td>v1</td><td>sort once</td><td>line ${whereLine}, ToLower: ${lowerPct}%</td><td class="num">${ms('v1')}</td></tr>
    <tr><td>v2</td><td>compare with OrdinalIgnoreCase</td><td>the search is small now</td><td class="num">${ms('v2')}</td></tr>
  </table>
  <div class="text">Point <b>go tool pprof URL</b> at the API as it runs in production.<br>No restart, no agent: the same steps as in Go take you to the cause.</div>`);

// 3. Browser.
const big = page => page.evaluate(() => { document.body.style.zoom = '1.25'; });
await webUI(browser, steps.v0.profile, path.join(work, 'web-v0.webm'), async (page, base) => {
  await page.goto(`${base}/ui/flamegraph`); await big(page); await page.waitForTimeout(2000);
  await point(page, page.getByText('Catalog.SearchV0(class System.String)', { exact: true }).first(), true);
  await page.waitForTimeout(1000);
  await page.locator('#search').click();
  await page.keyboard.type('Sort', { delay: 150 });
  await page.waitForTimeout(3000);
});
await webUI(browser, steps.v1.profile, path.join(work, 'web-v1.webm'), async (page, base) => {
  await page.goto(`${base}/ui/flamegraph`); await big(page); await page.waitForTimeout(2000);
  await point(page, page.getByText('Catalog.SearchV1(class System.String)', { exact: true }).first(), true);
  await page.waitForTimeout(1500);
  await page.goto(`${base}/ui/source?f=SearchV1`); await big(page); await page.waitForTimeout(1000);
  await point(page, page.getByText('p.Name.ToLower().Contains').first());
  await page.waitForTimeout(3000);
});
await webUI(browser, steps.v2.profile, path.join(work, 'web-v2.webm'), async (page, base) => {
  await page.goto(`${base}/ui/flamegraph`); await big(page); await page.waitForTimeout(2000);
  await point(page, page.getByText('Catalog.SearchV2(class System.String)', { exact: true }).first());
  await page.waitForTimeout(2500);
});

// 4. One mp4.
const seg = [
  { png: png('title'), seconds: 7 },
  { png: png('code-v0'), seconds: 8 },
  { video: path.join(work, 'term-v0.mp4'), caption: await bar('c-term-v0', 'A 5 second CPU profile under load. top: IntroSort (sorting) is the heaviest') },
  { video: path.join(work, 'web-v0.webm'), caption: await bar('c-web-v0', `Flame graph: under SearchV0 it is almost all sorting. Type Sort in the search box to highlight it`) },
  { png: png('why-v0'), seconds: 9 },
  { png: png('code-v1'), seconds: 6 },
  { video: path.join(work, 'term-v1.mp4'), caption: await bar('c-term-v1', `v1: ${ms('v0')} → ${ms('v1')}. top, then list SearchV1 for the line of the next cause`) },
  { video: path.join(work, 'web-v1.webm'), caption: await bar('c-web-v1', 'Flame graph → source view: ToLower (ChangeCaseCommon) on the if line') },
  { png: png('why-v1'), seconds: 9 },
  { png: png('code-v2'), seconds: 6 },
  { video: path.join(work, 'term-v2.mp4'), caption: await bar('c-term-v2', `v2: ${ms('v2')}. The search hardly shows up in top any more`) },
  { video: path.join(work, 'web-v2.webm'), caption: await bar('c-web-v2', 'What is left is Kestrel and the thread pool. Done') },
  { png: png('summary'), seconds: 9 },
];
await browser.close();
fs.mkdirSync(path.dirname(out), { recursive: true });
assemble(seg, out, work);
console.log(`wrote ${out}`);
