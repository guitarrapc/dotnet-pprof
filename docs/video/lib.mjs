// Helpers to make the walkthrough videos: title and code cards, terminal segments (VHS),
// browser segments (Playwright on go tool pprof -http), and the final mp4 (ffmpeg).
// Run from the repository root; needs node with playwright, vhs, ffmpeg, go and the .NET SDK.
import { execSync, spawn } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);
const { chromium } = require('playwright');

export const W = 1600, H = 900, CAPTION = 110, FPS = 30;
export const root = path.resolve(path.dirname(new URL(import.meta.url).pathname), '../..');

export function sh(cmd, opts = {}) {
  return execSync(cmd, { cwd: root, stdio: ['ignore', 'pipe', 'inherit'], encoding: 'utf8', maxBuffer: 64 << 20, ...opts });
}

const esc = s => s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');

const CSS = `
* { margin: 0; padding: 0; box-sizing: border-box; }
body { width: ${W}px; height: ${H + CAPTION}px; background: #1e1f29; color: #f8f8f2;
  font-family: 'Noto Sans', 'Noto Sans CJK JP', sans-serif; overflow: hidden; }
.page { padding: 48px 64px; height: 100%; display: flex; flex-direction: column; gap: 22px; }
.tag { display: inline-block; font-size: 22px; padding: 4px 14px; border-radius: 6px; background: #44475a; color: #8be9fd; width: fit-content; }
h1 { font-size: 46px; font-weight: 700; line-height: 1.3; }
h2 { font-size: 30px; font-weight: 400; color: #bd93f9; line-height: 1.4; }
.text { font-size: 28px; line-height: 1.6; color: #e6e6e6; }
.text b { color: #ffb86c; }
ol { font-size: 30px; line-height: 1.8; padding-left: 44px; }
.code { background: #282a36; border-radius: 10px; padding: 18px 0; font-family: 'DejaVu Sans Mono', monospace; font-size: 22px; line-height: 1.55; }
.line { display: flex; padding: 0 24px; white-space: pre; }
.line .n { width: 48px; color: #6272a4; text-align: right; margin-right: 24px; flex: none; }
.line .t { flex: 1; }
.line .note { margin-left: 24px; font-family: 'Noto Sans', 'Noto Sans CJK JP', sans-serif; font-size: 20px; padding: 0 10px; border-radius: 4px; flex: none; align-self: center; }
.hot { background: rgba(255, 85, 85, .28); } .hot .note { background: #ff5555; color: #fff; }
.warm { background: rgba(255, 184, 108, .18); } .warm .note { background: #ffb86c; color: #222; }
.new { background: rgba(80, 250, 123, .18); } .new .note { background: #50fa7b; color: #222; }
table { font-size: 30px; border-collapse: collapse; }
td, th { padding: 10px 28px; border-bottom: 1px solid #44475a; text-align: left; }
th { color: #8be9fd; font-weight: 400; }
td.num { text-align: right; font-family: 'DejaVu Sans Mono', monospace; }
.caption { position: absolute; left: 0; top: ${H}px; width: ${W}px; height: ${CAPTION}px; background: #111218;
  display: flex; align-items: center; padding: 0 40px; font-size: 30px; color: #fff; border-top: 3px solid #bd93f9; }
`;

/** Renders an HTML card (full frame, caption bar included) to a PNG. */
export async function card(browser, file, body, caption = '') {
  const page = await browser.newPage({ viewport: { width: W, height: H + CAPTION } });
  await page.setContent(`<html><head><style>${CSS}</style></head><body><div class="page">${body}</div>${caption ? `<div class="caption">${esc(caption)}</div>` : ''}</body></html>`);
  await page.waitForTimeout(100);
  await page.screenshot({ path: file });
  await page.close();
}

/** A caption bar alone, to put under a terminal or browser segment. */
export async function captionBar(browser, file, text) {
  const page = await browser.newPage({ viewport: { width: W, height: CAPTION } });
  await page.setContent(`<html><head><style>${CSS} body { height: ${CAPTION}px; } .caption { top: 0; }</style></head><body><div class="caption">${esc(text)}</div></body></html>`);
  await page.screenshot({ path: file });
  await page.close();
}

/** Lines [from, to] of a source file, with marks: { line: { cls: 'hot'|'warm'|'new', note } }. */
export function codeBlock(file, from, to, marks = {}, { comments = true } = {}) {
  const src = fs.readFileSync(path.join(root, file), 'utf8').split('\n');
  let html = '<div class="code">';
  for (let n = from; n <= to; n++) {
    const m = marks[n];
    if (!comments && /^\s*(\/\/|\[MethodImpl)/.test(src[n - 1])) continue;
    html += `<div class="line ${m?.cls ?? ''}"><span class="n">${n}</span><span class="t">${esc(src[n - 1] ?? '')}</span>${m?.note ? `<span class="note">${esc(m.note)}</span>` : ''}</div>`;
  }
  return html + '</div>';
}

/** The line range of the block that starts at the line matching `start` and ends at the next line equal to `end`. */
export function findBlock(file, start, end = '}') {
  const src = fs.readFileSync(path.join(root, file), 'utf8').split('\n');
  const a = src.findIndex(l => l.includes(start));
  if (a < 0) throw new Error(`${start} not found in ${file}`);
  const b = src.findIndex((l, i) => i > a && l === end);
  return [a + 1, b + 1];
}

/** Per-line times of `go tool pprof -list <regex>` for the routine in a source file: { line: '1.17s' }. */
export function listTimes(profile, regex) {
  const out = sh(`go tool pprof -list '${regex}' '${profile}'`);
  const times = {};
  let inSource = false;
  for (const l of out.split('\n')) {
    if (l.startsWith('ROUTINE')) inSource = /\.cs$/.test(l.trim());
    const m = inSource && l.match(/^\s*(\S+)\s+(\S+)\s+(\d+):/);
    if (m && m[2] !== '.') times[+m[3]] = m[2];
  }
  return times;
}

/** Runs a VHS tape written from `lines` (the visible part) after a hidden `setup`. Returns the text output. */
export function terminal(name, out, setup, lines) {
  const tape = path.join(out, `${name}.tape`);
  fs.writeFileSync(tape, [
    `Output "${path.join(out, name)}.mp4"`, `Output "${path.join(out, name)}.txt"`,
    'Set Shell bash', 'Set FontSize 20', `Set Width ${W}`, `Set Height ${H}`, `Set Framerate ${FPS}`,
    'Set Padding 24', 'Set Theme "Dracula"', 'Set TypingSpeed 35ms',
    'Hide', `Type "${setup} && export PS1='\\[\\e[32m\\]$ \\[\\e[0m\\]' && clear"`, 'Enter', 'Sleep 1s', 'Show',
    ...lines,
  ].join('\n') + '\n');
  sh(`vhs '${tape}'`, { stdio: 'ignore' });
  return fs.readFileSync(path.join(out, `${name}.txt`), 'utf8');
}

/** Serves a profile with go tool pprof -http and records what `act(page)` does in the web UI. */
export async function webUI(browser, profile, file, act) {
  const port = 8700 + Math.floor(Math.random() * 200);
  const server = spawn('go', ['tool', 'pprof', `-http=127.0.0.1:${port}`, '-no_browser', profile], { cwd: root, stdio: 'ignore' });
  try {
    await new Promise(r => setTimeout(r, 2500));
    const dir = fs.mkdtempSync('/tmp/pw-video-');
    const context = await browser.newContext({ viewport: { width: W, height: H }, recordVideo: { dir, size: { width: W, height: H } } });
    const page = await context.newPage();
    await act(page, `http://127.0.0.1:${port}`);
    const video = page.video();
    await context.close();
    fs.copyFileSync(await video.path(), file);
    fs.rmSync(dir, { recursive: true, force: true });
  } finally {
    server.kill();
  }
}

/** Moves the mouse smoothly so the viewer can follow it. */
export async function point(page, locator, click = false) {
  const box = await locator.boundingBox();
  await page.mouse.move(box.x + Math.min(60, box.width / 2), box.y + box.height / 2, { steps: 25 });
  await page.waitForTimeout(700);
  if (click) { await page.mouse.click(box.x + Math.min(60, box.width / 2), box.y + box.height / 2); await page.waitForTimeout(1500); }
}

/** Assembles the segments into one mp4. Segment: { png, seconds } or { video, caption } (caption = PNG bar). */
export function assemble(segments, out, work) {
  const parts = segments.map((s, i) => {
    const part = path.join(work, `part-${String(i).padStart(2, '0')}.mp4`);
    const enc = `-r ${FPS} -c:v libx264 -preset veryfast -crf 23 -pix_fmt yuv420p -an`;
    if (s.png) {
      sh(`ffmpeg -loglevel error -y -loop 1 -t ${s.seconds} -i '${s.png}' -vf "scale=${W}:${H + CAPTION}" ${enc} '${part}'`);
    } else {
      const trim = s.skip ? `-ss ${s.skip}` : '';
      sh(`ffmpeg -loglevel error -y ${trim} -i '${s.video}' -i '${s.caption}' -filter_complex "[0:v]scale=${W}:${H},fps=${FPS}[v];[v]pad=${W}:${H + CAPTION}:0:0[p];[p][1:v]overlay=0:${H}" ${enc} '${part}'`);
    }
    return part;
  });
  const list = path.join(work, 'parts.txt');
  fs.writeFileSync(list, parts.map(p => `file '${p}'`).join('\n') + '\n');
  sh(`ffmpeg -loglevel error -y -f concat -safe 0 -i '${list}' -c copy -movflags +faststart '${out}'`);
}

export { chromium };

/** cum% of the first function matching `regex` in `go tool pprof -top -cum`. */
export function cumPercent(profile, regex) {
  const out = sh(`go tool pprof -top -cum -nodecount=500 '${profile}'`);
  for (const l of out.split('\n')) {
    const m = l.match(/^\s*\S+\s+\S+\s+\S+\s+\S+\s+(\S+)%\s+(.*)$/);
    if (m && new RegExp(regex).test(m[2])) return Math.round(+m[1]);
  }
  throw new Error(`${regex} not in ${profile}`);
}

/** Starts the TuningWeb sample with `args` and waits until it answers. Returns a stop function. */
export async function startWeb(args, port = 5300) {
  const p = spawn('dotnet', ['run', '-c', 'Release', '--no-build', '--no-launch-profile', '--', ...args], {
    cwd: path.join(root, 'samples/TuningWeb'), stdio: 'ignore', detached: true,
    env: { ...process.env, ASPNETCORE_URLS: `http://127.0.0.1:${port}` },
  });
  for (let i = 0; i < 60; i++) {
    try { sh(`curl -fs -o /dev/null http://127.0.0.1:${port}/stats`); break; } catch { await new Promise(r => setTimeout(r, 500)); }
  }
  return () => { try { process.kill(-p.pid, 'SIGTERM'); } catch { } };
}

/** Runs `cmd` in the background (its own process group). Returns a stop function. */
export function background(cmd) {
  const p = spawn('bash', ['-c', cmd], { cwd: root, stdio: 'ignore', detached: true });
  return () => { try { process.kill(-p.pid, 'SIGTERM'); } catch { } };
}

/** Median latency in ms of `n` sequential requests. */
export function p50(url, n = 40) {
  const times = sh(`for i in $(seq 1 ${n}); do curl -s -o /dev/null -w '%{time_total}\\n' '${url}'; done`)
    .trim().split('\n').map(Number).slice(5).sort((a, b) => a - b);
  return +(times[Math.floor(times.length / 2)] * 1000).toFixed(1);
}
