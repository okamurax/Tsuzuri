#!/usr/bin/env bash
# Tsuzuri の「画面を渡す」の Mac 側の受け口を入れる（2026-12-03。README の「画面を渡す」）。Mac のターミナルで一度だけ動かす。
#
#   bash tools/mac-capture/install.sh             入れる（入れ直しも同じ）
#   bash tools/mac-capture/install.sh --remove    外す
#
# ~/Applications/TsuzuriCapture.app を作り、ログインしたら動くようにする（~/Library/LaunchAgents）。
# 受け口のフォルダは ~/Library/Application Support/TsuzuriCapture。Parallels が Mac のホームを共有していれば、
# Windows からは \\Mac\Home\Library\Application Support\TsuzuriCapture に見える（違う場所なら app.json の captureFolder に書く）。
# 初めて撮るとき、システム設定 → プライバシーとセキュリティ → 画面収録 で TsuzuriCapture を許可する（入れ直すたびに、許可し直しが要る。前の許可はこの台本が消す）。
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
label="local.tsuzuri.capture"
app="$HOME/Applications/TsuzuriCapture.app"
plist="$HOME/Library/LaunchAgents/$label.plist"
domain="gui/$(id -u)"

launchctl bootout "$domain/$label" 2>/dev/null || true

if [ "${1:-}" = "--remove" ]; then
    rm -f "$plist"
    rm -rf "$app"
    echo "外しました。受け口のフォルダ（~/Library/Application Support/TsuzuriCapture）は残しています。"
    exit 0
fi

command -v swiftc >/dev/null || { echo "swiftc が無い。xcode-select --install で Command Line Tools を入れてから動かす"; exit 1; }

mkdir -p "$app/Contents/MacOS" "$HOME/Library/LaunchAgents"
swiftc -O -o "$app/Contents/MacOS/TsuzuriCapture" "$here/TsuzuriCapture.swift"
cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleIdentifier</key><string>$label</string>
  <key>CFBundleName</key><string>TsuzuriCapture</string>
  <key>CFBundleExecutable</key><string>TsuzuriCapture</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleVersion</key><string>1</string>
  <key>LSUIElement</key><true/>
</dict>
</plist>
PLIST
codesign --force --sign - "$app" >/dev/null 2>&1 || true
# 入れ直すと中身が変わり、前の「画面収録」の許可は効かなくなる（一覧ではオンに見えるのに、撮ると「許可が無い」と断られる。2026-12-09）。
# 前の許可を消しておき、初めてのときと同じに、撮るときに尋ね直させる
tccutil reset ScreenCapture "$label" >/dev/null 2>&1 || true

cat > "$plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>$label</string>
  <key>ProgramArguments</key>
  <array><string>$app/Contents/MacOS/TsuzuriCapture</string></array>
  <key>RunAtLoad</key><true/>
  <key>KeepAlive</key><true/>
  <key>ProcessType</key><string>Interactive</string>
</dict>
</plist>
PLIST
launchctl bootstrap "$domain" "$plist"

echo "入れました（${app}）。"
echo "「画面収録」の許可は、入れ直すたびに要ります。Tsuzuri の「渡す」を一度押してから、システム設定 → プライバシーとセキュリティ → 画面収録 で TsuzuriCapture をオンにし、10 秒ほど置いてもう一度「渡す」を押してください。"
echo "Windows からは \\\\Mac\\Home\\Library\\Application Support\\TsuzuriCapture に見えます（違う場所なら app.json の captureFolder に書く）。"
