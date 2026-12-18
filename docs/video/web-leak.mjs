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
  <span class="tag">dotnet-pprof 改善例</span>
  <h1>メモリリークを heap プロファイルで見つけて直す<br>ASP.NET Core 編</h1>
  <h2>雑な実装 (v0) → 改善 (v1)</h2>
  <ol>
    <li>症状: リクエストを受けるほどヒープが増え続ける</li>
    <li>動いている API から <code>go tool pprof http://…/debug/pprof/heap?seconds=10</code><br>中身は「その 10秒に確保されて、最後のフル GC の後も生きているもの」と、その確保場所</li>
    <li>top と list で、何がどこで確保されて残っているかを見る</li>
    <li>残っている理由を直して、もう一度取って確認する</li>
  </ol>`);
await card(browser, png('code-v0'), `
  <span class="tag">v0: 雑な実装</span>
  <h2>GET /report?id=…&amp;t=… : 重いレポートを作って、キャッシュしておく</h2>
  ${codeBlock(src, dictLine, dictLine)}
  ${codeBlock(src, getV0, getV0)}
  ${codeBlock(src, renderLine - 3, renderLine + 3, {}, { comments: false })}`,
  'v0: 同じレポートは 2回目からキャッシュから返す…つもり');
await card(browser, png('why-v0'), `
  <span class="tag">分析 (v0)</span>
  <h2>10秒の間に作ったレポート (${renderLine} 行目の byte[]) が ${lines[renderLine]} 残っている</h2>
  ${codeBlock(src, renderLine, renderLine, { [renderLine]: { cls: 'hot', note: lines[renderLine] } })}
  ${codeBlock(src, getV0, getV0, { [getV0]: { cls: 'warm' } })}
  <div class="text">呼び出し元は ${getV0} 行目の GetV0。キャッシュのキーにクライアントの時刻 <b>t</b> が入っているので、毎回ちがうキーになる。<br>
  キャッシュは 1回も当たらず、リクエストごとにレポートが 1つ増え、ConcurrentDictionary は何も消さない。<br>
  → 改善: キーはレポートが依存する <b>id</b> だけにする。キャッシュには上限を付ける (<b>IMemoryCache</b> + SizeLimit)</div>`,
  'pprof で分かった: キャッシュに入れたレポートが消えずに残っている');
await card(browser, png('code-v1'), `
  <span class="tag">v1: 改善</span>
  <h2>キーは id だけ。上限付きの IMemoryCache に入れる</h2>
  ${codeBlock(src, limitLine, limitLine, { [limitLine]: { cls: 'new', note: '変更' } })}
  ${codeBlock(src, v1[0], v1[1], Object.fromEntries(Array.from({ length: v1[1] - v1[0] + 1 }, (_, i) => [v1[0] + i, { cls: 'new', note: i === 0 ? '変更' : '' }])))}`,
  'v1: デプロイし直して、もう一度確かめる');
await card(browser, png('summary'), `
  <span class="tag">結果</span>
  <h1>ヒープは増え続ける → ${lastStats('v1').heapMB} MB 前後で止まる</h1>
  <table>
    <tr><th>版</th><th>変更</th><th>heap プロファイル (10秒)</th><th>キャッシュの件数</th></tr>
    <tr><td>v0</td><td>雑な実装</td><td>${renderLine}行目のレポートが ${lines[renderLine]} 残る</td><td class="num">${lastStats('v0').cachedReports.toLocaleString('en-US')} 件 (増え続ける)</td></tr>
    <tr><td>v1</td><td>キーを id に、上限付きキャッシュ</td><td>全体で ${live.v1}</td><td class="num">${lastStats('v1').cachedReports} 件 (id は 100 種類)</td></tr>
  </table>
  <div class="text">本番に近い状態のまま <b>/debug/pprof/heap</b> を取れるので、再現環境を作らなくても「何が残っているか」が分かる。</div>`);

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
  { video: path.join(work, 'term-v0.mp4'), caption: await bar('c-term-v0', `v0: /stats のヒープが ${heapSeq('v0')} MB と増える。heap プロファイルを取って top と list`) },
  { video: path.join(work, 'web-v0.webm'), caption: await bar('c-web-v0', 'Web UI でも同じ: フレームグラフ → Source 表示で、残っているメモリを確保した行') },
  { png: png('why-v0'), seconds: 12 },
  { png: png('code-v1'), seconds: 7 },
  { video: path.join(work, 'term-v1.mp4'), caption: await bar('c-term-v1', `v1: ヒープは ${heapSeq('v1')} MB。heap プロファイルにもレポートはほぼ残っていない。これで OK`) },
  { png: png('summary'), seconds: 8 },
];
await browser.close();
fs.mkdirSync(path.dirname(out), { recursive: true });
assemble(seg, out, work);
console.log(`wrote ${out}`);
