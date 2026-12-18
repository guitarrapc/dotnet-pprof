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
    if (l && !l.startsWith('//') && !before.has(l)) marks[n] = { cls: 'new', note: '変更' };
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
  <span class="tag">dotnet-pprof 改善例</span>
  <h1>遅い API を pprof で見つけて直す<br>ASP.NET Core 編</h1>
  <h2>雑な実装 (v0) → 改善1 (v1) → 改善2 (v2, 最終)</h2>
  <ol>
    <li>API に <code>app.MapPprof()</code> を 1行足しておく</li>
    <li>負荷がかかっている状態で <code>go tool pprof http://…/debug/pprof/profile</code></li>
    <li>top、フレームグラフ、list で原因を探して直す</li>
    <li>デプロイし直して、もう一度プロファイルを取って確認する</li>
  </ol>`);
await card(browser, png('code-v0'), `
  <span class="tag">v0: 雑な実装</span>
  <h2>GET /search?q=… : 50,000 件の商品から名前で検索して、名前順に 20 件返す</h2>
  ${codeBlock(src, mapLine, mapLine)}
  ${codeBlock(src, range.v0[0] + 1, range.v0[1])}`,
  `v0: 1リクエスト ${ms('v0')} (負荷なしの中央値)`);
await card(browser, png('why-v0'), `
  <span class="tag">分析 (v0)</span>
  <h2>CPU の ${sortPct}% が並べ替え (ArraySortHelper.Sort → IntroSort)、場所は foreach の行</h2>
  ${codeBlock(src, range.v0[0] + 1, range.v0[1], { [lineOf('.OrderBy(p => p.Name)', range.v0[0])]: { cls: 'hot', note: v0Lines[lineOf('.OrderBy(p => p.Name)', range.v0[0])] ?? `${sortPct}%` } })}
  <div class="text">リクエストのたびに <b>50,000 件全部を名前順に並べ替えて</b>から検索している。<br>商品は変わらないので → 改善1: 並べ替えは <b>1回だけ</b>にして使い回す</div>`,
  'いちばん大きい原因から直す');
await card(browser, png('code-v1'), `
  <span class="tag">v1: 改善1</span>
  <h2>並べ替えは 1回だけ</h2>
  ${codeBlock(src, range.v1[0] + 2, range.v1[1], changed('v1', 'v0'))}`,
  'v1 をデプロイして、もう一度プロファイルを取る');
await card(browser, png('why-v1'), `
  <span class="tag">分析 (v1)</span>
  <h2>${ms('v0')} → ${ms('v1')}。次は ${whereLine} 行目: ToLower (ChangeCaseCommon) が CPU の ${lowerPct}%</h2>
  ${codeBlock(src, range.v1[0] + 2, range.v1[1], { [whereLine]: { cls: 'hot', note: v1Lines[whereLine] ?? `${lowerPct}%` } })}
  <div class="text">商品ごとに <b>p.Name.ToLower()</b> と <b>q.ToLower()</b> で新しい文字列を 2つ作っている (50,000 件 × 2)。<br>→ 改善2: 文字列を作らずに、大文字小文字を無視して比べる (<b>StringComparison.OrdinalIgnoreCase</b>)</div>`,
  `list SearchV1 で ${whereLine} 行目と分かった`);
await card(browser, png('code-v2'), `
  <span class="tag">v2: 改善2 (最終)</span>
  <h2>コピーを作らずに比べる</h2>
  ${codeBlock(src, range.v2[0] + 2, range.v2[1], changed('v2', 'v1'))}`,
  'v2 をデプロイして、もう一度プロファイルを取る');
await card(browser, png('summary'), `
  <span class="tag">結果</span>
  <h1>${ms('v0')} → ${ms('v2')} (1リクエスト、中央値)</h1>
  <table>
    <tr><th>版</th><th>変更</th><th>pprof で分かったこと</th><th>中央値</th></tr>
    <tr><td>v0</td><td>雑な実装</td><td>並べ替えが CPU の ${sortPct}%</td><td class="num">${ms('v0')}</td></tr>
    <tr><td>v1</td><td>並べ替えは 1回だけ</td><td>${whereLine}行目 ToLower が ${lowerPct}%</td><td class="num">${ms('v1')}</td></tr>
    <tr><td>v2</td><td>OrdinalIgnoreCase で比べる</td><td>検索は小さくなった</td><td class="num">${ms('v2')}</td></tr>
  </table>
  <div class="text">本番と同じ形で動いている API に <b>go tool pprof URL</b> を向けるだけ。<br>止めずに、エージェントも入れずに、Go と同じ手順で原因まで辿れる。</div>`);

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
  { video: path.join(work, 'term-v0.mp4'), caption: await bar('c-term-v0', '負荷をかけたまま 5秒間の CPU プロファイルを取る。top: IntroSort (並べ替え) がいちばん重い') },
  { video: path.join(work, 'web-v0.webm'), caption: await bar('c-web-v0', `フレームグラフ: SearchV0 の下は並べ替え (Sort) がほとんど。検索欄に Sort と入れると強調される`) },
  { png: png('why-v0'), seconds: 9 },
  { png: png('code-v1'), seconds: 6 },
  { video: path.join(work, 'term-v1.mp4'), caption: await bar('c-term-v1', `v1: ${ms('v0')} → ${ms('v1')}。top と list SearchV1 で次の原因の行を見る`) },
  { video: path.join(work, 'web-v1.webm'), caption: await bar('c-web-v1', 'フレームグラフ → Source 表示: if の行で ToLower (ChangeCaseCommon)') },
  { png: png('why-v1'), seconds: 9 },
  { png: png('code-v2'), seconds: 6 },
  { video: path.join(work, 'term-v2.mp4'), caption: await bar('c-term-v2', `v2: ${ms('v2')}。top に検索の処理はほとんど出てこない`) },
  { video: path.join(work, 'web-v2.webm'), caption: await bar('c-web-v2', '残りは Kestrel とスレッドプールの待ち。これで OK') },
  { png: png('summary'), seconds: 9 },
];
await browser.close();
fs.mkdirSync(path.dirname(out), { recursive: true });
assemble(seg, out, work);
console.log(`wrote ${out}`);
