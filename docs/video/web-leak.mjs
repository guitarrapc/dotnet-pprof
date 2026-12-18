// Video: find and fix a memory leak in an ASP.NET Core API with the heap profile (v0 -> v1).
//   node docs/video/web-leak.mjs     (builds the solution first)
// Output: docs/videos/web-leak.mp4
import fs from 'node:fs';
import path from 'node:path';
import { root, sh, card, captionBar, codeBlock, findBlock, listTimes, terminal, webUI, point, assemble, chromium, startWeb, background } from './lib.mjs';

sh('dotnet build DotNetPprof.slnx -c Release --nologo -v q', { stdio: 'ignore' });
const work = fs.mkdtempSync('/tmp/video-web-leak-');
const out = path.join(root, 'docs/videos/web-leak.mp4');
const src = 'samples/TuningWeb/Program.cs';
const text = fs.readFileSync(path.join(root, src), 'utf8').split('\n');
const lineOf = (s, from = 1) => { const i = text.findIndex((l, k) => k >= from - 1 && l.includes(s)); if (i < 0) throw new Error(s); return i + 1; };
// The VHS text output repeats the screen; keep each /stats answer once, in order.
const stats = s => [...new Set([...s.matchAll(/\{"heapMB":\d+,"gen2Collections":\d+,"cachedReports":\d+\}/g)].map(m => m[0]))].map(j => JSON.parse(j));
const total = profile => sh(`go tool pprof -top -nodecount=1 '${profile}'`).match(/of (\S+) total/)[1];

// 1. For each version: start the API, send report requests, watch /stats and take a heap profile.
const steps = {};
for (const v of ['v0', 'v1']) {
  const stop = await startWeb(['--report', v]);
  try {
    const load = background(`end=$((SECONDS + 60)); for k in 1 2 3 4; do (while [ $SECONDS -lt $end ]; do curl -s "http://127.0.0.1:5300/report?id=$((RANDOM % 100))&t=$(date +%s%N)" >/dev/null; done) & done; wait`);
    const tmp = path.join(work, `pprof-${v}`);
    fs.mkdirSync(tmp);
    try {
      const statsCmd = ['Type "curl -s 127.0.0.1:5300/stats; echo"', 'Enter', 'Sleep 4s'];
      const t = terminal(`term-${v}`, work, `export PPROF_TMPDIR=${tmp} && sleep 3`, [
        ...statsCmd, ...statsCmd, ...statsCmd,
        `Type "go tool pprof 'http://127.0.0.1:5300/debug/pprof/heap?seconds=10'"`, 'Enter', 'Sleep 15s',
        'Type "top 3"', 'Enter', 'Sleep 4s',
        ...(v === 'v0' ? ['Type "list Reports"', 'Enter', 'Sleep 7s'] : []),
        'Type "quit"', 'Enter', 'Sleep 500ms',
        ...(v === 'v1' ? statsCmd : []),
      ]);
      steps[v] = { stats: stats(t), profile: path.join(tmp, fs.readdirSync(tmp)[0]) };
    } finally { load(); }
  } finally { stop(); }
  await new Promise(r => setTimeout(r, 1500));
}
const lines = listTimes(steps.v0.profile, 'Reports');
const live = { v0: total(steps.v0.profile), v1: total(steps.v1.profile) };
console.log(JSON.stringify(steps), lines, live);

const getV0 = lineOf('public static int GetV0'), renderLine = lineOf('new byte[32 * 1024]');
const dictLine = lineOf('ConcurrentDictionary<string, byte[]> Cache');
const v1 = findBlock(src, 'public static int GetV1', '        })!.Length;');
const limitLine = lineOf('AddMemoryCache(o => o.SizeLimit');
const heapSeq = v => steps[v].stats.map(s => s.heapMB).join(' → ');
const lastStats = v => steps[v].stats.at(-1);

const browser = await chromium.launch();
const png = name => path.join(work, `${name}.png`);
const bar = async (name, s) => { await captionBar(browser, png(name), s); return png(name); };

// 2. Cards.
await card(browser, png('title'), `
  <span class="tag">dotnet-pprof tuning example</span>
  <h1>Find and fix a memory leak with the heap profile<br>ASP.NET Core</h1>
  <h2>careless first version (v0) → fix (v1)</h2>
  <ol>
    <li>Symptom: the heap keeps growing with the requests</li>
    <li>From the running API: <code>go tool pprof http://…/debug/pprof/heap?seconds=10</code><br>It has what was allocated in those 10 seconds and is still alive after the full GC at the end, with where it was allocated</li>
    <li>top and list: what stays alive, and where it was allocated</li>
    <li>Fix why it stays, profile again to check</li>
  </ol>`);
await card(browser, png('code-v0'), `
  <span class="tag">v0: careless first version</span>
  <h2>GET /report?id=…&amp;t=… : render an expensive report and cache it</h2>
  ${codeBlock(src, dictLine, dictLine)}
  ${codeBlock(src, getV0, getV0)}
  ${codeBlock(src, renderLine - 3, renderLine + 3, {}, { comments: false })}`,
  'v0: the same report comes from the cache the second time… or so it seems');
await card(browser, png('why-v0'), `
  <span class="tag">Analysis (v0)</span>
  <h2>${lines[renderLine]} of the reports rendered in 10 seconds (byte[] of line ${renderLine}) are still alive</h2>
  ${codeBlock(src, renderLine, renderLine, { [renderLine]: { cls: 'hot', note: lines[renderLine] } })}
  ${codeBlock(src, getV0, getV0, { [getV0]: { cls: 'warm' } })}
  <div class="text">The caller is GetV0 on line ${getV0}. The cache key contains the client's timestamp <b>t</b>, so every key is new.<br>
  The cache never hits, every request adds a report, and the ConcurrentDictionary never removes one.<br>
  → fix: key by what the report depends on, <b>id</b>, and bound the cache (<b>IMemoryCache</b> + SizeLimit)</div>`,
  'pprof showed: the cached reports are never freed');
await card(browser, png('code-v1'), `
  <span class="tag">v1: fix</span>
  <h2>Key by id only, in a bounded IMemoryCache</h2>
  ${codeBlock(src, limitLine, limitLine, { [limitLine]: { cls: 'new', note: 'changed' } })}
  ${codeBlock(src, v1[0], v1[1], Object.fromEntries(Array.from({ length: v1[1] - v1[0] + 1 }, (_, i) => [v1[0] + i, { cls: 'new', note: i === 0 ? 'changed' : '' }])))}`,
  'v1: deploy again and check');
await card(browser, png('summary'), `
  <span class="tag">Result</span>
  <h1>The heap grows without end → stays around ${lastStats('v1').heapMB} MB</h1>
  <table>
    <tr><th>Version</th><th>Change</th><th>Heap profile (10 s)</th><th>Cached reports</th></tr>
    <tr><td>v0</td><td>careless first version</td><td>line ${renderLine}, reports: ${lines[renderLine]} alive</td><td class="num">${lastStats('v0').cachedReports.toLocaleString('en-US')} (growing)</td></tr>
    <tr><td>v1</td><td>key by id, bounded cache</td><td>${live.v1} in all</td><td class="num">${lastStats('v1').cachedReports} (100 ids)</td></tr>
  </table>
  <div class="text"><b>/debug/pprof/heap</b> works on the running app, so you see what stays alive without building a repro.</div>`);

// 3. Browser: the v0 heap profile in the web UI.
const big = page => page.evaluate(() => { document.body.style.zoom = '1.35'; });
await webUI(browser, steps.v0.profile, path.join(work, 'web-v0.webm'), async (page, base) => {
  await page.goto(`${base}/ui/flamegraph`); await big(page); await page.waitForTimeout(2000);
  await point(page, page.getByText(/^Reports\.GetV0/).first(), true);
  await page.waitForTimeout(1500);
  await page.goto(`${base}/ui/source?f=Reports`); await big(page); await page.waitForTimeout(1000);
  await point(page, page.getByText('new byte[32 * 1024]').first());
  await page.waitForTimeout(3000);
});

// 4. One mp4.
const seg = [
  { png: png('title'), seconds: 9 },
  { png: png('code-v0'), seconds: 8 },
  { video: path.join(work, 'term-v0.mp4'), caption: await bar('c-term-v0', `v0: the heap in /stats grows, ${heapSeq('v0')} MB. Get a heap profile, then top and list`) },
  { video: path.join(work, 'web-v0.webm'), caption: await bar('c-web-v0', 'Same in the web UI: flame graph → source view, the line that allocated the live memory') },
  { png: png('why-v0'), seconds: 12 },
  { png: png('code-v1'), seconds: 7 },
  { video: path.join(work, 'term-v1.mp4'), caption: await bar('c-term-v1', `v1: the heap is ${heapSeq('v1')} MB. Hardly any report alive in the heap profile. Done`) },
  { png: png('summary'), seconds: 8 },
];
await browser.close();
fs.mkdirSync(path.dirname(out), { recursive: true });
assemble(seg, out, work);
console.log(`wrote ${out}`);
