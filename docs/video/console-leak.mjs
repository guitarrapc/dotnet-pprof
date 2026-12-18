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
  <span class="tag">dotnet-pprof 改善例</span>
  <h1>メモリリークを heap プロファイルで見つけて直す<br>コンソールアプリ編</h1>
  <h2>雑な実装 (v0) → 改善 (v1)</h2>
  <ol>
    <li>症状: 処理が進むほどヒープが増え続ける</li>
    <li>heap プロファイル (<code>Heap = "…heap.pb.gz"</code>) を取る。<br>中身は「記録中に確保されて、最後のフル GC の後も生きているもの」と、その確保場所</li>
    <li>top と list で、何がどこで確保されて残っているかを見る</li>
    <li>残っている理由を直して、もう一度取って確認する</li>
  </ol>`);
await card(browser, png('code-v0'), `
  <span class="tag">v0: 雑な実装</span>
  <h2>ジョブを 20,000 回作って実行し、終わったら Dispose する</h2>
  ${codeBlock(src, newJobLine - 3, newJobLine + 4)}
  ${codeBlock(src, ctor[0] - 1, ctor[1], {}, { comments: false })}`,
  'v0: using で Dispose しているので、終わったジョブは GC で消えるはず…');
await card(browser, png('why-v0'), `
  <span class="tag">分析 (v0)</span>
  <h2>生きているのは ${bufferLine} 行目の byte[] (${lines[bufferLine]})。20,000 ジョブ × 16 KB ≒ 全部</h2>
  ${codeBlock(src, bufferLine, bufferLine, { [bufferLine]: { cls: 'hot', note: lines[bufferLine] } })}
  ${codeBlock(src, eventLine - 2, eventLine + 1)}
  ${codeBlock(src, ctor[0], ctor[1], { [subscribeLine]: { cls: 'warm', note: lines[subscribeLine] } }, { comments: false })}
  <div class="text">終わったはずのジョブのバッファが 1つも消えていない。同じジョブの ${subscribeLine} 行目で作ったデリゲートも残っている。<br>
  static なイベントに購読したまま解除しないので、イベントがジョブを最後まで参照し続けている。<br>
  → 改善: ジョブの Dispose で購読を解除する<br>
  <span style="color:#6272a4">(heap プロファイルが示すのは「何がどこで確保されて残っているか」まで。誰が参照しているかを辿るには dotnet-gcdump を使う)</span></div>`,
  `pprof で分かった: Dispose したジョブが全部残っている`);
await card(browser, png('code-v1'), `
  <span class="tag">v1: 改善</span>
  <h2>Dispose でイベントの購読を解除する</h2>
  ${codeBlock(src, dispose[0], dispose[1], Object.fromEntries(unsubscribeLines.map(n => [n, { cls: 'new', note: '変更' }])))}`,
  'v1: もう一度実行して確かめる');
await card(browser, png('summary'), `
  <span class="tag">結果</span>
  <h1>終了時のヒープ ${last('v0')} MB → ${last('v1')} MB</h1>
  <table>
    <tr><th>版</th><th>変更</th><th>heap プロファイル (生きている確保)</th><th>ヒープ</th></tr>
    <tr><td>v0</td><td>雑な実装</td><td>${bufferLine}行目 Job の byte[] が ${lines[bufferLine]}</td><td class="num">${last('v0')} MB</td></tr>
    <tr><td>v1</td><td>Dispose で購読解除</td><td>Job は消えた (全体で ${live.v1})</td><td class="num">${last('v1')} MB</td></tr>
  </table>
  <div class="text">「何が残っているか」を heap プロファイルで確かめてから直す。直したらもう一度取って、消えたことを確かめる。</div>`);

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
  { video: path.join(work, 'term-v0.mp4'), caption: await bar('c-term-v0', `v0: ヒープが ${heap.v0.join(' → ')} MB と増え続ける。heap プロファイルの top と list を見る`) },
  { video: path.join(work, 'web-v0.webm'), caption: await bar('c-web-v0', 'Web UI でも同じ: フレームグラフ → Source 表示で、生きているメモリを確保した行') },
  { png: png('why-v0'), seconds: 12 },
  { png: png('code-v1'), seconds: 6 },
  { video: path.join(work, 'term-v1.mp4'), caption: await bar('c-term-v1', `v1: ヒープは ${heap.v1.join(' → ')} MB のまま。top にも Job が出てこない。これで OK`) },
  { png: png('summary'), seconds: 8 },
];
await browser.close();
fs.mkdirSync(path.dirname(out), { recursive: true });
assemble(seg, out, work);
console.log(`wrote ${out}`);
