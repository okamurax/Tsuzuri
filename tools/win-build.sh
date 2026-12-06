#!/usr/bin/env bash
# Mac から Parallels の Windows の VM の中で Visual Studio の MSBuild を動かし、Tsuzuri（と AiLink）を Release でビルドする（XAML も含めて確かめる）。
# 使い方: bash tools/win-build.sh            … Tsuzuri
#         bash tools/win-build.sh ailink     … AiLink
#         bash tools/win-build.sh all        … 両方
#         --no-run を付けると、ビルドしたあとに起動しない（付けなければ、ビルドできたアプリを VM の画面で起動する。2026-12-05。利用者の希望）
#         Tsuzuri は、起動用のアプリ（tools/launcher。Tsuzuri のアイコン）を VM の %LOCALAPPDATA%\Programs\Tsuzuri に作り、それを経由して起動する（tools/win-launcher.ps1。
#         Parallels がローカルの exe だけを Mac のアプリにするので。Tsuzuri そのものと設定は bin\Release のまま。スタートメニューの「Tsuzuri」も起動用のアプリ）
# VM は環境変数 TSUZURI_VM で選ぶ。無ければ、動いている VM のうち一覧の初めのもの。
# リポジトリは、Windows から \\Mac\Home で見える所（Mac のホームの下）に置いてあること。出力は Mac 側の bin\Release に出る。
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
command -v prlctl >/dev/null || { echo "prlctl がありません（Parallels Desktop の Mac で動かす）" >&2; exit 2; }
case "$root" in
    "$HOME"/*) ;;
    *) echo "リポジトリが Mac のホームの下にありません（Windows から \\\\Mac\\Home で見えない）" >&2; exit 2 ;;
esac

vm="${TSUZURI_VM:-$(prlctl list -o name,status --no-header 2>/dev/null | awk '$2=="running"{print $1; exit}')}"
[ -n "$vm" ] || { echo "動いている VM がありません（TSUZURI_VM で名前を指定もできる）" >&2; exit 2; }

rel="${root#"$HOME"/}"
win='\\Mac\Home\'"${rel//\//\\}"

run=1
args=()
for arg in "$@"; do
    if [ "$arg" = "--no-run" ]; then run=0; else args+=("$arg"); fi
done
set -- "${args[@]+"${args[@]}"}"

case "${1:-tsuzuri}" in
    tsuzuri) targets=("Tsuzuri.sln") ;;
    ailink) targets=('AiLink\AiLink.sln') ;;
    all) targets=("Tsuzuri.sln" 'AiLink\AiLink.sln') ;;
    *) echo "使い方: bash tools/win-build.sh [tsuzuri|ailink|all]" >&2; exit 2 ;;
esac

status=0
for target in "${targets[@]}"; do
    echo "== $target を $vm でビルドします…"
    # 出力は UTF-8（win-build.cmd が chcp 65001 にする）。ログインしている利用者で動かす（NuGet の置き場・資格を合わせる）
    # Parallels の側でたまに「PrlJob_…: Invalid argument」と断られる（VM の中のコマンドは動いていない）。そのときは少し待って1回だけやり直す
    for attempt in 1 2; do
        log="$(mktemp)"
        code=0
        prlctl exec "$vm" --current-user cmd /c "$win\\tools\\win-build.cmd" "$target" 2>&1 | tee "$log" || code=$?
        if [ "$attempt" = 1 ] && grep -q '^PrlJob_' "$log"; then
            rm -f "$log"
            echo "（Parallels に断られたので、やり直します）"
            sleep 3
            continue
        fi
        rm -f "$log"
        break
    done
    if [ "$code" != 0 ]; then
        status=1
        continue
    fi
    if [ "$run" = 1 ]; then
        # 起動は Start-Process で（cmd の start だと、prlctl が起動したアプリの終わりまで待ってしまう）。ログインしている利用者の画面に出る
        case "$target" in
            *AiLink*) dir="$win\\AiLink\\bin\\Release"; app="AiLink.exe" ;;
            *) dir="$win\\Tsuzuri\\bin\\Release"; app="Tsuzuri.exe" ;;
        esac
        if [ "$app" = "Tsuzuri.exe" ]; then
            # Tsuzuri は起動用のアプリ（VM の %LOCALAPPDATA%\Programs\Tsuzuri\Tsuzuri.exe）を作り直して、それを経由して起動する
            # （2026-12-06。利用者の案。Dock に Parallels でなく Tsuzuri のアイコンで出るように。tools/win-launcher.ps1）
            if prlctl exec "$vm" --current-user cmd /c "chcp 65001 >nul & powershell -NoProfile -ExecutionPolicy Bypass -File \"$win\\tools\\win-launcher.ps1\" -Root \"$win\""; then
                continue
            fi
            echo "起動用のアプリで起動できなかったので、bin\\Release から起動します" >&2
        fi
        if prlctl exec "$vm" --current-user powershell -NoProfile -Command "Start-Process -FilePath '$dir\\$app' -WorkingDirectory '$dir'"; then
            echo "$app を起動しました"
        else
            echo "$app を起動できませんでした" >&2
        fi
    fi
done
[ "$status" = 0 ] && echo "Windows のビルド: OK" || echo "Windows のビルド: NG" >&2
exit "$status"
