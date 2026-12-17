#!/usr/bin/env bash
# PDF ビューワーの橋（Tsuzuri/Pdf/tsuzuri-bridge.js）の確かめ（2026-12-16）。
# 同梱の PDF.js のビューワーを頭の無い Chrome で開き、橋が Tsuzuri に知らせるもの（今のページ・ページ数・選んでいる文字）と、
# 頼みへの答え（ページの文字・ページの画像・範囲の切り出し）を見る。PDF.js の版を上げたときも回す（ビューワーの呼び名が変わると、ここで NG になる）。
# node と Chrome（か Edge・Chromium）が要る。場所が違うときは CHROME にフルパスを入れる。NG が1つでもあれば終了コード 1。
#
#   bash tools/pdf-check.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
chrome="${CHROME:-}"
if [ -z "$chrome" ]; then
    for candidate in "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome" "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge" \
                     "/Applications/Chromium.app/Contents/MacOS/Chromium" "$(command -v google-chrome || true)" "$(command -v chromium || true)"; do
        if [ -n "$candidate" ] && [ -x "$candidate" ]; then chrome="$candidate"; break; fi
    done
fi
[ -n "$chrome" ] || { echo "Chrome が見つかりません（CHROME にフルパスを入れてください）" >&2; exit 1; }
command -v node >/dev/null || { echo "node が見つかりません" >&2; exit 1; }

node "$root/tools/pdf-check/check.mjs" "$root" "$chrome"
