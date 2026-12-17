#!/usr/bin/env bash
# MeshCentral の端末（Tsuzuri/Remote/。SPEC 19章「MeshCentral の端末」）を、本物の MeshCentral と、試してよい端末で確かめる（2026-12-11）。
# 偽のサーバーで決まりを見る tools/mesh-check と違い、本物のサーバーとエージェントが本体の前提（答えの形・一度に 1 つ・字の形・大きな出力・断り）のとおりかを見る。
# Windows の VM の中で、ログインしている利用者として、本体と同じ .NET Framework 4.8 でビルドして動かす。設定は Tsuzuri の bin\Release の mesh.json・mesh-password.dat
# （「設定…」で入れたもの。DPAPI なので、同じ VM・同じ利用者でしか読めない）を、作業用のフォルダに写して使い、終わったらフォルダごと消す。
# 端末でコマンドを本当に動かす（エージェントの権限で）ので、壊れてもよい試しの端末だけを指す。端末に作るのは %windir%\Temp の試しのファイルだけで、終わりに消す。
#
#   bash tools/mesh-live.sh "<試す端末の MeshCentral の名前>" [--skip-badlogin] [--skip-stdin]
#   bash tools/mesh-live.sh "<試す端末の MeshCentral の名前>" --tunnel   （中継の口だけ: 対話の端末・ファイル・画面でマウスを動かすだけ・情報・起こす合図。2026-12-15）
#   VM は環境変数 TSUZURI_VM（無ければ、動いている Windows の VM のうち一覧の初めのもの。tools/win-build.sh と同じ）
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
[ $# -ge 1 ] || { echo "使い方: bash tools/mesh-live.sh \"<試す端末の名前>\" [--skip-badlogin] [--skip-stdin]" >&2; exit 2; }
command -v prlctl >/dev/null || { echo "prlctl がありません（Parallels Desktop の Mac で動かす）" >&2; exit 2; }
case "$root" in
    "$HOME"/*) ;;
    *) echo "リポジトリが Mac のホームの下にありません（Windows から \\\\Mac\\Home で見えない）" >&2; exit 2 ;;
esac
vm="${TSUZURI_VM:-$(prlctl list -i -j 2>/dev/null | python3 -c 'import json, sys
for v in json.load(sys.stdin):
    if v.get("State") == "running" and str(v.get("OS", "")).startswith("win"):
        print(v["Name"]); break' 2>/dev/null)}"
[ -n "$vm" ] || { echo "動いている VM がありません（TSUZURI_VM で名前を指定もできる）" >&2; exit 2; }
rel="${root#"$HOME"/}"
win='\\Mac\Home\'"${rel//\//\\}"
device="$(printf '%s' "$1" | base64)"
shift
options="$*"
prlctl exec "$vm" --current-user cmd /c "chcp 65001 >nul & powershell -NoProfile -ExecutionPolicy Bypass -File \"$win\\tools\\mesh-live\\run.ps1\" -Root \"$win\" -DeviceBase64 $device -Options \"$options\""
