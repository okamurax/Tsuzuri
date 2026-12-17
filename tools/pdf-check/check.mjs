// PDF ビューワーの橋（Tsuzuri/Pdf/tsuzuri-bridge.js）の確かめ。tools/pdf-check.sh から動かす。
// 同梱の PDF.js のビューワーを、Tsuzuri と同じ形（/app/… がビューワー、/doc/… が PDF。ほかは 403）で出す小さなサーバーを立て、
// 頭の無い Chrome で開いて、橋が Tsuzuri に知らせるもの・頼みへの答えを見る。外へは何も読みに行かない。
import http from 'node:http';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawn } from 'node:child_process';

const root = process.argv[2];
const chrome = process.argv[3];
const pdfRoot = path.join(root, 'Tsuzuri', 'Pdf');

const types = {
  '.html': 'text/html; charset=utf-8', '.mjs': 'text/javascript; charset=utf-8', '.js': 'text/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8', '.json': 'application/json; charset=utf-8', '.ftl': 'text/plain; charset=utf-8',
  '.svg': 'image/svg+xml', '.gif': 'image/gif', '.png': 'image/png', '.wasm': 'application/wasm', '.pdf': 'application/pdf',
};

/** 文字の行が 2 つずつある、3 ページの小さな PDF。 */
function makePdf() {
  const objects = [];
  const add = body => { objects.push(body); return objects.length; };
  const font = add('<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>');
  const pagesId = objects.length + 1 + 3 * 2;   // ページ 3 つ（中身とページ）のあと
  const kids = [];
  for (let n = 1; n <= 3; n++) {
    const stream = `BT /F1 24 Tf 72 700 Td (Tsuzuri page ${n}) Tj ET\nBT /F1 18 Tf 72 300 Td (lower line ${n}) Tj ET\n`;
    const content = add(`<< /Length ${stream.length} >>\nstream\n${stream}endstream`);
    kids.push(add(`<< /Type /Page /Parent ${pagesId} 0 R /MediaBox [0 0 612 792] /Contents ${content} 0 R /Resources << /Font << /F1 ${font} 0 R >> >> >>`));
  }
  const pages = add(`<< /Type /Pages /Kids [${kids.map(k => k + ' 0 R').join(' ')}] /Count 3 >>`);
  if (pages !== pagesId) throw new Error('PDF の番号が合わない');
  const catalog = add(`<< /Type /Catalog /Pages ${pages} 0 R >>`);
  let out = '%PDF-1.4\n';
  const offsets = [];
  objects.forEach((body, index) => {
    offsets.push(out.length);
    out += `${index + 1} 0 obj\n${body}\nendobj\n`;
  });
  const xref = out.length;
  out += `xref\n0 ${objects.length + 1}\n0000000000 65535 f \n`;
  offsets.forEach(offset => { out += String(offset).padStart(10, '0') + ' 00000 n \n'; });
  out += `trailer\n<< /Size ${objects.length + 1} /Root ${catalog} 0 R >>\nstartxref\n${xref}\n%%EOF\n`;
  return Buffer.from(out, 'latin1');
}

const pdf = makePdf();
const refused = [];
const server = http.createServer((request, response) => {
  const url = new URL(request.url, 'http://localhost');
  const name = decodeURIComponent(url.pathname);
  if (name.startsWith('/doc/')) {
    response.writeHead(200, { 'Content-Type': 'application/pdf', 'Content-Length': pdf.length, 'Cache-Control': 'no-store' });
    response.end(pdf);
    return;
  }
  if (name.startsWith('/app/')) {
    const file = path.normalize(path.join(pdfRoot, name.slice(5)));
    if (file.startsWith(pdfRoot + path.sep) && fs.existsSync(file) && fs.statSync(file).isFile()) {
      response.writeHead(200, { 'Content-Type': types[path.extname(file).toLowerCase()] || 'application/octet-stream', 'Cache-Control': 'no-store' });
      response.end(fs.readFileSync(file));
      return;
    }
  }
  refused.push(name);
  response.writeHead(404);
  response.end();
});

const failures = [];
let checks = 0;
function check(name, ok, detail) {
  checks++;
  if (!ok) {
    failures.push(name);
    console.log('NG: ' + name + (detail !== undefined ? ' — ' + JSON.stringify(detail).slice(0, 300) : ''));
  }
}

const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

async function main() {
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const origin = 'http://127.0.0.1:' + server.address().port;
  const profile = fs.mkdtempSync(path.join(os.tmpdir(), 'pdf-check-'));
  const browser = spawn(chrome, ['--headless=new', '--remote-debugging-port=0', '--user-data-dir=' + profile, '--no-first-run', '--no-default-browser-check',
    '--disable-extensions', '--disable-background-networking', '--disable-component-update', '--disable-sync', '--window-size=1200,900', '--lang=en-US', 'about:blank'], { stdio: 'ignore' });
  try {
    let port = null;
    for (let i = 0; i < 100 && !port; i++) {
      await sleep(100);
      try {
        port = fs.readFileSync(path.join(profile, 'DevToolsActivePort'), 'utf8').split('\n')[0].trim();
      } catch (e) {
        // まだ
      }
    }
    if (!port) throw new Error('Chrome が始まらなかった');
    const targets = await (await fetch('http://127.0.0.1:' + port + '/json/list')).json();
    const target = targets.find(item => item.type === 'page');
    const socket = new WebSocket(target.webSocketDebuggerUrl);
    await new Promise((resolve, reject) => { socket.onopen = resolve; socket.onerror = reject; });
    let serial = 0;
    const waiting = new Map();
    socket.onmessage = event => {
      const message = JSON.parse(event.data);
      if (message.id && waiting.has(message.id)) {
        const { resolve, reject } = waiting.get(message.id);
        waiting.delete(message.id);
        if (message.error) reject(new Error(message.error.message)); else resolve(message.result);
      }
    };
    const send = (method, params) => new Promise((resolve, reject) => {
      const id = ++serial;
      waiting.set(id, { resolve, reject });
      socket.send(JSON.stringify({ id, method, params: params || {} }));
    });
    const evaluate = async expression => {
      const result = await send('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true });
      if (result.exceptionDetails) throw new Error('台本の例外: ' + JSON.stringify(result.exceptionDetails).slice(0, 400));
      return result.result.value;
    };
    const until = async (expression, seconds) => {
      for (let i = 0; i < seconds * 10; i++) {
        if (await evaluate(expression)) return true;
        await sleep(100);
      }
      return false;
    };

    // Tsuzuri と同じに、ページを作る前に橋を入れる。chrome.webview の代わりに、知らせを貯める
    const shim = 'window.__posted = []; window.chrome = window.chrome || {}; window.chrome.webview = { postMessage: m => window.__posted.push(JSON.parse(JSON.stringify(m))) };';
    const bridge = fs.readFileSync(path.join(pdfRoot, 'tsuzuri-bridge.js'), 'utf8');
    await send('Page.enable');
    await send('Page.addScriptToEvaluateOnNewDocument', { source: shim + '\n' + bridge });
    await send('Page.navigate', { url: origin + '/app/web/viewer.html?file=' + encodeURIComponent('/doc/sample.pdf') });

    const last = type => `(window.__posted.filter(m => m.type === '${type}').slice(-1)[0] || null)`;
    check('PDF が開いて、状態が届く', await until(`(${last('state')} || {}).loaded === true && ${last('state')}.pages === 3`, 30), await evaluate(last('state')));
    check('初めは 1 ページ', await evaluate(`${last('state')}.page`) === 1);
    check('PDF の中の台本は動かさない設定', await evaluate(`PDFViewerApplicationOptions.get('enableScripting')`) === false);
    check('リンクは新しい窓', await evaluate(`PDFViewerApplicationOptions.get('externalLinkTarget')`) === 2);
    check('表示は日本語', await evaluate(`PDFViewerApplicationOptions.get('localeProperties').lang`) === 'ja');
    check('「ファイルを開く」は出さない', await evaluate(`getComputedStyle(document.getElementById('secondaryOpenFile')).display`) === 'none');

    // 頼み: 文字
    const ask = async (kind, args) => {
      const id = 'q' + (++serial);
      await evaluate(`window.__tsuzuri.ask(${JSON.stringify(id)}, ${JSON.stringify(kind)}, ${JSON.stringify(args)})`);
      const found = `(window.__posted.find(m => m.type === 'answer' && m.id === ${JSON.stringify(id)}) || null)`;
      if (!await until(found + ' !== null', 30)) throw new Error('答えが来ない: ' + kind);
      return evaluate(found);
    };
    const text = await ask('text', { from: 1, to: 99 });
    check('文字: 3 ページ分', text.ok && text.result.pages.length === 3 && text.result.count === 3, text);
    check('文字: ページごとの中身', text.ok && text.result.pages.every((p, i) => p.page === i + 1 && p.text.includes('Tsuzuri page ' + (i + 1)) && p.text.includes('lower line ' + (i + 1))), text);
    const part = await ask('text', { from: 2, to: 2 });
    check('文字: 範囲を守る', part.ok && part.result.pages.length === 1 && part.result.pages[0].page === 2, part);

    // 頼み: 画像
    const image = await ask('image', { page: 2 });
    const isPng = data => typeof data === 'string' && Buffer.from(data.slice(0, 16), 'base64').subarray(0, 4).toString('latin1') === '\x89PNG';
    check('画像: ページ全体', image.ok && isPng(image.result.png) && image.result.width > 1000 && image.result.height > image.result.width && image.result.text.includes('Tsuzuri page 2'),
      image.ok ? { width: image.result.width, height: image.result.height } : image);
    const area = await ask('image', { page: 3, rect: { x0: 0, y0: 0, x1: 1, y1: 0.3 } });
    check('画像: 範囲', area.ok && isPng(area.result.png) && area.result.width > area.result.height, area.ok ? { width: area.result.width, height: area.result.height } : area);
    check('画像: 範囲の中の文字だけ', area.ok && area.result.text.includes('Tsuzuri page 3') && !area.result.text.includes('lower line'), area.ok ? area.result.text : area);
    const missing = await ask('image', { page: 9 });
    check('画像: 無いページは断る', !missing.ok && missing.error === 'no-page', missing);
    const tiny = await ask('image', { page: 1, rect: { x0: 0.5, y0: 0.5, x1: 0.501, y1: 0.501 } });
    check('画像: 小さすぎる範囲は断る', !tiny.ok && tiny.error === 'small-area', tiny);
    const unknown = await ask('delete', {});
    check('知らない頼みは断る', !unknown.ok, unknown);

    // 選んでいる文字
    check('文字の層ができる', await until(`!!document.querySelector('.page[data-page-number="1"] .textLayer span')`, 30));
    await evaluate(`(() => { const layer = document.querySelector('.page[data-page-number="1"] .textLayer'); const range = document.createRange(); range.selectNodeContents(layer); const s = getSelection(); s.removeAllRanges(); s.addRange(range); })()`);
    check('選んでいる文字が届く', await until(`${last('state')}.selection.includes('Tsuzuri page 1') && ${last('state')}.selectionFirst === 1`, 10), await evaluate(last('state')));
    await evaluate(`(() => { const range = document.createRange(); range.selectNodeContents(document.getElementById('toolbarViewer')); const s = getSelection(); s.removeAllRanges(); s.addRange(range); })()`);
    check('ページの外で選んだ文字は渡さない', await until(`${last('state')}.selection === ''`, 10), await evaluate(last('state')));
    await evaluate(`getSelection().removeAllRanges()`);

    // 範囲の切り出し（1 ページ目の上の行を囲む）
    await evaluate(`window.__tsuzuri.startCut()`);
    check('切り出しの層が出る', await evaluate(`!!document.getElementById('tsuzuriCut')`));
    const box = await evaluate(`(() => { const b = document.querySelector('.page[data-page-number="1"] .canvasWrapper').getBoundingClientRect(); return { left: b.left, top: b.top, width: b.width, height: b.height }; })()`);
    const from = { x: box.left + box.width * 0.05, y: box.top + box.height * 0.05 };
    const to = { x: box.left + box.width * 0.7, y: box.top + box.height * 0.2 };
    await send('Input.dispatchMouseEvent', { type: 'mousePressed', x: from.x, y: from.y, button: 'left', clickCount: 1 });
    await send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: (from.x + to.x) / 2, y: (from.y + to.y) / 2, button: 'left' });
    await send('Input.dispatchMouseEvent', { type: 'mouseReleased', x: to.x, y: to.y, button: 'left', clickCount: 1 });
    check('切り出しが届く', await until(`${last('cut')} !== null`, 30));
    const cut = await evaluate(last('cut'));
    check('切り出し: ページと画像', cut && cut.ok && cut.page === 1 && isPng(cut.png) && cut.width > cut.height, cut && { ok: cut.ok, page: cut.page, width: cut.width, height: cut.height, reason: cut.reason });
    check('切り出し: 範囲の中の文字だけ', cut && cut.ok && cut.text.includes('Tsuzuri page 1') && !cut.text.includes('lower line'), cut && cut.text);
    check('切り出しの層が消える', await evaluate(`!document.getElementById('tsuzuriCut')`));
    await evaluate(`window.__tsuzuri.startCut()`);
    await send('Input.dispatchKeyEvent', { type: 'keyDown', key: 'Escape', code: 'Escape', windowsVirtualKeyCode: 27 });
    check('Esc でやめる', await until(`${last('cut')}.ok === false && ${last('cut')}.reason === 'cancel' && !document.getElementById('tsuzuriCut')`, 10), await evaluate(last('cut')));

    // ページを移る
    await evaluate(`window.__tsuzuri.goTo(3)`);
    check('ページを移ると状態が届く', await until(`${last('state')}.page === 3`, 10), await evaluate(last('state')));
    check('触ったことが届く', await evaluate(`window.__posted.some(m => m.type === 'touch')`));

    check('ビューワーが無いファイルを読みに行かない', refused.filter(name => !name.endsWith('.map') && name !== '/favicon.ico').length === 0, refused);
    socket.close();
  } finally {
    browser.kill();
    server.close();
    await sleep(300);
    fs.rmSync(profile, { recursive: true, force: true });
  }
}

main().then(() => {
  if (failures.length) {
    console.log(`NG ${failures.length} 件（${checks} 件のうち）`);
    process.exit(1);
  }
  console.log(`全部 OK（${checks} 件）`);
}, error => {
  console.log('NG: 試験が途中で止まった — ' + (error && error.stack || error));
  process.exit(1);
});
