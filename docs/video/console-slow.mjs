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
  for (let n = from; n <= to; n++) if (s[n - 1].trim() && !prev.has(s[n - 1].trim()) && !s[n - 1].trim().startsWith('//')) marks[n] = { cls: 'new', note: '変更' };
  return marks;
};

const contains0 = lineOf(a0, b0, 'codes.Contains'), regex0 = lineOf(a0, b0, 'new Regex');
const regex1 = lineOf(a1, b1, 'new Regex');

const browser = await chromium.launch();
const png = name => path.join(work, `${name}.png`);
const bar = async (name, text) => { await captionBar(browser, png(name), text); return png(name); };

// 2. Cards.
await card(browser, png('title'), `
  <span class="tag">dotnet-pprof 改善例</span>
  <h1>遅い処理を pprof で見つけて直す<br>コンソールアプリ編</h1>
  <h2>雑な実装 (v0) → 改善1 (v1) → 改善2 (v2, 最終)</h2>
  <ol>
    <li>実行してプロファイルを取る (コード1行: <code>Pprof.Start</code>)</li>
    <li><code>go tool pprof</code> の top、list、フレームグラフで原因の行を探す</li>
    <li>その行を直す</li>
    <li>もう一度プロファイルを取って確認する。まだ重ければ 2 に戻る</li>
  </ol>`);
await card(browser, png('code-v0'), `
  <span class="tag">v0: 雑な実装</span>
  <h2>ログ 200,000 行からエラーコードの種類を集める</h2>
  ${codeBlock(src, a0 + 1, b0)}
  <div class="text">プログラム全体は <b>using (Pprof.Start(new() { Cpu = "out/slow-v0.cpu.pb.gz", ... }))</b> で囲んであるだけ</div>`,
  'v0: まずは素直に書いたコード');
await card(browser, png('why-v0'), `
  <span class="tag">分析 (v0)</span>
  <h2>${contains0} 行目に ${lines.v0[contains0]}、${regex0} 行目に ${lines.v0[regex0]}</h2>
  ${codeBlock(src, a0 + 1, b0, { [contains0]: { cls: 'hot', note: lines.v0[contains0] }, [regex0]: { cls: 'warm', note: lines.v0[regex0] } })}
  <div class="text"><b>codes.Contains</b> は List を先頭から順に比べる線形探索。行ごとに最大 5,000 件と比べている。<br>→ 改善1: 集合には <b>HashSet</b> を使う (探索が 1回で済む)</div>`,
  `いちばん重い ${contains0} 行目から直す`);
await card(browser, png('code-v1'), `
  <span class="tag">v1: 改善1</span>
  <h2>List を HashSet に</h2>
  ${codeBlock(src, a1 + 1, b1, changed(a1 + 1, b1, a0 + 1, b0))}`,
  'v1: 変更は 2行。もう一度実行して確かめる');
await card(browser, png('why-v1'), `
  <span class="tag">分析 (v1)</span>
  <h2>${fmt(time.v0)} ms → ${fmt(time.v1)} ms。次に重いのは ${regex1} 行目 (${lines.v1[regex1]})</h2>
  ${codeBlock(src, a1 + 1, b1, { [regex1]: { cls: 'hot', note: lines.v1[regex1] } })}
  <div class="text"><b>new Regex(...)</b> は作るたびにパターンを解析して組み立てる。それを 200,000 行ぶん繰り返している。<br>→ 改善2: Regex は 1回だけ作る (<b>[GeneratedRegex]</b> ならビルド時に生成)</div>`,
  `pprof で次の原因が ${regex1} 行目と分かった`);
await card(browser, png('code-v2'), `
  <span class="tag">v2: 改善2 (最終)</span>
  <h2>Regex を 1回だけ作る</h2>
  ${codeBlock(src, a2 + 1, b2, changed(a2 + 1, b2, a1 + 1, b1))}`,
  'v2: Regex をビルド時に生成。もう一度実行して確かめる');
await card(browser, png('summary'), `
  <span class="tag">結果</span>
  <h1>${fmt(time.v0)} ms → ${fmt(time.v2)} ms (${(time.v0 / time.v2).toFixed(1)} 倍速)</h1>
  <table>
    <tr><th>版</th><th>変更</th><th>pprof で分かったこと</th><th>時間</th></tr>
    <tr><td>v0</td><td>雑な実装</td><td>${contains0}行目 List.Contains が ${lines.v0[contains0]}</td><td class="num">${fmt(time.v0)} ms</td></tr>
    <tr><td>v1</td><td>HashSet に</td><td>${regex1}行目 new Regex が ${lines.v1[regex1]}</td><td class="num">${fmt(time.v1)} ms</td></tr>
    <tr><td>v2</td><td>Regex を 1回だけ作る</td><td>残りはテストデータの生成。分析は軽い</td><td class="num">${fmt(time.v2)} ms</td></tr>
  </table>
  <div class="text">どの行が重いかを pprof で確かめてから直す。直したらもう一度取って確かめる。<br>Go と同じ <b>go tool pprof</b> の操作だけで、.NET でもこの流れが回せる。</div>`);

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
  { video: path.join(work, 'term-v0.mp4'), caption: await bar('c-term-v0', `v0 を実行: ${fmt(time.v0)} ms。top で重い関数、list で重い行を見る`) },
  { video: path.join(work, 'web-v0.webm'), caption: await bar('c-web-v0', 'Web UI (go tool pprof -http=:) でも同じ: フレームグラフ → Source 表示で行ごとの時間') },
  { png: png('why-v0'), seconds: 9 },
  { png: png('code-v1'), seconds: 6 },
  { video: path.join(work, 'term-v1.mp4'), caption: await bar('c-term-v1', `v1 を実行: ${fmt(time.v0)} → ${fmt(time.v1)} ms。list で次に重い行を見る`) },
  { video: path.join(work, 'web-v1.webm'), caption: await bar('c-web-v1', `フレームグラフでも Regex の生成 (Regex..ctor) が目立つ`) },
  { png: png('why-v1'), seconds: 9 },
  { png: png('code-v2'), seconds: 6 },
  { video: path.join(work, 'term-v2.mp4'), caption: await bar('c-term-v2', `v2 を実行: ${fmt(time.v2)} ms。いちばん重いのはテストデータの生成 (LogFile.Generate) になった`) },
  { video: path.join(work, 'web-v2.webm'), caption: await bar('c-web-v2', '分析 (UniqueErrorCodes) は小さくなった。これで OK') },
  { png: png('summary'), seconds: 9 },
];
await browser.close();
fs.mkdirSync(path.dirname(out), { recursive: true });
assemble(seg, out, work);
console.log(`wrote ${out}`);
