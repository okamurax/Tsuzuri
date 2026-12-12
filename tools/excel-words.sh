#!/usr/bin/env bash
# Excel の台本の断る語（Tsuzuri/Office/ExcelScriptWords.cs）の確かめ（2026-12-12）。
# 保存・閉じる・開く・マクロなどの呼び出しは断り、文字・コメント・変数の名前の中の語（Saved・Unsaved のようなシート名・見出し）は通すかを見る。
# -Write で書く式の確かめ（Tsuzuri/Office/ExcelFormulaCheck.cs）も見る: 外のブック・フォルダを指す参照・ネットや外のプログラムに触れる関数・DDE を断り、ふつうの式は通すか。
# NG が1つでもあれば終了コード 1。ExcelScriptWords.cs・ExcelFormulaCheck.cs を変えたら回す。
#
#   bash tools/excel-words.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

# Dropbox の上でビルドすると obj/ を取り合うので、作業用のフォルダにコピーしてからビルドする（ai-guard.sh と同じ）
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/tools/excel-words" "$work/Tsuzuri/Office"
cp "$root/tools/excel-words/"*.cs "$root/tools/excel-words/ExcelWordsCheck.csproj" "$work/tools/excel-words/"
cp "$root/Tsuzuri/Office/ExcelScriptWords.cs" "$root/Tsuzuri/Office/ExcelFormulaCheck.cs" "$work/Tsuzuri/Office/"

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/excel-words/ExcelWordsCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly >/dev/null
"$dotnet" "$work/tools/excel-words/bin/Release/net8.0/ExcelWordsCheck.dll"
