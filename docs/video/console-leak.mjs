// Video: find and fix a memory leak in a console app with the heap profile (v0 -> v1).
//   node docs/video/console-leak.mjs     (builds the solution first)
// Output: docs/videos/console-leak.mp4
import fs from 'node:fs';
import path from 'node:path';
import { root, sh, card, captionBar, codeBlock, findBlock, listTimes, terminal, webUI, point, assemble, chromium } from './lib.mjs';

sh('dotnet build DotNetPprof.slnx -c Release --nologo -v q', { stdio: 'ignore' });
const work = fs.mkdtempSync('/tmp/video-console-leak-');
const out = path.join(root, 'docs/videos/console-leak.mp4');
const src = 'samples/TuningConsole/Program.cs';
const app = path.join(root, 'samples/TuningConsole');
const prof = v => path.join(app, `out/leak-${v}.heap.pb.gz`);
const text = fs.readFileSync(path.join(root, src), 'utf8').split('\n');
const lineOf = (s, from = 1) => { const i = text.findIndex((l, k) => k >= from - 1 && l.includes(s)); if (i < 0) throw new Error(s); return i + 1; };
// The VHS text output repeats the screen, so keep one value per job count.
const heapMB = out => Object.values(Object.fromEntries([...out.matchAll(/jobs=\s*([\d,]+)\s+heap=\s*(\d+) MB/g)].map(m => [m[1], +m[2]])));
const total = profile => sh(`go tool pprof -top -nodecount=1 '${profile}'`).match(/Total samples = (\S+)/)?.[1]
  ?? sh(`go tool pprof -top -nodecount=1 '${profile}'`).match(/of (\S+) total/)[1];

// 1. Terminal: run each version, then look at its heap profile.
const runStep = (v, extra = []) => terminal(`term-${v}`, work, `cd samples/TuningConsole${v === 'v0' ? ' && rm -rf out' : ''}`, [
  `Type "dotnet run -c Release -- leak ${v}"`, 'Enter', 'Sleep 7s',
  `Type "go tool pprof -top -nodecount=5 out/leak-${v}.heap.pb.gz"`, 'Enter', 'Sleep 6s',
  ...extra,
]);
const t = {
  v0: runStep('v0', ['Type "clear"', 'Enter', 'Type "go tool pprof -list Job..ctor out/leak-v0.heap.pb.gz"', 'Enter', 'Sleep 7s']),
  v1: runStep('v1'),
};
const heap = { v0: heapMB(t.v0), v1: heapMB(t.v1) };
const live = { v0: total(prof('v0')), v1: total(prof('v1')) };
const lines = listTimes(prof('v0'), 'Job..ctor');
console.log(heap, live, lines);

const ctor = findBlock(src, 'public Job(bool unsubscribe)', '    }');
const dispose = findBlock(src, 'public void Dispose()', '    }');
const bufferLine = lineOf('new byte[16 * 1024]'), subscribeLine = lineOf('Settings.Changed += OnSettingsChanged');
const eventLine = lineOf('public static event Action? Changed');
const newJobLine = lineOf('using var job = new Job');
const unsubscribeLines = [lineOf('if (_unsubscribe)', dispose[0]), lineOf('Settings.Changed -= OnSettingsChanged')];

const browser = await chromium.launch();
const png = name => path.join(work, `${name}.png`);
const bar = async (name, s) => { await captionBar(browser, png(name), s); return png(name); };
const last = v => heap[v].at(-1);

// 2. Cards.
await card(browser, png('title'), `
  <span class="tag">dotnet-pprof tuning example</span>
  <h1>Find and fix a memory leak with the heap profile<br>Console app</h1>
  <h2>careless first version (v0) → fix (v1)</h2>
  <ol>
    <li>Symptom: the heap keeps growing as the work goes on</li>
    <li>Get a heap profile (<code>Heap = "…heap.pb.gz"</code>).<br>It has what was allocated while recording and is still alive after the full GC at the end, with where it was allocated</li>
    <li>top and list: what stays alive, and where it was allocated</li>
    <li>Fix why it stays, profile again to check</li>
  </ol>`);
await card(browser, png('code-v0'), `
  <span class="tag">v0: careless first version</span>
  <h2>Create and run 20,000 jobs, dispose each when done</h2>
  ${codeBlock(src, newJobLine - 3, newJobLine + 4)}
  ${codeBlock(src, ctor[0] - 1, ctor[1], {}, { comments: false })}`,
  'v0: using disposes each job, so finished jobs should be collected…');
await card(browser, png('why-v0'), `
  <span class="tag">Analysis (v0)</span>
  <h2>Alive: the byte[] of line ${bufferLine} (${lines[bufferLine]}). 20,000 jobs × 16 KB ≈ all of them</h2>
  ${codeBlock(src, bufferLine, bufferLine, { [bufferLine]: { cls: 'hot', note: lines[bufferLine] } })}
  ${codeBlock(src, eventLine - 2, eventLine + 1)}
  ${codeBlock(src, ctor[0], ctor[1], { [subscribeLine]: { cls: 'warm', note: lines[subscribeLine] } }, { comments: false })}
  <div class="text">Not one finished job's buffer was freed. The delegates made on line ${subscribeLine} are alive too.<br>
  Jobs subscribe to a static event and never unsubscribe, so the event keeps every job alive.<br>
  → fix: unsubscribe in the job's Dispose<br>
  <span style="color:#6272a4">(The heap profile shows what stays alive and where it was allocated. To follow who holds it, use dotnet-gcdump.)</span></div>`,
  `pprof showed: every disposed job is still alive`);
await card(browser, png('code-v1'), `
  <span class="tag">v1: fix</span>
  <h2>Unsubscribe from the event in Dispose</h2>
  ${codeBlock(src, dispose[0], dispose[1], Object.fromEntries(unsubscribeLines.map(n => [n, { cls: 'new', note: 'changed' }])))}`,
  'v1: run it again to check');
await card(browser, png('summary'), `
  <span class="tag">Result</span>
  <h1>Heap at the end: ${last('v0')} MB → ${last('v1')} MB</h1>
  <table>
    <tr><th>Version</th><th>Change</th><th>Heap profile (alive allocations)</th><th>Heap</th></tr>
    <tr><td>v0</td><td>careless first version</td><td>line ${bufferLine}, the jobs' byte[]: ${lines[bufferLine]}</td><td class="num">${last('v0')} MB</td></tr>
    <tr><td>v1</td><td>unsubscribe in Dispose</td><td>no more jobs (${live.v1} in all)</td><td class="num">${last('v1')} MB</td></tr>
  </table>
  <div class="text">Check what stays alive with the heap profile before fixing. After fixing, profile again to check it is gone.</div>`);

// 3. Browser: the v0 heap profile in the web UI.
const big = page => page.evaluate(() => { document.body.style.zoom = '1.35'; });
await webUI(browser, prof('v0'), path.join(work, 'web-v0.webm'), async (page, base) => {
  await page.goto(`${base}/ui/flamegraph`); await big(page); await page.waitForTimeout(2000);
  await point(page, page.getByText('Job..ctor(bool)', { exact: true }).first(), true);
  await page.waitForTimeout(1500);
  await page.goto(`${base}/ui/source?f=Job..ctor`); await big(page); await page.waitForTimeout(1000);
  await point(page, page.getByText('new byte[16 * 1024]').first());
  await page.waitForTimeout(3000);
});

// 4. One mp4.
const seg = [
  { png: png('title'), seconds: 9 },
  { png: png('code-v0'), seconds: 8 },
  { video: path.join(work, 'term-v0.mp4'), caption: await bar('c-term-v0', `v0: the heap grows, ${heap.v0.join(' → ')} MB. top and list of the heap profile`) },
  { video: path.join(work, 'web-v0.webm'), caption: await bar('c-web-v0', 'Same in the web UI: flame graph → source view, the line that allocated the live memory') },
  { png: png('why-v0'), seconds: 12 },
  { png: png('code-v1'), seconds: 6 },
  { video: path.join(work, 'term-v1.mp4'), caption: await bar('c-term-v1', `v1: the heap stays at ${heap.v1.join(' → ')} MB. No Job in top either. Done`) },
  { png: png('summary'), seconds: 8 },
];
await browser.close();
fs.mkdirSync(path.dirname(out), { recursive: true });
assemble(seg, out, work);
console.log(`wrote ${out}`);
