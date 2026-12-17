// Tsuzuri: PDF.js の標準ビューワー（web/viewer.html）と Tsuzuri（Views/PdfView.cs）のあいだの橋。
// ビューワーのファイルには手を入れず、ページを作るたびに Tsuzuri がこの台本を先に入れる（版を上げるときは、ビューワーを置き換えるだけ）。
// ・ビューワーが始まる前に設定を入れる（PDF の中の台本を動かさない・リンクは新しい窓（Tsuzuri が受けて、つまみのブラウザで開く）・表示は日本語）
// ・今のページ・全体のページ数・選んでいる文字を Tsuzuri に知らせる（今の状態に書く）
// ・Tsuzuri の頼みに答える: ページの文字（text）・ページの画像（image）
// ・範囲の切り出し（cut）: 利用者がドラッグした範囲を、画像と、その中の文字にして Tsuzuri に渡す
// ・ビューワーの「ファイルを開く」とファイルのドロップは止める（タブの PDF が Tsuzuri の知らないものに替わると、今の状態に書く場所と中身が食い違う）
(function () {
  'use strict';
  if (window.__tsuzuri) return;

  var MAX_SELECTION = 20000;      // 選んでいる文字の上限（字）
  var MAX_TEXT = 400000;          // 1 回の頼みで返す文字の上限（字）
  var MAX_PIXELS = 16000000;      // 描く画像の広さの上限（ピクセル）
  var LONG_EDGE = 2000;           // 画像の長い辺のめやす（ピクセル）

  function post(message) {
    try {
      window.chrome.webview.postMessage(message);
    } catch (e) {
      // Tsuzuri の外（試験など）では何もしない
    }
  }

  function app() {
    return window.PDFViewerApplication;
  }

  // ---- ビューワーが始まる前の設定
  document.addEventListener('webviewerloaded', function () {
    var options = window.PDFViewerApplicationOptions;
    if (!options) return;
    options.set('disablePreferences', true);     // 下の設定を、前に覚えた設定で上書きさせない
    options.set('enableScripting', false);       // PDF の中の台本は動かさない
    options.set('externalLinkTarget', 2);        // リンクは新しい窓（Tsuzuri が受ける）
    options.set('localeProperties', { lang: 'ja' });
    options.set('historyUpdateUrl', false);
  }, true);

  // ---- 「ファイルを開く」とドロップを止める
  // ビューワーのページは、ページの中に書いたスタイル（<style>）を通さない決まり（CSP の style-src 'self'）なので、台本から作るスタイルシートで足す
  try {
    var sheet = new CSSStyleSheet();
    sheet.replaceSync('#secondaryOpenFile{display:none !important}'
      + '#tsuzuriCut{position:fixed;inset:0;z-index:100000;cursor:crosshair;background:rgba(0,0,0,.08)}'
      + '#tsuzuriCut>div{position:fixed;border:2px solid #2f7de1;background:rgba(47,125,225,.18);pointer-events:none}'
      + '#tsuzuriCutHint{position:fixed;top:44px;left:50%;transform:translateX(-50%);z-index:100001;padding:6px 14px;border-radius:6px;'
      + 'background:#1f2933;color:#fff;font:13px/1.4 "Yu Gothic UI","Meiryo",sans-serif;pointer-events:none}');
    document.adoptedStyleSheets = document.adoptedStyleSheets.concat([sheet]);
  } catch (e) {
    post({ type: 'problem', message: 'style' });
  }

  ['dragenter', 'dragover', 'drop'].forEach(function (name) {
    window.addEventListener(name, function (event) {
      event.stopImmediatePropagation();
      event.preventDefault();
      if (event.dataTransfer) event.dataTransfer.dropEffect = 'none';
    }, true);
  });
  window.addEventListener('keydown', function (event) {
    if ((event.ctrlKey || event.metaKey) && !event.altKey && (event.key === 'o' || event.key === 'O')) {
      event.stopImmediatePropagation();
      event.preventDefault();
    }
  }, true);

  // ---- 今の状態を知らせる
  var stateTimer = 0;
  var lastState = '';

  function pageOf(node) {
    while (node && node.nodeType !== 1) node = node.parentNode;
    var page = node && node.closest ? node.closest('.page[data-page-number]') : null;
    return page ? parseInt(page.getAttribute('data-page-number'), 10) || 0 : 0;
  }

  function readState() {
    var viewer = app();
    var loaded = !!(viewer && viewer.pdfDocument);
    var selection = window.getSelection();
    var text = selection ? String(selection) : '';
    var first = 0, last = 0;
    if (text.trim() && selection.rangeCount) {
      var range = selection.getRangeAt(0);
      first = pageOf(range.startContainer);
      last = pageOf(range.endContainer);
      // ページの外（ツールバー・検索の欄など）で選んだ文字は、PDF の文字ではない
      if (!first && !last) text = '';
    } else {
      text = '';
    }
    return {
      type: 'state',
      loaded: loaded,
      page: loaded ? viewer.page : 0,
      pages: loaded ? viewer.pagesCount : 0,
      selection: text.length > MAX_SELECTION ? text.slice(0, MAX_SELECTION) : text,
      selectionCut: text.length > MAX_SELECTION,
      selectionFirst: first || last,
      selectionLast: last || first
    };
  }

  function sendState() {
    stateTimer = 0;
    var state = readState();
    var key = JSON.stringify(state);
    if (key === lastState) return;
    lastState = key;
    post(state);
  }

  function queueState() {
    if (!stateTimer) stateTimer = window.setTimeout(sendState, 150);
  }

  document.addEventListener('selectionchange', queueState, true);

  // 利用者が触ったこと（Tsuzuri の「最後に触ったウィンドウ」に数える。WebView2 の中の入力は WPF に届かない）
  var lastTouch = 0;
  function touched() {
    var now = Date.now();
    if (now - lastTouch < 500) return;
    lastTouch = now;
    post({ type: 'touch' });
  }
  window.addEventListener('pointerdown', touched, true);
  window.addEventListener('keydown', touched, true);

  function hook() {
    var viewer = app();
    if (!viewer || !viewer.initializedPromise) {
      window.setTimeout(hook, 50);
      return;
    }
    viewer.initializedPromise.then(function () {
      var bus = viewer.eventBus;
      ['pagechanging', 'documentloaded', 'pagesloaded', 'pagesinit', 'rotationchanging'].forEach(function (name) {
        bus.on(name, queueState);
      });
      bus.on('documenterror', function (event) {
        post({ type: 'problem', message: String((event && event.message) || '') });
      });
      queueState();
    });
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', hook); else hook();

  // ---- ページの文字と画像
  function documentOrThrow() {
    var viewer = app();
    if (!viewer || !viewer.pdfDocument) throw new Error('not-loaded');
    return viewer.pdfDocument;
  }

  function rotationOf(page) {
    var viewer = app();
    var extra = viewer && viewer.pdfViewer ? viewer.pdfViewer.pagesRotation || 0 : 0;
    return (((page.rotate || 0) + extra) % 360 + 360) % 360;
  }

  function textOf(content) {
    var out = '';
    for (var i = 0; i < content.items.length; i++) {
      var item = content.items[i];
      if (typeof item.str !== 'string') continue;
      out += item.str;
      if (item.hasEOL) out += '\n';
    }
    return out;
  }

  /** from〜to ページの文字（ページごと）。上限を越えたら、そこで止めて cut を付ける。 */
  async function readText(args) {
    var pdf = documentOrThrow();
    var from = Math.max(1, args.from | 0);
    var to = Math.min(pdf.numPages, args.to | 0);
    var pages = [];
    var total = 0;
    var stopped = 0;
    for (var number = from; number <= to; number++) {
      var page = await pdf.getPage(number);
      var text = textOf(await page.getTextContent());
      if (total + text.length > MAX_TEXT && pages.length > 0) {
        stopped = number;
        break;
      }
      total += text.length;
      pages.push({ page: number, text: text });
    }
    return { pages: pages, count: pdf.numPages, stopped: stopped };
  }

  /** ページを描いて、範囲（0〜1 の割合。無ければ全体）を PNG にする。 */
  async function renderPart(number, rect) {
    var pdf = documentOrThrow();
    if (number < 1 || number > pdf.numPages) throw new Error('no-page');
    var page = await pdf.getPage(number);
    var rotation = rotationOf(page);
    var base = page.getViewport({ scale: 1, rotation: rotation });
    var x0 = rect ? Math.max(0, Math.min(1, rect.x0)) : 0;
    var y0 = rect ? Math.max(0, Math.min(1, rect.y0)) : 0;
    var x1 = rect ? Math.max(0, Math.min(1, rect.x1)) : 1;
    var y1 = rect ? Math.max(0, Math.min(1, rect.y1)) : 1;
    if (x1 - x0 < 0.005 || y1 - y0 < 0.005) throw new Error('small-area');

    // 切り出す範囲の長い辺がめやすの大きさになる倍率（1〜4 倍。ページ全体を描く広さが上限を越えないように下げる）
    var longEdge = Math.max((x1 - x0) * base.width, (y1 - y0) * base.height);
    var scale = Math.max(1, Math.min(4, LONG_EDGE / longEdge));
    var limit = Math.sqrt(MAX_PIXELS / (base.width * base.height));
    if (scale > limit) scale = limit;
    var viewport = page.getViewport({ scale: scale, rotation: rotation });

    var canvas = document.createElement('canvas');
    canvas.width = Math.max(1, Math.floor(viewport.width));
    canvas.height = Math.max(1, Math.floor(viewport.height));
    var context = canvas.getContext('2d', { alpha: false });
    context.fillStyle = '#ffffff';
    context.fillRect(0, 0, canvas.width, canvas.height);
    // 印刷用の描き方にする: 画面用は、描くたびに画面の描き直し（requestAnimationFrame）を待つので、隠れているタブ・しまったウィンドウでは終わらない
    await page.render({ canvasContext: context, viewport: viewport, intent: 'print' }).promise;

    var left = Math.floor(x0 * canvas.width), top = Math.floor(y0 * canvas.height);
    var width = Math.max(1, Math.floor((x1 - x0) * canvas.width)), height = Math.max(1, Math.floor((y1 - y0) * canvas.height));
    var part = canvas;
    if (rect) {
      part = document.createElement('canvas');
      part.width = width;
      part.height = height;
      part.getContext('2d').drawImage(canvas, left, top, width, height, 0, 0, width, height);
    }
    var png = part.toDataURL('image/png');
    var result = { page: number, width: part.width, height: part.height, png: png.slice(png.indexOf(',') + 1), text: '' };

    // 範囲の中の文字（文字の真ん中が範囲に入るもの）。全体なら readText と同じ
    var content = await page.getTextContent();
    if (!rect) {
      result.text = textOf(content);
    } else {
      var out = '';
      for (var i = 0; i < content.items.length; i++) {
        var item = content.items[i];
        if (typeof item.str !== 'string') continue;
        var t = item.transform;
        var length = Math.hypot(t[0], t[1]) || 1;
        var ux = t[0] / length, uy = t[1] / length;
        var cx = t[4] + ux * item.width / 2 - uy * item.height / 2;
        var cy = t[5] + uy * item.width / 2 + ux * item.height / 2;
        var point = base.convertToViewportPoint(cx, cy);
        var inside = point[0] >= x0 * base.width && point[0] <= x1 * base.width && point[1] >= y0 * base.height && point[1] <= y1 * base.height;
        if (inside) out += item.str;
        if (item.hasEOL && out.length && out[out.length - 1] !== '\n') out += '\n';
      }
      result.text = out.length > MAX_TEXT ? out.slice(0, MAX_TEXT) : out;
    }
    return result;
  }

  var handlers = {
    state: async function () { return readState(); },
    text: readText,
    image: async function (args) { return renderPart(args.page | 0, args.rect || null); }
  };

  // ---- 範囲の切り出し（利用者がドラッグする）
  var cut = null;

  function endCut(reason) {
    if (!cut) return;
    window.removeEventListener('keydown', cut.onKey, true);
    cut.layer.remove();
    cut.hint.remove();
    cut = null;
    if (reason) post({ type: 'cut', ok: false, reason: reason });
  }

  function pageAt(x, y) {
    var pages = document.querySelectorAll('#viewer .page[data-page-number]');
    for (var i = 0; i < pages.length; i++) {
      var box = (pages[i].querySelector('.canvasWrapper') || pages[i]).getBoundingClientRect();
      if (x >= box.left && x <= box.right && y >= box.top && y <= box.bottom)
        return { number: parseInt(pages[i].getAttribute('data-page-number'), 10), box: box };
    }
    return null;
  }

  function startCut() {
    if (cut) return;
    try {
      documentOrThrow();
    } catch (e) {
      post({ type: 'cut', ok: false, reason: 'not-loaded' });
      return;
    }
    var layer = document.createElement('div');
    layer.id = 'tsuzuriCut';
    var box = document.createElement('div');
    box.style.display = 'none';
    layer.appendChild(box);
    var hint = document.createElement('div');
    hint.id = 'tsuzuriCutHint';
    hint.textContent = 'Claude に渡す範囲をドラッグで囲む（Esc でやめる）';
    document.body.appendChild(layer);
    document.body.appendChild(hint);
    cut = { layer: layer, hint: hint, start: null, onKey: null };
    cut.onKey = function (event) {
      if (event.key !== 'Escape') return;
      event.stopImmediatePropagation();
      event.preventDefault();
      endCut('cancel');
    };
    window.addEventListener('keydown', cut.onKey, true);

    layer.addEventListener('pointerdown', function (event) {
      if (event.button !== 0) return;
      layer.setPointerCapture(event.pointerId);
      cut.start = { x: event.clientX, y: event.clientY };
      box.style.display = 'block';
      box.style.left = event.clientX + 'px';
      box.style.top = event.clientY + 'px';
      box.style.width = '0';
      box.style.height = '0';
    });
    layer.addEventListener('pointermove', function (event) {
      if (!cut || !cut.start) return;
      box.style.left = Math.min(cut.start.x, event.clientX) + 'px';
      box.style.top = Math.min(cut.start.y, event.clientY) + 'px';
      box.style.width = Math.abs(event.clientX - cut.start.x) + 'px';
      box.style.height = Math.abs(event.clientY - cut.start.y) + 'px';
    });
    layer.addEventListener('pointerup', function (event) {
      if (!cut || !cut.start) return;
      var start = cut.start;
      var end = { x: event.clientX, y: event.clientY };
      // 層を外してから、下のページを探す
      endCut(null);
      var found = pageAt(start.x, start.y) || pageAt((start.x + end.x) / 2, (start.y + end.y) / 2) || pageAt(end.x, end.y);
      if (!found) {
        post({ type: 'cut', ok: false, reason: 'no-page' });
        return;
      }
      var b = found.box;
      var rect = {
        x0: (Math.min(start.x, end.x) - b.left) / b.width,
        y0: (Math.min(start.y, end.y) - b.top) / b.height,
        x1: (Math.max(start.x, end.x) - b.left) / b.width,
        y1: (Math.max(start.y, end.y) - b.top) / b.height
      };
      renderPart(found.number, rect).then(function (result) {
        result.type = 'cut';
        result.ok = true;
        result.rect = {
          x0: Math.max(0, Math.min(1, rect.x0)), y0: Math.max(0, Math.min(1, rect.y0)),
          x1: Math.max(0, Math.min(1, rect.x1)), y1: Math.max(0, Math.min(1, rect.y1))
        };
        // 囲んだ範囲を渡したら、前に選んでいた文字は外す（「これ」が指すものを 1 つにする。このあと文字を選べば、そちらが新しい）
        try { window.getSelection().removeAllRanges(); } catch (e) { /* 何もしない */ }
        post(result);
        queueState();
      }, function (error) {
        post({ type: 'cut', ok: false, reason: String((error && error.message) || error) });
      });
    });
  }

  window.__tsuzuri = {
    /** Tsuzuri の頼み。答えは { type: 'answer', id, ok, result | error } で返す。 */
    ask: function (id, kind, args) {
      var handler = handlers[kind];
      Promise.resolve().then(function () {
        if (!handler) throw new Error('unknown');
        return handler(args || {});
      }).then(function (result) {
        post({ type: 'answer', id: id, ok: true, result: result });
      }, function (error) {
        post({ type: 'answer', id: id, ok: false, error: String((error && error.message) || error) });
      });
    },
    startCut: startCut,
    cancelCut: function () { endCut('cancel'); },
    goTo: function (page) {
      var viewer = app();
      if (viewer && viewer.pdfDocument && page >= 1 && page <= viewer.pagesCount) viewer.page = page;
    }
  };
})();
