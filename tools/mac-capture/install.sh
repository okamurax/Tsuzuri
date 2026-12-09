#!/usr/bin/env bash
# Tsuzuri の「画面を渡す」の Mac 側の受け口を入れる（2026-12-03。README の「画面を渡す」）。Mac のターミナルで一度だけ動かす。
#
#   bash tools/mac-capture/install.sh             入れる（入れ直しも同じ）
#   bash tools/mac-capture/install.sh --remove    外す
#
# ~/Applications/TsuzuriCapture.app を作り、ログインしたら動くようにする（~/Library/LaunchAgents）。
# 受け口のフォルダは ~/Library/Application Support/TsuzuriCapture。Parallels が Mac のホームを共有していれば、
# Windows からは \\Mac\Home\Library\Application Support\TsuzuriCapture に見える（違う場所なら app.json の captureFolder に書く）。
# 初めて撮るとき、システム設定 → プライバシーとセキュリティ → 画面収録 で TsuzuriCapture を許可する。
# 画面を操作させるときは、同じ所の「アクセシビリティ」でも許可する。
#
# 許可は 1 度きり（2026-12-09。利用者の希望: 直すたびに許可し直すのは無理）。
# Mac は、許可を「どの署名のアプリか」で覚える。署名を決めずに作ると、作り直すたびに中身から計算した仮の署名になり、別のアプリと見なされて許可が切れる。
# そこで、この Mac だけの署名（自分で作る証明書「Tsuzuri Local Signing」。秘密の鍵はログインの鍵束の中。どこにも送らない・リポジトリにも入らない）を
# 初めに 1 度作り、毎回それで署名する。中身が変わっても同じアプリと見なされるので、許可は残る。
# 初めて署名するとき、Mac が「codesign が鍵を使おうとしています」と尋ねる。ログインのパスワードを入れて「常に許可」を押す（これも 1 度だけ）。
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
label="local.tsuzuri.capture"
signer="Tsuzuri Local Signing"
app="$HOME/Applications/TsuzuriCapture.app"
plist="$HOME/Library/LaunchAgents/$label.plist"
domain="gui/$(id -u)"

if [ "${1:-}" = "--remove" ]; then
    launchctl bootout "$domain/$label" 2>/dev/null || true
    rm -f "$plist"
    rm -rf "$app"
    echo "外しました。受け口のフォルダ（~/Library/Application Support/TsuzuriCapture）は残しています。"
    echo "署名（鍵束の「${signer}」）も残しています。消すなら、キーチェーンアクセスの「ログイン」で、その名前の証明書と鍵を消してください。"
    exit 0
fi

# Mac が「どのアプリか」を見分ける決まり（署名から決まる。これが前と同じなら、許可は残る）
requirement() {
    # まだ入れていない・署名が無いときは、空を返す（ここで台本を止めない）
    { codesign -d -r- "$1" 2>/dev/null || true; } | sed -n 's/^.*designated => //p' || true
}

# この Mac だけの署名を、無ければ作る（ログインの鍵束へ。秘密の鍵は鍵束の外に残さない）
make_signer() {
    # 先に全部受けてから探す（パイプで grep -q に渡すと、見つけた所で security が止められて「無い」と取り違え、同じ名前の署名を 2 つ作ってしまう）
    local ids
    ids="$(security find-identity -p codesigning 2>/dev/null || true)"
    case "$ids" in *"\"$signer\""*) return 0 ;; esac
    echo "この Mac だけの署名「${signer}」を作ります（初めの 1 度だけ）。"
    local work pass
    work="$(mktemp -d)"
    trap 'rm -rf "$work"' EXIT
    pass="$(/usr/bin/openssl rand -hex 16)"
    cat > "$work/cert.cnf" <<CNF
[req]
distinguished_name=dn
x509_extensions=ext
prompt=no
[dn]
CN=$signer
[ext]
basicConstraints=critical,CA:false
keyUsage=critical,digitalSignature
extendedKeyUsage=critical,codeSigning
CNF
    local made=1
    if /usr/bin/openssl req -x509 -newkey rsa:2048 -nodes -days 7300 -keyout "$work/key.pem" -out "$work/cert.pem" -config "$work/cert.cnf" >/dev/null 2>&1 \
        && /usr/bin/openssl pkcs12 -export -inkey "$work/key.pem" -in "$work/cert.pem" -out "$work/id.p12" -passout "pass:$pass" -name "$signer" >/dev/null 2>&1 \
        && security import "$work/id.p12" -k "$HOME/Library/Keychains/login.keychain-db" -P "$pass" -T /usr/bin/codesign >/dev/null 2>&1; then
        made=0
    fi
    rm -rf "$work"
    trap - EXIT
    return $made
}

command -v swiftc >/dev/null || { echo "swiftc が無い。xcode-select --install で Command Line Tools を入れてから動かす"; exit 1; }

before="$(requirement "$app")"
# 先に別の所で作る（コンパイルできなければ、動いている受け口に触らずに終わる）
built="$(mktemp -d)"
swiftc -O -o "$built/TsuzuriCapture" "$here/TsuzuriCapture.swift" || { rm -rf "$built"; echo "コンパイルできませんでした。今の受け口はそのままです。"; exit 1; }
launchctl bootout "$domain/$label" 2>/dev/null || true
mkdir -p "$app/Contents/MacOS" "$HOME/Library/LaunchAgents"
mv -f "$built/TsuzuriCapture" "$app/Contents/MacOS/TsuzuriCapture"
rm -rf "$built"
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
signed=no
if make_signer; then
    echo "署名します（Mac が鍵を使ってよいか尋ねたら、ログインのパスワードを入れて「常に許可」を押してください。尋ねるのは初めの 1 度だけ）。"
    if codesign --force --sign "$signer" --identifier "$label" "$app" >/dev/null 2>&1; then signed=yes; fi
fi
if [ "$signed" != yes ]; then
    # 決まった署名を作れない・使えない: 仮の署名で入れる（動くが、入れ直すたびに許可し直しになる）
    echo "注意: この Mac だけの署名で署名できませんでした。仮の署名で入れます（この場合、入れ直すたびに許可し直しが要ります）。"
    codesign --force --sign - "$app" >/dev/null 2>&1 || true
fi
after="$(requirement "$app")"
# 見分ける決まりが前と違うとき（初めて入れた・仮の署名からこの Mac の署名に替わった・仮の署名のまま）だけ、前の許可を消して尋ね直させる
# （消さないと、一覧ではオンに見えるのに、撮ると「許可が無い」と断られる。2026-12-09）。同じなら触らない: 許可はそのまま残る
if [ "$signed" = yes ] && [ -n "$before" ] && [ "$before" = "$after" ]; then
    kept=yes
else
    kept=no
    tccutil reset ScreenCapture "$label" >/dev/null 2>&1 || true
    tccutil reset Accessibility "$label" >/dev/null 2>&1 || true
fi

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
if [ "$kept" = yes ]; then
    echo "署名は前と同じなので、前に許可した「画面収録」と「アクセシビリティ」はそのまま残っています（まだ許可していないものは、初めて使うときに Mac が尋ねます）。"
else
    echo "許可が要ります（今回だけ。次からの入れ直しでは、署名が同じなら残ります）:"
    echo "  1. Tsuzuri の「キャプチャ画像を添付」を一度押してから、システム設定 → プライバシーとセキュリティ → 画面収録 で TsuzuriCapture をオンにし、10 秒ほど置いてもう一度「キャプチャ画像を添付」を押す。"
    echo "  2. Claude に画面を操作させるときは、同じ所の アクセシビリティ でも TsuzuriCapture をオンにする（初めて操作を頼んだときに、Mac が尋ねます）。"
fi
echo "Windows からは \\\\Mac\\Home\\Library\\Application Support\\TsuzuriCapture に見えます（違う場所なら app.json の captureFolder に書く）。"
